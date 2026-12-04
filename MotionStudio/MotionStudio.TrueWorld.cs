using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Services;
using UnityEngine;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// TRUE world bone poses for the Motion Player probes (`mpcam aim`, `mpcull status` hip). Cold, allocates freely.
//
// Why: the old "live" recipe FK(animatedBonesBuffer locals) × rig-entity LocalToWorld (MpCcBonePos mode 3) is NOT world.
// 2026-11-19 `mpcam aim` (anchor T = (217.64, 59.83, 326.64), yaw 162.8°): every head mapped back through the stage came out
// at R⁻¹(w − T) ≈ T + (0.5, 1.2, 0), and an earlier `mpcull status` hip (105.9, 120.4, −50.2) = T + R·T (+0.8 up) to 0.6 m —
// i.e. w = T + R·(T + R·p_model): the model's world transform applied TWICE. The FK chain's root bone local already
// carries the model world pose, and the rig entity's LocalToWorld multiplies it in again. Near the world origin (the 11-18
// anchor (0, 68.3, 0)) the double transform only adds a height/yaw error, which is why it went unnoticed.
//
// The path is decided per dancer from data, never assumed: compare the root bone's animated local (B) and the rig entity's
// LocalToWorld (L) with the model's ModelGoComp Position/Rotation/Scale (G, the frame its clip is relative to):
//   B ≈ G            → world = FK(locals) alone            (the root bone IS the model world pose; L would double it)
//   B ≈ I and L ≈ G  → world = FK(locals) × L              (the old recipe — right only in this case)
//   B ≈ I            → world = FK(locals) × G
//   otherwise        → FK alone if B is nearer G than identity, else FK × G — both flagged UNPROVEN with the evidence
// `mpcam aim` prints the evidence per dancer and a self-check for You (head 1.4–1.7 m above G, ≤ 0.3 m off it in xz —
// only meaningful standing idle; `mpcam aim self` runs it without a group on stage).
internal sealed partial class MotionStudio
{
    private sealed class MpTw
    {
        public MpCcRig Rig = null!;
        public int Root = -1;
        public N.Matrix4x4 G, B, Parent = N.Matrix4x4.Identity;   // GoComp TRS, root bone local, what FK(locals) is multiplied by
        public bool HasG, Proven;
        public string How = "", Evidence = "";
    }

    private const float MpTwPosTol = 0.05f, MpTwRotTolDeg = 2f, MpTwScaleTol = 0.02f;

    // Resolve one dancer's world path. model = its ZModel (GoComp source); null → no G (path from B/L only).
    private MpTw? MpTwFor(MpEcs x, uint uid, object? model, out string why)
    {
        long rig = MpCcRigByUid(x, uid, out _);
        if (rig == 0) { why = "rig entity not found"; return null; }
        return MpTwForRig(x, rig, model, out why);
    }

    // Same, for a rig entity the caller already resolved (the blob-shadow bind maps every dancer's uid in ONE chunk walk).
    private MpTw? MpTwForRig(MpEcs x, long rig, object? model, out string why)
    {
        why = "";
        if (MpCcRigPose(x, rig) is not { } r) { why = x.LastErr; return null; }
        if (r.Anim == 0) { why = "animatedBonesBuffer unreadable"; return null; }
        var t = new MpTw { Rig = r };
        for (int i = 0; i < r.Count; i++) if (r.Parent[i] < 0) { t.Root = i; break; }
        if (t.Root < 0) { why = "rig has no root bone"; return null; }
        long e = r.Anim + (long)t.Root * MpCcBoneSz;
        t.B = MpTrs(MpV3(e), MpQ(e + 0xC), MpV3(e + 0x1C));
        if (model != null && ApGet(model, "ModelGoComp") is { } gc && ApGet(gc, "Position") is Vector3 p && ApGet(gc, "Rotation") is Quaternion q)
        {
            var s = ApGet(gc, "Scale") is Vector3 sc && sc.sqrMagnitude > 1e-6f ? new N.Vector3(sc.x, sc.y, sc.z) : N.Vector3.One;
            t.G = MpTrs(new N.Vector3(p.x, p.y, p.z), new N.Quaternion(q.x, q.y, q.z, q.w), s);
            t.HasG = true;
        }
        bool bG = t.HasG && MpTwNear(t.B, t.G), lG = t.HasG && r.HasRigM && MpTwNear(r.RigM, t.G), bI = MpTwNear(t.B, N.Matrix4x4.Identity);
        if (bG)
        {
            t.Parent = N.Matrix4x4.Identity; t.Proven = true;
            t.How = lG ? "FK alone (root bone = GoComp world AND rig L2W = GoComp world → FK×rig applied it TWICE)" : "FK alone (root bone = GoComp world)";
        }
        else if (bI && lG) { t.Parent = r.RigM; t.Proven = true; t.How = "FK × rig L2W (root bone ≈ identity, rig L2W = GoComp)"; }
        else if (bI && t.HasG) { t.Parent = t.G; t.Proven = true; t.How = "FK × GoComp (root bone ≈ identity, rig L2W ≠ GoComp)"; }
        // Neither within tolerance: whichever the root bone is NEARER decides (a near-world root under × GoComp would double
        // the transform again — the very bug this file fixes).
        else if (t.HasG && N.Vector3.Distance(t.B.Translation, t.G.Translation) < t.B.Translation.Length())
        { t.Parent = N.Matrix4x4.Identity; t.How = "FK alone — UNPROVEN (root bone nearer GoComp world than identity, outside tolerance)"; }
        else if (t.HasG) { t.Parent = t.G; t.How = "FK × GoComp — UNPROVEN (root bone local is neither GoComp world nor identity)"; }
        else { t.Parent = N.Matrix4x4.Identity; t.How = "FK alone — UNPROVEN (no GoComp to compare)"; }
        t.Evidence = $"G {(t.HasG ? MpTwS(t.G) : "n/a")} | root#{t.Root} {MpTwS(t.B)} | rigL2W {(r.HasRigM ? MpTwS(r.RigM) : "n/a")}";
        return t;
    }

    // World matrix of bone i on the resolved path: local(i) × … × local(root) × Parent (row-vector form).
    private static N.Matrix4x4? MpTwBone(MpTw t, int i) => MpTwFk(t.Rig, i, t.Parent, skipRoot: false);

    private static N.Matrix4x4? MpTwFk(MpCcRig r, int i, N.Matrix4x4 start, bool skipRoot)
    {
        if (i < 0 || i >= r.Count || r.Anim == 0) return null;
        var chain = new List<int>();
        for (int j = i; j >= 0; j = r.Parent[j])
        {
            if (j >= r.Count || chain.Count == 128) return null;
            chain.Add(j);
        }
        var m = start;
        for (int k = chain.Count - 1; k >= 0; k--)
        {
            if (skipRoot && k == chain.Count - 1) continue;
            long e = r.Anim + (long)chain[k] * MpCcBoneSz;
            m = MpTrs(MpV3(e), MpQ(e + 0xC), MpV3(e + 0x1C)) * m;
        }
        return m;
    }

    private static int MpTwIdx(MpCcRig r, string bone)
    {
        var bh = new byte[16];
        return ApBoneHash(bone) is { } h && ApHashBytes(h, bh) && r.ByHash.TryGetValue(ApHex(bh, 0, 16), out var bi) ? bi : -1;
    }

    // Cumulative world scale of a bone's PARENT (row-1 length) — what scales its local translation. For Hip_J this scales the
    // whole clip formation (0.819 on the 11-19 rigs); the camera auto scale multiplies it in (.CameraRigScale.cs). NaN = n/a.
    private static double MpTwParentScale(MpTw t, string bone)
    {
        int i = MpTwIdx(t.Rig, bone);
        int p = i < 0 ? -1 : t.Rig.Parent[i];
        return p >= 0 && MpTwBone(t, p) is { } m ? new N.Vector3(m.M11, m.M12, m.M13).Length() : double.NaN;
    }

    // Same position, rotation within MpTwRotTolDeg, scale within 2 % (decomposed; a non-TRS matrix never matches).
    private static bool MpTwNear(N.Matrix4x4 a, N.Matrix4x4 b)
    {
        if (!N.Matrix4x4.Decompose(a, out var sa, out var qa, out var ta) || !N.Matrix4x4.Decompose(b, out var sb, out var qb, out var tb)) return false;
        float dot = Math.Min(1f, Math.Abs(N.Quaternion.Dot(N.Quaternion.Normalize(qa), N.Quaternion.Normalize(qb))));
        return N.Vector3.Distance(ta, tb) < MpTwPosTol && 2f * MathF.Acos(dot) * 180f / MathF.PI < MpTwRotTolDeg
               && N.Vector3.Distance(sa, sb) < MpTwScaleTol * Math.Max(1f, sb.Length());
    }

    // Heading of a matrix's local +Z (row 3 in row-vector form): 0 = +Z, +90 = +X (MpYawDeg convention).
    private static double MpTwYaw(N.Matrix4x4 m) => Math.Atan2(m.M31, m.M33) * 180 / Math.PI;

    private static string MpTwS(N.Matrix4x4 m)
    {
        float sx = new N.Vector3(m.M11, m.M12, m.M13).Length();
        return string.Format(CultureInfo.InvariantCulture, "pos {0} yaw {1:0.0}° scale {2:0.000}", MpF3(m.Translation), MpTwYaw(m), sx);
    }

    // Head forward in world: the Head_J world axis (±X/±Y/±Z) closest to the chest facing (clavicle line). Game rigs have
    // no fixed "head forward" axis we know of, so the axis is picked per dancer and printed with its label.
    private static (N.Vector3 dir, string axis)? MpTwHeadFwd(MpTw t, double? chestYaw)
    {
        if (MpTwBone(t, MpTwIdx(t.Rig, "Head_J")) is not { } m || chestYaw is not double cy) return null;
        var want = new N.Vector3((float)Math.Sin(cy * Math.PI / 180), 0, (float)Math.Cos(cy * Math.PI / 180));
        N.Vector3[] ax = { new(m.M11, m.M12, m.M13), new(m.M21, m.M22, m.M23), new(m.M31, m.M32, m.M33) };
        string[] nm = { "X", "Y", "Z" };
        float best = float.MinValue; (N.Vector3, string)? pick = null;
        for (int k = 0; k < 3; k++)
            foreach (int sg in new[] { 1, -1 })
            {
                var v = N.Vector3.Normalize(ax[k] * sg);
                float d = N.Vector3.Dot(v, want);
                if (d > best) { best = d; pick = (v, (sg > 0 ? "+" : "-") + nm[k]); }
            }
        return pick;
    }
}
