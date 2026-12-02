using System;
using System.Collections.Generic;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// `mpmouth rig` / `mpmouth clips` (probe header: Engine.MouthProbe.cs). Clip blobs are parsed from the header-gated managed
// copy (ApClipBytes) with bounds-checked BlobArrays only; layout = Engine.ClipBlob.cs header (AnimationClipBlob 0x48,
// BoneClipBlob 0x1C, AnimationCurve 0xC {short binding 0 T · 1 Q · 2 Euler · 3 Muscle · 4 Scale, short channel, keys},
// KeyFrame 0x10). Values are sampled with the converter's Hermite (ClipBlobReader.Sample): a vowel's pose = its value at
// the clip END (time clamps to the last key), the def base = t 0.
internal sealed partial class MotionStudio
{
    private static readonly string[] MmVowels = { "m_open_03", "m_open_04", "m_open_05", "m_open_06", "m_open_07", "m_open_08", "m_ha_02" };
    private const double MmDiffEps = 1e-4;

    private sealed class MmCurve { public short Binding, Channel; public int Ks, Kn; }

    private sealed class MmBone
    {
        public byte[] Hash = new byte[16];
        public string Hex = "";
        public bool Human;
        public readonly List<MmCurve> Curves = new();
    }

    private sealed class MmClipData
    {
        public string Name = "", Short = "";
        public byte[] B = Array.Empty<byte>();
        public uint Flags;
        public float Cycle, Length, AddRef;
        public int Seed, ClipCurves, Ik, Events;
        public readonly List<MmBone> Bones = new();
        public MmBone? Find(string hex) { foreach (var b in Bones) if (b.Hex == hex) return b; return null; }
    }

    private GameRig? _mmRig;
    private uint _mmRigUid;
    private Dictionary<string, RigBone>? _mmRigByHex;

    // ── rig ───────────────────────────────────────────────────────────────────────────────────────────────────────
    private GameRig? MmRigFor(uint uid, IReadOnlyList<string>? extraNames = null)
    {
        if (uid == 0) return null;
        if (_mmRig != null && _mmRigUid == uid && extraNames == null) return _mmRig;
        var b = ApRigBlobCopyUid(uid);
        if (b == null) { MmLine($"rig: no RigDefinitionBlob for uid {uid} (step-by-step reasons are logged with Stellar diagnostics on)"); return null; }
        var names = new Dictionary<string, string>(ApKnownHashes(), StringComparer.Ordinal);
        var hb = new byte[16];
        if (extraNames != null)
            foreach (var n in extraNames)
                try { if (ApBoneHash(n) is { } h && ApHashBytes(h, hb)) names[ApHex(hb, 0, 16)] = n; }
                catch (Exception ex) { MmLine($"rig: hash of '{n}' failed {ApMsg(ex)}"); }
        var rig = GameRig.FromBlob(b, names);
        _mmRig = rig;
        _mmRigUid = uid;
        _mmRigByHex = new Dictionary<string, RigBone>(StringComparer.Ordinal);
        foreach (var rb in rig.Bones) _mmRigByHex[MmHex(rb.Hash)] = rb;
        return rig;
    }

    private void MmRigCmd(int slot, List<string> extra)
    {
        var t = MmResolve(slot);
        if (t == null) return;
        if (t.HeadUid == 0) { MmLine("rig: head uid not found (run `mpmouth uid`)"); return; }
        var rig = MmRigFor(t.HeadUid, extra);
        if (rig == null) return;
        int named = 0;
        foreach (var rb in rig.Bones) if (rb.Name != null) named++;
        var root = rig.RootIndex >= 0 && rig.RootIndex < rig.Bones.Length ? rig.Bones[rig.RootIndex] : null;
        MmLine($"rig {t.Who} head uid={t.HeadUid}: {rig.Bones.Length} bones, root {rig.RootIndex} ({root?.Name ?? "?"}), rigHash {ApHex(rig.RigHash, 0, 16)}, {named} named");
        foreach (var rb in rig.Bones)
            MmLine($"  [{rb.Index}] {MmHex(rb.Hash)} parent={rb.Parent} {rb.Name ?? "-"} pos={MmV(rb.Pos)} rot={MmQ(rb.Rot)} scale={MmV(rb.Scale)}");
    }

    private string MmBoneName(string hex)
    {
        if (_mmRigByHex != null && _mmRigByHex.TryGetValue(hex, out var rb)) return $"rig[{rb.Index}]{(rb.Name != null ? " " + rb.Name : "")}";
        return ApKnownHashes().TryGetValue(hex, out var n) ? $"NOT-in-rig {n}" : "NOT-in-rig";
    }

    // ── parse ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private MmClipData? MmParse(string full, string shortName)
    {
        var b = ApClipBytes(full, force: false);
        if (b == null) { MmLine($"clip {shortName}: not held / header gate failed"); return null; }
        var c = new MmClipData
        {
            Name = full, Short = shortName, B = b, Flags = BitConverter.ToUInt32(b, 0x38), Cycle = BitConverter.ToSingle(b, 0x3C),
            Length = BitConverter.ToSingle(b, 0x40), AddRef = BitConverter.ToSingle(b, 0x44),
            Seed = BitConverter.ToInt32(b, 0x18 + 4), ClipCurves = BitConverter.ToInt32(b, 0x20 + 4),
            Ik = BitConverter.ToInt32(b, 0x28 + 4), Events = BitConverter.ToInt32(b, 0x30 + 4),
        };
        if (!ApBArr(b, 0x10, 0x1C, out var bs, out var bn)) { MmLine($"clip {shortName}: bones array out of bounds"); return null; }
        for (int i = 0; i < bn; i++)
        {
            int bo = bs + i * 0x1C;
            var mb = new MmBone { Human = b[bo + 0x10] != 0 };
            Buffer.BlockCopy(b, bo, mb.Hash, 0, 16);
            mb.Hex = MmHex(mb.Hash);
            if (!ApBArr(b, bo + 0x14, 0xC, out var cs, out var cn)) { MmLine($"clip {shortName}: bone {i} curves out of bounds"); return null; }
            for (int k = 0; k < cn; k++)
            {
                int co = cs + k * 0xC;
                if (!ApBArr(b, co + 4, 0x10, out var ks, out var kn)) { MmLine($"clip {shortName}: bone {i} curve {k} keys out of bounds"); return null; }
                mb.Curves.Add(new MmCurve { Binding = BitConverter.ToInt16(b, co), Channel = BitConverter.ToInt16(b, co + 2), Ks = ks, Kn = kn });
            }
            c.Bones.Add(mb);
        }
        return c;
    }

    private static double MmAt(MmClipData c, MmCurve cv, double t) => ClipBlobReader.Sample(c.B, cv.Ks, cv.Kn, t);

    private static MmCurve? MmCurveOf(MmBone? b, short binding, short channel)
    {
        if (b == null) return null;
        foreach (var cv in b.Curves) if (cv.Binding == binding && cv.Channel == channel) return cv;
        return null;
    }

    private static string MmBind(short b) => b switch { 0 => "T", 1 => "Q", 2 => "E", 3 => "M", 4 => "S", _ => "B" + b };

    // ── clips ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MmClipsCmd(int slot)
    {
        var t = MmResolve(slot);
        if (t == null) return;
        if (t.MouthPrefix.Length == 0) { MmLine("clips: no clip prefix"); return; }
        var names = new List<string> { t.DefName };
        if (t.MouthPrefix + "def" != t.DefName) names.Add(t.MouthPrefix + "def");   // the mouth region's own def, if its prefix differs
        foreach (var v in MmVowels) names.Add(t.MouthPrefix + v);
        MmNeed(names, "clips", () => MmClipsReport(t, names));
    }

    private void MmClipsReport(MmTarget t, List<string> names)
    {
        var rig = MmRigFor(t.HeadUid);
        MmLine($"clips {t.Who}: head uid={t.HeadUid}, rig {(rig == null ? "n/a" : rig.Bones.Length + " bones")}, mouth prefix {t.MouthPrefix}");
        var vowels = new List<MmClipData>();
        foreach (var full in names)
        {
            string sh = full.StartsWith(t.MouthPrefix, StringComparison.Ordinal) ? full.Substring(t.MouthPrefix.Length) : full;
            if (!_apClips.ContainsKey(full)) { MmLine($"clip {sh}: not held"); continue; }
            var c = MmParse(full, sh);
            if (c == null) continue;
            if (!sh.EndsWith("def", StringComparison.Ordinal)) vowels.Add(c);
            int inRig = 0, animated = 0;
            foreach (var mb in c.Bones)
            {
                if (_mmRigByHex?.ContainsKey(mb.Hex) == true) inRig++;
                foreach (var cv in mb.Curves) if (Math.Abs(MmAt(c, cv, 0) - MmAt(c, cv, c.Length)) > MmDiffEps) animated++;
            }
            MmLine($"clip {sh}: flags=0x{c.Flags:X} (looped={(c.Flags & 2) != 0} rootMotion={(c.Flags & 8) != 0}) length={MmF(c.Length)} " +
                   $"additiveReferencePoseTime={MmF(c.AddRef)} cycleOffset={MmF(c.Cycle)} bones={c.Bones.Count} ({inRig} in head rig) " +
                   $"seed={c.Seed} clipCurves={c.ClipCurves} ik={c.Ik} events={c.Events} curvesMovingStart→End={animated} bytes={c.B.Length}");
            var sb = new StringBuilder();
            foreach (var mb in c.Bones)
            {
                sb.Clear();
                foreach (var cv in mb.Curves) sb.Append(' ').Append(MmBind(cv.Binding)).Append(cv.Channel).Append(':').Append(cv.Kn);
                MmLine($"  {mb.Hex} {MmBoneName(mb.Hex)} human={(mb.Human ? 1 : 0)} curves(binding+channel:keys):{sb}");
            }
        }
        MmUnionReport(vowels);
    }

    // Union of the bones the vowel clips key + per (binding, channel) whether the END pose differs between vowels.
    private void MmUnionReport(List<MmClipData> vowels)
    {
        if (vowels.Count == 0) { MmLine("union: no vowel clip parsed"); return; }
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in vowels) foreach (var b in c.Bones) if (seen.Add(b.Hex)) order.Add(b.Hex);
        int varying = 0;
        var sb = new StringBuilder();
        MmLine($"union of {vowels.Count} vowel clips: {order.Count} bones (per curve: VARIES = end value differs by > {MmDiffEps} between the clips that key it; n/N = keyed by n of N clips)");
        foreach (var hex in order)
        {
            sb.Clear();
            var keys = new SortedSet<int>();
            int has = 0;
            foreach (var c in vowels)
                if (c.Find(hex) is { } b) { has++; foreach (var cv in b.Curves) keys.Add(cv.Binding * 16 + cv.Channel); }
            bool any = false;
            foreach (var k in keys)
            {
                short bind = (short)(k / 16), ch = (short)(k % 16);
                double lo = double.MaxValue, hi = double.MinValue;
                int n = 0;
                foreach (var c in vowels)
                {
                    var cv = MmCurveOf(c.Find(hex), bind, ch);
                    if (cv == null) continue;
                    double v = MmAt(c, cv, c.Length);
                    lo = Math.Min(lo, v); hi = Math.Max(hi, v); n++;
                }
                bool vary = hi - lo > MmDiffEps;
                any |= vary;
                sb.Append(' ').Append(MmBind(bind)).Append(ch).Append(vary ? "=VARIES[" : "=const[").Append(MmF(lo));
                if (vary) sb.Append("..").Append(MmF(hi));
                sb.Append(']').Append(n).Append('/').Append(vowels.Count);
            }
            if (any) varying++;
            MmLine($"  {hex} {MmBoneName(hex)} in {has}/{vowels.Count} clips {(any ? "MATTERS" : "same in all")}:{sb}");
        }
        MmLine($"union: {varying}/{order.Count} bones differ between vowels (only these need baking)");
    }
}
