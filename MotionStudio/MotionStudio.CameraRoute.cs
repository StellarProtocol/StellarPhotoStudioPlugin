using System;
using System.Globalization;
using HarmonyLib;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio MMD camera — the DIRECT routes (engine: MotionStudio.Camera.cs; KB MMD-Camera.md). Added after
// route modeltalk failed in game (11-18: state 14 entered, setters pushed every frame, main camera never moved):
//   brain — CameraManager.brain_ (CinemachineBrain : Behaviour) .enabled = false while on, so nothing pushes a vcam state
//           to the Unity camera; we write MainCamera.transform (SetPositionAndRotation) + fieldOfView ourselves. Optional
//           CameraManager.PauseCamera / PauseCameraFollow(true) (`mpcam pause`) to probe whether the game's own camera
//           update still moves the camera with the brain off. Off: enabled back to what it was, unpause, ResetFov.
//   post  — nothing disabled; the same write runs after the game's camera update. Whether it sticks depends on whether
//           the brain pushes inside CameraManager.LateUpdate (we win) or in its own later LateUpdate (we lose): the two
//           drift samples tell which (render ≈ 0 → we win; late ≈ 0 but render big → the brain pushes after us).
// Hook: Harmony POSTFIX on CameraManager.LateUpdate(float) — a plain by-value float, so no in/ref-struct trampoline crash
// (Harmony-Rewired-Input-Patching.md); PushStateToUnityCamera(ref CameraState) is never patched. Installed lazily on the
// first brain / post `mpcam on` and NEVER unpatched at runtime (hot per-frame method: BepInEx-Backend-Harmony-Crash.md) —
// the framework's IHarmonyHost removes it on dispose. While off the postfix is one static null check. If the patch fails,
// Update drives the camera instead (status / log say hook=update).
internal sealed partial class MotionStudio
{
    private const int MpCamRouteBrain = 0, MpCamRoutePost = 1, MpCamRouteModelTalk = 2;
    private int _mpCamRoute = MpCamRouteBrain;             // `mpcam route` (applies at the next on; a live camera re-enters)
    private int _mpCamOnRoute = MpCamRouteBrain;           // the route the running camera was entered with
    private int _mpCamPauseMode;                           // `mpcam pause`: bit 1 PauseCamera, bit 2 PauseCameraFollow (brain route)

    // Brain route state (restored by MpCamExitDirect).
    private Behaviour? _mpCamBrain;
    private bool _mpCamBrainWasEnabled, _mpCamBrainDisabled, _mpCamPausedCam, _mpCamPausedFollow;
    private int _mpCamBrainReEnabled;                      // times we found the brain re-enabled by the game (re-disabled)

    // LateUpdate hook.
    private static MotionStudio? s_mpCamLate;                    // non-null only while a direct route is on
    private HarmonyLib.Harmony? _mpCamHarmony;
    private bool _mpCamHooked, _mpCamHookTried;
    private int _mpCamLateFrame = -10;                     // Time.frameCount of the last postfix drive
    private int _mpCamUpdDriven;                           // direct-route frames Update had to drive (postfix not firing)

    private static string MpCamRouteName(int r) => r switch { MpCamRouteBrain => "brain", MpCamRoutePost => "post", _ => "modeltalk" };
    private string MpCamHookName => _mpCamOnRoute == MpCamRouteModelTalk ? "update" : _mpCamHooked ? "lateupdate-postfix" : "update(fallback)";

    // ── hook (cold: once) ─────────────────────────────────────────────────────────────────────────────────────────
    private void MpCamInstallHook(Type mgrType)
    {
        if (_mpCamHookTried) return;
        _mpCamHookTried = true;
        try
        {
            var mi = ApFindMethod(mgrType, "LateUpdate", 1, ApInst, "Single");
            if (mi == null) { _services.Log.Warning("[MpCam] CameraManager.LateUpdate(float) not found — Update drives the camera"); return; }
            _mpCamHarmony ??= _services.Harmony.Create("photostudio.motionstudio.cam");
            _mpCamHarmony.Patch(mi, postfix: new HarmonyMethod(typeof(MotionStudio), nameof(MpCamLatePostfix)));
            _mpCamHooked = true;
            MsInfo("[MpCam] postfix installed on CameraManager.LateUpdate(float) (stays until dispose)");
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] LateUpdate patch failed — Update drives the camera: {ApMsg(ex)}"); }
    }

    // Runs after every CameraManager.LateUpdate, forever once installed: keep it a null check while off.
    private static void MpCamLatePostfix()
    {
        var p = s_mpCamLate;
        if (p != null) p.MpCamLate();
    }

    // ── enter / exit (cold) ───────────────────────────────────────────────────────────────────────────────────────
    // Each change is flagged as soon as it is made, so MpCamExitDirect undoes exactly what was done.
    private void MpCamEnterDirect(object mgr)
    {
        _mpCamBrain = ApGet(mgr, "Brain") as Behaviour;
        _mpCamBrainReEnabled = 0;
        if (_mpCamOnRoute != MpCamRouteBrain) return;
        if (_mpCamBrain == null) throw new InvalidOperationException("CameraManager.Brain is null");
        _mpCamBrainWasEnabled = _mpCamBrain.enabled;
        _mpCamBrain.enabled = false;
        _mpCamBrainDisabled = true;
        if ((_mpCamPauseMode & 1) != 0) { ApCall(mgr, "PauseCamera", true); _mpCamPausedCam = true; }
        if ((_mpCamPauseMode & 2) != 0) { ApCall(mgr, "PauseCameraFollow", true); _mpCamPausedFollow = true; }
    }

    private void MpCamExitDirect(object? mgr)
    {
        var brain = _mpCamBrain;
        if (_mpCamBrainDisabled)
        {
            _mpCamBrainDisabled = false;
            MpCamTry(() => { if (brain != null) brain.enabled = _mpCamBrainWasEnabled; }, "brain enabled");
        }
        if (_mpCamPausedCam) { _mpCamPausedCam = false; if (mgr != null) MpCamTry(() => ApCall(mgr, "PauseCamera", false), "PauseCamera(false)"); }
        if (_mpCamPausedFollow) { _mpCamPausedFollow = false; if (mgr != null) MpCamTry(() => ApCall(mgr, "PauseCameraFollow", false), "PauseCameraFollow(false)"); }
        _mpCamBrain = null;
    }

    // Cold (status / log): a fresh read, the cached brain is dropped at exit.
    private string MpCamBrainEnabledText()
    {
        try
        {
            var mgr = _mpCamMgr ?? ApSingleton("Panda.ZGame.CameraManager");
            return mgr != null && ApGet(mgr, "Brain") is Behaviour b ? (b.enabled ? "true" : "false") : "?";
        }
        catch { return "?"; }
    }

    // ── per frame (hot, 0 B) ──────────────────────────────────────────────────────────────────────────────────────
    private void MpCamWriteDirect()
    {
        if (_mpCamOnRoute == MpCamRouteBrain && _mpCamBrain != null && _mpCamBrain.enabled)
        {
            _mpCamBrainReEnabled++;          // something (a state change?) turned it back on — report and hold it off
            _mpCamBrain.enabled = false;
        }
        _mpCamT!.SetPositionAndRotation(_mpCamSetPos, _mpCamSetRot);
        _mpCamCam!.fieldOfView = _mpCamSetFovV;
    }

    // The camera now vs the pose we wrote last; field math only (Unity struct operators may be stripped under Il2CppInterop).
    private void MpCamMeasure(ref MpCamDrift d)
    {
        var tr = _mpCamT!;
        Vector3 p = tr.position;
        Quaternion q = tr.rotation;
        double dx = p.x - _mpCamSetPos.x, dy = p.y - _mpCamSetPos.y, dz = p.z - _mpCamSetPos.z;
        double m = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        double dot = Math.Abs((double)q.x * _mpCamSetRot.x + (double)q.y * _mpCamSetRot.y + (double)q.z * _mpCamSetRot.z + (double)q.w * _mpCamSetRot.w);
        double ang = 2.0 * Math.Acos(Math.Min(1.0, dot)) * (180.0 / Math.PI);
        double fov = _mpCamCam != null ? Math.Abs(_mpCamCam.fieldOfView - _mpCamSetFovV) : 0;
        d.Add(m, ang, fov);
    }

    private struct MpCamDrift
    {
        public int N;
        public double Sum, Max, AngMax, FovMax, Last, AngLast, FovLast;

        public void Add(double m, double ang, double fov)
        {
            N++; Sum += m; Last = m; AngLast = ang; FovLast = fov;
            if (m > Max) Max = m;
            if (ang > AngMax) AngMax = ang;
            if (fov > FovMax) FovMax = fov;
        }

        public void ResetWindow() { N = 0; Sum = Max = AngMax = FovMax = 0; }   // Last* kept for status

        // Cold (report / status).
        public string Window(IFormatProvider inv) => N == 0 ? "n/a" :
            $"avg {(Sum / N).ToString("0.000", inv)}m max {Max.ToString("0.000", inv)}m angMax {AngMax.ToString("0.0", inv)}deg fovMax {FovMax.ToString("0.0", inv)} (n={N})";
    }
}
