using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace Stellar.PhotoStudio.Vmd;

// World-space rotation retarget: posed MMD skeleton → game rig LOCAL rotations (+ hip local position) — port of
// tools\vmd2clip\retarget.py. For every mapped game bone g ← MMD bone m (all in game space; MMD converted by the yaw):
//   D(m) = world rotation of m this frame (MMD rest orientation is identity → world == delta from rest)
//   Align(g) = fromTo(game rest dir of g, MMD rest dir of m), dir = bone → mean of its mapped children (or `aim`)
//   W(g) = D(m)·Align(g)·gameRestWorld(g);  local(g) = W(parent)⁻¹·W(g)
// Align poses the game rig into the MMD rest stance first, so differing rest poses (A- vs T-pose arms) cancel.
// HANDS (mapping "palm"): direction-only FromTo leaves the ROLL about the bone axis to chance — on the real rig the palm
// came out rolled ~27° (knuckles in the wrong plane) and every fingertip (no mapped child → inherited alignment) bent ~31°
// sideways. Every mapped bone from the palm's wrist down is aligned on TWO axes: primary = bone direction (children / aim,
// or for a tip bone "the same local axis its parent→self offset uses" vs the MMD parent→self direction), secondary = the
// rest palm normal of each rig (cross(wrist→knuckle midpoint, index1→pinky1)) for the wrist and each finger's first
// segment, carried down the finger by the rest joint rotations for the deeper segments (FingerSecondary: projecting the
// normal onto a segment curled past 90° flips it); Align = roll-about-primary · FromTo. The normal, not the lateral
// knuckle vector, is the secondary because the thumb runs close to the lateral axis. Unmapped
// game bones keep their refPose local (W = W(parent)·refLocal) — that carries the intermediate bones MMD lacks.
// Hip translation: W_pos(hip) = gameRestWorldPos(hip) + s·conv(MMD world pos(m_hip) − MMD rest pos(m_hip)),
// s = game leg length / MMD leg length, expressed in the hip parent's (rest) frame. The game REST is refPose except the
// standing-hip override (GameRig.SetRest) — every child's local is then relative to the standing, animated hip.
internal sealed class BoneMapping
{
    public List<(string Game, string[] Mmd, bool Exclusive)> Bones = new();   // JSON order matters (exclusive lists)
    public Dictionary<string, (string GameChild, string Mmd)> Aim = new(StringComparer.Ordinal);
    public string HipGame = "Hip_J", HipMmd = "下半身";
    public List<(string[] Game, string[] Mmd)> Legs = new();
    public List<(string[] Game, string[] Mmd)> Palms = new();   // [wrist, index1, pinky1] per rig

    public const string EmbeddedName = "Stellar.PhotoStudio.Vmd.mapping_default.json";

    // Game-bone fallbacks, used only when the rig lacks the mapped name: some beast/bird monster rigs (tier B, Foxen /
    // vulture survey 11-30) name their neck Neck1_J instead of Neck_J.
    private static readonly Dictionary<string, string> GameAlias = new(StringComparer.Ordinal) { ["Neck_J"] = "Neck1_J" };

    /// <summary>rig.Find(name), else its alias (GameAlias). -1 = neither.</summary>
    public static int FindGame(GameRig rig, string name)
    {
        int i = rig.Find(name);
        return i >= 0 || !GameAlias.TryGetValue(name, out var a) ? i : rig.Find(a);
    }

    public static BoneMapping LoadEmbedded()
    {
        using var s = typeof(BoneMapping).Assembly.GetManifestResourceStream(EmbeddedName)
                      ?? throw new FileNotFoundException("embedded resource missing: " + EmbeddedName);
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return FromJson(ms.ToArray());
    }

    public static BoneMapping FromJson(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8);
        var r = doc.RootElement;
        var m = new BoneMapping();
        foreach (var p in r.GetProperty("bones").EnumerateObject())
            m.Bones.Add(p.Value.ValueKind == JsonValueKind.Array ? (p.Name, Strs(p.Value), true) : (p.Name, new[] { p.Value.GetString() ?? "" }, false));
        if (r.TryGetProperty("aim", out var aim))
            foreach (var p in aim.EnumerateObject()) m.Aim[p.Name] = (p.Value[0].GetString() ?? "", p.Value[1].GetString() ?? "");
        if (r.TryGetProperty("hip", out var hip))
        {
            if (hip.TryGetProperty("game", out var g)) m.HipGame = g.GetString() ?? m.HipGame;
            if (hip.TryGetProperty("mmd", out var mm)) m.HipMmd = mm.GetString() ?? m.HipMmd;
        }
        if (r.TryGetProperty("legs", out var legs))
            foreach (var l in legs.EnumerateArray()) m.Legs.Add((Strs(l.GetProperty("game")), Strs(l.GetProperty("mmd"))));
        if (r.TryGetProperty("palm", out var palms))
            foreach (var l in palms.EnumerateArray()) m.Palms.Add((Strs(l.GetProperty("game")), Strs(l.GetProperty("mmd"))));
        return m;
    }

    private static string[] Strs(JsonElement a)
    {
        var r = new string[a.GetArrayLength()];
        for (int i = 0; i < r.Length; i++) r[i] = a[i].GetString() ?? "";
        return r;
    }
}

internal sealed partial class Retargeter
{
    public const double PartialUpAutoDeg = 60.0;

    public readonly GameRig Rig;
    public readonly MmdSkeleton Sk;
    public readonly Q4 Yaw;
    public readonly Dictionary<int, int> Map = new();   // game index → MMD index
    public readonly List<string> Notes = new();
    public readonly Q4[] Align;
    public readonly string[] AlignSrc;
    public readonly int HipG, HipM;
    public readonly double Scale, GameLeg, MmdLeg;
    public readonly bool Partial;  // rest-relative mode (see the ctor): F-frame delta, arm-only Align, no hip translation
                                   // (also set for a beast on four legs — BeastPose.cs: no F⁻¹, limb Align, hip bob + twist)
    private readonly Q4[] _wrot;   // per-frame scratch (no allocation in Frame)
    private readonly Q4 _fInv;     // partial: model frame → rig rest frame (F⁻¹)
    private readonly Q4[] _fRest;  // partial: F·gameRestWorld per bone (empty for a full body)

    /// <summary>World (model-space) rotation of every rig bone from the last Frame() — read by SkirtFollow.</summary>
    public Q4[] World => _wrot;

    // partial = a body that can't be stood up (no hip, or no Head_J + UpLegs: GameRig.CanStandUp) — a monster that has only
    // a head / arms / a spine. Each mapped bone turns by the MMD bone's world delta D(m) from rest (MMD rest = identity).
    // ⚠️ A world delta is only frame-independent if the rig's REST world frame is the converter's model frame (Y-up,
    // character right = +X, faces +Z). The real rigs' refPose is NOT (FBX Z-up bind, see GameRig "standing hip"); the full
    // path fixes that by standing the hip up, a partial body has no hip — so the arachnocrab's arms (2ea0fea: plain
    // W = D·rest) turned about the wrong world axes. Partial now derives F = rig rest frame → model frame from the bones
    // it has (PartialFrame: up by the PartialUp rule, side = L_Arm_J→R_Arm_J projected ⟂ up) and conjugates:
    //   W(g) = F⁻¹·D(m)·Align(g)·F·gameRestWorld(g)
    // Align = the full path's direction FromTo, for the ARM CHAINS only (option 2: hang the claws into the MMD A-stance so
    // a dance's "arm up from hanging" starts where the human arm starts) — armAlign = false (`mppartial align off`) skips
    // it: the claws move from their own rest pose, deltas only. Everything else keeps identity. No frame (an arm missing,
    // or the head under the `head` rule) → F = identity and no Align = the 2ea0fea behaviour, noted. Parents come from the
    // rig's own hierarchy; unmapped ones keep refPose (Frame). No hip translation (Frame returns null). Full bodies
    // (partial = false) take the unchanged path below and ignore up/armAlign, so their clips stay byte-identical.
    // A partial rig WITHOUT named leg chains also maps legs found by SHAPE (ShapeLegs.cs; `legs` = the `mplegs follow` mode).
    // four = a beast kept on four legs (`mpbeast four`, BeastPose.cs) — only for a full-body rig, never with partial.
    public Retargeter(GameRig rig, MmdSkeleton sk, BoneMapping mapping, double yawDeg = 180.0, bool partial = false,
                      PartialUp up = PartialUp.Auto, bool armAlign = true, LegFollow legs = LegFollow.Alternate,
                      BeastInfo? four = null)
    {
        Rig = rig; Sk = sk;
        Partial = partial || four != null;
        _four = four != null;
        Yaw = Facing.Yaw(yawDeg);
        var byKey = sk.ByNormName();
        ResolveMapping(mapping, byKey);
        var mpos = new V3[sk.Bones.Length];   // MMD rest positions in game space (MMD units)
        for (int i = 0; i < mpos.Length; i++) mpos[i] = Facing.ConvVec(sk.Bones[i].Pos, Yaw);
        int n = rig.Bones.Length;
        Align = new Q4[n];
        AlignSrc = new string[n];
        for (int i = 0; i < n; i++) Align[i] = Q4.Identity;
        var gpos = rig.RestWPos;   // game rest positions in the frame Align is computed in (full body: as-is)
        int[] alignOrder = rig.Order;
        _fInv = Q4.Identity;
        _fRest = Array.Empty<Q4>();
        if (four != null)   // beast on four legs (BeastPose.cs): F without F⁻¹, limb chains stance-aligned, the rest deltas only
        {
            Notes.Add(four.Note + " — mode four: stays on four legs (MMD legs → hind legs, arms → front legs), no stand-up");
            foreach (var gi in Map.Keys) AlignSrc[gi] = "delta (beast four)";
            _fRest = new Q4[n];
            gpos = new V3[n];
            for (int i = 0; i < n; i++) { _fRest[i] = four.F * rig.RestWRot[i]; gpos[i] = four.F.Rotate(rig.RestWPos[i]); }
            alignOrder = LimbChains();
        }
        else if (partial)
        {
            foreach (var gi in Map.Keys) AlignSrc[gi] = "rest (partial body)";
            Notes.Add($"partial body: world-space transfer — {Map.Count} bone(s) move from the rig's own rest pose, no stand-up, no hip translation");
            bool framed = PartialFrame(rig, up, out var f, out var fnote);
            Notes.Add("partial body: " + fnote + (!framed ? "" : armAlign ? "; arm chains stance-aligned (align on)"
                                                                         : "; arm stance align OFF — claws move from their own rest, deltas only"));
            _fInv = f.Inv();
            _fRest = new Q4[n];
            for (int i = 0; i < n; i++) _fRest[i] = f * rig.RestWRot[i];
            // Option 2 — arm stance: only the arm chains get the full path's direction Align (computed in the F frame, where
            // the MMD rest directions live too). Without a frame there is no common space to compare directions in → none.
            alignOrder = framed && armAlign ? ArmChains() : Array.Empty<int>();
            if (framed)
            {
                gpos = new V3[n];
                for (int i = 0; i < n; i++) gpos[i] = f.Rotate(rig.RestWPos[i]);
            }
            // No named leg chains: legs found by SHAPE (ShapeLegs.cs) take the MMD legs; same stance switch as the claws.
            if (legs != LegFollow.Off && !rig.HasLegChains()) AddShapeLegs(mapping, byKey, mpos, gpos, f, framed && armAlign, legs);
        }
        if (Map.Count == 0) throw new InvalidOperationException("no game bone mapped");   // after the shape legs (they may be all it has)
        var palms = Partial ? new Dictionary<int, (V3 Game, V3 Mmd, int MmdWrist)>() : Palms(mapping, byKey, mpos);
        var sec = new Dictionary<int, V3>();   // palm bone → its effective game rest secondary, ⟂ its primary
        foreach (var gi in alignOrder)
        {
            if (!Map.TryGetValue(gi, out var mi)) continue;
            V3? gdir = null, mdir = null;
            var kids = MappedChildren(gi, mi);
            if (kids.Count > 0)
            {
                V3 gs = default, ms = default;
                foreach (var k in kids) { gs += gpos[k]; ms += mpos[Map[k]]; }
                double c = kids.Count;   // divide (not × 1/n): same rounding as the Python _mean
                gdir = new V3(gs.X / c, gs.Y / c, gs.Z / c) - gpos[gi];
                mdir = new V3(ms.X / c, ms.Y / c, ms.Z / c) - mpos[mi];
                AlignSrc[gi] = "children";
            }
            else if (rig.Bones[gi].Name is { } gn && mapping.Aim.TryGetValue(gn, out var aim))
            {
                int gk = rig.Find(aim.GameChild);
                int mk = byKey.TryGetValue(MmdNames.Norm(aim.Mmd), out var t) ? t : -1;
                if (gk >= 0 && mk >= 0)
                {
                    gdir = gpos[gk] - gpos[gi];
                    mdir = mpos[mk] - mpos[mi];
                    AlignSrc[gi] = "aim " + aim.GameChild;
                }
            }
            bool isPalm = palms.TryGetValue(gi, out var palm);
            if (isPalm) palm = FingerSecondary(gi, palm, sec);
            if (isPalm && gdir is null)   // tip bone: continue along its own parent→self offset axis
            {
                int p = rig.Bones[gi].Parent;
                gdir = rig.RestWRot[gi].Rotate(rig.RestWRot[p].Inv().Rotate(rig.RestWPos[gi] - rig.RestWPos[p]));
                int mp = sk.Bones[mi].Parent;
                mdir = mp >= 0 ? mpos[mi] - mpos[mp] : null;
                AlignSrc[gi] = "tip";
            }
            if (gdir is { } gd && mdir is { } md && gd.Len > 1e-6 && md.Len > 1e-6)
            {
                Align[gi] = isPalm ? FrameAlign(gd, palm.Game, md, palm.Mmd) : Q4.FromTo(gd, md);
                if (isPalm) { AlignSrc[gi] += " +palm roll"; sec[gi] = Perp(palm.Game, gd); }
            }
            else
            {
                int p = MappedAncestor(gi);
                Align[gi] = p >= 0 ? Align[p] : Q4.Identity;
                AlignSrc[gi] = "inherit";
            }
        }
        if (partial && alignOrder.Length > 0)
        {
            var sb = new System.Text.StringBuilder("partial body: arm stance Align —");
            foreach (var gi in alignOrder) if (Map.ContainsKey(gi)) sb.Append(' ').Append(rig.Bones[gi].Name).Append(" [").Append(AlignSrc[gi]).Append(']');
            Notes.Add(sb.ToString());
        }
        HipG = rig.Find(mapping.HipGame);
        HipM = byKey.TryGetValue(MmdNames.Norm(mapping.HipMmd), out var hm) ? hm : -1;
        if (HipG >= 0 && (!Partial || _four))   // partial: no hip translation, so mapped ancestors are fine
            for (int p = rig.Bones[HipG].Parent; p >= 0; p = rig.Bones[p].Parent)
                if (Map.ContainsKey(p))
                    throw new InvalidOperationException($"hip translation assumes the hip's ancestors are unkeyed ({rig.Bones[p].Name} is mapped)");
        (Scale, GameLeg, MmdLeg) = LegRatio(mapping, byKey);
        if (four != null && HipG >= 0 && HipM >= 0) FourHip(mapping, byKey, gpos, mpos);
        _wrot = new Q4[n];
    }

    // game index → (game rest palm normal, MMD rest palm normal, MMD wrist) for every mapped bone at/below each palm's wrist.
    private Dictionary<int, (V3 Game, V3 Mmd, int MmdWrist)> Palms(BoneMapping mapping, Dictionary<string, int> byKey, V3[] mpos)
    {
        var outp = new Dictionary<int, (V3, V3, int)>();
        foreach (var (gnames, mnames) in mapping.Palms)
        {
            var g = Array.ConvertAll(gnames, Rig.Find);
            var m = Array.ConvertAll(mnames, s => byKey.TryGetValue(MmdNames.Norm(s), out var j) ? j : -1);
            if (g.Length < 3 || m.Length < 3 || Array.Exists(g, x => x < 0) || Array.Exists(m, x => x < 0))
            {
                Notes.Add($"palm {(gnames.Length > 0 ? gnames[0] : "?")}: bones missing — hand keeps direction-only alignment");
                continue;
            }
            var gn = PalmNormal(Rig.RestWPos[g[0]], Rig.RestWPos[g[1]], Rig.RestWPos[g[2]]);
            var mn = PalmNormal(mpos[m[0]], mpos[m[1]], mpos[m[2]]);
            foreach (var gi in Map.Keys)
                if (gi == g[0] || Rig.IsDescendant(gi, g[0])) outp[gi] = (gn, mn, m[0]);
        }
        return outp;
    }

    // Secondary axis of a palm bone. The wrist/hand and each finger's FIRST segment use the palm normal; deeper segments
    // carry their mapped parent's (perpendicular) secondary through the rest joint rotation — parallel transport.
    // Projecting the palm normal onto every segment instead flips it once a segment is curled past 90° from the palm
    // plane: the game rig's refPose fingers are pre-curled 33+36+36°, so every game fingertip's "dorsal" came out on the
    // palm side and the alignment rolled the 3rd segments 163–178° (nails sideways/down, fingers looking thin), ring/pinky
    // middles ~8°. The game's finger joints hinge about their local Z (the idle curls about Z only), so the carried axis IS
    // the segment's own nail normal. MMD bones carry no rest rotation (identity: no bind roll), so carrying leaves the MMD
    // palm normal as it is — the same rule on both rigs. The thumb follows it too (palm normal at its first segment).
    private (V3 Game, V3 Mmd, int MmdWrist) FingerSecondary(int gi, (V3 Game, V3 Mmd, int MmdWrist) palm, Dictionary<int, V3> sec)
    {
        int p = MappedAncestor(gi);
        if (p < 0 || !sec.TryGetValue(p, out var ps) || Map[p] == palm.MmdWrist) return palm;   // wrist/hand or first segment
        var rw = Rig.RestWRot;
        return (rw[gi].Rotate(rw[p].Inv().Rotate(ps)), palm.Mmd, palm.MmdWrist);
    }

    private static V3 Perp(V3 v, V3 d)
    {
        var n = d.Norm();
        return v - n * V3.Dot(v, n);
    }

    // cross(wrist→knuckle midpoint, index1→pinky1). Same formula on both rigs, so its handedness (palm side on the left
    // hand, back side on the right) cancels in the alignment.
    private static V3 PalmNormal(V3 wrist, V3 index1, V3 pinky1) =>
        V3.Cross((index1 + pinky1) * 0.5 - wrist, pinky1 - index1);

    // Rotation taking the game frame (primary gp, secondary gs) onto the MMD one (mp, ms): FromTo of the primaries, then
    // the roll about mp that brings the carried game secondary onto the MMD secondary (both projected off mp).
    private static Q4 FrameAlign(V3 gp, V3 gs, V3 mp, V3 ms)
    {
        var q1 = Q4.FromTo(gp, mp);
        var m = mp.Norm();
        var a = q1.Rotate(gs);
        a = a - m * V3.Dot(a, m);
        var b = ms - m * V3.Dot(ms, m);
        if (a.Len < 1e-9 || b.Len < 1e-9) return q1;   // secondary parallel to the bone: roll undefined
        double ang = Math.Atan2(V3.Dot(V3.Cross(a, b), m), V3.Dot(a, b));
        return Q4.AxisAngle(m, ang) * q1;
    }

    private void ResolveMapping(BoneMapping mapping, Dictionary<string, int> byKey)
    {
        var taken = new HashSet<int>();
        foreach (var (gname, cands, exclusive) in mapping.Bones)
        {
            // A bone the rig lacks (fingers on a beast, toes, …) is simply not keyed: Map, Align, Palms, LegRatio and the
            // hip all look bones up by index and skip a −1, so a partial body converts without exceptions or NaNs.
            int gi = BoneMapping.FindGame(Rig, gname);
            if (gi < 0) { Notes.Add($"game bone {gname} not in rig — skipped"); continue; }
            if (Rig.Bones[gi].Name != gname) Notes.Add($"game bone {gname} not in rig — using {Rig.Bones[gi].Name}");
            if (gname == "Root_J") { Notes.Add("Root_J is never keyed (game clips leave it to refPose)"); continue; }
            int mi = -1;
            foreach (var c in cands)
                if (byKey.TryGetValue(MmdNames.Norm(c), out var j) && !(exclusive && taken.Contains(j))) { mi = j; break; }
            if (mi < 0) { Notes.Add($"{gname}: none of [{string.Join(", ", cands)}] in the MMD model — keeps refPose"); continue; }
            if (exclusive) taken.Add(mi);
            Map[gi] = mi;
        }
    }

    // First mapped game descendants (breadth-first through unmapped / non-qualifying bones) whose MMD bone is a strict
    // descendant of mi.
    private List<int> MappedChildren(int gi, int mi)
    {
        var outp = new List<int>();
        var queue = new Queue<int>(Rig.Children[gi]);
        while (queue.Count > 0)
        {
            int k = queue.Dequeue();
            if (Map.TryGetValue(k, out var mk) && mk != mi && Sk.IsDescendant(mk, mi)) outp.Add(k);
            else foreach (var c in Rig.Children[k]) queue.Enqueue(c);
        }
        return outp;
    }

    private int MappedAncestor(int gi)
    {
        int p = Rig.Bones[gi].Parent;
        while (p >= 0 && !Map.ContainsKey(p)) p = Rig.Bones[p].Parent;
        return p;
    }

    private (double, double, double) LegRatio(BoneMapping mapping, Dictionary<string, int> byKey)
    {
        double gl = 0, ml = 0;
        foreach (var (gnames, mnames) in mapping.Legs)
        {
            var gi = Array.ConvertAll(gnames, Rig.Find);
            var mi = Array.ConvertAll(mnames, s => byKey.TryGetValue(MmdNames.Norm(s), out var j) ? j : -1);
            if (Array.Exists(gi, x => x < 0) || Array.Exists(mi, x => x < 0)) continue;
            for (int k = 0; k + 1 < gi.Length; k++) gl += (Rig.RestWPos[gi[k + 1]] - Rig.RestWPos[gi[k]]).Len;
            for (int k = 0; k + 1 < mi.Length; k++) ml += (Sk.Bones[mi[k + 1]].Pos - Sk.Bones[mi[k]].Pos).Len;
        }
        if (gl <= 0 || ml <= 0)
        {
            Notes.Add("leg lengths unavailable — hip translation scale defaults to 0.08 m/unit");
            return (0.08, 0, 0);
        }
        int nl = Math.Max(1, mapping.Legs.Count);
        return (gl / ml, gl / nl, ml / nl);
    }

    /// <summary>Local rotation of every rig bone this frame into `local`; returns the hip local position (or null).</summary>
    public V3? Frame(MmdPose pose, Q4[] local)
    {
        var rig = Rig;
        foreach (var gi in rig.Order)
        {
            var b = rig.Bones[gi];
            var pw = b.Parent >= 0 ? _wrot[b.Parent] : Q4.Identity;
            if (!Map.TryGetValue(gi, out var mi)) { local[gi] = b.Rot; _wrot[gi] = pw * b.Rot; }
            else
            {
                var d = Facing.ConvQuat(pose.GRot[mi], Yaw);
                if (_four && gi == HipG) d = TwistY(d);   // beast four: the hip only turns about up (never pitched upright)
                _wrot[gi] = Partial ? _fInv * d * Align[gi] * _fRest[gi] : d * Align[gi] * rig.RestWRot[gi];
                local[gi] = pw.Inv() * _wrot[gi];
            }
        }
        if ((Partial && !_four) || HipG < 0 || HipM < 0) return null;
        var delta = Facing.ConvVec(pose.GPos[HipM] - Sk.Bones[HipM].Pos, Yaw);
        var w = _four ? new V3(_fourHip.X, _fourHip.Y + delta.Y * _fourScale, _fourHip.Z) : rig.RestWPos[HipG] + delta * Scale;
        int p = rig.Bones[HipG].Parent;
        if (p < 0) return w;
        var rel = rig.RestWRot[p].Inv().Rotate(w - rig.RestWPos[p]);
        var s = rig.RestWScale[p];
        return new V3(rel.X / s.X, rel.Y / s.Y, rel.Z / s.Z);
    }
}
