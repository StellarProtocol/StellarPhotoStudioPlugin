using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

/// <summary>One row of the person picker: who, and the texts made for them (built on first read, kept until the
/// person's name / kind / whole metres or the text style change).</summary>
internal sealed class PickerRow
{
    public EntityId Id { get; private set; }
    public string Name { get; private set; } = "";
    public PersonKind Kind { get; private set; }
    public bool Self { get; private set; }
    /// <summary>Whole metres from you; −1 = not known (you, or a far pick nobody resolved).</summary>
    public int Metres { get; private set; } = -1;
    /// <summary>What the framework said about them — handed to the controller on a pick so it needs no new search.</summary>
    public PersonInfo? Info { get; private set; }
    /// <summary>The summon behind a <see cref="PersonKind.Summoned"/> row (its portrait and ✕ send-away); null otherwise.</summary>
    public ISummonedInfo? Summon { get; private set; }

    internal string? Caption, CaptionLoading;
    internal ComboRow? Combo, ComboMarked;

    public void Set(EntityId id, string name, PersonKind kind, bool self, int metres, PersonInfo? info)
    {
        Info = info;
        if (id == Id && name == Name && kind == Kind && self == Self && metres == Metres) return;
        Id = id; Name = name; Kind = kind; Self = self; Metres = metres;
        ClearTexts();
    }

    /// <summary>The list row captures the summon (portrait + ✕), so a different summon object means new texts.</summary>
    public void SetSummon(ISummonedInfo? summon)
    {
        if (ReferenceEquals(summon, Summon)) return;
        Summon = summon;
        ClearTexts();
    }

    internal void ClearTexts()
    {
        Caption = CaptionLoading = null;
        Combo = ComboMarked = null;
    }
}

/// <summary>Makes the picker's strings (the plugin: localized, theme-coloured rich text).</summary>
internal interface IPersonPickerText
{
    /// <summary>A new instance whenever the language or the theme colours change — every cached text is then rebuilt.
    /// Read on every caption read, so it must be O(1) and allocation-free while nothing changed.</summary>
    object Style { get; }
    /// <summary>The closed pill's caption: name · kind (· loading) — no distance, it would change every second.</summary>
    string Caption(PickerRow row, bool loading);
    /// <summary>A list row: label name · kind, search key = the plain name, "12 m" on the right, the accent dot when
    /// <paramref name="marked"/>; a summoned row: portrait, SUMMONED chip and a ✕ send-away instead.</summary>
    ComboRow Row(PickerRow row, bool marked);
}

/// <param name="NearbyPeople">IPosing.NearbyPeople (you first, then by distance; allocates — called ≤ once a second).</param>
/// <param name="SubjectInfo">What the controller knows of the selected person (null = never resolved).</param>
/// <param name="SubjectName">Name for a selected person nobody resolved (picked beyond every search).</param>
/// <param name="Marked">The row dot: a person light / rim on (Lights) or a pose (Pose).</param>
/// <param name="NowMs">A monotonic clock in milliseconds.</param>
/// <param name="Summoned">ISummons.Summoned (fw 2.38: the same list instance until it changes, no allocation) — READY
/// summons are listed right after you as <see cref="PersonKind.Summoned"/>; null = none.</param>
/// <param name="SummonName">The name a summoned row shows ("Qeno", or "Qeno #2" while the same player is summoned more
/// than once — Plugin.Summon.cs SummonName); must hand back the same string until it changes (read once a second).
/// Null = the plain <see cref="ISummonedInfo.Name"/>.</param>
internal sealed record PersonPickerPorts(Func<float, IReadOnlyList<PersonInfo>> NearbyPeople, Func<EntityId> LocalId,
    Func<EntityId> Subject, Func<PersonInfo?> SubjectInfo, Func<string> SubjectName, Func<bool> Loading,
    Action<PickerRow> Select, Func<EntityId, bool> Marked, Func<long> NowMs, IPersonPickerText Text,
    Func<IReadOnlyList<ISummonedInfo>>? Summoned = null, Func<ISummonedInfo, string>? SummonName = null);

/// <summary>
/// The Person bar's ‹ [search list] › (approved prototypes "person picker" option A and "fw-combobox" mode 1): You
/// first, then the people summoned here (fw 2.38 ISummons, approved prototype ps-summon-player.html), oldest first (right
/// after you since 2.2.0, user request 2026-12-24), then the selected person when they are not among the nearby people
/// (picked far away with the free camera), then everyone within <see cref="PosingController.PeopleRadius"/> by distance.
/// ‹ › step through the same order. The Pose and the Lights bars share it.
/// <para>Feeds a framework <c>ComboBoxElement</c> (Pick mode, fw 2.36): <see cref="Caption"/> is polled every refresh,
/// <see cref="Rows"/> is read ONCE when the list opens (then <see cref="Selected"/>), and the pick comes back as an
/// index into that snapshot. A later refresh may reorder the live list while the list is open, so <see cref="Rows"/>
/// pins the rows it handed out and <see cref="Pick"/> maps through them.</para>
/// Refreshes at most once per <see cref="RefreshMs"/> (only while the bar is drawn — the caption read drives it) or
/// when the selection changes. Main thread.
/// </summary>
internal sealed class PersonPicker
{
    public const long RefreshMs = 1000;

    private readonly PersonPickerPorts _p;
    private readonly List<PickerRow> _live = new();
    private int _liveSelected;
    // The snapshot the open list was built from (reused: the framework copies the rows into its views on open, and the
    // next Rows() is the next open).
    private readonly List<PickerRow> _pinned = new();
    private readonly List<ComboRow> _pinnedCombo = new();
    private int _pinnedSelected = -1;
    private readonly Dictionary<long, PickerRow> _pool = new();
    private readonly List<long> _pruneScratch = new();
    private long _refreshedAt;
    private bool _built;
    private EntityId _builtFor;
    private object? _style;

    public PersonPicker(PersonPickerPorts ports) => _p = ports;

    /// <summary>The closed pill's caption (refreshes the list when stale; O(1) and allocation-free otherwise).</summary>
    public string Caption()
    {
        RefreshIfStale();
        SyncStyle();
        if (_live.Count == 0) return "";
        var row = _live[_liveSelected];
        if (_p.Loading()) return row.CaptionLoading ??= _p.Text.Caption(row, true);
        return row.Caption ??= _p.Text.Caption(row, false);
    }

    /// <summary>The list rows, read when the list opens — the snapshot <see cref="Pick"/> and <see cref="Selected"/>
    /// index.</summary>
    public IReadOnlyList<ComboRow> Rows()
    {
        RefreshIfStale();
        SyncStyle();
        _pinned.Clear();
        _pinnedCombo.Clear();
        foreach (var row in _live)
        {
            _pinned.Add(row);
            _pinnedCombo.Add(_p.Marked(row.Id)
                ? row.ComboMarked ??= _p.Text.Row(row, true)
                : row.Combo ??= _p.Text.Row(row, false));
        }
        _pinnedSelected = _liveSelected;
        return _pinnedCombo;
    }

    /// <summary>The selected row of the snapshot <see cref="Rows"/> last returned (the framework reads it right after).</summary>
    public int Selected() => _pinnedSelected;

    /// <summary>The list's pick: an index into the snapshot the open list was built from.</summary>
    public void Pick(int index)
    {
        if (index >= 0 && index < _pinned.Count) _p.Select(_pinned[index]);
    }

    /// <summary>‹ › — the previous / next row of the list as it would open now, wrapping.</summary>
    public void Step(int direction)
    {
        RefreshIfStale();
        var n = _live.Count;
        if (n == 0) return;
        _p.Select(_live[((_liveSelected + Math.Sign(direction)) % n + n) % n]);
    }

    /// <summary>The next read rebuilds the list (ISummons.Changed: a summon landed or was sent away).</summary>
    public void Invalidate() => _built = false;

    private void SyncStyle()
    {
        var style = _p.Text.Style;
        if (ReferenceEquals(style, _style)) return;
        _style = style;
        foreach (var r in _pool.Values) r.ClearTexts();
    }

    private void RefreshIfStale()
    {
        var subject = SubjectOrSelf();
        var now = _p.NowMs();
        if (_built && subject == _builtFor && now - _refreshedAt < RefreshMs) return;
        _built = true;
        _builtFor = subject;
        _refreshedAt = now;
        Fill(subject);
    }

    private EntityId SubjectOrSelf()
    {
        var s = _p.Subject();
        return s.IsNone ? _p.LocalId() : s;
    }

    private void Fill(EntityId subject)
    {
        var rows = _live;
        rows.Clear();
        var self = _p.LocalId();
        var people = _p.NearbyPeople(PosingController.PeopleRadius);
        // You first, always — also when the framework has nobody yet (out of the world for a moment).
        var start = people.Count > 0 && people[0].Kind == PersonKind.Self ? 1 : 0;
        rows.Add(Row(self, "", PersonKind.Self, true, -1, start == 1 ? people[0] : null));
        AddSummons(rows);
        var subjectListed = subject == self || SummonIds.IsSummon(subject);   // a summon is listed above (or gone)
        for (var i = start; i < people.Count && !subjectListed; i++)
            subjectListed = people[i].Id == subject;
        if (!subjectListed)
        {
            // Picked far away with the free camera: keep them in the list, before the nearby people (prototype A2).
            var info = _p.SubjectInfo() is { } k && k.Id == subject ? k : null;
            rows.Add(info != null
                ? Row(subject, info.Name, info.Kind, false, Metres(info.Distance), info)
                : Row(subject, _p.SubjectName(), PersonKind.Player, false, -1, null));
        }
        for (var i = start; i < people.Count; i++)
        {
            var q = people[i];
            if (q.Kind == PersonKind.Self || q.Id == self) continue;
            rows.Add(Row(q.Id, q.Name, q.Kind, false, Metres(q.Distance), q));
        }
        _liveSelected = 0;
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Id == subject) { _liveSelected = i; break; }
        PrunePool();
    }

    // Summons only once Ready (a loading one has no model to pose and no name yet). No distance: they stand beside you.
    private void AddSummons(List<PickerRow> rows)
    {
        if (_p.Summoned?.Invoke() is not { } summoned) return;
        for (var i = 0; i < summoned.Count; i++)
            if (summoned[i] is { State: SummonState.Ready } s)
            {
                var row = Row(s.Id, _p.SummonName?.Invoke(s) ?? s.Name, PersonKind.Summoned, false, -1, null);
                row.SetSummon(s);
                rows.Add(row);
            }
    }

    private static int Metres(float distance) => distance >= 0f ? (int)MathF.Round(distance) : -1;

    private PickerRow Row(EntityId id, string name, PersonKind kind, bool self, int metres, PersonInfo? info)
    {
        if (!_pool.TryGetValue(id.Value, out var row)) _pool[id.Value] = row = new PickerRow();
        row.Set(id, name, kind, self, metres, info);
        return row;
    }

    // Town can show dozens of passers-by over a session: drop rows neither list holds once the pool is well over them.
    private void PrunePool()
    {
        if (_pool.Count <= _live.Count + _pinned.Count + 32) return;
        _pruneScratch.Clear();
        foreach (var id in _pool.Keys)
            if (!Holds(_live, id) && !Holds(_pinned, id)) _pruneScratch.Add(id);
        foreach (var id in _pruneScratch) _pool.Remove(id);
    }

    private static bool Holds(List<PickerRow> rows, long id)
    {
        foreach (var r in rows)
            if (r.Id.Value == id) return true;
        return false;
    }
}
