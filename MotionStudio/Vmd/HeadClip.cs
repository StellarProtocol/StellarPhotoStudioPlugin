using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio.Vmd;

/// <summary>
/// A game head clip (or our baked one) parsed from its managed byte copy: bones → curves {binding, channel, key range}.
/// Layout = ClipBlobWriter.cs header (AnimationClipBlob 0x48 · BoneClipBlob 0x1C · AnimationCurve 0xC · KeyFrame 0x10);
/// every BlobArray bounds-checked (BlobUtil.Arr) — a bad blob throws InvalidDataException, never reads outside the array.
/// Values sample with the converter's Hermite (ClipBlobReader.Sample). PURE — the baked mouth parses on a background thread.
/// Bindings: 0 Translation · 1 Quaternion · 2 Euler · 3 Human muscle · 4 Scale.
/// </summary>
internal sealed class HeadClip
{
    private const int BoneSz = 0x1C, CurveSz = 0x0C, KeySz = 0x10;

    public byte[] B = Array.Empty<byte>();
    public uint Flags;
    public float Length;
    public readonly List<HeadBone> Bones = new();
    private readonly Dictionary<string, HeadBone> _byHex = new(StringComparer.Ordinal);

    public HeadBone? Find(string hex) => _byHex.TryGetValue(hex, out var b) ? b : null;

    public double At(HeadCurve cv, double t) => ClipBlobReader.Sample(B, cv.Ks, cv.Kn, t);

    public static HeadClip Parse(byte[] b)
    {
        if (b.Length < 0x48) throw new InvalidDataException("clip: shorter than its header");
        var c = new HeadClip { B = b, Flags = BitConverter.ToUInt32(b, 0x38), Length = BitConverter.ToSingle(b, 0x40) };
        if (!BlobUtil.Arr(b, 0x10, BoneSz, out var bs, out var bn)) throw new InvalidDataException("clip: bones out of bounds");
        for (int i = 0; i < bn; i++)
        {
            int bo = bs + i * BoneSz;
            var hb = new HeadBone { Human = b[bo + 0x10] != 0 };
            Buffer.BlockCopy(b, bo, hb.Hash, 0, 16);
            hb.Hex = Convert.ToHexString(hb.Hash);
            if (!BlobUtil.Arr(b, bo + 0x14, CurveSz, out var cs, out var cn)) throw new InvalidDataException($"clip: bone {i} curves out of bounds");
            for (int k = 0; k < cn; k++)
            {
                int co = cs + k * CurveSz;
                if (!BlobUtil.Arr(b, co + 4, KeySz, out var ks, out var kn)) throw new InvalidDataException($"clip: bone {i} curve {k} keys out of bounds");
                hb.Curves.Add(new HeadCurve { Binding = BitConverter.ToInt16(b, co), Channel = BitConverter.ToInt16(b, co + 2), Ks = ks, Kn = kn });
            }
            c.Bones.Add(hb);
            c._byHex.TryAdd(hb.Hex, hb);   // a duplicate hash: the first entry wins (game clips have none)
        }
        return c;
    }
}

internal sealed class HeadBone
{
    public byte[] Hash = new byte[16];
    public string Hex = "";
    public bool Human;
    public readonly List<HeadCurve> Curves = new();

    public HeadCurve? Curve(short binding, short channel)
    {
        foreach (var cv in Curves) if (cv.Binding == binding && cv.Channel == channel) return cv;
        return null;
    }
}

internal sealed class HeadCurve
{
    public short Binding, Channel;
    public int Ks, Kn;
}
