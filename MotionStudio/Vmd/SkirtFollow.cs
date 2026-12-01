using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio.Vmd;

// "Skirt follows legs": key the ROOT bone of every skirt / coat-tail cloth chain so it swings partway with the nearest
// thigh, like an MMD skirt rig. Why: the game's own dances animate the cloth bones' BASE pose (Dance IX
// `as_f_base_emo_feverdance_loop` keys 184 non-muscle bones, 146 of which our clips never key, moving 20–177°; the idle moves
// none), and the dynamic-bone physics only pulls the chain toward that animated pose (stiffness/elasticity). Our clips
// left the chains at rest = hanging straight down, so on a wide MMD stance the cloth sat INSIDE the spread thigh (seen
// in-game 11-18, cloth on AND off; the thigh colliders do track our pose — `mpcloth colliders` lag 0.000 on all 17).
//
// Chains come from the game rig itself (no game types here, worker-thread safe), not the ECS DynamicbonejobComponent:
// the rig is already in hand on the worker, and its bone hashes are what the clip keys. A chain root is found as:
//   • an unmapped subtree (no retargeted body bone inside it) hanging off a TORSO anchor — the hip or a mapped spine bone
//     between the hip and the neck (anything under thighs already follows the leg; arms/head are not skirts);
//   • split at branching hubs (a hub with ≥ 2 children → each child is its own chain), ≥ MinLen bones long;
//   • root within [MinUp, MaxUp] m of the hip joint vertically (standing rest) — the chest-height cape/back ribbons and
//     hair are out — and HANGING: its lowest bone ≥ MinDrop below the root and below the hip joint.
// On the user's rig (rig.json 11-18, 535 bones) that is 20 chains: a 10-chain ring under Hip_J (+0.13 m) and a 10-chain
// ring under Spine1_J (+0.27 m); every one of those 20 roots is keyed and moving in Dance IX (25–54°).
//
// Per frame (hip-local frame): swing = shortest arc from the thigh's NEUTRAL direction (MMD rest stance = Align·rest,
// not the rig refPose, whose thighs are bent forward) to its current direction — swing only, so a thigh TWIST doesn't
// spin the skirt. d = slerp(I, swingL, s·wL) · slerp(I, swingR, s·wR); the root's hip-relative rotation becomes d · (what it
// would be unkeyed), i.e. local = G⁻¹·d·G·refLocal with G = hip⁻¹·(root's parent world). Children stay unkeyed (refPose)
// so physics shapes them. Weights from the root's rest direction around the hip: pure side → that thigh 1.0; front/back
// → both 0.5. Strength = manual setting (Motion Player default 0.8 since 11-18, was 0.5; Rule 12: no auto-tuning).
//
// DYNAMIC weights (mode `dynamic`, 11-18 probe; the DEFAULT since the 11-18 side-by-side, `fixed` above = opt-in): in-game
// at 0.8 the side chain next to a spreading thigh stayed outside, but a front/back or mixed chain (wL .38 / wR .62) still lay through it — a fixed half
// weight only turns it half the leg's swing. Dynamic picks the weights per frame from where each thigh is swinging TO:
// in the hip frame, horizontal (hip-up projected out) thigh displacement from neutral vs the chain's horizontal rest
// direction around the hip; w = clamp(dot(dispDir, chainDir), 0, 1) × ramp(swing ≈ 0..10°) (the ramp keeps the
// direction of a near-zero swing from flickering). No doubling: the stronger leg keeps its weight, the other is scaled
// by (1 − strong). Smoothed per chain with a one-pole low-pass (α 0.5 ≈ 3 frames) in bake order — the bake is
// sequential, one SkirtFollow per conversion, so the state never leaks between clips. Still allocation-free per frame.
//
// SHARED PIVOT (opt-in `pivot shared`; the 11-18 side-by-side kept `own` = the rotation-about-each-root above as the
// default): the user's jacket has two layered rings (10 roots under Hip_J at +0.13 m = black lace INNER, 10 under Spine1_J at +0.27 m = pink OUTER). Each
// root rotating about ITSELF diverges the layers (different pivot heights) → the inner piece poked out through the outer
// one. Shared = every chain gets the same rotation d applied as ONE rigid rotation about the HIP JOINT (chosen over the
// thigh-root midpoint: it is the frame the swings are measured in and needs no extra point): orientation unchanged
// (local = G⁻¹·d·G·rest), plus the root's local TRANSLATION keyed so its position becomes d·p (p = root in hip-local,
// rebuilt per frame from the anchor's body path). Weights were already one function of the horizontal angle around the
// hip (fixed: s = dot(dir, lateral); dynamic: dot with the swing) — chains at the same angle in both rings get the same
// weight; ".81 vs .99" was two chains at different angles.
internal sealed class SkirtChain
{
    public int Bone, Anchor, Length;   // rig index of the root; its nearest mapped (keyed) ancestor; bones on the longest path
    public string AnchorName = "";
    public byte[] Hash = new byte[16];
    public double WL, WR;
    public string Side = "";
    public V3 Rel;                     // rest root position − hip joint (standing model space, m)
    public Q4 RestLocal;               // refPose local rotation of the root
    public Q4 AnchorToParent;          // rest rotation of the root's PARENT in the anchor's frame (that path is unkeyed)
    public int BodyAnchor = -1;        // the anchor's index in the BODY rig (set by SkirtFollow)
    public V3 AnchorToRoot;            // rest root position in the anchor's frame (world units; the path between is unkeyed)
    public V3 RestPos, ParentScale;    // the root's refPose local translation + its parent's rest world scale (shared pivot)
}

internal static class SkirtChains
{
    public const double MinUp = -0.25, MaxUp = 0.40, MinDrop = 0.20;
    public const int MinLen = 3, MaxChains = 64;

    /// <summary>Skirt/coat-tail chain roots of `rig`. Stands the hip up first (EnsureStandingHip) when nothing did.</summary>
    public static List<SkirtChain> Find(GameRig rig, BoneMapping m)
    {
        var outp = new List<SkirtChain>();
        rig.EnsureStandingHip(m.HipGame);
        int n = rig.Bones.Length, hip = rig.Find(m.HipGame);
        var (lt, rt) = Thighs(rig, m);
        if (hip < 0 || lt < 0 || rt < 0) return outp;
        var mapped = new bool[n];
        foreach (var (g, _, _) in m.Bones) { int i = BoneMapping.FindGame(rig, g); if (i >= 0) mapped[i] = true; }
        var hasMapped = new bool[n];
        for (int i = 0; i < n; i++)
            if (mapped[i]) for (int j = i; j >= 0 && !hasMapped[j]; j = rig.Bones[j].Parent) hasMapped[j] = true;
        // Torso anchors: the hip + mapped bones on the neck's path up to it.
        var anchor = new bool[n];
        anchor[hip] = true;
        int neck = BoneMapping.FindGame(rig, "Neck_J");   // Neck1_J on some beast rigs
        if (neck < 0) neck = rig.Find("Head_J");
        if (neck >= 0 && rig.IsDescendant(neck, hip))
            for (int p = rig.Bones[neck].Parent; p >= 0 && p != hip; p = rig.Bones[p].Parent) if (mapped[p]) anchor[p] = true;

        var wp = rig.RestWPos;
        var lat = Horiz(wp[rt] - wp[lt]).Norm();
        var roots = new List<int>();
        for (int i = 0; i < n && outp.Count < MaxChains; i++)
        {
            int par = rig.Bones[i].Parent;
            if (hasMapped[i] || par < 0 || !hasMapped[par]) continue;   // i = top of an unmapped subtree
            int a = par;
            while (a >= 0 && !mapped[a]) a = rig.Bones[a].Parent;
            if (a < 0 || !anchor[a]) continue;
            roots.Clear();
            Split(rig, i, roots);
            foreach (var r in roots)
            {
                var rel = wp[r] - wp[hip];
                if (rel.Y < MinUp || rel.Y > MaxUp) continue;
                var (len, low) = Extent(rig, r);
                if (len < MinLen || low > wp[r].Y - MinDrop || low > wp[hip].Y) continue;
                var h = Horiz(rel).Norm();
                double s = Math.Clamp(V3.Dot(h, lat), -1.0, 1.0);
                var c = new SkirtChain
                {
                    Bone = r, Anchor = a, AnchorName = rig.Bones[a].Name ?? a.ToString(CultureInfo.InvariantCulture), Length = len,
                    WL = (1.0 - s) * 0.5, WR = (1.0 + s) * 0.5, Rel = rel, RestLocal = rig.Bones[r].Rot,
                    AnchorToParent = rig.RestWRot[a].Inv() * rig.RestWRot[rig.Bones[r].Parent],
                    AnchorToRoot = rig.RestWRot[a].Inv().Rotate(wp[r] - wp[a]), RestPos = rig.Bones[r].Pos,
                    ParentScale = rig.RestWScale[rig.Bones[r].Parent],
                    Side = s <= -0.5 ? "L" : s >= 0.5 ? "R" : h.Z >= 0 ? "front" : "back",
                };
                Buffer.BlockCopy(rig.Bones[r].Hash, 0, c.Hash, 0, 16);
                outp.Add(c);
                if (outp.Count >= MaxChains) break;
            }
        }
        return outp;
    }

    // Legs from the mapping ([thigh, knee, foot] per leg); left = name "L_…", else the one at −X (character faces +Z).
    public static (int L, int R) Thighs(GameRig rig, BoneMapping m)
    {
        int l = -1, r = -1;
        foreach (var (g, _) in m.Legs)
        {
            if (g.Length < 2) continue;
            int t = rig.Find(g[0]);
            if (t < 0) continue;
            if (g[0].StartsWith("L_", StringComparison.Ordinal)) l = t;
            else if (g[0].StartsWith("R_", StringComparison.Ordinal)) r = t;
        }
        return (l, r);
    }

    public static int Knee(GameRig rig, BoneMapping m, int thigh)
    {
        foreach (var (g, _) in m.Legs) if (g.Length >= 2 && rig.Find(g[0]) == thigh) return rig.Find(g[1]);
        return -1;
    }

    // A hub (≥ 2 children) is not itself a chain: each child is. Recursion depth = chain depth (~10 on real rigs).
    private static void Split(GameRig rig, int b, List<int> roots)
    {
        var k = rig.Children[b];
        if (k.Count >= 2) foreach (var c in k) Split(rig, c, roots);
        else roots.Add(b);
    }

    // (bones on the longest downward path, lowest rest Y in the subtree).
    private static (int Len, double Low) Extent(GameRig rig, int b)
    {
        int len = 0;
        double low = rig.RestWPos[b].Y;
        foreach (var c in rig.Children[b])
        {
            var (l, y) = Extent(rig, c);
            if (l > len) len = l;
            if (y < low) low = y;
        }
        return (len + 1, low);
    }

    private static V3 Horiz(V3 v) => new(v.X, 0, v.Z);
}

// Per-frame driver: runs inside the converter's bake loop right after Retargeter.Frame (reads its World rotations).
// Allocation-free per frame; all chains (body rig + other dancers' rigs, deduplicated by hash) share one swing pair.
internal sealed class SkirtFollow
{
    public readonly List<SkirtChain> Chains = new();
    public readonly List<string> Notes = new();
    private readonly int _hip, _lt, _rt;
    private readonly V3 _ldL, _ldR, _dnL, _dnR;   // thigh→knee in thigh-local; neutral thigh direction in hip-local
    private readonly double _s;
    private readonly bool _dyn;
    private V3 _up;                                // hip-local "up" at neutral (dynamic mode)
    private V3[] _cdir = Array.Empty<V3>();        // per chain: horizontal rest direction around the hip, hip-local, unit
    private double[] _wl = Array.Empty<double>(), _wr = Array.Empty<double>();   // smoothed dynamic weights
    private bool _primed;                          // first frame seeds the low-pass instead of easing in from 0
    private const double DynRampRad = 10.0 * Math.PI / 180.0, DynAlpha = 0.5;
    // Shared pivot: distinct body anchors, each with its body-rig path below the hip (bone, rest offset in its parent's
    // frame) so its position in hip-local can be rebuilt from this frame's World rotations; per chain its anchor slot.
    public readonly bool Shared;
    private int[] _aBone = Array.Empty<int>(), _slot = Array.Empty<int>();
    private int[][] _aPath = Array.Empty<int[]>();
    private V3[][] _aOff = Array.Empty<V3[]>();
    private V3[] _aPos = Array.Empty<V3>();
    private GameRig _body = null!;
    private int Parent(int b) => _body.Bones[b].Parent;

    public SkirtFollow(Retargeter rt, BoneMapping m, IReadOnlyList<GameRig> rigs, double strength, bool dynamic = true,
                       bool sharedPivot = false)
    {
        _dyn = dynamic;
        Shared = sharedPivot;
        var body = rt.Rig;
        _s = Math.Clamp(strength, 0.0, 1.0);
        _hip = body.Find(m.HipGame);
        (_lt, _rt) = SkirtChains.Thighs(body, m);
        int kl = _lt >= 0 ? SkirtChains.Knee(body, m, _lt) : -1, kr = _rt >= 0 ? SkirtChains.Knee(body, m, _rt) : -1;
        if (_hip < 0 || kl < 0 || kr < 0) { Notes.Add("skirt follow: hip/thigh/knee bones missing — off"); return; }
        var rw = body.RestWRot; var wp = body.RestWPos;
        _ldL = rw[_lt].Inv().Rotate(wp[kl] - wp[_lt]);
        _ldR = rw[_rt].Inv().Rotate(wp[kr] - wp[_rt]);
        var hn = (rt.Align[_hip] * rw[_hip]).Inv();
        _dnL = (hn * rt.Align[_lt] * rw[_lt]).Rotate(_ldL);
        _dnR = (hn * rt.Align[_rt] * rw[_rt]).Rotate(_ldR);

        // One curve set per hash: the body's keyed bones are never re-keyed, and a chain present in several dancers'
        // rigs (same outfit piece) is keyed once — the first rig wins (the body rig is rigs[0]).
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var gi in rt.Map.Keys) seen.Add(Convert.ToHexString(body.Bones[gi].Hash));
        for (int r = 0; r < rigs.Count; r++)
        {
            var found = SkirtChains.Find(rigs[r], m);
            int added = 0;
            foreach (var c in found)
            {
                c.BodyAnchor = ReferenceEquals(rigs[r], body) ? c.Anchor : body.Find(c.AnchorName);
                if (c.BodyAnchor < 0 || !seen.Add(Convert.ToHexString(c.Hash))) continue;
                Chains.Add(c);
                added++;
            }
            Notes.Add(string.Format(CultureInfo.InvariantCulture, "skirt follow: rig {0} → {1} chain root(s), {2} keyed",
                Convert.ToHexString(rigs[r].RigHash, 0, 4), found.Count, added));
        }
        if (Shared) BuildAnchors(body);
        if (!_dyn) return;
        // Rest geometry → the neutral hip frame the per-frame swings are measured in (same hn as _dnL/_dnR). Rel of another
        // dancer's chain is from ITS standing rest; every rig stands its hip up, so the direction around the hip compares.
        _up = hn.Rotate(new V3(0, 1, 0)).Norm();
        _cdir = new V3[Chains.Count];
        _wl = new double[Chains.Count];
        _wr = new double[Chains.Count];
        for (int k = 0; k < Chains.Count; k++) _cdir[k] = Flat(hn.Rotate(Chains[k].Rel)).Norm();
        Notes.Add("skirt follow: DYNAMIC weights (per frame from the thighs' swing direction)");
    }

    private void BuildAnchors(GameRig body)
    {
        _body = body;
        var anchors = new List<int>();
        _slot = new int[Chains.Count];
        for (int k = 0; k < Chains.Count; k++)
        {
            int a = Chains[k].BodyAnchor, s = anchors.IndexOf(a);
            if (s < 0 && a != _hip && !body.IsDescendant(a, _hip)) { _slot[k] = -1; continue; }   // not under the hip: own pivot
            if (s < 0) { s = anchors.Count; anchors.Add(a); }
            _slot[k] = s;
        }
        _aBone = anchors.ToArray();
        _aPath = new int[anchors.Count][];
        _aOff = new V3[anchors.Count][];
        _aPos = new V3[anchors.Count];
        for (int s = 0; s < anchors.Count; s++)
        {
            var path = new List<int>();
            for (int b = anchors[s]; b != _hip; b = body.Bones[b].Parent) path.Insert(0, b);
            _aPath[s] = path.ToArray();
            _aOff[s] = new V3[path.Count];
            for (int i = 0; i < path.Count; i++)
            {
                int b = path[i], p = body.Bones[b].Parent;
                _aOff[s][i] = body.RestWRot[p].Inv().Rotate(body.RestWPos[b] - body.RestWPos[p]);
            }
        }
        Notes.Add(string.Format(CultureInfo.InvariantCulture, "skirt follow: SHARED pivot (hip joint) — {0} anchor(s), roots keyed with T", anchors.Count));
    }

    private static V3 DivC(V3 a, V3 b) =>
        new(Math.Abs(b.X) > 1e-9 ? a.X / b.X : a.X, Math.Abs(b.Y) > 1e-9 ? a.Y / b.Y : a.Y, Math.Abs(b.Z) > 1e-9 ? a.Z / b.Z : a.Z);

    private V3 Flat(V3 v) => v - _up * V3.Dot(v, _up);

    // Horizontal swing direction of a thigh (unit) and its 0..1 ramp; cur/neutral are thigh→knee in hip-local.
    private V3 SwingDir(V3 cur, V3 neutral, out double ramp)
    {
        var dsp = Flat(cur - neutral);
        double len = neutral.Len, mag = dsp.Len;
        ramp = len > 1e-9 ? Math.Clamp(mag / (len * Math.Sin(DynRampRad)), 0.0, 1.0) : 0.0;
        return mag > 1e-9 ? dsp * (1.0 / mag) : V3.Zero;
    }

    /// <summary>Root local rotation of every chain this frame into `outp` (Chains order). `w` = Retargeter.World.
    /// Shared pivot: also the root's local translation into `outT` (same order; required then).</summary>
    public void Frame(Q4[] w, Q4[] outp, V3[]? outT = null)
    {
        if (Chains.Count == 0) return;
        var hInv = w[_hip].Inv();
        if (Shared)
            for (int s = 0; s < _aBone.Length; s++)   // anchor positions in hip-local, from this frame's rotations
            {
                var pos = V3.Zero;
                var path = _aPath[s];
                for (int i = 0; i < path.Length; i++) pos = pos + (hInv * w[Parent(path[i])]).Rotate(_aOff[s][i]);
                _aPos[s] = pos;
            }
        var cL = (hInv * w[_lt]).Rotate(_ldL);
        var cR = (hInv * w[_rt]).Rotate(_ldR);
        var sL = Q4.FromTo(_dnL, cL);
        var sR = Q4.FromTo(_dnR, cR);
        V3 dL = default, dR = default;
        double rL = 0, rR = 0;
        if (_dyn) { dL = SwingDir(cL, _dnL, out rL); dR = SwingDir(cR, _dnR, out rR); }
        for (int k = 0; k < Chains.Count; k++)
        {
            var c = Chains[k];
            double wl = c.WL, wr = c.WR;
            if (_dyn)
            {
                double al = Math.Clamp(V3.Dot(dL, _cdir[k]), 0.0, 1.0) * rL, ar = Math.Clamp(V3.Dot(dR, _cdir[k]), 0.0, 1.0) * rR;
                if (al >= ar) ar *= 1.0 - al; else al *= 1.0 - ar;   // the stronger leg drives; no doubled swing
                if (_primed) { _wl[k] += DynAlpha * (al - _wl[k]); _wr[k] += DynAlpha * (ar - _wr[k]); }
                else { _wl[k] = al; _wr[k] = ar; }
                wl = _wl[k]; wr = _wr[k];
            }
            var d = Q4.Slerp(Q4.Identity, sL, _s * wl) * Q4.Slerp(Q4.Identity, sR, _s * wr);
            var ga = hInv * w[c.BodyAnchor];
            var g = ga * c.AnchorToParent;   // the root's parent, in hip-local
            outp[k] = (g.Inv() * d * g * c.RestLocal).Norm();
            if (!Shared) continue;
            // Same rotation d, but about the HIP JOINT instead of the root: the root moves by d·p − p (p = root in
            // hip-local), expressed in its parent's frame and undone by the parent's world scale (GameRig.Fk).
            if (_slot[k] < 0) { outT![k] = c.RestPos; continue; }
            var p = _aPos[_slot[k]] + ga.Rotate(c.AnchorToRoot);
            outT![k] = c.RestPos + DivC(g.Inv().Rotate(d.Rotate(p) - p), c.ParentScale);
        }
        _primed = true;
    }
}
