using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio.Vmd;

// Per-IK-chain on/off over time — port of tools\vmd2clip\mmdpose.py `IkSchedule`. MMD evaluates an IK bone only while
// the motion's show/IK section has it enabled; the state is a STEP function: the latest record with frame ≤ f wins
// (before the first record, and with no record at all, the chain is ON — MMD's default). An OFF chain keeps the VMD FK
// rotations of its links (足/ひざ, 足首) instead of being solved.
// ⭐ Fallback when the VMD has NO record for a chain (older exporters drop the section): a BAKED motion keys the FK leg
// bones on most frames and leaves 足ＩＫ at one rest key; solving that IK drags the feet to the rest-pose targets
// (stretched legs). So: IK bone ≤1 key AND every link bone keyed on >10% of frames ⇒ treat the chain as OFF. (Links =
// 足 + ひざ for 足ＩＫ, 足首 for つま先ＩＫ — the bones the solver would overwrite.)
internal sealed class MmdIkSchedule
{
    public const double BakedFkFraction = 0.10;

    public int[] Frames = Array.Empty<int>();   // record frames, ascending
    public bool[] On = Array.Empty<bool>();
    public bool Default = true;                 // the state when there are no records (heuristic result)
    public string Source = "";                  // human-readable decision (report)
    public int OnCount, OffCount;               // frames posed with the chain on / off (report)

    public bool IsOn(double frame)
    {
        int n = Frames.Length;
        if (n == 0) return Default;
        if (frame < Frames[0]) return true;
        int lo = 0, hi = n;   // bisect_right − 1: last record with Frames[k] ≤ frame
        while (lo < hi) { int mid = (lo + hi) >> 1; if (frame < Frames[mid]) hi = mid; else lo = mid + 1; }
        return On[lo - 1];
    }

    public static MmdIkSchedule[] Build(MmdSkeleton sk, VmdMotionData motion, int[] ikBones, VmdTrack?[] trackOf)
    {
        var inv = CultureInfo.InvariantCulture;
        // norm IK name → (frame → enabled), later record for the same frame wins
        var recs = new Dictionary<string, SortedDictionary<int, bool>>(StringComparer.Ordinal);
        foreach (var k in motion.IkKeys)
            foreach (var (raw, on) in k.Iks)
            {
                var key = MmdNames.NormRaw(raw.Length > 15 ? raw[..15] : raw);   // model names are matched as cp932[:15]
                if (!recs.TryGetValue(key, out var d)) recs[key] = d = new SortedDictionary<int, bool>();
                d[k.Frame] = on;
            }
        int total = motion.LastFrame + 1;
        var res = new MmdIkSchedule[ikBones.Length];
        for (int c = 0; c < ikBones.Length; c++)
        {
            var b = sk.Bones[ikBones[c]];
            var s = res[c] = new MmdIkSchedule();
            if (recs.TryGetValue(MmdNames.Norm(b.Name), out var d))
            {
                s.Frames = new int[d.Count];
                s.On = new bool[d.Count];
                int i = 0, offs = 0;
                foreach (var kv in d) { s.Frames[i] = kv.Key; s.On[i] = kv.Value; if (!kv.Value) offs++; i++; }
                s.Source = string.Format(inv, "VMD show/IK: {0} records, {1} OFF{2}", d.Count, offs,
                    offs == d.Count ? " (always off)" : offs == 0 ? " (always on)" : "");
                continue;
            }
            int ikKeys = trackOf[b.Index]?.Frames.Length ?? 0;
            double minCov = double.MaxValue;
            string minName = "";
            foreach (var l in b.Ik!.Links)
            {
                double cov = (trackOf[l.Bone]?.Frames.Length ?? 0) / (double)Math.Max(1, total);
                if (cov < minCov) { minCov = cov; minName = sk.Bones[l.Bone].Name; }
            }
            s.Default = !(ikKeys <= 1 && minCov > BakedFkFraction);
            s.Source = string.Format(inv, "no VMD record → heuristic {0} ({1} {2} key(s); least-keyed link {3} on {4:0.0}% of frames)",
                s.Default ? "ON" : "OFF (baked FK legs)", b.Name, ikKeys, minName, minCov * 100.0);
        }
        return res;
    }
}
