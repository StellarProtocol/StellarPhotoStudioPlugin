using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Motion Studio cloth probe — READ-ONLY raw ECS chunk access (used by `mpcloth colliders`, MotionStudio.ClothColliders.cs).
//
// Why raw: the typed per-entity accessors are unusable here (EntityManager.GetComponentDataRawRO/GetBufferRawRO stripped,
// GetComponentData<T>/GetBuffer<T> not instantiated for the ECSModel types, TryBindTransform hard-crashes). What IS present,
// non-generic, and blittable in the Il2CppInterop wrappers (Unity.Entities.dll, release_3.7) — all called by reflection:
//   • EntityQuery.CompleteDependency() + ToArchetypeChunkArray(AllocatorHandle) → NativeArray<ArchetypeChunk> (m_Buffer/m_Length)
//   • EntityManager.Exists(Entity) / GetChunk(Entity) → ArchetypeChunk{ChunkIndex m_Chunk @0, EntityComponentStore* @8}
//   • ArchetypeChunk.Count / .Archetype (EntityArchetype{Archetype* @0}); ChunkIndex.Buffer (byte*, = Chunk* + 0x40)
//   • TypeManager.GetTypeIndex(Il2CppSystem.Type) → TypeIndex{int Value}
// The engine hands us valid pointers; only the column math is ours, with offsets from dump.cs:
//   Archetype (1114795): Types @0x70 (TypeIndex[]), ChunkCapacity @0xA4, TypesCount @0xA8, Offsets @0xE0 (int[]),
//   SizeOfs @0xE8 (ushort[]), BufferCapacities @0xF0 (int[]), EntityComponentStore* @0x138.
//   Component i of entity k = Buffer + Offsets[col] + k * SizeOfs[col]; column 0 = Entity. BufferHeader (1115214):
//   byte* Pointer @0 (null = elements inline at header + 16), int Length @8, int Capacity @0xC.
// Safety (managed code can't catch an access violation — it kills the game):
//   • every native range is VirtualQuery'd (committed, readable, not guard/no-access) before the first read; counts capped;
//   • the archetype is cross-checked before use: its EntityComponentStore* must equal the chunk's, column 0 must be Entity
//     (size 8), and every column we read must have the exact sizeof of its struct (callers pass it) — any mismatch aborts;
//   • entities are only resolved through Exists() first (GetChunk on a dead/out-of-range entity reads unchecked memory);
//   • queries CompleteDependency() first, so no job writes the chunks while we copy; we run on the main thread, so no
//     structural change can move a chunk mid-read. NOTHING is ever written here — the one raw writer is
//     MotionStudio.CullBounds.cs (`mpcull bounds`), which adds a VirtualQuery writable check per write.
internal sealed partial class MotionStudio
{
    private const int MpMbiSize = 48;
    private const uint MpMemCommit = 0x1000, MpPageReadable = 0x02 | 0x04 | 0x08 | 0x20 | 0x40 | 0x80, MpPageBad = 0x01 | 0x100;

    [StructLayout(LayoutKind.Sequential)]
    private struct MpMbi
    {
        public IntPtr BaseAddress, AllocationBase;
        public uint AllocationProtect, Pad0;
        public UIntPtr RegionSize;
        public uint State, Protect, Type, Pad1;
    }

    [DllImport("kernel32", ExactSpelling = true)]
    private static extern UIntPtr VirtualQuery(IntPtr address, out MpMbi info, UIntPtr length);

    // [addr, addr+len) committed + readable across however many regions it spans (≤ 64). Cold path only.
    private static bool MpReadable(long addr, long len)
    {
        if (addr < 0x10000 || len <= 0 || len > 64L << 20) return false;
        long end = addr + len, cur = addr;
        for (int i = 0; i < 64 && cur < end; i++)
        {
            if (VirtualQuery((IntPtr)cur, out var m, (UIntPtr)MpMbiSize) == UIntPtr.Zero) return false;
            if (m.State != MpMemCommit || (m.Protect & MpPageReadable) == 0 || (m.Protect & MpPageBad) != 0) return false;
            long rEnd = (long)m.BaseAddress + (long)(ulong)m.RegionSize;
            if (rEnd <= cur) return false;
            cur = rEnd;
        }
        return cur >= end;
    }

    // Raw readers — callers VirtualQuery the enclosing range first.
    private static int MpI32(long a) => Marshal.ReadInt32((IntPtr)a);
    private static long MpI64(long a) => Marshal.ReadInt64((IntPtr)a);
    private static float MpF32(long a) => BitConverter.Int32BitsToSingle(Marshal.ReadInt32((IntPtr)a));
    private static N.Vector3 MpV3(long a) => new(MpF32(a), MpF32(a + 4), MpF32(a + 8));
    private static N.Quaternion MpQ(long a) => new(MpF32(a), MpF32(a + 4), MpF32(a + 8), MpF32(a + 12));
    private static long MpEnt(long a) => ((long)MpI32(a + 4) << 32) | (uint)MpI32(a);   // Entity{Index@0, Version@4} → key

    // Unity.Mathematics float4x4 is column-major (c0..c3); read in memory order, its columns are System.Numerics' rows,
    // which is exactly the row-vector form (p' = p * M, translation = c3).
    private static N.Matrix4x4 MpM44(long a) => new(
        MpF32(a), MpF32(a + 4), MpF32(a + 8), MpF32(a + 12), MpF32(a + 16), MpF32(a + 20), MpF32(a + 24), MpF32(a + 28),
        MpF32(a + 32), MpF32(a + 36), MpF32(a + 40), MpF32(a + 44), MpF32(a + 48), MpF32(a + 52), MpF32(a + 56), MpF32(a + 60));

    // Unity TRS (T·R·S, column vectors) in row-vector form; world = local * parentWorld.
    private static N.Matrix4x4 MpTrs(N.Vector3 p, N.Quaternion q, N.Vector3 s) =>
        N.Matrix4x4.CreateScale(s) * N.Matrix4x4.CreateFromQuaternion(N.Quaternion.Normalize(q)) * N.Matrix4x4.CreateTranslation(p);

    private static string MpEntS(long k) => $"{(int)k}:{(int)(k >> 32)}";

    private sealed class MpChunk
    {
        public int Index, Count, Capacity;
        public long Ecs, Arch, Buffer;
        public int[] Types = Array.Empty<int>(), Offsets = Array.Empty<int>();
        public ushort[] SizeOfs = Array.Empty<ushort>();
    }

    // Per-command context: the boxed EntityManager, reflection handles and caches (all dropped after the command).
    private sealed class MpEcs
    {
        public object Em = null!;
        public Type EntT = null!, AcT = null!, CiT = null!;
        public FieldInfo EntIdx = null!, EntVer = null!, AcChunk = null!, AcEcs = null!, CiVal = null!, EaArch = null!;
        public PropertyInfo AcCount = null!, AcArch = null!, CiBuf = null!;
        public MethodInfo Exists = null!, GetChunk = null!, GetTypeIndex = null!;
        public int EntityTi;
        public readonly Dictionary<string, int> Ti = new();
        public readonly Dictionary<int, MpChunk?> Chunks = new();
        public readonly Dictionary<long, (MpChunk c, int i)?> Loc = new();
        public string LastErr = "";
    }

    private const BindingFlags MpAny = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private MpEcs? MpEcsOpen(out string err)
    {
        err = "";
        try
        {
            var world = MpEcsWorld(out var wT);
            if (world == null) { err = "no default World"; return null; }
            var x = new MpEcs { Em = wT!.GetProperty("EntityManager", BindingFlags.Public | BindingFlags.Instance)?.GetValue(world)
                                     ?? throw new MissingMemberException("World", "EntityManager") };
            x.EntT = StellarInterop.FindType("Unity.Entities.Entity") ?? throw new TypeLoadException("Entity");
            x.AcT = StellarInterop.FindType("Unity.Entities.ArchetypeChunk") ?? throw new TypeLoadException("ArchetypeChunk");
            x.CiT = StellarInterop.FindType("Unity.Entities.ChunkIndex") ?? throw new TypeLoadException("ChunkIndex");
            var eaT = StellarInterop.FindType("Unity.Entities.EntityArchetype") ?? throw new TypeLoadException("EntityArchetype");
            x.EntIdx = x.EntT.GetField("Index", MpAny)!; x.EntVer = x.EntT.GetField("Version", MpAny)!;
            x.AcChunk = x.AcT.GetField("m_Chunk", MpAny)!; x.AcEcs = x.AcT.GetField("m_EntityComponentStore", MpAny)!;
            x.CiVal = x.CiT.GetField("Value", MpAny)!; x.EaArch = eaT.GetField("Archetype", MpAny)!;
            x.AcCount = x.AcT.GetProperty("Count", MpAny)!; x.AcArch = x.AcT.GetProperty("Archetype", MpAny)!;
            x.CiBuf = x.CiT.GetProperty("Buffer", MpAny)!;
            if (x.EntIdx == null || x.EntVer == null || x.AcChunk == null || x.AcEcs == null || x.CiVal == null || x.EaArch == null
                || x.AcCount == null || x.AcArch == null || x.CiBuf == null)
                throw new MissingMemberException("Entity/ArchetypeChunk/ChunkIndex/EntityArchetype wrapper member missing");
            var emT = x.Em.GetType();
            x.Exists = emT.GetMethod("Exists", new[] { x.EntT }) ?? throw new MissingMethodException("EntityManager", "Exists");
            x.GetChunk = emT.GetMethod("GetChunk", new[] { x.EntT }) ?? throw new MissingMethodException("EntityManager", "GetChunk");
            var tmT = StellarInterop.FindType("Unity.Entities.TypeManager") ?? throw new TypeLoadException("TypeManager");
            x.GetTypeIndex = ApFindMethod(tmT, "GetTypeIndex", 1, ApStatic, "Type") ?? throw new MissingMethodException("TypeManager", "GetTypeIndex");
            x.EntityTi = MpTi(x, "Unity.Entities.Entity");
            if (x.EntityTi == 0) { err = "TypeIndex(Entity) unresolved"; return null; }
            return x;
        }
        catch (Exception ex) { err = ApMsg(ex); return null; }
    }

    // TypeManager.GetTypeIndex(type).Value (full value incl. flag bits — the archetype stores the same). 0 = unresolved.
    private static int MpTi(MpEcs x, string typeName)
    {
        if (x.Ti.TryGetValue(typeName, out var v)) return v;
        v = 0;
        try
        {
            var t = StellarInterop.FindType(typeName);
            var box = t == null ? null : x.GetTypeIndex.Invoke(null, new object[] { Il2CppType.From(t) });
            if (box?.GetType().GetField("Value", MpAny)?.GetValue(box) is int i) v = i;
        }
        catch { v = 0; }
        x.Ti[typeName] = v;
        return v;
    }

    // ChunkIndex (+ its store) → validated column layout. null = a check failed (reason in x.LastErr).
    private MpChunk? MpChunkOf(MpEcs x, int chunkIdx, long ecs)
    {
        if (x.Chunks.TryGetValue(chunkIdx, out var hit)) return hit;
        MpChunk? c = null;
        try
        {
            var ci = Activator.CreateInstance(x.CiT)!;
            x.CiVal.SetValue(ci, chunkIdx);
            var ac = Activator.CreateInstance(x.AcT)!;
            x.AcChunk.SetValue(ac, ci);
            x.AcEcs.SetValue(ac, (IntPtr)ecs);
            int count = (int)x.AcCount.GetValue(ac)!;
            long arch = (long)(IntPtr)x.EaArch.GetValue(x.AcArch.GetValue(ac)!)!;
            long buf = (long)MpToIntPtr(x.CiBuf.GetValue(ci));
            c = MpChunkRead(x, chunkIdx, ecs, arch, buf, count);
        }
        catch (Exception ex) { x.LastErr = $"chunk {chunkIdx}: {ApMsg(ex)}"; c = null; }
        x.Chunks[chunkIdx] = c;
        return c;
    }

    private static MpChunk? MpChunkRead(MpEcs x, int idx, long ecs, long arch, long buf, int count)
    {
        if ((arch & 7) != 0 || !MpReadable(arch, 0x140)) { x.LastErr = $"chunk {idx}: archetype 0x{arch:X} unreadable"; return null; }
        int cap = MpI32(arch + 0xA4), n = MpI32(arch + 0xA8);
        long archEcs = MpI64(arch + 0x138);
        if (n <= 0 || n > 512 || cap <= 0 || cap > 16384 || count < 0 || count > cap || (ecs != 0 && archEcs != ecs))
        { x.LastErr = $"chunk {idx}: archetype sanity failed (types {n}, cap {cap}, count {count}, store 0x{archEcs:X} vs 0x{ecs:X})"; return null; }
        long types = MpI64(arch + 0x70), offs = MpI64(arch + 0xE0), sizes = MpI64(arch + 0xE8);
        if (!MpReadable(types, n * 4L) || !MpReadable(offs, n * 4L) || !MpReadable(sizes, n * 2L))
        { x.LastErr = $"chunk {idx}: archetype arrays unreadable"; return null; }
        var c = new MpChunk { Index = idx, Count = count, Capacity = cap, Ecs = archEcs, Arch = arch, Buffer = buf,
                              Types = new int[n], Offsets = new int[n], SizeOfs = new ushort[n] };
        Marshal.Copy((IntPtr)types, c.Types, 0, n);
        Marshal.Copy((IntPtr)offs, c.Offsets, 0, n);
        var tmp = new short[n];
        Marshal.Copy((IntPtr)sizes, tmp, 0, n);
        long end = 0;
        for (int i = 0; i < n; i++)
        {
            c.SizeOfs[i] = (ushort)tmp[i];
            if (c.Offsets[i] < 0) { x.LastErr = $"chunk {idx}: negative column offset"; return null; }
            end = Math.Max(end, c.Offsets[i] + (long)cap * c.SizeOfs[i]);
        }
        if (c.Types[0] != x.EntityTi || c.SizeOfs[0] != 8)
        { x.LastErr = $"chunk {idx}: column 0 is not Entity (ti 0x{c.Types[0]:X} size {c.SizeOfs[0]})"; return null; }
        if (end > 1 << 20 || !MpReadable(buf, Math.Max(end, 8)))
        { x.LastErr = $"chunk {idx}: buffer 0x{buf:X}..+{end} unreadable/oversized"; return null; }
        return c;
    }

    // Column index of a type with an exact element size (buffers: elemSize > 0 checks header + whole elements). -1 = none.
    private static int MpCol(MpEcs x, MpChunk c, string typeName, int size, bool buffer = false)
    {
        int ti = MpTi(x, typeName);
        if (ti == 0) return -1;
        for (int i = 0; i < c.Types.Length; i++)
        {
            if (c.Types[i] != ti) continue;
            int s = c.SizeOfs[i];
            bool ok = buffer ? s >= 16 && (s - 16) % size == 0 : s == size;
            if (!ok) { x.LastErr = $"{typeName}: column size {s} != expected {(buffer ? $"16+k*{size}" : size.ToString())}"; return -1; }
            return i;
        }
        return -1;
    }

    private static long MpAddr(MpChunk c, int col, int i) => c.Buffer + c.Offsets[col] + (long)i * c.SizeOfs[col];
    private static long MpEntityAt(MpChunk c, int i) => MpEnt(MpAddr(c, 0, i));

    // DynamicBuffer element range at a BufferHeader. (0, 0) = empty/invalid (capped at 4096 elements).
    private static (long data, int len) MpBufAt(long header, int elem)
    {
        long p = MpI64(header);
        int len = MpI32(header + 8), cap = MpI32(header + 12);
        if (len <= 0 || len > 4096 || cap < len) return (0, 0);
        long data = p != 0 ? p : header + 16;
        return MpReadable(data, (long)len * elem) ? (data, len) : (0, 0);
    }

    // Every chunk the cached single-type query matches (MpEcsQueryFor, ClothDump.cs), after completing its jobs.
    private List<MpChunk> MpQueryChunks(MpEcs x, string typeName)
    {
        var list = new List<MpChunk>();
        var q = MpEcsQueryFor(typeName);
        if (q.Query == null) { x.LastErr = $"{typeName}: query failed ({q.Err})"; return list; }
        var qT = q.Query.GetType();
        try { qT.GetMethod("CompleteDependency", Type.EmptyTypes)?.Invoke(q.Query, null); }
        catch (Exception ex) { x.LastErr = $"CompleteDependency: {ApMsg(ex)}"; }
        var mi = ApFindMethod(qT, "ToArchetypeChunkArray", 1, BindingFlags.Public | BindingFlags.Instance, null);
        if (mi == null) { x.LastErr = "ToArchetypeChunkArray missing"; return list; }
        var ahT = ApElem(mi.GetParameters()[0].ParameterType);
        var ah = Activator.CreateInstance(ahT)!;
        ahT.GetField("Index", MpAny)?.SetValue(ah, (ushort)4);   // Allocator.Persistent — disposed below
        object? arr = null;
        var ids = new List<(int, long)>();
        try
        {
            arr = mi.Invoke(q.Query, new[] { ah });
            long p = arr == null ? 0 : (long)MpToIntPtr(ApGet(arr, "m_Buffer"));
            int n = arr == null ? 0 : ApGet(arr, "m_Length") as int? ?? 0;
            if (n < 0 || n > 4096) x.LastErr = $"{typeName}: {n} chunks (cap 4096)";
            else if (n > 0 && MpReadable(p, n * 16L))
                for (int i = 0; i < n; i++) ids.Add((MpI32(p + i * 16L), MpI64(p + i * 16L + 8)));
            else if (n > 0) x.LastErr = $"{typeName}: chunk array unreadable";
        }
        catch (Exception ex) { x.LastErr = $"{typeName}: ToArchetypeChunkArray {ApMsg(ex)}"; }
        finally { try { arr?.GetType().GetMethod("Dispose", Type.EmptyTypes)?.Invoke(arr, null); } catch { } }
        foreach (var (idx, ecs) in ids)
            if (MpChunkOf(x, idx, ecs) is { } c) list.Add(c);
        return list;
    }

    // CompleteDependency() on a type's query WITHOUT walking its chunks (LocalToWorld/LocalTransform span thousands of
    // chunks; we only read a few entities of them through MpLocate) — so the transform jobs aren't mid-write.
    // x may be null (cull-bounds rewrite outside a pass: the error goes to _mpCullErr).
    private void MpCompleteFor(MpEcs? x, string typeName)
    {
        var q = MpEcsQueryFor(typeName);
        try { q.Query?.GetType().GetMethod("CompleteDependency", Type.EmptyTypes)?.Invoke(q.Query, null); }
        catch (Exception ex)
        {
            var msg = $"CompleteDependency({typeName}): {ApMsg(ex)}";
            if (x != null) x.LastErr = msg; else _mpCullErr = msg;
        }
    }

    // Entity → (chunk, index in chunk), only through Exists(). null = dead / unresolvable.
    private (MpChunk c, int i)? MpLocate(MpEcs x, long key)
    {
        if (x.Loc.TryGetValue(key, out var hit)) return hit;
        (MpChunk, int)? r = null;
        try
        {
            var e = Activator.CreateInstance(x.EntT)!;
            x.EntIdx.SetValue(e, (int)key);
            x.EntVer.SetValue(e, (int)(key >> 32));
            if ((int)key > 0 && x.Exists.Invoke(x.Em, new[] { e }) is true)
            {
                var ac = x.GetChunk.Invoke(x.Em, new[] { e })!;
                int idx = (int)x.CiVal.GetValue(x.AcChunk.GetValue(ac)!)!;
                long ecs = (long)(IntPtr)x.AcEcs.GetValue(ac)!;
                if (MpChunkOf(x, idx, ecs) is { } c)
                    for (int i = 0; i < c.Count; i++)
                        if (MpEntityAt(c, i) == key) { r = (c, i); break; }
            }
        }
        catch (Exception ex) { x.LastErr = $"entity {MpEntS(key)}: {ApMsg(ex)}"; }
        x.Loc[key] = r;
        return r;
    }

    // Value of NativeParallelHashMap<Entity, V> (UnsafeParallelHashMapData at `data`, layout in Engine/MotionStudio.Engine.Rig.cs)
    // for `key` → its address. 0 = not found / unreadable. Walks the copied bucket chains, never raw `next` pointers.
    private static long MpMapFindEntity(long data, long key, int valSz)
    {
        if (data == 0 || (data & 7) != 0 || !MpReadable(data, 0x30)) return 0;
        long vals = MpI64(data), keys = MpI64(data + 8), next = MpI64(data + 0x10), bkts = MpI64(data + 0x18);
        int cap = MpI32(data + 0x20), mask = MpI32(data + 0x24);
        if (cap <= 0 || cap > 1 << 20 || mask < 0 || mask >= 1 << 22 || ((mask + 1) & mask) != 0) return 0;
        if (!MpReadable(keys, cap * 8L) || !MpReadable(vals, (long)cap * valSz) || !MpReadable(next, cap * 4L) || !MpReadable(bkts, (mask + 1) * 4L)) return 0;
        var nxt = new int[cap];
        var bucket = new int[mask + 1];
        Marshal.Copy((IntPtr)next, nxt, 0, cap);
        Marshal.Copy((IntPtr)bkts, bucket, 0, mask + 1);
        int steps = 0;
        foreach (var b in bucket)
            for (int i = b; i >= 0; i = nxt[i])
            {
                if (i >= cap || ++steps > cap) return 0;
                if (MpI64(keys + i * 8L) == key) return vals + (long)i * valSz;
            }
        return 0;
    }
}
