using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Stellar.PhotoStudio.Vmd;

// OPTIONAL PMX (2.0/2.1) / PMD bone + IK reader — port of tools\vmd2clip\pmx.py, used only when a command names a user
// model (`pmx "<path>"`); the default is the embedded reference skeleton. Vertex/face/material sections are walked only
// to reach the bones. Every read is bounds-checked by BinaryReader-style cursor (EndOfStream → InvalidDataException).
internal static class PmxReader
{
    public static MmdSkeleton Load(byte[] data)
    {
        if (data.Length >= 4 && data[0] == 'P' && data[1] == 'M' && data[2] == 'X' && data[3] == ' ') return ReadPmx(data);
        if (data.Length >= 3 && data[0] == 'P' && data[1] == 'm' && data[2] == 'd') return ReadPmd(data);
        throw new InvalidDataException("not a PMX/PMD file");
    }

    private sealed class Cur
    {
        public readonly byte[] D;
        public int O;
        public Cur(byte[] d) { D = d; }
        private int Take(int n)
        {
            if (n < 0 || O + n > D.Length) throw new InvalidDataException($"model file truncated at 0x{O:X}");
            int at = O; O += n; return at;
        }
        public void Skip(int n) => Take(n);
        public byte U8() => D[Take(1)];
        public ushort U16() => BitConverter.ToUInt16(D, Take(2));
        public int I32() => BitConverter.ToInt32(D, Take(4));
        public uint U32() => BitConverter.ToUInt32(D, Take(4));
        public double F32() => BitConverter.ToSingle(D, Take(4));
        public V3 Vec3() { double x = F32(), y = F32(), z = F32(); return new V3(x, y, z); }
        public int Idx(int sz) => sz switch
        {
            1 => (sbyte)D[Take(1)], 2 => BitConverter.ToInt16(D, Take(2)), 4 => BitConverter.ToInt32(D, Take(4)),
            _ => throw new InvalidDataException("PMX: bad index size " + sz),
        };
        public byte[] Bytes(int n) { int at = Take(n); var r = new byte[n]; Buffer.BlockCopy(D, at, r, 0, n); return r; }
    }

    private static MmdSkeleton ReadPmx(byte[] data)
    {
        var r = new Cur(data);
        r.Skip(4);
        double version = r.F32();
        int nglob = r.U8();
        var g = new byte[Math.Max(8, nglob)];
        for (int i = 0; i < nglob; i++) g[i] = r.U8();
        var enc = g[0] == 0 ? Encoding.Unicode : Encoding.UTF8;
        int addUv = g[1], vsz = g[2], tsz = g[3], msz = g[4], bsz = g[5];
        _ = msz;
        string Text() { int n = r.I32(); return enc.GetString(r.Bytes(n)); }

        string name = Text(); Text(); Text(); Text();
        for (int v = 0, nv = r.I32(); v < nv; v++)   // vertices
        {
            r.Skip(32 + 16 * addUv);
            int wt = r.U8();
            switch (wt)
            {
                case 0: r.Skip(bsz); break;
                case 1: r.Skip(2 * bsz + 4); break;
                case 2: case 4: r.Skip(4 * bsz + 16); break;
                case 3: r.Skip(2 * bsz + 4 + 36); break;
                default: throw new InvalidDataException("PMX: unknown weight type " + wt);
            }
            r.Skip(4);
        }
        r.Skip(checked(r.I32() * vsz));   // face indices
        for (int t = 0, nt = r.I32(); t < nt; t++) Text();   // textures
        for (int m = 0, nm = r.I32(); m < nm; m++)   // materials
        {
            Text(); Text();
            r.Skip(16 + 12 + 4 + 12 + 1 + 16 + 4);
            r.Skip(2 * tsz);
            r.Skip(1);
            int toonShared = r.U8();
            r.Skip(toonShared != 0 ? 1 : tsz);
            Text();
            r.Skip(4);
        }
        var bones = new List<MmdBone>();
        for (int i = 0, nb = r.I32(); i < nb; i++)
        {
            var b = new MmdBone { Index = i, Name = Text() };
            Text();
            b.Pos = r.Vec3();
            b.Parent = r.Idx(bsz);
            b.Layer = r.I32();
            int flags = r.U16();
            if ((flags & 0x0001) != 0) r.Idx(bsz); else r.Vec3();   // tail (unused by the converter)
            if ((flags & 0x0300) != 0)
            {
                b.AppendRot = (flags & 0x0100) != 0;
                b.AppendMove = (flags & 0x0200) != 0;
                b.AppendLocal = (flags & 0x0080) != 0;
                b.AppendParent = r.Idx(bsz);
                b.AppendRatio = r.F32();
            }
            if ((flags & 0x0400) != 0) r.Skip(12);   // fixed axis (twist bones) — VMD keys already respect it
            if ((flags & 0x0800) != 0) r.Skip(24);   // local axis (display only)
            b.AfterPhysics = (flags & 0x1000) != 0;
            if ((flags & 0x2000) != 0) r.Skip(4);    // external parent key
            if ((flags & 0x0020) != 0)
            {
                var ik = new MmdIk { Target = r.Idx(bsz), Loops = r.I32(), LimitAngle = r.F32() };
                var links = new List<MmdIkLink>();
                for (int l = 0, nl = r.I32(); l < nl; l++)
                {
                    var link = new MmdIkLink { Bone = r.Idx(bsz) };
                    if (r.U8() != 0) { link.Limit = true; link.Lower = r.Vec3(); link.Upper = r.Vec3(); }
                    links.Add(link);
                }
                ik.Links = links.ToArray();
                b.Ik = ik;
            }
            bones.Add(b);
        }
        return new MmdSkeleton { Name = name, Format = $"PMX {version:0.0}", Bones = bones.ToArray() };
    }

    private static string Sjis(byte[] raw)
    {
        int n = Array.IndexOf(raw, (byte)0);
        if (n >= 0) Array.Resize(ref raw, n);
        return MmdNames.Decode(raw);
    }

    private static MmdSkeleton ReadPmd(byte[] data)
    {
        var r = new Cur(data);
        r.Skip(3 + 4);
        string name = Sjis(r.Bytes(20)); r.Skip(256);
        r.Skip(checked((int)r.U32() * 38));   // vertices
        r.Skip(checked((int)r.U32() * 2));    // face indices
        r.Skip(checked((int)r.U32() * 70));   // materials
        int nb = r.U16();
        var bones = new MmdBone[nb];
        var raw = new (int Type, int IkParent, int Tail)[nb];
        for (int i = 0; i < nb; i++)
        {
            string bname = Sjis(r.Bytes(20));
            int parent = r.U16(), tail = r.U16(), btype = r.U8(), ikp = r.U16();
            bones[i] = new MmdBone { Index = i, Name = bname, Parent = parent == 0xFFFF ? -1 : parent, Pos = r.Vec3() };
            raw[i] = (btype, ikp, tail);
        }
        for (int i = 0; i < nb; i++)
        {
            var (btype, ikp, tail) = raw[i];
            if (btype == 5 && ikp != 0xFFFF)   // rotation-affected (e.g. eyes): follow bone ikp fully
            { bones[i].AppendRot = true; bones[i].AppendParent = ikp; bones[i].AppendRatio = 1.0; }
            else if (btype == 9 && tail != 0xFFFF)   // twist split: tail field = ratio*100 of the parent's rotation
            { bones[i].AppendRot = true; bones[i].AppendParent = bones[i].Parent; bones[i].AppendRatio = tail / 100.0; }
        }
        for (int k = 0, nik = r.U16(); k < nik; k++)
        {
            int ikBone = r.U16(), target = r.U16(), nchain = r.U8(), loops = r.U16();
            double weight = r.F32();
            var links = new MmdIkLink[nchain];
            for (int c = 0; c < nchain; c++)
            {
                int lb = r.U16();
                links[c] = bones[lb].Name.Contains("ひざ")   // PMD has no limit data; MMD hard-codes knees to X-only
                    ? new MmdIkLink { Bone = lb, Limit = true, Lower = new V3(-Math.PI, 0, 0), Upper = new V3(-(0.5 * (Math.PI / 180.0)), 0, 0) }
                    : new MmdIkLink { Bone = lb };
            }
            bones[ikBone].Ik = new MmdIk { Target = target, Loops = loops, LimitAngle = weight * 4.0, Links = links };
        }
        return new MmdSkeleton { Name = name, Format = "PMD", Bones = bones };
    }
}
