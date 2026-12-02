using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Stellar.PhotoStudio.Vmd;

// VMD → game ECS AnimationClipBlob (plain local quaternion curves, retargeted onto the game rig) — port of
// tools\vmd2clip\convert.py `bake`. PURE MANAGED: no game / IL2CPP types anywhere in Vmd/, so it runs on a worker
// thread in-game and in the offline parity harness (tools\vmd2clip-cs-test) alike.
//
// Every frame in [start, end] is baked as one key at the file's frame rate (time = (f − start)/Fps; Fps = 30, or 60 for a
// file the Motion Player marks "60 FPS" — VmdConvertInput.Fps). Each keyed game bone gets 4 curves (binding 1 =
// Quaternion, channels x,y,z,w); the hip also gets 3 Translation curves. Root_J is never keyed. The rig's ROOT bone
// (rootBoneIndex; Hip_J = 121 on the real rig) is written TWICE, under its own hash and its root-motion variant
// (z=0xBAAD, w=0xF00D), same curves — exactly what as_f_base_idle does — so it plays with or without root motion. The
// idle clip supplies the standing hip height (GameRig.StandingHip). Quaternion signs are kept continuous (the sampler
// lerps per component); tangents = central finite differences so a Hermite sampler moves smoothly between keys.
internal sealed class VmdConvertInput
{
    public byte[] Vmd = Array.Empty<byte>();
    public List<byte[]>? Layers;             // layer files (face / lip / any .vmd), in order: each replaces the dance's same-named
                                             // bone + morph tracks (VmdLayers.Merge); null / empty = the dance alone (hash unchanged)
    public MmdSkeleton Skeleton = null!;
    public GameRig Rig = null!;              // MUTATED (standing-hip rest override) → one instance per conversion
    public BoneMapping Mapping = null!;
    public byte[]? IdleClip;                 // real game idle clip blob (standing hip height); null → derived
    public double? StandingHipY;             // explicit standing hip world height (HipHeight.Scaled — a non-player rig); wins over IdleClip
    public string StandingHipNote = "";      // its source, for the report
    public int? Start, End;
    public double YawDeg = 180.0;
    public bool ZeroTangents, NoIk;
    public double ArmRestTiltDeg;            // T-pose source motion: raise the reference 腕 rest by this (MmdPose.SetArmRestTilt); 0 = off
    public double Fps = 30.0;                // the VMD's frame rate: frame k → (k − start)/Fps s (MMD = 30; a "60 FPS" file = 60)
    public uint Flags;                       // AnimationClipBlob.flags (0x2 = looped)
    public double SkirtStrength;             // skirt follows legs (SkirtFollow.cs): 0 = off (clip identical to before)
    public bool SkirtDynamic = true;         // skirt follow weights per frame from the thighs' swing (SkirtFollow.cs DYNAMIC, default 11-18); false = fixed
    public bool SkirtSharedPivot;            // rotate every chain about the hip joint (keys root T too; SkirtFollow.cs SHARED PIVOT)
    public List<GameRig>? SkirtRigs;         // OTHER dancers' rigs whose cloth chains to key too (Rig itself always is)
    public PartialUp PartialUp = PartialUp.Auto;   // partial body only: F frame up rule (Retargeter.PartialFrame); full bodies ignore it
    public bool PartialArmAlign = true;      // partial body only: arm chains stance-aligned (false = claws move from their own rest)
    public LegFollow LegFollow = LegFollow.Alternate;   // partial body without named legs: legs found by SHAPE copy the MMD legs (ShapeLegs.cs)
    public bool BeastFour;                   // a beast (full body chain, horizontal spine — BeastPose.cs) stays on four legs; false = stood up (old clips)
    public Action<string>? Progress;         // called from the worker thread — must be thread-safe
    public Action<double>? Fraction;         // bake progress 0..1 every 32 frames (worker thread; keep it a field write)
}

internal sealed class VmdConvertResult
{
    public byte[] Blob = Array.Empty<byte>();
    public int Start, End, Frames, Bones, Keyed, LastFrame, PhashBad;
    public double Seconds;
    public double HipScale;                  // game m per MMD unit the hip translation used (Retargeter.Scale) — Motion Player camera auto scale
    public long AllocatedBytes;              // this thread's allocations during the bake (GC.GetAllocatedBytesForCurrentThread)
    public VmdFaceTrack? Face;              // morph section baked over [Start, End] (VmdFace.cs); null = no face keys
    public List<SkirtChain> Skirt = new();   // cloth chain roots keyed by skirt follow (empty = off / none found)
    public List<string> Report = new();
}

internal static class VmdConverter
{
    public static VmdConvertResult Convert(VmdConvertInput inp)
    {
        long alloc0 = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        var inv = CultureInfo.InvariantCulture;
        double fps = inp.Fps > 0 ? inp.Fps : 30.0;
        var res = new VmdConvertResult();
        var rep = res.Report;
        var motion = VmdReader.Read(inp.Vmd);
        if (inp.Layers is { Count: > 0 } lay) motion = VmdLayers.Merge(motion, lay.ConvertAll(VmdReader.Read));
        var rig = inp.Rig;
        var synth = new List<string>();
        var sk = SemiStandard.Augment(inp.Skeleton, motion, synth);   // same object when the motion needs nothing added
        int hipIdx = rig.Find(inp.Mapping.HipGame);
        // PARTIAL body (a monster without hip, or without Head_J + UpLegs to stand it up by — Motion Player "Moves partly"):
        // no standing-hip rest, no hip translation, no skirt follow, MMD leg IK only when both leg chains (or legs found by
        // shape) exist; the mapped bones move from the rig's own rest pose (Retargeter partial). Full-body rigs skip all of this.
        bool partial = !rig.CanStandUp(inp.Mapping.HipGame);
        // BEAST (BeastPose.cs): full body chain, horizontal spine. `four` keeps it on four legs — no standing hip, no skirt;
        // `stand` (default) = the full path unchanged (only a report note added).
        var beast = partial ? null : BeastPose.Detect(rig, inp.Mapping.HipGame);
        bool four = beast != null && inp.BeastFour;
        (V3 Pos, Q4 Rot, string Source)? hipRest = null;
        if (!partial && !four)
        {
            hipRest = inp.StandingHipY is { } hy ? rig.StandingHipAtY(inp.Mapping.HipGame, hy, inp.StandingHipNote) : null;
            if (hipRest == null)   // the original path (Python parity): idle clip hip position, else derived from refPose
            {
                V3? idlePos = inp.IdleClip != null && hipIdx >= 0 ? ClipBlobReader.BoneLocalPosAtZero(inp.IdleClip, rig, hipIdx) : null;
                hipRest = rig.StandingHip(inp.Mapping.HipGame, idlePos);
            }
            if (hipRest is { } hr) rig.SetRest(hipIdx, hr.Pos, hr.Rot);
        }

        var poser = new MmdPose(sk, motion) { IkEnabled = !inp.NoIk && (!partial || rig.HasLegChains()) };
        if (inp.ArmRestTiltDeg != 0) poser.SetArmRestTilt(inp.ArmRestTiltDeg);
        var rt = new Retargeter(rig, sk, inp.Mapping, inp.YawDeg, partial, inp.PartialUp, inp.PartialArmAlign, inp.LegFollow, four ? beast : null);
        // Shape legs are driven by the MMD legs, and dances drive those through 足ＩＫ — no IK = legs that barely move.
        if (rt.ShapeLegCount > 0 && !inp.NoIk) poser.IkEnabled = true;
        int start = Math.Max(0, inp.Start ?? 0);
        int end = inp.End ?? motion.LastFrame;
        if (end < start) throw new ArgumentException($"end {end} before start {start}");
        int frames = end - start + 1;
        var keyed = new List<int>(rt.Map.Keys);
        keyed.Sort();

        // The only per-motion buffers: sampled rotations (keyed × frames × 4) + hip (frames × 3), as doubles (the Python
        // keeps doubles until the float32 pack; the tangents are differenced in double too).
        var rots = new double[keyed.Count][];
        for (int k = 0; k < keyed.Count; k++) rots[k] = new double[frames * 4];
        var hip = new double[frames * 3];
        bool hasHip = false;
        var local = new Q4[rig.Bones.Length];
        SkirtFollow? skirt = null;
        if (inp.SkirtStrength > 0 && !partial && !four)   // partial / four: no standing hip / thighs to swing a skirt from
        {
            var rigs = new List<GameRig> { rig };
            if (inp.SkirtRigs != null) rigs.AddRange(inp.SkirtRigs);
            skirt = new SkirtFollow(rt, inp.Mapping, rigs, inp.SkirtStrength, inp.SkirtDynamic, inp.SkirtSharedPivot);
        }
        int nSk = skirt?.Chains.Count ?? 0;
        var skLocal = new Q4[nSk];
        var skRots = new double[nSk][];
        bool skT = skirt?.Shared == true;
        var skPos = new V3[skT ? nSk : 0];
        var skTr = new double[skT ? nSk : 0][];
        for (int c = 0; c < skTr.Length; c++) skTr[c] = new double[frames * 3];
        for (int c = 0; c < nSk; c++) skRots[c] = new double[frames * 4];
        for (int k = 0, f = start; f <= end; k++, f++)
        {
            poser.Pose(f);
            var hl = rt.Frame(poser, local);
            for (int g = 0; g < keyed.Count; g++)
            {
                var q = local[keyed[g]];
                var r = rots[g];
                if (k > 0)   // keep the sign continuous: per-component lerp in the sampler
                {
                    int p = (k - 1) * 4;
                    if (r[p] * q.X + r[p + 1] * q.Y + r[p + 2] * q.Z + r[p + 3] * q.W < 0.0) q = q.Neg();
                }
                int o = k * 4;
                r[o] = q.X; r[o + 1] = q.Y; r[o + 2] = q.Z; r[o + 3] = q.W;
            }
            if (nSk > 0)
            {
                skirt!.Frame(rt.World, skLocal, skT ? skPos : null);
                for (int c = 0; c < nSk; c++) Store(skRots[c], k, skLocal[c]);
                for (int c = 0; c < skTr.Length; c++) { var t = skPos[c]; int o = k * 3; skTr[c][o] = t.X; skTr[c][o + 1] = t.Y; skTr[c][o + 2] = t.Z; }
            }
            if (k == 0) hasHip = hl.HasValue;
            if (hl is { } h) { hip[k * 3] = h.X; hip[k * 3 + 1] = h.Y; hip[k * 3 + 2] = h.Z; }
            if (k > 0 && k % 600 == 0)
                inp.Progress?.Invoke(string.Format(inv, "  frame {0}/{1} ({2:0.0}s)", f, end, sw.Elapsed.TotalSeconds));
            if ((k & 31) == 0) inp.Fraction?.Invoke(k / (double)frames);
        }
        inp.Fraction?.Invoke(1.0);
        double bakeSec = sw.Elapsed.TotalSeconds;

        var bones = new List<ClipBone>();
        for (int g = 0; g < keyed.Count; g++)
        {
            int gi = keyed[g];
            var bc = new ClipBone { Hash = rig.Bones[gi].Hash };
            for (short c = 0; c < 4; c++)
                bc.Curves.Add(new ClipCurve { Binding = ClipBlobWriter.TQuaternion, Channel = c, Src = rots[g], Stride = 4, Comp = c });
            if (gi == rt.HipG && hasHip)
                for (short c = 0; c < 3; c++)
                    bc.Curves.Add(new ClipCurve { Binding = ClipBlobWriter.TTranslation, Channel = c, Src = hip, Stride = 3, Comp = c });
            bones.Add(bc);
            if (gi == rig.RootIndex)   // root-motion variant, same curves (written twice by the writer)
                bones.Add(new ClipBone { Hash = ClipBlobReader.RootMotionHash(bc.Hash), Curves = bc.Curves });
        }
        for (int c = 0; c < nSk; c++)
        {
            var bc = new ClipBone { Hash = skirt!.Chains[c].Hash };
            for (short ch = 0; ch < 4; ch++)
                bc.Curves.Add(new ClipCurve { Binding = ClipBlobWriter.TQuaternion, Channel = ch, Src = skRots[c], Stride = 4, Comp = ch });
            if (skT)
                for (short ch = 0; ch < 3; ch++)
                    bc.Curves.Add(new ClipCurve { Binding = ClipBlobWriter.TTranslation, Channel = ch, Src = skTr[c], Stride = 3, Comp = ch });
            bones.Add(bc);
        }
        if (skirt != null) res.Skirt = skirt.Chains;
        var hashes = bones.ConvertAll(b => b.Hash);
        var (seed, order) = PerfectHash.Build(hashes);
        string extra = four ? "|beast four" : rt.ShapeLegCount > 0 ? "|legs " + inp.LegFollow.ToString().ToLowerInvariant() : "";
        var spec = new ClipSpec
        {
            Seed = seed, Flags = inp.Flags, Length = (float)((end - start) / fps), Keys = frames, Fps = fps,
            ZeroTangents = inp.ZeroTangents, Hash = ClipHash(inp, start, end, hipRest, rig, extra),
        };
        foreach (var i in order) spec.Bones.Add(bones[i]);
        res.Blob = ClipBlobWriter.Write(spec);
        res.PhashBad = VerifyBlob(res.Blob);

        res.Start = start; res.End = end; res.Frames = frames; res.Bones = spec.Bones.Count; res.Keyed = keyed.Count;
        res.LastFrame = motion.LastFrame;
        res.HipScale = rt.Scale;
        res.Face = VmdFace.Bake(motion, start, end);
        res.Seconds = sw.Elapsed.TotalSeconds;
        res.AllocatedBytes = GC.GetAllocatedBytesForCurrentThread() - alloc0;

        rep.Add($"VMD model '{motion.ModelName}', {motion.Tracks.Count} tracks, last frame {motion.LastFrame}; " +
                $"{poser.UnmatchedTracks.Count} tracks have no skeleton bone");
        rep.Add($"MMD skeleton '{sk.Name}' ({sk.Format}), {sk.Bones.Length} bones, {poser.IkBones.Length} IK{(!poser.IkEnabled ? " (IK OFF)" : "")}");
        if (inp.ArmRestTiltDeg != 0) rep.Add(string.Format(inv, "T-pose fix: reference arm rest raised {0:0.#}° (腕 subtree)", inp.ArmRestTiltDeg));
        foreach (var n in synth) rep.Add("note: " + n);
        foreach (var n in motion.SectionNotes) rep.Add("vmd: " + n);
        rep.Add($"vmd: {motion.Morphs.Count} morph, {motion.Camera.Count} camera, {motion.Light.Count} light, {motion.Shadow.Count} self-shadow, {motion.IkKeys.Count} show/IK records");
        rep.Add("face: " + (res.Face?.Summary() ?? "none"));
        for (int k = 0; k < poser.IkBones.Length; k++)
        {
            var s = poser.IkSched[k];
            rep.Add($"IK {sk.Bones[poser.IkBones[k]].Name}: {s.Source}; solved on {s.OnCount}/{s.OnCount + s.OffCount} baked frames");
        }
        rep.Add($"rig {System.Convert.ToHexString(rig.RigHash, 0, 4)} {rig.Bones.Length} bones, root {rig.RootIndex} ({rig.Bones[Math.Clamp(rig.RootIndex, 0, rig.Bones.Length - 1)].Name ?? "?"}), {keyed.Count} keyed");
        if (beast != null && !four) rep.Add("note: " + beast.Note + " — mode stand: stood up on its hind legs (`mpbeast four` keeps it on four legs)");
        foreach (var n in rt.Notes) rep.Add("note: " + n);
        if (skirt != null)
        {
            foreach (var n in skirt.Notes) rep.Add(n);
            rep.Add(string.Format(inv, "skirt follow: strength {0:0.##}, {1} chain root(s) keyed", inp.SkirtStrength, nSk));
        }
        foreach (var w in poser.Warnings) rep.Add("warning: " + w);
        rep.Add(string.Format(inv, "hip scale {0:0.0000} m/unit (game leg {1:0.000} m / MMD leg {2:0.000} u)", rt.Scale, rt.GameLeg, rt.MmdLeg));
        if (hipRest is { } h2)
            rep.Add(string.Format(inv, "hip rest ({0}): pos ({1:0.0000}, {2:0.0000}, {3:0.0000}), world y {4:0.000} m", h2.Source, h2.Pos.X, h2.Pos.Y, h2.Pos.Z,
                hipIdx >= 0 ? rig.RestWPos[hipIdx].Y : 0.0));
        rep.Add("IK: " + poser.Stats.Summary(rt.Scale));
        rep.Add(string.Format(inv, "clip: frames {0}..{1} ({2} keys/curve, {3:0.00} s), {4} bones, {5} bytes, perfect hash {6}",
            start, end, frames, (frames - 1) / fps, res.Bones, res.Blob.Length, res.PhashBad == 0 ? "OK" : res.PhashBad + " BAD"));
        rep.Add(string.Format(inv, "time: bake {0:0.000} s, total {1:0.000} s; allocated {2:0.0} MB on the worker thread",
            bakeSec, res.Seconds, res.AllocatedBytes / 1048576.0));
        return res;
    }

    // Key k of a 4-stride quaternion track, sign kept continuous with key k−1 (the sampler lerps per component).
    private static void Store(double[] r, int k, Q4 q)
    {
        if (k > 0)
        {
            int p = (k - 1) * 4;
            if (r[p] * q.X + r[p + 1] * q.Y + r[p + 2] * q.Z + r[p + 3] * q.W < 0.0) q = q.Neg();
        }
        int o = k * 4;
        r[o] = q.X; r[o + 1] = q.Y; r[o + 2] = q.Z; r[o + 3] = q.W;
    }

    // Stable identity of this conversion (the Python hashes its own repr string; uniqueness is all that matters).
    private static byte[] ClipHash(VmdConvertInput inp, int start, int end, (V3 Pos, Q4 Rot, string Source)? hip, GameRig rig, string extra)
    {
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        md5.AppendData(inp.Vmd);
        var p = hip?.Pos ?? default;
        md5.AppendData(Encoding.UTF8.GetBytes(string.Format(CultureInfo.InvariantCulture, "|{0}|{1}|{2}|{3}|{4:R},{5:R},{6:R}|{7}{8}",
            start, end, inp.YawDeg, inp.ZeroTangents ? "zero" : "fd", p.X, p.Y, p.Z, inp.Skeleton.Name,
            inp.ArmRestTiltDeg != 0 ? "|tpose " + inp.ArmRestTiltDeg.ToString("R", CultureInfo.InvariantCulture) : "")));   // unchanged when off (Python parity)
        foreach (var b in rig.Bones) md5.AppendData(b.Hash);
        if (inp.Layers != null) foreach (var l in inp.Layers) { md5.AppendData(Encoding.UTF8.GetBytes("|layer")); md5.AppendData(l); }   // none → unchanged
        if (extra.Length > 0) md5.AppendData(Encoding.UTF8.GetBytes(extra));   // "" for full bodies (hash unchanged)
        if (inp.SkirtStrength > 0)   // skirt off → hash unchanged (parity)
        {
            md5.AppendData(Encoding.UTF8.GetBytes("|skirt " + inp.SkirtStrength.ToString("R", CultureInfo.InvariantCulture) + (inp.SkirtDynamic ? " dyn" : "") + (inp.SkirtSharedPivot ? " shared" : "")));
            if (inp.SkirtRigs != null) foreach (var g in inp.SkirtRigs) md5.AppendData(g.RigHash);
        }
        return md5.GetHashAndReset();
    }

    /// <summary>Read the bone hashes + seed table back out of the written blob; count bones that don't resolve to themselves.</summary>
    public static int VerifyBlob(byte[] b)
    {
        if (!BlobUtil.Arr(b, 0x10, 0x1C, out var bs, out var bn) || !BlobUtil.Arr(b, 0x18, 8, out var ss, out var sn)) return -1;
        var seed = new int[sn * 2];
        Buffer.BlockCopy(b, ss, seed, 0, sn * 8);
        var hs = new List<byte[]>(bn);
        for (int i = 0; i < bn; i++) { var h = new byte[16]; Buffer.BlockCopy(b, bs + i * 0x1C, h, 0, 16); hs.Add(h); }
        return PerfectHash.Verify(seed, hs);
    }
}
