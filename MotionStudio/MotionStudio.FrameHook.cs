using System;
using HarmonyLib;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the ONE per-rendered-frame hook, shared by the dancers (CopyDrive.cs), the MMD camera (CameraRoute.cs), the
// add chain's fast poll while a Clone player / monster / saved line-up add is in flight (FastPoll.cs) and
// the Place-mode gizmo (PlaceInput.cs) and an animated POSE panel pose file while it plays (PoseLay.cs).
// Harmony POSTFIX on Panda.ZGame.CameraManager.LateUpdate(float): a plain by-value float, so no in/ref-struct trampoline
// crash (Harmony-Rewired-Input-Patching.md); PushStateToUnityCamera(ref CameraState) is never patched.
//
// Why a game hook and not IFramework.Update: Update is the plugin's tick (30 Hz by default, Plugin-Performance-Rules.md §6),
// while the hair / cloth DynamicBone physics integrates every rendered frame. A body pose that only moves on 30 Hz ticks
// gives the hair roots a step every 2–3 frames → "hair looks laggy, not 60 fps" (user 12-02; per-plugin 120 Hz smoothed
// it). One drive per rendered frame makes it smooth at any fps without the user raising Photo Studio's rate.
//
// Frame order: the postfix runs in frame N's LateUpdate, after the game's camera update. PlayClip / face sends made there
// are picked up by the ECS animation update of frame N+1 (the ECS model sync runs in Initialization — ECS-Animation-Rukhanka.md
// "System order"), the same one-frame latency the old Update-phase call had, but now exactly one sample per rendered frame
// at the same point of every frame, so the latency is constant. The camera writes land on frame N itself (it renders after).
//
// Installed lazily (first Play / first camera on), NEVER unpatched at runtime (hot per-frame method —
// Framework-Interop-Foundation.md "LAZY-INSTALL"); the framework's IHarmonyHost removes it on dispose. While nothing uses
// it the postfix is ONE static null check. If the install fails, both users fall back to IFramework.Update +
// RequestUpdateRate (and the PLAY panel's "may look choppy" line can show — RateWarn.cs).
internal sealed partial class MotionStudio
{
    private const string MpLateMgrType = "Panda.ZGame.CameraManager";

    private static MotionStudio? s_mpLate;          // non-null only while the dancers or the camera use the hook
    private bool _mpDriveLateOn, _mpCamLateOn;
    private HarmonyLib.Harmony? _mpLateHarmony;
    private bool _mpLateHooked, _mpLateHookTried;

    // True once an install was attempted and failed: everything runs on the framework tick (fallback).
    private bool MpLateFailed => _mpLateHookTried && !_mpLateHooked;

    // One outside per-frame user: Photo Studio's Pose › PLACE gizmo (Plugin.PosePlaceGizmo.cs) rides the same postfix so its
    // handles sit on this frame's camera. False = the hook can't install (the caller falls back to IFramework.Update).
    private Action? _extLate;

    internal bool LateFrameAttach(Action frame)
    {
        if (!MpLateInstallHook()) return false;
        _extLate = frame;
        MpLateSync();
        return true;
    }

    internal void LateFrameDetach()
    {
        if (_extLate == null) return;
        _extLate = null;
        MpLateSync();
    }

    private void MpLateSync() => s_mpLate = _mpDriveLateOn || _mpCamLateOn || _plLateOn || _mmLateOn || _msFastOn || _psLateOn || _mlLateOn || _extLate != null ? this : null;

    // Cold: once. mgrType = the live CameraManager's type when the caller has it; else resolved by name. A type that isn't
    // loaded yet is not a failure (retried at the next Play / camera on).
    private bool MpLateInstallHook(Type? mgrType = null)
    {
        if (_mpLateHookTried) return _mpLateHooked;
        mgrType ??= StellarInterop.FindType(MpLateMgrType);
        if (mgrType == null) return false;
        _mpLateHookTried = true;
        try
        {
            var mi = ApFindMethod(mgrType, "LateUpdate", 1, ApInst, "Single");
            if (mi == null)
            {
                _services.Log.Warning("[MpFrame] CameraManager.LateUpdate(float) not found — dancers / camera fall back to the framework tick");
                return false;
            }
            _mpLateHarmony ??= _services.Harmony.Create("photostudio.motionstudio.frame");
            _mpLateHarmony.Patch(mi, postfix: new HarmonyMethod(typeof(MotionStudio), nameof(MpLatePostfix)));
            _mpLateHooked = true;
            MsInfo("[MpFrame] postfix installed on CameraManager.LateUpdate(float) — dancers + camera per rendered frame (stays until dispose)");
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpFrame] LateUpdate patch failed — dancers / camera fall back to the framework tick: {ApMsg(ex)}");
        }
        return _mpLateHooked;
    }

    // Runs after every CameraManager.LateUpdate, forever once installed: one static null check while nothing uses it.
    private static void MpLatePostfix()
    {
        var p = s_mpLate;
        if (p != null) p.MpLateFrame();
    }

    // Dancers first, then the camera (independent: the camera anchor is captured at Play all, not read per frame), then the
    // Place-mode gizmo (MotionStudio.PlaceInput.cs) — last, so it projects with this frame's final camera.
    private void MpLateFrame()
    {
        if (_mpDriveLateOn) MpDriveLate();
        if (_mpCamLateOn) MpCamLate();
        if (_plLateOn) MpPlaceFrame();
        if (_mmLateOn) MmFrame();   // `mpmouth play/blend` dev probe (Engine/MotionStudio.Engine.MouthProbeBake.cs)
        if (_msFastOn) MsFastFrame();   // an add in flight: its waits checked at 30 Hz, not 4 Hz (.FastPoll.cs) — a dancer it lands drives next frame
        if (_psLateOn) PsFrame();       // POSE panel: an animated pose file playing on a person (.PoseLay.cs)
        if (_mlLateOn) MpLkFrame();     // Maestro Link: a room start pending — its instant checked per frame (.LinkSync.cs)
        _extLate?.Invoke();             // Photo Studio Pose › PLACE gizmo (Plugin.PosePlaceGizmo.cs) — last: this frame's final camera
    }
}
