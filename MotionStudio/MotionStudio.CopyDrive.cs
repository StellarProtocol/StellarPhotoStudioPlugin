using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — "manual drive" for EVERY dancer on stage. In-game 11-18 (build 22600d0): on a photo copy
// (CloneModelForPhoto) a speed-1 PlayClip never advances (one pose held; AnimComp/controller Speed already 1, the
// SetSwitchEnable / SetActionPersistTime fixes in CopyFix.cs changed nothing), but a speed-0 PlayClip at a normTime shows
// that frame correctly (user-confirmed "copy ok", 1387ddf). So while the group plays we scrub every dancer ourselves:
// once per RENDERED frame, per dancer, PlayClip(uid, layer, its clip, fade, normTime from the SHARED clock, speed 0,
// weight 1, mask, 1) + its face (MpFaceApply) — You included (multi-dancer stage, approved 2026-11-18: one clock keeps
// everyone in lockstep). The shared clock is the one the status line and the music follow, so music sync needs nothing extra.
//
// Cadence (12-02, user: "hair looks laggy, not 60 fps"): driven from the shared CameraManager.LateUpdate postfix
// (MotionStudio.FrameHook.cs), independent of any framework rate — the hair / cloth physics integrates every frame and a
// pose that only moved on 30 Hz plugin ticks made it step. IFramework.Update stays subscribed while driving, but with the
// hook live it only handles the exits + the report, and drives itself only when the postfix hasn't fired for > 2 frames
// (a frame the game skipped CameraManager.LateUpdate — counted as upd-driven in [MpDrive]). FALLBACK (hook failed to
// install): the old way — Update drives every tick and we ask for MpDriveHz via RequestUpdateRate (inert without the user's
// permission; the PLAY panel's "may look choppy" line then shows, RateWarn.cs).
// Fade: each scrub is a cross-fade from the pose on screen to the new frame. Per frame: 1.25 × the smoothed frame time,
// clamped to [MpFrameFadeMin, MpFrameFadeMax] (~17 ms at 75 fps) — the step from the last frame is hidden without the
// heavy lag a fixed 0.05 s fade would add when it restarts every frame. Fallback tick: _mpDriveFade (0.05 s ≈ 1.5 ticks).
// Cost: PlayClip is bound once into a compiled typed delegate (no object[] / boxing per call); fallback = reflection
// Invoke with one reused args array (boxes the three floats per call). N dancers × ~0.01 ms (measured 1 dancer: 0.01 ms,
// 0 B per call); a dancer whose normTime didn't move (shorter motion holding its last pose) is skipped. [MpDrive] every
// 10 s while driving (diagnostics only): frames/s, dancers, µs per dancer, alloc.
internal sealed partial class MotionStudio
{
    private const int MpDriveHz = 60;                 // fallback only (RequestUpdateRate)
    private const float MpFrameFadeK = 1.25f, MpFrameFadeMin = 1f / 240f, MpFrameFadeMax = 1f / 30f;

    private bool _mpCopyDrive = true;            // mpcopydrive on|off (off = everyone holds the pose on screen)
    private float _mpDriveFade = 0.05f;          // fallback tick fade (mpcopydrive fade <s>, probe command not ported)
    private Action<float>? _mpDriveTick;
    private bool _mpDriving;
    private IUpdateRateScope? _mpDriveRate;      // fallback only
    private int _mpDrvDancers;                   // dancers driven in the last frame (report)
    private int _mpDrvLateFrame = -10;           // Time.frameCount of the last per-frame (postfix) drive
    private float _mpDrvLastNow = -1f, _mpDrvFrameDt = 1f / 60f;   // smoothed render frame time (fade)

    private delegate uint MpPlayClipFn(uint uid, ushort layer, object ptr, float fade, float norm, float speed, int mask);
    private MpPlayClipFn? _mpPlayFast;
    private bool _mpPlayFastTried;
    private object?[]? _mpPlayArgs;              // fallback: reused args array

    // [MpDrive] accumulators (10 s window)
    private int _mpDrvCalls, _mpDrvSkips, _mpDrvErrs, _mpDrvFrames, _mpDrvUpdDriven;
    private long _mpDrvTicks, _mpDrvMaxTicks, _mpDrvAlloc, _mpDrvWinStart;

    private bool MpDriveWanted()
    {
        if (!_mpCopyDrive || _mpState != MpState.Playing) return false;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Driven: true }) return true;
        return false;
    }

    // Called after every state change (Play / Resume / Freeze / Stop / let-go / shutdown) and from the 10 Hz tick:
    // turns the per-frame scrub on / off so nothing runs while it isn't needed.
    private void MpDriveSync()
    {
        bool want = MpDriveWanted();
        if (want == _mpDriving) return;
        if (want) MpDriveStart(); else MpDriveStop();
    }

    private void MpDriveStart()
    {
        _mpDriving = true;
        _mpDrvCalls = _mpDrvSkips = _mpDrvErrs = _mpDrvFrames = _mpDrvUpdDriven = 0;
        _mpDrvTicks = _mpDrvMaxTicks = _mpDrvAlloc = 0;
        _mpDrvWinStart = Stopwatch.GetTimestamp();
        _mpDrvLateFrame = Time.frameCount;   // grace: the postfix gets 2 frames before Update would cover for it
        _mpDrvLastNow = -1f;
        _mpFaceWinStart = _mpDrvWinStart;   // [MpFace] window runs with the drive's
        _mpFaceCalls = _mpFaceSkips = _mpFaceDancers = 0;
        _mpFaceTicks = _mpFaceMaxTicks = 0;
        if (MpLateInstallHook()) { _mpDriveLateOn = true; MpLateSync(); }   // per rendered frame (.FrameHook.cs)
        else
        {
            // Fallback (hook failed / CameraManager not loaded yet): the plugin tick, as fast as the user lets us.
            try { _mpDriveRate = _services.Framework.RequestUpdateRate(MpDriveHz); } catch { _mpDriveRate = null; }
            if (!_mpLateHookTried) _services.Log.Warning("[MpDrive] CameraManager not loaded — dancers on the framework tick this time");
        }
        MsRateCheck();   // the PLAY panel's "may look choppy" line: only on the fallback (MotionStudio.RateWarn.cs)
        HsOnDriveStart();   // hair / cloth smoothing while Playing (MotionStudio.HairSmooth.cs)
        BsOnDriveStart();   // blob shadows follow the hips while Playing (MotionStudio.BlobShadow.cs)
        _mpDriveTick ??= MpDriveFrame;
        _services.Framework.Update += _mpDriveTick;
        MsInfo($"[MpDrive] start dancers={MpOnStage()} layer={_mpPlayLayer} via={(_mpDriveLateOn ? "lateupdate-postfix" : "update(fallback)")} " +
               $"fade={(_mpDriveLateOn ? "auto per frame" : _mpDriveFade.ToString("0.###", CultureInfo.InvariantCulture))} " +
               $"bound={(MpPlayFast() != null ? "compiled" : "reflection")} rateScope={_mpDriveRate?.IsActive.ToString() ?? "n/a"} " +
               $"effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
    }

    private void MpDriveStop()
    {
        BsOnDriveStop();   // FIRST, even with the drive already off: blob shadows back on stop / dispose (held while paused)
        if (!_mpDriving) return;
        _mpDriving = false;
        MpDriveReport(final: true);   // before the flags below change: the line names the path it measured
        MpFaceReport(final: true);
        HsOnDriveStop();   // hair / cloth: the game's own rate + params back (pause / stop / dispose)
        _mpDriveLateOn = false;
        MpLateSync();   // the postfix stays installed; inert unless the camera uses it
        try { if (_mpDriveTick != null) _services.Framework.Update -= _mpDriveTick; } catch { }
        try { _mpDriveRate?.Dispose(); } catch { }
        _mpDriveRate = null;
    }

    // Update handler (only subscribed while driving): the exits + the reports. With the per-frame hook live it drives only
    // when the postfix hasn't run for > 2 frames; on the fallback it drives every tick.
    private void MpDriveFrame(float dt)
    {
        if (!MpDriveWanted()) { MpDriveStop(); return; }
        if (!_mpDriveLateOn || Time.frameCount - _mpDrvLateFrame > 2)
        {
            if (_mpDriveLateOn) _mpDrvUpdDriven++;
            MpDriveDancers(_mpDriveFade);
            BsFrame();   // fallback / skipped-postfix frames: blob shadows too (once per frame)
        }
        MpDriveMaybeReport();
        MpFaceMaybeReport();
    }

    // Shared CameraManager.LateUpdate postfix → here, once per rendered frame while driving (hot, 0 B).
    private void MpDriveLate()
    {
        if (!_mpDriving || _mpState != MpState.Playing) return;   // the Update handler owns the exits
        int f = Time.frameCount;
        if (f == _mpDrvLateFrame) return;                         // never twice in one frame
        _mpDrvLateFrame = f;
        float now = MpNow, fdt = now - _mpDrvLastNow;
        _mpDrvLastNow = now;
        if (fdt > 0f && fdt < 0.25f) _mpDrvFrameDt += (fdt - _mpDrvFrameDt) * 0.1f;   // EMA; a hitch / first frame ignored
        MpDriveDancers(Math.Clamp(_mpDrvFrameDt * MpFrameFadeK, MpFrameFadeMin, MpFrameFadeMax));
        HsFrame();   // hair / cloth smoothing (MotionStudio.HairSmooth.cs): one bool check when idle
        BsFrame();   // blob shadows under the hips (MotionStudio.BlobShadow.cs) — after this frame's pose read, before render
    }

    // One drive pass. Hot path: one clock read, then per dancer field checks + one bound native call. A copy that isn't ready
    // yet is skipped (it joins at the current shared time once ready); a dancer's FIRST pose goes through MpPushDancer
    // (reflection, once per dancer per group — not timed as a scrub).
    private void MpDriveDancers(float fade)
    {
        _mpDrvFrames++;
        float abs = (float)MpAbsSec();
        MpClothWatch(abs);   // loop wrap / seek → cloth one-frame reset when autoreset is on; one bool check when off (.Cloth.cs)
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null || !d.Driven || !d.Ready || d.Clip == null || d.Uid == 0) continue;
            n++;
            MpFaceApply(d, i, abs);   // face first: it keeps moving while a shorter motion holds its last body pose
            if (!_mpBodyOn) continue; // Body chip off: faces only (body handed back to the game, .Body.cs)
            float norm = MpDancerNorm(d.Clip, abs);
            if (norm == d.LastNorm) { _mpDrvSkips++; continue; }
            if (!d.Laid) { MpPushDancer(d, norm, 0f); continue; }
            long a0 = GC.GetAllocatedBytesForCurrentThread(), t0 = Stopwatch.GetTimestamp();
            if (MpScrub(d.Clip.Clip, d.Uid, _mpPlayLayer, fade, norm)) d.LastNorm = norm;
            long dtk = Stopwatch.GetTimestamp() - t0;
            _mpDrvAlloc += GC.GetAllocatedBytesForCurrentThread() - a0;
            _mpDrvCalls++;
            _mpDrvTicks += dtk;
            if (dtk > _mpDrvMaxTicks) _mpDrvMaxTicks = dtk;
        }
        _mpDrvDancers = n;
    }


    // Speed-0 PlayClip at `norm` on `uid`. Also the "one final call" Freeze makes is the regular Freeze PlayClip.
    private bool MpScrub(ApClip c, uint uid, ushort layer, float fade, float norm)
    {
        try
        {
            var fast = MpPlayFast();
            if (fast != null) { fast(uid, layer, c.Ptr, fade, norm, 0f, _mpMask); return true; }
            var api = ApClipApiGet();
            if (api == null) return false;
            var args = _mpPlayArgs ??= new object?[9];
            args[0] = uid; args[1] = layer; args[2] = c.Ptr; args[3] = fade; args[4] = norm;   // value boxes: fallback only
            args[5] = 0f; args[6] = 1f; args[7] = _mpMask; args[8] = 1f;
            api.PlayClip.Invoke(null, args);
            return true;
        }
        catch (Exception ex)
        {
            if (++_mpDrvErrs <= 3) _services.Log.Warning($"[MpDrive] PlayClip failed: {ApMsg(ex)}");
            return false;
        }
    }

    // PlayClip(uint, ushort, ExternalBlobPtr<AnimationClipBlob>, float fade, float normTime, float speed, float weight,
    // int mask, float normEnd) compiled as a static call with weight = normEnd = 1 baked in (expression trees bind
    // interop statics fine — Plugin-Performance-Rules.md §6). null = binding failed → reflection fallback.
    private MpPlayClipFn? MpPlayFast()
    {
        if (_mpPlayFast != null || _mpPlayFastTried) return _mpPlayFast;
        _mpPlayFastTried = true;
        var api = ApClipApiGet();
        if (api == null) { _mpPlayFastTried = false; return null; }   // not available yet: retry next time
        try
        {
            var ps = api.PlayClip.GetParameters();
            var uid = Expression.Parameter(typeof(uint), "uid");
            var layer = Expression.Parameter(typeof(ushort), "layer");
            var ptr = Expression.Parameter(typeof(object), "ptr");
            var fade = Expression.Parameter(typeof(float), "fade");
            var norm = Expression.Parameter(typeof(float), "norm");
            var speed = Expression.Parameter(typeof(float), "speed");
            var mask = Expression.Parameter(typeof(int), "mask");
            var call = Expression.Call(api.PlayClip,
                Expression.Convert(uid, ps[0].ParameterType), Expression.Convert(layer, ps[1].ParameterType),
                Expression.Convert(ptr, ps[2].ParameterType), Expression.Convert(fade, ps[3].ParameterType),
                Expression.Convert(norm, ps[4].ParameterType), Expression.Convert(speed, ps[5].ParameterType),
                Expression.Constant(1f, ps[6].ParameterType), Expression.Convert(mask, ps[7].ParameterType),
                Expression.Constant(1f, ps[8].ParameterType));
            Expression body = api.PlayClip.ReturnType == typeof(uint) ? call : Expression.Block(call, Expression.Constant(0u));
            _mpPlayFast = Expression.Lambda<MpPlayClipFn>(body, uid, layer, ptr, fade, norm, speed, mask).Compile();
        }
        catch (Exception ex) { _services.Log.Warning($"[MpDrive] PlayClip bind failed, using reflection: {ApMsg(ex)}"); }
        return _mpPlayFast;
    }


    private void MpDriveMaybeReport()
    {
        if (Stopwatch.GetTimestamp() - _mpDrvWinStart >= 10 * Stopwatch.Frequency) MpDriveReport(final: false);
    }

    // Cold: once per 10 s while driving + once on stop. us/dancer = one PlayClip (the per-dancer per-frame body cost).
    private void MpDriveReport(bool final)
    {
        long now = Stopwatch.GetTimestamp();
        double sec = (now - _mpDrvWinStart) / (double)Stopwatch.Frequency;
        if (MsDiag && (_mpDrvCalls + _mpDrvSkips > 0 || final))   // the line is built only with diagnostics on
        {
            double us = 1e6 / Stopwatch.Frequency;
            var inv = CultureInfo.InvariantCulture;
            MsInfo(
                $"[MpDrive] {(final ? "stop " : "")}{sec.ToString("0.0", inv)}s via={(_mpDriveLateOn ? "frame" : "update")} " +
                $"frames={_mpDrvFrames} ({(sec > 0 ? _mpDrvFrames / sec : 0).ToString("0.0", inv)}/s) upd-driven={_mpDrvUpdDriven} " +
                $"dancers={_mpDrvDancers} calls={_mpDrvCalls} skips={_mpDrvSkips} errs={_mpDrvErrs} " +
                $"avg={(_mpDrvCalls > 0 ? _mpDrvTicks * us / _mpDrvCalls : 0).ToString("0.0", inv)}us/dancer " +
                $"max={(_mpDrvMaxTicks * us).ToString("0.0", inv)}us alloc={(_mpDrvCalls > 0 ? _mpDrvAlloc / _mpDrvCalls : 0)}B/call " +
                $"fade={(_mpDriveLateOn ? Math.Clamp(_mpDrvFrameDt * MpFrameFadeK, MpFrameFadeMin, MpFrameFadeMax) : _mpDriveFade).ToString("0.0000", inv)}s " +
                $"effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
        }
        _mpDrvCalls = _mpDrvSkips = _mpDrvFrames = _mpDrvUpdDriven = 0;
        _mpDrvTicks = _mpDrvMaxTicks = _mpDrvAlloc = 0;
        _mpDrvWinStart = now;
    }
}
