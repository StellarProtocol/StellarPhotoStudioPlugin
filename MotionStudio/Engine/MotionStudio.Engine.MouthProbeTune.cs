using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// `mpmouth ishape` / `mpmouth shapes` (probe header: Engine.MouthProbe.cs) — live DEV tuning of the blended mouth's shape table
// (Vmd/MouthShapes.cs). SESSION ONLY, never persisted (Rule 12: we tune here, the user approves a value, it is baked into
// MouthShapes.IHaDefault / IOpenDefault). A change swaps the table + bumps MouthShapes.Version; every dancer's next face tick
// sees its bake is stale and re-bakes in the background while the current clip keeps playing — the "Open wider" path
// (MouthPlay.cs). Same clip names, so nothing new loads.
internal sealed partial class MotionStudio
{
    private const double MmTuneMaxPct = 300;

    // ishape                       → print the current い composition
    // ishape <openPct> [haPct=100] → い = haPct/100·Δm_ha_05 + openPct/100·Δm_open_03, re-bake every active dancer
    private void MmIShapeCmd(List<string> args)
    {
        var (ha, open) = MouthShapes.ICoefs();
        if (args.Count == 0)
        {
            MmLine($"ishape open={MmPct(open)}% ha={MmPct(ha)}% (defaults open={MmPct(MouthShapes.IOpenDefault)}% " +
                   $"ha={MmPct(MouthShapes.IHaDefault)}%) — usage: mpmouth ishape <openPct> [haPct=100]");
            return;
        }
        if (!MmTryPct(args[0], out var o) || (args.Count > 1 && !MmTryPct(args[1], out _)))
        { MmLine($"ishape: percentages 0..{MmTuneMaxPct} expected — mpmouth ishape <openPct> [haPct=100]"); return; }
        double h = 100;
        if (args.Count > 1) MmTryPct(args[1], out h);
        MouthShapes.SetI(h / 100.0, o / 100.0);
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Face: { Mouth: { Off: false, HasMouth: true } } }) n++;
        MmLine($"ishape open={MmPct(o / 100.0)}% ha={MmPct(h / 100.0)}% → rebaking {n}");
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
