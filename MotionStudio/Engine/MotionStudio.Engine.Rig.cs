using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — `rigdump`: find a model's RigDefinitionBlob (no public getter exists) and dump it for the offline VMD
// converter. Route (ECS-Animation-Rukhanka.md "Rig blob"), all READ-ONLY native memory:
//   ECSModelResourceManager.modelDict_ (private static NativeParallelHashMap<uint, ECSModelData>) → entry[uid].nameHash
//   → *resourceDataPtr_ (private static IntPtr → ResourceDataSingleton) +0x10 rigBlobPtrMap
//     (NativeParallelHashMap<Hash128, VersionedExternalBlobPtr<RigDefinitionBlob>>) → entry[nameHash].Underlying.ptr.
// Why not TryGetValue by reflection: NativeParallelHashMap<K,V> is a generic STRUCT, so Il2CppInterop only gives a class
// wrapper whose generic instantiation may or may not be callable — and a mis-bound native generic call is the kind of
// thing that hard-crashes (TryBindTransform did). Instead:
//   • static fields are read with il2cpp_field_static_get_value, using the field handle the interop wrapper already
//     resolved (its private static `NativeFieldInfoPtr_<name>` IntPtr) — no generic code involved;
//   • the hash map is walked by hand. Layout (dump.cs 1540607 / 1567232 / 1562514, no collections checks in a player
//     build): NativeParallelHashMap{UnsafeParallelHashMap{UnsafeParallelHashMapData* m_Buffer@0, AllocatorHandle@8}}
//     → UnsafeParallelHashMapData{byte* values@0, keys@8, next@0x10, buckets@0x18, int keyCapacity@0x20,
//     bucketCapacityMask@0x24, allocatedIndexLength@0x28}. Each array is copied ONCE (sizes from the header, after range
//     checks) and the bucket chains are followed in the managed copy, never by pointer → a lookup can't run off the end.
// Value sizes: ECSModelData 0x18 (uid@0, Hash128 nameHash@4, 2 bools@0x14), VersionedExternalBlobPtr 0x18
// (void* ptr@0, uint Version@8, uint* VersionPtr@0x10).
internal sealed partial class MotionStudio
{
    private const int ApModelDataSz = 0x18, ApVebpSz = 0x18;

    private sealed class ApMap
    {
        public byte[] Keys = Array.Empty<byte>(), Vals = Array.Empty<byte>();
        public List<int> Used = new();   // live entry indices (bucket-chain walk order)
        public int KeySz, ValSz;
    }

    // Private static IL2CPP field → dst (size bytes). The wrapper's NativeFieldInfoPtr_<name> is the il2cpp FieldInfo*.
    private unsafe bool ApStaticFieldRaw(string field, byte* dst, int size)
    {
        var t = StellarInterop.FindType(ApResMgr);
        var fi = t?.GetField("NativeFieldInfoPtr_" + field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        var handle = fi?.GetValue(null) is IntPtr p ? p : IntPtr.Zero;
        if (handle == IntPtr.Zero) { ApLine($"field handle NativeFieldInfoPtr_{field} not found"); return false; }
        byte* tmp = stackalloc byte[64];   // il2cpp writes the field's full size; both fields here are ≤ 16 bytes
        for (int i = 0; i < 64; i++) tmp[i] = 0;
        IL2CPP.il2cpp_field_static_get_value(handle, tmp);
        for (int i = 0; i < size; i++) dst[i] = tmp[i];
        return true;
    }

    // Copy + walk an UnsafeParallelHashMapData. null = header failed a sanity check (nothing beyond it was read).
    private unsafe ApMap? ApMapRead(IntPtr data, int keySz, int valSz, string tag)
    {
        long d = (long)data;
        if (d == 0 || (d & 7) != 0) { ApLine($"{tag}: m_Buffer 0x{d:X} null/misaligned — abort"); return null; }
        byte* h = (byte*)data;
        long vals = (long)*(IntPtr*)h, keys = (long)*(IntPtr*)(h + 8), next = (long)*(IntPtr*)(h + 0x10), bkts = (long)*(IntPtr*)(h + 0x18);
        int cap = *(int*)(h + 0x20), mask = *(int*)(h + 0x24), alloc = *(int*)(h + 0x28);
        ApLine($"{tag}: values=0x{vals:X} keys=0x{keys:X} next=0x{next:X} buckets=0x{bkts:X} keyCapacity={cap} bucketMask=0x{mask:X} allocatedIndexLength={alloc}");
        if (vals == 0 || keys == 0 || next == 0 || bkts == 0 || ((vals | keys | next | bkts) & 3) != 0)
        { ApLine($"{tag}: null/misaligned array pointer — abort"); return null; }
        if (cap <= 0 || cap > 1 << 20 || mask < 0 || mask >= 1 << 22 || ((mask + 1) & mask) != 0 || alloc < 0 || alloc > cap)
        { ApLine($"{tag}: capacity/mask out of range — abort"); return null; }

        int bc = mask + 1;
        var bucket = new int[bc];
        var nxt = new int[cap];
        var m = new ApMap { Keys = new byte[cap * keySz], Vals = new byte[cap * valSz], KeySz = keySz, ValSz = valSz };
        Marshal.Copy((IntPtr)bkts, bucket, 0, bc);
        Marshal.Copy((IntPtr)next, nxt, 0, cap);
        Marshal.Copy((IntPtr)keys, m.Keys, 0, m.Keys.Length);
        Marshal.Copy((IntPtr)vals, m.Vals, 0, m.Vals.Length);
        int steps = 0;
        for (int b = 0; b < bc; b++)
            for (int idx = bucket[b]; idx >= 0; idx = nxt[idx])
            {
                if (idx >= cap || ++steps > cap) { ApLine($"{tag}: bucket chain broken at bucket {b} idx {idx} — abort"); return null; }
                m.Used.Add(idx);
            }
        ApLine($"{tag}: {m.Used.Count} entries");
        return m;
    }

    private static bool ApKeyEq(ApMap m, int idx, byte[] key, int keyOff)
    {
        int o = idx * m.KeySz;
        for (int i = 0; i < m.KeySz; i++) if (m.Keys[o + i] != key[keyOff + i]) return false;
        return true;
    }

    // ── rigdump [clone|player] [path] ─────────────────────────────────────────────────────────────────────────────

    // The target model's RigDefinitionBlob root bytes (managed copy, header-gated) — shared by `rigdump` and `vmdload`
    // (which parses it in memory on the converter thread). Main thread only (native reads + reflection). null = failed
    // (reason already printed).
    private unsafe byte[]? ApRigBlobCopy(bool clone, out uint uid)
    {
        uid = 0;
        var model = ApResolveModel(clone);
        if (model == null) return null;
        if (model.Uid == 0) { ApLine("not an ECS model — no ECSUid"); return null; }
        uid = model.Uid;
        ApLine($"target {(clone ? "clone" : "player")} uid={model.Uid}");
        return ApRigBlobCopyUid(model.Uid);
    }

    // Same, for any ECS model by uid (Motion Player: a Clone-player copy's own rig, for skirt follow).
    private unsafe byte[]? ApRigBlobCopyUid(uint modelUid)
    {
        // 1. modelDict_[uid] → ECSModelData.nameHash
        byte* fld = stackalloc byte[16];
        if (!ApStaticFieldRaw("modelDict_", fld, 16)) return null;
        var md = ApMapRead(*(IntPtr*)fld, 4, ApModelDataSz, "modelDict_");
        if (md == null) return null;
        var uidKey = BitConverter.GetBytes(modelUid);
        int mi = -1;
        foreach (var idx in md.Used) if (ApKeyEq(md, idx, uidKey, 0)) { mi = idx; break; }
        if (mi < 0)
        {
            var sb = new System.Text.StringBuilder();
            for (int k = 0; k < md.Used.Count && k < 40; k++) sb.Append(' ').Append(BitConverter.ToUInt32(md.Keys, md.Used[k] * 4));
            ApLine($"uid {modelUid} not in modelDict_ — keys:{sb}");
            return null;
        }
        int vo = mi * ApModelDataSz;
        var nameHash = new byte[16];
        Buffer.BlockCopy(md.Vals, vo + 4, nameHash, 0, 16);
        ApLine($"ECSModelData: uid={BitConverter.ToUInt32(md.Vals, vo)} nameHash={ApHex(nameHash, 0, 16)} hasDynamicBone={md.Vals[vo + 0x14] != 0} useCulling={md.Vals[vo + 0x15] != 0}");

        // 2. resourceDataPtr_ → ResourceDataSingleton.rigBlobPtrMap (+0x10) → [nameHash]
        if (!ApStaticFieldRaw("resourceDataPtr_", fld, 8)) return null;
        long res = (long)*(IntPtr*)fld;
        ApLine($"resourceDataPtr_ = 0x{res:X}");
        if (res == 0 || (res & 7) != 0) { ApLine("resourceDataPtr_ null/misaligned — abort"); return null; }
        var rm = ApMapRead(*(IntPtr*)(res + 0x10), 16, ApVebpSz, "rigBlobPtrMap");
        if (rm == null) return null;
        int ri = -1;
        foreach (var idx in rm.Used) if (ApKeyEq(rm, idx, nameHash, 0)) { ri = idx; break; }
        if (ri < 0)
        {
            ApLine($"nameHash not in rigBlobPtrMap — first keys:");
            for (int k = 0; k < rm.Used.Count && k < 10; k++) ApLine("  " + ApHex(rm.Keys, rm.Used[k] * 16, 16));
            return null;
        }
        int ro = ri * ApVebpSz;
        long root = BitConverter.ToInt64(rm.Vals, ro);
        ApLine($"VersionedExternalBlobPtr: ptr=0x{root:X} Version={BitConverter.ToUInt32(rm.Vals, ro + 8)} VersionPtr=0x{BitConverter.ToInt64(rm.Vals, ro + 0x10):X}");

        // 3. blob header gate + bounded copy (same rule as clips: ValidationPtr == root, sane Length) → parse
        var rig = new ApClip { Name = "rig", Root = (IntPtr)root };
        if (!ApClipHeader(rig, force: false)) return null;
        var b = new byte[rig.Length];
        Marshal.Copy(rig.Root, b, 0, rig.Length);
        return b;
    }
}
