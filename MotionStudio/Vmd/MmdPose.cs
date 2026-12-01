using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// MMD skeleton posing: VMD sample → FK (with 付与/append rotation) → CCD IK → world pose per frame — port of
// tools\vmd2clip\mmdpose.py. Model space = MMD; every rest orientation is identity, so a bone's world rotation IS its
// world delta from rest (what the retarget consumes).
// Evaluation order follows MMD: bones sorted by (after-physics, layer, index); FK for all, then each IK bone in that order
// that is switched on this frame (MmdIkSchedule: VMD show/IK records, else the baked-FK heuristic), refreshing the
// solved subtree so later IKs (つま先ＩＫ after 足ＩＫ) see the result, then one final FK pass so
// append bones that follow IK links are current. All state lives in preallocated arrays: Pose() allocates nothing.
internal sealed class MmdPose
{
    public readonly MmdSkeleton Sk;
    public readonly int[] Order;
    public readonly VmdTrack?[] TrackOf;
    public readonly List<(string Name, int Keys)> UnmatchedTracks = new();
    public readonly int[] IkBones;
    internal readonly MmdIkSolver.Chain[] Chains;   // parallel to IkBones
    public readonly MmdIkSchedule[] IkSched;        // parallel to IkBones: per-frame on/off (VMD show/IK section)
    private readonly int[][] _subtree;               // parallel to IkBones
    private readonly V3[] _restRel;
    public readonly V3[] LocalT, GPos;
    public readonly Q4[] LocalR, EffR, GRot;
    public readonly IkStats Stats = new();
    public bool IkEnabled = true;
    public readonly List<string> Warnings = new();

    public MmdPose(MmdSkeleton sk, VmdMotionData motion)
    {
        Sk = sk;
        var bones = sk.Bones;
        int n = bones.Length;
        Order = new int[n];
        for (int i = 0; i < n; i++) Order[i] = i;
        Array.Sort(Order, (a, b) =>
        {
            int c = bones[a].AfterPhysics.CompareTo(bones[b].AfterPhysics);
            if (c == 0) c = bones[a].Layer.CompareTo(bones[b].Layer);
            return c != 0 ? c : a.CompareTo(b);
        });
        var posInOrder = new int[n];
        for (int k = 0; k < n; k++) posInOrder[Order[k]] = k;
        foreach (var b in bones)   // MMD requires parents earlier in the order; warn instead of silently mis-posing
            if (b.Parent >= 0 && posInOrder[b.Parent] > posInOrder[b.Index]) Warnings.Add($"bone {b.Name} is ordered before its parent");

        _restRel = new V3[n];
        foreach (var b in bones) _restRel[b.Index] = b.Parent >= 0 ? b.Pos - bones[b.Parent].Pos : b.Pos;

        var byKey = sk.ByNormName();
        TrackOf = new VmdTrack?[n];
        foreach (var tr in motion.Tracks)
        {
            if (!byKey.TryGetValue(MmdNames.NormRaw(tr.RawName), out var bi)) UnmatchedTracks.Add((tr.Name, tr.Frames.Length));
            else TrackOf[bi] ??= tr;
        }
        var ik = new List<int>();
        foreach (var i in Order) if (bones[i].Ik != null) ik.Add(i);
        IkBones = ik.ToArray();
        Chains = new MmdIkSolver.Chain[IkBones.Length];
        _subtree = new int[IkBones.Length][];
        for (int k = 0; k < IkBones.Length; k++)
        {
            int i = IkBones[k];
            Chains[k] = MmdIkSolver.Prepare(sk, i);
            int top = bones[i].Ik!.Links[^1].Bone;
            var st = new List<int>();
            foreach (var j in Order) if (j == top || sk.IsDescendant(j, top)) st.Add(j);
            _subtree[k] = st.ToArray();
        }
        IkSched = MmdIkSchedule.Build(sk, motion, IkBones, TrackOf);
        LocalT = new V3[n]; GPos = new V3[n];
        LocalR = new Q4[n]; EffR = new Q4[n]; GRot = new Q4[n];
        for (int i = 0; i < n; i++) { LocalR[i] = EffR[i] = GRot[i] = Q4.Identity; }
    }

    // q^t for append ratios (ratio may be negative, e.g. 肩C = −1 × 肩P).
    private static Q4 QPow(Q4 q, double t)
    {
        if (t == 1.0) return q;   // exact copy (D bones = 1 × 足): no slerp rounding / sign flip → unkeyed D leg == FK leg
        if (q.W < 0) q = q.Neg();
        return t >= 0 ? Q4.Slerp(Q4.Identity, q, t) : Q4.Slerp(Q4.Identity, q.Inv(), -t);
    }

    private void FkOne(int i)
    {
        var b = Sk.Bones[i];
        var r = LocalR[i];
        var t = LocalT[i];
        if (b.AppendParent >= 0)
        {
            int src = b.AppendParent;
            if (b.AppendRot) r = QPow(b.AppendLocal ? LocalR[src] : EffR[src], b.AppendRatio) * r;
            if (b.AppendMove) t = t + LocalT[src] * b.AppendRatio;
        }
        EffR[i] = r;
        var off = _restRel[i] + t;
        if (b.Parent < 0) { GPos[i] = off; GRot[i] = r; }
        else
        {
            int p = b.Parent;
            GPos[i] = GPos[p] + GRot[p].Rotate(off);
            GRot[i] = GRot[p] * r;
        }
    }

    public void Refresh(int[] bones)
    {
        foreach (var i in bones) FkOne(i);
    }

    // T-POSE SOURCE MOTIONS (Motion fixes). Some VMDs were authored on a model whose arms REST horizontal: their 腕 keys
    // swing the arm ~90° down to hang it (Snow Halation, honoka: first key ~93°, mean 84°), where a motion for a standard
    // A-stance model swings ~47° (Babel_01). On our A-stance reference (TDA arm ~37° below horizontal) that lands ~130° down
    // = inside the body. Fix = make the reference behave as that T-pose model: its arm SUBTREE is our arm subtree rigidly
    // turned by C (pivot = 腕, C raises the 腕→ひじ direction by `deg` in its vertical plane). With MMD rests all identity,
    // a T-model pose (parent G, arm key L, descendant keys Lk, offsets C·rel) equals our skeleton posed with
    //   腕: L·C        every descendant: C⁻¹·Lk·C (translation keys C⁻¹·t)
    // — FK then gives G·L·L1·…·Lk·C rotations and the T-model's joint positions, so D(m) is the T-model's delta from OUR
    // rest and the retarget's Align still applies once. Plain pre-multiplying the arm only would bend the elbow/wrist about
    // the wrong (A-stance) axes. Finger rest shape is untouched (conjugation keeps it); appended twist bones stay
    // consistent (QPow(C⁻¹qC, t) = C⁻¹q^tC). Shoulders (肩) are not tilted. deg = 0 → off (no work in Pose).
    private (int Arm, Q4 C, Q4 CInv, int[] Below)[] _armTilt = Array.Empty<(int, Q4, Q4, int[])>();
    public double ArmRestTiltDeg { get; private set; }

    public void SetArmRestTilt(double deg)
    {
        ArmRestTiltDeg = deg;
        if (deg == 0) { _armTilt = Array.Empty<(int, Q4, Q4, int[])>(); return; }
        var byKey = Sk.ByNormName();
        var list = new List<(int, Q4, Q4, int[])>(2);
        foreach (var (arm, elbow) in new[] { ("左腕", "左ひじ"), ("右腕", "右ひじ") })
        {
            if (!byKey.TryGetValue(MmdNames.Norm(arm), out var a) || !byKey.TryGetValue(MmdNames.Norm(elbow), out var e))
            {
                Warnings.Add($"T-pose fix: {arm}/{elbow} not in the skeleton — that arm is not tilted");
                continue;
            }
            var dir = Sk.Bones[e].Pos - Sk.Bones[a].Pos;
            double h = Math.Sqrt(dir.X * dir.X + dir.Z * dir.Z);
            if (h < 1e-9) { Warnings.Add($"T-pose fix: {arm} rest is vertical — not tilted"); continue; }
            double up = Math.Atan2(dir.Y, h) + deg * (Math.PI / 180.0);   // MMD is Y-up: + = towards the head
            var raised = new V3(dir.X / h * Math.Cos(up), Math.Sin(up), dir.Z / h * Math.Cos(up));
            var c = Q4.FromTo(dir, raised);
            var below = new List<int>();
            foreach (var j in Order) if (Sk.IsDescendant(j, a)) below.Add(j);
            list.Add((a, c, c.Inv(), below.ToArray()));
        }
        _armTilt = list.ToArray();
    }

    private void ApplyArmTilt()
    {
        foreach (var (arm, c, ci, below) in _armTilt)
        {
            LocalR[arm] = LocalR[arm] * c;
            foreach (var j in below)
            {
                LocalR[j] = ci * LocalR[j] * c;
                LocalT[j] = ci.Rotate(LocalT[j]);
            }
        }
    }

    public MmdPose Pose(double frame)
    {
        for (int i = 0; i < TrackOf.Length; i++)
        {
            var tr = TrackOf[i];
            if (tr == null) { LocalT[i] = V3.Zero; LocalR[i] = Q4.Identity; }
            else tr.Sample(frame, out LocalT[i], out LocalR[i]);
        }
        if (_armTilt.Length > 0) ApplyArmTilt();
        Refresh(Order);
        if (IkEnabled)
        {
            for (int k = 0; k < IkBones.Length; k++)
            {
                var s = IkSched[k];
                if (!s.IsOn(frame)) { s.OffCount++; continue; }   // OFF: keep the VMD FK rotations of the links
                s.OnCount++;
                MmdIkSolver.Solve(this, IkBones[k], Chains[k], Stats);
                Refresh(_subtree[k]);
            }
            Refresh(Order);
        }
        return this;
    }

    public MmdPose Rest()
    {
        for (int i = 0; i < LocalT.Length; i++) { LocalT[i] = V3.Zero; LocalR[i] = Q4.Identity; }
        Refresh(Order);
        return this;
    }
}
