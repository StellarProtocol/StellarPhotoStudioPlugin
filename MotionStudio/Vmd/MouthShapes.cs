using System;

namespace Stellar.PhotoStudio.Vmd;

/// <summary>
/// The BLENDED MOUTH's shape table (Motion Studio baked mouth, user-approved 2026-12-02 from in-game contact sheets —
/// Face-Expression-Animation.md "MMD standard morph set → game clips"). Each shape = one or more game head clips (short
/// names; the runtime adds the dancer's mouth-region prefix) with a coefficient; the shape's pose DELTA is
/// Σ coef·(clip pose − base pose). PURE (unit-tested), no game types.
/// <para>あ m_open_03 · い m_ha_05 + m_smile_01 (option "L2", user-picked in game 12-02: a plain ha_05 read too flat, and any
/// m_open_03 part made い TALLER with strength — a vowel's weight scales its whole delta, so い must be a WIDTH-only recipe; the
/// open part stays as a 0-coefficient term so it remains live-tunable with `mpmouth ishape`, <see cref="SetI"/>) · う m_open_05 · え m_open_06 ·
/// お m_open_07; the expression mouths keep the 11-20 map: 笑い / 口角上げ m_smile_01, ▲ m_open_01, ∧ / 口角下げ m_ang_01,
/// ω m_neko_01, はんっ m_ha_02, えー m_ang_02, にやり m_smile_05.</para>
/// <para>Weights (<see cref="Weights"/>): per frame the VMD channel weights (VmdFace, 0..1 each) → per shape the MAX of the
/// channels feeding it (∧ + 口角下げ are one clip — a sum would over-drive, as the strongest-clip route did), then "Open wider"
/// (MouthCurve) on the five vowels only. Shapes are then ADDED in the bake (MMD morphs are additive and unclamped), so the
/// sum over shapes may exceed 1 (e.g. あ 1 + 口角上げ 1 = a smiling open mouth). There is no "vowel wins" gate here: that rule
/// only existed because the old route could show ONE clip per layer.</para>
/// </summary>
internal static class MouthShapes
{
    public const int A = 0, I = 1, U = 2, E = 3, O = 4, VowelLast = 4;

    public static readonly string[] Names = { "a", "i", "u", "e", "o", "smile", "tri", "wedge", "omega", "han", "ee", "niyari" };

    // い = IHaDefault·Δha_05 + ISmileDefault·Δsmile_01 + IOpenDefault·Δopen_03. Rule 12: a value tuned live (`mpmouth ishape`)
    // is baked in HERE once the user approves it. Open = 0: い must widen with strength, never get taller (option L2, 12-02).
    public const double IHaDefault = 0.7, ISmileDefault = 0.7, IOpenDefault = 0.0;   // L2 at 70 % (user, live-tuned 2026-12-02: "much better" than 100 %)

    /// <summary>The shape table. The OUTER array is never mutated — <see cref="SetI"/> swaps in a new one (one atomic
    /// reference write), so a holder of one <c>Parts</c> reference (MouthBakeInput.Parts, snapshotted on the main thread)
    /// keeps a consistent table while a background bake reads it.</summary>
    public static (string Clip, double Coef)[][] Parts { get; private set; } =
    {
        new[] { ("m_open_03", 1.0) },                        // あ
        IParts(IHaDefault, IOpenDefault, ISmileDefault),     // い (user-picked option L2)
        new[] { ("m_open_05", 1.0) },                        // う
        new[] { ("m_open_06", 1.0) },                        // え
        new[] { ("m_open_07", 1.0) },                        // お
        new[] { ("m_smile_01", 1.0) },                       // 笑い (mouth part) / 口角上げ
        new[] { ("m_open_01", 1.0) },                        // ▲
        new[] { ("m_ang_01", 1.0) },                         // ∧ / 口角下げ
        new[] { ("m_neko_01", 1.0) },                        // ω / ω□
        new[] { ("m_ha_02", 1.0) },                          // はんっ
        new[] { ("m_ang_02", 1.0) },                         // えー
        new[] { ("m_smile_05", 1.0) },                       // にやり
    };

    public static int Count => Parts.Length;

    /// <summary>Bumped by every <see cref="SetI"/>. A bake made under an older table is stale: MouthPlay re-bakes and keeps the
    /// old clip playing until the new one is ready (the "Open wider" path).</summary>
    public static int Version { get; private set; }

    /// <summary>The い parts for these coefficients (pure). ALWAYS all three clips, even at coefficient 0: the bake holds every
    /// clip a used shape's parts name (MotionStudio.MouthBake.cs), so keeping the clip set fixed means a live retune never needs
    /// a clip that wasn't loaded (a 0 part just adds a zero delta).</summary>
    public static (string Clip, double Coef)[] IParts(double ha, double open, double smile) =>
        new[] { ("m_ha_05", ha), ("m_smile_01", smile), ("m_open_03", open) };

    /// <summary>The current い coefficients.</summary>
    public static (double Ha, double Open, double Smile) ICoefs()
    {
        double ha = 0, open = 0, smile = 0;
        foreach (var (c, k) in Parts[I])
        { if (c == "m_ha_05") ha = k; else if (c == "m_open_03") open = k; else if (c == "m_smile_01") smile = k; }
        return (ha, open, smile);
    }

    /// <summary>DEV tuning (`mpmouth ishape`, session only — never persisted): replace the い composition. Main thread only.
    /// Same clip names, so the clips a bake holds are unchanged; only the coefficients move.</summary>
    public static void SetI(double ha, double open, double smile)
    {
        var p = ((string Clip, double Coef)[][])Parts.Clone();
        p[I] = IParts(ha, open, smile);
        Parts = p;
        Version++;
    }

    // (VMD channel → shape). Several channels on one shape combine by MAX.
    public static readonly (int Ch, int Shape)[] Map =
    {
        (VmdFace.A, A), (VmdFace.I, I), (VmdFace.U, U), (VmdFace.E, E), (VmdFace.O, O),
        (VmdFace.Smile, 5), (VmdFace.CornerUp, 5), (VmdFace.Tri, 6), (VmdFace.Wedge, 7), (VmdFace.CornerDown, 7),
        (VmdFace.Omega, 8), (VmdFace.Han, 9), (VmdFace.Ee, 10), (VmdFace.Niyari, 11),
    };

    /// <summary>Does the track key any mouth channel at all? Allocation-free.</summary>
    public static bool AnyUsed(VmdFaceTrack tr)
    {
        foreach (var (ch, _) in Map) if (ch < tr.Ch.Length && tr.Ch[ch] != null) return true;
        return false;
    }

    /// <summary>Shapes this track keys (a channel with data feeds it). Allocates one small array — cold callers only.</summary>
    public static bool[] Used(VmdFaceTrack tr)
    {
        var u = new bool[Count];
        foreach (var (ch, s) in Map) if (ch < tr.Ch.Length && tr.Ch[ch] != null) u[s] = true;
        return u;
    }

    /// <summary>Per shape, the weight on every track frame (null = the track never keys it). Background-thread safe (reads
    /// the track only).</summary>
    public static float[]?[] Weights(VmdFaceTrack tr, int pct)
    {
        int n = tr.Frames;
        var w = new float[]?[Count];
        foreach (var (ch, s) in Map)
        {
            var src = ch < tr.Ch.Length ? tr.Ch[ch] : null;
            if (src == null) continue;
            var dst = w[s] ??= new float[n];
            for (int f = 0; f < n; f++) if (src[f] > dst[f]) dst[f] = src[f];
        }
        if (pct != MouthCurve.MinPercent)
            for (int s = 0; s <= VowelLast; s++)
                if (w[s] is { } a) for (int f = 0; f < n; f++) a[f] = MouthCurve.Open(a[f], pct);
        return w;
    }
}
