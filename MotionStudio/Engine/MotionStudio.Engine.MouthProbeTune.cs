using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// `mpmouth ishape` / `mpmouth shapes` (probe header: Engine.MouthProbe.cs) — live DEV tuning of the blended mouth's shape table
// (Vmd/MouthShapes.cs). SESSION ONLY, never persisted (Rule 12: we tune here, the user approves a value, it is baked into
// MouthShapes.IHaDefault / ISmileDefault / IOpenDefault). A change swaps the table + bumps MouthShapes.Version; every dancer's next face tick
// sees its bake is stale and re-bakes in the background while the current clip keeps playing — the "Open wider" path
// (MouthPlay.cs). Same clip names, so nothing new loads.
internal sealed partial class MotionStudio
{
    private const double MmTuneMaxPct = 300;

    private const string MmIShapeUsage = "mpmouth ishape <openPct> [haPct] [smilePct]";

    // ishape                                 → print the current い composition (+ the defaults)
    // ishape <openPct> [haPct] [smilePct]    → い = haPct/100·Δm_ha_05 + smilePct/100·Δm_smile_01 + openPct/100·Δm_open_03,
    //                                          re-bake every active dancer. An omitted arg keeps its CURRENT value.
    private void MmIShapeCmd(List<string> args)
    {
        var (ha, open, smile) = MouthShapes.ICoefs();
        if (args.Count == 0)
        {
            MmLine($"ishape open={MmPct(open)}% ha={MmPct(ha)}% smile={MmPct(smile)}% (defaults open={MmPct(MouthShapes.IOpenDefault)}% " +
                   $"ha={MmPct(MouthShapes.IHaDefault)}% smile={MmPct(MouthShapes.ISmileDefault)}%) — usage: {MmIShapeUsage}");
            return;
        }
        double o = 0, h = ha * 100, s = smile * 100;
        if (args.Count > 3 || !MmTryPct(args[0], out o) || (args.Count > 1 && !MmTryPct(args[1], out h))
            || (args.Count > 2 && !MmTryPct(args[2], out s)))
        { MmLine($"ishape: 1..3 percentages 0..{MmTuneMaxPct} expected — {MmIShapeUsage}"); return; }
        MouthShapes.SetI(h / 100.0, o / 100.0, s / 100.0);
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Face: { Mouth: { Off: false, HasMouth: true } } }) n++;
        MmLine($"ishape open={MmPct(o / 100.0)}% ha={MmPct(h / 100.0)}% smile={MmPct(s / 100.0)}% → rebaking {n}");
    }

    // shapes → the whole table, one line per shape.
    private void MmShapesCmd()
    {
        var parts = MouthShapes.Parts;
        MmLine($"shape table v{MouthShapes.Version} ({parts.Length} shapes; deltas from the eye-base def):");
        var sb = new StringBuilder();
        for (int s = 0; s < parts.Length; s++)
        {
            sb.Clear().Append("  ").Append(s < MouthShapes.Names.Length ? MouthShapes.Names[s] : s.ToString(MmInv)).Append(" =");
            for (int k = 0; k < parts[s].Length; k++)
                sb.Append(k == 0 ? " " : " + ").Append(MmPct(parts[s][k].Coef)).Append("%·").Append(parts[s][k].Clip);
            MmLine(sb.ToString());
        }
    }

    private static bool MmTryPct(string s, out double v) =>
        double.TryParse(s.TrimEnd('%'), NumberStyles.Float, MmInv, out v) && v >= 0 && v <= MmTuneMaxPct;

    private static string MmPct(double coef) => (coef * 100).ToString("0.#", MmInv);
}
