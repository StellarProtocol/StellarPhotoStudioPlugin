using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio engine (from the Experiment Anim Probe) — in-process VMD → clip (no Python step): `vmdload` converts a .vmd onto the target model's rig and holds the
// result as a named custom clip; `vmdplay` / `vmdfreeze` / `vmdfree` drive it. Converter core = Vmd/ (pure managed,
// parity-tested against tools\vmd2clip with tools\vmd2clip-cs-test). Still file-driven, no UI (UI waits for a prototype).
//
// Threading (Plugin-Performance-Rules.md: one CPU-bound main thread):
//   main  : resolve the rig blob (rigdump route) + bone-name table, start LoadClip for the idle candidates, then on the
//           250 ms poll copy their blob bytes → everything the worker needs is a managed byte[] / dictionary snapshot.
//   worker: Task.Run — read the VMD (+ optional PMX), parse the rig, pick the idle, FK/IK/retarget/bake, blob + PerfectHash.
//           Touches NO IL2CPP object (only managed data). Progress lines go back through IFramework.Post.
//   main  : (Post) BlobAssetReference.Create + store the clip by name. The worker's ~35 MB (full 208 s motion: 20 MB blob +
//           10 MB sampled rotations) is a handful of large arrays, not per-frame garbage; conversion takes ~0.5 s there.
// Idle choice: the standing hip comes from a game idle clip's Hip_J at t=0, and the body types differ (as_f_ vs as_m_). Both
// are loaded and the one whose bone hashes resolve best on THIS rig wins (a body type's clip carries its own hair/cloth
// bones, the other type's rig lacks them) — as_f_base_idle covers 237/241 on the female rig. `idle <clip>` forces one.
internal sealed partial class MotionStudio
{
    private static readonly string[] ApVmdIdleDefault = { "as_f_base_idle", "as_m_base_idle" };

    private sealed class ApVmdJob
    {
        public string Name = "", VmdPath = "";
        public List<string>? LayerPaths;   // Motion Studio layers (face / lip / any .vmd) on top of VmdPath, in order (VmdLayers.Merge)
        public string? PmxPath;
        public int? Start, End;
        public bool Save, NoIk;
        public bool Vpd;          // VmdPath is a .vpd pose (POSE panel "MMD files"): read + turned into a 1-frame VMD on the worker
        public double TposeDeg;   // Motion fixes: T-pose source motion → VmdConvertInput.ArmRestTiltDeg (0 = off)
        public double Fps = 30.0; // Motion fixes "60 FPS": the file's frame rate → VmdConvertInput.Fps (frame k at k/Fps s)
        public double Skirt;      // Motion Player skirt follow strength → VmdConvertInput.SkirtStrength (0 = off)
        public bool SkirtDynamic; // → VmdConvertInput.SkirtDynamic (per-frame weights)
        public bool SkirtShared;  // → VmdConvertInput.SkirtSharedPivot (rotate about the hip joint, root T keyed)
        public PartialUp PartialUp = PartialUp.Auto;   // → VmdConvertInput.PartialUp (partial-body rigs only)
        public bool PartialAlign = true;               // → VmdConvertInput.PartialArmAlign
        public LegFollow LegFollow = LegFollow.Alternate;   // → VmdConvertInput.LegFollow (partial rigs without named legs)
        public bool BeastFour;                         // → VmdConvertInput.BeastFour (beast rigs only: stay on four legs)
        public List<byte[]>? SkirtRigs;   // other dancers' raw rig blobs (Clone-player copies), parsed on the worker
        public byte[]? HipRefRig; // Motion Player: YOUR rig blob when Rig is ANOTHER dancer's (monster / cloned player) —
                                  // its standing hip is then scaled from yours unless the idle clip is its own body's (HipHeight.cs)
        public bool CamScale = true;   // false: don't feed this clip's hip scale to the MMD camera (not your rig)
        public string[] Idle = ApVmdIdleDefault;
        public readonly List<string> LoadedByUs = new();
        public byte[] Rig = Array.Empty<byte>();
        public Dictionary<string, string> Names = new();
        public bool Running;      // false = waiting for the idle LoadClips
        public float Started;
        // Motion Player hooks (null/0 for `vmdload`): Done runs on the main thread once the job ends — the new clip, or
        // null on failure. NOT called for a job that was dropped (cancelled / probe disposed). Frac = 0..1 progress,
        // written by the worker (a float write is atomic), read by the window's status line.
        public Action<ApVmdJob, ApClip?>? Done;
        public volatile float Frac;
    }

    private sealed class ApVmdInfo { public int Start, Frames; public float Length, Fps = 30f; public VmdFaceTrack? Face; }

    private ApVmdJob? _apVmdJob;
    private readonly Dictionary<string, ApVmdInfo> _apVmdInfo = new(StringComparer.OrdinalIgnoreCase);

    // ── vmdload ───────────────────────────────────────────────────────────────────────────────────────────────────

    // Shared by `vmdload` and the Motion Player: snapshot the rig + bone-name table for the worker, start the idle clip
    // loads, register the job. The 250 ms probe poll (ApVmdTick) then takes it from there. Caller checked _apVmdJob.
    private void ApVmdBegin(ApVmdJob job, byte[] rig)
    {
        job.Rig = rig;
        job.Names = new Dictionary<string, string>(ApRigNames(), StringComparer.Ordinal);   // snapshot for the worker
        foreach (var n in job.Idle)
        {
            if (_apClips.ContainsKey(n)) continue;   // already held (e.g. a manual clipload) → reuse, leave it held
            bool pending = false;
            foreach (var l in _apClipLoads) if (l.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) pending = true;
            if (pending) continue;   // someone else's clipload → theirs to keep
            ApClipLoadStart(n);
            job.LoadedByUs.Add(n);
        }
        job.Started = _services.Framework.TimeNow;
        _apVmdJob = job;
        ApLine($"vmdload {job.Name}: rig {rig.Length} bytes, waiting for idle clip(s) {string.Join(", ", job.Idle)}");
        ApVmdTick();   // cached clips complete instantly → may start right away
    }

    // 250 ms poll while a job waits for its idle clips (Running jobs need nothing from the poll).
    private void ApVmdTick()
    {
        var job = _apVmdJob;
        if (job == null || job.Running) return;
        foreach (var l in _apClipLoads)
            foreach (var n in job.Idle)
                if (l.Name.Equals(n, StringComparison.OrdinalIgnoreCase)) return;   // still loading

        var idles = new List<(string Name, byte[] Bytes)>();
        foreach (var n in job.Idle)
        {
            if (!_apClips.ContainsKey(n)) { ApLine($"  idle {n}: not available (load failed)"); continue; }
            var b = ApClipBytes(n, false);
            if (b != null) idles.Add((n, b));
        }
        // The idle clips stay HELD for the session (were released here before 2026-12-02): Stop hands a Clone player /
        // monster back to its body's base idle by PlayClip on that very pointer (MotionStudio.IdleBase.cs), and the next
        // conversion reuses them. A LoadClip ref on the game's shared cached blob — not memory that grows.
        job.LoadedByUs.Clear();
        job.Running = true;
        job.Frac = 0.1f;
        ApLine($"vmdload {job.Name}: converting on a worker thread ({idles.Count} idle candidate(s))");
        var fw = _services.Framework;
        Task.Run(() =>
        {
            VmdConvertResult? res = null;
            string? pick = null;
            Exception? err = null;
            try { res = ApVmdConvert(job, idles, s => fw.Post(() => ApLine(s)), out pick); }
            catch (Exception ex) { err = ex; }
            fw.Post(() => ApVmdFinish(job, res, pick, err));
        });
    }

    // WORKER THREAD: managed data only — never call ApLine / any game API here (progress goes through `log` = Post).
    private static VmdConvertResult ApVmdConvert(ApVmdJob job, List<(string Name, byte[] Bytes)> idles, Action<string> log, out string? pick)
    {
        var rig = GameRig.FromBlob(job.Rig, job.Names);
        var sk = job.PmxPath != null ? PmxReader.Load(File.ReadAllBytes(job.PmxPath)) : MmdSkeleton.LoadEmbedded();
        byte[]? idle = null;
        pick = null;
        int bestHit = -1;
        foreach (var (name, bytes) in idles)
        {
            var (hit, total) = ClipBlobReader.RigCoverage(bytes, rig);
            log($"  idle {name}: {hit}/{total} clip bones on this rig");
            if (hit > bestHit) { bestHit = hit; idle = bytes; pick = name; }
        }
        log(pick != null ? $"  standing hip from {pick}" : "  no idle clip — standing hip derived from the rig (feet on y=0)");
        var mapping = BoneMapping.LoadEmbedded();
        double? hipY = null;
        string hipNote = "";
        if (job.HipRefRig != null) ApVmdForeignHip(job, rig, mapping, idles, log, ref idle, out hipY, out hipNote);
        List<GameRig>? skirtRigs = null;
        if (job.Skirt > 0 && job.SkirtRigs is { Count: > 0 })
        {
            skirtRigs = new List<GameRig>(job.SkirtRigs.Count);
            foreach (var b in job.SkirtRigs)
                try { skirtRigs.Add(GameRig.FromBlob(b, job.Names)); }
                catch (Exception ex) { log($"  skirt follow: a dancer's rig didn't parse ({ex.Message}) — its cloth not keyed"); }
        }
        var res = VmdConverter.Convert(new VmdConvertInput
        {
            Vmd = job.Vpd ? VpdReader.ToVmd(VpdReader.Parse(File.ReadAllBytes(job.VmdPath))) : File.ReadAllBytes(job.VmdPath), Layers = job.LayerPaths?.ConvertAll(File.ReadAllBytes),
            Skeleton = sk, Rig = rig, Mapping = mapping,
            IdleClip = idle, StandingHipY = hipY, StandingHipNote = hipNote, Start = job.Start, End = job.End, NoIk = job.NoIk, ArmRestTiltDeg = job.TposeDeg, Fps = job.Fps, Progress = log,
            SkirtStrength = job.Skirt, SkirtDynamic = job.SkirtDynamic, SkirtSharedPivot = job.SkirtShared, SkirtRigs = skirtRigs,
            PartialUp = job.PartialUp, PartialArmAlign = job.PartialAlign, LegFollow = job.LegFollow, BeastFour = job.BeastFour,
            Fraction = f => job.Frac = 0.1f + 0.85f * (float)f,   // 10 % = idle clips in, the bake is the rest
        });
        return res;
    }

    // WORKER THREAD. A dancer on ANOTHER rig than yours (Motion Player per-dancer rigs). The idle clips are player-body
    // clips: if the best one is this rig's own body (cloned player of another body type — ≥ 90 % of its bones on the rig)
    // its hip position stands as before; otherwise (a monster) the idle is dropped and the hip height is YOUR idle height
    // scaled by the straight-leg ratio (HipHeight.Scaled), else this rig's straight-leg height, else the old derived one.
    private static void ApVmdForeignHip(ApVmdJob job, GameRig rig, BoneMapping mapping, List<(string Name, byte[] Bytes)> idles,
                                        Action<string> log, ref byte[]? idle, out double? hipY, out string note)
    {
        hipY = null;
        note = "";
        var inv = CultureInfo.InvariantCulture;
        if (idle != null)
        {
            var (hit, total) = ClipBlobReader.RigCoverage(idle, rig);
            if (total > 0 && hit >= HipHeight.IdleCoverMin * total) { log($"  dancer rig: the idle is its own body's ({hit}/{total}) — its hip stands"); return; }
            idle = null;
        }
        GameRig? me = null;
        try { me = GameRig.FromBlob(job.HipRefRig!, job.Names); }
        catch (Exception ex) { log($"  dancer rig: your rig didn't parse ({ex.Message})"); }
        byte[]? myIdle = null;
        int best = -1;
        if (me != null)
            foreach (var (_, bytes) in idles)
            {
                var (hit, _) = ClipBlobReader.RigCoverage(bytes, me);
                if (hit > best) { best = hit; myIdle = bytes; }
            }
        double? own = rig.StraightLegHipY(mapping.HipGame);
        if (me != null && myIdle != null && HipHeight.Scaled(rig, me, myIdle, mapping.HipGame) is { } y)
        { hipY = y; note = "your idle hip height × straight-leg ratio"; }
        else if (own is { } o) { hipY = o; note = "straight legs from the rig"; }
        log(hipY is { } h
            ? $"  dancer rig: not a player body — standing hip {h.ToString("0.000", inv)} m ({note}; its straight legs {own?.ToString("0.000", inv) ?? "?"} m)"
            : "  dancer rig: not a player body and no leg chain — standing hip derived from the rig refPose");
    }

    // MAIN THREAD (via Post).
    private void ApVmdFinish(ApVmdJob job, VmdConvertResult? res, string? pick, Exception? err)
    {
        if (_apVmdJob != job) return;   // probe disposed meanwhile → drop the result (nothing native was created yet)
        _apVmdJob = null;
        var sec = (_services.Framework.TimeNow - job.Started).ToString("0.00", CultureInfo.InvariantCulture);
        if (err != null || res == null) { ApLine($"vmdload {job.Name}: FAILED after {sec} s"); if (err != null) ApException(err); job.Done?.Invoke(job, null); return; }
        foreach (var l in res.Report) ApLine("  " + l);
        if (res.PhashBad != 0) { ApLine("  perfect hash self-check failed — not creating the clip"); job.Done?.Invoke(job, null); return; }
        if (_apClips.TryGetValue(job.Name, out var old) && !old.FromLoad) ApClipRemove(job.Name);   // replaced: stopped, freed 1 s later
        var c = ApClipCreateRef(res.Blob, job.Name, "vmd:" + Path.GetFileName(job.VmdPath));
        if (c == null) { job.Done?.Invoke(job, null); return; }
        _apClips[job.Name] = c;
        _apVmdInfo[job.Name] = new ApVmdInfo { Start = res.Start, Frames = res.Frames, Fps = (float)job.Fps,
                                                Length = (res.Frames - 1) / (float)job.Fps, Face = res.Face };
        if (res.HipScale > 0 && job.CamScale) _mpCamAutoScale = res.HipScale;   // Motion Player camera: same m/unit as the dancers' hips
        job.Frac = 1f;
        ApLine($"vmdload {job.Name}: ready in {sec} s (idle {pick ?? "none"}){(job.Save ? $", saved {job.Name}.bin" : "")} — `vmdplay {job.Name}`");
        job.Done?.Invoke(job, c);
    }

    // Drop the running job (Motion Player Cancel). A worker already converting finishes on its own and its result is
    // discarded by ApVmdFinish (`_apVmdJob != job`). Idle clips this job loaded stay held (like after a conversion, ApVmdTick);
    // one still loading is kept when it lands (a game clip, reused by the next job — not a leak that grows).
    private void ApVmdCancel(ApVmdJob job)
    {
        if (_apVmdJob != job) return;
        _apVmdJob = null;
        job.LoadedByUs.Clear();
    }

    // AnimationClipBlob.flags bit 0x2 of a held custom clip (Motion Player Loop chip) — see ApVmdSetLooped.
    private static void ApVmdLoop(ApClip c, bool loop) { if (!c.FromLoad && c.Root != IntPtr.Zero) ApVmdSetLooped(c, loop); }

    // ── vmdplay / vmdfreeze / vmdfree ─────────────────────────────────────────────────────────────────────────────

    // AnimationClipBlob.flags@0x38 bit 0x2 = looped (get_looped RVA 0xCC2A20: `test byte [rcx+38h], 2`; game idle = 0xA =
    // looped | hasRootMotionCurves). Our own BlobAssetReference memory → a plain write; the sampler reads it per frame.
    private static unsafe void ApVmdSetLooped(ApClip c, bool loop)
    {
        uint* f = (uint*)((byte*)c.Root + 0x38);
        *f = loop ? *f | 0x2u : *f & ~0x2u;
    }
}
