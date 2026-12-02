using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — conversion queue + clip cache. Play all collects one "need" per DISTINCT (motion, part, rig) among the
// dancers: two copies dancing the same motion share one clip. Cached needs resolve at once; the rest convert one after
// another through the Anim Probe's VMD route (ApVmdBegin: one job at a time, worker thread, Engine/MotionStudio.Engine.Vmd.cs).
// Progress per row (✕ slot while loading): "ready" / "NN%" (the running job) / "waiting" (queued, or its copy still
// loading). Cancel drops the running job (its worker result is discarded) and the queue.
//
// Part per dancer: the PART sliders run over the shared timeline 0..longest dancer. A dancer whose motion is shorter
// converts [min(start, last−1), min(end, last)] and is driven at the SAME absolute VMD time as everyone else, clamped to
// its clip — so it holds its last pose until the group's part ends (MotionStudio.Play.cs). The part is counted in
// reference frames and mapped to each file's own frame rate first (a "60 FPS" file: ×2 — MotionStudio.Fps.cs).
//
// Cache key: file + mtime + dancer part + the ordered layer files ("" without; MpLayersKey, MotionStudio.Layers.cs) + rig hash (first 16 bytes of the DANCER'S OWN RigDefinitionBlob: yours for You and
// photo copies, its own for a Clone player / monster copy — MotionStudio.Rigs.cs; the job converts on that rig)
// + the Motion fixes T-pose angle when that motion has it on + "|fps 60" for a 60 FPS file (MpClipKey,
// MotionStudio.Fixes.cs)
// + the dancer's EFFECTIVE skirt-follow strength / mode / pivot (per-dancer override or global) when it is on
// (MpSkirtKey, MotionStudio.Skirt.cs) — so dancers on one motion at different strengths or rigs get one clip each.
// + "|partial up <rule> align <on|off>" (+ " legs <mode>" when it has legs found by shape) only for a dancer whose rig
// converts in partial-body mode (MpPartialKey, MotionStudio.Partial.cs) — full-body keys unchanged.
// + "|beast stand|four" only for a dancer whose rig is a beast (MpBeastKey, MotionStudio.Beast.cs).
// Kept: what the last Play all needed + whatever is on stage; everything else is freed at the next Play all
// (ApClipRemove: stop its layers, free 1 s later — never under a live sampler).
internal sealed partial class MotionStudio
{
    private sealed class MpClip
    {
        public string Key = "", Path = "", Name = "";
        public ApClip Clip = null!;
        public int Frames, Start;   // Start = the clip's first VMD frame (in the file's own frames)
        public float Length;        // (Frames − 1) / Fps s
        public float Fps = 30f;     // the file's frame rate it was converted at (30, or 60 for a "60 FPS" file)
        public VmdFaceTrack? Face;   // baked VMD face tracks over the same frames (null = none)
    }

    private sealed class MpNeed
    {
        public string Key = "";
        public MpFile File = null!;
        public List<string>? Layers;   // layer file paths on top of File, in order (MotionStudio.Layers.cs); part of Key
        public int Start, End;
        public double Tpose;   // Motion fixes: arm tilt this conversion uses (0 = off), part of Key
        public int Fps;        // Motion fixes "60 FPS": the file's frame rate this conversion uses, part of Key
        public MpSkirtSet Skirt;   // skirt-follow strength + weight mode this conversion uses, part of Key
        public string RigHash = "";   // the rig it converts on (_mpRigBlobs key; yours = _mpRigHash), part of Key
        public PartialUp PartialUp;   // partial-body modes snapshotted with Key (MotionStudio.Partial.cs); full bodies ignore them
        public bool PartialAlign;
        public LegFollow Legs;        // `mplegs follow` mode snapshotted with Key (MotionStudio.Partial.cs)
        public bool BeastFour;        // `mpbeast` mode snapshotted with Key (MotionStudio.Beast.cs; beast rigs only)
        public MpClip? Done;
    }

    private readonly List<MpClip> _mpCache = new();
    private readonly List<MpNeed> _mpNeeds = new();
    private ApVmdJob? _mpJob;
    private MpNeed? _mpJobNeed;
    private byte[] _mpRig = Array.Empty<byte>();
    private string _mpRigHash = "";
    private int _mpSeq;

    private bool MpBusyOther => _apVmdJob != null && _apVmdJob != _mpJob && _apVmdJob != _msSwapJob;   // a probe `vmdload` is running (a hot swap is dropped by Play all)

    private int MpNeedsDone()
    {
        int n = 0;
        foreach (var x in _mpNeeds) if (x.Done != null) n++;
        return n;
    }

    // The PART (reference frames, _mpRefFps — MotionStudio.Fps.cs) in this file's own frames, cut to its length.
    private void MpDancerPart(MpFile f, out int s, out int e)
    {
        e = Math.Min(MpFromRef(_mpEnd, f.Fps, _mpRefFps), f.Last);
        s = Math.Max(0, Math.Min(MpFromRef(_mpStart, f.Fps, _mpRefFps), e - 1));
        if (e <= s) e = s + 1;
    }

    private MpClip? MpCached(string key)
    {
        foreach (var c in _mpCache) if (c.Key == key && _apClips.ContainsKey(c.Clip.Name)) return c;
        return null;
    }

    // Play all, after the old group stopped. false = failed (status says why).
    private bool MpBeginLoad()
    {
        var rig = ApRigBlobCopy(clone: false, out _);
        if (rig == null || rig.Length < 16) { MpFail("ms.err.rig"); return false; }
        _mpRig = rig;
        _mpRigHash = Convert.ToHexString(rig, 0, 16);
        MpCollectRigs();        // before any key: each dancer's own rig hash is part of it (MotionStudio.Rigs.cs)
        MpSkirtLogSummary();
        _mpNeeds.Clear();
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            if (d == null) continue;
            d.Need = null;
            if (d.Motion is not { Last: > 0 } f) continue;
            MpDancerPart(f, out var s, out var e);
            var skirt = MpSkirtFor(d);   // per-dancer override or the global setting → one clip per distinct (strength, mode)
            string key = MpClipKey(f, s, e, d.RigHash, skirt, out var tpose) + MpLayersKey(d);   // "" without layers
            MpNeed? n = null;
            foreach (var x in _mpNeeds) if (x.Key == key) { n = x; break; }
            if (n == null)
            {
                n = new MpNeed { Key = key, File = f, Layers = d.Layers.Count > 0 ? d.Layers.ConvertAll(l => l.Path) : null,
                               Start = s, End = e, Tpose = tpose, Fps = f.Fps, Skirt = skirt, RigHash = d.RigHash,
                               PartialUp = _mpPartialUp, PartialAlign = _mpPartialAlign, Legs = _mpLegFollow, BeastFour = _mpBeastFour,
                               Done = MpCached(key) };
                _mpNeeds.Add(n);
            }
            d.Need = n;
        }
        if (_mpNeeds.Count == 0) { MpFail("ms.err.noDance"); return false; }
        MpTrimCache();
        _mpState = MpState.Loading;
        MpStageLog($"load: {_mpNeeds.Count} distinct motion part(s), {MpNeedsDone()} cached");
        MpPumpLoad();
        return true;
    }

    // Start the next conversion, or the group once every need is in. Also retried by the 10 Hz tick (a probe
    // `vmdload` holds the converter).
    private void MpPumpLoad()
    {
        if (_mpState != MpState.Loading || _mpJob != null) return;
        MpNeed? next = null;
        foreach (var x in _mpNeeds) if (x.Done == null) { next = x; break; }
        if (next == null) { if (!_mlHold) MpStartGroup(); return; }   // a room start waits for its instant (.LinkSync.cs)
        if (MpBusyOther) return;
        // A Motion fixes re-conversion (MotionStudio.Fixes.cs) may have produced this very clip while we waited.
        if (MpCached(next.Key) is { } hit) { next.Done = hit; MpStatusDirty(); MpPumpLoad(); return; }
        int epoch = _mpEpoch.Value;   // a Cancel / Stop before it finishes makes its result stale (MotionStudio.Stop.cs)
        var job = new ApVmdJob { Name = "mp" + (++_mpSeq), VmdPath = next.File.Path, LayerPaths = next.Layers, Start = next.Start, End = next.End,
                                 TposeDeg = next.Tpose, Fps = next.Fps, PartialUp = next.PartialUp, PartialAlign = next.PartialAlign, LegFollow = next.Legs,
                                 BeastFour = next.BeastFour,
                                 Done = (j, c) => MpJobDone(j, c, epoch) };   // one closure per conversion (cold)
        MpSkirtJob(job, next.Skirt);
        var rig = MpRigFor(next, job);
        _mpJob = job;
        _mpJobNeed = next;
        MpStatusDirty();
        MpStageLog($"convert {next.File.Name} frames {next.Start}..{next.End}{(next.Layers == null ? "" : $" + {next.Layers.Count} layer(s)")} on rig {MpRigShort(next.RigHash)}{(job.HipRefRig == null ? " (yours)" : " (dancer's own)")}");
        try { ApVmdBegin(job, rig); }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MotionStudio] convert {next.File.Name}: {ex}");
            ApVmdCancel(job);
            _mpJob = null; _mpJobNeed = null;
            if (MpRigRetryOnYours(next)) MpPumpLoad();
            else MpLoadFailed(next.File.Name);
        }
    }

    // MAIN THREAD (ApVmdFinish). Not called for a cancelled job.
    private void MpJobDone(ApVmdJob job, ApClip? clip, int epoch)
    {
        if (job != _mpJob) return;
        if (!_mpEpoch.IsCurrent(epoch))
        {
            // Queued before a Stop / Cancel that somehow didn't cancel it: never start a group from it.
            _mpJob = null; _mpJobNeed = null;
            MpDropStaleClip(job, clip);
            MpStageLog($"load: {job.Name} finished after a Stop / Cancel — dropped");
            if (_mpState == MpState.Loading) MpCancel();
            return;
        }
        var n = _mpJobNeed!;
        _mpJob = null; _mpJobNeed = null;
        if (clip == null || !_apVmdInfo.TryGetValue(job.Name, out var info))
        {
            if (MpRigRetryOnYours(n)) { MpStatusDirty(); MpPumpLoad(); }   // a foreign rig the converter can't handle
            else MpLoadFailed(n.File.Name);
            return;
        }
        // Driven at speed 0 with our own clock: normTime 1 must stay the LAST frame, never wrap to the first (the clip's
        // loop flag would do that). Loop is the shared clock's job.
        ApVmdLoop(clip, false);
        var e = new MpClip { Key = n.Key, Path = n.File.Path, Name = n.File.Name, Clip = clip, Frames = info.Frames,
                             Start = info.Start, Length = info.Length, Fps = info.Fps, Face = info.Face };
        _mpCache.Add(e);
        n.Done = e;
        MpStatusDirty();
        MpPumpLoad();
    }

    private void MpLoadFailed(string name)
    {
        MpClearNeeds();
        _mpState = MpState.Idle;
        MpFail("ms.err.badFile", name);
    }

    private void MpCancel()
    {
        if (_mpState != MpState.Loading) return;
        _mpEpoch.Bump();   // anything this load queued is stale now (MotionStudio.Stop.cs)
        if (_mpJob != null) { ApVmdCancel(_mpJob); _mpJob = null; _mpJobNeed = null; }
        MpClearNeeds();
        _mpState = MpState.Idle;
        MpStatusDirty();
    }

    private void MpClearNeeds()
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) d.Need = null;
        // Keep the finished needs' clips cached (a re-Play is instant); only the queue goes.
        _mpNeeds.RemoveAll(x => x.Done == null);
    }

    // ── per-row progress (✕ slot while loading) ───────────────────────────────────────────────────────────────────
    private const int MpProgBlank = -1, MpProgWaiting = -2, MpProgReady = -3;
    private static readonly string[] MpPctText = BuildPctText();
    private static string[] BuildPctText()
    {
        var a = new string[101];
        for (int i = 0; i <= 100; i++) a[i] = i.ToString(CultureInfo.InvariantCulture) + "%";
        return a;
    }

    private int MpRowProgKey(int slot)
    {
        var d = MpDancerAt(slot);
        if (d?.Need == null) return MpProgBlank;   // Stand still
        var n = d.Need;
        if (n.Done != null) return d.Ready ? MpProgReady : MpProgWaiting;   // clip in, copy may still be loading
        if (n == _mpJobNeed && _mpJob != null) return (int)(Math.Clamp(_mpJob.Frac, 0f, 1f) * 100f);
        return MpProgWaiting;
    }

    private string MpRowProg(int slot) => MpRowProgKey(slot) switch
    {
        MpProgBlank => "", MpProgWaiting => L("ms.prog.waiting"), MpProgReady => L("ms.prog.ready"),
        var p => MpPctText[Math.Clamp(p, 0, 100)],
    };

    private ColorRgba MpRowProgColor(int slot) => MpRowProgKey(slot) == MpProgReady ? StatusOn : MutedColor();

    // ── cache ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpTrimCache()
    {
        for (int i = _mpCache.Count - 1; i >= 0; i--)
        {
            var e = _mpCache[i];
            if (MpClipInUse(e)) continue;
            _mpCache.RemoveAt(i);
            MpFree(e);
        }
    }

    private bool MpClipInUse(MpClip e)
    {
        foreach (var n in _mpNeeds) if (n.Done == e || n.Key == e.Key) return true;
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i]?.Clip == e) return true;
        return false;
    }

    private void MpFree(MpClip e)
    {
        _apVmdInfo.Remove(e.Clip.Name);
        if (_apClips.ContainsKey(e.Clip.Name)) ApClipRemove(e.Clip.Name);
    }
}
