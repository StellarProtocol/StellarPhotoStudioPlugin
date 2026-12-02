using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// MMD camera track (the VMD camera section, VmdReader.Sections.cs) → a sampler for the Motion Player camera probe
// (MotionStudio.Camera*.cs). Pure C#, no game types; sampling is allocation-free (flat arrays, bisect).
//
// MMD camera semantics (MMD space = LEFT-handed Y-up, like Unity — QuatMath.cs):
//   orientation q = qy(−ry)·qz(−rz)·qx(−rx)  (pitch first, then roll, then yaw). Reference: Saba (benikabocha/saba,
//                   MMDLookAtCamera(const MMDCamera&)): rot = Ry(ry)·Rz_about(−Z)(rz)·Rx(rx) in its RIGHT-handed space
//                   (VMDCameraAnimation flips only interest.z); conjugating by the z flip S gives exactly the q above in
//                   MMD/Unity left-handed space (S·Ry(a)·S = Ry(−a), S·Rx(a)·S = Rx(−a), S·Rz(−a)·S = Rz(−a)). Sign
//                   check: the test file's establishing shot sits high at (0, 102, −152) with rx = −29.5° and must look
//                   DOWN at the stage (Unity +pitch = down); a side shot at x = −51 has ry = −29.5° and must turn
//                   towards +x (Unity +yaw). Before 2026-11-19 the order was qy·qx·qz — identical while roll = 0, only
//                   ~rz·rx apart otherwise (offline `vmd2clip-cs-test --camscan`: same hit rate). `mpcam sign` flips any axis.
//   eye           = target + q·(0, 0, distance)   (distance is normally NEGATIVE: the camera sits behind the target;
//                                                  Saba uses −|distance| — same for every file seen so far)
//   forward       = q·(0, 0, 1)                    (Unity camera forward = transform +Z)
//   fov           = vertical degrees (integer per key, interpolated as a float).
// Interpolation: 24 B per key = 6 curves (x, y, z, rotation, distance, fov) × 4 B stored [x1, x2, y1, y2] (camera layout,
// NOT the bone layout's interleave — the default linear curve reads 20,107,20,107). Repacked here to [x1, y1, x2, y2] so
// Bezier.Y (VmdReader.cs) can be reused. The curve on key k shapes the segment ENDING at k; the three Euler angles share
// the rotation curve and are lerped as angles (MMD does not slerp the camera). Duplicate frames: the later record wins.
// Cuts: in MMD a pair of keys ONE frame apart is a camera CUT (the earlier key holds until the later one, no in-between).
// But BAKED camera files key every frame (e.g. "Radio Happy": 4020 keys over 0..4019), and holding all of those steps the
// camera at 30 fps while we sample every rendered frame. So only a 1-frame segment that LOOKS like a cut is one
// (CutAfter, fixed constants, decided once at build): it is isolated (neither neighbour segment is also 1 frame —
// hand-made files, unchanged), OR its eye jumps > max(5 × median eye step of the other 1-frame segments within ±5
// segments, 0.5 MMD units), OR an Euler angle turns > 20°, OR the fov changes > 8°. Every other 1-frame segment is
// Bezier-blended like any longer one.
internal sealed class VmdCameraTrack
{
    public int Count, Raw, Dupes, Cuts, Blended;   // Cuts = real cuts, Blended = 1-frame segments interpolated
    public bool[] CutAfter = Array.Empty<bool>();   // [k] = the segment k−1 → k is a cut (hold key k−1)
    public int[] F = Array.Empty<int>();
    public float[] Tx = Array.Empty<float>(), Ty = Array.Empty<float>(), Tz = Array.Empty<float>();
    public float[] Rx = Array.Empty<float>(), Ry = Array.Empty<float>(), Rz = Array.Empty<float>();
    public float[] Dist = Array.Empty<float>(), Fov = Array.Empty<float>();
    public bool[] Persp = Array.Empty<bool>();
    public byte[] Ip = Array.Empty<byte>();   // 24 per key, curve c → [k*24 + c*4 + (x1,y1,x2,y2)]

    public int FirstFrame => Count > 0 ? F[0] : 0;
    public int LastFrame => Count > 0 ? F[Count - 1] : 0;

    /// <summary>null when there are no camera keys.</summary>
    public static VmdCameraTrack? From(List<VmdCameraKey> keys)
    {
        if (keys.Count == 0) return null;
        // Stable by frame; a later record on the same frame replaces the earlier one.
        var idx = new int[keys.Count];
        for (int i = 0; i < idx.Length; i++) idx[i] = i;
        Array.Sort(idx, (a, b) => keys[a].Frame != keys[b].Frame ? keys[a].Frame.CompareTo(keys[b].Frame) : a.CompareTo(b));
        var pick = new List<int>(idx.Length);
        foreach (var i in idx)
        {
            if (pick.Count > 0 && keys[pick[^1]].Frame == keys[i].Frame) pick[^1] = i;
            else pick.Add(i);
        }
        int n = pick.Count;
        var t = new VmdCameraTrack
        {
            Count = n, Raw = keys.Count, Dupes = keys.Count - n, F = new int[n],
            Tx = new float[n], Ty = new float[n], Tz = new float[n], Rx = new float[n], Ry = new float[n], Rz = new float[n],
            Dist = new float[n], Fov = new float[n], Persp = new bool[n], Ip = new byte[n * 24],
        };
        for (int k = 0; k < n; k++)
        {
            var c = keys[pick[k]];
            t.F[k] = c.Frame;
            t.Tx[k] = (float)c.Target.X; t.Ty[k] = (float)c.Target.Y; t.Tz[k] = (float)c.Target.Z;
            t.Rx[k] = (float)c.Rotation.X; t.Ry[k] = (float)c.Rotation.Y; t.Rz[k] = (float)c.Rotation.Z;
            t.Dist[k] = c.Distance; t.Fov[k] = c.Fov; t.Persp[k] = c.Perspective;
            var ip = c.Interp;
            if (ip != null && ip.Length >= 24)
                for (int cv = 0; cv < 6; cv++)
                {
                    int o = k * 24 + cv * 4, s = cv * 4;
                    t.Ip[o] = ip[s]; t.Ip[o + 1] = ip[s + 2]; t.Ip[o + 2] = ip[s + 1]; t.Ip[o + 3] = ip[s + 3];
                }
            else
                for (int cv = 0; cv < 6; cv++) { int o = k * 24 + cv * 4; t.Ip[o] = 20; t.Ip[o + 1] = 20; t.Ip[o + 2] = 107; t.Ip[o + 3] = 107; }
        }
        t.ClassifyCuts();
        return t;
    }

    // Cut rule constants (header "Cuts"). Fixed defaults — never learned from the file.
    private const int CutWindow = 5;                                // ±segments searched for neighbouring 1-frame steps
    private const double CutEyeMedianMul = 5.0;                     // eye jump > 5 × neighbours' median step …
    private const double CutEyeMin = 0.5;                           // … and > 0.5 MMD units
    private const double CutTurnRad = 20.0 * Math.PI / 180.0;       // any Euler axis turning more than 20° in one frame
    private const double CutFovDeg = 8.0;                           // fov changing more than 8° in one frame

    // Cold (once per track build): fills CutAfter / Cuts / Blended. Only 1-frame segments can be cuts.
    private void ClassifyCuts()
    {
        int n = Count;
        CutAfter = new bool[n];
        if (n < 2) return;
        var eye = new V3[n];   // MMD-space eye (MpCamWorld before the world mapping, default signs)
        for (int k = 0; k < n; k++)
        {
            var q = Orientation(new V3(Rx[k], Ry[k], Rz[k]), 1, 1, 1);
            eye[k] = new V3(Tx[k], Ty[k], Tz[k]) + q.Rotate(new V3(0, 0, Dist[k]));
        }
        var step = new double[n];   // [k] = eye step of segment k−1 → k
        for (int k = 1; k < n; k++) { var d = eye[k] - eye[k - 1]; step[k] = Math.Sqrt(d.X * d.X + d.Y * d.Y + d.Z * d.Z); }
        var near = new List<double>(2 * CutWindow);
        for (int k = 1; k < n; k++)
        {
            if (!OneFrame(k)) continue;
            bool cut = !OneFrame(k - 1) && !OneFrame(k + 1);   // isolated → a deliberate hand-made cut
            if (!cut)
            {
                near.Clear();
                for (int j = Math.Max(1, k - CutWindow); j <= Math.Min(n - 1, k + CutWindow); j++)
                    if (j != k && OneFrame(j)) near.Add(step[j]);
                double med = 0;
                if (near.Count > 0)
                {
                    near.Sort();
                    int m = near.Count / 2;
                    med = (near.Count & 1) == 1 ? near[m] : (near[m - 1] + near[m]) * 0.5;
                }
                cut = step[k] > Math.Max(CutEyeMedianMul * med, CutEyeMin)
                   || Math.Abs(Rx[k] - Rx[k - 1]) > CutTurnRad || Math.Abs(Ry[k] - Ry[k - 1]) > CutTurnRad
                   || Math.Abs(Rz[k] - Rz[k - 1]) > CutTurnRad || Math.Abs(Fov[k] - Fov[k - 1]) > CutFovDeg;
            }
            CutAfter[k] = cut;
            if (cut) Cuts++; else Blended++;
        }
    }

    // Segment k−1 → k spans exactly one frame; a missing neighbour (k < 1 or k ≥ Count) counts as "not 1".
    private bool OneFrame(int k) => k >= 1 && k < Count && F[k] - F[k - 1] == 1;

    /// <summary>MMD camera values at a (fractional) frame; holds the ends. Allocation-free.</summary>
    public void Sample(double frame, out VmdCamPose p)
    {
        var fr = F;
        int n = Count;
        if (n == 0) { p = default; return; }
        if (frame <= fr[0]) { Key(0, out p); return; }
        if (frame >= fr[n - 1]) { Key(n - 1, out p); return; }
        int lo = 0, hi = n;   // bisect_right: first k with fr[k] > frame
        while (lo < hi) { int mid = (lo + hi) >> 1; if (frame < fr[mid]) hi = mid; else lo = mid + 1; }
        int k = lo, a = k - 1;
        int f0 = fr[a], f1 = fr[k];
        if (CutAfter[k]) { Key(a, out p); return; }   // cut: hold the earlier key until the later one
        double t = (frame - f0) / (f1 - f0);
        int ip = k * 24;
        double ux = Bezier.Y(Ip, ip, t), uy = Bezier.Y(Ip, ip + 4, t), uz = Bezier.Y(Ip, ip + 8, t);
        double ur = Bezier.Y(Ip, ip + 12, t), ud = Bezier.Y(Ip, ip + 16, t), uf = Bezier.Y(Ip, ip + 20, t);
        p.Target = new V3(L(Tx, a, ux), L(Ty, a, uy), L(Tz, a, uz));
        p.Rotation = new V3(L(Rx, a, ur), L(Ry, a, ur), L(Rz, a, ur));
        p.Distance = L(Dist, a, ud);
        p.Fov = L(Fov, a, uf);
        p.Key = a;
    }

    private void Key(int k, out VmdCamPose p)
    {
        p.Target = new V3(Tx[k], Ty[k], Tz[k]);
        p.Rotation = new V3(Rx[k], Ry[k], Rz[k]);
        p.Distance = Dist[k];
        p.Fov = Fov[k];
        p.Key = k;
    }

    private static double L(float[] v, int a, double u) => v[a] + (v[a + 1] - v[a]) * u;

    /// <summary>Camera orientation in MMD space (see the header for the sign convention; sx/sy/sz = ±1 overrides).</summary>
    public static Q4 Orientation(V3 rot, double sx, double sy, double sz)
    {
        var qx = Q4.AxisAngle(new V3(1, 0, 0), sx * rot.X);
        var qy = Q4.AxisAngle(new V3(0, 1, 0), sy * rot.Y);
        var qz = Q4.AxisAngle(new V3(0, 0, 1), sz * rot.Z);
        return qy * qz * qx;   // Saba order (header): pitch, then roll, then yaw
    }
}

internal struct VmdCamPose
{
    public V3 Target, Rotation;   // MMD units / radians as stored
    public double Distance, Fov;
    public int Key;               // the key at or before the sampled frame
}
