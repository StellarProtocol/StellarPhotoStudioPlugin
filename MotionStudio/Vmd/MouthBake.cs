using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Stellar.PhotoStudio.Vmd;

internal sealed class MouthBakeInput
{
    public VmdFaceTrack Track = null!;
    public int Pct = MouthCurve.MinPercent;                         // the mouth file's "Open wider"
    public IReadOnlyDictionary<string, HeadClip> Clips = new Dictionary<string, HeadClip>();   // short name → game clip
    public HeadClip? Def;                                           // base pose = this clip at t 0 (the eye-base `…_def`)
    public IReadOnlyDictionary<string, RigBone>? Rig;               // hash hex (Convert.ToHexString) → refPose fallback
    public byte[] Hash = new byte[16];                              // the new clip's Hash128 (unique per bake)
    public uint Flags;                                              // AnimationClipBlob.flags (runtime: a shape clip's, root motion off)
    public (string Clip, double Coef)[][] Parts = MouthShapes.Parts;   // shape table snapshot (`mpmouth ishape` swaps the live one)
    public double Fps = 30.0;                                       // one key per track frame at this rate (time base only)
    public double Tol = 1e-5;                                       // key reduction tolerance (m for T; unit-quaternion components)
}

internal sealed class MouthBakeResult
{
    public byte[] Blob = Array.Empty<byte>();
    public int Frames, Shapes, Bones, Curves, Keys;
    public double Ms;                                               // bake time (this thread)
    public string Dropped = "";                                     // "<shape>:<clip>" parts with no clip (skipped)
}

/// <summary>
/// BLENDED MOUTH bake (Motion Studio, user-approved 2026-12-02; Face-Expression-Animation.md "Baked mouth clip research" +
/// "Probe results"): ONE head clip per (dancer face type, mouth file, Open wider) whose mouth-bone poses are the weighted
/// mix of the game's mouth clips over the whole song, scrubbed on the head's Override mouth layer 6 by normalized time.
/// PURE managed math over snapshotted bytes — runs on a background Task (Plugin-Performance-Rules.md §7).
/// <list type="bullet">
/// <item>Base B per channel = <see cref="MouthBakeInput.Def"/> at t 0, else the head rig refPose, else identity / 0 / 1.</item>
/// <item>Shape clip pose = its value at the clip END (game face clips are 0.25 s, 2 keys: neutral → shape).</item>
/// <item>T / Euler / Scale: p(t) = p_B + Σ_s w_s(t)·Δ_s, Δ_s = Σ_part coef·(p_clip − p_B) (exact for the vowel clips, which
/// move the mouth bones by TRANSLATION only — probe 12-02). Quaternion (none of today's clips have one, kept general):
/// q(t) = q_B · Π_s slerp(I, d_s, w_s(t)), d_s = Π_part slerp(I, q_B⁻¹·q_clip, coef); sign kept continuous between frames.
/// Human-muscle curves are not mouth bones and are skipped.</item>
/// <item>Weights may sum past 1 (MMD morphs are additive and unclamped) — the deltas simply add.</item>
/// <item>Coverage: EVERY (bone, binding) any used shape clip keys is written — all channels of it — even when it never moves.
/// The layer is an Override layer with a 55-bone mask; the game's own vowel clips key 56 bones, and keying the same set
/// keeps the layer behaving exactly as theirs did (an omitted masked bone's fallback is unproven). A constant curve costs
/// 2 keys after reduction.</item>
/// <item>Keys: one per track frame, then <see cref="KeyReduce.Linear"/> at <see cref="MouthBakeInput.Tol"/> with linear
/// tangents (ClipCurve.Keep) — piecewise-linear input makes that near-lossless and small.</item>
/// </list>
/// </summary>
internal static class MouthBake
{
    private static readonly short[] Bindings = { 0, 1, 2, 4 };

    public static MouthBakeResult? Bake(MouthBakeInput inp)
    {
        long t0 = Stopwatch.GetTimestamp();
        var tr = inp.Track;
        var w = MouthShapes.Weights(tr, inp.Pct);
        int last = Math.Max(0, tr.Frames - 1), n = Math.Max(2, tr.Frames);   // a 1-frame track → 2 equal keys

        // Shapes → their clips (a part whose clip is missing is dropped; a shape with no part left is unused).
        var parts = new List<(HeadClip Clip, double Coef)>?[MouthShapes.Count];
        var dropped = new List<string>();
        int shapes = 0;
        for (int s = 0; s < parts.Length; s++)
        {
            if (w[s] == null) continue;
            var list = new List<(HeadClip, double)>();
            foreach (var (clip, coef) in inp.Parts[s])
                if (inp.Clips.TryGetValue(clip, out var hc)) list.Add((hc, coef)); else dropped.Add(MouthShapes.Names[s] + ":" + clip);
            if (list.Count == 0) { w[s] = null; continue; }
            parts[s] = list;
            shapes++;
        }
        if (shapes == 0) return null;

        // Bone union in first-seen order (shape order, then each clip's bone order).
        var order = new List<HeadBone>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int s = 0; s < parts.Length; s++)
            if (parts[s] != null) foreach (var (c, _) in parts[s]!) foreach (var hb in c.Bones) if (seen.Add(hb.Hex)) order.Add(hb);

        var res = new MouthBakeResult { Frames = n, Shapes = shapes };
        var bones = new List<ClipBone>();
        var buf = new double[4][];
        for (int k = 0; k < 4; k++) buf[k] = new double[n];
        var vb = new double[4];
        var delta = new double[parts.Length][];
        for (int s = 0; s < parts.Length; s++) delta[s] = new double[4];
        var dq = new Q4[parts.Length];
        foreach (var hb in order)
        {
            var bone = new ClipBone { Hash = hb.Hash };
            foreach (var bind in Bindings)
            {
                if (!AnyKeys(parts, hb.Hex, bind)) continue;
                int nc = bind == 1 ? 4 : 3;
                for (short ch = 0; ch < nc; ch++) vb[ch] = Base(inp, hb.Hex, bind, ch);
                if (bind == 1) BakeQuat(parts, w, hb.Hex, vb, dq, buf, n, last);
                else BakeLinear(parts, w, hb.Hex, bind, nc, vb, delta, buf, n, last);
                for (short ch = 0; ch < nc; ch++)
                {
                    var keep = KeyReduce.Linear(buf[ch], n, inp.Tol);
                    var vals = new double[keep.Length];
                    for (int k = 0; k < keep.Length; k++) vals[k] = buf[ch][keep[k]];
                    bone.Curves.Add(new ClipCurve { Binding = bind, Channel = ch, Src = vals, Stride = 1, Keep = keep });
                    res.Curves++;
                    res.Keys += keep.Length;
                }
            }
            if (bone.Curves.Count > 0) bones.Add(bone);
        }
        if (bones.Count == 0) return null;

        var (seed, ord) = PerfectHash.Build(bones.ConvertAll(b => b.Hash));
        var spec = new ClipSpec { Seed = seed, Flags = inp.Flags, Length = (float)((n - 1) / inp.Fps), Keys = n, Fps = inp.Fps, Hash = inp.Hash };
        foreach (var i in ord) spec.Bones.Add(bones[i]);
        res.Blob = ClipBlobWriter.Write(spec);
        res.Bones = bones.Count;
        res.Dropped = string.Join(" ", dropped);
        res.Ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        return res;
    }

    private static bool AnyKeys(List<(HeadClip Clip, double Coef)>?[] parts, string hex, short bind)
    {
        foreach (var p in parts)
            if (p != null) foreach (var (c, _) in p) if (c.Find(hex) is { } b) foreach (var cv in b.Curves) if (cv.Binding == bind) return true;
        return false;
    }

    // Base value of one channel: def clip at t 0 → rig refPose → identity / 0 / 1.
    private static double Base(MouthBakeInput inp, string hex, short bind, short ch)
    {
        if (inp.Def?.Find(hex)?.Curve(bind, ch) is { } cv) return inp.Def.At(cv, 0);
        if (inp.Rig != null && inp.Rig.TryGetValue(hex, out var rb))
        {
            if (bind == 0) return ch == 0 ? rb.Pos.X : ch == 1 ? rb.Pos.Y : rb.Pos.Z;
            if (bind == 1) return ch == 0 ? rb.Rot.X : ch == 1 ? rb.Rot.Y : ch == 2 ? rb.Rot.Z : rb.Rot.W;
            if (bind == 4) return ch == 0 ? rb.Scale.X : ch == 1 ? rb.Scale.Y : rb.Scale.Z;
        }
        return bind == 1 ? (ch == 3 ? 1 : 0) : bind == 4 ? 1 : 0;
    }

    // A part clip's END value of one channel; a channel it doesn't key = the base (contributes no delta).
    private static double End(HeadClip c, string hex, short bind, short ch, double vb) =>
        c.Find(hex)?.Curve(bind, ch) is { } cv ? c.At(cv, c.Length) : vb;

    private static void BakeLinear(List<(HeadClip Clip, double Coef)>?[] parts, float[]?[] w, string hex, short bind, int nc,
        double[] vb, double[][] delta, double[][] buf, int n, int last)
    {
        for (int s = 0; s < parts.Length; s++)
        {
            Array.Clear(delta[s]);
            if (parts[s] == null) continue;
            foreach (var (c, coef) in parts[s]!)
                for (short ch = 0; ch < nc; ch++) delta[s][ch] += coef * (End(c, hex, bind, ch, vb[ch]) - vb[ch]);
        }
        for (int ch = 0; ch < nc; ch++)
        {
            var dst = buf[ch];
            for (int f = 0; f < n; f++) dst[f] = vb[ch];
            for (int s = 0; s < parts.Length; s++)
            {
                double d = delta[s][ch];
                if (w[s] is not { } ws || Math.Abs(d) < 1e-12) continue;
                for (int f = 0; f < n; f++) dst[f] += ws[Math.Min(f, last)] * d;
            }
        }
    }

    private static void BakeQuat(List<(HeadClip Clip, double Coef)>?[] parts, float[]?[] w, string hex, double[] vb, Q4[] dq,
        double[][] buf, int n, int last)
    {
        var qb = new Q4(vb[0], vb[1], vb[2], vb[3]).Norm();
        var qbi = qb.Inv();
        for (int s = 0; s < parts.Length; s++)
        {
            dq[s] = Q4.Identity;
            if (parts[s] == null) continue;
            foreach (var (c, coef) in parts[s]!)
            {
                var qc = new Q4(End(c, hex, 1, 0, vb[0]), End(c, hex, 1, 1, vb[1]), End(c, hex, 1, 2, vb[2]), End(c, hex, 1, 3, vb[3])).Norm();
                dq[s] = (dq[s] * Q4.Slerp(Q4.Identity, (qbi * qc).Norm(), coef)).Norm();
            }
        }
        var prev = qb;
        for (int f = 0; f < n; f++)
        {
            var q = qb;
            for (int s = 0; s < parts.Length; s++)
            {
                if (w[s] is not { } ws) continue;
                float wf = ws[Math.Min(f, last)];
                if (wf != 0f) q = q * Q4.Slerp(Q4.Identity, dq[s], wf);
            }
            q = q.Norm();
            if (Q4.Dot(q, prev) < 0) q = q.Neg();   // per-component key interpolation needs one hemisphere
            prev = q;
            buf[0][f] = q.X; buf[1][f] = q.Y; buf[2][f] = q.Z; buf[3][f] = q.W;
        }
    }
}
