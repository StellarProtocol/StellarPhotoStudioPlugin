using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// The VMD sections after the bone frames — port of tools\vmd2clip\vmd.py `_read_trailing`. Each is u32 count + records,
// and each may be missing: old files simply end after the bone (or morph / camera …) section. A missing or truncated
// section ends the parse with a note (never an exception) — only the bone section is required.
//   morph       23 B: name 15 (cp932), u32 frame, f weight
//   camera      61 B: u32 frame, f distance, 3f target, 3f rotation (rad), 24 B interpolation, u32 fov, u8 perspective(0=on)
//   light       28 B: u32 frame, 3f colour, 3f direction
//   self-shadow  9 B: u32 frame, u8 mode, f distance
//   show / IK   variable: u32 frame, u8 show, u32 ikCount, ikCount × {name 20 (cp932), u8 enabled}
// ⭐ The show/IK section is what the converter needs: a BAKED motion (FK leg bones keyed every frame) is authored with
// 足ＩＫ / つま先ＩＫ switched OFF here, and solving IK anyway pulls the feet toward the unused rest-pose targets
// (stretched legs, floating pose — Babel_01.vmd). The morph / camera / light / shadow data is parsed and kept but unused.
internal struct VmdMorphKey { public byte[] RawName; public int Frame; public float Weight; }

internal struct VmdCameraKey
{
    public int Frame, Fov;
    public float Distance;
    public V3 Target, Rotation;
    public byte[] Interp;   // 24 B as stored
    public bool Perspective;
}

internal struct VmdLightKey { public int Frame; public V3 Color, Direction; }

internal struct VmdShadowKey { public int Frame; public byte Mode; public float Distance; }

internal sealed class VmdIkKey
{
    public int Frame;
    public bool Show;
    public List<(byte[] RawName, bool On)> Iks = new();   // RawName ≤ 20 B, NUL-trimmed
}

internal static partial class VmdReader
{
    private static void ReadTrailing(byte[] d, int off, VmdMotionData m)
    {
        if (!Section(d, ref off, 23, "morph", m, out var n)) return;
        for (int i = 0; i < n; i++, off += 23)
            m.Morphs.Add(new VmdMorphKey { RawName = CStr(d, off, 15), Frame = (int)BitConverter.ToUInt32(d, off + 15), Weight = BitConverter.ToSingle(d, off + 19) });

        if (!Section(d, ref off, 61, "camera", m, out n)) return;
        for (int i = 0; i < n; i++, off += 61)
        {
            var ip = new byte[24];
            Buffer.BlockCopy(d, off + 32, ip, 0, 24);
            m.Camera.Add(new VmdCameraKey
            {
                Frame = (int)BitConverter.ToUInt32(d, off), Distance = BitConverter.ToSingle(d, off + 4),
                Target = new V3(F(d, off + 8), F(d, off + 12), F(d, off + 16)),
                Rotation = new V3(F(d, off + 20), F(d, off + 24), F(d, off + 28)),
                Interp = ip, Fov = (int)BitConverter.ToUInt32(d, off + 56), Perspective = d[off + 60] == 0,
            });
        }

        if (!Section(d, ref off, 28, "light", m, out n)) return;
        for (int i = 0; i < n; i++, off += 28)
            m.Light.Add(new VmdLightKey
            {
                Frame = (int)BitConverter.ToUInt32(d, off),
                Color = new V3(F(d, off + 4), F(d, off + 8), F(d, off + 12)),
                Direction = new V3(F(d, off + 16), F(d, off + 20), F(d, off + 24)),
            });

        if (!Section(d, ref off, 9, "self-shadow", m, out n)) return;
        for (int i = 0; i < n; i++, off += 9)
            m.Shadow.Add(new VmdShadowKey { Frame = (int)BitConverter.ToUInt32(d, off), Mode = d[off + 4], Distance = BitConverter.ToSingle(d, off + 5) });

        // show/IK records are variable-length: bounds-check each one (count first, then its IK list).
        if (!Section(d, ref off, 0, "show/IK", m, out n)) return;
        for (int i = 0; i < n; i++)
        {
            if (off + 9 > d.Length) { m.SectionNotes.Add($"show/IK section truncated at record {i}/{n}"); return; }
            var k = new VmdIkKey { Frame = (int)BitConverter.ToUInt32(d, off), Show = d[off + 4] != 0 };
            uint ic = BitConverter.ToUInt32(d, off + 5);
            off += 9;
            if (off + (long)ic * 21 > d.Length) { m.SectionNotes.Add($"show/IK section truncated at record {i}/{n}"); return; }
            for (int j = 0; j < ic; j++, off += 21) k.Iks.Add((CStr(d, off, 20), d[off + 20] != 0));
            m.IkKeys.Add(k);
        }
        if (off < d.Length) m.SectionNotes.Add($"{d.Length - off} trailing bytes after the show/IK section ignored");
    }

    // Reads a section's u32 count. false = absent (EOF) or truncated (fixed-size records that don't fit) → stop.
    private static bool Section(byte[] d, ref int off, int size, string name, VmdMotionData m, out int count)
    {
        count = 0;
        if (off + 4 > d.Length) { m.SectionNotes.Add(name + " section absent"); return false; }
        uint c = BitConverter.ToUInt32(d, off);
        off += 4;
        if (size > 0 && off + (long)c * size > d.Length) { m.SectionNotes.Add($"{name} section truncated ({c} records)"); return false; }
        count = (int)c;
        return true;
    }
}
