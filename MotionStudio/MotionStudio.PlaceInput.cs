using System;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio Place mode — the gizmo HOST: the per-frame loop that decides when the shared in-world gizmo shows and what
// it moves (the drawing, hit-test and drag live in Place\PlaceGizmo.cs / .Input.cs, shared with Photo Studio's Pose › PLACE
// since 12-02; the rules there — free cursor, input shield armed on hover, FrontWindowBlocks via RaycastAll — are
// unchanged from the Motion-Studio-only version).
//
// Cadence: once per RENDERED frame from the shared CameraManager.LateUpdate postfix (.FrameHook.cs) — the camera has moved
// for this frame, so the handles sit on the copy with no lag; fallback IFramework.Update if the hook can't install. Runs
// only while Place mode is on (the postfix is one static null check otherwise). Esc (edge from the level against our own
// last read, so the fallback tick can't lose one) leaves Place mode while the popover shows.
internal sealed partial class MotionStudio
{
    // Gizmo colours (prototype) — the slider letters (.PlacePopover.cs) match the in-world arrows.
    private static readonly ColorRgba PlaceAxisX = PlaceGizmo.AxisX, PlaceAxisY = PlaceGizmo.AxisY, PlaceAxisZ = PlaceGizmo.AxisZ;

    private PlaceGizmo? _plGz;
    private bool _plLateOn, _plUpdSub, _plEscPrev = true;
    private Action<float>? _plUpd;

    private PlaceGizmo PlGz => _plGz ??= new PlaceGizmo(_services, "stellar_ps_place", "[MpStage] place:")
    {
        Changed = () => { MpPlaceApplyTarget(); MpPlaceGizmoChanged(); },   // the popover follows on the 5 Hz step
        DragEnded = () => _plShDirty = true,                                // the popover shows the final values at once
    };

    private Camera? MpPlCamera() => PlGz.Camera();
    private Transform? MpPlCamTr => _plGz?.CameraTransform;

    private void MpPlGzEndDrag() => _plGz?.EndDrag();

    // ── frame source ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPlaceFrameOn()
    {
        _plEscPrev = true;   // a key already down at entry is not a press
        PlGz.Arm();          // nor is the button still down from the click on the move icon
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
        _plGz?.Hide();
    }

    // Dispose: Place mode off + the overlay destroyed.
    private void MpPlaceDispose()
    {
        MpPlaceExit("dispose");
        MpPlaceFrameOff();
        _plGz?.Destroy();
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
        if (cam == null || p == null) { PlGz.Hide(); return; }
        PlGz.Frame(cam, p, _plCamBase, Menu.MenuAccent);
    }
}
