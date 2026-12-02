using System;

namespace Stellar.PhotoStudio;

// Motion Studio — Stop is AUTHORITATIVE (bug 2026-12-02: after Play all → Stop, sometimes a cloned player / copy kept
// dancing while You stopped).
//
// Why it could happen: the old MpStopGroup set _mpState = Idle only at its END, after releasing every dancer in one
// unguarded loop. Anything that threw on the way (the camera exit, a swap drop, one dancer's let-go) aborted the loop
// with the state still Playing and the dancers after that point still Clip + Driven — and the 10 Hz tick's MpDriveSync
// backstop then re-subscribed the per-tick drive for exactly those dancers (MpDriveWanted = Playing + anyone Driven).
// You (slot 0) is released first, so the visible result was "a copy dances on". (The throwing step is not confirmed
// in-game yet — the per-dancer line below is there to catch it.) Separately, a copy's idle restore
// (ResetAction + PlayCurrentState) reported its failures only in the diagnostics trace, so a copy left on our last pose
// was silent too.
//
// Now: (1) the epoch is bumped and the state goes Idle FIRST, the drive is unsubscribed second — nothing after that can
// put a dancer back on the clock; (2) every step and every dancer runs in its own try/catch, and each dancer's fields are
// cleared whatever happened; (3) every later start / apply (conversion done, hot-swap done, count-in at 0) checks the
// epoch it was queued under (PlayEpoch.cs) and drops itself when stale; (4) one [MpStage] stop line per dancer (slot,
// kind, uid, state before, what the release / reset did) — always logged, Stop is a cold user action — so a repro shows
// which dancer was missed and why.
internal sealed partial class MotionStudio
{
    private readonly PlayEpoch _mpEpoch = new();

    private void MpStopGroup(bool reset)
    {
        _mpEpoch.Bump();
        _mpState = MpState.Idle;   // FIRST: MpDriveWanted / MpDriveSync can no longer re-drive anyone, even if a step throws
        _msPosed = false;
        MpDriveStop();             // no scrub may run after this
        try { MpCamExit("stop", final: false); }   // MMD camera released with the group (MotionStudio.Camera.cs)
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] stop: camera exit failed {ApMsg(ex)}"); }
        try { MsSwapDropAll(); }   // pending file swaps end with the group (MotionStudio.HotSwap.cs)
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] stop: swap drop failed {ApMsg(ex)}"); }
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) MpStopDancer(d, i, reset);
        // Any model we made that is NOT in the list above can't be reached by it: released + recycled, one
        // "[MpStage] orphan:" line each (MotionStudio.Made.cs) — expected to find none.
        try { MsOrphanSweep("stop"); }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] stop: orphan sweep failed {ApMsg(ex)}"); }
        _mpPosComp = null;
        MpMusicSync();
        MpStatusDirty();
    }

    // One dancer back to idle. A failure is logged and never stops the others; the dancer is off the clock either way.
    private void MpStopDancer(MpDancer d, int slot, bool reset)
    {
        var clip = d.Clip;
        bool laid = d.Laid, driven = d.Driven;
        string outcome;
        try { outcome = MpDancerLetGo(d, reset, MpStopFade, stop: true); }
        catch (Exception ex) { outcome = "LET-GO FAILED " + ApMsg(ex); }
        d.Need = null; d.Clip = null; d.Driven = false; d.Laid = false; d.LastNorm = -1f;
        if (clip == null && !driven) return;   // Stand still / not in this group: nothing to report
        _services.Log.Info($"[MpStage] stop: {MpRowName(slot)} (slot {slot}, {MpDancerKind(d)}) uid={d.Uid} ready={d.Ready} " +
                           $"clip={clip?.Name ?? "-"} laid={laid} driven={driven} -> {outcome}; now driven={d.Driven}");
    }

    // A conversion whose result came back stale: its clip (unique per job, "mp<seq>") is in nobody's cache — free it
    // (ApClipRemove: layers stopped, native free 1 s later) so it doesn't leak until logout.
    private void MpDropStaleClip(ApVmdJob job, ApClip? clip)
    {
        _apVmdInfo.Remove(job.Name);
        if (clip != null && _apClips.ContainsKey(job.Name)) ApClipRemove(job.Name);
    }

    private static string MpDancerKind(MpDancer d) =>
        d.IsYou ? "you" : d.Ghost == 0 ? "photo copy" : d.Summon != null ? "clone player (summon)" : d.IsMonster ? "monster" : "ghost";
}
