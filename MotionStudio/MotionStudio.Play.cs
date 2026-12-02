using System;
using System.Linq.Expressions;
using Stellar.PhotoStudio.Songs;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — the group on stage. ONE shared clock for every dancer (You included): shared time t (seconds) runs over
// the part [start, end] (absolute frames at the group's reference rate _mpGroupFps, the PART sliders — MotionStudio.
// Fps.cs); each dancer's normTime = (start/groupFps + t − clipStart/clipFps) / clipLength, clamped to 0..1 — so a 60 FPS
// file and a 30 fps one share the clock in seconds. A shorter motion holds its last pose until the part ends, and Loop
// restarts the WHOLE group (t wraps). Every dancer is driven the same way: per-tick speed-0 PlayClip at that normTime on
// layer _mpLayer (default 0)
// — MotionStudio.CopyDrive.cs. On "You" a speed-1 PlayClip would also work, but one clock for all keeps them in
// lockstep and makes Freeze / Frame / Resume trivially shared.
//
//   Pause        → (the primary PLAY pill, MotionStudio.Pause.cs; state Frozen) the clock stops at the current time, one
//                  final pose per dancer; per-tick drive off; music paused; the camera holds (it reads the clock).
//                  While paused the slider re-poses everyone from the 10 Hz tick (unchanged normTimes skipped), and the
//                  exact-frame box / ‹ › (MotionStudio.FrameRow.cs) pose a given frame (MpFreezeAt).
//   Resume       → the clock continues from the paused time (the same pill).
//   Stop         → every dancer released + reset (ResetAction + PlayCurrentState — ECS-Animation-Rukhanka.md: never
//                  StopAnimatorLayer on layer 0), clips stay cached. Every copy STAYS on the stage — photo copies,
//                  Clone player copies and mpghostplay ghosts alike (row, motion pick, position kept).
//   You walk    → (moved > 0.25 m) your row lets go: no more PlayClips on you, NO reset (the game's locomotion already
//                  owns the base layer — a reset would snap it); the copies dance on.
internal sealed partial class MotionStudio
{
    private const float MpMoveCancel = 0.25f, MpScrubFade = 0.1f, MpEnterFade = 0.2f, MpStopFade = 0.3f;

    private int   _mpGroupStart, _mpGroupEnd;   // part of the group on stage (frames at _mpGroupFps)
    private int   _mpGroupSerial;               // +1 per Play all (music re-seeks on a new group)
    private float _mpT0, _mpFrozenT, _mpFrameT;
    private bool  _mpFrameTouched;

    // "You" movement watch: Position getter bound once per proxy type (no per-poll reflection).
    private object? _mpPosComp;
    private Type? _mpPosType;
    private Func<object, Vector3>? _mpPosGet;
    private Vector3 _mpPos0;

    private float MpNow => _services.Framework.TimeNow;
    private bool  MpGroupActive => _mpState is MpState.Playing or MpState.Frozen;
    private float MpPartLen => (_mpGroupEnd - _mpGroupStart) / (float)_mpGroupFps;
    private float MsIdleLen => Math.Max(0, _mpEnd - _mpStart) / (float)_mpRefFps;   // the part the sliders set (stopped)

    // Shared ABSOLUTE time in seconds (frame 0 of every file = 0 s): part start + shared time. Camera, faces, cloth, music.
    private double MpAbsSec() => _mpGroupStart / (double)_mpGroupFps + MpSharedT();

    // Every assigned motion scanned and readable, at least one dancer with a motion, converter free.
    private bool MpCanPlay
    {
        get
        {
            if (_mpState == MpState.Loading || MpBusyOther) return false;
            bool any = false;
            for (int i = 0; i <= _mpCopyCount; i++)
            {
                var f = _mpDancers[i]?.Motion;
                if (f == null) continue;
                if (f.Last <= 0) return false;
                any = true;
            }
            return any;
        }
    }

    private int MpOnStage()
    {
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i]?.Clip != null) n++;
        return n;
    }

    // Red header line until the next action. Stored as key + argument so a language switch re-words it (MsRelocalizeErr).
    private string _mpErrKey = "", _mpErrArg = "";

    private void MpFail(string key, string arg = "")
    {
        _mpErrKey = key; _mpErrArg = arg;
        _mpErr = arg.Length > 0 ? LF(key, arg) : L(key);
        MpStatusDirty();
    }

    private void MsRelocalizeErr() { if (_mpErr.Length > 0 && _mpErrKey.Length > 0) MpFail(_mpErrKey, _mpErrArg); }

    private void MpFailBadFile(MpFile f) => MpFail("ms.err.badFile", f.Name);

    // ── Play all ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpPlayAll()
    {
        if (!MpCanPlay) return;
        _mpErr = "";
        MpStatusDirty();
        if (MpGroupActive) MpStopGroup(reset: true);
        try { MpBeginLoad(); }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MotionStudio] play all: {ex}");
            MpCancel();
            MpFail("ms.err.play");
        }
    }

    // Every need is in (MpPumpLoad). Copies not ready yet join the clock when they are (the drive skips them till then).
    private void MpStartGroup()
    {
        _mpGroupStart = _mpStart;
        _mpGroupEnd = Math.Max(_mpEnd, _mpStart + 1);
        _mpGroupFps = _mpRefFps;   // the part's units (MotionStudio.Fps.cs); kept for the whole group
        _mpPlayLayer = _mpLayer;
        _mpGroupSerial++;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null) continue;
            d.Clip = d.Need?.Done;
            d.Need = null;
            d.Driven = d.Clip != null;
            d.Laid = false;
            d.ActCleared = false;   // each group clears the game's action once before its first pose (MpPushDancer)
            d.LastNorm = -1f;
        }
        var you = MpYou;
        if (you.Clip != null)
        {
            var m = ApPlayerEntity() == null ? null : ApResolveModel(clone: false);
            you.Uid = m?.Uid ?? 0;
            you.Ready = you.Uid != 0;
            if (you.Ready) MpBindPos(m!);
            else { you.Clip = null; you.Driven = false; MpStageLog("play: couldn't reach your character — you sit this one out"); }
        }
        MpCamCaptureAnchor();   // MMD camera stage anchor = where you stand now, facing (MotionStudio.Camera.cs)
        int n = MpOnStage();
        if (n == 0) { _mpState = MpState.Idle; _msPoseAt = -1f; MpFail("ms.err.reach"); return; }
        // Posed from stopped (MotionStudio.Pause.cs): the group comes up PAUSED at that time instead of playing.
        bool posed = _msPoseAt >= 0f;
        _mpFrozenT = _mpFrameT = posed ? MpSnapT(MathF.Min(_msPoseAt, MpPartLen)) : 0f;
        _msPoseAt = -1f;
        _msPosed = posed;
        _mpState = posed ? MpState.Frozen : MpState.Playing;
        _mpT0 = MpNow;
        MpLkAnchorStart();   // a room-started group takes its time from the Link clock (MotionStudio.LinkSync.cs)
        _mpFrameTouched = false;
        MpClothNewGroup();   // cloth auto-reset: each dancer's first PlayClip resets it (MpPushDancer), not a "jump"
        MpStageLog($"play: {n} dancer(s), part {MpTime(_mpGroupStart / (float)_mpGroupFps)}..{MpTime(_mpGroupEnd / (float)_mpGroupFps)} " +
                   $"(frames {_mpGroupStart}..{_mpGroupEnd} at {_mpGroupFps} fps), layer {_mpPlayLayer}, loop {_mpLoop}");
        MpDriveSync();
        MpMusicSync();
        MpCamSync();   // Camera chip on → the camera takes over from the first frame (MotionStudio.CameraPanel.cs)
        if (posed) MsPosedDone();
        MpStatusDirty();
    }

    // ── shared clock ──────────────────────────────────────────────────────────────────────────────────────────────
    // Seconds into the shared part (Frozen: the held time).
    private float MpSharedT()
    {
        if (_mpState == MpState.Frozen) return _mpFrozenT;
        return PlayClock.SharedT(MpNow - _mpT0, MpPartLen, _mpLoop);   // Songs/PlayClock.cs (unit-tested)
    }

    private static float MpDancerNorm(MpClip c, float absSec) => PlayClock.Norm(absSec, c.Start, c.Fps, c.Length);

    // Snap to a whole frame of the group's rate (a 60 FPS group can hold every 60 fps frame).
    private float MpSnapT(float t) => MathF.Round(MathF.Max(0f, t) * _mpGroupFps) / _mpGroupFps;

    // One pose per dancer at the current shared time; unchanged normTimes are skipped. Freeze / frozen scrub / a copy
    // that turned ready while frozen. ≤ 10 Hz.
    private void MpPushAll(float fade)
    {
        float abs = (float)MpAbsSec();
        MpClothWatch(abs);   // frozen scrub > 2 frames / back → cloth one-frame reset when autoreset is on (.Cloth.cs)
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null || !d.Driven || !d.Ready || d.Clip == null || d.Uid == 0) continue;
            MpFaceApply(d, i, abs);   // frozen face / scrub (unchanged weights send nothing)
            if (!_mpBodyOn) continue; // Body chip off: faces only
            float norm = MpDancerNorm(d.Clip, abs);
            if (norm != d.LastNorm) MpPushDancer(d, norm, fade);
        }
    }

    // First pose of a dancer in this group: SetAnimatorLayerData + PlayClip by reflection (once). Later poses: the bound
    // fast PlayClip (MpScrub).
    private void MpPushDancer(MpDancer d, float norm, float fade)
    {
        if (!d.Laid)
        {
            // A running game emote/action would fight our clip: end it first (once per group; a failed lay that
            // retries next tick doesn't re-clear). MotionStudio.ActionClear.cs.
            if (!d.ActCleared) MpClearGameAction(d, d.IsYou ? "You, first pose" : "copy, first pose", idle: false);
            if (!d.IsYou && d.IdleClip == 0) MpIdleSnap(d, "first lay");   // landing read found none: still idle now
            if (d.IsYou) PsYieldYou();   // a POSE panel pose file on you gives way to the dance (.PoseLay.cs)
            if (!MpPlayOn(d.Clip!.Clip, d.Uid, _mpPlayLayer, MpEnterFade, 0f, norm, quiet: false, setLayer: true)) return;
            d.Laid = true;
            d.LastNorm = norm;
            MpClothOnDancer(d, "first pose (Play all start / copy joins)");   // autoreset only (.Cloth.cs)
            if (d.Face is { } f) MpFaceResend(f);   // laying the body (SetAnimatorLayerData) may reset the head too
            return;
        }
        if (MpScrub(d.Clip!.Clip, d.Uid, _mpPlayLayer, fade, norm)) d.LastNorm = norm;
    }

    // ── Stop / let go ─────────────────────────────────────────────────────────────────────────────────────────────
    // Stop ends the dance only; it removes NO model (user 11-18). Cloned players are copies like any other: they keep their
    // row and get the same release + reset, and their visibility / weapon re-assert keeps running (MpGhostShowTick sees
    // them on the stage). A Clone player add in flight is left to finish: its Insert step only waits out Loading, and
    // after Stop the state is Idle, so it lands as an ordinary idle row (MotionStudio.Clone.cs). Probe ghosts
    // (mpghost*, MotionStudio.Ghost.cs) follow the same rule: off-stage ones go on mpghostclear / logout / dispose.
    // Cloth: Stop never touched it — a hand-off uid stays off and a pending one-frame re-enable still fires, as on photo
    // copies; MpRecycle forgets the uid, MpClothShutdown turns everything back on before the copies are recycled.
    private void MpStop()
    {
        MpPlaceExit("Stop");   // the copies stay where they were placed (MotionStudio.Place.cs)
        if (MpGroupActive) MpStopGroup(reset: true);
    }

    // Take one dancer off the stage; returns what happened (the Stop log line, MotionStudio.Stop.cs). reset only matters
    // when a PlayClip was actually sent (Laid) — except on Stop (stop: true), where a ready COPY is reset even without
    // Laid: Stop must leave every copy idle, and on an idle copy the reset is a no-op replay of its own state.
    private string MpDancerLetGo(MpDancer d, bool reset, float fade = MpStopFade, bool stop = false)
    {
        d.Need = null;
        MsSwapDrop(d);      // a file swap queued / converting for it (MotionStudio.HotSwap.cs)
        MpFaceRelease(d);   // normal face + auto-blink back (before the model may be recycled)
        if (d.Clip == null) return "not on stage";
        string r = "nothing sent";
        bool resetIt = reset && (d.Laid || (stop && !d.IsYou && d.Ready && d.Uid != 0));
        if (d.Laid || resetIt)
        {
            _mpIdleSent = false;
            try { r = MpRelease(d, fade, resetIt); }
            catch (Exception ex) { r = "release failed: " + ApMsg(ex); _services.Log.Warning($"[MotionStudio] release: {ex.Message}"); }
            // Hand-back checked, not trusted: L0 read now + ≥ 0.3 s later, idle replayed if still OURS (.StopVerify.cs).
            if (resetIt)
            {
                try { MpStopVerify(d, _mpIdleSent); }
                catch (Exception ex) { MpStageLog($"stop verify: threw {ApMsg(ex)}"); }
            }
        }
        d.Clip = null; d.Driven = false; d.Laid = false; d.LastNorm = -1f;
        if (d.IsYou) _mpPosComp = null;
        return r;
    }

    // A dancer left (pick / ✕ / walked away): the group ends when nobody is left on stage.
    private void MpAfterGroupChange()
    {
        if (MpGroupActive && MpOnStage() == 0)
        {
            _mpEpoch.Bump();   // the group ended: work queued for it is stale (MotionStudio.Stop.cs)
            MpDriveStop();
            _mpState = MpState.Idle;
            MpMusicSync();
        }
        MpDriveSync();
        MpStatusDirty();
    }

    // ── Pause / Resume / Frame slider ─────────────────────────────────────────────────────────────────────────────
    // Pause (or re-pose a paused group) at shared time t (seconds into the part, snapped to a whole frame).
    private void MpFreezeAt(float t)
    {
        if (!MpGroupActive) return;
        _mpErr = "";
        _mpState = MpState.Frozen;
        _mpFrozenT = _mpFrameT = MpSnapT(MathF.Min(t, MpPartLen));
        _mpFrameTouched = false;
        MpDriveSync();          // per-tick drive off …
        MpPushAll(MpScrubFade); // … and one final pose per dancer
        MpMusicSync();
        MpStatusDirty();
    }

    private void MpResume()
    {
        if (_mpState != MpState.Frozen) return;
        _mpState = MpState.Playing;
        _msPosed = false;
        _mpT0 = MpNow - _mpFrozenT;
        _mpFrameTouched = false;
        MpClothOnAll("freeze -> resume");   // autoreset only (.Cloth.cs)
        MpDriveSync();
        MpMusicSync();
        MpStatusDirty();
    }

    // 0..1 over the group's part. Playing: follows the clock until you drag it — then the hand, and the drop seeks
    // everything there on release (MotionStudio.Seek.cs); Frozen: the held pose.
    private float MpFrameGet()
    {
        if (!MpGroupActive) return _mpFrameTouched && MsIdleLen > 0f ? _mpFrameT / MsIdleLen : 0f;   // stopped: the hand
        float len = MpPartLen;
        if (len <= 0f) return 0f;
        if (_mpState == MpState.Frozen) return _mpFrozenT / len;
        if (_mpFrameTouched) { _msSlShown = -1f; return _mpFrameT / len; }   // the hand: exact
        return MsLiveKnob(len);   // the clock: live step, ≥ 1 px moves only (MotionStudio.LiveUi.cs)
    }

    private void MpFrameSet(float v)
    {
        if (!MpGroupActive)
        {
            // Stopped: the knob follows the hand; the release poses everyone there, paused (MotionStudio.Seek.cs / .Pause.cs).
            if (MsCanPose) { _mpFrameT = Math.Clamp(v, 0f, 1f) * MsIdleLen; _mpFrameTouched = true; _msSeekHeld = true; }
            return;
        }
        float t = MpSnapT(Math.Clamp(v, 0f, 1f) * MpPartLen);
        if (_mpState == MpState.Frozen) { _mpFrozenT = t; MpStatusDirty(); }   // re-posed by the 10 Hz tick
        else { _mpFrameT = t; _mpFrameTouched = true; _msSeekHeld = true; }     // seeks on release (.Seek.cs)
    }

    private void MpToggleLoop()
    {
        if (_mpState == MpState.Playing)
        {
            float now = MpSharedT();   // keep the shown position continuous: re-anchor the clock to where it is now
            _mpLoop = !_mpLoop;
            _mpT0 = MpNow - now;
        }
        else _mpLoop = !_mpLoop;
    }

    // ── 10 Hz watch while a group is on stage ─────────────────────────────────────────────────────────────────────
    private void MpWatchPlayback()
    {
        if (!MpGroupActive) return;
        var you = MpYou;
        if (_mpBodyOn && you.Driven && MpMoved())   // Body OFF: the body is the game's anyway, keep your face going
        {
            MpDancerLetGo(you, reset: false);   // the game's locomotion carries on (no reset)
            MpStageLog("you walked away: your row lets go, the copies dance on");
            MpAfterGroupChange();
            if (!MpGroupActive) return;
        }
        if (_mpState == MpState.Frozen) MpPushAll(MpScrubFade);   // slider moves / a copy that just turned ready
    }

    private void MpBindPos(ApModel m)
    {
        _mpPosComp = m.GoComp;
        if (_mpPosComp == null) return;
        var t = _mpPosComp.GetType();
        if (t != _mpPosType) { _mpPosType = t; _mpPosGet = MpBindVec3(t, "Position"); }
        if (_mpPosGet == null) { _mpPosComp = null; return; }
        try { _mpPos0 = _mpPosGet(_mpPosComp); } catch { _mpPosComp = null; }
    }

    // Body ON again after walking with Body OFF: the walk watch starts over from where you stand now.
    private void MpRebasePos()
    {
        if (_mpPosComp == null || _mpPosGet == null) return;
        try { _mpPos0 = _mpPosGet(_mpPosComp); } catch { _mpPosComp = null; }
    }

    private bool MpMoved()
    {
        if (_mpPosComp == null || _mpPosGet == null) return false;   // can't watch → never let go on our own
        Vector3 p;
        try { p = _mpPosGet(_mpPosComp); }
        catch { return true; }                                     // model replaced (e.g. teleport) → the layer is gone too
        float dx = p.x - _mpPos0.x, dz = p.z - _mpPos0.z;
        return dx * dx + dz * dz > MpMoveCancel * MpMoveCancel;
    }

    // Compiled `(object o) => ((T)o).Name` for an IL2CPP proxy property (expression trees bind interop getters fine —
    // Plugin-Performance-Rules.md §6), so the watch costs no reflection per poll.
    private static Func<object, Vector3>? MpBindVec3(Type t, string name)
    {
        for (var cur = t; cur != null; cur = cur.BaseType)
        {
            var p = cur.GetProperty(name, ApInst);
            if (p == null || p.PropertyType != typeof(Vector3) || p.GetGetMethod(true) == null) continue;
            try
            {
                var o = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Func<object, Vector3>>(Expression.Property(Expression.Convert(o, cur), p), o).Compile();
            }
            catch { return null; }
        }
        return null;
    }

    // ── logout / dispose ──────────────────────────────────────────────────────────────────────────────────────────
    // Stop (You reset), recycle every copy, free every clip (ApClipRemove → freed 1 s later by the probe poll; on plugin
    // dispose the probe's dispose right after leaks them on purpose — never free under a live ECS).
    private void MpShutdown()
    {
        _mpEpoch.Bump();    // nothing queued before logout / dispose may start a clip afterwards (MotionStudio.Stop.cs)
        MpCullShutdown();   // culling levers back (LOD thresholds, bounds) while the models still exist (.Cull.cs)
        MpCamExit("logout / dispose", final: true);   // never leave the camera captured (blend restored now: no tick follows)
        MpHideShutdown();   // HIDE ME: your model drawn again (DEFAULT) while it still exists (.HideMe.cs)
        if (_mpJob != null) { ApVmdCancel(_mpJob); _mpJob = null; _mpJobNeed = null; }
        MsSwapDropAll();
        _mpNeeds.Clear();
        MpfShutdown();   // Motion fixes: queued / running re-conversions dropped (MotionStudio.Fixes.cs)
        if (MpGroupActive) MpStopGroup(reset: true);
        else MpDriveStop();
        MsRestoreCancel("logout / dispose"); // a saved line-up being rebuilt: queue dropped (.SongRestore.cs)
        MpCloneCancel("logout / dispose");   // a Clone player add in flight: both models recycled
        MpMonClear("logout / dispose");      // an mpmon probe model not (yet) on the stage (.Monster.cs)
        MpClothShutdown();   // cloth we switched off goes back on while the copies still exist (.Cloth.cs)
        MpGhostClearAll(stage: false);   // ghost probe models not on the stage (stage ghosts recycle below)
        for (int i = _mpCopyCount; i >= 1; i--)
        {
            if (_mpDancers[i] is { } d) MpRecycle(d, i);
            _mpDancers[i] = null;
        }
        _mpCopyCount = 0;
        try { MsMadeReset(); } catch { }   // orphans recycled, registry emptied (MotionStudio.Made.cs)
        MsPreReset();                      // dropped line-up fetches can't answer any more (.SongPrefetch.cs)
        _mpState = MpState.Idle;
        MpVisReset();   // the next login reads your layer / ECS mask again
        foreach (var e in _mpCache) { try { MpFree(e); } catch { } }
        _mpCache.Clear();
        MpPartRecalc();
        MpMusicSync();
        MpStatusDirty();
    }
}
