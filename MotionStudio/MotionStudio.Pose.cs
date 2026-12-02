using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// POSE panel "MMD files" (approved prototype _scratch\prototypes\ps-mmd-pose.html) — the engine half: a .vmd / .vpd pose file
// on ONE posed person (you, or the framework's photo copy of another player — whatever the PERSON row targets), through
// Motion Studio's own converter and layer-0 route. Plugin.MmdPose*.cs is the panel half; it hands over the person's model
// (null = you) and the file, and gets PoseEnded back when the engine lets a pose go by itself.
//
//   convert  ApVmdBegin (worker; one job at a time, shared with Motion Studio — a pose waits while a dance converts and the
//            dance waits for a pose, MpBusyOther), on THAT person's rig (ApRigBlobCopyUid; yours for you) with the same
//            retarget / IK / finger rules and the global skirt-follow setting. Motion fixes' T-pose fix is per dance file
//            in a song and never switched on by itself (Rule 12) → off for pose files. A .vpd becomes a one-frame VMD on
//            the worker (Vmd/VpdReader.cs). Frames: a held pose converts 0…1 (two equal keys), an animated .vmd 0…N−1
//            (PoseFrames) — so normalized time = the Moment.
//   cache    by file + its stamp (mtime + size) + rig + skirt key, for the session: re-picking is instant; the least recently
//            used clips beyond PsCacheMax that nobody wears are freed (ApClipRemove: 1 s deferred — never under a sampler).
//   lay      (MotionStudio.PoseLay.cs) speed-0 PlayClip on body layer 0 at the Moment; the game's own action cleared first
//            (persist −1 + ResetAction noExit) but NOT its emote channel — that is the Expression the panel keeps on top.
//   release  hand-back through Motion Studio's verified route: ResetAction + PlayCurrentState, plus (not you) the held base
//            idle of the body, then the L0 read-back now and 0.3 s later (MotionStudio.StopVerify.cs) — never trusted blind.
//
// Performance: nothing per frame unless an ANIMATED pose plays (one bound PlayClip per playing person per rendered frame,
// MotionStudio.FrameHook.cs); a held pose costs nothing after its lay. The 10 Hz tick (MpTickFn) returns after one bool
// unless a pose is waiting for its clip / model or you wear one (a cheap walk-away check).
internal sealed partial class MotionStudio
{
    internal enum PoseState { None, Waiting, Ready, Failed }

    private sealed class PsPose
    {
        public long Key;
        public MpDancer D = null!;   // IsYou / Model / Uid / Laid — Motion Studio's hand-back + verify take a dancer
        public string Path = "", Stamp = "", ClipKey = "";
        public bool Vpd;
        public int Frames;
        public PsClip? Clip;         // the clip it wears (or is about to)
        public float Moment;
        public bool Playing;
        public PoseState State;
        public float Since;          // when it started waiting (time-out)
    }

    private sealed class PsClip
    {
        public string Key = "";
        public ApClip Clip = null!;
        public float Used;
    }

    private const int PsCacheMax = 12;          // converted pose clips kept for instant re-picks (a held pose ≈ 20 KB)
    private const float PsWaitMax = 20f;        // s a pose may wait for its model / conversion before it fails

    private readonly Dictionary<long, PsPose> _psPoses = new();
    private readonly List<PsClip> _psCache = new();
    private ApVmdJob? _psJob;
    private string _psJobKey = "";
    private int _psSeq;
    private bool _psAny;                        // a pose exists → the 10 Hz tick looks at them
    private readonly List<PsPose> _psScratch = new();

    /// <summary>The engine let a pose go by itself (key, failed): its file couldn't be converted (failed = true), Motion
    /// Studio started dancing on you, you walked away, or the model went.</summary>
    internal event Action<long, bool>? PoseEnded;

    /// <summary>The scene freeze is on (posed people hold still): an animated pose doesn't advance.</summary>
    internal Func<bool>? PoseFrozen { get; set; }

    /// <summary>Motion Studio is dancing (or paused / loading) with YOU on its stage — the panel refuses a pose file for you
    /// then (one-line note) instead of fighting over your body layer.</summary>
    internal bool PoseYouBusy =>
        (MpGroupActive && MpYou.Clip != null) || (_mpState == MpState.Loading && MpYou.Need != null);

    internal PoseState PoseStateOf(long key) => _psPoses.TryGetValue(key, out var p) ? p.State : PoseState.None;

    /// <summary>The live Moment (it advances while an animated pose plays). Field read only.</summary>
    internal float PoseMoment(long key) => _psPoses.TryGetValue(key, out var p) ? p.Moment : 0f;

    /// <summary>Wear <paramref name="path"/> on a person. <paramref name="model"/> = the posed copy's ZModel, null = you.
    /// stamp = the file's mtime + size as listed (part of the cache key). Converts (or takes the cached clip) and lays it as
    /// soon as the model is ready.</summary>
    internal void PoseApply(long key, object? model, string label, string path, string stamp, bool vpd, int frames, float moment,
        bool playing)
    {
        if (_psPoses.TryGetValue(key, out var p) && !SameModel(p.D, model))
        {
            PsLetGo(p, reset: false, "model changed");   // the old copy went away under it
            p = null;
        }
        if (p == null)
        {
            p = new PsPose
            {
                Key = key,
                D = new MpDancer { IsYou = model == null, Model = model, Ptr = model == null ? IntPtr.Zero : MpPtrOf(model),
                                   Ready = model == null, PoseFile = true, Label = "pose " + label },
            };
            _psPoses[key] = p;
        }
        p.Path = path; p.Stamp = stamp; p.Vpd = vpd; p.Frames = Math.Max(1, frames);
        p.Moment = p.Frames > 1 ? PoseFrames.Snap(moment, p.Frames) : 0f;
        p.Playing = playing && p.Frames > 1;
        p.ClipKey = "";
        p.State = PoseState.Waiting;
        p.Since = MpNow;
        _psAny = true;
        MpStageLog($"pose: {p.D.Label} ← {System.IO.Path.GetFileName(path)} ({(vpd ? "vpd" : "vmd")}, {p.Frames} frame(s))");
        PsStep(p);
    }

    /// <summary>Scrub: hold the pose at <paramref name="moment"/> (snapped to a whole frame). Sends only on change.</summary>
    internal void PoseSetMoment(long key, float moment)
    {
        if (!_psPoses.TryGetValue(key, out var p)) return;
        p.Playing = false;
        p.Moment = PoseFrames.Snap(moment, p.Frames);
        PsScrub(p, MpScrubFade);
        PsDriveSync();
    }

    /// <summary>▶ / ❚❚ — an animated pose loops from its Moment; pausing holds the frame it is on.</summary>
    internal void PoseSetPlaying(long key, bool playing)
    {
        if (!_psPoses.TryGetValue(key, out var p)) return;
        p.Playing = playing && p.Frames > 1;
        if (!p.Playing) { p.Moment = PoseFrames.Snap(p.Moment, p.Frames); PsScrub(p, MpScrubFade); }
        PsDriveSync();
    }

    /// <summary>Take the pose off. reset = hand the body back to idle (Reset this person on you, the scene reset); false
    /// when the model is already gone or about to be removed, or when a game pose is played right after (it takes layer 0
    /// itself — an idle PlayClip sent in the same frame could land after it). verify = read layer 0 back ≥ 0.3 s later and
    /// restore idle if our clip is still on it (implied by reset).</summary>
    internal void PoseRelease(long key, bool reset, bool verify = false)
    {
        if (_psPoses.TryGetValue(key, out var p))
            PsLetGo(p, reset, reset ? "released" : verify ? "released (a game pose follows)" : "released (model leaving)", verify);
    }

    /// <summary>Every pose off (left the world, scene reset, logout / dispose). resetCopies = the copies still exist.</summary>
    internal void PoseReleaseAll(bool resetCopies, string why)
    {
        if (_psPoses.Count == 0) return;
        foreach (var p in new List<PsPose>(_psPoses.Values)) PsLetGo(p, reset: p.D.IsYou || resetCopies, why);
    }

    private static bool SameModel(MpDancer d, object? model) =>
        model == null ? d.IsYou : !d.IsYou && (ReferenceEquals(d.Model, model) || (d.Ptr != IntPtr.Zero && MpPtrOf(model) == d.Ptr));

    // ── 10 Hz (MpTickFn) ──────────────────────────────────────────────────────────────────────────────────────────
    private void PsTick()
    {
        if (_psPoses.Count == 0) { _psAny = false; return; }
        _psScratch.Clear();
        _psScratch.AddRange(_psPoses.Values);   // PsStep may drop a pose (fail / time-out); CopyTo, no enumerator garbage
        foreach (var p in _psScratch)
            if (p.State == PoseState.Waiting) PsStep(p);
        _psScratch.Clear();
        PsWatchYou();   // MotionStudio.PoseLay.cs
    }

    // Waiting → model ready? rig + key → cached clip (lay) or a conversion (when the converter is free). May remove p.
    private void PsStep(PsPose p)
    {
        if (p.State != PoseState.Waiting) return;
        if (MpNow - p.Since > PsWaitMax) { PsFail(p, "timed out waiting for the model / conversion"); return; }
        if (!PsResolveUid(p)) return;   // copy still loading (MotionStudio.PoseLay.cs)
        byte[]? rig = null, mine = null;
        if (p.ClipKey.Length == 0 && !PsKey(p, out rig, out mine)) return;
        if (PsCached(p.ClipKey) is { } hit) { p.Clip = hit; PsLay(p); return; }
        if (_psJob != null || _apVmdJob != null) return;   // one conversion at a time (ours or Motion Studio's)
        if (rig == null && !PsKey(p, out rig, out mine)) return;   // keyed on an earlier tick: read the rigs again
        PsConvert(p, rig!, mine!);
    }

    // The rig this person converts on (theirs; yours for you, or when theirs can't be read) + YOUR rig (the hip
    // reference for another body) → the cache key. Cold: rigdump reads, once per pick / conversion.
    private bool PsKey(PsPose p, out byte[]? rig, out byte[]? mine)
    {
        rig = mine = ApRigBlobCopy(clone: false, out _);
        if (mine == null || mine.Length < 16) { PsFail(p, "your rig is not readable"); return false; }
        if (!p.D.IsYou)
        {
            byte[]? its = null;
            try { its = ApRigBlobCopyUid(p.D.Uid); } catch (Exception ex) { MpStageLog($"pose: {p.D.Label} rig read threw {ApMsg(ex)}"); }
            if (its != null && its.Length >= 16) rig = its;
            else MpStageLog($"pose: {p.D.Label} rig not readable — converting on yours");
        }
        p.ClipKey = string.Concat(p.Path, "|", p.Stamp, "|", Convert.ToHexString(rig!, 0, 16), MpSkirtKey(MpSkirtGlobal));
        return true;
    }

    private PsClip? PsCached(string key)
    {
        foreach (var c in _psCache)
            if (c.Key == key && _apClips.ContainsKey(c.Clip.Name)) { c.Used = MpNow; return c; }
        return null;
    }

    private void PsConvert(PsPose p, byte[] rig, byte[] mine)
    {
        var (s, e) = PoseFrames.Range(p.Frames);
        var key = p.ClipKey;
        var job = new ApVmdJob { Name = "ps" + (++_psSeq).ToString(CultureInfo.InvariantCulture), VmdPath = p.Path, Vpd = p.Vpd,
                                 Start = s, End = e, CamScale = false, Done = (j, c) => PsJobDone(j, c, key) };
        MpSkirtJob(job, MpSkirtGlobal);
        // Same body as yours (same rig hash) → no hip reference: the converter treats it exactly like you (MpRigFor rule).
        bool yours = Convert.ToHexString(rig, 0, 16) == Convert.ToHexString(mine, 0, 16);
        job.HipRefRig = yours ? null : mine;   // a camera scale is never taken from a pose (CamScale false)
        _psJob = job;
        _psJobKey = key;
        MpStageLog($"pose: convert {System.IO.Path.GetFileName(p.Path)} frames {s}..{e} on {(yours ? "your rig" : "its own rig")}");
        try { ApVmdBegin(job, yours ? mine : rig); }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MotionStudio] pose convert {System.IO.Path.GetFileName(p.Path)}: {ApMsg(ex)}");
            ApVmdCancel(job);
            _psJob = null;
            PsFailKey(key, "conversion could not start");
        }
    }

    // MAIN THREAD (ApVmdFinish).
    private void PsJobDone(ApVmdJob job, ApClip? clip, string key)
    {
        if (job != _psJob) { if (clip != null && _apClips.ContainsKey(job.Name)) ApClipRemove(job.Name); return; }
        _psJob = null;
        _psJobKey = "";
        if (clip == null) { PsFailKey(key, "the file could not be converted"); return; }
        ApVmdLoop(clip, false);   // driven at speed 0: normTime 1 stays the last frame (our own clock loops)
        _psCache.Add(new PsClip { Key = key, Clip = clip, Used = MpNow });
        PsTrimCache();
        foreach (var p in new List<PsPose>(_psPoses.Values))
            if (p.State == PoseState.Waiting && p.ClipKey == key) PsStep(p);
    }

    private void PsTrimCache()
    {
        while (_psCache.Count > PsCacheMax)
        {
            PsClip? old = null;
            foreach (var c in _psCache)
            {
                bool worn = false;
                foreach (var p in _psPoses.Values) if (p.Clip == c) { worn = true; break; }
                if (!worn && (old == null || c.Used < old.Used)) old = c;
            }
            if (old == null) return;   // every cached clip is worn
            _psCache.Remove(old);
            PsFree(old);
        }
    }

    private void PsFree(PsClip c)
    {
        _apVmdInfo.Remove(c.Clip.Name);
        if (_apClips.ContainsKey(c.Clip.Name)) ApClipRemove(c.Clip.Name);   // our (uid, 0) records are never kept: no layer stop
    }

    private void PsFailKey(string key, string why)
    {
        foreach (var p in new List<PsPose>(_psPoses.Values))
            if (p.State == PoseState.Waiting && p.ClipKey == key) PsFail(p, why);
    }

    private void PsFail(PsPose p, string why)
    {
        _services.Log.Warning($"[MotionStudio] pose {System.IO.Path.GetFileName(p.Path)} on {p.D.Label}: {why}");
        PsLetGo(p, reset: p.D.Laid, why);
        PoseEnded?.Invoke(p.Key, true);
    }

    // Logout / dispose (MotionStudio.cs / MotionStudio.Play.cs): poses off while the models still exist, then the clips.
    // free = logout (the session goes on: free them); dispose leaks them like every other clip (ApClipDispose).
    private void PsShutdown(string why, bool free)
    {
        PoseReleaseAll(resetCopies: true, why);
        if (_psJob != null) { ApVmdCancel(_psJob); _psJob = null; _psJobKey = ""; }
        if (free) foreach (var c in _psCache) { try { PsFree(c); } catch { } }
        _psCache.Clear();
        _psAny = false;
    }
}
