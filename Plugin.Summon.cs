using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// Pose › PERSON "+ Summon" (approved prototype _scratch\prototypes\ps-summon-player.html, 2026-12-02): bring a player who
// is not nearby into the scene as a person you can pose, on the framework's summon service (fw 2.38.0 ISummons —
// Knowledge Base\Framework-Summon-Service.md). This partial is the logic; the window is Plugin.SummonWindow.cs.
//   • Summon(charId, { HideReal, SceneBound, At = beside you, Yaw = your facing }) — NO Unique (user request 2026-12-15):
//     summoning a player again makes another summon of them, up to SummonOptions.MaxSummons (then the Full note).
//     HideReal is ref-counted per player in the framework (the real player shows again when the LAST summon of them
//     that asked for it ends), so two summons of one player need nothing here.
//   • Several summons of one player are told apart as "Qeno #1", "Qeno #2" everywhere their name shows (person list and
//     closed pill, free-camera HUD / header via SubjectName, the window's Summoning / Summoned notes). Numbers are stable
//     (Posing/SummonNumbers.cs: lowest free per player on first sight, kept while it lives, freed on release) and
//     count Motion Studio's dancers too; a lone summon shows the plain name. Synced on ISummons.Changed only.
//   • One-Qeno rule: a player already posed here as a photo copy (the real nearby entity, uuid = charId << 16 | 640) is
//     selected instead of summoned ("… is here already") — never a copy AND a summon of the same person.
//   • Once Ready the summon is listed by the person picker (Posing/PersonPicker.cs, after the nearby people) and
//     selected. Every Pose control then works through IPosing.Select(summon.Id) — the controller opens the target at
//     selection (PosingController.Select) so the free camera / freeze centre can find it (a summon has no game entity).
//   • Listed row (fw 2.38 ComboRow extras, Plugin.PersonPicker.cs): 20 px portrait (ISummoned.Portrait), the name and a
//     SUMMONED chip. Same rule as a nearby copy (user decision 2026-12-02): Pose › Reset this person resets the pose and
//     keeps the summon; Pose › Remove copy sends it away (SendAwaySummon) — the only way, so the row has no ✕.
//   • Lifetime: SceneBound + the framework release them on scene end / zone change / logout / unload; Reset scene sends
//     them away here (Plugin.Scene.cs). ISummons.Changed re-lists the pickers.
//   • Motion Studio's Clone player dancers are summons of this same plugin, so they are listed and posable here too (user
//     decision 2026-12-02). Remove copy on one sends it away (its dancer leaves the stage, MotionStudio.Summon.cs); Reset
//     scene leaves them alone (ReleaseSummons skips MotionStudio.OwnsSummon). Summoning a player Motion Studio already
//     has makes a new Pose summon beside the dancer (numbered with it), the dancer stays on the stage.
// ⚠️ Prototype deviation (reported, not substituted): the header shows "N summoned" only — a summon takes no photo-member
// slot (fw HasRoomFor → true) and no slot count is exposed.
//
// Performance (Plugin-Performance-Rules §7): no per-frame work beyond a float clock add. The window's texts are rebuilt by
// a 4 Hz tick ONLY while it is shown and only when what they show changed; search / summon results arrive as events.
public sealed partial class Plugin
{
    private const float SumTickSec = 0.25f;                 // ≤ 4 Hz, only while the window is shown
    private const float SumFlashSec = 1f, SumNoteSec = 3f;
    private const float SumBesideM = 1.2f;                  // first summon 1.2 m to your right, then left, then 2.4 m…
    private const int PlayerUuidType = 640;                 // a player entity's low 16 bits (EntityId layout)

    private enum SumFind { Idle, Searching, Found, NoneFound, Cooldown, Failed }
    private enum SumNote { None, Loading, Done, Failed, Already, Full, Unavailable }

    private IWindowControl? _sumWin;
    private WindowCenterer? _sumCenterer;
    private Action _onSummonsChanged = null!, _onSumSearchChanged = null!, _onSumState = null!;

    private float _sumClock, _sumTickIn;
    private string _sumQuery = "", _sumAsked = "";
    private ISummonSearch? _sumSearch;
    private SumFind _sumFind;
    private ISummoned? _sumPending;
    private SummonMatch? _sumPendingFor, _sumDoneFor, _sumFailFor;
    private float _sumDoneAt = -100f, _sumNoteAt = -100f;
    private SumNote _sumNote;
    private string _sumNoteName = "";
    private bool _sumScrollReset;

    private static readonly IReadOnlyList<SummonMatch> NoMatches = Array.Empty<SummonMatch>();

    private IReadOnlyList<SummonMatch> SumMatches =>
        _sumSearch is { State: SummonSearchState.Found } s ? s.Matches : NoMatches;

    // A UID skips the game's name-search cooldown (the fw looks it up directly — SummonQuery.cs); _sumQueryUid is cached
    // per text change so this per-frame check stays a field read.
    private bool _sumQueryUid;
    private bool SumCanSearch => _sumFind != SumFind.Searching && (_sumQueryUid || _services.Summons.SearchCooldown <= 0f) && InWorld();

    private void SetSumQuery(string? s)
    {
        _sumQuery = s ?? "";
        _sumQueryUid = SummonQuery.IsUid(_sumQuery);
    }
    private bool SumCanSummon => _sumPending == null && _services.Summons.IsAvailable;

    private void StartSummons()
    {
        _onSummonsChanged = OnSummonsChanged;
        _onSumSearchChanged = OnSumSearchChanged;
        _onSumState = OnSumState;
        _services.Summons.Changed += _onSummonsChanged;
    }

    private void StopSummons()
    {
        _services.Summons.Changed -= _onSummonsChanged;
        DetachSumSearch();
        DetachSumPending();
        try { _sumCenterer?.Stop(); } catch { }
        // The framework releases every summon of an unloading plugin itself (PluginSummons.Unload).
    }

    // PERSON "+ Summon": show → front → centre on Photo Studio (WindowCenterer, house open).
    private void OpenSummonWindow()
    {
        if (_sumWin == null || _sumCenterer == null) return;
        _sumTextKey = null;   // rebuild the texts for this open
        SumUiTick();
        _sumCenterer.OpenCentred();
    }

    private void CloseSummonWindow()
    {
        try { _sumCenterer?.Stop(); } catch { }
        _sumWin?.SetVisible(false);
    }

    /// <summary>Whether a summon id still stands ready (the posing "seen" check — a summon has no entity transform).</summary>
    private bool SummonReady(EntityId id) => _services.Summons.Find(id) is { State: SummonState.Ready };

    /// <summary>Reset scene: every summon THE POSE SECTION made goes (posing targets first — the framework releases them in
    /// that order). Motion Studio's Clone player dancers are summons of this same plugin (one ISummons list, so they are
    /// listed and posable here too) but belong to its stage: they stay — Reset scene is a Pose action, and releasing them
    /// would empty Motion Studio's stage behind the user's back. Remove copy on one still sends it away (its dancer
    /// leaves the stage cleanly, MotionStudio.Summon.cs).</summary>
    private void ReleaseSummons()
    {
        var list = _services.Summons.Summoned;
        if (list.Count == 0) return;
        ISummoned[]? mine = null;
        int n = 0;
        for (int i = 0; i < list.Count; i++)
            if (!_motionStudio.OwnsSummon(list[i].Id)) (mine ??= new ISummoned[list.Count])[n++] = list[i];
        for (int i = 0; i < n; i++) mine![i].Release();   // a snapshot: each Release changes the live list
    }

    /// <summary>Pose › Remove copy on a summon (Plugin.Section.Pose.cs RemovePoseCopy): its pose file off (like Reset scene:
    /// before the model goes), then release it. Was it the selection → back to you (the free camera follows). The pickers
    /// are invalidated here at once, not left to ISummons.Changed.</summary>
    private void SendAwaySummon(ISummoned summon)
    {
        var id = summon.Id;
        MmdTakeOff(id.Value, reset: false);
        summon.Release();
        if (_posingCtl.Subject == id) _posingCtl.Select(_services.CombatSnapshot.LocalEntityId);
        OnSummonsChanged();
    }

    /// <summary>From OnPosingChanged: a summon selected before its pose target stood (the camera could not find it yet)
    /// becomes the orbit subject once the target is ready.</summary>
    private void SummonCameraCatchUp()
    {
        var s = _posingCtl.Subject;
        if (_freeCam.Active && SummonIds.IsSummon(s) && _freeCam.Subject != s) _selection.Select(s);
    }

    // ── per frame: a clock add; the 4 Hz text tick only while the window shows ──────────────────────────────────────
    private void TickSummons(float dt)
    {
        _sumClock += dt;
        if (_sumWin is not { IsShown: true }) return;
        _sumTickIn -= dt;
        if (_sumTickIn > 0f) return;
        _sumTickIn = SumTickSec;
        SumUiTick();
    }

    // ── search ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void SumSearch()
    {
        string q = _sumQuery.Trim();
        if (q.Length == 0 || !SumCanSearch) return;
        DetachSumSearch();
        _sumAsked = q;
        _sumFailFor = null;
        _sumScrollReset = true;
        var s = _services.Summons.Search(q);
        if (s == null) { SumSetFind(SumFind.Failed); return; }
        _sumSearch = s;
        s.Changed += _onSumSearchChanged;
        OnSumSearchChanged();   // Cooldown answers at once; Searching otherwise
    }

    private void OnSumSearchChanged()
    {
        var s = _sumSearch;
        if (s == null) return;
        SumSetFind(s.State switch
        {
            SummonSearchState.Searching => SumFind.Searching,
            SummonSearchState.Found => SumFind.Found,
            SummonSearchState.NoneFound => SumFind.NoneFound,
            SummonSearchState.Cooldown => SumFind.Cooldown,
            _ => SumFind.Failed,
        });
        if (s.State != SummonSearchState.Searching) s.Changed -= _onSumSearchChanged;   // answers once
        _sumScrollReset = true;
    }

    private void SumSetFind(SumFind f)
    {
        _sumFind = f;
        _sumTextKey = null;
        SumUiTick();
        _sumWin?.MarkDirty();
    }

    private void DetachSumSearch()
    {
        if (_sumSearch != null) _sumSearch.Changed -= _onSumSearchChanged;
        _sumSearch = null;
    }

    // ── summon ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void SumSummon(SummonMatch m)
    {
        if (!SumCanSummon) return;
        // One-Qeno rule: they are already posed here as a photo copy → select that person, no summon.
        var real = new EntityId((m.CharId << 16) | PlayerUuidType);
        if (_posingCtl.IsPosed(real)) { SumSelect(real, m.Name, SumNote.Already); return; }
        // A summon of them already here is NOT reused (no Unique): this makes another one ("Qeno #2").
        var list = _services.Summons.Summoned;
        var h = _services.Summons.Summon(m.CharId, SumOptions(list.Count));
        if (h == null)
        {
            SumSetNote(list.Count >= SummonOptions.MaxSummons ? SumNote.Full : SumNote.Unavailable, m.Name);
            return;
        }
        _sumPending = h;
        _sumPendingFor = m;
        _sumFailFor = null;
        h.StateChanged += _onSumState;
        OnSumState();   // a build that failed at once answers now
        if (_sumPending != null)
        {
            SyncSummonNumbers();   // Changed may come later: number the new one now, so the note already reads "Qeno #2"
            SumSetNote(SumNote.Loading, SummonName(h.Id, m.Name));
        }
    }

    // Beside you, facing your way: 1.2 m right, 1.2 m left, 2.4 m right… by how many are out (prototype: "placed beside you").
    private SummonOptions SumOptions(int already)
    {
        var o = new SummonOptions { HideReal = true, SceneBound = true };   // no Unique: the same player may come twice
        if (!_services.EntityTransforms.TryGetTransform(_services.CombatSnapshot.LocalEntityId, out var at, out var yaw)) return o;
        float side = already % 2 == 0 ? 1f : -1f, d = SumBesideM * (already / 2 + 1) * side;
        float rad = yaw * (MathF.PI / 180f);   // facing (sin, cos) in XZ; right = (cos, −sin)
        return o with { At = new Position3D(at.X + MathF.Cos(rad) * d, at.Y, at.Z - MathF.Sin(rad) * d), Yaw = yaw };
    }

    private void OnSumState()
    {
        var h = _sumPending;
        if (h == null) return;
        var m = _sumPendingFor;
        switch (h.State)
        {
            case SummonState.Ready:
                DetachSumPending();
                _sumDoneFor = m;
                _sumDoneAt = _sumClock;
                SyncSummonNumbers();
                SumSelect(h.Id, SummonName(h.Id, h.Name.Length > 0 ? h.Name : m?.Name ?? ""), SumNote.Done);
                break;
            case SummonState.Failed:
            case SummonState.Released:
                DetachSumPending();
                if (h.State == SummonState.Failed)
                {
                    _sumFailFor = m;
                    if (!string.IsNullOrEmpty(h.FailReason)) _services.Log.Warning("[PhotoStudio] summon failed: " + h.FailReason);
                    SumSetNote(SumNote.Failed, m?.Name ?? "");
                }
                else SumSetNote(SumNote.None, "");
                break;
        }
    }

    private void DetachSumPending()
    {
        if (_sumPending != null) _sumPending.StateChanged -= _onSumState;
        _sumPending = null;
        _sumPendingFor = null;
    }

    // The same controller path as a picker pick (Plugin.PersonPicker.cs SelectPickedPerson).
    private void SumSelect(EntityId id, string name, SumNote note)
    {
        _posePicker?.Invalidate();
        _lightsPicker?.Invalidate();
        _posingCtl.Select(id);
        _panelWin.MarkDirty();
        SumSetNote(note, name);
    }

    private void SumSetNote(SumNote note, string name)
    {
        _sumNote = note;
        _sumNoteName = name;
        _sumNoteAt = _sumClock;
        _sumTextKey = null;
        SumUiTick();
        _sumWin?.MarkDirty();
    }

    // A summon landed, failed or left (here, Reset scene, scene end): re-list both pickers now, not at the next 1 s read.
    private void OnSummonsChanged()
    {
        SyncSummonNumbers();
        _posePicker?.Invalidate();
        _lightsPicker?.Invalidate();
        _panelWin?.MarkDirty();
        _sumTextKey = null;
        if (_sumWin is { IsShown: true }) { SumUiTick(); _sumWin.MarkDirty(); }
    }

    // ── "Qeno #2": numbers for a player summoned more than once ─────────────────────────────────────────────────────
    private readonly SummonNumbers _sumNumbers = new();
    // Display name per summon id, built once and handed out as the same instance (the picker compares it every 1 s
    // refresh, the free-camera HUD reads it per frame). Cleared when a number may have changed or the language did.
    private readonly Dictionary<long, (string Raw, string Shown)> _sumNames = new();
    private string? _sumNamesFmt;

    // Every live summon of this plugin (Pose's AND Motion Studio's — one Summoned list, one picker). ISummons.Changed only.
    private void SyncSummonNumbers()
    {
        var list = _services.Summons.Summoned;
        _sumNumbers.Begin();
        for (int i = 0; i < list.Count; i++) _sumNumbers.See(list[i].Id.Value, list[i].CharId);
        if (_sumNumbers.End()) _sumNames.Clear();
    }

    /// <summary>The name a summon is shown by: plain, or "Qeno #2" (pz.sum.numbered) while 2+ summons of the player live.</summary>
    private string SummonName(ISummonedInfo s) => SummonName(s.Id, s.Name);

    private string SummonName(EntityId id, string name)
    {
        var fmt = T("pz.sum.numbered");   // a language switch swaps the catalog instance
        if (!ReferenceEquals(fmt, _sumNamesFmt)) { _sumNamesFmt = fmt; _sumNames.Clear(); }
        if (_sumNames.TryGetValue(id.Value, out var c) && c.Raw == name) return c.Shown;
        int n = _sumNumbers.NumberOf(id.Value);
        var shown = n == 0 || name.Length == 0 ? name : _loc.TFormat("pz.sum.numbered", name, n);
        _sumNames[id.Value] = (name, shown);
        return shown;
    }
}
