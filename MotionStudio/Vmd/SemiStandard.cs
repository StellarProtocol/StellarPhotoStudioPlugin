using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// Semi-standard bones (準標準ボーン) the motion keys but the reference skeleton lacks — port of
// tools\vmd2clip\semistd.py. Without the bone its VMD track is simply unmatched and its motion is lost (a 全ての親 travel,
// a グルーブ bounce, D-bone leg offsets). Each is synthesized at the standard spot with the standard parenting, ONLY when
// the motion has a track for it and the skeleton has no bone of that name — so motions that don't use them (and the
// embedded TDA skeleton, which already has 全ての親 / グルーブ / 腰 / 腰キャンセル / 足IK親) give bit-identical results.
//   全ての親   root at the origin; every former root becomes its child
//   グルーブ   = センター position, child of センター, takes over センター's children (上半身/下半身 or 腰)
//   腰         between the 上半身 / 下半身 roots, takes both; also adds 腰キャンセル左/右 (付与 腰 × −1, parent of 足)
//   足IK親     足ＩＫ projected to y = 0, between 足ＩＫ and its parent
//   上半身3    halfway 上半身2 → 首, child of 上半身2, takes over its children (首, shoulders)
//   足D/ひざD/足首D  the D (deform) leg chain beside the FK legs: parent 腰キャンセル (足's parent), 付与 rotation of
//              足/ひざ/足首 × 1 + their own key on top. The mapping prefers the D bones for the game legs, so a D key
//              adds onto the FK/IK leg exactly as in MMD; unkeyed, a D bone is an exact copy (MmdPose.QPow t == 1).
// Hip translation (下半身 world position) and the whole-body rotation then come out of plain FK: 全ての親 + センター +
// グルーブ (+ 腰) all sit above 下半身.
internal static class SemiStandard
{
    private sealed class Node
    {
        public MmdBone B = null!;
        public Node? Parent, Append, IkTarget;
        public Node[] Links = Array.Empty<Node>();
    }

    public static MmdSkeleton Augment(MmdSkeleton sk, VmdMotionData motion, List<string> notes)
    {
        var keyed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in motion.Tracks) if (t.Frames.Length > 0) keyed.Add(MmdNames.NormRaw(t.RawName));
        var have = sk.ByNormName();
        bool Want(string name) => keyed.Contains(MmdNames.Norm(name)) && !have.ContainsKey(MmdNames.Norm(name));

        // Cheap exit first: nothing to add → the very same skeleton object (exact parity).
        string[] all = { "全ての親", "グルーブ", "腰", "左足IK親", "右足IK親", "上半身3",
                         "左足D", "左ひざD", "左足首D", "右足D", "右ひざD", "右足首D" };
        if (!Array.Exists(all, Want)) return sk;

        var seq = new List<Node>(sk.Bones.Length + 12);
        foreach (var b in sk.Bones)
            seq.Add(new Node { B = new MmdBone
            {
                Name = b.Name, Pos = b.Pos, Layer = b.Layer, AfterPhysics = b.AfterPhysics, AppendRatio = b.AppendRatio,
                AppendRot = b.AppendRot, AppendMove = b.AppendMove, AppendLocal = b.AppendLocal,
            } });
        for (int i = 0; i < sk.Bones.Length; i++)
        {
            var b = sk.Bones[i];
            var n = seq[i];
            if (b.Parent >= 0) n.Parent = seq[b.Parent];
            if (b.AppendParent >= 0) n.Append = seq[b.AppendParent];
            if (b.Ik != null)
            {
                n.B.Ik = new MmdIk { Loops = b.Ik.Loops, LimitAngle = b.Ik.LimitAngle };
                n.IkTarget = seq[b.Ik.Target];
                n.Links = Array.ConvertAll(b.Ik.Links, l => seq[l.Bone]);
                n.B.Ik.Links = Array.ConvertAll(b.Ik.Links, l => new MmdIkLink { Limit = l.Limit, Lower = l.Lower, Upper = l.Upper });
            }
        }
        Node? Find(string name)
        {
            var key = MmdNames.Norm(name);
            foreach (var n in seq) if (MmdNames.Norm(n.B.Name) == key) return n;
            return null;
        }
        Node Make(string name, Node? parent, V3 pos, int layer)
        {
            notes.Add($"synthesized semi-standard bone {name} (parent {parent?.B.Name ?? "none"})");
            return new Node { B = new MmdBone { Name = name, Pos = pos, Layer = layer }, Parent = parent };
        }
        void Adopt(Node from, Node to) { foreach (var n in seq) if (n.Parent == from && n != to) n.Parent = to; }

        if (Want("全ての親"))
        {
            var root = Make("全ての親", null, V3.Zero, 0);
            foreach (var n in seq) if (n.Parent == null) n.Parent = root;
            seq.Insert(0, root);
        }
        if (Want("グルーブ") && Find("センター") is { } center)
        {
            var g = Make("グルーブ", center, center.B.Pos, center.B.Layer);
            Adopt(center, g);
            seq.Insert(seq.IndexOf(center) + 1, g);
        }
        if (Want("腰") && Find("上半身") is { } up && Find("下半身") is { } lo && up.Parent == lo.Parent)
        {
            var waist = Make("腰", up.Parent, (up.B.Pos + lo.B.Pos) * 0.5, up.B.Layer);
            up.Parent = lo.Parent = waist;
            seq.Insert(Math.Min(seq.IndexOf(up), seq.IndexOf(lo)), waist);
            foreach (var side in new[] { "左", "右" })
            {
                if (have.ContainsKey(MmdNames.Norm($"腰キャンセル{side}")) || Find($"{side}足") is not { } leg || leg.Parent == null) continue;
                var c = Make($"腰キャンセル{side}", leg.Parent, leg.B.Pos, leg.B.Layer);
                c.Append = waist;
                c.B.AppendRatio = -1.0; c.B.AppendRot = true;
                leg.Parent = c;
                seq.Insert(seq.IndexOf(leg), c);
            }
        }
        foreach (var side in new[] { "左", "右" })
            if (Want($"{side}足IK親") && Find($"{side}足ＩＫ") is { } ik)
            {
                var p = Make($"{side}足IK親", ik.Parent, new V3(ik.B.Pos.X, 0, ik.B.Pos.Z), ik.Parent?.B.Layer ?? 0);
                ik.Parent = p;
                seq.Insert(seq.IndexOf(ik), p);
            }
        if (Want("上半身3") && Find("上半身2") is { } u2)
        {
            var neck = Find("首");
            var u3 = Make("上半身3", u2, neck != null && neck.Parent == u2 ? (u2.B.Pos + neck.B.Pos) * 0.5 : u2.B.Pos, u2.B.Layer);
            Adopt(u2, u3);
            seq.Insert(seq.IndexOf(u2) + 1, u3);
        }
        foreach (var side in new[] { "左", "右" })
        {
            string[] fk = { $"{side}足", $"{side}ひざ", $"{side}足首" };
            if (!Array.Exists(fk, f => Want(f + "D"))) continue;
            var src = Array.ConvertAll(fk, Find);
            if (Array.Exists(src, s => s == null) || src[0]!.Parent == null) continue;
            int at = 0;
            foreach (var s in src) at = Math.Max(at, seq.IndexOf(s!) + 1);
            Node? parent = src[0]!.Parent;
            for (int k = 0; k < 3; k++)
            {
                var have2 = Find(fk[k] + "D");
                if (have2 != null) { parent = have2; continue; }
                var d = Make(fk[k] + "D", parent, src[k]!.B.Pos, src[k]!.B.Layer);
                d.Append = src[k];
                d.B.AppendRatio = 1.0; d.B.AppendRot = true;
                seq.Insert(at++, d);
                parent = d;
            }
        }

        var idx = new Dictionary<Node, int>();
        for (int i = 0; i < seq.Count; i++) idx[seq[i]] = i;
        var bones = new MmdBone[seq.Count];
        for (int i = 0; i < seq.Count; i++)
        {
            var n = seq[i];
            var b = n.B;
            b.Index = i;
            b.Parent = n.Parent != null ? idx[n.Parent] : -1;
            b.AppendParent = n.Append != null ? idx[n.Append] : -1;
            if (b.Ik != null)
            {
                b.Ik.Target = idx[n.IkTarget!];
                for (int k = 0; k < n.Links.Length; k++) b.Ik.Links[k].Bone = idx[n.Links[k]];
            }
            bones[i] = b;
        }
        return new MmdSkeleton { Name = sk.Name, Format = sk.Format + $" + {seq.Count - sk.Bones.Length} semi-standard", Bones = bones };
    }
}
