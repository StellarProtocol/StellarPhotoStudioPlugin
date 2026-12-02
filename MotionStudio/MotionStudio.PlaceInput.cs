using System;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Stellar.PhotoStudio;

// Motion Studio Place mode — the per-frame loop, hover / press / drag on the gizmo (.PlaceGizmo.cs). Same input rules as the
// Experiment Pose Editor's validated Move gizmo (Plugin.PoseEditor.Input.cs / GizmoDrag.cs, fix/raid-perf d945382):
//
// Cadence: once per RENDERED frame from the shared CameraManager.LateUpdate postfix (.FrameHook.cs) — the camera has moved
// for this frame, so the handles sit on the copy with no lag; fallback IFramework.Update if the hook can't install. Runs
// only while Place mode is on (the postfix is one static null check otherwise).
// Reads: UnityEngine.Input directly (mousePosition is y-UP = WorldToScreenPoint / PointerEventData domain; the framework's
// IInputGateway pointer is y-DOWN). Press / Esc edges come from the LEVEL against our own last read, so the fallback tick
// can't lose one. Only the LEFT button is read: right-drag stays the game's camera. A LOCKED cursor (camera mode) never
// hovers or presses.
// Click vs drag: a press only arms; the drag goes live after PlClickPx and then re-solves every frame from the press
// snapshot (no drift). A click that doesn't move changes nothing.
//   point  plain: pointer ray ∩ the horizontal plane at the copy's feet at press → Side / Forward (PlaceMath.ToOffsets of
//          the world delta). Shift: up / down by metres-per-pixel at the copy's depth → Height. Shift pressed / released
//          mid-drag re-bases the snapshot at the current pointer, so the copy never jumps.
//   arrow  closest point of the pointer ray on the line pivot + t·axis (GizmoMath.LineParam) → ONLY that arrow's offset.
//   ring   Turn = press + θ, θ from the screen sweep (sign calibrated at go-live) or a tangent drag when edge-on; Ctrl
//          held = 15° steps.
// Keeping the game out of a drag (KB Harmony-Rewired-Input-Patching.md, ECS-Animation-Rukhanka.md Pose Editor):
//   • a free cursor while the gizmo is up: Z.UIMgr:AddShowMouseView (the game's own panel route — keyed, so a duplicate
//     Add / missing Remove are harmless); edge-triggered, released on every hide path;
//   • the framework IInputShield held while a handle is under the pointer AND for the whole drag — armed on HOVER, before
//     the press (the arm-before-press rule): no basic attack / camera / keys reach the game from a handle press;
//   • FrontWindowBlocks rule for our own hit-test: a handle under a Stellar window doesn't hover / press — an
//     EventSystem.RaycastAll whose TOPMOST hit sorts at or above 32749 is a Stellar window in front (raycast only when a
//     handle is under the pointer and the pointer moved; RaycastAll walks every canvas).
// 0 B per frame: struct math, cached PointerEventData + Il2Cpp hit list, Ray is a struct.
internal sealed partial class MotionStudio
{
    private const float PlClickPx = 4f;
    private const string PlMouseAddLua = "pcall(function() local m = Z.UIMgr if m then m:AddShowMouseView('stellar_ps_place') end end)";
    private const string PlMouseRemoveLua = "pcall(function() local m = Z.UIMgr if m then m:RemoveShowMouseView('stellar_ps_place') end end)";

    private bool _plLateOn, _plUpdSub, _plMouseOn, _plLmbPrev = true, _plEscPrev = true, _plLive;
    private Action<float>? _plUpd;
    private IInputShieldHandle? _plShield;
    private Vector3 _plPressAt, _plMouseLast;
    private int _plSeg;
    // drag snapshot
    private double _plS0, _plF0, _plU0, _plT0, _plLineT0, _plMppPress, _plAcc, _plPrevA, _plTx, _plTy;
    private V3 _plGround0, _plLineP, _plLineA;
    private bool _plShiftMode, _plTangent;
    private int _plSign;
    private float _plSx, _plSy;
    // FrontWindowBlocks guard
    private PointerEventData? _plPed;
    private IntPtr _plPedEs;
    private Il2CppSystem.Collections.Generic.List<RaycastResult>? _plHits;
    private Vector3 _plBlockAt = new(float.NaN, 0f, 0f);
    private bool _plBlocked;

    // ── frame source ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPlaceFrameOn()
    {
        _plLmbPrev = _plEscPrev = true;   // a button already down at entry (the click on the move icon) is not a press
        if (_plLateOn || _plUpdSub) return;
        if (MpLateInstallHook()) { _plLateOn = true; MpLateSync(); return; }
        _plUpd ??= _ => MpPlaceFrame();
        _services.Framework.Update += _plUpd;
        _plUpdSub = true;
    }

    private void MpPlaceFrameOff()
    {
        if (_plLateOn) { _plLateOn = false; MpLateSync(); }
        if (_plUpdSub && _plUpd != null) { try { _services.Framework.Update -= _plUpd; } catch { } }
        _plUpdSub = false;
        MpPlHideNow();
    }

    private void MpPlHideNow()
    {
        MpPlGzEndDrag();
        _plHover = -1;
        MpPlShieldOff();
        MpPlMouse(false);
        MpPlGzShow(false);
    }

    // Dispose: Place mode off + the overlay destroyed.
    private void MpPlaceDispose()
    {
        MpPlaceExit("dispose");
        MpPlaceFrameOff();
        MpPlGzDestroy();
    }

    // ── per rendered frame while Place mode is on ─────────────────────────────────────────────────────────────────
    private void MpPlaceFrame()
    {
        if (!MpPlaceOn) { MpPlaceFrameOff(); return; }
        bool esc = Input.GetKey(KeyCode.Escape), escDown = esc && !_plEscPrev;
        _plEscPrev = esc;
        if (escDown && MpPlacePopShown) { MpPlaceExit("Esc"); return; }
        var p = MpPlTarget;
        // Hide HUD (clean shots), loading screens, outside the world, popover hidden (ShouldRender): no gizmo. The camera
        // base needs no model (it isn't one).
        bool have = p is { HasAnchor: true } && (_plCamBase || _plD?.Model != null);
        var cam = have && !_mpCamHudHidden && MpPlacePopShown && MpInWorld() ? MpPlCamera() : null;
        if (cam == null || p == null) { MpPlHideNow(); return; }
        if (_plRoot == null) { MpPlGzBuild(); if (_plRoot == null) return; }
        var fw = _services.Framework;
        _plUiScale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        MpPlGzShow(true);
        MpPlMouse(true);
        MpPlGzGeometry(cam, p);
        MpPlInput(cam, p);
        MpPlGzApply();
    }

    private void MpPlInput(Camera cam, MpPlace p)
    {
        var mouse = Input.mousePosition;
        bool lmb = Input.GetMouseButton(0);
        bool free = Cursor.lockState != CursorLockMode.Locked;
        if (_plDrag >= 0)
        {
            if (!lmb || !free) MpPlGzEndDrag();
            else if (!_plLive)
            {
                float px = mouse.x - _plPressAt.x, py = mouse.y - _plPressAt.y;
                if (px * px + py * py >= PlClickPx * PlClickPx) MpPlGoLive(cam, p, mouse);
            }
            else
            {
                bool shift = _plDrag == PlHPoint && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
                if (_plDrag == PlHPoint && shift != _plShiftMode) MpPlRebase(cam, p, mouse, shift);
                else if (mouse.x != _plMouseLast.x || mouse.y != _plMouseLast.y || _plDrag == PlHRing) MpPlDragTo(cam, p, mouse);
                _plMouseLast = mouse;
            }
            _plLmbPrev = lmb;
            return;
        }
        int hover = free && _plGeoOk ? MpPlHitTest(mouse) : -1;
        _plHover = hover;
        if (hover >= 0) MpPlShieldOn(); else MpPlShieldOff();
        if (lmb && !_plLmbPrev && hover >= 0)
        {
            _plDrag = hover;
            _plPressAt = _plMouseLast = mouse;
            _plLive = false;
        }
        _plLmbPrev = lmb;
    }

    // Point (inside its disc) → arrows → ring, nearest within PlHitPx; nothing under a Stellar window. 0 B.
    private int MpPlHitTest(Vector3 mouse)
    {
        float mx = mouse.x, my = mouse.y;
        float ptR = (_plCamBase ? PlCamPx * 0.4f : PlPtOutPx * 0.5f) * _plUiScale * (_plHover == PlHPoint ? PlPtHot : 1f) + 3f;
        float px = mx - _plCx, py = my - _plCy;
        int hit = -1;
        if (px * px + py * py <= ptR * ptR) hit = PlHPoint;
        else
        {
            float lim = PlHitPx * Math.Max(1f, _plUiScale), best = lim * lim;
            for (int a = 0; a < 3; a++)
            {
                int i = PlShaft + a;
                if (!_plOn[i]) continue;
                // the whole arrow to its tip (the head is the end of the line pivot → tip)
                float d2 = GizmoMath.SegDist2(mx, my, _plX0[PlHead + a], _plY0[PlHead + a], _plX1[PlHead + a], _plY1[PlHead + a]);
                if (d2 <= best) { best = d2; hit = PlHX + a; }
            }
            if (hit < 0)
                for (int s = 0; s < GizmoMath.RingSegs; s++)
                {
                    if (!_plOn[PlRing + s]) continue;
                    float d2 = GizmoMath.SegDist2(mx, my, _plX0[PlRing + s], _plY0[PlRing + s], _plX1[PlRing + s], _plY1[PlRing + s]);
                    if (d2 <= best) { best = d2; hit = PlHRing; _plSeg = s; }
                }
        }
        if (hit >= 0 && MpPlOverStellarWindow(mouse)) hit = -1;
        return hit;
    }

    // ── drag ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPlGoLive(Camera cam, MpPlace p, Vector3 mouse)
    {
        if (!MpPlSnapshot(cam, p, _plPressAt)) { MpPlGzEndDrag(); return; }
        _plLive = true;
        MpPlDragTo(cam, p, mouse);
        _plMouseLast = mouse;
    }

    // Shift changed during a point drag: start over from here with the other mode.
    private void MpPlRebase(Camera cam, MpPlace p, Vector3 mouse, bool shift)
    {
        _plPressAt = mouse;
        if (!MpPlSnapshot(cam, p, mouse, shift)) MpPlGzEndDrag();
    }

    private bool MpPlSnapshot(Camera cam, MpPlace p, Vector3 at, bool? shift = null)
    {
        _plS0 = p.Side; _plF0 = p.Fwd; _plU0 = p.Up; _plT0 = p.Turn;
        var pivot = p.Pivot;
        switch (_plDrag)
        {
            case PlHPoint:
                _plShiftMode = shift ?? (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift));
                _plMppPress = _plMpp;
                if (_plShiftMode) return _plMppPress > 0;
                _plLineP = pivot;   // ground plane height = the copy's feet now
                return MpPlRay(cam, at, out var o, out var dir) && GizmoMath.RayPlane(o, dir, pivot, PlaceMath.Up, out _plGround0);
            case PlHRing:
            {
                var cp = _plCamTr != null ? _plCamTr.position : Vector3.zero;
                var view = (pivot - new V3(cp.x, cp.y, cp.z)).Norm();
                var k = PlaceMath.Up;
                _plSign = Math.Abs(V3.Dot(k, view)) < GizmoMath.EdgeOnCos ? 0 : GizmoMath.SweepSign(_plPr, pivot, k, _plRingR);
                _plTangent = _plSign == 0;
                if (_plTangent && !GizmoMath.TangentPx(_plPr, pivot, k, _plRingR, GizmoMath.SegPhi(_plSeg), out _plTx, out _plTy)) return false;
                _plSx = _plCx; _plSy = _plCy;
                _plPrevA = Math.Atan2(at.y - _plSy, at.x - _plSx);
                _plAcc = 0;
                return true;
            }
            default:   // arrows: the anchor axis line through the copy's feet
                _plLineP = pivot;
                _plLineA = _plAxis[_plDrag];
                return MpPlLineT(cam, at, out _plLineT0);
        }
    }

    // One drag frame, from the snapshot. A copy's model is written only when the value changed (MpPlaceApply compares); the
    // camera base just recomputes its two cached fields (MpCamBaseChanged). Clamps = the TARGET's ranges.
    private void MpPlDragTo(Camera cam, MpPlace p, Vector3 mouse)
    {
        switch (_plDrag)
        {
            case PlHPoint when _plShiftMode:
                p.Up = PlaceMath.Clamp(_plU0 + (mouse.y - _plPressAt.y) * _plMppPress, p.UpMax);
                break;
            case PlHPoint:
            {
                if (!MpPlRay(cam, mouse, out var o, out var dir)
                    || !GizmoMath.RayPlane(o, dir, _plLineP, PlaceMath.Up, out var g)) return;   // above the horizon: hold
                PlaceMath.ToOffsets(g - _plGround0, p.AnchorYaw, p.SideSign, out double ds, out double df);
                p.Side = PlaceMath.Clamp(_plS0 + ds, p.SideMax);
                p.Fwd = PlaceMath.Clamp(_plF0 + df, p.FwdMax);
                break;
            }
            case PlHRing:
            {
                double th = MpPlAngle(mouse) * 180.0 / Math.PI;
                bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
                double t = PlaceMath.WrapDeg(_plT0 + th);
                p.Turn = ctrl ? PlaceMath.SnapDeg(t) : t;
                break;
            }
            default:
            {
                if (!MpPlLineT(cam, mouse, out double t)) return;   // pointer ray along the line / behind: hold
                double dt = t - _plLineT0;
                if (_plDrag == PlHX) p.Side = PlaceMath.Clamp(_plS0 + dt, p.SideMax);   // the arrow IS the (signed) side axis
                else if (_plDrag == PlHZ) p.Fwd = PlaceMath.Clamp(_plF0 + dt, p.FwdMax);
                else p.Up = PlaceMath.Clamp(_plU0 + dt, p.UpMax);
                break;
            }
        }
        MpPlaceApplyTarget();
        MpPlaceGizmoChanged();   // the popover follows on the 5 Hz step
    }

    // θ (radians) about world up since the press: sweep = Σ wrapped Δatan2 round the pivot × the calibrated sign (several
    // turns accumulate); tangent = the pointer's movement along the ring's screen tangent.
    private double MpPlAngle(Vector3 mouse)
    {
        if (_plTangent)
        {
            double t2 = _plTx * _plTx + _plTy * _plTy;
            return t2 < 1.0 ? 0.0 : ((mouse.x - _plPressAt.x) * _plTx + (mouse.y - _plPressAt.y) * _plTy) / t2;
        }
        double a = Math.Atan2(mouse.y - _plSy, mouse.x - _plSx);
        _plAcc += GizmoMath.WrapPi(a - _plPrevA);
        _plPrevA = a;
        return _plSign * _plAcc;
    }

    private bool MpPlLineT(Camera cam, Vector3 mouse, out double t)
    {
        t = 0;
        return MpPlRay(cam, mouse, out var o, out var dir) && GizmoMath.LineParam(_plLineP, _plLineA, o, dir, out t);
    }

    private static bool MpPlRay(Camera cam, Vector3 mouse, out V3 o, out V3 dir)
    {
        var ray = cam.ScreenPointToRay(new Vector3(mouse.x, mouse.y, 0f));
        Vector3 ro = ray.origin, rd = ray.direction;
        o = new V3(ro.x, ro.y, ro.z);
        dir = new V3(rd.x, rd.y, rd.z).Norm();
        return dir.Len > 0.5;
    }

    private void MpPlGzEndDrag()
    {
        if (_plDrag < 0) return;
        _plDrag = -1;
        _plLive = false;
        _plLmbPrev = true;   // the release frame must not read as a fresh press
        _plShDirty = true;   // the popover shows the final values at once
    }

    // ── FrontWindowBlocks for our hit-test ────────────────────────────────────────────────────────────────────────
    private bool MpPlOverStellarWindow(Vector3 mouse)
    {
        if (mouse.x == _plBlockAt.x && mouse.y == _plBlockAt.y) return _plBlocked;
        _plBlockAt = mouse;
        _plBlocked = false;
        try
        {
            var es = EventSystem.current;
            if (es == null) return false;
            if (_plPed == null || _plPedEs != es.Pointer) { _plPed = new PointerEventData(es); _plPedEs = es.Pointer; }
            _plPed.position = new Vector2(mouse.x, mouse.y);   // y-UP, as RaycastAll wants
            _plHits ??= new Il2CppSystem.Collections.Generic.List<RaycastResult>();
            _plHits.Clear();
            es.RaycastAll(_plPed, _plHits);
            _plBlocked = _plHits.Count > 0 && _plHits[0].sortingOrder >= PlStellarMinOrder;
        }
        catch { _plBlocked = false; }
        return _plBlocked;
    }

    // ── shield + free cursor ──────────────────────────────────────────────────────────────────────────────────────
    private void MpPlShieldOn()
    {
        if (_plShield is { IsActive: true }) return;
        try { _plShield = _services.InputShield.Shield(); } catch { _plShield = null; }
    }

    private void MpPlShieldOff()
    {
        if (_plShield == null) return;
        try { _plShield.Dispose(); } catch { }
        _plShield = null;
    }

    private void MpPlMouse(bool on)
    {
        if (on == _plMouseOn) return;
        if (on && !_services.Lua.Ready) return;   // retried next frame
        _plMouseOn = on;
        try { if (_services.Lua.Ready) _services.Lua.DoString(on ? PlMouseAddLua : PlMouseRemoveLua); } catch { }
    }
}
