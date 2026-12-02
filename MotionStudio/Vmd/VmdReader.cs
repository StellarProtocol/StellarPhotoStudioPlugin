using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio.Vmd;

// VMD (MikuMikuDance motion) reader + MMD bezier key interpolation — port of tools\vmd2clip\vmd.py.
// Bone frames here; the trailing morph / camera / light / self-shadow / show-IK sections in VmdReader.Sections.cs.
//
// Record = 111 bytes: name 15 (Shift-JIS, NUL-padded, may be truncated mid-character), u32 frame, 3f translation,
// 4f quaternion (x,y,z,w), 64-byte interpolation block. The four cubic-bezier curves X, Y, Z (translation axes) and
// R (rotation) are stored interleaved: curve c: x1 = ip[c], y1 = ip[c+4], x2 = ip[c+8], y2 = ip[c+12] (0..127).
// The curve stored on key k shapes the segment that ENDS at key k (MMD convention).
internal sealed class VmdTrack
{
    public byte[] RawName = Array.Empty<byte>();   // cp932 bytes as stored (≤15, NUL-trimmed) — the match key source
    public string Name = "";
    public int[] Frames = Array.Empty<int>();
    public V3[] Pos = Array.Empty<V3>();
    public Q4[] Rot = Array.Empty<Q4>();
    public byte[] Interp = Array.Empty<byte>();     // 16 per key: curve c → [k*16 + c*4 + (x1,y1,x2,y2)]

    /// <summary>(translation, rotation) at a frame, MMD-interpolated; holds the ends. Allocation-free.</summary>
    public void Sample(double frame, out V3 pos, out Q4 rot)
    {
        var fr = Frames;
        int n = fr.Length;
        if (frame <= fr[0]) { pos = Pos[0]; rot = Rot[0]; return; }
        if (frame >= fr[n - 1]) { pos = Pos[n - 1]; rot = Rot[n - 1]; return; }
        int lo = 0, hi = n;   // bisect_right: first k with fr[k] > frame
        while (lo < hi) { int mid = (lo + hi) >> 1; if (frame < fr[mid]) hi = mid; else lo = mid + 1; }
        int k = lo;
        int f0 = fr[k - 1], f1 = fr[k];
        double t = (frame - f0) / (double)(f1 - f0);
        int ip = k * 16;
        V3 p0 = Pos[k - 1], p1 = Pos[k];
        pos = new V3(p0.X + (p1.X - p0.X) * Bezier.Y(Interp, ip + 0, t),
                     p0.Y + (p1.Y - p0.Y) * Bezier.Y(Interp, ip + 4, t),
                     p0.Z + (p1.Z - p0.Z) * Bezier.Y(Interp, ip + 8, t));
        rot = Q4.Slerp(Rot[k - 1], Rot[k], Bezier.Y(Interp, ip + 12, t));
    }
}

internal sealed class VmdMotionData
{
    public string ModelName = "";
    public List<VmdTrack> Tracks = new();   // in first-appearance order (= Python dict insertion order)
    public List<VmdMorphKey> Morphs = new();
    public List<VmdCameraKey> Camera = new();
    public List<VmdLightKey> Light = new();
    public List<VmdShadowKey> Shadow = new();
    public List<VmdIkKey> IkKeys = new();   // show / IK on-off records, in file order
    public List<string> SectionNotes = new();   // which trailing sections were absent / truncated

    public int LastFrame
    {
        get { int m = 0; foreach (var t in Tracks) m = Math.Max(m, t.Frames[^1]); return m; }
    }
}

internal static partial class VmdReader
{
    private const int RecordSize = 111;

    public static VmdMotionData Read(byte[] data)
    {
        if (data.Length < 30 + 10 + 4) throw new InvalidDataException("not a VMD file (too short)");
        int nameLen;
        if (StartsWith(data, "Vocaloid Motion Data 0002")) nameLen = 20;
        else if (StartsWith(data, "Vocaloid Motion Data file")) nameLen = 10;
        else throw new InvalidDataException("not a VMD file");
        int off = 30;
        var motion = new VmdMotionData { ModelName = MmdNames.Decode(CStr(data, off, nameLen)) };
        off += nameLen;
        uint count = BitConverter.ToUInt32(data, off);
        off += 4;
        if (off + (long)count * RecordSize > data.Length)
            throw new InvalidDataException($"truncated VMD bone section ({count} records)");

        // name → (frame → record offset); a later duplicate (same bone, same frame) wins, like the Python dict.
        var byName = new Dictionary<string, (byte[] Raw, SortedDictionary<int, int> Keys)>(StringComparer.Ordinal);
        var order = new List<string>();
        for (uint r = 0; r < count; r++, off += RecordSize)
        {
            var raw = CStr(data, off, 15);
            var key = Convert.ToHexString(raw);
            if (!byName.TryGetValue(key, out var e))
            {
                e = (raw, new SortedDictionary<int, int>());
                byName[key] = e;
                order.Add(key);
            }
            e.Keys[(int)BitConverter.ToUInt32(data, off + 15)] = off;
        }
        foreach (var key in order)
        {
            var (raw, keys) = byName[key];
            int n = keys.Count, k = 0;
            var tr = new VmdTrack
            {
                RawName = raw, Name = MmdNames.Decode(raw), Frames = new int[n], Pos = new V3[n], Rot = new Q4[n],
                Interp = new byte[n * 16],
            };
            foreach (var kv in keys)
            {
                int o = kv.Value;
                tr.Frames[k] = kv.Key;
                tr.Pos[k] = new V3(F(data, o + 19), F(data, o + 23), F(data, o + 27));
                tr.Rot[k] = new Q4(F(data, o + 31), F(data, o + 35), F(data, o + 39), F(data, o + 43)).Norm();
                int ip = o + 47;
                // Row 0 (bytes 0..15) is X/Y/Z/R x1, y1, x2, y2; rows 1..3 repeat it shifted one byte each
                // (byte 16+i = row0[i+1]). MMD 9.x overwrites bytes 2 and 3 of row 0 with physics on/off flags
                // (0,0 or 99,15), so Z x1 / R x1 come from row 1 (bytes 17 / 18) — otherwise every rotation curve's
                // x1 is garbage on files saved by MMD 9.x (Babel_01.vmd: 0 on every key).
                for (int c = 0; c < 4; c++)
                {
                    tr.Interp[k * 16 + c * 4 + 0] = c < 2 ? data[ip + c] : data[ip + 15 + c];
                    tr.Interp[k * 16 + c * 4 + 1] = data[ip + c + 4];
                    tr.Interp[k * 16 + c * 4 + 2] = data[ip + c + 8];
                    tr.Interp[k * 16 + c * 4 + 3] = data[ip + c + 12];
                }
                k++;
            }
            motion.Tracks.Add(tr);
        }
        ReadTrailing(data, off, motion);
        return motion;
    }

    private static double F(byte[] b, int o) => BitConverter.ToSingle(b, o);

    private static bool StartsWith(byte[] d, string s)
    {
        for (int i = 0; i < s.Length; i++) if (d[i] != (byte)s[i]) return false;
        return true;
    }

    private static byte[] CStr(byte[] d, int off, int len)
    {
        int n = 0;
        while (n < len && d[off + n] != 0) n++;
        var r = new byte[n];
        Buffer.BlockCopy(d, off, r, 0, n);
        return r;
    }
}

// MMD interpolation: cubic bezier through (0,0),(x1,y1),(x2,y2),(1,1), handles 0..127. Solve Bx(s) = t for s (monotone
// since 0 ≤ x1,x2 ≤ 1), return By(s). Newton (8 steps) with a bisection fallback only when Newton did not exit early —
// exactly the Python for/else.
internal static class Bezier
{
    public static double Y(byte[] ip, int o, double t)
    {
        byte hx1 = ip[o], hy1 = ip[o + 1], hx2 = ip[o + 2], hy2 = ip[o + 3];
        if ((hx1 == 20 && hy1 == 20 && hx2 == 107 && hy2 == 107) || (hx1 == hy1 && hx2 == hy2)) return t;
        double x1 = hx1 / 127.0, y1 = hy1 / 127.0, x2 = hx2 / 127.0, y2 = hy2 / 127.0;
        double s = t;
        bool early = false;
        for (int i = 0; i < 8; i++)
        {
            double bx = B(x1, x2, s) - t;
            if (Math.Abs(bx) < 1e-6) { early = true; break; }
            double d = D(x1, x2, s);
            if (Math.Abs(d) < 1e-6) { early = true; break; }
            s = Math.Min(1.0, Math.Max(0.0, s - bx / d));
        }
        if (!early)
        {
            double lo = 0.0, hi = 1.0;
            for (int i = 0; i < 30; i++)
            {
                s = (lo + hi) * 0.5;
                if (B(x1, x2, s) < t) lo = s; else hi = s;
            }
        }
        return B(y1, y2, s);
    }

    private static double B(double p1, double p2, double s)
    {
        double u = 1.0 - s;
        return 3.0 * u * u * s * p1 + 3.0 * u * s * s * p2 + s * s * s;
    }

    private static double D(double p1, double p2, double s)
    {
        double u = 1.0 - s;
        return 3.0 * u * u * p1 + 6.0 * u * s * (p2 - p1) + 3.0 * s * s * (1.0 - p2);
    }
}
