using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using UnityEngine;
using N = System.Numerics;

namespace Stellar.PhotoStudio;

// Motion Studio — the dancers' ROUND BLOB SHADOW follows the dance. Why: a VMD dance moves the body through the hip /
// centre bones while the entity root never moves, and the game places the blob from the model ROOT — so the dark oval
// stayed on the spawn spot (user video 12-04; KB ECS-Animation-Rukhanka.md "Character shadows vs bone-driven motion").
//
// The blob (dump.cs release_4.7 257383): Panda.ZGame.ShadowComp : ZModelComp (ZModel.ShadowComp), simpleShadowTransform_
// (Transform) @0x28 = a plain GameObject that ShadowComp.loadSimpleShadow SetParent's under the model when the shadow
// level is EPlane (none for the shadow-map levels → nothing to move, that dancer is skipped). Disassembly (GameAssembly
// release_4.7): SetPositionAndRotation(in Vector3, in Quaternion) only does Transform.SetLocalPositionAndRotation and has
// NO direct caller; nothing re-places the blob per frame — it rides its parent. (Never Harmony-patch that method anyway:
// in-params → trampoline crash.)
//
// While Playing (paused: see BsPausedTick), once per rendered frame from the shared CameraManager.LateUpdate postfix (CopyDrive.cs MpDriveLate,
// after HsFrame): blob WORLD position = (hip X, the blob's own current world Y, hip Z); rotation untouched. Y is read back
// from the blob each frame, so it stays on the ground (no lift in jumps) and still follows a Place-mode height change
// (that moves the parent). Frame order: the LateUpdate postfix runs after this frame's ECS animation update and before
// rendering; the game writes this Transform only at load / its parent's moves, so nothing overwrites it before the frame
// is drawn. The pose read is at most one frame old if the animation jobs are still in flight (invisible on a shadow).
//
// Hip world (no pose was computed anywhere managed — PlayClip is a native scrub): read LIVE from the game's own animated
// pose, RuntimeAnimationData.animatedBonesBuffer (MotionStudio.ClothColliders.cs layout), FK over the bone chain Hip_J →
// rig root × the dancer's world path decided at bind by MotionStudio.TrueWorld.cs (proven 11-19: "FK alone"). The rig's
// slice offset comes from entityToDataOffsetMap per frame (Rukhanka rebuilds it each frame from parallel jobs, so a
// cached offset or slot can go stale): an alloc-free lookup — last slot first, then the bucket of Entity.GetHashCode()
// (= Index) & bucketCapacityMask, walking `next` with bounds checks. Binding (cold): MotionStudio.BlobShadow.Bind.cs.
//
// Per-frame safety + cost (Plugin-Performance-Rules.md §7): 0 B, no reflection. The RuntimeAnimationData slot is
// VirtualQuery'd every frame (1 call); the map arrays and the bone list only when their pointer / length change. A hip
// that is NaN or > BsMaxOff from the blob (a torn read) is skipped for that frame. The blob's identity is checked every
// frame against the raw field (ShadowComp object +0x28, kept alive by our wrapper's GC handle) — a LOD change that swaps
// the instance → the old one gets its original back, the new one is picked up by the 1 Hz refresh. Unity `== null` before
// every write. Originals (local position) are captured ONCE per blob per Play and put back on stop / dispose / dancer
// removal (MpDriveStop → BsOnDriveStop, or the per-frame membership check) — NOT on pause: the frozen dancer stays where
// the hips left it, so the blob stays under them (kept current by the 10 Hz tick while paused, BsPausedTick).
internal sealed partial class MotionStudio
{
    private const int BsShadowTrOff = 0x28, BsMaxBones = 32, BsMissRebind = 90;
    private const float BsMaxOff = 25f;

    private sealed class BsEntry
    {
        public MpDancer D = null!;
        public bool Gone;                    // dancer left the stage: inert until the rebind drops it
        public object? Sc;                   // ShadowComp wrapper (its GC handle keeps the object alive for the raw +0x28 read)
        public IntPtr ScPtr;
        public Transform? T;                 // the blob (null = none yet / shadow level without a blob)
        public IntPtr TPtr;
        public BsState? S;
        public long Rig;                     // rig entity key (0 = no pose → blob left alone)
        public int Count, Slot = -1, Miss;   // rig bone count, last map slot, frames without a pose in a row
        public int[] Chain = Array.Empty<int>();   // Hip_J … rig root (bone indices)
        public N.Matrix4x4 Parent = N.Matrix4x4.Identity;
    }

    // Per blob Transform (survives a rebind: a rebind after our writes must never capture them as the original).
    private sealed class BsState
    {
        public Vector3 Orig, Last;           // the game's local position at capture; what our last write left
        public bool Written;
        public Transform T = null!;
    }

    private readonly List<BsEntry> _bsAll = new();
    private readonly Dictionary<IntPtr, BsState> _bsState = new();
    private int _bsEpoch = int.MinValue, _bsFrame = -1, _bsLaid, _bsBindTries, _bsRebinds;
    private bool _bsActive, _bsBound, _bsLost, _bsLogged, _bsFailLogged;
    private float _bsNextBind, _bsNextRefresh;
    private string _bsFailWhy = "";
    private long _bsRad;                                            // RuntimeAnimationData component address
    private long _bsMap, _bsVals, _bsKeys, _bsNext, _bsBkts; private int _bsCap, _bsMask; private bool _bsMapOk;
    private long _bsList, _bsPtr; private int _bsLen; private bool _bsBonesOk;
    private int _bsMoved, _bsSkips, _bsGame;                        // diagnostics: frames written / skipped / game re-placed

    // ── lifecycle (CopyDrive.cs MpDriveStart / MpDriveStop) ─────────────────────────────────────────────────────────
    private void BsOnDriveStart()
    {
        try
        {
            if (_bsEpoch == _mpEpoch.Value) { _bsActive = true; return; }   // Resume: same Play, same binding (held while paused)
            _bsEpoch = _mpEpoch.Value;
            BsRestoreAll();   // a new Play straight from a paused one (blobs still held): originals back before forgetting them
            _bsAll.Clear(); _bsState.Clear();
            _bsBound = _bsLost = _bsLogged = _bsFailLogged = false;
            _bsBindTries = _bsRebinds = _bsLaid = 0;
            _bsMoved = _bsSkips = _bsGame = 0;
            _bsNextBind = _bsNextRefresh = 0f;
            _bsActive = true;
        }
        catch (Exception ex) { _bsActive = false; _services.Log.Warning($"[BlobShadow] start failed: {ApMsg(ex)}"); }
    }

    // Called at the top of MpDriveStop, so also when the drive is already off (a paused group being stopped). PAUSED
    // (Frozen): nothing restored — the dancer holds its pose where the hips left it, so the blob stays under them and the
    // 10 Hz tick keeps it there (BsPausedTick: a re-pose / seek while paused moves the hips). Restored on Stop / dispose
    // (state already Idle), drive off while Playing (everyone let go / copy drive off), dancer removal and blob swap.
    private void BsOnDriveStop()
    {
        if (_mpState == MpState.Frozen && _bsActive) return;
        if (_bsActive || _bsState.Count > 0)
        {
            try
            {
                int n = BsRestoreAll();
                if (n > 0) MsInfo($"[BlobShadow] restored {n} blobs (moved {_bsMoved} frames, skipped {_bsSkips}, game re-placed {_bsGame}, rebinds {_bsRebinds})");
            }
            catch (Exception ex) { _services.Log.Warning($"[BlobShadow] restore failed: {ApMsg(ex)}"); }
        }
        _bsActive = false;
    }

    // 10 Hz tick (MotionStudio.cs MpTickFn) while paused: the per-frame hook is off with the drive and the pose only
    // changes on a re-pose / seek, so 10 Hz is plenty. One state check otherwise.
    private void BsPausedTick()
    {
        if (_mpState == MpState.Frozen && _bsActive) BsFrame();
    }

    // ── per rendered frame (CopyDrive.cs MpDriveLate) — 0 B, raw reads + one Transform write per dancer ─────────────
    private void BsFrame()
    {
        if (!_bsActive) return;
        int frame = Time.frameCount;
        if (frame == _bsFrame) return;   // the Update fallback may call too: once per frame
        _bsFrame = frame;
        try
        {
            float now = MpNow;
            bool need = !_bsBound || _bsLost || HsLaidCount() != _bsLaid;
            if (need && now >= _bsNextBind && BsReady())
            {
                _bsNextBind = now + 1f;
                BsBind();
                if (!_bsBound && _bsBindTries >= HsMaxBindTries) { _bsActive = false; BsFailOnce(_bsFailWhy); return; }
            }
            else if (_bsBound && now >= _bsNextRefresh)
            {
                _bsNextRefresh = now + 1f;
                BsRefreshBlobs();   // 1 Hz: a blob that loaded late / was swapped by a LOD change (reflection, cold)
            }
            if (_bsBound) BsApply();
        }
        catch (Exception ex)
        {
            _bsActive = false;
            try { BsRestoreAll(); } catch { }
            _services.Log.Warning($"[BlobShadow] off for this Play: {ApMsg(ex)}");
        }
    }

    private void BsApply()
    {
        if (!BsShared()) { _bsSkips++; return; }
        for (int i = 0; i < _bsAll.Count; i++)
        {
            var e = _bsAll[i];
            if (e.S == null || e.TPtr == IntPtr.Zero) continue;
            if (!BsOnStage(e.D)) { BsDrop(e); e.Gone = true; continue; }   // removed / let go: original back now, rebind drops it
            // Swapped by a LOD change / destroyed: original back on the old one; the 1 Hz refresh adopts the new blob.
            if (Marshal.ReadIntPtr(e.ScPtr + BsShadowTrOff) != e.TPtr || e.T == null) { BsDrop(e); continue; }
            if (e.Rig == 0) continue;
            if (!BsHip(e, out var hip)) { _bsSkips++; if (++e.Miss >= BsMissRebind) { e.Miss = 0; _bsLost = true; } continue; }
            e.Miss = 0;
            var cur = e.T!.position;
            float dx = hip.X - cur.x, dz = hip.Z - cur.z;
            if (dx * dx + dz * dz > BsMaxOff * BsMaxOff) { _bsSkips++; continue; }   // torn read / wrong slice: hold this frame
            if (e.S.Written && e.T.localPosition != e.S.Last) _bsGame++;            // the game moved it since our last write
            e.T.position = new Vector3(hip.X, cur.y, hip.Z);
            e.S.Last = e.T.localPosition;
            e.S.Written = true;
            _bsMoved++;
        }
    }

    // Is the dancer still on the stage and driven? (≤ 21 × 21 reference compares — the slots are packed, so a removal
    // shifts the others: compare by reference, not by slot.)
    private bool BsOnStage(MpDancer d)
    {
        if (!d.Driven) return false;
        for (int i = 0; i <= _mpCopyCount; i++) if (ReferenceEquals(_mpDancers[i], d)) return true;
        return false;
    }

    // Shared per-frame state: the RuntimeAnimationData slot (VirtualQuery'd each frame), the offset map arrays and the
    // bone list (re-validated only when their pointer / size change).
    private bool BsShared()
    {
        if (_bsRad == 0 || !MpReadable(_bsRad, MpCcRadSz)) { _bsLost = true; return false; }
        long map = MpI64(_bsRad + 0x10);
        if (map != _bsMap) { _bsMap = map; _bsMapOk = false; _bsVals = 0; }
        if (map == 0 || (map & 7) != 0) return false;
        if (!_bsMapOk && !MpReadable(map, 0x30)) return false;
        long vals = MpI64(map), keys = MpI64(map + 8), next = MpI64(map + 0x10), bkts = MpI64(map + 0x18);
        int cap = MpI32(map + 0x20), mask = MpI32(map + 0x24);
        if (!_bsMapOk || vals != _bsVals || keys != _bsKeys || next != _bsNext || bkts != _bsBkts || cap != _bsCap || mask != _bsMask)
        {
            _bsMapOk = cap > 0 && cap <= 1 << 20 && mask >= 0 && mask < 1 << 22 && ((mask + 1) & mask) == 0
                       && MpReadable(keys, cap * 8L) && MpReadable(vals, cap * 0xCL) && MpReadable(next, cap * 4L) && MpReadable(bkts, (mask + 1) * 4L);
            _bsVals = vals; _bsKeys = keys; _bsNext = next; _bsBkts = bkts; _bsCap = cap; _bsMask = mask;
            if (!_bsMapOk) return false;
        }
        long list = MpI64(_bsRad);
        if (list != _bsList) { _bsList = list; _bsBonesOk = false; _bsPtr = 0; _bsLen = 0; }
        if (list == 0 || (!_bsBonesOk && !MpReadable(list, 16))) return false;
        long ptr = MpI64(list);
        int len = MpI32(list + 8);
        if (!_bsBonesOk || ptr != _bsPtr || len != _bsLen)
        {
            _bsBonesOk = len > 0 && len <= 1 << 22 && MpReadable(ptr, (long)len * MpCcBoneSz);
            _bsPtr = ptr; _bsLen = len;
        }
        return _bsBonesOk;
    }

    // entityToDataOffsetMap[rig] → {bonePoseOffset, flagsOffset, rigBoneCount} address; 0 = not there this frame.
    private long BsFind(BsEntry e)
    {
        int s = e.Slot;
        if (s >= 0 && s < _bsCap && MpI64(_bsKeys + s * 8L) == e.Rig) return _bsVals + s * 0xCL;
        int i = MpI32(_bsBkts + ((int)e.Rig & _bsMask) * 4L);   // Entity.GetHashCode() = Index (low half of the key)
        for (int steps = 0; i >= 0 && i < _bsCap && steps < 256; steps++)
        {
            if (MpI64(_bsKeys + i * 8L) == e.Rig) { e.Slot = i; return _bsVals + i * 0xCL; }
            i = MpI32(_bsNext + i * 4L);
        }
        return 0;
    }

    // Hip_J world position: FK over the chain from this frame's animated locals × the bind-time world path.
    private bool BsHip(BsEntry e, out N.Vector3 hip)
    {
        hip = default;
        long props = BsFind(e);
        if (props == 0) return false;
        int off = MpI32(props), cnt = MpI32(props + 8);
        if (cnt != e.Count || off < 0 || (long)off + cnt > _bsLen) return false;
        long baseA = _bsPtr + (long)off * MpCcBoneSz;
        var m = e.Parent;
        for (int k = e.Chain.Length - 1; k >= 0; k--)
        {
            long b = baseA + (long)e.Chain[k] * MpCcBoneSz;
            m = MpTrs(MpV3(b), MpQ(b + 0xC), MpV3(b + 0x1C)) * m;
        }
        hip = m.Translation;
        return !(float.IsNaN(hip.X) || float.IsNaN(hip.Z) || float.IsInfinity(hip.X) || float.IsInfinity(hip.Z));
    }

    // A blob that left us (dancer gone, instance swapped / destroyed): its original back if it still exists, entry inert
    // until the 1 Hz refresh (a new blob) or the rebind (a dancer gone changes the laid count). No full rebind here: an
    // MMD camera cut can flip a dancer's shadow level, and a rebind's chunk walk would stall the frame for that.
    private static void BsDrop(BsEntry e)
    {
        if (e.S != null) BsRestoreOne(e.S);
        e.T = null;
        e.TPtr = IntPtr.Zero;
        e.S = null;
    }

    private int BsRestoreAll()
    {
        int n = 0;
        foreach (var s in _bsState.Values) if (BsRestoreOne(s)) n++;
        return n;
    }

    private static bool BsRestoreOne(BsState s)
    {
        if (!s.Written) return false;
        s.Written = false;
        try
        {
            if (s.T == null) return false;   // destroyed with its model: nothing to restore
            s.T.localPosition = s.Orig;
            return true;
        }
        catch { return false; }
    }

    private void BsFailOnce(string why)
    {
        if (_bsFailLogged) return;
        _bsFailLogged = true;
        _services.Log.Warning("[BlobShadow] " + why + " — dancer shadows stay at the game's spot this Play");
    }
}
