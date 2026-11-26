using System;
using System.Collections;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;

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

    internal string? Caption, CaptionLoading, Text, TextMarked;

    public void Set(EntityId id, string name, PersonKind kind, bool self, int metres, PersonInfo? info)
    {
        Info = info;
        if (id == Id && name == Name && kind == Kind && self == Self && metres == Metres) return;
        Id = id; Name = name; Kind = kind; Self = self; Metres = metres;
        ClearTexts();
    }

    internal void ClearTexts() => Caption = CaptionLoading = Text = TextMarked = null;
}

/// <summary>Makes the picker's strings (the plugin: localized, theme-coloured rich text).</summary>
internal interface IPersonPickerText
{
    /// <summary>A new instance whenever the language or the theme colours change — every cached text is then rebuilt.
    /// Read on every option read, so it must be O(1) and allocation-free while nothing changed.</summary>
    object Style { get; }
    /// <summary>The trigger caption: name · kind (· loading) — no distance, it would change every second.</summary>
    string Caption(PickerRow row, bool loading);
    /// <summary>A list row: name · kind · 12 m, with the marker after it when <paramref name="marked"/>.</summary>
    string Row(PickerRow row, bool marked);
}

/// <param name="NearbyPeople">IPosing.NearbyPeople (you first, then by distance; allocates — called ≤ once a second).</param>
/// <param name="SubjectInfo">What the controller knows of the selected person (null = never resolved).</param>
/// <param name="SubjectName">Name for a selected person nobody resolved (picked beyond every search).</param>
/// <param name="Marked">The row marker: a person light / rim on (Lights) or a pose (Pose).</param>
/// <param name="NowMs">A monotonic clock in milliseconds.</param>
internal sealed record PersonPickerPorts(Func<float, IReadOnlyList<PersonInfo>> NearbyPeople, Func<EntityId> LocalId,
    Func<EntityId> Subject, Func<PersonInfo?> SubjectInfo, Func<string> SubjectName, Func<bool> Loading,
    Action<PickerRow> Select, Func<EntityId, bool> Marked, Func<long> NowMs, IPersonPickerText Text);

/// <summary>
/// The Person bar's ‹ [list] › (approved prototype "person picker", option A): You first, then the selected person when
/// they are not among the nearby people (picked far away with the free camera), then everyone within
/// <see cref="PosingController.PeopleRadius"/> by distance. ‹ › step through the same order.
/// <para>Feeds a framework <c>DropdownElement</c> (fw 2.35), whose trigger caption IS <c>Options()[Selected()]</c>,
/// read every refresh, and whose popup reads <c>Options()</c> ONCE when it opens and builds every row from it (so rows
/// never move while it is open). Two things follow. (1) The caption must show no distance but the selected row must:
/// the caption only ever reads the selected index, the popup reads every index from 0 up — so a read of any other
/// index means "the popup is building", and the selected row then gets its row text. Only when YOU are selected (row 0,
/// read first by both) is the popup row the caption form (no marker). (2) The pick comes back as an index into the
/// list the popup was built from, which a later refresh may have changed: that list is pinned on its first popup read
/// and the next refresh writes the other buffer, so the index always maps to the row the user clicked.</para>
/// Refreshes at most once per <see cref="RefreshMs"/> (only while the bar is drawn — the caption read drives it) or
/// when the selection changes. Main thread.
/// </summary>
internal sealed class PersonPicker
{
    public const long RefreshMs = 1000;

    private readonly PersonPickerPorts _p;
    private readonly Snapshot _a, _b;
    private readonly Dictionary<long, PickerRow> _pool = new();
    private readonly List<long> _pruneScratch = new();
    private Snapshot _live;
    private Snapshot? _pinned;
    private long _refreshedAt;
    private bool _built;
    private EntityId _builtFor;
    private bool _scanning;
    private object? _style;

    public PersonPicker(PersonPickerPorts ports)
    {
        _p = ports;
        _a = new Snapshot(this);
        _b = new Snapshot(this);
        _live = _a;
    }

    /// <summary>The dropdown's options (refreshed here when stale; O(1) otherwise).</summary>
    public IReadOnlyList<string> Options()
    {
        RefreshIfStale();
        _scanning = false;   // a fresh read: the caption, or a popup about to build
        return _live;
    }

    /// <summary>The selected row of the list <see cref="Options"/> last returned (never refreshes: the caption reads
    /// <c>Options()</c> then this, and both must describe the same list).</summary>
    public int Selected() => _live.SelectedIndex;

    /// <summary>The dropdown's pick: an index into the list the popup was built from.</summary>
    public void Pick(int index)
    {
        var from = _pinned ?? _live;
        _pinned = null;
        if (index >= 0 && index < from.Rows.Count) _p.Select(from.Rows[index]);
    }

    /// <summary>‹ › — the previous / next row of the list as it would open now, wrapping.</summary>
    public void Step(int direction)
    {
        RefreshIfStale();
        var rows = _live.Rows;
        if (rows.Count == 0) return;
        var n = rows.Count;
        _p.Select(rows[((_live.SelectedIndex + Math.Sign(direction)) % n + n) % n]);
    }

    private void RefreshIfStale()
    {
        var subject = SubjectOrSelf();
        var now = _p.NowMs();
        if (_built && subject == _builtFor && now - _refreshedAt < RefreshMs) return;
        _built = true;
        _builtFor = subject;
        _refreshedAt = now;
        // Never rewrite the list an open popup was built from — its pick indexes it.
        var into = _pinned == _live ? (_live == _a ? _b : _a) : _live;
        Fill(into, subject);
        _live = into;
    }

    private EntityId SubjectOrSelf()
    {
        var s = _p.Subject();
        return s.IsNone ? _p.LocalId() : s;
    }

    private void Fill(Snapshot snap, EntityId subject)
    {
        var rows = snap.Rows;
        rows.Clear();
        var self = _p.LocalId();
        var people = _p.NearbyPeople(PosingController.PeopleRadius);
        // You first, always — also when the framework has nobody yet (out of the world for a moment).
        var start = people.Count > 0 && people[0].Kind == PersonKind.Self ? 1 : 0;
        rows.Add(Row(self, "", PersonKind.Self, true, -1, start == 1 ? people[0] : null));
        var subjectListed = subject == self;
        for (var i = start; i < people.Count && !subjectListed; i++)
            subjectListed = people[i].Id == subject;
        if (!subjectListed)
        {
            // Picked far away with the free camera: keep them in the list, right after you (prototype A2).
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
        snap.SelectedIndex = 0;
        for (var i = 0; i < rows.Count; i++)
            if (rows[i].Id == subject) { snap.SelectedIndex = i; break; }
        PrunePool();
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
        if (_pool.Count <= _a.Rows.Count + _b.Rows.Count + 32) return;
        _pruneScratch.Clear();
        foreach (var id in _pool.Keys)
            if (!Holds(_a, id) && !Holds(_b, id)) _pruneScratch.Add(id);
        foreach (var id in _pruneScratch) _pool.Remove(id);
    }

    private static bool Holds(Snapshot s, long id)
    {
        foreach (var r in s.Rows)
            if (r.Id.Value == id) return true;
        return false;
    }

    private string TextAt(Snapshot s, int i)
    {
        var row = s.Rows[i];
        var style = _p.Text.Style;
        if (!ReferenceEquals(style, _style))
        {
            _style = style;
            foreach (var r in _pool.Values) r.ClearTexts();
        }
        if (i != s.SelectedIndex && !_scanning)
        {
            _scanning = true;   // only the popup reads a row other than the selected one
            _pinned = s;
        }
        var popup = _scanning;
        if (i == s.Rows.Count - 1) _scanning = false;   // the popup's last read
        if (!popup)
        {
            if (_p.Loading()) return row.CaptionLoading ??= _p.Text.Caption(row, true);
            return row.Caption ??= _p.Text.Caption(row, false);
        }
        return _p.Marked(row.Id) ? row.TextMarked ??= _p.Text.Row(row, true) : row.Text ??= _p.Text.Row(row, false);
    }

    /// <summary>One list buffer, handed to the framework as its options.</summary>
    private sealed class Snapshot : IReadOnlyList<string>
    {
        private readonly PersonPicker _owner;
        public readonly List<PickerRow> Rows = new();
        public int SelectedIndex;

        public Snapshot(PersonPicker owner) => _owner = owner;

        public int Count => Rows.Count;
        public string this[int index] => _owner.TextAt(this, index);

        public IEnumerator<string> GetEnumerator()
        {
            for (var i = 0; i < Rows.Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
