using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio.Vmd;

// MMD-style CCD IK (the solver MMD itself uses for 足ＩＫ / つま先ＩＫ) — port of tools\vmd2clip\ik.py, incl. the
// straight-knee fix. Per iteration, for each link from the one nearest the target outward: rotate the link (in its own
// frame) so link→target swings toward link→goal, capped at the IK's per-step unit angle. X-only limited links (knees:
// lower (−180°,0,0) upper (−0.5°,0,0)) are hinges: projected onto the link's local YZ plane, only the X angle changes,
// clamped. ⚠️ A hinge UNDER another link (knee under thigh) instead gets the X angle that makes |top→target| ==
// |top→goal| (analytic reach), then the thigh step aims it: plain CCD on a near-straight knee only creeps ~0.5°/iter
// (0.076 u residual after 40 loops, measured in the Python). Other limited links clamp through an XYZ Euler split.
// The pose is solved IN PLACE (local rotations overwritten, globals refreshed along the chain); each frame starts from
// the VMD FK pose, like MMD (IK is not carried frame to frame).
internal static class MmdIkSolver
{
    private const double EpsDist = 1e-5;

    internal sealed class Chain
    {
        public MmdIk Ik = null!;
        public int[][] Paths = Array.Empty<int[]>();   // per link: link → … → target (globals to refresh after rotating it)
        public bool[] Hinge = Array.Empty<bool>();
        public double ChainLen;
    }

    private static bool IsHingeX(MmdIkLink l) =>
        l.Limit && Math.Abs(l.Lower.Y) < 1e-6 && Math.Abs(l.Upper.Y) < 1e-6 && Math.Abs(l.Lower.Z) < 1e-6 && Math.Abs(l.Upper.Z) < 1e-6;

    public static Chain Prepare(MmdSkeleton sk, int ikBone)
    {
        var ik = sk.Bones[ikBone].Ik!;
        var paths = new int[ik.Links.Length][];
        for (int li = 0; li < ik.Links.Length; li++)
        {
            var link = ik.Links[li];
            var path = new List<int>();
            int j = ik.Target;
            while (j >= 0 && j != link.Bone) { path.Add(j); j = sk.Bones[j].Parent; }
            if (j != link.Bone)
                throw new InvalidOperationException($"IK {sk.Bones[ikBone].Name}: link {sk.Bones[link.Bone].Name} is not an ancestor of target {sk.Bones[ik.Target].Name}");
            path.Add(link.Bone);
            path.Reverse();
            paths[li] = path.ToArray();
        }
        double len = 0;
        var last = paths[^1];
        for (int k = 0; k + 1 < last.Length; k++) len += (sk.Bones[last[k + 1]].Pos - sk.Bones[last[k]].Pos).Len;
        var hinge = new bool[ik.Links.Length];
        for (int li = 0; li < hinge.Length; li++) hinge[li] = IsHingeX(ik.Links[li]);
        return new Chain { Ik = ik, Paths = paths, Hinge = hinge, ChainLen = len };
    }

    /// <summary>Angle about X of a (kept pure-X) hinge rotation, in (−π, π].</summary>
    private static double XAngle(Q4 q) => Facing.WrapPi(2.0 * Math.Atan2(q.X, q.W));

    // New X angle of hinge `link` so the target ends at the goal's distance from `top`. Knee-local frame:
    // |T − Rx(d)A|² = D² → cos(α + d − β) = (|T|² + |A|² − D² − 2·Tx·Ax)/(2·rt·ra). Both roots are clamped to the limits and
    // the one that best matches D wins (an illegal forward bend loses to the clamped backward one); out of reach → the
    // cos clamp gives the straightest legal knee. NaN = degenerate (Python None).
    private static double HingeReach(MmdPose pose, MmdIkLink link, int top, int target, V3 goal, Q4 invKneeRot)
    {
        var kp = pose.GPos[link.Bone];
        var T = invKneeRot.Rotate(pose.GPos[top] - kp);
        var A = invKneeRot.Rotate(pose.GPos[target] - kp);
        double D = (goal - pose.GPos[top]).Len;
        double rt = Math.Sqrt(T.Y * T.Y + T.Z * T.Z), ra = Math.Sqrt(A.Y * A.Y + A.Z * A.Z);
        if (rt < 1e-9 || ra < 1e-9) return double.NaN;
        double bas = V3.Dot(T, T) + V3.Dot(A, A) - 2.0 * T.X * A.X;
        double c = Math.Max(-1.0, Math.Min(1.0, (bas - D * D) / (2.0 * rt * ra)));
        double alpha = Math.Atan2(A.Z, A.Y), beta = Math.Atan2(T.Z, T.Y);
        double cur = XAngle(pose.LocalR[link.Bone]);
        double best = double.NaN, bestErr = 0;
        for (int si = 0; si < 2; si++)
        {
            double s = si == 0 ? 1.0 : -1.0;
            double d = Facing.WrapPi(beta - alpha + s * Math.Acos(c));
            double nw = Math.Max(link.Lower.X, Math.Min(link.Upper.X, cur + d));
            double dd = nw - cur;
            double dist = Math.Sqrt(Math.Max(0.0, bas - 2.0 * rt * ra * Math.Cos(alpha + dd - beta)));
            double err = Math.Abs(dist - D);
            if (double.IsNaN(best) || err < bestErr - 1e-9 || (Math.Abs(err - bestErr) <= 1e-9 && Math.Abs(dd) < Math.Abs(best - cur)))
            { best = nw; bestErr = err; }
        }
        return best;
    }

    public static void Solve(MmdPose pose, int ikBone, Chain chain, IkStats? stats)
    {
        var ik = chain.Ik;
        var goal = pose.GPos[ikBone];
        int target = ik.Target;
        double lim = ik.LimitAngle > 0 ? ik.LimitAngle : Math.PI;
        int iters = 0;
        var links = ik.Links;
        for (int it = 0; it < Math.Max(1, ik.Loops); it++)
        {
            iters = it + 1;
            if ((pose.GPos[target] - goal).Len < EpsDist) break;
            for (int li = 0; li < links.Length; li++)
            {
                var link = links[li];
                int lb = link.Bone;
                var lpos = pose.GPos[lb];
                var inv = pose.GRot[lb].Inv();
                var a = inv.Rotate(pose.GPos[target] - lpos).Norm();
                var b = inv.Rotate(goal - lpos).Norm();
                if (chain.Hinge[li])
                {
                    double cur = XAngle(pose.LocalR[lb]);
                    double nw;
                    if (li < links.Length - 1)
                    {
                        nw = HingeReach(pose, link, links[^1].Bone, target, goal, inv);
                        if (double.IsNaN(nw)) continue;
                    }
                    else
                    {
                        var a2 = new V3(0, a.Y, a.Z).Norm();
                        var b2 = new V3(0, b.Y, b.Z).Norm();
                        if (a2.Len < 1e-9 || b2.Len < 1e-9) continue;
                        double delta = Math.Max(-lim, Math.Min(lim, Math.Atan2(V3.Cross(a2, b2).X, V3.Dot(a2, b2))));
                        nw = Math.Max(link.Lower.X, Math.Min(link.Upper.X, cur + delta));
                    }
                    pose.LocalR[lb] = Q4.AxisAngle(new V3(1, 0, 0), nw);
                }
                else
                {
                    double d = Math.Max(-1.0, Math.Min(1.0, V3.Dot(a, b)));
                    double ang = Math.Min(Math.Acos(d), lim);
                    if (ang < 1e-6) continue;
                    var axis = V3.Cross(a, b);
                    if (axis.Len < 1e-9) continue;
                    var q = pose.LocalR[lb] * Q4.AxisAngle(axis, ang);
                    if (link.Limit)
                    {
                        var e = q.ToEulerXyz();
                        q = Q4.FromEulerXyz(Math.Max(link.Lower.X, Math.Min(link.Upper.X, e.X)),
                                            Math.Max(link.Lower.Y, Math.Min(link.Upper.Y, e.Y)),
                                            Math.Max(link.Lower.Z, Math.Min(link.Upper.Z, e.Z)));
                    }
                    pose.LocalR[lb] = q;
                }
                pose.Refresh(chain.Paths[li]);
            }
        }
        stats?.Add(iters, (pose.GPos[target] - goal).Len, chain.ChainLen);
    }
}

internal sealed class IkStats
{
    public int Solves, Iterations, Unreached;   // unreached: residual > 1% of chain length (target out of reach = straight leg)
    public double ResidualSum, ResidualMax;

    public void Add(int iters, double residual, double chainLen)
    {
        Solves++;
        Iterations += iters;
        ResidualSum += residual;
        ResidualMax = Math.Max(ResidualMax, residual);
        if (residual > 0.01 * chainLen) Unreached++;
    }

    public string Summary(double unitM) => Solves == 0 ? "no IK solves" : string.Format(CultureInfo.InvariantCulture,
        "{0} solves, avg {1:0.0} iters, residual avg {2:0.0000} / max {3:0.0000} (x unit {4:0.000} m), {5} stretched/unreached",
        Solves, (double)Iterations / Solves, ResidualSum / Solves, ResidualMax, unitM, Unreached);
}
