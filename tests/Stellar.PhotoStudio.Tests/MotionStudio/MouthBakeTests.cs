using System;
using System.Collections.Generic;
using System.Diagnostics;
using Stellar.PhotoStudio.Vmd;
using Xunit;
using Xunit.Abstractions;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

// Baked (blended) mouth: weights → positions, い composition, sums past 1, Open wider, curve coverage, key reduction.
// Game-like head clips are synthesized with our own ClipBlobWriter: 0.25 s, 2 keys per curve, neutral → shape (as the
// probe found the real ones: translation-only curves).
public sealed class MouthBakeTests
{
    private readonly ITestOutputHelper _out;
    public MouthBakeTests(ITestOutputHelper o) => _out = o;

    private static byte[] H(int id) { var h = new byte[16]; h[0] = (byte)id; h[5] = 0x5A; h[11] = (byte)(id * 7); return h; }
    private static string Hex(int id) => Convert.ToHexString(H(id));

    // bones: id → (start xyz, end xyz) translation curves; optional quaternion end per bone.
    private static HeadClip Clip(Dictionary<int, (double[] S, double[] E)> bones, Dictionary<int, Q4>? rotEnd = null)
    {
        var list = new List<ClipBone>();
        foreach (var (id, (s, e)) in bones)
        {
            var b = new ClipBone { Hash = H(id) };
            for (short ch = 0; ch < 3; ch++)
                b.Curves.Add(new ClipCurve { Binding = 0, Channel = ch, Src = new[] { s[ch], e[ch] }, Stride = 1 });
            if (rotEnd != null && rotEnd.TryGetValue(id, out var q))
            {
                double[] qe = { q.X, q.Y, q.Z, q.W };
                for (short ch = 0; ch < 4; ch++)
                    b.Curves.Add(new ClipCurve { Binding = 1, Channel = ch, Src = new[] { ch == 3 ? 1.0 : 0.0, qe[ch] }, Stride = 1 });
            }
            list.Add(b);
        }
        var (seed, ord) = PerfectHash.Build(list.ConvertAll(b => b.Hash));
        var spec = new ClipSpec { Seed = seed, Length = 0.25f, Keys = 2, Fps = 4.0, ZeroTangents = true, Flags = 0 };
        foreach (var i in ord) spec.Bones.Add(list[i]);
        return HeadClip.Parse(ClipBlobWriter.Write(spec));
    }

    private static readonly double[] Zero = { 0, 0, 0 };
    private static HeadClip Shape(double x, double y, double z, double other = 0) => Clip(new()
    {
        [1] = (Zero, new[] { x, y, z }),
        [2] = (new[] { 0.5, 0, 0 }, new[] { 0.5 + other, 0, 0 }),   // moves only when `other` != 0
    });

    private static VmdFaceTrack Track(int frames, params (int Ch, float[] W)[] ch)
    {
        var tr = new VmdFaceTrack { Start = 100, Frames = frames, Ch = new float[VmdFace.Count][] };
        foreach (var (c, w) in ch) tr.Ch[c] = w;
        return tr;
    }

    private static MouthBakeInput Input(VmdFaceTrack tr, int pct = 100) => new()
    {
        Track = tr, Pct = pct, Def = Clip(new() { [1] = (Zero, Zero), [2] = (new[] { 0.5, 0, 0 }, new[] { 0.5, 0, 0 }) }),
        Clips = new Dictionary<string, HeadClip>
        {
            ["m_open_03"] = Shape(0, -1, 0), ["m_open_05"] = Shape(0, 0, 1), ["m_ha_05"] = Shape(1, 0, 0),
            ["m_open_06"] = Shape(0, -0.5, 0.5), ["m_open_07"] = Shape(0, -0.8, 0.2), ["m_smile_01"] = Shape(0.2, 0.2, 0, 0.1),
        },
    };

    // Baked value of bone `id`, binding/channel at track frame f (time f / 30).
    private static double At(MouthBakeResult r, int id, short bind, short ch, double frame)
    {
        var c = HeadClip.Parse(r.Blob);
        var cv = c.Find(Hex(id))!.Curve(bind, ch)!;
        return c.At(cv, frame / 30.0);
    }

    [Fact]
    public void Single_vowel_weight_scales_the_delta_linearly()
    {
        var r = MouthBake.Bake(Input(Track(5, (VmdFace.A, new[] { 0f, 0.5f, 1f, 1f, 0.25f }))))!;
        Assert.Equal(0.0, At(r, 1, 0, 1, 0), 5);
        Assert.Equal(-0.5, At(r, 1, 0, 1, 1), 5);
        Assert.Equal(-1.0, At(r, 1, 0, 1, 2), 5);
        Assert.Equal(-0.25, At(r, 1, 0, 1, 4), 5);
        Assert.Equal(-0.75, At(r, 1, 0, 1, 1.5), 5);   // between frames: linear, like the face track's own sampling
    }

    [Fact]
    public void Weights_summing_past_one_add_their_deltas()
    {
        var r = MouthBake.Bake(Input(Track(2, (VmdFace.A, new[] { 1f, 1f }), (VmdFace.U, new[] { 1f, 0.5f }))))!;
        Assert.Equal(-1.0, At(r, 1, 0, 1, 0), 5);
        Assert.Equal(1.0, At(r, 1, 0, 2, 0), 5);    // あ 1 + う 1 → both full
        Assert.Equal(0.5, At(r, 1, 0, 2, 1), 5);
    }

    [Fact]
    public void I_is_ha05_plus_smile01_with_no_open_part()
    {
        // Option L2 (user 12-02): い must get WIDER with strength, never taller — no m_open_03 share.
        Assert.Equal(0.7, MouthShapes.IHaDefault);
        Assert.Equal(0.7, MouthShapes.ISmileDefault);
        Assert.Equal(0.0, MouthShapes.IOpenDefault);
        var r = MouthBake.Bake(Input(Track(2, (VmdFace.I, new[] { 1f, 0.5f }))))!;
        const double ha = MouthShapes.IHaDefault, sm = MouthShapes.ISmileDefault;
        Assert.Equal(ha * 1.0 + sm * 0.2, At(r, 1, 0, 0, 0), 5);   // ha_05 x 1 + smile_01 x 0.2, each × its recipe share
        Assert.Equal(sm * 0.2, At(r, 1, 0, 1, 0), 5);              // smile_01 y only (open_03's y −1 contributes 0)
        Assert.Equal(0.5 * (ha * 1.0 + sm * 0.2), At(r, 1, 0, 0, 1), 5);
        Assert.Equal(0.5 * sm * 0.2, At(r, 1, 0, 1, 1), 5);
        Assert.Equal(0.5 + sm * 0.1 * 0.5, At(r, 2, 0, 0, 1), 5);   // smile_01's second bone is in the bake too
    }

    [Fact]
    public void I_parts_always_name_all_three_clips()
    {
        // The runtime holds every clip a used shape's parts name; a 0 coefficient must keep its clip so a live
        // `mpmouth ishape` retune never needs one that wasn't loaded.
        foreach (var parts in new[] { MouthShapes.Parts[MouthShapes.I], MouthShapes.IParts(1, 0, 0) })
        {
            var names = new List<string>();
            foreach (var (c, _) in parts) names.Add(c);
            Assert.Equal(new[] { "m_ha_05", "m_smile_01", "m_open_03" }, names);
        }
    }

    [Fact]
    public void I_composition_follows_the_input_parts_snapshot()
    {
        // `mpmouth ishape 40 80 50` — a bake uses the table it was handed, not the live static (never mutated here: tests run in parallel).
        var parts = ((string Clip, double Coef)[][])MouthShapes.Parts.Clone();
        parts[MouthShapes.I] = MouthShapes.IParts(0.8, 0.4, 0.5);
        var inp = Input(Track(1, (VmdFace.I, new[] { 1f })));
        inp.Parts = parts;
        var r = MouthBake.Bake(inp)!;
        Assert.Equal(0.8 + 0.5 * 0.2, At(r, 1, 0, 0, 0), 5);
        Assert.Equal(-0.4 + 0.5 * 0.2, At(r, 1, 0, 1, 0), 5);
    }

    [Fact]
    public void Open_wider_lifts_vowels_but_not_expressions()
    {
        var tr = Track(2, (VmdFace.A, new[] { 0.35f, 0.35f }), (VmdFace.CornerUp, new[] { 0.35f, 0.35f }));
        var r = MouthBake.Bake(Input(tr, 200))!;
        float a = MouthCurve.Open(0.35f, 200);
        Assert.True(a > 0.35f);
        Assert.Equal(-a + 0.2 * 0.35, At(r, 1, 0, 1, 0), 5);   // あ lifted, 口角上げ (m_smile_01, y +0.2) not
        Assert.Equal(0.2 * 0.35, At(r, 1, 0, 0, 0), 5);
    }

    [Fact]
    public void Two_channels_on_one_shape_take_the_max_not_the_sum()
    {
        var r = MouthBake.Bake(Input(Track(1, (VmdFace.Smile, new[] { 0.6f }), (VmdFace.CornerUp, new[] { 0.4f }))))!;
        Assert.Equal(0.2 * 0.6, At(r, 1, 0, 0, 0), 5);
        Assert.Equal(2, r.Frames);   // a 1-frame track still gets 2 keys
    }

    [Fact]
    public void Every_keyed_bone_is_written_and_constant_curves_reduce_to_two_keys()
    {
        var r = MouthBake.Bake(Input(Track(300, (VmdFace.A, Ramp(300)))))!;
        var c = HeadClip.Parse(r.Blob);
        var still = c.Find(Hex(2))!;   // keyed by the vowel clip but never moves (end == def)
        Assert.Equal(3, still.Curves.Count);
        foreach (var cv in still.Curves) Assert.Equal(2, cv.Kn);
        Assert.Equal(0.5, c.At(still.Curve(0, 0)!, 3.0), 6);
        var moving = c.Find(Hex(1))!.Curve(0, 1)!;
        Assert.True(moving.Kn <= 4, $"ramp up/down should need ≤ 4 keys, got {moving.Kn}");
    }

    [Fact]
    public void Missing_clip_part_is_dropped_and_reported()
    {
        var inp = Input(Track(2, (VmdFace.I, new[] { 1f, 1f })));
        var clips = new Dictionary<string, HeadClip>(inp.Clips);
        clips.Remove("m_ha_05");
        inp.Clips = clips;
        var r = MouthBake.Bake(inp)!;
        Assert.Contains("i:m_ha_05", r.Dropped);
        Assert.Equal(0.2 * MouthShapes.ISmileDefault - MouthShapes.IOpenDefault, At(r, 1, 0, 1, 0), 5);   // the remaining smile_01 + open_03 parts
        Assert.Null(MouthBake.Bake(new MouthBakeInput { Track = Track(2, (VmdFace.A, new[] { 1f, 1f })) }));   // no clip at all
    }

    [Fact]
    public void Rig_refpose_is_the_base_when_the_def_clip_lacks_the_bone()
    {
        var inp = Input(Track(1, (VmdFace.A, new[] { 0f })));
        inp.Def = null;
        inp.Rig = new Dictionary<string, RigBone> { [Hex(1)] = new RigBone { Pos = new V3(0, 2, 0), Rot = Q4.Identity, Scale = new V3(1, 1, 1) } };
        var r = MouthBake.Bake(inp)!;
        Assert.Equal(2.0, At(r, 1, 0, 1, 0), 5);   // weight 0 → the base
    }

    [Fact]
    public void Quaternion_shapes_blend_by_slerp_from_the_base()
    {
        var rz90 = Q4.AxisAngle(new V3(0, 0, 1), Math.PI / 2);
        var inp = Input(Track(1, (VmdFace.A, new[] { 0.5f })));
        var clips = new Dictionary<string, HeadClip>(inp.Clips) { ["m_open_03"] = Clip(new() { [3] = (Zero, Zero) }, new() { [3] = rz90 }) };
        inp.Clips = clips;
        var r = MouthBake.Bake(inp)!;
        var c = HeadClip.Parse(r.Blob);
        var b = c.Find(Hex(3))!;
        double z = c.At(b.Curve(1, 2)!, 0), w = c.At(b.Curve(1, 3)!, 0);
        Assert.Equal(Math.Sin(Math.PI / 8), z, 5);   // 45° about Z
        Assert.Equal(Math.Cos(Math.PI / 8), w, 5);
    }

    [Fact]
    public void Song_length_bake_is_small_and_fast()
    {
        // 3 min at 30 fps, five vowels keyed every 4–8 frames (a dense hand-made lip track), 56 mouth bones.
        const int n = 5400;
        var rnd = new Random(7);
        var ch = new (int, float[])[5];
        for (int v = 0; v < 5; v++)
        {
            var a = new float[n];
            int f = 0;
            float prev = 0f;
            while (f < n)
            {
                int step = 4 + rnd.Next(5);
                float next = rnd.NextDouble() < 0.4 ? (float)rnd.NextDouble() : 0f;
                for (int k = 0; k < step && f + k < n; k++) a[f + k] = prev + (next - prev) * k / step;
                f += step;
                prev = next;
            }
            ch[v] = (v, a);
        }
        var inp = Input(Track(n, ch));
        var clips = new Dictionary<string, HeadClip>();
        foreach (var name in new[] { "m_open_03", "m_ha_05", "m_open_05", "m_open_06", "m_open_07", "m_smile_01" })
        {
            var bones = new Dictionary<int, (double[], double[])>();
            for (int b = 0; b < 56; b++)
                bones[10 + b] = (Zero, b < 46 ? new[] { rnd.NextDouble() * 0.01, rnd.NextDouble() * 0.01, rnd.NextDouble() * 0.01 } : Zero);
            clips[name] = Clip(bones);
        }
        inp.Clips = clips;
        var sw = Stopwatch.StartNew();
        var r = MouthBake.Bake(inp)!;
        sw.Stop();
        _out.WriteLine($"5400 frames: bones={r.Bones} curves={r.Curves} keys={r.Keys} bytes={r.Blob.Length} bake={r.Ms:0.0}ms (wall {sw.Elapsed.TotalMilliseconds:0.0}ms)");
        Assert.Equal(56, r.Bones);
        Assert.True(r.Blob.Length < 56 * 3 * n * 16 / 2, "key reduction should at least halve the unreduced size");
        // Spot-check exactness against the formula.
        int fr = 1234;
        var c = HeadClip.Parse(r.Blob);
        double expect = 0;
        string[] vow = { "m_open_03", "m_ha_05", "m_open_05", "m_open_06", "m_open_07" };
        for (int v = 0; v < 5; v++)
        {
            var bone = clips[vow[v]].Find(Hex(10))!;
            double end = clips[vow[v]].At(bone.Curve(0, 0)!, 0.25);
            double coef = v == 1 ? MouthShapes.IHaDefault : 1;
            expect += ch[v].Item2[fr] * coef * end;
            if (v == 1) expect += ch[v].Item2[fr] * MouthShapes.IOpenDefault * clips["m_open_03"].At(clips["m_open_03"].Find(Hex(10))!.Curve(0, 0)!, 0.25);
            if (v == 1) expect += ch[v].Item2[fr] * MouthShapes.ISmileDefault * clips["m_smile_01"].At(clips["m_smile_01"].Find(Hex(10))!.Curve(0, 0)!, 0.25);
        }
        Assert.Equal(expect, c.At(c.Find(Hex(10))!.Curve(0, 0)!, fr / 30.0), 4);
    }

    private static float[] Ramp(int n)
    {
        var a = new float[n];
        for (int i = 0; i < n; i++) a[i] = i < n / 2 ? i / (float)(n / 2) : (n - i) / (float)(n / 2);
        return a;
    }
}
