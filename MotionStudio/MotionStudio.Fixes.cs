using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — "Motion fixes" state + re-conversion (approved addendum MOTION FIXES 2026-11-18, user option 1). The
// window is MotionStudio.FixesWindow.cs (+ help popover .FixesTip.cs).
//
// T-POSE MOTIONS: a VMD authored on a model whose arms rest horizontal swings its 腕 keys ~90° down (Snow Halation:
// first key ~93°) where a standard A-stance motion swings ~47°, so on our A-stance reference the arms sink into the body.
// Per motion On/Off (config `motionstudio_tpose_files`, file names joined by '|' — a character Windows file names can't
// hold) + ONE global angle (`motionstudio_tpose_angle`, default 40°, manual: no detection, no learning — CLAUDE.md Rule 12).
// On = the converter raises the reference arm rest by the angle (VmdConvertInput.ArmRestTiltDeg → MmdPose.SetArmRestTilt).
//
// Re-conversion: a chip toggle (or an angle change, applied 0.6 s after the slider stops moving — SliderElement has no
// release event) queues that motion (every ON motion for the angle). The queue converts one motion at a time through the
// same Anim Probe route as Play all, over the part Play all would use (the PART sliders, or the whole motion when no
// dancer has a motion yet), and drops the clip into the Play-all cache under its fix-aware key (MpClipKey) — so dancers
// using it pick it up at the next Play all, instantly. Play all always goes first: the queue waits while a group loads
// (and Play all waits for a running fix job, then finds its clip cached — MpPumpLoad). A result that no longer matches the
// motion's setting (toggled again meanwhile) is freed at once; the newer request is still queued.
//
// Performance: everything runs from the Motion Player's 10 Hz tick and returns after two field checks while the window is
// hidden and nothing is queued. The conversion itself is the worker-thread converter (0.4 s for a 3:28 dance).
internal sealed partial class MotionStudio
{
    private enum MpfState { None, Queued, Converting, Applied, Failed }

    // One per motion file NAME (kept for names not in the folder right now, so their setting survives a re-list).
    private sealed class MpfRow
    {
        public string Name = "";
        public bool On;
        public int FpsOverride;     // "60 FPS" chip: 0 = the name rule, 30 / 60 = the user's pick (MotionStudio.Fps.cs)
        public MpfState State;
        public float At;            // MpNow when it was applied (row flash + "✓ applied")
        public ApVmdJob? Job;       // the running conversion (progress)
    }

    private const string MpfFilesKey = "motionstudio_tpose_files", MpfAngleKey = "motionstudio_tpose_angle";
    private const float  MpfAngleDefault = 40f, MpfAngleMax = 90f, MpfApplyDelay = 0.6f;
    private const float  MpfFlashSec = 1f, MpfAppliedSec = 3f;

    private readonly Dictionary<string, MpfRow> _mpfRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MpfRow> _mpfQueue = new();
    private float _mpfAngle = MpfAngleDefault;     // applied (converter + cache key)
    private float _mpfAngleUi = MpfAngleDefault;   // the slider (whole degrees)
    private float _mpfApplyAt;                     // > 0 = angle change waiting for the slider to settle
    private ApVmdJob? _mpfJob;
    private MpfRow? _mpfJobRow;
    private string _mpfJobKey = "", _mpfJobPath = "";

    private void InitMpFixes()
    {
        _mpfAngle = _mpfAngleUi = MathF.Round(Math.Clamp(_cfg.Get<float>(MpfAngleKey, MpfAngleDefault), 0f, MpfAngleMax));
        foreach (var n in (_cfg.Get<string>(MpfFilesKey, "") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            MpfRowFor(n).On = true;
        InitMpFps();   // per-file 60 FPS overrides (MotionStudio.Fps.cs)
        InitMpBeast();   // beasts on four legs (MotionStudio.Beast.cs)
    }

    private MpfRow MpfRowFor(string name)
    {
        if (!_mpfRows.TryGetValue(name, out var r)) _mpfRows[name] = r = new MpfRow { Name = name };
        return r;
    }

    private void MpfSaveCfg()
    {
        var on = new List<string>();
        foreach (var r in _mpfRows.Values) if (r.On) on.Add(r.Name);
        on.Sort(StringComparer.OrdinalIgnoreCase);
        _cfg.Set<string>(MpfFilesKey, string.Join("|", on));
        _cfg.Set<float>(MpfAngleKey, _mpfAngle);
        MpFpsWriteCfg();
        _cfg.Save();
    }

    // The arm tilt a conversion of `f` uses right now (0 = fix off).
    private double MpTposeDeg(MpFile f) => _mpfRows.TryGetValue(f.Name, out var r) && r.On ? _mpfAngle : 0.0;

    // Play-all cache key (MotionStudio.Load.cs): unchanged for a motion without the fix, so its cached clips stay.
    private string MpClipKey(MpFile f, int s, int e, string rigHash, MpSkirtSet skirt, out double tpose)
    {
        var inv = CultureInfo.InvariantCulture;
        tpose = MpTposeDeg(f);
        string key = string.Concat(f.Path, "|", f.Mtime.Ticks.ToString(inv), "|", s.ToString(inv), "|", e.ToString(inv), "|", rigHash);
        if (tpose != 0.0) key += "|tpose " + tpose.ToString("R", inv);
        if (f.Fps != 30) key += "|fps " + f.Fps.ToString(inv);   // 30 fps keys unchanged → the existing cache stays valid
        key += MpPartialKey(rigHash);   // "" for a full-body rig (MotionStudio.Partial.cs)
        key += MpBeastKey(rigHash);     // "" unless the rig is a beast (MotionStudio.Beast.cs)
        return key + MpSkirtKey(skirt);   // "" when skirt follow is off (MotionStudio.Skirt.cs)
    }

    // ── actions (window chip / slider, probe) ─────────────────────────────────────────────────────────────────────
    private void MpfSetOn(MpfRow r, bool on)
    {
        if (r.On == on) return;
        r.On = on;
        MpfSaveCfg();
        MpfEnqueue(r);
    }

    // Slider drag: every frame → only remember it; the tick applies it once it has settled.
    private void MpfSetAngleUi(float v)
    {
        float d = MathF.Round(Math.Clamp(v, 0f, MpfAngleMax));
        if (d == _mpfAngleUi) return;
        _mpfAngleUi = d;
        _mpfApplyAt = MpNow + MpfApplyDelay;
    }

    private void MpfApplyAngle()
    {
        _mpfApplyAt = 0f;
        if (_mpfAngleUi == _mpfAngle) return;
        _mpfAngle = _mpfAngleUi;
        MpfSaveCfg();
        foreach (var f in _mpFiles)
            if (_mpfRows.TryGetValue(f.Name, out var r) && r.On) MpfEnqueue(r);
    }

    private void MpfEnqueue(MpfRow r)
    {
        if (!_mpfQueue.Contains(r)) _mpfQueue.Add(r);
        r.State = MpfState.Queued;
    }

    // ── 10 Hz (Motion Player tick, before its idle early-out) ─────────────────────────────────────────────────────
    private void MpfTick()
    {
        bool shown = _mpfWindow?.IsShown == true;
        if (!shown && _mpfQueue.Count == 0 && _mpfApplyAt <= 0f) return;
        try
        {
            if (_mpfApplyAt > 0f && MpNow >= _mpfApplyAt) MpfApplyAngle();
            MpfPump();
            if (shown) MpfUiTick();
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionFixes] tick: {ex.Message}"); }
    }

    private void MpfPump()
    {
        if (_mpfJob != null || _mpfQueue.Count == 0) return;
        if (_apVmdJob != null || _mpState == MpState.Loading || !MpInWorld()) return;   // Play all / a probe vmdload first
        var r = _mpfQueue[0];
        MpFile? f = null;
        foreach (var x in _mpFiles) if (x.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)) { f = x; break; }
        if (f == null) { _mpfQueue.RemoveAt(0); r.State = MpfState.None; return; }   // gone from the folder
        if (f.Last == MpScanning) return;                                              // length scan still running
        _mpfQueue.RemoveAt(0);
        if (f.Last == MpBad) { r.State = MpfState.Failed; return; }
        var rig = ApRigBlobCopy(clone: false, out _);
        if (rig == null || rig.Length < 16) { _mpfQueue.Insert(0, r); return; }        // character not readable yet: retry
        int s = 0, e = f.Last;
        if (_mpPartLast > 0) MpDancerPart(f, out s, out e);   // the part Play all would convert → its cache hit
        // The GLOBAL skirt strength: a dancer with its own `mpskirt <slot>` override re-converts at the next Play all.
        var skirt = MpSkirtGlobal;
        string key = MpClipKey(f, s, e, Convert.ToHexString(rig, 0, 16), skirt, out var tpose);
        if (MpCached(key) != null) { MpfApplied(r); return; }
        var job = new ApVmdJob { Name = "mpf" + (++_mpSeq), VmdPath = f.Path, Start = s, End = e, TposeDeg = tpose, Fps = f.Fps, Done = MpfJobDone };
        // Same skirt setting on YOUR rig → the key You / photo copies use at Play all. Dancers on their own rig (Clone player /
        // monster copies, MotionStudio.Rigs.cs) convert theirs at the next Play all.
        MpSkirtJob(job, skirt);
        _mpfJob = job; _mpfJobRow = r; _mpfJobKey = key; _mpfJobPath = f.Path;
        r.State = MpfState.Converting;
        r.Job = job;
        MpStageLog($"motion fixes: re-convert {f.Name} frames {s}..{e}, T-pose {(tpose != 0.0 ? tpose.ToString("0.#", CultureInfo.InvariantCulture) + "°" : "off")}, {f.Fps} fps");
        try { ApVmdBegin(job, rig); }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MotionFixes] convert {f.Name}: {ex}");
            ApVmdCancel(job);
            MpfJobEnd(MpfState.Failed);
        }
    }

    // MAIN THREAD (ApVmdFinish). Not called for a cancelled job.
    private void MpfJobDone(ApVmdJob job, ApClip? clip)
    {
        if (job != _mpfJob) return;
        var r = _mpfJobRow!;
        if (clip == null || !_apVmdInfo.TryGetValue(job.Name, out var info)) { MpfJobEnd(MpfState.Failed); return; }
        double now = r.On ? _mpfAngle : 0.0;
        // Toggled / re-angled / 60 FPS changed while converting: the newer request is queued — drop this one.
        if (now != job.TposeDeg || MpFpsOf(r.Name) != (int)job.Fps)
        {
            _apVmdInfo.Remove(clip.Name);
            if (_apClips.ContainsKey(clip.Name)) ApClipRemove(clip.Name);
            MpfJobEnd(_mpfQueue.Contains(r) ? MpfState.Queued : MpfState.None);
            return;
        }
        ApVmdLoop(clip, false);   // driven at speed 0 by the shared clock, same as MpJobDone
        _mpCache.Add(new MpClip { Key = _mpfJobKey, Path = _mpfJobPath, Name = r.Name, Clip = clip, Frames = info.Frames,
                                  Start = info.Start, Length = info.Length, Fps = info.Fps, Face = info.Face });
        bool requeued = _mpfQueue.Contains(r);
        MpfJobEnd(requeued ? MpfState.Queued : MpfState.Applied);
        if (!requeued) MpfApplied(r);
    }

    private void MpfJobEnd(MpfState state)
    {
        if (_mpfJobRow is { } r) { r.State = state; r.Job = null; }
        _mpfJob = null; _mpfJobRow = null; _mpfJobKey = _mpfJobPath = "";
    }

    private void MpfApplied(MpfRow r)
    {
        r.State = MpfState.Applied;
        r.At = MpNow;
    }

    // Logout / dispose (MpShutdown): the queue and a running job go (its worker result is discarded by ApVmdFinish).
    private void MpfShutdown()
    {
        if (_mpfJob != null) { ApVmdCancel(_mpfJob); MpfJobEnd(MpfState.None); }
        if (_mpfApplyAt > 0f) MpfApplyAngle();   // keep (save) a just-dragged angle; what it queues is dropped below
        _mpfQueue.Clear();
        foreach (var r in _mpfRows.Values) if (r.State != MpfState.Failed) r.State = MpfState.None;
    }
}
