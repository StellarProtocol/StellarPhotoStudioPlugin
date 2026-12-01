using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Motion Studio `mpcull bounds` — the CACHED bounds lever (why the boxes are enlarged: MotionStudio.Cull.cs header;
// the box math + collect: MotionStudio.CullBounds.cs). In-game 2026-11-19 (9 dancers, camera on, frozen): the old
// 2 Hz full pass cost avg 40.7 ms / max 72.7 ms per pass ([Hitch] 60–140 ms frames, stellar.experiment 45–128 ms) — a
// forced job sync (CompleteDependency on RenderBounds/WorldRenderBounds/LocalToWorld waits for the frame's transform +
// render jobs) plus ToArchetypeChunkArray over every ECSModelComponent/DeformedEntity chunk plus per-chunk reflection.
// So the expensive pass now runs ONCE: at activation, when a dancer joins/changes (signature in MotionStudio.CullLevers.cs),
// on `bounds pad` / lever on, and as a fallback when the cache is invalid (≥ MpCbFullMinGap apart, logged). It caches per
// render entity the absolute addresses of its Entity slot + SkinnedMeshBounds / RenderBounds / WorldRenderBounds /
// LocalToWorld / ECSModelComponent cells, and per chunk the Chunk* (= ChunkIndex.Buffer − 0x40), its validated byte span
// and Chunk.SequenceNumber (@0x18, dump.cs 1115394 — a fresh number per chunk allocation, so a freed + reused chunk shows).
// Every MpCbVerifyEvery the cheap check (no reflection, no job sync, no allocation):
//   world IsCreated (bound) → each chunk VirtualQuery'd readable (one or two syscalls per chunk — a freed megachunk can be
//   decommitted, and managed code can't survive the AV) + same SequenceNumber → each entity still in its slot (column 0
//   == Index|Version) + skinned: ECSModelComponent.uid unchanged + EntityManager.Exists (bound delegate; catches a destroyed
//   entity whose stale copy still sits past the chunk's live count) → read SkinnedMeshBounds / RenderBounds extents.
// Only if the game shrank a box: complete the jobs of the four types we touch and rewrite those entities (rare). Any
// validation failure drops the cache → full pass (throttled). WorldRenderBounds isn't checked: the game only recomputes it
// from RenderBounds, so the RenderBounds check covers it.
internal sealed partial class MotionStudio
{
    private const float MpCbVerifyEvery = 3f, MpCbFullMinGap = 5f;

    private struct MpCbSlot
    {
        public long Key;                                  // Entity (Index | Version << 32)
        public int Chunk;                                 // into _mpCbChunks
        public long AEnt, ASmb, ARb, AWrb, AL2W, AEmc;    // absolute addresses, 0 = component absent
        public uint Uid;
        public bool Skinned;
        public float Scale;
        public N.Vector3 SmbE, RbE;                       // the extents we wrote (verify: the game must not have shrunk them)
    }

    private struct MpCbChunkRef { public long Ptr, Len; public ulong Seq; }

    private MpCbSlot[] _mpCbSlots = new MpCbSlot[64];
    private MpCbChunkRef[] _mpCbChunks = new MpCbChunkRef[16];
    private int _mpCbSlotN, _mpCbChunkN;
    private bool _mpCbCached;                             // slots/chunks describe the current dancers
    private IntPtr _mpCbBoundWorld;
    private Func<bool>? _mpCbWorldAlive;                  // World.IsCreated on the World the delegates were bound against
    private Func<long, bool>? _mpCbExists;                // EntityManager.Exists(Entity{key}) of that World
    private float _mpCbNextVerify;

    // cost counters (`mpcull status`)
    private int _mpCbFullN, _mpCbVerifyN, _mpCbRewrites, _mpCbInvalidN;
    private double _mpCbFullUsLast, _mpCbFullUsMax, _mpCbVerUsSum, _mpCbVerUsMax, _mpCbRewriteUsMax;
    private long _mpCbVerAllocMax;
    private string _mpCbInvalidWhy = "", _mpCbFullWhy = "";

    private void MpCbDrop() { _mpCbCached = false; _mpCbSlotN = 0; _mpCbChunkN = 0; }

    // The expensive pass: collect (job sync + chunk scan), enlarge every box, cache the addresses.
    private void MpCbFull(string why)
    {
        long t0 = Stopwatch.GetTimestamp();
        MpCbDrop();
        _mpCbFullWhy = why;
        var uids = MpCbUids();
        if (uids.Count == 0) _mpCbCached = true;   // nobody resolved yet: the dancer signature triggers the next pass
        else if (MpEcsOpen(out var err) is not { } x) _mpCullErr = "ECS: " + err;
        else
        {
            var chunkIdx = new Dictionary<MpChunk, int>();
            foreach (var e in MpCbCollect(x, uids))
            {
                if (!MpCbSlotOf(e, chunkIdx, out var s)) continue;
                MpCbWriteOne(ref s, restore: false);
                if (_mpCbSlotN == _mpCbSlots.Length) Array.Resize(ref _mpCbSlots, _mpCbSlotN * 2);
                _mpCbSlots[_mpCbSlotN++] = s;
            }
            MpCbBind(x);
            _mpCbCached = _mpCbWorldAlive != null || _mpCbSlotN == 0;   // no world check → can't trust cached pointers; retry later
            if (x.LastErr.Length > 0) _mpCullErr = x.LastErr;
        }
        _mpCbNextVerify = MpNow + MpCbVerifyEvery;
        double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        _mpCbFullN++; _mpCbFullUsLast = us; if (us > _mpCbFullUsMax) _mpCbFullUsMax = us;
        MsInfo($"[MpCull] bounds full pass ({why}): {_mpCbSlotN} entities in {_mpCbChunkN} chunks, {us / 1000:0.0} ms" +
                           (_mpCbCached ? "" : " — cache NOT usable, retry"));
    }

    // MpCbEnt (column indices in a validated chunk) → absolute addresses + its chunk's identity. false = chunk unreadable.
    private bool MpCbSlotOf(MpCbEnt e, Dictionary<MpChunk, int> chunkIdx, out MpCbSlot s)
    {
        s = default;
        if (!chunkIdx.TryGetValue(e.C, out int ci))
        {
            long end = 0;
            for (int k = 0; k < e.C.Offsets.Length; k++) end = Math.Max(end, e.C.Offsets[k] + (long)e.C.Capacity * e.C.SizeOfs[k]);
            long ptr = e.C.Buffer - 0x40, len = 0x40 + end;
            if (!MpReadable(ptr, len)) return false;
            if (_mpCbChunkN == _mpCbChunks.Length) Array.Resize(ref _mpCbChunks, _mpCbChunkN * 2);
            ci = _mpCbChunkN;
            _mpCbChunks[_mpCbChunkN++] = new MpCbChunkRef { Ptr = ptr, Len = len, Seq = (ulong)MpI64(ptr + 0x18) };
            chunkIdx[e.C] = ci;
        }
        long A(int col) => col < 0 ? 0 : MpAddr(e.C, col, e.I);
        s = new MpCbSlot
        {
            Key = e.Key, Chunk = ci, AEnt = MpAddr(e.C, 0, e.I), ASmb = A(e.Smb), ARb = A(e.Rb), AWrb = A(e.Wrb), AL2W = A(e.L2W),
            AEmc = A(e.Emc), Uid = e.Uid, Skinned = e.Skinned, Scale = 1f,
        };
        return true;
    }

    // One entity: apply (enlarged boxes) or restore (saved originals). WorldRenderBounds = the local box × its own LocalToWorld.
    private void MpCbWriteOne(ref MpCbSlot s, bool restore)
    {
        N.Matrix4x4 l2w = default;
        if (s.AL2W != 0)
        {
            l2w = MpM44(s.AL2W);
            s.Scale = Math.Max(0.01f, new N.Vector3(l2w.M11, l2w.M12, l2w.M13).Length());
        }
        (N.Vector3 c, N.Vector3 e)? local = null;
        if (s.ASmb != 0 && MpCbBox(s.Key, 0, s.ASmb, s.Scale, restore) is { } a)
        {
            s.SmbE = a.e; local = a;
            if (MpAabbWrite(s.ASmb, a.c, a.e)) _mpCbWrites++;
        }
        if (s.ARb != 0 && MpCbBox(s.Key, 1, s.ARb, s.Scale, restore) is { } b)
        {
            s.RbE = b.e; local = b;   // the renderer's own RenderBounds wins for its WRB
            if (MpAabbWrite(s.ARb, b.c, b.e)) _mpCbWrites++;
        }
        if (local is { } lb && s.AWrb != 0 && s.AL2W != 0)
        {
            var w = MpAabbXform(lb.c, lb.e, l2w);
            if (MpAabbWrite(s.AWrb, w.c, w.e)) _mpCbWrites++;
        }
    }

    // kind 0 = SkinnedMeshBounds, 1 = RenderBounds. Apply: centre kept, each extent ≥ pad (÷ scale); original saved once.
    private (N.Vector3 c, N.Vector3 e)? MpCbBox(long key, int kind, long addr, float scale, bool restore)
    {
        if (restore) return _mpCbOrig.TryGetValue((key, kind), out var o) ? o : null;
        if (!_mpCbOrig.TryGetValue((key, kind), out var orig)) _mpCbOrig[(key, kind)] = orig = MpAabbAt(addr);
        float p = _mpCullPad / scale;
        return (orig.c, N.Vector3.Max(orig.e, new N.Vector3(p, p, p)));
    }

    // Cheap check (every MpCbVerifyEvery). Returns false when the cache was dropped (caller schedules a full pass).
    private bool MpCbVerify()
    {
        if (!_mpCbCached) return false;
        long t0 = Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread();
        string? bad = MpCbValidate();
        int dirty = 0;
        if (bad == null)
            for (int k = 0; k < _mpCbSlotN; k++)
                if (MpCbShrunk(ref _mpCbSlots[k])) dirty++;
        long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        _mpCbVerifyN++; _mpCbVerUsSum += us; if (us > _mpCbVerUsMax) _mpCbVerUsMax = us;
        if (alloc > _mpCbVerAllocMax) _mpCbVerAllocMax = alloc;
        if (bad != null)
        {
            MpCbDrop();
            _mpCbInvalidN++; _mpCbInvalidWhy = bad;
            MsInfo($"[MpCull] bounds cache invalid ({bad}) → full pass (≥{MpCbFullMinGap:0} s apart)");
            return false;
        }
        if (dirty > 0) MpCbRewrite(dirty);
        return true;
    }

    // null = every cached pointer still names the same entity in the same live chunk.
    private string? MpCbValidate()
    {
        if (_mpCbSlotN == 0) return null;   // nothing cached to dereference (no dancer uid yet — the signature re-triggers)
        try
        {
            if (_mpCbWorldAlive == null || !_mpCbWorldAlive()) return "world gone";
            for (int k = 0; k < _mpCbChunkN; k++)
            {
                ref var c = ref _mpCbChunks[k];
                if (!MpReadable(c.Ptr, c.Len)) return "chunk unmapped";
                if ((ulong)MpI64(c.Ptr + 0x18) != c.Seq) return "chunk reallocated";
            }
            for (int k = 0; k < _mpCbSlotN; k++)
            {
                ref var s = ref _mpCbSlots[k];
                if (MpEnt(s.AEnt) != s.Key) return "entity left its slot";
                if (!s.Skinned) continue;
                if (s.AEmc != 0 && (uint)MpI32(s.AEmc) != s.Uid) return "model component changed";
                if (_mpCbExists != null && !_mpCbExists(s.Key)) return "entity destroyed";
            }
            return null;
        }
        catch (Exception ex) { return "check threw: " + ex.GetType().Name; }
    }

    private static bool MpCbShrunk(ref MpCbSlot s) =>
        (s.ASmb != 0 && !MpCbAtLeast(s.ASmb + 12, s.SmbE)) || (s.ARb != 0 && !MpCbAtLeast(s.ARb + 12, s.RbE));

    private static bool MpCbAtLeast(long a, N.Vector3 want) =>
        MpF32(a) >= want.X * 0.999f && MpF32(a + 4) >= want.Y * 0.999f && MpF32(a + 8) >= want.Z * 0.999f;

    // Rare: the game reset some boxes. Sync only the jobs of the types we read/write, re-validate, rewrite those entities.
    private void MpCbRewrite(int dirty)
    {
        long t0 = Stopwatch.GetTimestamp();
        MpCbCompleteJobs();
        if (MpCbValidate() is { } bad) { MpCbDrop(); _mpCbInvalidN++; _mpCbInvalidWhy = bad + " (at rewrite)"; return; }
        for (int k = 0; k < _mpCbSlotN; k++)
            if (MpCbShrunk(ref _mpCbSlots[k])) MpCbWriteOne(ref _mpCbSlots[k], restore: false);
        _mpCbRewrites++;
        double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        if (us > _mpCbRewriteUsMax) _mpCbRewriteUsMax = us;
        MsInfo($"[MpCull] bounds: game reset {dirty} box(es) → rewritten in {us / 1000:0.0} ms");
    }

    private void MpCbCompleteJobs()
    {
        MpCompleteFor(null, "ECSModel.SkinnedMeshBounds");
        MpCompleteFor(null, "Unity.Rendering.RenderBounds");
        MpCompleteFor(null, "Unity.Rendering.WorldRenderBounds");
        MpCompleteFor(null, "Unity.Transforms.LocalToWorld");
    }

    // Put the originals back: through the cache when it's still valid (no chunk scan), else a full collect.
    private void MpCbRestore()
    {
        if (_mpCbOrig.Count == 0) { MpCbDrop(); return; }
        if (_mpCbCached && MpCbValidate() == null)
        {
            MpCbCompleteJobs();
            for (int k = 0; k < _mpCbSlotN; k++) MpCbWriteOne(ref _mpCbSlots[k], restore: true);
        }
        else MpCbRestoreFull();   // MotionStudio.CullBounds.cs
        _mpCbOrig.Clear();
        MpCbDrop();
    }

    // Bind World.IsCreated + EntityManager.Exists into delegates once per World (expression trees: no Invoke, no
    // object[] or boxing per call). Exists is an instance method on the blittable EntityManager struct → unbox a copy.
    private void MpCbBind(MpEcs x)
    {
        var world = MpEcsWorld(out var wT);
        var wp = MpCullPtr(world!);
        if (world == null || wT == null) { _mpCbWorldAlive = null; _mpCbExists = null; _mpCbBoundWorld = IntPtr.Zero; return; }
        if (wp == _mpCbBoundWorld && _mpCbWorldAlive != null) return;
        _mpCbWorldAlive = null; _mpCbExists = null; _mpCbBoundWorld = IntPtr.Zero;
        try
        {
            var isCreated = wT.GetProperty("IsCreated", BindingFlags.Public | BindingFlags.Instance)
                            ?? throw new MissingMemberException("World", "IsCreated");
            _mpCbWorldAlive = Expression.Lambda<Func<bool>>(Expression.Property(Expression.Constant(world, wT), isCreated)).Compile();
            _mpCbBoundWorld = wp;
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCull] bind World.IsCreated failed: {ApMsg(ex)}"); return; }
        try
        {
            var emT = x.Em.GetType();
            var key = Expression.Parameter(typeof(long), "key");
            var em = Expression.Variable(emT, "em");
            var e = Expression.Variable(x.EntT, "e");
            Expression emSrc = emT.IsValueType ? Expression.Unbox(Expression.Constant(x.Em, typeof(object)), emT) : Expression.Constant(x.Em, emT);
            var body = Expression.Block(typeof(bool), new[] { em, e },
                Expression.Assign(em, emSrc),
                Expression.Assign(Expression.Field(e, x.EntIdx), Expression.Convert(key, typeof(int))),
                Expression.Assign(Expression.Field(e, x.EntVer), Expression.Convert(Expression.RightShift(key, Expression.Constant(32)), typeof(int))),
                Expression.Call(em, x.Exists, e));
            _mpCbExists = Expression.Lambda<Func<long, bool>>(body, key).Compile();
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCull] bind EntityManager.Exists failed (verify runs without it): {ApMsg(ex)}"); }
    }

    private void MpCbResetCosts()
    {
        _mpCbFullN = _mpCbVerifyN = _mpCbRewrites = _mpCbInvalidN = 0;
        _mpCbFullUsLast = _mpCbFullUsMax = _mpCbVerUsSum = _mpCbVerUsMax = _mpCbRewriteUsMax = 0;
        _mpCbVerAllocMax = 0; _mpCbInvalidWhy = "";
    }
}
