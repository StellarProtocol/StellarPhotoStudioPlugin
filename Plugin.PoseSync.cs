using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Pose › PLACE "Sync position" (approved prototype _scratch\prototypes\ps-sync-position.html, option A, 2026-12-10): a
// Neutral 28 px pill in the PLACE footer between the spacer and Reset place —
//   [Move in world] … [Sync position] [Reset place] [?]
// shown ONLY for another nearby PLAYER whose photo copy is Ready (not you / the copy of you, an NPC stand-in, a summon, or
// someone not posed yet: then the footer is exactly the old one — the pill sits in a Conditional with no Else, which
// toggles its whole container, so no gap is left behind).
// A press is ONE sync, not a live follow: the copy goes to where the real player stands NOW and turns to their facing.
// Only Place (X / Z / Y) and Turn are rewritten; pose, expression and look stay. The real player is hidden on our screen
// only, so its entity still moves and IEntityTransforms still reads it.
// Maths: the anchor + its axes are derived exactly like the gizmo's (Plugin.PosePlaceGizmo.cs PlacePosedAnchor: the
// framework doesn't expose them), then PlaceMath.PlacementFor inverts World / WorldYaw.
// Can't sync (the real player left / isn't loaded, or an axis would pass the framework's ±50 m clamp) → the pill is
// disabled and a muted note "<Name> is out of range. Can't sync." sits under the footer, only while it applies.
// Cost: a ~4 Hz poll from TickPosing while the panel shows the Pose section (one entity-transform read + one alloc-free
// visible-position read; the base yaw is the gizmo's cached one); the window is marked dirty only when the shown / can-sync
// state flips. Nothing per frame, and nothing at all for You / NPCs / summons beyond three dictionary reads.
public sealed partial class Plugin
{
    private const float PlaceSyncHz = 4f;
    // Bold 13 ≈ 7.5 px / Latin char: en "Sync position" ≈ 95, fil "I-sync ang lugar" ≈ 104. The footer also holds the
    // 106 px chip, Reset place (136 + padding) and "?", so this box is kept as narrow as the labels allow.
    private const float PlaceSyncLabelW = 112f;

    private bool _pzSyncShown, _pzSyncOk;
    private long _pzSyncFor = long.MinValue;
    private int _pzSyncStep = -1;
    private string _pzFarTxt = "";
    private string? _pzFarName, _pzFarFmt;

    /// <summary>The footer pill (inside a Conditional — a fixed MaxWidth keeps the bubble from capping itself at the
    /// 100 px default, WindowBuilder-Patterns "MaxWidth = 0 Bubble directly in a ConditionalElement").</summary>
    private HudElement PlaceSyncPill()
    {
        float w = PlaceSyncLabelW + 2f * PillPadX;
        var pill = (BubbleElement)Pill(PillKind.Neutral, "pz.place.sync", SyncPlace, PlaceSyncLabelW, enabled: PlaceSyncOk)
            with { MaxWidth = w };
        return new ConditionalElement(PlaceSyncApplies, new CellElement(pill, Width: w));
    }

    /// <summary>The "out of range" note under the footer (only while it applies).</summary>
    private HudElement PlaceSyncNote() => new ConditionalElement(() => PlaceSyncApplies() && !PlaceSyncOk(), NoteLine(PlaceSyncFarText));

    // Another player's copy, made and ready. Three dictionary reads — cheap enough for every refresh.
    private bool PlaceSyncApplies() =>
        _posingCtl.Person?.Kind == PersonKind.Player && !_posingCtl.SubjectIsSelf && _posingCtl.HasCopy
        && _posingCtl.TargetState == PoseTargetState.Ready;

    // The last poll's answer; a newly selected person is evaluated at once (no stale state from the previous one).
    private bool PlaceSyncOk()
    {
        if (_pzSyncFor != _posingCtl.Subject.Value) PlaceSyncEval();
        return _pzSyncOk;
    }

    private void PlaceSyncEval()
    {
        _pzSyncFor = _posingCtl.Subject.Value;
        _pzSyncShown = PlaceSyncApplies();
        _pzSyncOk = _pzSyncShown && PlaceSyncTarget(out _, out _, out _, out _);
    }

    /// <summary>From TickPosing while the panel is shown: re-checks at ~4 Hz on the Pose section only, marks the window
    /// dirty only when the pill appears / goes or its enabled state flips (the panel redraws on MarkDirty, not per frame).</summary>
    private void PlaceSyncPoll()
    {
        if (_settings.Section != StudioSections.Pose) return;
        int step = (int)(UnityEngine.Time.unscaledTime * PlaceSyncHz);
        if (step == _pzSyncStep) return;
        _pzSyncStep = step;
        bool shown = _pzSyncShown, ok = _pzSyncOk;
        long was = _pzSyncFor;
        PlaceSyncEval();
        if (_pzSyncShown != shown || _pzSyncOk != ok || _pzSyncFor != was) _panelWin.MarkDirty();
    }

    // Where the copy has to go: the real player's spot + facing, measured in the copy's anchor frame. False when the real
    // player can't be read, the copy's position can't be read, or an axis is beyond the framework clamp.
    private bool PlaceSyncTarget(out float side, out float fwd, out float up, out float turn)
    {
        side = fwd = up = turn = 0f;
        var id = _posingCtl.Subject;
        if (id.IsNone || !_services.EntityTransforms.TryGetTransform(id, out var rp, out var ryaw)) return false;
        if (!PlacePosedAnchor(id, _posingCtl.Placement, out var anchor, out var baseYaw)) return false;   // Plugin.PosePlaceGizmo.cs
        if (!PlaceMath.PlacementFor(anchor, baseYaw, new V3(rp.X, rp.Y, rp.Z), ryaw, PlaceMaxM,
                out var s, out var f, out var u, out var t)) return false;
        side = (float)s; fwd = (float)f; up = (float)u; turn = (float)t;
        return true;
    }

    // The press: one sync. Re-reads everything now (the poll may be up to 250 ms old); if the player just walked out of
    // range, the pill / note catch up instead.
    private void SyncPlace()
    {
        if (!PlaceSyncApplies()) return;
        if (PlaceSyncTarget(out var side, out var fwd, out var up, out var turn))
        {
            _posingCtl.SetPlacement(side, fwd, up);
            if (turn != _posingCtl.State.Yaw) _posingCtl.SetYaw(turn);
            PlaceShowNow();   // Plugin.PosePlace.cs — sliders / readouts show the new values at once
        }
        else _pzSyncOk = false;
        _panelWin.MarkDirty();
    }

    // "<Name> is out of range. Can't sync." — rebuilt only when the name or the language changes. The note is TMP rich
    // text, so the name is escaped like the picker rows.
    private string PlaceSyncFarText()
    {
        string name = _posingCtl.Person?.Name ?? "";
        string fmt = T("pz.place.syncFar");
        if (ReferenceEquals(name, _pzFarName) && ReferenceEquals(fmt, _pzFarFmt)) return _pzFarTxt;
        _pzFarName = name;
        _pzFarFmt = fmt;
        return _pzFarTxt = _loc.TFormat("pz.place.syncFar", name.Length > 0 ? EscapePickerName(name) : T("pz.kind.player"));
    }
}
