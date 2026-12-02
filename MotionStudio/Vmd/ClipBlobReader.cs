using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio.Vmd;

// The few reads the converter needs from a REAL game clip blob (the idle clip) — ports of gamepose.clip_pose (t = 0, no
// root motion, translation only) + blob.sample_curve, plus a rig-coverage score used to pick the idle clip that belongs
// to this rig (as_f_base_idle vs as_m_base_idle). Every BlobArray is bounds-checked (BlobUtil.Arr).
internal static class ClipBlobReader
{
    private const int BoneSz = 0x1C, CurveSz = 0x0C, KeySz = 0x10;

    /// <summary>Hash128 with z = 0xBAAD, w = 0xF00D — what the root bone samples when root motion is on.</summary>
    public static byte[] RootMotionHash(byte[] h)
    {
        var r = new byte[16];
        Buffer.BlockCopy(h, 0, r, 0, 8);
        BitConverter.TryWriteBytes(new Span<byte>(r, 8, 4), 0xBAADu);
        BitConverter.TryWriteBytes(new Span<byte>(r, 12, 4), 0xF00Du);
        return r;
    }

    /// <summary>Local position of rig bone `bone` at t = 0 if the clip has Translation curves for it (missing channels =
    /// refPose), else null. Matches clip_pose: the LAST clip entry with that hash wins.</summary>
    public static V3? BoneLocalPosAtZero(byte[] clip, GameRig rig, int bone)
    {
        if (!BlobUtil.Arr(clip, 0x10, BoneSz, out var bs, out var bn)) throw new InvalidDataException("clip: bones out of bounds");
        var hash = rig.Bones[bone].Hash;
        V3? result = null;
        for (int i = 0; i < bn; i++)
        {
            int bo = bs + i * BoneSz;
            if (!BlobUtil.HashEq(clip, bo, hash)) continue;
            if (!BlobUtil.Arr(clip, bo + 0x14, CurveSz, out var cs, out var cn)) throw new InvalidDataException("clip: curves out of bounds");
            var p = rig.Bones[bone].Pos;
            double px = p.X, py = p.Y, pz = p.Z;
            bool hasT = false;
            for (int c = 0; c < cn; c++)
            {
                int co = cs + c * CurveSz;
                short binding = BitConverter.ToInt16(clip, co), channel = BitConverter.ToInt16(clip, co + 2);
                if (binding != 0) continue;   // 0 = Translation
                if (!BlobUtil.Arr(clip, co + 4, KeySz, out var ks, out var kn)) throw new InvalidDataException("clip: keys out of bounds");
                double v = Sample(clip, ks, kn, 0.0);
                if (channel == 0) px = v; else if (channel == 1) py = v; else if (channel == 2) pz = v;
                hasT = true;
            }
            if (hasT) result = new V3(px, py, pz);
        }
        return result;
    }

    // Cubic Hermite with Unity-style tangents (dv/dt), holding the ends — blob.sample_curve.
    internal static double Sample(byte[] b, int ks, int kn, double t)
    {
        if (kn == 0) return 0.0;
        double K(int k, int f) => BitConverter.ToSingle(b, ks + k * KeySz + f * 4);
        if (t <= K(0, 3)) return K(0, 0);
        if (t >= K(kn - 1, 3)) return K(kn - 1, 0);
        int lo = 0, hi = kn - 1;
        while (hi - lo > 1) { int mid = (lo + hi) / 2; if (K(mid, 3) <= t) lo = mid; else hi = mid; }
        double v0 = K(lo, 0), out0 = K(lo, 2), t0 = K(lo, 3), v1 = K(hi, 0), in1 = K(hi, 1), t1 = K(hi, 3);
        double dt = t1 - t0, u = (t - t0) / dt, u2 = u * u, u3 = u2 * u;
        return (2 * u3 - 3 * u2 + 1) * v0 + (u3 - 2 * u2 + u) * dt * out0 + (-2 * u3 + 3 * u2) * v1 + (u3 - u2) * dt * in1;
    }

    /// <summary>(clip bones whose hash is a rig bone or the rig root's root-motion variant, total clip bones). A clip made
    /// for this skeleton resolves (nearly) all of its bones; the other body type's clip misses its own hair/cloth bones.</summary>
    public static (int Hit, int Total) RigCoverage(byte[] clip, GameRig rig)
    {
        if (!BlobUtil.Arr(clip, 0x10, BoneSz, out var bs, out var bn)) throw new InvalidDataException("clip: bones out of bounds");
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var b in rig.Bones) set.Add(Convert.ToHexString(b.Hash));
        if (rig.RootIndex >= 0 && rig.RootIndex < rig.Bones.Length) set.Add(Convert.ToHexString(RootMotionHash(rig.Bones[rig.RootIndex].Hash)));
        int hit = 0;
        for (int i = 0; i < bn; i++) if (set.Contains(Convert.ToHexString(clip, bs + i * BoneSz, 16))) hit++;
        return (hit, bn);
    }
}
