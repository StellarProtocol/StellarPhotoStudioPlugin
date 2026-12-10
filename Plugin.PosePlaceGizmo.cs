using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Pose › PLACE "Move in world" (approved prototype ps-place-person.html): the shared in-world place gizmo
// (MotionStudio\Place\PlaceGizmo.cs — the very handles of Motion Studio's Place mode) on the SELECTED person: the point
// slides them on the ground (Shift = up / down), the X / Z arrows move along their anchor's side / forward, the Y arrow up,
// the yellow ring turns them (Ctrl = 15° steps). A drag writes IPoseTarget.SetPlacement / Yaw through PosingController
// (only on a change); the first move of someone not posed makes their copy, of you a copy of you — like the sliders.
//
// Shown only while ALL hold: the chip is on, the Photo Studio panel shows the Pose section, a person is selected and
// posable (not Failed / Full; Loading is fine — the real person stands where the copy will), in the world, not capturing a
// photo, and no Stellar-window hide is on (Photo Studio's own Hide Stellar UI = StellarOverlay; Motion Studio's camera
// Hide HUD = StellarHud). Left-drag on empty space is never ours (the game camera turns); the free camera treats a handle
// under the pointer as one of our windows (Plugin.FreeCam.cs PointerOverOwnWindow), so a handle press never picks a
// person or orbits. FrontWindowBlocks / input shield / free cursor: PlaceGizmo.Input.cs.
//
// Where they stand: the framework knows the anchor but exposes only the model's position (IPosing.TryGetVisiblePosition —
// alloc-free, per frame) and the placement, so anchor = visible − placement along the anchor axes. The axes are the facing
// the person had when first posed (fw PoseSubject.BaseYaw, not exposed): read ONCE per copy (the model's GoComp facing via
// Motion Studio's TryModelYaw) minus the target's Yaw. Before a copy exists (you posed live, someone not posed yet, a copy
// still loading) the live entity's transform is both the anchor and the facing (IEntityTransforms, per frame, no alloc).
//
// Cost: nothing while the chip is off or the gizmo can't show (the frame source is detached on the ~30 Hz plugin tick).
// While shown: one rendered-frame callback on Motion Studio's CameraManager.LateUpdate postfix (fallback IFramework.Update),
// a handful of bool / dictionary reads, one visible-position read, the gizmo's own 0-B frame. The window is marked dirty
// on the 5 Hz readout step while a handle drags, not per frame.
public sealed partial class Plugin
{
    private const VisibilityLayers PlaceGizmoHideLayers = VisibilityLayers.StellarOverlay | VisibilityLayers.StellarHud;

    private PlaceGizmo? _pzGz;
    private readonly PlaceState _pzPl = new() { SideMax = PlaceMaxM, FwdMax = PlaceMaxM, UpMax = PlaceMaxM };
    private bool _pzWorld, _pzLate, _pzUpd, _pzBlocked;
    private Action? _pzFrameFn;
    private Action<float>? _pzUpdFn;
    private int _pzDirtyStep = -1;
    // The facing the placement axes run along, per copy: (person, target, copy?, state) → base yaw (model facing − Yaw).
    private long _pzKeyId = long.MinValue;
    private IPoseTarget? _pzKeyT;
    private bool _pzKeyCopy;
    private PoseTargetState _pzKeyState;
    private double _pzBaseYaw;

    private PlaceGizmo PzGz => _pzGz ??= new PlaceGizmo(_services, "stellar_ps_pose_place", "[PhotoStudio] place:")
    {
        Changed = PlaceGizmoChanged,
        DragEnded = PlaceGizmoDragEnded,
    };

    private bool PlaceGizmoWanted() =>
        _pzWorld && _panelWin.IsShown && _settings.Section == StudioSections.Pose && InWorld() && _posingCtl.Available
        && !_posingCtl.Failed && !_posingCtl.Full && !Capturing && !_overlayHidden
        && (_services.SceneVisibility.Hidden & PlaceGizmoHideLayers) == 0;

    /// <summary>From TickPosing (every plugin tick): attaches / detaches the per-frame callback as the show rules change, so
    /// nothing runs per frame while the gizmo can't show. Cheap bool reads otherwise.</summary>
    private void PlaceGizmoSync()
    {
        bool want = PlaceGizmoWanted();
        if (want == (_pzLate || _pzUpd)) return;
        if (!want) { PlaceGizmoOff(); return; }
        PzGz.Arm();   // the chip click's button is still down: not a press on a handle
        _pzFrameFn ??= PlaceGizmoFrame;
        if (_motionStudio.LateFrameAttach(_pzFrameFn)) { _pzLate = true; return; }
        _pzUpdFn ??= _ => PlaceGizmoFrame();
        _services.Framework.Update += _pzUpdFn;
        _pzUpd = true;
    }

    private void PlaceGizmoOff()
    {
        if (_pzLate) { _motionStudio.LateFrameDetach(); _pzLate = false; }
        if (_pzUpd && _pzUpdFn != null) { try { _services.Framework.Update -= _pzUpdFn; } catch { } }
        _pzUpd = false;
        _pzGz?.Hide();
    }

    private void PlaceGizmoDispose()
    {
        PlaceGizmoOff();
        _pzGz?.Destroy();
        _pzGz = null;
    }

    // Per rendered frame while attached. The show rules are re-read here too, so a photo capture or a hide hides the
    // handles on the very frame it starts, not on the next tick.
    private void PlaceGizmoFrame()
    {
        var cam = PlaceGizmoWanted() && PlaceGizmoTrack() ? PzGz.Camera() : null;
        if (cam == null) { _pzGz?.Hide(); return; }
        _pzGz!.Frame(cam, _pzPl, camMarker: false, Menu.MenuAccent);
    }

    // _pzPl ← the selected person now. A drag owns the state (anchor frozen at the press, offsets written by the handles).
    private bool PlaceGizmoTrack()
    {
        if (_pzGz is { Dragging: true }) return true;
        var id = _posingCtl.Subject;
        if (id.IsNone) return false;
        var pl = _posingCtl.Placement;
        double turn = _posingCtl.State.Yaw;
        if (!PlacePosedAnchor(id, pl, out var anchor, out var baseYaw))
        {
            // No copy yet: the real person stands on the anchor (a loading copy appears there), turned by the panel's Yaw.
            if (!_services.EntityTransforms.TryGetTransform(id, out var ep, out var eyaw)) return false;   // a summon not ready yet / out of range
            anchor = new V3(ep.X, ep.Y, ep.Z);
            baseYaw = PlaceMath.WrapDeg(eyaw - turn);
        }
        _pzPl.HasAnchor = true;
        _pzPl.Anchor = anchor;
        _pzPl.AnchorYaw = baseYaw;
        _pzPl.Side = pl.Side; _pzPl.Fwd = pl.Forward; _pzPl.Up = pl.Height; _pzPl.Turn = turn;
        return true;
    }

    // A posed model (copy / stand-in / summon / copy of you): anchor = where it stands now − its placement along the anchor
    // axes. Alloc-free (visible position) + the cached base yaw. Shared with Sync position (Plugin.PoseSync.cs).
    private bool PlacePosedAnchor(EntityId id, PosePlacement pl, out V3 anchor, out double baseYaw)
    {
        anchor = default;
        baseYaw = 0;
        if (!_services.Posing.TryGetVisiblePosition(id, out var vp)) return false;
        baseYaw = PlaceBaseYaw(id);
        anchor = new V3(vp.X, vp.Y, vp.Z) - PlaceMath.World(default, baseYaw, pl.Side, pl.Forward, pl.Height);
        return true;
    }

    // The posed model's placement axes: read once per (person, target, copy?, state) — cold reflection in Motion Studio's
    // TryModelYaw; the model faces base + Yaw, so base = facing − Yaw. Fallback: the entity's facing − Yaw, else 0.
    private double PlaceBaseYaw(EntityId id)
    {
        var t = _posingCtl.TargetOf(id);
        bool copy = t?.IsCopy ?? false;
        var state = t?.State ?? PoseTargetState.Idle;
        if (id.Value == _pzKeyId && ReferenceEquals(t, _pzKeyT) && copy == _pzKeyCopy && state == _pzKeyState) return _pzBaseYaw;
        _pzKeyId = id.Value; _pzKeyT = t; _pzKeyCopy = copy; _pzKeyState = state;
        double yaw = t?.Yaw ?? 0f;
        if (_motionStudio.TryModelYaw(_services.Posing.PosedModel(id), out var facing)) _pzBaseYaw = PlaceMath.WrapDeg(facing - yaw);
        else if (_services.EntityTransforms.TryGetTransform(id, out _, out var eyaw)) _pzBaseYaw = PlaceMath.WrapDeg(eyaw - yaw);
        else
        {
            _pzBaseYaw = 0;
            _services.Log.Warning("[PhotoStudio] place: couldn't read the person's facing — gizmo arrows use world axes");
        }
        return _pzBaseYaw;
    }

    // A drag frame moved the handles: placement (SetPlacement writes only on a change) and turn. A Full / Unavailable answer
    // stops placement writes for the rest of this drag (the note / toast says why) instead of retrying every frame.
    private void PlaceGizmoChanged()
    {
        var p = _pzPl;
        if (!_pzBlocked)
        {
            var r = _posingCtl.SetPlacement((float)p.Side, (float)p.Fwd, (float)p.Up);
            if (r is PoseResult.Full or PoseResult.Unavailable) _pzBlocked = true;
            MmdFollowCopyOfYou();   // Plugin.MmdPose.cs — one count check per drag frame unless a pose file is worn
        }
        float turn = (float)p.Turn;
        if (turn != _posingCtl.State.Yaw) _posingCtl.SetYaw(turn);
        int step = (int)(UnityEngine.Time.unscaledTime * PlaceLiveHz);
        if (step != _pzDirtyStep) { _pzDirtyStep = step; _panelWin.MarkDirty(); }   // sliders follow on the 5 Hz step
    }

    private void PlaceGizmoDragEnded()
    {
        _pzBlocked = false;
        PlaceShowNow();
        _panelWin.MarkDirty();   // the final values at once
    }
}
