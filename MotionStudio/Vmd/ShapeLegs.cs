using System;
using System.Collections.Generic;
using System.Text;

namespace Stellar.PhotoStudio.Vmd;

// LEGS FOUND BY SHAPE — rigs whose legs carry no L/R_UpLeg_J names. Boss: Phantom Arachnocrab 33082 (rig 08FCE6BC) has
// Head_J + named claw chains (L/R_Arm_J…) and 8 legs whose bones are unknown hashes, so before this its legs stood still.
// Only for a PARTIAL body without named leg chains (GameRig.HasLegChains false) — named-leg rigs never get here, and
// a full body is never partial. Detection is RIG-ONLY (no MMD input), so the Motion Player's classification
// (MpRigNoMovingBone / MpMonClassify) and the converter always agree on what is a leg:
//   • chain = a root bone + single-child descent, stopping at a branch or a leaf (that bone included), MinBones..MaxBones
//     bones — a longer single-child chain is cloth / a tail / hair, rejected whole (counted for the note as "too long");
//   • root = a bone that isn't EXCLUDED whose parent is none / a branch / a named retarget bone (so no chain starts half way
//     down another). EXCLUDED = every named retarget bone (the mapping's game names + aim toes) and everything under a
//     non-trunk one (head, neck, clavicles, arms/claws, hands, fingers, named legs) — a leg may still hang off the
//     trunk (Hip_J / Spine1_J / Spine2_J) or off unnamed body bones;
//   • in the partial F frame (up = +Y, character right = +X, faces +Z; identity when the rig has no frame) the TIP ends low
//     — within TipLowFrac of the model height above the lowest bone — and below its root; total length ≥ MinLenFrac ×
//     height (cloth tassels / weapon points / effect points are short or end high);
//   • off the centre line: |root X − centre| ≥ CentreFrac × height (a tail dragging on the floor is not a leg). Centre =
//     midpoint of L_Arm_J / R_Arm_J (they define F's side axis), else the mean root X of the candidates.
// Side by root X in F (left = −X: the L_Arm_J side, F maps L_Arm_J→R_Arm_J onto +X); each side ordered front → back by
// root Z in F (front = +Z) — rank k on each side = pair k. Fixed thresholds (Rule 12: nothing tunes itself).
internal enum LegFollow
{
    Alternate,  // front pair = the MMD legs; pair 2 copies the OPPOSITE side, pair 3 the same side as pair 1, … (gait-like)
    Same,       // every left leg copies the MMD left leg, every right leg the right one
    Front,      // only the front pair moves
    Off,        // feature disabled (shape legs keep their rest pose, as before)
}

internal sealed class ShapeLeg
{
    public int[] Bones = Array.Empty<int>();   // root → tip, parents first
    public bool Left;
    public int Pair;                            // rank on its side, 0 = front-most
    public V3 Root;                             // root rest position in F
}

internal static class ShapeLegs
{
    public const int MinBones = 3, MaxBones = 8;
    public const double TipLowFrac = 0.15, MinLenFrac = 0.05, CentreFrac = 0.02;
    private static readonly string[] Trunk = { "Hip_J", "Spine1_J", "Spine2_J" };

    /// <summary>Shape-found leg chains (left side front → back, then right side front → back). Empty for a rig WITH named
    /// leg chains. f = the partial F frame (Retargeter.PartialFrame; identity when it has none). centre = chains that passed
    /// every test but the centre line, tooLong = chains that passed every other test but have > MaxBones bones (both for
    /// the note). Cold: one pass over the rig.</summary>
    public static List<ShapeLeg> Find(GameRig rig, BoneMapping mapping, Q4 f, out int centre, out int tooLong)
    {
        centre = tooLong = 0;
        var outp = new List<ShapeLeg>();
        int n = rig.Bones.Length;
        if (n == 0 || rig.HasLegChains()) return outp;
        var named = new bool[n];
        foreach (var (g, _, _) in mapping.Bones) { int i = BoneMapping.FindGame(rig, g); if (i >= 0) named[i] = true; }
        foreach (var a in mapping.Aim.Values) { int i = rig.Find(a.GameChild); if (i >= 0) named[i] = true; }
        var trunk = new bool[n];
        foreach (var t in Trunk) { int i = rig.Find(t); if (i >= 0) trunk[i] = true; }
        var excl = new bool[n];   // rig.Order is parents first → one pass
        foreach (var i in rig.Order)
        {
            int p = rig.Bones[i].Parent;
            excl[i] = named[i] || (p >= 0 && ((named[p] && !trunk[p]) || (excl[p] && !named[p])));
        }
        var pos = new V3[n];
        double lo = double.PositiveInfinity, hi = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            pos[i] = f.Rotate(rig.RestWPos[i]);
            lo = Math.Min(lo, pos[i].Y);
            hi = Math.Max(hi, pos[i].Y);
        }
        double h = hi - lo;
        if (!(h > 1e-6)) return outp;
        var cand = new List<ShapeLeg>();
        var chain = new List<int>();
        foreach (var r in rig.Order)
        {
            int p = rig.Bones[r].Parent;
            if (excl[r] || !(p < 0 || rig.Children[p].Count != 1 || named[p])) continue;
            chain.Clear();
            chain.Add(r);
            for (int c = r; rig.Children[c].Count == 1;)
            {
                c = rig.Children[c][0];
                if (excl[c]) break;
                chain.Add(c);
            }
            if (chain.Count < MinBones) continue;
            int tip = chain[^1];
            double len = 0;
            for (int k = 1; k < chain.Count; k++) len += (pos[chain[k]] - pos[chain[k - 1]]).Len;
            if (pos[tip].Y > lo + TipLowFrac * h || pos[tip].Y >= pos[r].Y || len < MinLenFrac * h) continue;
            if (chain.Count > MaxBones) { tooLong++; continue; }   // cloth / tail / hair reaching the floor, not a leg
            cand.Add(new ShapeLeg { Bones = chain.ToArray(), Root = pos[r] });
        }
        if (cand.Count == 0) return outp;
        int la = BoneMapping.FindGame(rig, "L_Arm_J"), ra = BoneMapping.FindGame(rig, "R_Arm_J");
        double cx = 0;
        if (la >= 0 && ra >= 0) cx = (pos[la].X + pos[ra].X) * 0.5;
        else { foreach (var c in cand) cx += c.Root.X; cx /= cand.Count; }
        var left = new List<ShapeLeg>();
        var right = new List<ShapeLeg>();
        foreach (var c in cand)
        {
            if (Math.Abs(c.Root.X - cx) < CentreFrac * h) { centre++; continue; }
            c.Left = c.Root.X < cx;
            (c.Left ? left : right).Add(c);
        }
        left.Sort((a, b) => b.Root.Z.CompareTo(a.Root.Z));    // front (+Z) first
        right.Sort((a, b) => b.Root.Z.CompareTo(a.Root.Z));
        for (int k = 0; k < left.Count; k++) left[k].Pair = k;
        for (int k = 0; k < right.Count; k++) right[k].Pair = k;
        outp.AddRange(left);
        outp.AddRange(right);
        return outp;
    }

    /// <summary>The MMD source side of a shape leg under a follow mode; null = it keeps its rest pose.</summary>
    public static bool? SourceLeft(ShapeLeg leg, LegFollow mode) => mode switch
    {
        LegFollow.Off => null,
        LegFollow.Front => leg.Pair == 0 ? leg.Left : null,
        LegFollow.Same => leg.Left,
        _ => (leg.Pair & 1) == 1 ? !leg.Left : leg.Left,   // Alternate
    };

    /// <summary>Bone name, or "#" + the first 8 hex of its hash (unknown names, like the rig dump prints them).</summary>
    public static string Name(GameRig rig, int i) =>
        rig.Bones[i].Name ?? "#" + Convert.ToHexString(rig.Bones[i].Hash, 0, 4).ToLowerInvariant();

    /// <summary>"8 chains (L: #a #b …, R: …)" — root names, front → back.</summary>
    public static string Describe(GameRig rig, List<ShapeLeg> legs)
    {
        var sb = new StringBuilder();
        sb.Append(legs.Count).Append(legs.Count == 1 ? " chain (L:" : " chains (L:");
        foreach (var l in legs) if (l.Left) sb.Append(' ').Append(Name(rig, l.Bones[0])).Append('/').Append(l.Bones.Length);
        sb.Append(", R:");
        foreach (var l in legs) if (!l.Left) sb.Append(' ').Append(Name(rig, l.Bones[0])).Append('/').Append(l.Bones.Length);
        return sb.Append(')').ToString();
    }
}

// Retargeter side of the shape legs (partial path only). Each mapped shape leg's first three bones take the MMD bones the
// human L/R_UpLeg_J / Leg_J / Foot_J take (足D|足 / ひざD|ひざ / 足首D|足首, mapping order); extra segments keep their rest
// (unmapped → refPose local, they ride along). The transfer is the partial world delta in F (Frame), and with the stance
// align on (the same switch as the claws, `mppartial align`, and only with a frame) each bone's Align = FromTo(its F-frame
// rest direction → next chain bone, the MMD leg segment's rest direction: 足→ひざ, ひざ→足首, 足首→つま先) — the leg hangs
// into the MMD standing stance first, so "standing leg" in the dance = the crab leg pointing down. The tip bone with no next
// bone continues its parent segment's direction; an MMD model without つま先 continues ひざ→足首.
internal sealed partial class Retargeter
{
    /// <summary>Shape-found leg chains that got mapped (0 = none / off / named-leg rig).</summary>
    public int ShapeLegCount { get; private set; }

    private void AddShapeLegs(BoneMapping mapping, Dictionary<string, int> byKey, V3[] mpos, V3[] gpos, Q4 f, bool align, LegFollow mode)
    {
        var legs = ShapeLegs.Find(Rig, mapping, f, out var centre, out var tooLong);
        string cn = (centre > 0 ? $"; {centre} centre-line chain(s) skipped" : "") +
                    (tooLong > 0 ? $"; {tooLong} chain(s) over {ShapeLegs.MaxBones} bones skipped (cloth/tail)" : "");
        if (legs.Count == 0) { Notes.Add($"legs by shape: none found{cn}"); return; }
        var mL = MmdLegBones(mapping, byKey, "L_");
        var mR = MmdLegBones(mapping, byKey, "R_");
        if (mL == null || mR == null) { Notes.Add($"legs by shape: {ShapeLegs.Describe(Rig, legs)} — the MMD model has no leg bones, not mapped"); return; }
        string front = "";
        foreach (var leg in legs)
        {
            if (leg.Pair == 0) front += (front.Length > 0 ? "+" : "") + ShapeLegs.Name(Rig, leg.Bones[0]);
            if (ShapeLegs.SourceLeft(leg, mode) is not { } srcLeft) continue;
            var m = srcLeft ? mL : mR;
            var b = leg.Bones;
            for (int k = 0; k < 3; k++)
            {
                int gi = b[k];
                Map[gi] = m[k];
                AlignSrc[gi] = srcLeft ? "legs by shape (MMD left)" : "legs by shape (MMD right)";
                if (!align) continue;
                var gd = k + 1 < b.Length ? gpos[b[k + 1]] - gpos[gi] : gpos[gi] - gpos[b[k - 1]];
                var md = k < 2 ? mpos[m[k + 1]] - mpos[m[k]] : m[3] >= 0 ? mpos[m[3]] - mpos[m[2]] : mpos[m[2]] - mpos[m[1]];
                if (gd.Len < 1e-6 || md.Len < 1e-6) continue;
                Align[gi] = Q4.FromTo(gd, md);
                AlignSrc[gi] += " +stance";
            }
            ShapeLegCount++;
        }
        Notes.Add($"legs by shape: {ShapeLegs.Describe(Rig, legs)}, mapped pair front={front}, mode {mode.ToString().ToLowerInvariant()}" +
                  $" ({ShapeLegCount} moving, stance align {(align ? "on" : "off")}){cn}");
    }

    // [thigh, knee, ankle, toe or −1] MMD indices — the first candidate of the mapping's entry for that human leg bone.
    private static int[]? MmdLegBones(BoneMapping mapping, Dictionary<string, int> byKey, string side)
    {
        var r = new int[4];
        string[] g = { side + "UpLeg_J", side + "Leg_J", side + "Foot_J" };
        for (int k = 0; k < 3; k++)
        {
            r[k] = -1;
            foreach (var (gn, cands, _) in mapping.Bones)
                if (gn == g[k])
                {
                    foreach (var c in cands) if (byKey.TryGetValue(MmdNames.Norm(c), out var j)) { r[k] = j; break; }
                    break;
                }
            if (r[k] < 0) return null;
        }
        r[3] = mapping.Aim.TryGetValue(g[2], out var aim) && byKey.TryGetValue(MmdNames.Norm(aim.Mmd), out var t) ? t : -1;
        return r;
    }
}
