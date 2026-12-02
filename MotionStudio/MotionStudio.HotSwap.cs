using System;
using System.Globalization;
using Stellar.PhotoStudio.Songs;

namespace Stellar.PhotoStudio;

// Motion Studio — HOT SWAP: a dancer's files (Dance combo, a layer added / replaced / removed) change WHILE the group
// plays. The dancer stays on stage and keeps dancing its OLD clip; its new (dance + layers) set converts in the background
// exactly as Play all would (same converter job, same key → T-pose / 60 FPS / skirt / partial / beast fixes, same layer
// merge, same rig the dancer had at Play all), over the GROUP's part (_mpGroupStart.._mpGroupEnd, not the sliders as they
// are now). When it lands, the new clip replaces the old one at the CURRENT shared absolute time (PlayClock.Norm of
// MpAbsSec — the clock the others, the music and the camera already follow), with one cross-fade (MpEnterFade). Nothing
// else is touched: the clock, Loop, the other dancers, the music and the camera carry on. A file shorter than the current
// time clamps to normTime 1 = holds its last pose, as in Play all.
//
// Only while Playing: Loading / Frozen / Idle keep the old rule (the dancer lets go and picks its set up at the next Play
// all). Stand still, or a file not scanned / unreadable, also lets go. A second change supersedes the first: its queued
// set is replaced, its running job cancelled (the worker's late result is dropped by ApVmdFinish). Stop / let-go / logout
// drop the pending swaps.
//
// Threading / cost (Plugin-Performance-Rules.md §7): conversion runs on the converter's worker thread (ApVmdBegin);
// the main thread does the key build + one ApVmdBegin per swap (event-driven, once per pick) and, on finish, one cache
// entry + one PlayClip. The 10 Hz tick only checks one counter while nothing is queued. One job at a time: the converter
// is shared with Play all, Motion fixes and the probe, so a swap waits while any of them holds it.
internal sealed partial class MotionStudio
{
    private ApVmdJob? _msSwapJob;
    private MpDancer? _msSwapFor;
    private MpNeed? _msSwapNeed;
    private int _msSwapQueued;   // dancers with a Swap waiting for the converter

    /// <summary>A playing dancer's files just changed (d.Motion / d.Layers already updated). true = handled here (it keeps
    /// dancing, the new set follows); false = the caller applies the old rule (let go → idle).</summary>
    private bool MsHotSwap(MpDancer d)
    {
        if (_mpState != MpState.Playing || d.Clip == null || !d.Driven) return false;
        if (d.Motion is not { Last: > 0 } f) { MsSwapDrop(d); return false; }   // Stand still / not scanned / unreadable
        MsSwapDrop(d);   // supersede a queued or running swap of this dancer
        PlayClock.FilePart(_mpGroupStart, _mpGroupEnd, _mpGroupFps, f.Fps, f.Last, out int s, out int e);
        var skirt = MpSkirtFor(d);
        string key = MpClipKey(f, s, e, d.RigHash, skirt, out var tpose) + MpLayersKey(d);
        _mpErr = "";
        if (d.Clip.Key == key) { MpStatusDirty(); return true; }   // picked back to what it is dancing
        var n = new MpNeed { Key = key, File = f, Layers = d.Layers.Count > 0 ? d.Layers.ConvertAll(l => l.Path) : null,
                             Start = s, End = e, Tpose = tpose, Fps = f.Fps, Skirt = skirt, RigHash = d.RigHash,
                             PartialUp = _mpPartialUp, PartialAlign = _mpPartialAlign, Legs = _mpLegFollow, BeastFour = _mpBeastFour };
        if (MpCached(key) is { } hit) { MsSwapApply(d, hit); return true; }
        d.Swap = n;
        _msSwapQueued++;
        MpStageLog($"swap: {MpSwapWho(d)} → {f.Name}{(n.Layers == null ? "" : $" + {n.Layers.Count} layer(s)")} queued (keeps dancing the old one)");
        MsSwapPump();
        MpStatusDirty();
        return true;
    }

    // Forget this dancer's pending swap (queued or converting).
    private void MsSwapDrop(MpDancer d)
    {
        if (d.Swap != null) { d.Swap = null; _msSwapQueued--; }
        if (_msSwapFor == d && _msSwapJob != null)
        {
            ApVmdCancel(_msSwapJob);
            _msSwapJob = null; _msSwapFor = null; _msSwapNeed = null;
        }
    }

    private void MsSwapDropAll()
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) d.Swap = null;
        _msSwapQueued = 0;
        if (_msSwapJob != null) ApVmdCancel(_msSwapJob);
        _msSwapJob = null; _msSwapFor = null; _msSwapNeed = null;
    }

    // Next queued swap → the converter, when it's free. Event-driven + the 10 Hz tick (another job may have held it).
    private void MsSwapPump()
    {
        if (_msSwapQueued <= 0 || _msSwapJob != null || _apVmdJob != null || !MpGroupActive) return;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d?.Swap is not { } n) continue;
            d.Swap = null; _msSwapQueued--;
            if (MpCached(n.Key) is { } hit) { MsSwapApply(d, hit); continue; }   // a Motion fixes job made it meanwhile
            int epoch = _mpEpoch.Value;   // a Stop before it finishes makes its result stale (MotionStudio.Stop.cs)
            var job = new ApVmdJob { Name = "mp" + (++_mpSeq), VmdPath = n.File.Path, LayerPaths = n.Layers, Start = n.Start, End = n.End,
                                     TposeDeg = n.Tpose, Fps = n.Fps, PartialUp = n.PartialUp, PartialAlign = n.PartialAlign,
                                     LegFollow = n.Legs, BeastFour = n.BeastFour, Done = (j, c) => MsSwapDone(j, c, epoch) };
            MpSkirtJob(job, n.Skirt);
            var rig = MpRigFor(n, job);
            _msSwapJob = job; _msSwapFor = d; _msSwapNeed = n;
            MpStageLog($"swap: convert {n.File.Name} frames {n.Start}..{n.End} on rig {MpRigShort(n.RigHash)} for {MpSwapWho(d)}");
            try { ApVmdBegin(job, rig); }
            catch (Exception ex)
            {
                _services.Log.Warning($"[MotionStudio] swap convert {n.File.Name}: {ex}");
                ApVmdCancel(job);
                _msSwapJob = null; _msSwapFor = null; _msSwapNeed = null;
                MsSwapFailed(d, n);
                continue;
            }
            return;   // one job at a time
        }
    }

    // MAIN THREAD (ApVmdFinish). Not called for a cancelled job.
    private void MsSwapDone(ApVmdJob job, ApClip? clip, int epoch)
    {
        if (job != _msSwapJob) return;
        if (!_mpEpoch.IsCurrent(epoch))   // the group it was for was stopped meanwhile: never apply it to a dancer
        {
            _msSwapJob = null; _msSwapFor = null; _msSwapNeed = null;
            MpDropStaleClip(job, clip);
            MpStageLog($"swap: {job.Name} finished after a Stop — dropped");
            return;
        }
        var d = _msSwapFor!;
        var n = _msSwapNeed!;
        _msSwapJob = null; _msSwapFor = null; _msSwapNeed = null;
        if (clip == null || !_apVmdInfo.TryGetValue(job.Name, out var info)) { MsSwapFailed(d, n); MsSwapPump(); return; }
        ApVmdLoop(clip, false);   // driven at speed 0 by the shared clock (as Play all's clips)
        var e = new MpClip { Key = n.Key, Path = n.File.Path, Name = n.File.Name, Clip = clip, Frames = info.Frames,
                             Start = info.Start, Length = info.Length, Fps = info.Fps, Face = info.Face };
        _mpCache.Add(e);   // freed by the next Play all's trim when nobody dances it
        if (MpGroupActive && d.Clip != null && MsSlotOf(d) >= 0) MsSwapApply(d, e);
        MpStatusDirty();
        MsSwapPump();
    }

    // A foreign rig the converter can't handle → once more on yours (as Play all does); else red line, old clip dances on.
    private void MsSwapFailed(MpDancer d, MpNeed n)
    {
        if (n.RigHash != _mpRigHash && MsSlotOf(d) >= 0)
        {
            MpStageLog($"swap: {n.File.Name} on rig {MpRigShort(n.RigHash)} failed — converting it on your rig instead");
            n.RigHash = _mpRigHash;
            n.Key = MpClipKey(n.File, n.Start, n.End, _mpRigHash, n.Skirt, out var tpose) + MpLayersKey(d);
            n.Tpose = tpose;
            d.Swap = n; _msSwapQueued++;
            return;
        }
        MpFail("ms.err.badFile", n.File.Name);
    }

    // The new clip takes over at the current shared time: one cross-fade PlayClip now; the drive carries on from there.
    private void MsSwapApply(MpDancer d, MpClip c)
    {
        d.Clip = c;
        d.LastNorm = -1f;
        if (c.Face == null && d.Face != null) MpFaceRelease(d);   // the new set keys no face → the game's own face back
        float abs = (float)MpAbsSec();
        float norm = MpDancerNorm(c, abs);
        if (d.Laid && d.Ready && d.Uid != 0 && _mpBodyOn && MpScrub(c.Clip, d.Uid, _mpPlayLayer, MpEnterFade, norm)) d.LastNorm = norm;
        MpStageLog($"swap: {MpSwapWho(d)} now dances {c.Name} from {MpTime(abs)} (norm {norm.ToString("0.000", CultureInfo.InvariantCulture)})");
        MpDriveSync();
    }

    private int MsSlotOf(MpDancer d)
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] == d) return i;
        return -1;
    }

    private string MpSwapWho(MpDancer d) { int s = MsSlotOf(d); return s >= 0 ? MpRowName(s) : "?"; }
}
