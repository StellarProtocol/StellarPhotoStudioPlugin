using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// VMD FACE tracks — the morph section baked to the clip's 30 fps grid, for the Motion Player's Face chip (approved
// 2026-11-18, motion-player-APPROVED.md "Addendum APPROVED — FACE chip"). C#-ONLY: the Python vmd2clip prototype parses the
// morph section but never bakes it (the face is driven at runtime through the game's head clips, not the clip blob).
//
// MMD morph keys interpolate LINEARLY (no bezier on morphs) and hold their ends. A channel can have several MMD names (some
// morphs are spelled differently per model: full-width ２ vs half-width ｳｨﾝｸ, ω vs ω□, はんっ vs はんっ！); their values
// combine by MAX (one model never keys two spellings of the same morph, so max == the one that is keyed). Mapping these
// channels onto the game's head clips is the runtime's job (MotionStudio.Face.cs) — this file only knows MMD.
//
// Channel set (11-20, user-approved "you choose, I'll report problems") = the MMD standard morph set the game has a
// head clip for: mouth あいうえお ▲ ∧ ω はんっ えー にやり 口角上げ/下げ; eyes まばたき 笑い ウィンク(右/２/２右) はぅ なごみ
// びっくり じと目 キリッ 慈愛; brows 真面目 困る にこり 怒り 上 下. Every other morph name (ん, 口横広げ, ぺろっ, 瞳小, 照れ, 涙,
// ハイライト消し …) is ignored — the game has no clip for it (tongue / pupil / blush are Adj mixers or material props).
internal static class VmdFace
{
    // Channel order = the index the runtime mapping table uses. Keep in sync with MotionStudio.Face.cs.
    public const int A = 0, I = 1, U = 2, E = 3, O = 4, Blink = 5, Smile = 6,
        Wink = 7, WinkR = 8, Wink2 = 9, Wink2R = 10, Hau = 11, Nagomi = 12, Bikkuri = 13, Jito = 14, Kiri = 15, Jiai = 16,
        Majime = 17, Komaru = 18, Nikori = 19, Ikari = 20, BrowUp = 21, BrowDown = 22,
        Tri = 23, Wedge = 24, Omega = 25, Han = 26, Ee = 27, Niyari = 28, CornerUp = 29, CornerDown = 30,
        Count = 31;

    // Log names (ASCII: the probe console / BepInEx console can't always show kana).
    public static readonly string[] ChannelNames =
    {
        "a", "i", "u", "e", "o", "blink", "smile",
        "wink", "wink-r", "wink2", "wink2-r", "hau", "nagomi", "bikkuri", "jito", "kiri", "jiai",
        "majime", "komaru", "nikori", "ikari", "brow-up", "brow-down",
        "tri", "wedge", "omega", "han", "ee", "niyari", "corner-up", "corner-down",
    };

    private static readonly string[][] MorphNames =
    {
        new[] { "あ" }, new[] { "い" }, new[] { "う" }, new[] { "え" }, new[] { "お" },
        new[] { "まばたき" },
        new[] { "笑い" },
        new[] { "ウィンク" }, new[] { "ウィンク右" }, new[] { "ウィンク２", "ｳｨﾝｸ２" }, new[] { "ウィンク２右", "ｳｨﾝｸ２右" },
        new[] { "はぅ" }, new[] { "なごみ" }, new[] { "びっくり" }, new[] { "じと目", "ジト目" }, new[] { "キリッ" }, new[] { "慈愛" },
        new[] { "真面目" }, new[] { "困る" }, new[] { "にこり" }, new[] { "怒り" }, new[] { "上" }, new[] { "下" },
        new[] { "▲" }, new[] { "∧" }, new[] { "ω", "ω□" }, new[] { "はんっ", "はんっ！" }, new[] { "えー" }, new[] { "にやり" },
        new[] { "口角上げ" }, new[] { "口角下げ" },
    };

    /// <summary>Every MMD name the bake maps (offline checks list the motion's unmapped morphs against it).</summary>
    public static bool IsMapped(string morphName)
    {
        foreach (var names in MorphNames) if (Array.IndexOf(names, morphName) >= 0) return true;
        return false;
    }

    /// <summary>Bake frames [start, end] (absolute VMD frames). null = the motion keys none of the channels.</summary>
    public static VmdFaceTrack? Bake(VmdMotionData m, int start, int end)
    {
        if (m.Morphs.Count == 0 || end < start) return null;
        var nameToCh = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int c = 0; c < MorphNames.Length; c++) foreach (var n in MorphNames[c]) nameToCh[n] = c;

        // name → (frame → weight); a later duplicate key on the same frame wins (as the bone reader does).
        var keys = new Dictionary<string, SortedDictionary<int, float>>(StringComparer.Ordinal);
        foreach (var k in m.Morphs)
        {
            var name = MmdNames.Decode(k.RawName ?? Array.Empty<byte>());
            if (!nameToCh.ContainsKey(name)) continue;
            if (!keys.TryGetValue(name, out var d)) keys[name] = d = new SortedDictionary<int, float>();
            d[k.Frame] = k.Weight;
        }
        if (keys.Count == 0) return null;

        int frames = end - start + 1;
        var tr = new VmdFaceTrack { Start = start, Frames = frames, Ch = new float[Count][] };
        foreach (var kv in keys)
        {
            int c = nameToCh[kv.Key];
            var dst = tr.Ch[c] ??= new float[frames];
            int n = kv.Value.Count, i = 0;
            var fr = new int[n];
            var w = new float[n];
            foreach (var p in kv.Value) { fr[i] = p.Key; w[i] = p.Value; i++; }
            int seg = 0;
            for (int f = 0; f < frames; f++)
            {
                int abs = start + f;
                while (seg < n - 1 && fr[seg + 1] <= abs) seg++;
                float v;
                if (abs <= fr[0]) v = w[0];
                else if (abs >= fr[n - 1]) v = w[n - 1];
                else v = w[seg] + (w[seg + 1] - w[seg]) * ((abs - fr[seg]) / (float)(fr[seg + 1] - fr[seg]));
                v = Math.Clamp(v, 0f, 1f);
                if (v > dst[f]) dst[f] = v;   // several spellings in one channel → max
            }
        }
        return tr;
    }
}

/// <summary>Per-channel weights 0..1 on the 30 fps grid of the clip (index 0 = VMD frame Start). Ch[c] null = never keyed.</summary>
internal sealed class VmdFaceTrack
{
    public int Start, Frames;
    public float[]?[] Ch = Array.Empty<float[]?>();

    /// <summary>Weights at an absolute VMD frame (fractional → linear between baked frames, ends held). Allocation-free;
    /// unkeyed channels read 0.</summary>
    public void Sample(double absFrame, float[] dst)
    {
        double rel = Math.Clamp(absFrame - Start, 0.0, Frames - 1);
        int f0 = (int)rel;
        int f1 = Math.Min(f0 + 1, Frames - 1);
        float t = (float)(rel - f0);
        for (int c = 0; c < dst.Length; c++)
        {
            var a = c < Ch.Length ? Ch[c] : null;
            dst[c] = a == null ? 0f : a[f0] + (a[f1] - a[f0]) * t;
        }
    }

    public string Summary()
    {
        var parts = new List<string>();
        for (int c = 0; c < Ch.Length; c++) if (Ch[c] != null) parts.Add(VmdFace.ChannelNames[c]);
        return parts.Count == 0 ? "none" : string.Join(",", parts);
    }
}
