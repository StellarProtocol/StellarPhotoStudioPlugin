using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Stellar.PhotoStudio.Vmd;

// VPD = MMD's own pose file ("Vocaloid Pose Data file") — what most downloaded MMD poses ship as (Photo Studio POSE panel,
// "MMD files", approved prototype ps-mmd-pose.html). A text file, Shift-JIS from MMD itself, UTF-8 from some tools:
//
//   Vocaloid Pose Data file
//
//   miku.osm;              // parent file name
//   14;                    // bone count
//
//   Bone0{センター
//     0.000000,0.000000,0.000000;          // translation x,y,z (MMD units, the bone's local offset — as a VMD key)
//     0.000000,0.000000,0.000000,1.000000; // rotation quaternion x,y,z,w (MMD's frame — as a VMD key)
//   }
//   Morph0{まばたき          (optional face blocks — ignored: the pose is body only, Expression is the face)
//     0.5;
//   }
//
// The pose is turned into a ONE-FRAME VMD (every bone keyed at frame 0) and fed to the same converter as a .vmd, so it gets
// the same retarget, IK and finger rules. A VPD carries no show/IK section; MMD keeps leg IK ON when it loads a pose, so
// the VMD gets one record switching the four standard IK chains ON — without it the converter's baked-FK heuristic
// (MmdIkSchedule: ≤ 1 IK key and FK legs keyed on every frame) would turn IK off for a single frame and straighten the legs.
// PURE MANAGED (worker thread; unit-tested).
internal sealed class VpdPose
{
    public string ModelName = "";
    public readonly List<(string Name, V3 Pos, Q4 Rot)> Bones = new();
}

internal static class VpdReader
{
    public const string Magic = "Vocaloid Pose Data file";
    private static readonly string[] StandardIk = { "左足ＩＫ", "右足ＩＫ", "左つま先ＩＫ", "右つま先ＩＫ" };
    private static readonly Regex Block = new(@"(Bone|Morph)\d*\s*\{([^}]*)\}", RegexOptions.CultureInvariant);

    /// <summary>Parses a .vpd file's bytes. Throws <see cref="InvalidDataException"/> for a file that is not a VPD or
    /// holds no bone.</summary>
    public static VpdPose Parse(byte[] data) => ParseText(Decode(data));

    /// <summary>UTF-8 when the file has a BOM or is valid UTF-8 (plain ASCII is both); otherwise Shift-JIS (cp932), what
    /// MMD writes. Japanese Shift-JIS text is practically never valid UTF-8 (its lead bytes 0x81–0x9F would be stray
    /// continuation bytes).</summary>
    public static string Decode(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return Encoding.UTF8.GetString(data, 3, data.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException) { return MmdNames.Decode(data); }
    }

    public static VpdPose ParseText(string text)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var body = new StringBuilder(text.Length);
        bool magic = false;
        foreach (var raw in lines)
        {
            int c = raw.IndexOf("//", StringComparison.Ordinal);
            var line = (c >= 0 ? raw.Substring(0, c) : raw).Trim();
            if (line.Length == 0) continue;
            if (!magic)
            {
                if (!line.TrimStart('﻿').StartsWith(Magic, StringComparison.Ordinal)) throw new InvalidDataException("not a VPD file");
                magic = true;
                continue;
            }
            body.Append(line).Append('\n');
        }
        if (!magic) throw new InvalidDataException("not a VPD file (empty)");
        var all = body.ToString();
        var pose = new VpdPose();
        int first = all.IndexOf(';');
        int brace = all.IndexOf('{');
        if (first >= 0 && (brace < 0 || first < brace)) pose.ModelName = all.Substring(0, first).Trim();
        foreach (Match m in Block.Matches(all))
        {
            if (m.Groups[1].Value != "Bone") continue;   // Morph blocks: the face — not used
            var inner = m.Groups[2].Value;
            int nl = inner.IndexOf('\n');
            if (nl < 0) throw new InvalidDataException("VPD bone block without values");
            var name = inner.Substring(0, nl).Trim();
            var parts = inner.Substring(nl + 1).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (name.Length == 0 || parts.Length < 2) throw new InvalidDataException($"VPD bone block '{name}' is incomplete");
            var t = Floats(parts[0], 3, name);
            var q = Floats(parts[1], 4, name);
            pose.Bones.Add((name, new V3(t[0], t[1], t[2]), new Q4(q[0], q[1], q[2], q[3])));
        }
        if (pose.Bones.Count == 0) throw new InvalidDataException("VPD file has no bone");
        return pose;
    }

    /// <summary>The pose as a one-frame VMD (every bone keyed at frame 0, the standard leg IK chains switched ON) — the
    /// input the VMD converter takes.</summary>
    public static byte[] ToVmd(VpdPose pose)
    {
        var ms = new MemoryStream(64 + pose.Bones.Count * 111 + 128);
        var w = new BinaryWriter(ms);
        w.Write(Fixed(Encoding.ASCII.GetBytes("Vocaloid Motion Data 0002"), 30));
        w.Write(Fixed(MmdNames.Encode(pose.ModelName, 20), 20));
        w.Write((uint)pose.Bones.Count);
        var linear = new byte[64];
        for (int i = 0; i < 64; i++) linear[i] = (byte)(i % 16 < 8 ? 20 : 107);   // MMD's default (linear) curves
        foreach (var (name, p, q) in pose.Bones)
        {
            w.Write(Fixed(MmdNames.Encode15(name), 15));
            w.Write(0u);
            w.Write((float)p.X); w.Write((float)p.Y); w.Write((float)p.Z);
            w.Write((float)q.X); w.Write((float)q.Y); w.Write((float)q.Z); w.Write((float)q.W);
            w.Write(linear);
        }
        w.Write(0u); w.Write(0u); w.Write(0u); w.Write(0u);   // morph, camera, light, self-shadow: none
        w.Write(1u);                                          // show / IK: one record at frame 0
        w.Write(0u);
        w.Write((byte)1);
        w.Write((uint)StandardIk.Length);
        foreach (var ik in StandardIk)
        {
            w.Write(Fixed(MmdNames.Encode(ik, 20), 20));
            w.Write((byte)1);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static double[] Floats(string s, int n, string bone)
    {
        var p = s.Split(',', StringSplitOptions.TrimEntries);
        if (p.Length < n) throw new InvalidDataException($"VPD bone '{bone}': expected {n} numbers, got {p.Length}");
        var r = new double[n];
        for (int i = 0; i < n; i++)
            if (!double.TryParse(p[i], NumberStyles.Float, CultureInfo.InvariantCulture, out r[i]))
                throw new InvalidDataException($"VPD bone '{bone}': '{p[i]}' is not a number");
        return r;
    }

    private static byte[] Fixed(byte[] b, int n)
    {
        var r = new byte[n];
        Buffer.BlockCopy(b, 0, r, 0, Math.Min(n, b.Length));
        return r;
    }
}
