using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// AnimationClipBlob.bonesPerfectHashSeedTable — query + build, port of tools\vmd2clip\phash.py (KB ECS-Animation-Rukhanka.md
// "Sampling internals"; GetBoneIndexByHash 0xCCF840, validated 241/241 on as_f_base_idle). uint32 wraparound, Hash128 as
// uint x,y,z,w in memory order:
//   h0 = 0x7AA07CD3 − 0x4B6D40EB·x + 0xD37220E3·y + 0x7AA2C2BD·z − 0x1E943763·w;  e = t[h0 % n]
//   idx = e.x <= 0 ? −1 − e.x : (int)((uint)(((long)h0 · e.y) % e.x) % n)   — valid only if bones[idx].hash == hash.
// An EMPTY table makes every lookup −1 (no fallback search), so it is mandatory.
// Build: n = bones.Length; bucket by h0 % n; multi-member buckets (largest first, ties in first-seen order) search
// (p > 0, k) for distinct free slots; single-member buckets take free slots ascending via e = (−(slot+1), 0); empty
// buckets (0, 0). The BONE ORDER is dictated by the table: bones[slot] = the bone hashed there. Same iteration order as
// the Python dicts, so both produce the identical table.
internal static class PerfectHash
{
    public static uint H0(byte[] h, int off = 0)
    {
        uint x = BitConverter.ToUInt32(h, off), y = BitConverter.ToUInt32(h, off + 4),
             z = BitConverter.ToUInt32(h, off + 8), w = BitConverter.ToUInt32(h, off + 12);
        return unchecked(0x7AA07CD3u - 0x4B6D40EBu * x + 0xD37220E3u * y + 0x7AA2C2BDu * z - 0x1E943763u * w);
    }

    private static int Slot(uint h0, int ex, int ey, int n) => (int)((uint)(((long)h0 * ey) % ex) % (uint)n);

    /// <summary>seed = flattened int2 (x, y); index per the table or −1. Caller must still compare hashes.</summary>
    public static int Query(int[] seed, byte[] h, int off = 0)
    {
        int n = seed.Length / 2;
        if (n == 0) return -1;
        uint h0 = H0(h, off);
        int b = (int)(h0 % (uint)n);
        int ex = seed[2 * b], ey = seed[2 * b + 1];
        return ex <= 0 ? -1 - ex : Slot(h0, ex, ey, n);
    }

    /// <summary>→ (seed table flattened, order) where order[slot] = index into `hashes` (write bones in that order).</summary>
    public static (int[] Seed, int[] Order) Build(IReadOnlyList<byte[]> hashes, int maxK = 4096)
    {
        int n = hashes.Count;
        if (n == 0) return (Array.Empty<int>(), Array.Empty<int>());
        var uniq = new HashSet<string>(StringComparer.Ordinal);
        foreach (var h in hashes) if (!uniq.Add(Convert.ToHexString(h))) throw new ArgumentException("duplicate bone hashes");
        var h0s = new uint[n];
        var buckets = new List<(int Bucket, List<int> Members)>();   // first-seen order (Python dict insertion order)
        var bucketAt = new Dictionary<int, int>();
        for (int i = 0; i < n; i++)
        {
            h0s[i] = H0(hashes[i]);
            int bk = (int)(h0s[i] % (uint)n);
            if (!bucketAt.TryGetValue(bk, out var bi)) { bi = buckets.Count; bucketAt[bk] = bi; buckets.Add((bk, new List<int>())); }
            buckets[bi].Members.Add(i);
        }
        var seed = new int[2 * n];
        var slotOf = new int[n];
        var free = new bool[n];
        for (int i = 0; i < n; i++) free[i] = true;
        int maxP = Math.Max(64, 4 * n);
        var multi = new List<(int Bucket, List<int> Members)>();
        foreach (var b in buckets) if (b.Members.Count > 1) multi.Add(b);
        // stable sort by size, descending (List.Sort is not stable → sort an index-tagged copy)
        var tagged = new List<(int Pos, (int Bucket, List<int> Members) B)>();
        for (int i = 0; i < multi.Count; i++) tagged.Add((i, multi[i]));
        tagged.Sort((a, b) => { int c = b.B.Members.Count.CompareTo(a.B.Members.Count); return c != 0 ? c : a.Pos.CompareTo(b.Pos); });

        var slots = new int[n];
        foreach (var (_, (bucket, members)) in tagged)
        {
            int fp = 0, fk = 0;
            for (int p = 1; p <= maxP && fp == 0; p++)
                for (int k = 1; k <= maxK; k++)
                {
                    bool ok = true;
                    for (int m = 0; m < members.Count && ok; m++)
                    {
                        int s = Slot(h0s[members[m]], p, k, n);
                        if (!free[s]) { ok = false; break; }
                        for (int q = 0; q < m; q++) if (slots[q] == s) { ok = false; break; }
                        slots[m] = s;
                    }
                    if (ok) { fp = p; fk = k; break; }
                }
            if (fp == 0) throw new InvalidOperationException($"perfect hash: no seed for bucket {bucket} ({members.Count} members)");
            seed[2 * bucket] = fp; seed[2 * bucket + 1] = fk;
            for (int m = 0; m < members.Count; m++) { int s = Slot(h0s[members[m]], fp, fk, n); slotOf[members[m]] = s; free[s] = false; }
        }
        var freeSlots = new List<int>();
        for (int s = 0; s < n; s++) if (free[s]) freeSlots.Add(s);
        int fi = 0;
        foreach (var (bucket, members) in buckets)
        {
            if (members.Count != 1) continue;
            int s = freeSlots[fi++];
            seed[2 * bucket] = -(s + 1); seed[2 * bucket + 1] = 0;
            slotOf[members[0]] = s;
            free[s] = false;
        }
        var order = new int[n];
        for (int i = 0; i < n; i++) order[slotOf[i]] = i;
        return (seed, order);
    }

    /// <summary>Bones (hash at bones + i·stride) resolve to themselves → count of failures (0 = OK).</summary>
    public static int Verify(int[] seed, IReadOnlyList<byte[]> boneHashesInBlobOrder)
    {
        int bad = 0;
        for (int i = 0; i < boneHashesInBlobOrder.Count; i++)
        {
            int got = Query(seed, boneHashesInBlobOrder[i]);
            if (got != i) bad++;
        }
        return bad;
    }
}
