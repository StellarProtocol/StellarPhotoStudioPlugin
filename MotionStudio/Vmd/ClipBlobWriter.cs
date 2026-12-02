using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// ECSModel.AnimationClipBlob writer (raw root bytes, no BlobAssetHeader; position-independent) — port of
// tools\vmd2clip\blob.py write_clip, byte-for-byte the same layout and allocation order. Layout (dump.cs 1422343–1422420):
//   AnimationClipBlob 0x48: Hash128 hash@0, BlobArray<BoneClipBlob> bones@0x10, BlobArray<int2> seed@0x18, curves@0x20,
//     ikCurves@0x28, events@0x30, uint flags@0x38 (bit 0x2 looped · 0x4 loopPoseBlend · 0x8 hasRootMotionCurves —
//     getters at RVA 0xCC2A20/0xCC2AD0/0xCC2B80 `test byte [rcx+38h], imm`), float cycleOffset@0x3C, length@0x40,
//     additiveReferencePoseTime@0x44
//   BoneClipBlob 0x1C: Hash128@0, bool isHumanMuscleClip@0x10, BlobArray<AnimationCurve>@0x14
//   AnimationCurve 0x0C: short bindingType@0, short channelIndex@2, BlobArray<KeyFrame>@4 · KeyFrame 0x10: v, inTan, outTan, time
//   BlobArray = {int offset relative to the OFFSET FIELD itself, int length}; empty = (0, 0). Arrays 16-byte aligned.
// Memory: a curve does NOT hold its keys — it points into the converter's sampled double[] (stride/component), and the
// key + finite-difference tangent are computed while writing, so the only big allocation is the exact-size blob byte[]
// (measured in a dry run first). A 208 s motion is ~20 MB.
internal sealed class ClipCurve
{
    public short Binding, Channel;   // binding 0 Translation, 1 Quaternion
    public double[] Src = Array.Empty<double>();
    public int Stride, Comp;         // value of key k = Src[k * Stride + Comp]
    // Reduced curve (baked mouth, Vmd/MouthBake.cs): Src then holds ONLY the kept values (Src[k]; Stride / Comp unused) and
    // Keep[k] is key k's grid index (ascending, ≥ 1 entry) → time Keep[k] / Fps, with PIECEWISE-LINEAR tangents (inTan = slope from the previous kept key, outTan = slope to the next)
    // — Hermite with those tangents is exactly the straight line between keys. null = one key per grid frame (c.Keys).
    public int[]? Keep;
}

internal sealed class ClipBone
{
    public byte[] Hash = new byte[16];
    public List<ClipCurve> Curves = new();
}

internal sealed class ClipSpec
{
    public byte[] Hash = new byte[16];
    public List<ClipBone> Bones = new();   // already in seed-table order
    public int[] Seed = Array.Empty<int>(); // int2 pairs flattened (x, y)
    public uint Flags;
    public float Length;
    public int Keys;                        // keys per curve (every frame)
    public double Fps = 30.0;
    public bool ZeroTangents;
}

internal static class ClipBlobWriter
{
    private const int Header = 0x48, BoneSz = 0x1C, CurveSz = 0x0C, KeySz = 0x10, Align = 16;
    public const short TTranslation = 0, TQuaternion = 1;

    public static byte[] Write(ClipSpec c)
    {
        int size = Layout(c, null);
        var buf = new byte[size];
        Layout(c, buf);
        return buf;
    }

    // One routine for both passes: buf == null → only measure (returns the final padded size).
    private static int Layout(ClipSpec c, byte[]? buf)
    {
        int len = Header;
        int Alloc(int size) { len += (-len) & (Align - 1); int at = len; len += size; return at; }
        void SetArr(int field, int start, int n)
        {
            if (buf == null) return;
            BitConverter.TryWriteBytes(new Span<byte>(buf, field, 4), n != 0 ? start - field : 0);
            BitConverter.TryWriteBytes(new Span<byte>(buf, field + 4, 4), n);
        }
        if (buf != null) Buffer.BlockCopy(c.Hash, 0, buf, 0, 16);

        // bones (depth-first per bone: curve array, then each curve's keys — blob.py _write_bone_clips)
        if (c.Bones.Count == 0) SetArr(0x10, 0, 0);
        else
        {
            int start = Alloc(c.Bones.Count * BoneSz);
            SetArr(0x10, start, c.Bones.Count);
            for (int b = 0; b < c.Bones.Count; b++)
            {
                var bc = c.Bones[b];
                int bo = start + b * BoneSz;
                if (buf != null) { Buffer.BlockCopy(bc.Hash, 0, buf, bo, 16); buf[bo + 0x10] = 0; }
                if (bc.Curves.Count == 0) { SetArr(bo + 0x14, 0, 0); continue; }
                int cs = Alloc(bc.Curves.Count * CurveSz);
                SetArr(bo + 0x14, cs, bc.Curves.Count);
                for (int k = 0; k < bc.Curves.Count; k++)
                {
                    var cv = bc.Curves[k];
                    int cb = cs + k * CurveSz;
                    if (buf != null)
                    {
                        BitConverter.TryWriteBytes(new Span<byte>(buf, cb, 2), cv.Binding);
                        BitConverter.TryWriteBytes(new Span<byte>(buf, cb + 2, 2), cv.Channel);
                    }
                    int nk = cv.Keep?.Length ?? c.Keys;
                    if (nk == 0) { SetArr(cb + 4, 0, 0); continue; }
                    int ks = Alloc(nk * KeySz);
                    SetArr(cb + 4, ks, nk);
                    if (buf != null) { if (cv.Keep != null) WriteKeptKeys(buf, ks, cv, c); else WriteKeys(buf, ks, cv, c); }
                }
            }
        }
        if (c.Seed.Length == 0) SetArr(0x18, 0, 0);
        else
        {
            int n = c.Seed.Length / 2;
            int s = Alloc(8 * n);
            SetArr(0x18, s, n);
            if (buf != null) Buffer.BlockCopy(c.Seed, 0, buf, s, 8 * n);
        }
        SetArr(0x20, 0, 0);   // clip-level curves, ikCurves, events: none
        SetArr(0x28, 0, 0);
        SetArr(0x30, 0, 0);
        if (buf != null)
        {
            BitConverter.TryWriteBytes(new Span<byte>(buf, 0x38, 4), c.Flags);
            BitConverter.TryWriteBytes(new Span<byte>(buf, 0x3C, 4), 0f);
            BitConverter.TryWriteBytes(new Span<byte>(buf, 0x40, 4), c.Length);
            BitConverter.TryWriteBytes(new Span<byte>(buf, 0x44, 4), 0f);
        }
        len += (-len) & (Align - 1);
        return len;
    }

    // Key k: (v, tan, tan, time), tan = central finite difference dv/dt (one-sided at the ends; convert.py `tangents`).
    private static void WriteKeys(byte[] buf, int at, ClipCurve cv, ClipSpec c)
    {
        int n = c.Keys;
        var src = cv.Src;
        for (int k = 0; k < n; k++)
        {
            double v = src[k * cv.Stride + cv.Comp];
            double tan = 0.0;
            if (!c.ZeroTangents && n >= 2)
            {
                int a = Math.Max(0, k - 1), b = Math.Min(n - 1, k + 1);
                tan = (src[b * cv.Stride + cv.Comp] - src[a * cv.Stride + cv.Comp]) / (b / c.Fps - a / c.Fps);
            }
            int o = at + k * KeySz;
            BitConverter.TryWriteBytes(new Span<byte>(buf, o, 4), (float)v);
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 4, 4), (float)tan);
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 8, 4), (float)tan);
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 12, 4), (float)(k / c.Fps));
        }
    }

    // Reduced curve: keys at the kept grid indices, linear tangents (ClipCurve.Keep). A single key has zero tangents.
    private static void WriteKeptKeys(byte[] buf, int at, ClipCurve cv, ClipSpec c)
    {
        var keep = cv.Keep!;
        var src = cv.Src;
        double V(int k) => src[k];
        double Slope(int a, int b) => (V(b) - V(a)) / ((keep[b] - keep[a]) / c.Fps);
        int n = keep.Length;
        for (int k = 0; k < n; k++)
        {
            double tin = k > 0 ? Slope(k - 1, k) : n > 1 ? Slope(0, 1) : 0.0;
            double tout = k < n - 1 ? Slope(k, k + 1) : tin;
            int o = at + k * KeySz;
            BitConverter.TryWriteBytes(new Span<byte>(buf, o, 4), (float)V(k));
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 4, 4), (float)tin);
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 8, 4), (float)tout);
            BitConverter.TryWriteBytes(new Span<byte>(buf, o + 12, 4), (float)(keep[k] / c.Fps));
        }
    }
}

// Bounded reads of raw blob bytes, shared by the rig parser and the clip reader.
internal static class BlobUtil
{
    /// <summary>BlobArray at `field` → [start, start + count·elem) inside b; false = out of bounds.</summary>
    public static bool Arr(byte[] b, int field, int elem, out int start, out int count)
    {
        start = 0; count = 0;
        if (field < 0 || field + 8 > b.Length) return false;
        int off = BitConverter.ToInt32(b, field);
        count = BitConverter.ToInt32(b, field + 4);
        if (count < 0) return false;
        if (count == 0) return true;
        long s = (long)field + off, e = s + (long)count * elem;
        if (s < 0 || e > b.Length) return false;
        start = (int)s;
        return true;
    }

    public static V3 V3At(byte[] b, int o) =>
        new(BitConverter.ToSingle(b, o), BitConverter.ToSingle(b, o + 4), BitConverter.ToSingle(b, o + 8));

    public static Q4 Q4At(byte[] b, int o) =>
        new(BitConverter.ToSingle(b, o), BitConverter.ToSingle(b, o + 4), BitConverter.ToSingle(b, o + 8), BitConverter.ToSingle(b, o + 12));

    public static bool HashEq(byte[] b, int off, byte[] h)
    {
        for (int i = 0; i < 16; i++) if (b[off + i] != h[i]) return false;
        return true;
    }
}
