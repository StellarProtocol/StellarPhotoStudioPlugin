using System;
using System.Diagnostics;
using System.Globalization;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio — MMD CAMERA engine (UI: the CAMERA section, MotionStudio.CameraPanel.cs; probe commands in
// MotionStudio.CameraCmd.cs; KB MMD-Camera.md). While a
// group is on stage, the game camera follows an MMD camera VMD on the SAME shared clock as the dancers and the music:
//   camera frame = (part start + shared time + offset) in seconds × the camera file's fps (30, or 60 for a "60 FPS"
//   file — MpCamFrameAt, .CameraPanel.cs) → follows Freeze / scrub / Loop exactly like the dancers.
// Routes (`mpcam route`, default brain; brain / post live in MotionStudio.CameraRoute.cs):
//   brain     — CameraManager.brain_ (CinemachineBrain) disabled while on; we write MainCamera transform + fov directly
//               from a postfix on CameraManager.LateUpdate(float) (after the game's camera update).
//   post      — the game camera keeps running; the same postfix overwrites transform + fov after it.
//   modeltalk — ⚠ FAILED in game 11-18 (KB MMD-Camera.md): GoToModelTalk() → state 14, SetModelTalkCameraTrans/Fov pushed
//               every frame from IFramework.Update, but the main camera never moved. Kept for comparison.
// The brain blend Cut (enter) / restore (~0.5 s after exit) is modeltalk-only. Every route: player camera input (Zoom,
// Rotation, RecoverCamera, RotationX/Y = 0x30000086) ignored via ZIgnoreMgr under source EGm with our own operate id;
// optional HUD hide via Lua. Drift = next frame's camera vs what we set, measured before writing (render = at Update,
// i.e. what was drawn; late = at the postfix, i.e. what the game's LateUpdate did to it).
// Never leaves the camera captured: auto-off when the group ends (Stop / everyone left), on leaving the world / loading,
// on logout and on dispose (MpShutdown), and on any exception in the frame handler.
//
// Space: MMD point X → dancer model space s·yaw180(X) (the converter's facing, Retarget.cs; s = its hip scale × the rig hip-parent world scale, .CameraRigScale.cs) → world
// anchor.pos + anchor.rot·(…). Anchor = the first ON-STAGE dancer's model position + heading (You when you dance, else the
// first copy), captured at Play all — the frame that dancer's root motion is relative to. anchor.rot is a PURE yaw rebuilt
// from the GoComp rotation's horizontal forward vector (MpYawDeg, Ghost.cs), never Euler y: the game hands a heading past
// ±90° as Euler (±180, 180−yaw, ±180) and the y term alone is then mirrored (yaw 162.8° reads 17.2°).
// Orientation: anchor.rot · yaw180 · q_mmd (VmdCamera.cs for q_mmd's sign convention).
// `mpcam yaw <deg>` (probe; default 0, not saved) adds a yaw to anchor.rot ONLY: the CAMERA stage turns about the anchor's
// vertical axis, the dancers don't. Test lever for "the dancers' stage is 180° off the camera stage" (user 11-19: at MMD
// frame 1728 MMD shows the near member's face from the right; the game showed the back of her head from the left).
// Perf: one Sample (≤12-step bisect + 6 beziers) + managed quaternion math + two writes (compiled delegates / direct interop
// setters) + 3 camera reads (drift) per frame; 0 B (no Invoke on the hot path once bound). [MpCam] every 10 s with avg/max
// µs, alloc, drift. The LateUpdate postfix stays installed once tried (hot method: never unpatched at runtime) and costs one
// static null check per frame while off.
internal sealed partial class MotionStudio
{
    private const ulong MpCamInputMask = 0x30000086UL;   // Zoom 1 | Rotation 2 | RecoverCamera 7 | RotationX 28 | RotationY 29
    private const int MpCamIgnoreSource = 17;              // EIgnoreMaskSource.EGm
    private const long MpCamOperateId = 0x53544D43;        // "STMC": our own id, never the game's 10002-10004 defaults
    private const int MpCamHz = 60;

    private VmdCameraTrack? _mpCamTrack;
    private string _mpCamFile = "";
    private bool _mpCamOn;
    private double _mpCamAutoScale;                        // last conversion's hip scale (Engine/MotionStudio.Engine.Vmd.cs)
    private double _mpCamScaleOverride;                    // 0 = auto
    private double _mpCamOffset;                           // 30 fps frames (= seconds × 30, whatever the file's rate)
    private int _mpCamFps = 30;                            // the camera file's frame rate (MpCamFpsRefresh)
    private double _mpCamSx = -1, _mpCamSy = -1, _mpCamSz = -1;   // `mpcam sign`
    private bool _mpCamHudHide, _mpCamHudHidden, _mpCamInput, _mpCamMaskKeep = true;
    private bool _mpCamEscDown;                            // Esc level last frame (edge = exit; MpCamFrame)

    // Stage anchor (Play all).
    private bool _mpCamHaveAnchor;
    private V3 _mpCamAnchorPos;
    private Q4 _mpCamAnchorRot = Q4.Identity;               // pure yaw (Facing.Yaw(_mpCamAnchorYaw))
    private double _mpCamAnchorYaw;                         // degrees, 0 = +Z, +90 = +X (forward vector, MpYawDeg)
    private double _mpCamYawOff;                            // `mpcam yaw`: degrees added to the CAMERA stage only (not saved)
    private Quaternion _mpCamAnchorRaw = new(0f, 0f, 0f, 1f);   // the GoComp rotation it came from (status only)
    private string _mpCamAnchorSrc = "";

    // Bound game side (on).
    private object? _mpCamMgr;
    private Camera? _mpCamCam;
    private Transform? _mpCamT;
    private Action<object, Vector3, Quaternion>? _mpCamSetTrans;
    private Action<object, float>? _mpCamSetFov;
    private Type? _mpCamBoundType;
    private int _mpCamMaskPre, _mpCamMaskEnter;
    private object? _mpCamBlendSaved;                      // brain.m_DefaultBlend (boxed struct) before Cut
    private int _mpCamBlendStyleSaved = -1;
    private float _mpCamBlendRestoreAt;                    // > 0: restore the blend at this time (MpCamTick)
    private bool _mpCamBlendPending;                       // we set Cut and haven't put the saved blend back yet
    private Action<float>? _mpCamTick;
    private IUpdateRateScope? _mpCamRate;

    // Last pushed pose (status + drift) and report accumulators.
    private Vector3 _mpCamSetPos;
    private Quaternion _mpCamSetRot = new(0f, 0f, 0f, 1f);
    private float _mpCamSetFovV;
    private bool _mpCamHaveSet;
    private double _mpCamFrame;
    private VmdCamPose _mpCamPose;
    private int _mpCamN, _mpCamErrs;
    private long _mpCamTicks, _mpCamMaxTicks, _mpCamAlloc, _mpCamWin;
    private MpCamDrift _mpCamDrR, _mpCamDrL;             // drift at Update (= what was drawn) / at the LateUpdate postfix

    // Auto = converter hip scale (MMD unit → model metres) × the anchor dancer's rig hip-parent WORLD scale (0.819 on the 11-19
    // rigs: the clip's hip translation is scaled by it, so the formation and heights are; .CameraRigScale.cs). Per frame: a field
    // read and a multiply.
    private double MpCamScale => _mpCamScaleOverride > 0 ? _mpCamScaleOverride : MpCamAutoScale;

    // ── anchor (MpStartGroup, cold: once per Play all) ───────────────────────────────────────────────────────────
    private void MpCamCaptureAnchor()
    {
        _mpCamHaveAnchor = false;
        try
        {
            if (!MpStageSpot(out var p, out var r, out _mpCamAnchorSrc, out _mpCamAnchorIdx)) return;
            _mpCamAnchorPos = new V3(p.x, p.y, p.z);
            _mpCamAnchorRaw = r;
            _mpCamAnchorYaw = MpYawDeg(r);
            MpCamApplyYaw();
            _mpCamHaveAnchor = true;
            if (_mpCamTrack != null) MpCamReadRigScale("anchor");   // cold; no camera loaded → camera-on reads it
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] anchor: {ApMsg(ex)}"); }
    }

    // Camera stage rotation = the anchor heading + the `mpcam yaw` offset (same yaw → quaternion helper the converter's
    // facing uses). Cold: anchor capture / `mpcam yaw`; the per-frame MpCamWorld reads the result.
    private void MpCamApplyYaw() => _mpCamAnchorRot = Facing.Yaw(_mpCamAnchorYaw + _mpCamYawOff);

    // The stage the dancers' clips move in: the first dancer in the group (You when you dance, else the first copy), read
    // off the same ModelGoComp Position/Rotation its clip root is relative to. Nobody on stage yet → your own model.
    private bool MpStageSpot(out Vector3 pos, out Quaternion rot, out string src, out int idx)
    {
        pos = default; rot = Quaternion.identity; src = ""; idx = -1;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d?.Clip == null) continue;
            var model = d.IsYou ? MpPlayerModel() : d.Model;
            if (model != null && MpGoSpot(model, out pos, out rot)) { src = d.IsYou ? "you" : MpRowName(i); idx = i; return true; }
        }
        var me = MpPlayerModel();
        if (me != null && MpGoSpot(me, out pos, out rot)) { src = "you (no dancer on stage)"; return true; }
        return false;
    }

    private static object? MpPlayerModel() => ApPlayerEntity() is { } ent ? ApGet(ent, "Model") : null;

    private static bool MpGoSpot(object model, out Vector3 pos, out Quaternion rot)
    {
        pos = default; rot = Quaternion.identity;
        var gc = ApGet(model, "ModelGoComp");
        if (gc == null || ApGet(gc, "Position") is not Vector3 p || ApGet(gc, "Rotation") is not Quaternion r) return false;
        pos = p; rot = r;
        return true;
    }

    // ── on / off ──────────────────────────────────────────────────────────────────────────────────────────────────
    private bool MpCamEnter(out string why)
    {
        why = "";
        if (_mpCamOn) return true;
        if (_mpCamTrack == null) { why = "no camera loaded — `mpcam load <file>`"; return false; }
        if (!MpGroupActive) { why = "no group on stage — Play all first"; return false; }
        if (!_mpCamHaveAnchor) MpCamCaptureAnchor();
        if (!_mpCamHaveAnchor) { why = "couldn't read your position for the stage anchor"; return false; }
        MpCamReadRigScale("camera on");   // once per group (no-op once read); a failure keeps 1 and is logged
        var mgr = ApSingleton("Panda.ZGame.CameraManager");
        if (mgr == null) { why = "CameraManager not created"; return false; }
        var cam = ApGet(mgr, "MainCamera") as Camera;
        if (cam == null) { why = "CameraManager.MainCamera is null"; return false; }
        int route = _mpCamRoute;
        if (route == MpCamRouteModelTalk && !MpCamBind(mgr.GetType(), out why)) return false;
        if (route != MpCamRouteModelTalk) MpCamInstallHook(mgr.GetType());   // lazy, once; a failure falls back to Update
        _mpCamMgr = mgr; _mpCamCam = cam; _mpCamT = cam.transform;
        MpCamMeasureFovK(cam);   // drawn-vs-written fov ratio from the game projection, before our first write (.CameraFov.cs)
        _mpCamOnRoute = route;
        _mpCamOn = true;   // from here on every failure goes through MpCamExit (full restore of what was done)
        try
        {
            _mpCamMaskPre = _mpCamMaskEnter = cam.cullingMask;
            if (route == MpCamRouteModelTalk) MpCamEnterModelTalk(mgr, cam);
            else MpCamEnterDirect(mgr);
            _mpCamInput = MpCamInputIgnore(true);
            if (_mpCamHudHide) MpCamHud(hide: true);
            _mpCamHaveSet = false;
            _mpCamEscDown = true;   // an Esc still held from before camera-on is not a press
            _mpCamLateFrame = -10;
            MpCamResetReport();
            // Per-frame Update only where Update drives the camera (modeltalk, or no LateUpdate hook); with the hook the
            // Update handler only does the exits + the render-drift sample, so the default rate is enough.
            if (route == MpCamRouteModelTalk || !_mpCamHooked)
                try { _mpCamRate = _services.Framework.RequestUpdateRate(MpCamHz); } catch { _mpCamRate = null; }
            _mpCamTick ??= MpCamFrame;
            _services.Framework.Update += _mpCamTick;
            if (route != MpCamRouteModelTalk && _mpCamHooked) s_mpCamLate = this;
            MpCamDrive(late: false);   // first pose now, before the game's next camera update
            MpStatusDirty();           // header " · camera"
            MsInfo($"[MpCam] on route={MpCamRouteName(route)} hook={MpCamHookName} file={_mpCamFile} " +
                               $"scale={MpCamScale.ToString("0.0000", CultureInfo.InvariantCulture)} mask pre=0x{_mpCamMaskPre:X8} enter=0x{_mpCamMaskEnter:X8} " +
                               $"brain was={_mpCamBrainWasEnabled} disabled={_mpCamBrainDisabled} paused cam={_mpCamPausedCam} follow={_mpCamPausedFollow} " +
                               $"input={_mpCamInput} effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
            return true;
        }
        catch (Exception ex)
        {
            why = "enter failed: " + ApMsg(ex);
            MpCamExit("enter failed", final: false);
            return false;
        }
    }

    private void MpCamEnterModelTalk(object mgr, Camera cam)
    {
        if (!_mpCamBlendPending) MpCamSaveBlend(mgr);   // a pending restore still holds the ORIGINAL blend
        _mpCamBlendRestoreAt = 0f;
        _mpCamBlendPending = true;
        MpCamCall(mgr, "SetBrainBlendStyle", 0);        // Cut
        ApCall(mgr, "GoToModelTalk");
        _mpCamMaskEnter = cam.cullingMask;
        if (_mpCamMaskKeep && _mpCamMaskEnter != _mpCamMaskPre)
        {
            try { ApCall(mgr, "EnableModelTalkLayerMask", false); } catch (Exception ex) { _services.Log.Warning($"[MpCam] EnableModelTalkLayerMask(false): {ApMsg(ex)}"); }
            if (cam.cullingMask != _mpCamMaskPre) cam.cullingMask = _mpCamMaskPre;
        }
    }

    // Full restore; every step on its own so one failure can't skip the rest. final = no tick will follow (dispose):
    // the blend is restored right away instead of ~0.5 s later.
    private void MpCamExit(string reason, bool final)
    {
        if (!_mpCamOn) { if (final) MpCamRestoreBlend(); return; }
        _mpCamOn = false;
        s_mpCamLate = null;   // the postfix stays installed but goes inert
        _mpCamHold = _mpGroupSerial;   // stays off for this group: no re-enter loop (MpCamSync, .CameraPanel.cs)
        MpStatusDirty();
        try { if (_mpCamTick != null) _services.Framework.Update -= _mpCamTick; } catch { }
        try { _mpCamRate?.Dispose(); } catch { }
        _mpCamRate = null;
        if (_mpCamInput) { MpCamInputIgnore(false); _mpCamInput = false; }
        if (_mpCamHudHidden) MpCamHud(hide: false);
        var mgr = _mpCamMgr;
        var cam = _mpCamCam;
        MpCamExitDirect(mgr);   // brain re-enabled + unpause (no-op unless the brain route changed them)
        if (mgr != null)
        {
            if (_mpCamOnRoute == MpCamRouteModelTalk)
            {
                MpCamTry(() => ApCall(mgr, "EndModelTalk"), "EndModelTalk");
                MpCamTry(() => { if (MpCamState(mgr) != 0) MpCamCall(mgr, "ForceToTransit", 0); }, "ForceToTransit(Default)");
                MpCamTry(() =>
                {
                    if (cam == null || cam.cullingMask == _mpCamMaskPre) return;
                    ApCall(mgr, "RefreshCameraCullingMask", false, false);
                    if (cam.cullingMask != _mpCamMaskPre) cam.cullingMask = _mpCamMaskPre;
                }, "culling mask");
            }
            MpCamTry(() => ApCall(mgr, "ResetFov"), "ResetFov");
        }
        if (final) MpCamRestoreBlend();
        else if (_mpCamBlendPending) _mpCamBlendRestoreAt = MpNow + 0.5f;   // after the brain has cut back to the gameplay camera
        MpCamReport(final: true);
        MsInfo($"[MpCam] off ({reason}) route={MpCamRouteName(_mpCamOnRoute)} state={(mgr != null ? MpCamState(mgr).ToString(CultureInfo.InvariantCulture) : "?")} " +
                           $"brain enabled={MpCamBrainEnabledText()} mask=0x{(cam != null ? MpCamMaskNow(cam) : 0):X8} (pre 0x{_mpCamMaskPre:X8})");
        _mpCamCam = null; _mpCamT = null;   // _mpCamMgr kept for the deferred blend restore
    }

    // 10 Hz (MpTickFn, before its idle early-out): the deferred blend restore.
    private void MpCamTick()
    {
        if (_mpCamBlendRestoreAt > 0f && MpNow >= _mpCamBlendRestoreAt) MpCamRestoreBlend();
        if (_mpCamOn) MpCamRigScaleRetry();   // anchor copy's rig not up at camera-on → a few spaced retries
    }

    // ── per frame ─────────────────────────────────────────────────────────────────────────────────────────────────
    // IFramework.Update (subscribed only while on): the exits for every route; drives the camera for modeltalk, and for
    // brain / post while the LateUpdate postfix isn't firing; otherwise only samples the render drift (what was drawn).
    private void MpCamFrame(float dt)
    {
        if (!_mpCamOn) return;
        // Esc = the way out: Hide HUD also hides every Stellar window (this one included) and the mouse is locked, so a
        // looping song would otherwise strand the player. Releases the camera + HUD (off for this group, like any exit;
        // the next Play all re-engages it) and brings back the window Play all hid. Level edge, not GetKeyDown: this
        // handler may not run every frame.
        bool esc = Input.GetKey(KeyCode.Escape);
        if (esc && !_mpCamEscDown) { _mpCamEscDown = true; MpCamExit("Esc", final: false); MpShowBack(); return; }
        _mpCamEscDown = esc;
        if (!MpGroupActive) { MpCamExit("group ended", final: false); return; }
        if (!MpInWorld()) { MpCamExit("left the world / loading", final: false); return; }
        if (_mpCamTrack == null || _mpCamMgr == null || _mpCamT == null ||
            (_mpCamOnRoute == MpCamRouteModelTalk && (_mpCamSetTrans == null || _mpCamSetFov == null)))
        { MpCamExit("lost binding", final: false); return; }
        if (_mpCamOnRoute != MpCamRouteModelTalk && _mpCamHooked && Time.frameCount - _mpCamLateFrame <= 2)
        {
            try { if (_mpCamHaveSet) MpCamMeasure(ref _mpCamDrR); }
            catch (Exception ex)
            {
                _services.Log.Warning($"[MpCam] drift read failed, releasing the camera: {ApMsg(ex)}");
                _mpCamErrs++;
                MpCamExit("frame error", final: false);
            }
            return;
        }
        if (_mpCamOnRoute != MpCamRouteModelTalk) _mpCamUpdDriven++;
        MpCamDrive(late: false);
    }

    // CameraManager.LateUpdate postfix → here (brain / post only, while s_mpCamLate is set). The exits stay on Update;
    // this only refuses to write outside a live stage, so a loading frame before the Update exit never gets a pose.
    private void MpCamLate()
    {
        if (!_mpCamOn || !MpGroupActive || !MpInWorld()) return;
        _mpCamLateFrame = Time.frameCount;
        MpCamDrive(late: true);
    }

    // Measure (the previous write vs the camera now, BEFORE writing) → sample → write. late: called from the postfix.
    private void MpCamDrive(bool late)
    {
        var track = _mpCamTrack;
        var mgr = _mpCamMgr;
        if (track == null || mgr == null || _mpCamT == null) return;
        long a0 = GC.GetAllocatedBytesForCurrentThread(), t0 = Stopwatch.GetTimestamp();
        try
        {
            if (_mpCamHaveSet)
            {
                if (late) MpCamMeasure(ref _mpCamDrL);
                else MpCamMeasure(ref _mpCamDrR);
            }
            _mpCamFrame = MpCamFrameAt(MpAbsSec());
            track.Sample(_mpCamFrame, out _mpCamPose);
            MpCamWorld(in _mpCamPose, out _mpCamSetPos, out _mpCamSetRot);
            _mpCamSetFovV = MpCamFovOut(_mpCamPose.Fov);   // VMD vertical fov × fovscale, gate-fit corrected (.CameraFov.cs)
            if (_mpCamOnRoute == MpCamRouteModelTalk)
            {
                _mpCamSetTrans!(mgr, _mpCamSetPos, _mpCamSetRot);
                _mpCamSetFov!(mgr, _mpCamSetFovV);
                if (_mpCamMaskKeep && _mpCamCam!.cullingMask != _mpCamMaskPre) _mpCamCam.cullingMask = _mpCamMaskPre;
            }
            else MpCamWriteDirect();
            _mpCamHaveSet = true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpCam] frame failed, releasing the camera: {ApMsg(ex)}");
            _mpCamErrs++;
            MpCamExit("frame error", final: false);
            return;
        }
        long dtk = Stopwatch.GetTimestamp() - t0;
        _mpCamAlloc += GC.GetAllocatedBytesForCurrentThread() - a0;
        _mpCamN++; _mpCamTicks += dtk;
        if (dtk > _mpCamMaxTicks) _mpCamMaxTicks = dtk;
        if (Stopwatch.GetTimestamp() - _mpCamWin >= 10 * Stopwatch.Frequency) MpCamReport(final: false);
    }

    // MMD camera pose → world (see the header). Managed double math (QuatMath.cs); only the result becomes Unity structs.
    private void MpCamWorld(in VmdCamPose c, out Vector3 pos, out Quaternion rot)
    {
        var q = VmdCameraTrack.Orientation(c.Rotation, _mpCamSx, _mpCamSy, _mpCamSz);
        var eye = c.Target + q.Rotate(new V3(0, 0, c.Distance));
        double s = MpCamScale;
        var local = new V3(-eye.X * s, eye.Y * s, -eye.Z * s);   // yaw 180°: (x,y,z) → (−x,y,−z), then s (converter × rig world scale)
        var w = _mpCamAnchorPos + _mpCamAnchorRot.Rotate(local);
        var wq = _mpCamAnchorRot * new Q4(0, 1, 0, 0) * q;      // anchor · yaw180 · q_mmd
        w = MpCamTuneApply(w, wq);                              // Camera tune: + height (world up) − forward·distance
        pos = new Vector3((float)w.X, (float)w.Y, (float)w.Z);
        rot = new Quaternion((float)wq.X, (float)wq.Y, (float)wq.Z, (float)wq.W);
    }
}
