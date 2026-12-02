using System;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;
using UnityEngine.EventSystems;

namespace Stellar.PhotoStudio;

// The place gizmo's per-frame loop and hover / press / drag (PlaceGizmo.cs draws). Same input rules as the Experiment Pose
// Editor's validated Move gizmo (Plugin.PoseEditor.Input.cs / GizmoDrag.cs, fix/raid-perf d945382):
//
// Cadence: the HOST calls Frame once per RENDERED frame (Motion Studio's shared CameraManager.LateUpdate postfix,
// MotionStudio.FrameHook.cs — the camera has moved for this frame, so the handles sit on the target with no lag; fallback
// IFramework.Update if the hook can't install) and Hide() when it must not show.
// Reads: UnityEngine.Input directly (mousePosition is y-UP = WorldToScreenPoint / PointerEventData domain; the framework's
// IInputGateway pointer is y-DOWN). Press edges come from the LEVEL against our own last read, so the fallback tick can't
// lose one. Only the LEFT button is read: right-drag stays the camera, and a left drag on EMPTY space is never ours (the
// game camera turns on a left drag). A LOCKED cursor (camera mode) never hovers or presses.
// Click vs drag: a press only arms; the drag goes live after ClickPx and then re-solves every frame from the press
// snapshot (no drift). A click that doesn't move changes nothing.
//   point  plain: pointer ray ∩ the horizontal plane at the target's feet at press → Side / Forward (PlaceMath.ToOffsets of
//          the world delta). Shift: up / down by metres-per-pixel at the target's depth → Height. Shift pressed / released
//          mid-drag re-bases the snapshot at the current pointer, so the target never jumps.
//   arrow  closest point of the pointer ray on the line pivot + t·axis (GizmoMath.LineParam) → ONLY that arrow's offset.
//   ring   Turn = press + θ, θ from the screen sweep (sign calibrated at go-live) or a tangent drag when edge-on; Ctrl
//          held = 15° steps.
// Keeping the game out of a drag (KB Harmony-Rewired-Input-Patching.md, ECS-Animation-Rukhanka.md Pose Editor):
//   • a free cursor while the gizmo is up: Z.UIMgr:AddShowMouseView (the game's own panel route — keyed per host, so a
//     duplicate Add / missing Remove are harmless); edge-triggered, released on every hide path;
//   • the framework IInputShield held while a handle is under the pointer AND for the whole drag — armed on HOVER, before
//     the press (the arm-before-press rule): no basic attack / camera / keys reach the game from a handle press;
//   • FrontWindowBlocks rule for our own hit-test: a handle under a Stellar window doesn't hover / press — an
//     EventSystem.RaycastAll whose TOPMOST hit sorts at or above 32749 is a Stellar window in front (raycast only when a
//     handle is under the pointer and the pointer moved; RaycastAll walks every canvas).
// 0 B per frame: struct math, cached PointerEventData + Il2Cpp hit list, Ray is a struct.
internal sealed partial class PlaceGizmo
{
    private const float ClickPx = 4f;
    private readonly string _mouseAddLua, _mouseRemoveLua;

    private bool _mouseOn, _lmbPrev = true, _live;
    private IInputShieldHandle? _shield;
    private Vector3 _pressAt, _mouseLast;
    private int _seg;
    // drag snapshot
    private double _s0, _f0, _u0, _t0, _lineT0, _mppPress, _acc, _prevA, _tx, _ty;
    private V3 _ground0, _lineP, _lineA;
    private bool _shiftMode, _tangent;
    private int _sign;
    private float _sx, _sy;
    // FrontWindowBlocks guard
    private PointerEventData? _ped;
    private IntPtr _pedEs;
    private Il2CppSystem.Collections.Generic.List<RaycastResult>? _hits;
    private Vector3 _blockAt = new(float.NaN, 0f, 0f);
    private bool _blocked;

    /// <summary>A button already down when the gizmo turns on (the click that turned it on) is not a press.</summary>
    public void Arm() => _lmbPrev = true;

    /// <summary>One rendered frame with the gizmo shown on <paramref name="p"/> (<paramref name="cam"/> = <see cref="Camera"/>
    /// this frame). <paramref name="camMarker"/> draws the point as Motion Studio's camera marker + facing line.</summary>
    public void Frame(Camera cam, PlaceState p, bool camMarker, ColorRgba accent)
    {
        if (_root == null) { Build(); if (_root == null) return; }
        var fw = _services.Framework;
        _uiScale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        _camMarker = camMarker;
        Show(true);
        Mouse(true);
        Geometry(cam, p);
        Input(cam, p);
        Apply(accent);
    }

    /// <summary>Down for now (the host's mode is off, Hide HUD, a loading screen…): any drag ends, the shield and the free
    /// cursor are released. Cheap when already hidden.</summary>
    public void Hide()
    {
        EndDrag();
        _hover = -1;
        ShieldOff();
        Mouse(false);
        Show(false);
    }

    private void Input(Camera cam, PlaceState p)
    {
        var mouse = UnityEngine.Input.mousePosition;
        bool lmb = UnityEngine.Input.GetMouseButton(0);
        bool free = Cursor.lockState != CursorLockMode.Locked;
        if (_drag >= 0)
        {
            if (!lmb || !free) EndDrag();
            else if (!_live)
            {
                float px = mouse.x - _pressAt.x, py = mouse.y - _pressAt.y;
                if (px * px + py * py >= ClickPx * ClickPx) GoLive(cam, p, mouse);
            }
            else
            {
                bool shift = _drag == HPoint && (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift));
                if (_drag == HPoint && shift != _shiftMode) Rebase(cam, p, mouse, shift);
                else if (mouse.x != _mouseLast.x || mouse.y != _mouseLast.y || _drag == HRing) DragTo(cam, p, mouse);
                _mouseLast = mouse;
            }
            _lmbPrev = lmb;
            return;
        }
        int hover = free && _geoOk ? HitTest(mouse) : -1;
        _hover = hover;
        if (hover >= 0) ShieldOn(); else ShieldOff();
        if (lmb && !_lmbPrev && hover >= 0)
        {
            _drag = hover;
            _pressAt = _mouseLast = mouse;
            _live = false;
        }
        _lmbPrev = lmb;
    }

    // Point (inside its disc) → arrows → ring, nearest within HitPx; nothing under a Stellar window. 0 B.
    private int HitTest(Vector3 mouse)
    {
        float mx = mouse.x, my = mouse.y;
        float ptR = (_camMarker ? CamPx * 0.4f : PtOutPx * 0.5f) * _uiScale * (_hover == HPoint ? PtHot : 1f) + 3f;
        float px = mx - _cx, py = my - _cy;
        int hit = -1;
        if (px * px + py * py <= ptR * ptR) hit = HPoint;
        else
        {
            float lim = HitPx * Math.Max(1f, _uiScale), best = lim * lim;
            for (int a = 0; a < 3; a++)
            {
                int i = IShaft + a;
                if (!_on[i]) continue;
                // the whole arrow to its tip (the head is the end of the line pivot → tip)
                float d2 = GizmoMath.SegDist2(mx, my, _x0[IHead + a], _y0[IHead + a], _x1[IHead + a], _y1[IHead + a]);
                if (d2 <= best) { best = d2; hit = HX + a; }
            }
            if (hit < 0)
                for (int s = 0; s < GizmoMath.RingSegs; s++)
                {
                    if (!_on[IRing + s]) continue;
                    float d2 = GizmoMath.SegDist2(mx, my, _x0[IRing + s], _y0[IRing + s], _x1[IRing + s], _y1[IRing + s]);
                    if (d2 <= best) { best = d2; hit = HRing; _seg = s; }
                }
        }
        if (hit >= 0 && OverStellarWindow(mouse)) hit = -1;
        return hit;
    }

    // ── drag ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void GoLive(Camera cam, PlaceState p, Vector3 mouse)
    {
        if (!Snapshot(cam, p, _pressAt)) { EndDrag(); return; }
        _live = true;
        DragTo(cam, p, mouse);
        _mouseLast = mouse;
    }

    // Shift changed during a point drag: start over from here with the other mode.
    private void Rebase(Camera cam, PlaceState p, Vector3 mouse, bool shift)
    {
        _pressAt = mouse;
        if (!Snapshot(cam, p, mouse, shift)) EndDrag();
    }

    private bool Snapshot(Camera cam, PlaceState p, Vector3 at, bool? shift = null)
    {
        _s0 = p.Side; _f0 = p.Fwd; _u0 = p.Up; _t0 = p.Turn;
        var pivot = p.Pivot;
        switch (_drag)
        {
            case HPoint:
                _shiftMode = shift ?? (UnityEngine.Input.GetKey(KeyCode.LeftShift) || UnityEngine.Input.GetKey(KeyCode.RightShift));
                _mppPress = _mpp;
                if (_shiftMode) return _mppPress > 0;
                _lineP = pivot;   // ground plane height = the target's feet now
                return Ray(cam, at, out var o, out var dir) && GizmoMath.RayPlane(o, dir, pivot, PlaceMath.Up, out _ground0);
            case HRing:
            {
                var cp = _camTr != null ? _camTr.position : Vector3.zero;
                var view = (pivot - new V3(cp.x, cp.y, cp.z)).Norm();
                var k = PlaceMath.Up;
                _sign = Math.Abs(V3.Dot(k, view)) < GizmoMath.EdgeOnCos ? 0 : GizmoMath.SweepSign(_pr, pivot, k, _ringR);
                _tangent = _sign == 0;
                if (_tangent && !GizmoMath.TangentPx(_pr, pivot, k, _ringR, GizmoMath.SegPhi(_seg), out _tx, out _ty)) return false;
                _sx = _cx; _sy = _cy;
                _prevA = Math.Atan2(at.y - _sy, at.x - _sx);
                _acc = 0;
                return true;
            }
            default:   // arrows: the anchor axis line through the target's feet
                _lineP = pivot;
                _lineA = _axis[_drag];
                return LineT(cam, at, out _lineT0);
        }
    }

    // One drag frame, from the snapshot, then the host's Changed (it writes the target only when the value changed).
    // Clamps = the STATE's ranges.
    private void DragTo(Camera cam, PlaceState p, Vector3 mouse)
    {
        switch (_drag)
        {
            case HPoint when _shiftMode:
                p.Up = PlaceMath.Clamp(_u0 + (mouse.y - _pressAt.y) * _mppPress, p.UpMax);
                break;
            case HPoint:
            {
                if (!Ray(cam, mouse, out var o, out var dir)
                    || !GizmoMath.RayPlane(o, dir, _lineP, PlaceMath.Up, out var g)) return;   // above the horizon: hold
                PlaceMath.ToOffsets(g - _ground0, p.AnchorYaw, p.SideSign, out double ds, out double df);
                p.Side = PlaceMath.Clamp(_s0 + ds, p.SideMax);
                p.Fwd = PlaceMath.Clamp(_f0 + df, p.FwdMax);
                break;
            }
            case HRing:
            {
                double th = Angle(mouse) * 180.0 / Math.PI;
                bool ctrl = UnityEngine.Input.GetKey(KeyCode.LeftControl) || UnityEngine.Input.GetKey(KeyCode.RightControl);
                double t = PlaceMath.WrapDeg(_t0 + th);
                p.Turn = ctrl ? PlaceMath.SnapDeg(t) : t;
                break;
            }
            default:
            {
                if (!LineT(cam, mouse, out double t)) return;   // pointer ray along the line / behind: hold
                double dt = t - _lineT0;
                if (_drag == HX) p.Side = PlaceMath.Clamp(_s0 + dt, p.SideMax);   // the arrow IS the (signed) side axis
                else if (_drag == HZ) p.Fwd = PlaceMath.Clamp(_f0 + dt, p.FwdMax);
                else p.Up = PlaceMath.Clamp(_u0 + dt, p.UpMax);
                break;
            }
        }
        Changed?.Invoke();
    }

    // θ (radians) about world up since the press: sweep = Σ wrapped Δatan2 round the pivot × the calibrated sign (several
    // turns accumulate); tangent = the pointer's movement along the ring's screen tangent.
    private double Angle(Vector3 mouse)
    {
        if (_tangent)
        {
            double t2 = _tx * _tx + _ty * _ty;
            return t2 < 1.0 ? 0.0 : ((mouse.x - _pressAt.x) * _tx + (mouse.y - _pressAt.y) * _ty) / t2;
        }
        double a = Math.Atan2(mouse.y - _sy, mouse.x - _sx);
        _acc += GizmoMath.WrapPi(a - _prevA);
        _prevA = a;
        return _sign * _acc;
    }

    private bool LineT(Camera cam, Vector3 mouse, out double t)
    {
        t = 0;
        return Ray(cam, mouse, out var o, out var dir) && GizmoMath.LineParam(_lineP, _lineA, o, dir, out t);
    }

    private static bool Ray(Camera cam, Vector3 mouse, out V3 o, out V3 dir)
    {
        var ray = cam.ScreenPointToRay(new Vector3(mouse.x, mouse.y, 0f));
        Vector3 ro = ray.origin, rd = ray.direction;
        o = new V3(ro.x, ro.y, ro.z);
        dir = new V3(rd.x, rd.y, rd.z).Norm();
        return dir.Len > 0.5;
    }

    /// <summary>Ends a drag (pointer released, the host switched target, the gizmo hid). No-op when none.</summary>
    public void EndDrag()
    {
        if (_drag < 0) return;
        _drag = -1;
        _live = false;
        _lmbPrev = true;   // the release frame must not read as a fresh press
        DragEnded?.Invoke();
    }

    // ── FrontWindowBlocks for our hit-test ────────────────────────────────────────────────────────────────────────
    private bool OverStellarWindow(Vector3 mouse)
    {
        if (mouse.x == _blockAt.x && mouse.y == _blockAt.y) return _blocked;
        _blockAt = mouse;
        _blocked = false;
        try
        {
            var es = EventSystem.current;
            if (es == null) return false;
            if (_ped == null || _pedEs != es.Pointer) { _ped = new PointerEventData(es); _pedEs = es.Pointer; }
            _ped.position = new Vector2(mouse.x, mouse.y);   // y-UP, as RaycastAll wants
            _hits ??= new Il2CppSystem.Collections.Generic.List<RaycastResult>();
            _hits.Clear();
            es.RaycastAll(_ped, _hits);
            _blocked = _hits.Count > 0 && _hits[0].sortingOrder >= StellarMinOrder;
        }
        catch { _blocked = false; }
        return _blocked;
    }

    // ── shield + free cursor ──────────────────────────────────────────────────────────────────────────────────────
    private void ShieldOn()
    {
        if (_shield is { IsActive: true }) return;
        try { _shield = _services.InputShield.Shield(); } catch { _shield = null; }
    }

    private void ShieldOff()
    {
        if (_shield == null) return;
        try { _shield.Dispose(); } catch { }
        _shield = null;
    }

    private void Mouse(bool on)
    {
        if (on == _mouseOn) return;
        if (on && !_services.Lua.Ready) return;   // retried next frame
        _mouseOn = on;
        try { if (_services.Lua.Ready) _services.Lua.DoString(on ? _mouseAddLua : _mouseRemoveLua); } catch { }
    }
}
