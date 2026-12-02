using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

// Synthetic VMD writer for the Motion Studio tests (layout: Vmd/VmdReader.cs + VmdReader.Sections.cs).
internal sealed class VmdBytes
{
    private readonly List<(string Name, int Frame, Q4 Rot)> _bones = new();
    private readonly List<(string Name, int Frame, float W)> _morphs = new();
    private readonly List<int> _cams = new();
    public bool OmitTrailing;   // old files end after the bone section

    public VmdBytes Bone(string name, int frame, Q4? rot = null) { _bones.Add((name, frame, rot ?? Q4.Identity)); return this; }
    public VmdBytes Morph(string name, int frame, float w) { _morphs.Add((name, frame, w)); return this; }
    public VmdBytes Camera(int frame) { _cams.Add(frame); return this; }

    public byte[] Build()
    {
        var ms = new MemoryStream();
        var w = new BinaryWriter(ms);
        w.Write(Pad(Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002"), 30));
        w.Write(Pad(MmdNames.Encode15("model"), 20));
        w.Write((uint)_bones.Count);
        foreach (var (name, frame, q) in _bones)
        {
            w.Write(Pad(MmdNames.Encode15(name), 15));
            w.Write((uint)frame);
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write((float)q.X); w.Write((float)q.Y); w.Write((float)q.Z); w.Write((float)q.W);
            var ip = new byte[64];
            for (int i = 0; i < 64; i++) ip[i] = (byte)(i % 16 < 8 ? 20 : 107);
            w.Write(ip);
        }
        if (!OmitTrailing)
        {
            w.Write((uint)_morphs.Count);
            foreach (var (name, frame, wt) in _morphs) { w.Write(Pad(MmdNames.Encode15(name), 15)); w.Write((uint)frame); w.Write(wt); }
            w.Write((uint)_cams.Count);
            foreach (var f in _cams)
            {
                w.Write((uint)f); w.Write(-45f);
                for (int i = 0; i < 6; i++) w.Write(0f);
                w.Write(new byte[24]); w.Write((uint)30); w.Write((byte)0);
            }
            w.Write(0u); w.Write(0u); w.Write(0u);   // light, self-shadow, show/IK
        }
        return ms.ToArray();
    }

    public VmdPeekInfo Peek() => VmdPeek.Scan(new MemoryStream(Build()));
    public VmdMotionData Read() => VmdReader.Read(Build());

    private static byte[] Pad(byte[] b, int n) { var r = new byte[n]; Buffer.BlockCopy(b, 0, r, 0, Math.Min(n, b.Length)); return r; }

    /// <summary>Rotation of `deg` about MMD +Z (an arm swing).</summary>
    public static Q4 RotZ(double deg) => Q4.AxisAngle(new V3(0, 0, 1), deg * Math.PI / 180.0);
}
