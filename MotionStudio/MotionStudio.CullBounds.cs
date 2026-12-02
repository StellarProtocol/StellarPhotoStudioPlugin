using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using UnityEngine;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Motion Studio `mpcull bounds` — enlarge each dancer's CULLING box (why: MotionStudio.Cull.cs header; KB MMD-Camera.md).
// The ONLY raw-ECS writer in the plugin (MotionStudio.EcsRaw.cs is read-only); it reuses that file's validated
// chunk/column access and adds a write guard. Per FULL pass (once at activation / on a dancer change — never periodic: it
// costs ~40 ms; the address cache + 3 s cheap verify are in MotionStudio.CullCache.cs), for every dancer uid:
//   • skinned entities = ECSModelComponent{uid@0} (0x50): SkinnedMeshBounds (AABB 24 B — the box the game copies to the
//     renderers every frame), plus RenderBounds / WorldRenderBounds if that entity has them;
//   • their renderers = DeformedEntity{Value@0} pointing at a skinned entity: RenderBounds + WorldRenderBounds.
// Local boxes keep their centre and grow each extent to ≥ pad (metres, divided by the entity's scale); WorldRenderBounds is
// written as the local box × the entity's own LocalToWorld (abs-matrix extents), the same math Entities Graphics'
// RenderBoundsUpdateSystem uses — so the box is right this frame even if its change filter skips our raw write. Originals
// are saved per (entity, component) on first write and put back on restore (WorldRenderBounds recomputed from them).
// Every write: the column was found with the exact struct size, the address is inside the chunk buffer validated by
// MpChunkRead, and the page is VirtualQuery'd committed + writable; queries CompleteDependency() first (no job writes the
// chunk while we do), main thread (no structural change mid-pass). A bounds box only steers culling — a wrong value can
// make a model draw when off-screen or vanish, never fault.
// ⚠️ Not handled: ChunkWorldRenderBounds (the chunk-level box). Entities Graphics recomputes it when any entity in the chunk
// changes; if the body still vanishes with bounds on, that's the next suspect (`mpcull status <slot>` shows the WRB).
internal sealed partial class MotionStudio
{
    private const int MpCbAabb = 24, MpCbEmc = 0x50, MpCbL2W = 0x40;
    private const uint MpPageWritable = 0x04 | 0x08 | 0x40 | 0x80;

    // (entity key, 0 = SkinnedMeshBounds / 1 = RenderBounds) → original local AABB.
    private readonly Dictionary<(long, int), (N.Vector3 c, N.Vector3 e)> _mpCbOrig = new();
    private int _mpCbWrites;

    private static bool MpWritable(long addr, long len)
    {
        if (!MpReadable(addr, len)) return false;
        return VirtualQuery((IntPtr)addr, out var m, (UIntPtr)MpMbiSize) != UIntPtr.Zero && (m.Protect & MpPageWritable) != 0
               && (long)m.BaseAddress + (long)(ulong)m.RegionSize >= addr + len;
    }

    private static void MpWF32(long a, float v) => Marshal.WriteInt32((IntPtr)a, BitConverter.SingleToInt32Bits(v));

    private static (N.Vector3 c, N.Vector3 e) MpAabbAt(long a) => (MpV3(a), MpV3(a + 12));

    private static bool MpAabbWrite(long a, N.Vector3 c, N.Vector3 e)
    {
        if (MpV3(a) == c && MpV3(a + 12) == e) return false;
        if (!MpWritable(a, MpCbAabb)) return false;
        MpWF32(a, c.X); MpWF32(a + 4, c.Y); MpWF32(a + 8, c.Z);
        MpWF32(a + 12, e.X); MpWF32(a + 16, e.Y); MpWF32(a + 20, e.Z);
        return true;
    }

    // Local AABB × LocalToWorld (row-vector form, MpM44): centre transformed, extents through |M|.
    private static (N.Vector3 c, N.Vector3 e) MpAabbXform(N.Vector3 c, N.Vector3 e, N.Matrix4x4 m) => (N.Vector3.Transform(c, m),
        new N.Vector3(e.X * Math.Abs(m.M11) + e.Y * Math.Abs(m.M21) + e.Z * Math.Abs(m.M31),
                      e.X * Math.Abs(m.M12) + e.Y * Math.Abs(m.M22) + e.Z * Math.Abs(m.M32),
                      e.X * Math.Abs(m.M13) + e.Y * Math.Abs(m.M23) + e.Z * Math.Abs(m.M33)));

    private sealed class MpCbEnt
    {
        public long Key; public MpChunk C = null!; public int I; public uint Uid; public bool Skinned; public int Slot;
        public int Smb = -1, Rb = -1, Wrb = -1, L2W = -1, Emc = -1;
    }

    // Skinned entities of the given uids + every renderer deformed by one of them.
    private List<MpCbEnt> MpCbCollect(MpEcs x, Dictionary<uint, int> uidSlot)
    {
        var list = new List<MpCbEnt>();
        var skinned = new Dictionary<long, (uint uid, int slot)>();
        MpCompleteFor(x, "Unity.Rendering.RenderBounds");
        MpCompleteFor(x, "Unity.Rendering.WorldRenderBounds");
        MpCompleteFor(x, "Unity.Transforms.LocalToWorld");
        foreach (var c in MpQueryChunks(x, "ECSModel.ECSModelComponent"))
        {
            int cm = MpCol(x, c, "ECSModel.ECSModelComponent", MpCbEmc);
            if (cm < 0) continue;
            for (int i = 0; i < c.Count; i++)
            {
                uint uid = (uint)MpI32(MpAddr(c, cm, i));
                if (!uidSlot.TryGetValue(uid, out var slot)) continue;
                var e = MpCbMake(x, c, i, uid, slot, true);
                e.Emc = cm;
                list.Add(e);
                skinned[e.Key] = (uid, slot);
            }
        }
        if (skinned.Count == 0) return list;
        foreach (var c in MpQueryChunks(x, "Unity.Rendering.DeformedEntity"))
        {
            int cd = MpCol(x, c, "Unity.Rendering.DeformedEntity", 8);
            if (cd < 0) continue;
            for (int i = 0; i < c.Count; i++)
                if (skinned.TryGetValue(MpEnt(MpAddr(c, cd, i)), out var o) && !skinned.ContainsKey(MpEntityAt(c, i)))
                    list.Add(MpCbMake(x, c, i, o.uid, o.slot, false));
        }
        return list;
    }

    private static MpCbEnt MpCbMake(MpEcs x, MpChunk c, int i, uint uid, int slot, bool skinned) => new()
    {
        Key = MpEntityAt(c, i), C = c, I = i, Uid = uid, Slot = slot, Skinned = skinned,
        Smb = MpCol(x, c, "ECSModel.SkinnedMeshBounds", MpCbAabb), Rb = MpCol(x, c, "Unity.Rendering.RenderBounds", MpCbAabb),
        Wrb = MpCol(x, c, "Unity.Rendering.WorldRenderBounds", MpCbAabb), L2W = MpCol(x, c, "Unity.Transforms.LocalToWorld", MpCbL2W),
    };

    private Dictionary<uint, int> MpCbUids()
    {
        var d = new Dictionary<uint, int>();
        foreach (var (slot, model) in MpCullModels())
            try { uint u = ApModelOf(model).Uid; if (u != 0) d[u] = slot; } catch { }
        return d;
    }

    // Restore fallback when the cache (MotionStudio.CullCache.cs) is no longer valid: full collect (job sync + chunk
    // scan — cold, once at lever-off / Stop), originals written back wherever the entity still exists.
    private void MpCbRestoreFull()
    {
        var uids = MpCbUids();
        if (uids.Count == 0) return;
        var x = MpEcsOpen(out var err);
        if (x == null) { _mpCullErr = "ECS: " + err; return; }
        MpCbDrop();   // the chunk refs MpCbSlotOf appends are scratch here
        var chunkIdx = new Dictionary<MpChunk, int>();
        foreach (var e in MpCbCollect(x, uids))
            if (MpCbSlotOf(e, chunkIdx, out var s)) MpCbWriteOne(ref s, restore: true);
        if (x.LastErr.Length > 0) _mpCullErr = x.LastErr;
    }
}
