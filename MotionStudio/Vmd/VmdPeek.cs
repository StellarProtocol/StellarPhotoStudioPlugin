using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio.Vmd;

// What a motions-folder file IS, by content (Motion Studio redesign 2026-12-01, motion-player-APPROVED.md "MOTION STUDIO").
// One streaming pass over the section COUNTS + frame numbers (no interpolation decode, no per-record allocation):
//   bone section    111 B/record: name hash (distinct-name set for the head-only rule), u32 frame (last frame), and the
//                   FIRST key of 左腕 / 右腕 for the T-pose hint (TposeRule)
//   morph section    23 B/record: count + last frame
//   camera section   61 B/record: count + last frame
// Kind rule (fixed, in this order — the user can override it per file in song.json):
//   camera keys > 0 and no bone keys           → Camera
//   no bone keys and morph keys > 0            → FaceLip
//   bone keys, but EVERY keyed bone is a head / neck / eye / tongue / jaw bone (HeadBones) → FaceLip (lip-sync files
//                                                that also nod the head, e.g. "Motion lip by Cegook")
//   bone keys                                  → Dance
//   nothing playable                           → Bad
// PURE MANAGED (worker thread; unit-tested with synthetic VMD bytes).
internal enum VmdKind { Bad = 0, Dance = 1, FaceLip = 2, Camera = 3, Music = 4 }

internal sealed class VmdPeekInfo
{
    public VmdKind Kind;
    public int BoneKeys, MorphKeys, CameraKeys;
    public int BoneLast, MorphLast, CameraLast;   // highest frame per section (0 when empty)
    public bool HeadOnly;                         // bone keys present and all on HeadBones
    public int DistinctBones;
    public Q4? ArmL, ArmR;                        // first (lowest-frame) key of 左腕 / 右腕 (TposeRule)
    public string Error = "";                     // Bad: why

    /// <summary>The file's length in its own frames for the list (bone, else morph, else camera keys).</summary>
    public int LastFrame => Kind switch
    {
        VmdKind.Camera => CameraLast,
        VmdKind.FaceLip => Math.Max(BoneLast, MorphLast),
        _ => BoneLast,
    };
}

internal static class VmdPeek
{
    private const int BoneRec = 111, MorphRec = 23, CamRec = 61;

    // Head / neck / eye bones (+ tongue / jaw, which only lip files key). Compared after MmdNames.NormRaw (NFKC: full-width
    // digits fold), so 首1 / 首１ both match.
    private static readonly HashSet<string> HeadBones = new(StringComparer.Ordinal)
    {
        "頭", "首", "両目", "左目", "右目", "頭先", "首1", "首2", "頭2", "両目x", "左目x", "右目x", "左目戻", "右目戻",
        "舌1", "舌2", "舌3", "あご", "顎", "下あご", "上あご", "左目先", "右目先",
    };

    private static readonly byte[] LArm = MmdNames.Encode15("左腕"), RArm = MmdNames.Encode15("右腕");

    public static bool IsHeadBone(string name) => HeadBones.Contains(MmdNames.Norm(name));

    public static VmdPeekInfo Scan(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16);
        return Scan(fs);
    }

    /// <summary>Never throws for bad data: an unreadable / non-VMD stream comes back Kind = Bad with Error set.</summary>
    public static VmdPeekInfo Scan(Stream s)
    {
        var r = new VmdPeekInfo();
        try { ScanCore(s, r); }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException or IOException)
        { r.Kind = VmdKind.Bad; r.Error = ex.Message; return r; }
        r.Kind = r.BoneKeys == 0 && r.CameraKeys > 0 ? VmdKind.Camera
               : r.BoneKeys == 0 && r.MorphKeys > 0 ? VmdKind.FaceLip
               : r.BoneKeys > 0 && r.HeadOnly ? VmdKind.FaceLip
               : r.BoneKeys > 0 ? VmdKind.Dance
               : VmdKind.Bad;
        if (r.Kind == VmdKind.Bad && r.Error.Length == 0) r.Error = "no bone, face or camera keys";
        return r;
    }

    private static void ScanCore(Stream s, VmdPeekInfo r)
    {
        var head = new byte[30];
        Exact(s, head, 0, 30);
        int nameLen = Starts(head, "Vocaloid Motion Data 0002") ? 20 : Starts(head, "Vocaloid Motion Data file") ? 10
                    : throw new InvalidDataException("not a VMD file");
        var b = new byte[BoneRec * 512];
        Exact(s, b, 0, nameLen + 4);
        uint bones = BitConverter.ToUInt32(b, nameLen);
        var names = new Dictionary<ulong, byte[]>();
        int fL = int.MaxValue, fR = int.MaxValue;
        for (uint done = 0; done < bones;)
        {
            int n = (int)Math.Min(512, bones - done);
            Exact(s, b, 0, n * BoneRec);
            for (int k = 0; k < n; k++)
            {
                int o = k * BoneRec;
                int len = 0;
                while (len < 15 && b[o + len] != 0) len++;
                ulong h = Fnv(b, o, len);
                if (!names.ContainsKey(h)) { var raw = new byte[len]; Buffer.BlockCopy(b, o, raw, 0, len); names[h] = raw; }
                int frame = (int)BitConverter.ToUInt32(b, o + 15);
                if (frame > r.BoneLast) r.BoneLast = frame;
                if (Eq(b, o, len, LArm)) First(b, o, frame, ref fL, ref r.ArmL);
                else if (Eq(b, o, len, RArm)) First(b, o, frame, ref fR, ref r.ArmR);
            }
            done += (uint)n;
        }
        r.BoneKeys = (int)bones;
        r.DistinctBones = names.Count;
        if (bones > 0)
        {
            bool all = true;
            foreach (var raw in names.Values) if (!HeadBones.Contains(MmdNames.NormRaw(raw))) { all = false; break; }
            r.HeadOnly = all;
        }
        // Trailing sections: each may be absent (old files end early) — absent = 0 keys, never an error.
        if (!Count(s, b, out uint morphs)) return;
        r.MorphKeys = (int)morphs;
        r.MorphLast = Frames(s, b, morphs, MorphRec, 15, out bool okM);
        if (!okM) return;
        if (!Count(s, b, out uint cams)) return;
        r.CameraKeys = (int)cams;
        r.CameraLast = Frames(s, b, cams, CamRec, 0, out _);
    }

    // Highest u32 frame at `at` in `count` records of `size` bytes; a truncated section returns what was read (ok = false).
    private static int Frames(Stream s, byte[] b, uint count, int size, int at, out bool ok)
    {
        int last = 0, per = b.Length / size;
        ok = true;
        for (uint done = 0; done < count;)
        {
            int n = (int)Math.Min((uint)per, count - done);
            int got = ReadUpTo(s, b, n * size);
            int full = got / size;
            for (int k = 0; k < full; k++) last = Math.Max(last, (int)BitConverter.ToUInt32(b, k * size + at));
            if (full < n) { ok = false; break; }
            done += (uint)n;
        }
        return last;
    }

    private static bool Count(Stream s, byte[] b, out uint c)
    {
        c = 0;
        if (ReadUpTo(s, b, 4) < 4) return false;
        c = BitConverter.ToUInt32(b, 0);
        return true;
    }

    private static void First(byte[] b, int o, int frame, ref int best, ref Q4? q)
    {
        if (frame >= best) return;
        best = frame;
        q = new Q4(BitConverter.ToSingle(b, o + 31), BitConverter.ToSingle(b, o + 35), BitConverter.ToSingle(b, o + 39),
                   BitConverter.ToSingle(b, o + 43)).Norm();
    }

    private static bool Eq(byte[] b, int o, int len, byte[] name)
    {
        if (len != name.Length) return false;
        for (int i = 0; i < len; i++) if (b[o + i] != name[i]) return false;
        return true;
    }

    private static ulong Fnv(byte[] b, int o, int len)
    {
        ulong h = 1469598103934665603UL;
        for (int i = 0; i < len; i++) { h ^= b[o + i]; h *= 1099511628211UL; }
        return h ^ (ulong)len;
    }

    private static bool Starts(byte[] d, string s)
    {
        for (int i = 0; i < s.Length; i++) if (d[i] != (byte)s[i]) return false;
        return true;
    }

    private static void Exact(Stream s, byte[] b, int off, int len)
    {
        if (ReadUpTo(s, b, len, off) < len) throw new InvalidDataException("truncated VMD file");
    }

    private static int ReadUpTo(Stream s, byte[] b, int len, int off = 0)
    {
        int total = 0;
        while (total < len)
        {
            int got = s.Read(b, off + total, len - total);
            if (got <= 0) break;
            total += got;
        }
        return total;
    }
}
