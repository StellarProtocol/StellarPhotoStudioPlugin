using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio.Posing;

// Pose › PLACE (fw 2.38 IPosePlacement, approved prototype ps-place-person.html): the selected person's placement off their
// anchor, the Remove-copy test, and the target the in-world gizmo reads (Plugin.PosePlace.cs / .PosePlaceGizmo.cs).
internal sealed partial class PosingController
{
    private long _placeResultFor = long.MinValue;

    /// <summary>The selected person's placement (metres off their anchor, clamped by the framework);
    /// <see cref="PosePlacement.None"/> when nothing was opened for them. Reads only — never opens a target.</summary>
    public PosePlacement Placement =>
        _targets.TryGetValue(Subject.Value, out var t) && t.State != PoseTargetState.Released ? t.Placement : PosePlacement.None;

    /// <summary>The last placement answer for the selected person (Full → the PLACE panel's photo-limit note: a copy of you
    /// over the limit leaves your target Ready, so the Person panel's own Full note can't show it).</summary>
    public PoseResult PlaceResult { get; private set; } = PoseResult.Applied;

    /// <summary>The selected person's last move had no photo-member room for the copy (nothing moved).</summary>
    public bool PlaceFull => PlaceResult == PoseResult.Full && _placeResultFor == Subject.Value;

    /// <summary>Moves the selected person to <paramref name="side"/> / <paramref name="forward"/> / <paramref name="height"/>
    /// metres off their anchor. Writes only on a change (a slider or gizmo frame that moved); all-zero on someone never
    /// opened does nothing (no copy is made for "stay where you are"). The first non-zero move makes the copy, like every
    /// control — for you, a copy of you. An Unavailable answer gets the toast once per run of failures, not per drag frame.</summary>
    public PoseResult SetPlacement(float side, float forward, float height)
    {
        var now = Placement;
        if (now.Side == side && now.Forward == forward && now.Height == height) return PoseResult.Applied;
        if (side == 0f && forward == 0f && height == 0f && !_targets.ContainsKey(Subject.Value)) return PoseResult.Applied;
        if (Target() is not { } t) return PoseResult.Unavailable;
        var r = t.SetPlacement(side, forward, height);
        bool repeat = r == PlaceResult && _placeResultFor == Subject.Value;
        PlaceResult = r;
        _placeResultFor = Subject.Value;
        if (!repeat) Report(r);
        AnnouncePosed();   // the copy just made (or a Full / Failed answer) changes the posed count
        return r;
    }

    /// <summary>Remove copy is live: a local copy stands in for the selected person and <c>Reset()</c> would remove it —
    /// another player's copy, an NPC stand-in or the copy of you (fw <c>IPoseTarget.IsCopy</c>). A summon answers false
    /// (it is sent away through ISummoned instead).</summary>
    public bool HasCopy => _targets.TryGetValue(Subject.Value, out var t) && t.IsCopy;

    /// <summary>The live target held for <paramref name="person"/> (null = none opened, or released) — for the gizmo's
    /// "which model / copy is this" key. Never opens one.</summary>
    public IPoseTarget? TargetOf(EntityId person) =>
        _targets.TryGetValue(person.Value, out var t) && t.State != PoseTargetState.Released ? t : null;
}
