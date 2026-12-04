using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Services;
using UnityEngine;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio cloth probe — `mpcloth colliders <slot> [mark]` (READ-ONLY). Question (11-18): on wide MMD stances a hip-tied
// jacket/skirt piece passes through the thigh with cloth ON and OFF, while the game's own Dance IX pushes it out. Do the
// dynamic-bone COLLIDERS on the legs follow our PlayClip pose at all? Static lead: DynamicboneSystem.ColliderInitJob
// (dump.cs ≈1426562) computes ColliderInfo.m_WorldPos from ComponentLookup<LocalTransform> + <Parent> only — so a
// collider follows the leg only if the collider entity's LocalTransform chain is animated.
//
// What it prints for the dancer (raw chunk access in MotionStudio.EcsRaw.cs, every read VirtualQuery-guarded):
//   (a) every collider in its chains' ColliderTransformBuffer: entity, r/h/dir, m_Center, m_WorldPos;
//   (b) per collider entity: LocalToWorld position, the LocalTransform→Parent chain composed by hand (what ColliderInitJob
//       does), its link to a rig bone (no debug names in a player build → named through the rig entity's
//       BoneHashMapEntityComponent hash → the 69 known bone names), and the distance to that bone's ANIMATED position;
//   (c) leg bones (Hip/UpLeg/Leg/Foot) from RuntimeAnimationData: worldSpaceBonesBuffer as-is, and an FK of
//       animatedBonesBuffer (local poses, rig parent indices) × the rig entity's LocalToWorld. The variant whose Hip_J sits
//       over the dancer is used as the "animated" reference (all are printed, so a wrong pick is visible).
// `mark` stores this run's collider m_WorldPos + bone positions; later runs on the same dancer print Δ since the mark —
// Idle → mark, freeze a wide stance → run again: colliders that don't move while their bone does = they don't follow.
//
// Dancer → its entities: render entities carry ECSModelComponent{uid@0} + AnimatedSkinnedMeshComponent{animatedRigEntity@0};
// uid == ECSZModelGameObject.ECSUid → rig entity; chains = DynamicbonejobComponent{rigEntity@0} on the same entity as the
// ColliderTransformBuffer (ColliderInitJob's handles). Fallback when no render entity matches: the rig whose chain roots
// (headRunTimeData.m_RootParentBoneWorldPos @0x3C) are nearest the dancer (xz) — the output says which method was used.
internal sealed partial class MotionStudio
{
    // Component / element sizes, dump.cs release_4.7 (checked 12-04): DynamicbonejobComponent 1437879 grew 0xA8 → 0xC0
    // (originalWeight @0xA8, weightOverrideArr ptr @0xB0, dirtyFlags @0xB8) and ColliderTransformBuffer 1437905 grew
    // 0x50 → 0x64 (Unity.Entities.Hash128 colliderHash @0x50, uint sourceUid @0x60; 4-aligned) since release_3.7.
    // BoneHashMapEntityComponent 0x18, BoneTransform 0x68 and RuntimeAnimationData 0x30 are unchanged.
    private const int MpCcDjcSz = 0xC0, MpCcCtbSz = 0x64, MpCcBhmSz = 0x18, MpCcBoneSz = 0x68, MpCcRadSz = 0x30;

    private sealed class MpCcColl
    {
        public long Ent; public int Chains, Dir, Plane; public float R, H; public N.Vector3 Center, WPos;
    }

    // Rig pose access for one rig entity (RuntimeAnimationData slice + rig blob parents/hashes).
    private sealed class MpCcRig
    {
        public long Anim, Ws; public int Off, Count;            // slice starts (already offset), bone count
        public int[] Parent = Array.Empty<int>();
        public Dictionary<string, int> ByHash = new();           // hash hex (memory order) → bone index
        public N.Matrix4x4 RigM = N.Matrix4x4.Identity; public bool HasRigM;
        public int Mode = -1;                                    // MpCcModes index used as "animated"
    }

    // Render entities with ECSModelComponent.uid == uid → AnimatedSkinnedMeshComponent.animatedRigEntity.
    private long MpCcRigByUid(MpEcs x, uint uid, out string how)
    {
        var rigs = new HashSet<long>();
        int seen = 0;
        foreach (var c in MpQueryChunks(x, "ECSModel.ECSModelComponent"))
        {
            int cm = MpCol(x, c, "ECSModel.ECSModelComponent", 0x50), cs = MpCol(x, c, "ECSModel.AnimatedSkinnedMeshComponent", 0x28);
            if (cm < 0) continue;
            for (int i = 0; i < c.Count; i++)
            {
                seen++;
                if ((uint)MpI32(MpAddr(c, cm, i)) != uid) continue;
                if (cs >= 0) rigs.Add(MpEnt(MpAddr(c, cs, i)));
            }
        }
        how = $"ECSModelComponent uid match ({seen} render entities, {rigs.Count} rig(s))";
        foreach (var r in rigs) return r;   // a model's meshes all skin to one rig; first is enough
        return 0;
    }

    // Every chain entity: rig, chain-root world pos, its collider buffer.
    private List<(long ent, long rig, N.Vector3 root, List<MpCcColl> colls)> MpCcChains(MpEcs x)
    {
        var list = new List<(long, long, N.Vector3, List<MpCcColl>)>();
        foreach (var c in MpQueryChunks(x, "ECSModel.ColliderTransformBuffer"))
        {
            int cj = MpCol(x, c, "ECSModel.DynamicbonejobComponent", MpCcDjcSz), cb = MpCol(x, c, "ECSModel.ColliderTransformBuffer", MpCcCtbSz, buffer: true);
            if (cj < 0 || cb < 0) continue;
            for (int i = 0; i < c.Count; i++)
            {
                long dj = MpAddr(c, cj, i);
                var colls = new List<MpCcColl>();
                var (data, len) = MpBufAt(MpAddr(c, cb, i), MpCcCtbSz);
                for (int e = 0; e < len; e++)
                {
                    long el = data + (long)e * MpCcCtbSz, ci = el + 8;   // Entity colliderTrans @0, ColliderInfo @8
                    colls.Add(new MpCcColl
                    {
                        Ent = MpEnt(el), Center = MpV3(ci), R = MpF32(ci + 0x1C), H = MpF32(ci + 0x20), Dir = MpI32(ci + 0x24),
                        Plane = MpI32(ci + 0x28), WPos = MpV3(ci + 0x2C),
                    });
                }
                list.Add((MpEntityAt(c, i), MpEnt(dj), MpV3(dj + 0x28 + 0x14), colls));
            }
        }
        return list;
    }

    // Rig entity's BoneHashMapEntityComponent{Hash128 @0, Entity @0x10} → bone entity key → known name (or hash prefix).
    private Dictionary<long, (string name, string hex)> MpCcBoneNames(MpEcs x, long rig)
    {
        var d = new Dictionary<long, (string, string)>();
        if (MpLocate(x, rig) is not { } loc) return d;
        int cb = MpCol(x, loc.c, "ECSModel.BoneHashMapEntityComponent", MpCcBhmSz, buffer: true);
        if (cb < 0) return d;
        var known = ApKnownHashes();
        var hb = new byte[16];
        var (data, len) = MpBufAt(MpAddr(loc.c, cb, loc.i), MpCcBhmSz);
        for (int e = 0; e < len; e++)
        {
            long el = data + (long)e * MpCcBhmSz;
            System.Runtime.InteropServices.Marshal.Copy((IntPtr)el, hb, 0, 16);
            string hex = ApHex(hb, 0, 16);
            d[MpEnt(el + 0x10)] = (known.TryGetValue(hex, out var n) ? n : "#" + hex.Substring(0, 8), hex);
        }
        return d;
    }

    // RuntimeAnimationData singleton {animatedBonesBuffer @0, worldSpaceBonesBuffer @8 (NativeList = UnsafeList*),
    // entityToDataOffsetMap @0x10} + the rig's RigDefinitionComponent blob (parents, hashes) + rig LocalToWorld.
    private MpCcRig? MpCcRigPose(MpEcs x, long rig)
    {
        long rad = 0;
        foreach (var c in MpQueryChunks(x, "ECSModel.RuntimeAnimationData"))
        {
            int col = MpCol(x, c, "ECSModel.RuntimeAnimationData", MpCcRadSz);
            if (col >= 0 && c.Count > 0) { rad = MpAddr(c, col, 0); break; }
        }
        if (rad == 0) { x.LastErr = "RuntimeAnimationData not found"; return null; }
        long props = MpMapFindEntity(MpI64(rad + 0x10), rig, 0xC);   // AnimatedEntityBoneDataProps{bonePoseOffset, flagsOffset, rigBoneCount}
        if (props == 0) { x.LastErr = $"rig {MpEntS(rig)} not in entityToDataOffsetMap"; return null; }
        var r = new MpCcRig { Off = MpI32(props), Count = MpI32(props + 8) };
        if (r.Off < 0 || r.Count <= 0 || r.Count > 4096) { x.LastErr = $"bone slice {r.Off}+{r.Count} invalid"; return null; }
        r.Anim = MpCcSlice(MpI64(rad), r.Off, r.Count);
        r.Ws = MpCcSlice(MpI64(rad + 8), r.Off, r.Count);
        if (r.Anim == 0 && r.Ws == 0) { x.LastErr = "bone buffers unreadable / too short"; return null; }

        if (MpLocate(x, rig) is not { } loc) { x.LastErr = "rig entity not locatable"; return null; }
        int cl = MpCol(x, loc.c, "Unity.Transforms.LocalToWorld", 0x40);
        if (cl >= 0) { r.RigM = MpM44(MpAddr(loc.c, cl, loc.i)); r.HasRigM = true; }
        int cr = MpCol(x, loc.c, "ECSModel.RigDefinitionComponent", 0x20);
        long root = cr < 0 ? 0 : MpI64(MpAddr(loc.c, cr, loc.i));
        if (root == 0 || (root & 7) != 0 || !MpReadable(root - 32, 32)) { x.LastErr = "rig blob pointer invalid"; return null; }
        int blen = MpI32(root - 32 + 8);
        if (MpI64(root - 32) != root || blen <= 0x28 || blen > 16 << 20 || !MpReadable(root, blen)) { x.LastErr = "rig blob header check failed"; return null; }
        var b = new byte[blen];
        System.Runtime.InteropServices.Marshal.Copy((IntPtr)root, b, 0, blen);
        if (!ApBArr(b, 0x10, 0x88, out int start, out int n) || n != r.Count) { x.LastErr = $"rig bones {n} != slice {r.Count}"; return null; }
        r.Parent = new int[n];
        for (int i = 0; i < n; i++)
        {
            int o = start + i * 0x88;
            r.ByHash[ApHex(b, o, 16)] = i;
            r.Parent[i] = BitConverter.ToInt32(b, o + 0x10);
        }
        return r;
    }

    // UnsafeList<BoneTransform>* → address of element `off`, if [off, off+count) is inside m_length and readable.
    private static long MpCcSlice(long list, int off, int count)
    {
        if (list == 0 || !MpReadable(list, 16)) return 0;
        long ptr = MpI64(list);
        int len = MpI32(list + 8);
        if (len < off + count) return 0;
        long a = ptr + (long)off * MpCcBoneSz;
        return MpReadable(a, (long)count * MpCcBoneSz) ? a : 0;
    }

    private static string MpF3(N.Vector3 v) =>
        string.Format(CultureInfo.InvariantCulture, "({0:0.000},{1:0.000},{2:0.000})", v.X, v.Y, v.Z);
}
