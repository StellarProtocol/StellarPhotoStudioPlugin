using System;
using System.Globalization;
using System.Linq.Expressions;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — PLACE MODE (approved prototype _scratch/prototypes/ms-place-copy.html, 2026-12-02 + the user's addendum:
// axis-lettered slider labels, gizmo arrows on the copy's anchor axes). A copy's card move icon (four arrows, replaces the
// old pin) puts THAT copy into Place mode: card outline (.Dancers.cs), the in-world gizmo at its feet (Place/PlaceGizmo.cs, hosted by
// .PlaceInput.cs) and the Place popover beside the card (.PlacePopover.cs). Position + facing ONLY — never bones.
//
// Anchor model (PlaceMath.cs): anchor = the spot + yaw where the copy was added (captured from the model the first time it
// enters Place mode — nothing has moved it before then) or where "To me" last put it (.Move.cs). Offsets Side / Forward /
// Height / Turn are in the anchor's own frame; world = anchor ⊕ offsets, written with the copy's ZModel
// SetAttrGoPosition(Vector3) / SetAttrGoRotation(Quaternion) — the instance by-value methods the old pin used (dump.cs
// 260257 / 260265, no `in` struct), here COMPILED into delegates once (Plugin-Performance-Rules §3: a drag writes every
// frame; Invoke would allocate an object[] + two boxes per call). Same model ⇒ same ECSUid, so a playing copy keeps
// dancing in sync from the new spot; a frozen one re-sends its pose (LastNorm = −1, the 10 Hz frozen re-pose). Writes
// happen only when the value changed (a drag frame that moved, a slider, a chip) — never on an idle frame.
// Placement lives in MpDancer.Place: it lasts while the copy exists and is not saved with the song.
//
// Cloth (decision): MpClothOnDancer is a ONE-FRAME DynamicBone switch-off (.Cloth.cs; only while cloth auto-reset is on,
// default OFF) — the settled cloth is dropped and rebuilt at the new spot. Called on EVERY drag frame it would keep the
// cloth frozen / re-snapping for the whole drag (stiff, flickering skirt) and log every frame. A drag moves the copy a few
// cm per frame, which the Verlet cloth simply follows like walking. So it is called only on a JUMP — one write that moves
// ≥ 0.5 m or turns ≥ 45° (To me, Reset, a chip, a click on a slider track, a fast flick): exactly the cases where the
// old pose would otherwise whip across (PlaceMath.IsJump).
//
// UI cadence: the sliders / readouts show a copy of the offsets refreshed on the 5 Hz live clock (MsLiveHz) while the
// GIZMO drags them; a slider / chip / button updates it at once. Readout strings are rebuilt only when the rounded value
// (cm / whole degrees) changes. 0 B per frame otherwise.
//
// TARGETS (12-02, approved prototype ms-place-camera.html): a COPY (_plD) or the MMD CAMERA BASE (_plCamBase,
// MotionStudio.CameraBase.cs). Both are an MpPlace (anchor ⊕ offsets) with their own ranges and side sign; the popover,
// gizmo and input work on MpPlTarget and write through MpPlaceApplyTarget. One target at a time: entering one leaves the other.
internal sealed partial class MotionStudio
{
    // Anchor ⊕ offsets (Place/PlaceGizmo.cs PlaceState — the shared gizmo edits it) + what was last written to the model.
    private sealed class MpPlace : PlaceState
    {
        public bool Applied;           // LastPos / LastYaw were written to the model
        public V3 LastPos;
        public double LastYaw;
    }

    private const int PlSide = 0, PlFwd = 1, PlUp = 2, PlTurn = 3;

    private MpDancer? _plD;                      // the copy in Place mode; null = off (or the camera base)
    private bool _plCamBase;                     // the camera base is in Place mode (.CameraBase.cs)
    private bool _plErrLogged;

    // compiled ZModel setters (bound once, cold)
    private Action<object, Vector3>? _plSetPos;
    private Action<object, Quaternion>? _plSetRot;
    private bool _plBindTried;

    private bool MpPlaceOn => _plD != null || _plCamBase;
    private MpPlace? MpPlTarget => _plCamBase ? _mpCamPl : _plD?.Place;
    private bool MpPlacing(MpDancer? d) => d != null && d == _plD;
    private static MpPlace MpPlaceOf(MpDancer d) => d.Place ??= new MpPlace();

    // Card move icon "lit" (accent wash): the copy stands away from its anchor.
    private static bool MpPlaceLit(MpDancer? d) =>
        d?.Place is { HasAnchor: true, Off: true };

    private int MpSlotOf(MpDancer d)
    {
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i] == d) return i;
        return -1;
    }

    // ── enter / switch / leave ────────────────────────────────────────────────────────────────────────────────────
    // Card move icon. Same copy again = leave (re-click closes, like the help "?"); another copy = switch.
    private void MpPlaceToggle(int slot, Stellar.Abstractions.Domain.WindowRect at)
    {
        var d = MpDancerAt(slot);
        if (d == null || d.IsYou || d.Model == null) return;
        if (d == _plD) { MpPlaceExit("move icon again"); return; }
        var p = MpPlaceOf(d);
        if (!p.HasAnchor && !MpPlaceCaptureAnchor(d, p))
        {
            MpFail("ms.err.move", MpRowName(slot));
            return;
        }
        bool switching = _plD != null;
        if (MpPlaceOn) MpPlGzEndDrag();
        if (_plCamBase) MpPlaceLeaveCamBase();   // one target at a time: the camera popover closes
        _plD = d;
        _plShDirty = true;
        MpPlaceOpenPopover(at, switching, cam: false);   // .PlacePopover.cs
        MpPlaceFrameOn();                    // gizmo per rendered frame (.PlaceInput.cs → Place/PlaceGizmo.cs)
        MpStageLog($"place: {MpRowName(slot)} (anchor {MpPlF(p.Anchor)} yaw {p.AnchorYaw.ToString("0.#", CultureInfo.InvariantCulture)})");
        MpStatusDirty();
    }

    // ✓ Done / ✕ / Esc / the copy removed / Stop / logout. Placement itself stays on the copy.
    private void MpPlaceExit(string why)
    {
        if (!MpPlaceOn) return;
        MpPlGzEndDrag();
        _plD = null;
        _plCamBase = false;
        MpPlaceFrameOff();       // overlay hidden, shield + free cursor released (.PlaceInput.cs)
        MpPlaceHidePopover();    // .PlacePopover.cs
        MsInfo($"[MpStage] place: left ({why})");
        MpStatusDirty();
    }

    // The model as it stands now = the anchor (cold reflection: the first Place entry of a copy).
    private bool MpPlaceCaptureAnchor(MpDancer d, MpPlace p)
    {
        try
        {
            if (d.Model != null && ApCall(d.Model, "GetAttrGoPosition") is Vector3 pos && ApCall(d.Model, "GetAttrGoRotation") is Quaternion rot)
            {
                MpPlaceSetAnchor(p, pos, rot);
                return true;
            }
        }
        catch (Exception ex) { MpStageLog($"place: anchor read failed {ApMsg(ex)}"); }
        return false;
    }

    // Photo Studio Pose › PLACE (Plugin.PosePlaceGizmo.cs): the facing of a posed model (a copy, NPC stand-in, summon or the
    // copy of you — IPosing.PosedModel) in degrees, the same GoComp read + yaw convention as the anchor capture above. The
    // framework keeps the placement axes (its BaseYaw) to itself, so Photo Studio derives them as this − the target's Yaw.
    // Cold: once per person / copy change, never per frame (ApCall allocates).
    internal bool TryModelYaw(object? model, out double yawDeg)
    {
        yawDeg = 0;
        try
        {
            if (model == null || ApCall(model, "GetAttrGoRotation") is not Quaternion rot) return false;
            yawDeg = MpYawDeg(rot);
            return true;
        }
        catch (Exception ex) { MpStageLog($"place: model yaw read failed {ApMsg(ex)}"); return false; }
    }

    // New anchor, offsets zeroed, and what is on the model right now = this spot (no write needed).
    private static void MpPlaceSetAnchor(MpPlace p, Vector3 pos, Quaternion rot)
    {
        p.HasAnchor = true;
        p.Anchor = new V3(pos.x, pos.y, pos.z);
        p.AnchorYaw = MpYawDeg(rot);
        p.Side = p.Fwd = p.Up = p.Turn = 0;
        p.Applied = true;
        p.LastPos = p.Anchor;
        p.LastYaw = PlaceMath.WrapDeg(p.AnchorYaw);
    }

    // ── apply ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // World = anchor ⊕ offsets → the model, only when it differs from what was last written. 0 B (compiled setters).
    private void MpPlaceApply(MpDancer d)
    {
        var p = d.Place;
        if (p == null || !p.HasAnchor || d.Model == null || !MpPlaceBind()) return;
        var pos = PlaceMath.World(p.Anchor, p.AnchorYaw, p.Side, p.Fwd, p.Up);
        double yaw = PlaceMath.WorldYaw(p.AnchorYaw, p.Turn);
        if (p.Applied && pos.X == p.LastPos.X && pos.Y == p.LastPos.Y && pos.Z == p.LastPos.Z && yaw == p.LastYaw) return;
        var q = PlaceMath.YawRot(yaw);
        try
        {
            _plSetPos!(d.Model, new Vector3((float)pos.X, (float)pos.Y, (float)pos.Z));
            _plSetRot!(d.Model, new Quaternion((float)q.X, (float)q.Y, (float)q.Z, (float)q.W));
        }
        catch (Exception ex)
        {
            if (!_plErrLogged) { _plErrLogged = true; MpStageLog($"place: SetAttrGoPosition/Rotation failed {ApMsg(ex)}"); }
            return;
        }
        bool jump = p.Applied && PlaceMath.IsJump(p.LastPos, p.LastYaw, pos, yaw);
        p.Applied = true; p.LastPos = pos; p.LastYaw = yaw;
        d.LastNorm = -1f;   // frozen: the 10 Hz re-pose sends the held pose again; playing: the drive sends every frame anyway
        if (jump) MpClothOnDancer(d, "place jump");   // see the cloth decision above
    }

    // ZModel.SetAttrGoPosition(Vector3) / SetAttrGoRotation(Quaternion) as `(object m, v) => ((ZModel)m).M(v)` — expression
    // trees bind interop instance methods fine (MotionStudio.ModelShow.cs MpVisBind, CameraGame.cs). Reflection fallback
    // (allocates per call) only if the compile fails, logged.
    private bool MpPlaceBind()
    {
        if (_plSetPos != null && _plSetRot != null) return true;
        if (_plBindTried) return false;
        _plBindTried = true;
        var zm = StellarInterop.FindType("Panda.ZGame.ZModel");
        var mp = zm == null ? null : ApFindMethod(zm, "SetAttrGoPosition", 1, ApInst, "Vector3");
        var mr = zm == null ? null : ApFindMethod(zm, "SetAttrGoRotation", 1, ApInst, "Quaternion");
        if (mp == null || mr == null) { _services.Log.Warning("[MpStage] place: ZModel.SetAttrGoPosition/Rotation not found"); return false; }
        try
        {
            var o = Expression.Parameter(typeof(object), "o");
            var v = Expression.Parameter(typeof(Vector3), "v");
            var r = Expression.Parameter(typeof(Quaternion), "r");
            _plSetPos = Expression.Lambda<Action<object, Vector3>>(Expression.Call(Expression.Convert(o, mp.DeclaringType!), mp, v), o, v).Compile();
            _plSetRot = Expression.Lambda<Action<object, Quaternion>>(Expression.Call(Expression.Convert(o, mr.DeclaringType!), mr, r), o, r).Compile();
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpStage] place: bind failed, using reflection: {ApMsg(ex)}");
            _plSetPos = (m, x) => mp.Invoke(m, new object[] { x });
            _plSetRot = (m, x) => mr.Invoke(m, new object[] { x });
        }
        return true;
    }

    // ── edits (popover + gizmo) ───────────────────────────────────────────────────────────────────────────────────
    // One offset from the popover (slider drag frame / chip): clamped / wrapped, applied, shown at once.
    private void MpPlaceSet(int axis, double v)
    {
        if (MpPlTarget is not { HasAnchor: true } p) return;
        switch (axis)
        {
            case PlSide: p.Side = PlaceMath.Clamp(v, p.SideMax); break;
            case PlFwd:  p.Fwd = PlaceMath.Clamp(v, p.FwdMax); break;
            case PlUp:   p.Up = PlaceMath.Clamp(v, p.UpMax); break;
            default:     p.Turn = PlaceMath.WrapDeg(v); break;
        }
        _plShDirty = true;
        MpPlaceApplyTarget();
    }

    // The target's offsets changed → the copy's model, or the camera base (live from the next camera frame + song.json).
    private void MpPlaceApplyTarget()
    {
        if (_plCamBase) MpCamBaseChanged();
        else if (_plD != null) MpPlaceApply(_plD);
    }

    private void MpPlaceTurnBy(double deg)
    {
        if (MpPlTarget is { HasAnchor: true } p) MpPlaceSet(PlTurn, p.Turn + deg);
    }

    // Face me: toward where you stand. Face camera: toward the camera (cold reads on the click).
    private void MpPlaceFaceMe()
    {
        if (_plD?.Place is not { HasAnchor: true } p || !MpPlayerSpot(out var me, out _, out _)) return;
        MpPlaceFace(p, new V3(me.x, me.y, me.z));
    }

    private void MpPlaceFaceCamera()
    {
        if (_plD?.Place is not { HasAnchor: true } p) return;
        if (MpPlCamera() == null || MpPlCamTr is not { } camTr) return;
        var c = camTr.position;
        MpPlaceFace(p, new V3(c.x, c.y, c.z));
    }

    private void MpPlaceFace(MpPlace p, V3 target)
    {
        var at = p.Pivot;
        if (PlaceMath.YawToward(at, target, out double yaw)) MpPlaceSet(PlTurn, PlaceMath.TurnFor(p.AnchorYaw, yaw));
    }

    // Reset = back to the anchor. To me = the old pin: a new anchor at your spot / facing, offsets zeroed (.Move.cs).
    // Camera base: all four back to 0 (Distance / Zoom / Offset untouched — the CAMERA panel's own Reset does those too).
    private void MpPlaceReset()
    {
        if (MpPlTarget is not { HasAnchor: true } p) return;
        p.Side = p.Fwd = p.Up = p.Turn = 0;
        _plShDirty = true;
        MpPlaceApplyTarget();
    }

    private void MpPlaceToMe()
    {
        var d = _plD;
        if (d == null) return;
        int slot = MpSlotOf(d);
        if (slot > 0) MpMoveCopyHere(slot);
        _plShDirty = true;
    }

    // ── what the popover shows (5 Hz while the gizmo drags; at once otherwise) ────────────────────────────────────
    private readonly double[] _plSh = new double[4];
    private int _plShStep = -1;
    private bool _plShDirty = true, _plShPending;
    private MpPlace? _plShFor;

    // Gizmo drag frames call this instead of setting _plShDirty: the popover catches up on the next 5 Hz step.
    private void MpPlaceGizmoChanged() => _plShPending = true;

    private void MpPlSync()
    {
        if (MpPlTarget is not { } p) return;
        int step = (int)(MpNow * MsLiveHz);
        if (!_plShDirty && _plShFor == p && !(_plShPending && step != _plShStep)) return;
        _plShDirty = _plShPending = false;
        _plShFor = p;
        _plShStep = step;
        _plSh[PlSide] = p.Side; _plSh[PlFwd] = p.Fwd; _plSh[PlUp] = p.Up; _plSh[PlTurn] = p.Turn;
    }

    private float MpPlShown(int axis)
    {
        MpPlSync();
        return (float)_plSh[axis];
    }

    // Readouts "+1.20 m" / "-0.60 m" / "0.00 m" / "+45°": rebuilt only when the rounded value or the language changes.
    private readonly string[] _plTxt = { "", "", "", "" };
    private readonly long[] _plTxtKey = { long.MinValue, long.MinValue, long.MinValue, long.MinValue };

    private string MpPlReadout(int axis)
    {
        MpPlSync();
        double v = _plSh[axis];
        long k = axis == PlTurn ? (long)Math.Round(v) : (long)Math.Round(v * 100.0);
        long key = (k << 8) ^ (_msLangGen & 0xff);
        if (key == _plTxtKey[axis]) return _plTxt[axis];
        _plTxtKey[axis] = key;
        string sign = k > 0 ? "+" : k < 0 ? "-" : "";   // ASCII minus: U+2212 isn't trusted in the game font
        string num = axis == PlTurn
            ? sign + Math.Abs(k).ToString(CultureInfo.InvariantCulture)
            : sign + (Math.Abs(k) / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
        return _plTxt[axis] = LF(axis == PlTurn ? "ms.place.deg" : "ms.place.m", num);
    }

    private static string MpPlF(V3 v) => string.Format(CultureInfo.InvariantCulture, "({0:0.00}, {1:0.00}, {2:0.00})", v.X, v.Y, v.Z);
}
