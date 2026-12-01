using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — "manual drive" for EVERY dancer on stage. In-game 11-18 (build 22600d0): on a photo copy
// (CloneModelForPhoto) a speed-1 PlayClip never advances (one pose held; AnimComp/controller Speed already 1, the
// SetSwitchEnable / SetActionPersistTime fixes in CopyFix.cs changed nothing), but a speed-0 PlayClip at a normTime shows
// that frame correctly (user-confirmed "copy ok", 1387ddf). So while the group plays we scrub every dancer ourselves:
// each IFramework.Update tick, per dancer, PlayClip(uid, layer, its clip, fade, normTime from the SHARED clock, speed 0,
// weight 1, mask, 1) — You included (multi-dancer stage, approved 2026-11-18: one clock keeps everyone in lockstep). The
// shared clock is the one the status line and the music follow, so music sync needs nothing extra.
//
// Fade: each scrub is a cross-fade from the pose on screen to the new frame; ~1.5× the tick interval (0.05 s at ~30 Hz)
// keeps the steps from looking like a slideshow without lagging visibly. Tunable live: `mpcopydrive fade <s>`.
// Cadence: IFramework.Update is the plugin's tick (~30 Hz measured, Plugin-Performance-Rules.md §6), not every frame;
// while driving we ask for MpDriveHz via RequestUpdateRate (clamped / inert without permission) and log what we got.
// Cost: PlayClip is bound once into a compiled typed delegate (no object[] / boxing per call); fallback = reflection
// Invoke with one reused args array (boxes the three floats per call). N dancers × ~0.01 ms (measured 1 dancer: 0.01 ms,
// 0 B per call); a dancer whose normTime didn't move (shorter motion holding its last pose) is skipped. Subscribed to
// Update ONLY while playing. [MpDrive] every 10 s while driving, with the dancer count.
internal sealed partial class MotionStudio
{
    private const int MpDriveHz = 60;

    private bool _mpCopyDrive = true;            // mpcopydrive on|off (off = everyone holds the pose on screen)
    private float _mpDriveFade = 0.05f;          // mpcopydrive fade <s>
    private Action<float>? _mpDriveTick;
    private bool _mpDriving;
    private IUpdateRateScope? _mpDriveRate;
    private int _mpDrvDancers;                   // dancers driven in the last frame (report)

    private delegate uint MpPlayClipFn(uint uid, ushort layer, object ptr, float fade, float norm, float speed, int mask);
    private MpPlayClipFn? _mpPlayFast;
    private bool _mpPlayFastTried;
    private object?[]? _mpPlayArgs;              // fallback: reused args array

    // [MpDrive] accumulators (10 s window)
    private int _mpDrvCalls, _mpDrvSkips, _mpDrvErrs;
    private long _mpDrvTicks, _mpDrvMaxTicks, _mpDrvAlloc, _mpDrvWinStart;

    private bool MpDriveWanted()
    {
        if (!_mpCopyDrive || _mpState != MpState.Playing) return false;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Driven: true }) return true;
        return false;
    }

    // Called after every state change (Play / Resume / Freeze / Stop / let-go / shutdown) and from the 10 Hz tick:
    // subscribes / unsubscribes the per-tick scrub so the Update handler exists only while it is needed.
    private void MpDriveSync()
    {
        bool want = MpDriveWanted();
        if (want == _mpDriving) return;
        if (want) MpDriveStart(); else MpDriveStop();
    }

    private void MpDriveStart()
    {
        _mpDriving = true;
        _mpDrvCalls = _mpDrvSkips = _mpDrvErrs = 0;
        _mpDrvTicks = _mpDrvMaxTicks = _mpDrvAlloc = 0;
        _mpDrvWinStart = Stopwatch.GetTimestamp();
        _mpFaceWinStart = _mpDrvWinStart;   // [MpFace] window runs with the drive's
        _mpFaceCalls = _mpFaceSkips = _mpFaceDancers = 0;
        _mpFaceTicks = _mpFaceMaxTicks = 0;
        try { _mpDriveRate = _services.Framework.RequestUpdateRate(MpDriveHz); } catch { _mpDriveRate = null; }
        MsRateCheck();   // granted? → the PLAY panel's "may look choppy" line (MotionStudio.RateWarn.cs)
        _mpDriveTick ??= MpDriveFrame;
        _services.Framework.Update += _mpDriveTick;
        MsInfo($"[MpDrive] start dancers={MpOnStage()} layer={_mpPlayLayer} fade={_mpDriveFade.ToString("0.###", CultureInfo.InvariantCulture)} " +
                           $"bound={(MpPlayFast() != null ? "compiled" : "reflection")} rateScope={_mpDriveRate?.IsActive.ToString() ?? "n/a"} " +
                           $"effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
    }

    private void MpDriveStop()
    {
        if (!_mpDriving) return;
        _mpDriving = false;
        try { if (_mpDriveTick != null) _services.Framework.Update -= _mpDriveTick; } catch { }
        try { _mpDriveRate?.Dispose(); } catch { }
        _mpDriveRate = null;
        MpDriveReport(final: true);
        MpFaceReport(final: true);
    }

    // Update handler (only subscribed while driving). Hot path: one clock read, then per dancer field checks + one bound
    // native call. A copy that isn't ready yet is skipped (it joins at the current shared time once ready); a dancer's
    // FIRST pose goes through MpPushDancer (reflection, once per dancer per group — not timed as a scrub).
    private void MpDriveFrame(float dt)
    {
        if (!MpDriveWanted()) { MpDriveStop(); return; }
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
            if (MpScrub(d.Clip.Clip, d.Uid, _mpPlayLayer, _mpDriveFade, norm)) d.LastNorm = norm;
            long dtk = Stopwatch.GetTimestamp() - t0;
            _mpDrvAlloc += GC.GetAllocatedBytesForCurrentThread() - a0;
            _mpDrvCalls++;
            _mpDrvTicks += dtk;
            if (dtk > _mpDrvMaxTicks) _mpDrvMaxTicks = dtk;
        }
        _mpDrvDancers = n;
        MpDriveMaybeReport();
        MpFaceMaybeReport();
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

    // Cold: once per 10 s while driving + once on stop.
    private void MpDriveReport(bool final)
    {
        long now = Stopwatch.GetTimestamp();
        double sec = (now - _mpDrvWinStart) / (double)Stopwatch.Frequency;
        if (MsDiag && (_mpDrvCalls + _mpDrvSkips > 0 || final))   // the line is built only with diagnostics on
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            var inv = CultureInfo.InvariantCulture;
            MsInfo(
                $"[MpDrive] {(final ? "stop " : "")}{sec.ToString("0.0", inv)}s dancers={_mpDrvDancers} calls={_mpDrvCalls} ({(sec > 0 ? _mpDrvCalls / sec : 0).ToString("0.0", inv)}/s) " +
                $"skips={_mpDrvSkips} errs={_mpDrvErrs} avg={(_mpDrvCalls > 0 ? _mpDrvTicks * ms / _mpDrvCalls : 0).ToString("0.000", inv)}ms " +
                $"max={(_mpDrvMaxTicks * ms).ToString("0.000", inv)}ms alloc={(_mpDrvCalls > 0 ? _mpDrvAlloc / _mpDrvCalls : 0)}B/call " +
                $"effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
        }
        _mpDrvCalls = _mpDrvSkips = 0;
        _mpDrvTicks = _mpDrvMaxTicks = _mpDrvAlloc = 0;
        _mpDrvWinStart = now;
    }
}
