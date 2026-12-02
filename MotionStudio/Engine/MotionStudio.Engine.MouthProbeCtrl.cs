using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace Stellar.PhotoStudio;

// `mpmouth ctrl` / `mpmouth state` (probe header: Engine.MouthProbe.cs). READ-ONLY raw ECS, through MotionStudio.EcsRaw.cs:
//   head uid → render entities with ECSModelComponent.uid == uid → AnimatedSkinnedMeshComponent.animatedRigEntity (the
//   cloth route, MpCcRigByUid) → that entity's DynamicBuffer<AnimatorControllerLayerComponent> (dump.cs release_4.7
//   1435325): ctrlPtr (VersionedExternalBlobPtr<ControllerBlob> {void* ptr@0, Version@8, VersionPtr@0x10}) @0 ·
//   layerIndex @0x18 · weight @0x1C · speed @0x20 · srcState @0x28 · dstState @0x158 · transitionDuration @0x288 →
//   element 0x290 (0x28C rounded to 8). RuntimeStateData (1435272, 0x130): stateID @0 · double normalizedDuration @8 ·
//   normalizedEndTime @0x10 · fadeDuration @0x14 · overrideAvatarMaskIndex @0x18 · statePtr @0x28 · clipPtrs @0x30
//   (FixedPtrArray256 — layout NOT verified: the first qword is printed as "clip0?" and compared with our clip root).
//   ControllerBlob (1434673): BlobArray<LayerBlob{int avatarMaskIndex, int blendingMode 0 Override/1 Additive}> @0 ·
//   BlobArray<AvatarMaskBlob{BlobArray<Hash128> includedBoneHashes @0, uint humanBodyPartsAvatarMask @8} (0xC)> @8.
// Cross-check: every ResourceDataSingleton.ctrlBlobPtrMap (@0x30, Hash128 → VersionedExternalBlobPtr) entry is listed
// with its layer count, the head's own marked.
internal sealed partial class MotionStudio
{
    private const int MmLayerSz = 0x290, MmStateOff0 = 0x28, MmStateOff1 = 0x158;

    private sealed class MmLayerRow
    {
        public int Layer;
        public float Weight, Speed, Trans;
        public long Ctrl;
        public readonly MmStateRow Src = new(), Dst = new();
    }

    private sealed class MmStateRow { public uint Id; public double Norm; public float End, Fade; public int Mask; public long State, Clip0, Clip1; }

    private List<MmLayerRow>? MmReadLayers(uint headUid, out string err)
    {
        err = "";
        var x = MpEcsOpen(out err);
        if (x == null) return null;
        MpCompleteFor(x, "ECSModel.AnimatorControllerLayerComponent");   // no animation job writes the buffer while we copy
        long rig = MpCcRigByUid(x, headUid, out var how);
        if (rig == 0) { err = $"no rig entity for uid {headUid} ({how}) {x.LastErr}"; return null; }
        var loc = MpLocate(x, rig);
        if (loc == null) { err = $"rig entity {MpEntS(rig)} not located {x.LastErr}"; return null; }
        var (c, i) = loc.Value;
        int col = MpCol(x, c, "ECSModel.AnimatorControllerLayerComponent", MmLayerSz, buffer: true);
        if (col < 0) { err = $"rig entity {MpEntS(rig)} has no AnimatorControllerLayerComponent buffer (elem 0x{MmLayerSz:X}) {x.LastErr}"; return null; }
        var (data, len) = MpBufAt(MpAddr(c, col, i), MmLayerSz);
        if (data == 0) { err = $"layer buffer empty/unreadable on {MpEntS(rig)}"; return null; }
        var rows = new List<MmLayerRow>(len);
        for (int k = 0; k < len; k++)
        {
            long e = data + (long)k * MmLayerSz;
            var r = new MmLayerRow
            {
                Ctrl = MpI64(e), Layer = MpI32(e + 0x18), Weight = MpF32(e + 0x1C), Speed = MpF32(e + 0x20), Trans = MpF32(e + 0x288),
            };
            MmState(e + MmStateOff0, r.Src);
            MmState(e + MmStateOff1, r.Dst);
            rows.Add(r);
        }
        err = $"rig entity {MpEntS(rig)} via {how}";
        return rows;
    }

    private static void MmState(long a, MmStateRow s)
    {
        s.Id = (uint)MpI32(a);
        s.Norm = BitConverter.Int64BitsToDouble(MpI64(a + 8));
        s.End = MpF32(a + 0x10);
        s.Fade = MpF32(a + 0x14);
        s.Mask = MpI32(a + 0x18);
        s.State = MpI64(a + 0x28);
        s.Clip0 = MpI64(a + 0x30);
        s.Clip1 = MpI64(a + 0x38);
    }

    // ── ctrl ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MmCtrlCmd(int slot)
    {
        var t = MmResolve(slot);
        if (t == null || t.HeadUid == 0) { if (t != null) MmLine("ctrl: head uid not found"); return; }
        MmRigFor(t.HeadUid);   // bone names for the mask hashes (cached)
        var rows = MmReadLayers(t.HeadUid, out var how);
        long ctrl = 0;
        if (rows == null) MmLine($"ctrl: layer buffer not read — {how}");
        else
        {
            MmLine($"ctrl {t.Who} head uid={t.HeadUid}: {rows.Count} layer elements ({how})");
            foreach (var r in rows) if (r.Ctrl != 0) { ctrl = r.Ctrl; break; }
        }
        MmCtrlMapList(ctrl);
        if (ctrl == 0) { MmLine("ctrl: no ControllerBlob pointer for the head"); return; }
        var b = MmBlobCopy(ctrl, "ControllerBlob");
        if (b == null) return;
        if (!ApBArr(b, 0, 8, out var ls, out var ln) || !ApBArr(b, 8, 0xC, out var ms, out var mn)) { MmLine("ctrl: blob arrays out of bounds"); return; }
        MmLine($"ControllerBlob 0x{ctrl:X}: {ln} layers, {mn} avatar masks, {b.Length} bytes");
        for (int l = 0; l < ln && l < 32; l++)
        {
            int mask = BitConverter.ToInt32(b, ls + l * 8), mode = BitConverter.ToInt32(b, ls + l * 8 + 4);
            int nb = mask >= 0 && mask < mn && ApBArr(b, ms + mask * 0xC, 16, out _, out var cnt) ? cnt : -1;
            MmLine($"  layer {l}: avatarMaskIndex={mask} blendingMode={mode}{(mode == 0 ? " Override" : mode == 1 ? " Additive" : " ?")}" +
                   $"{(nb >= 0 ? $" mask bones={nb}" : "")}{(l == 6 ? "   ← mouth (manual 3+3, inferred)" : "")}");
        }
        foreach (int l in new[] { 6, 3 })
        {
            if (l >= ln) { MmLine($"  mask of layer {l}: no such layer"); continue; }
            int mask = BitConverter.ToInt32(b, ls + l * 8);
            if (mask < 0 || mask >= mn) { MmLine($"  mask of layer {l}: index {mask} = none (all bones)"); continue; }
            int mo = ms + mask * 0xC;
            if (!ApBArr(b, mo, 16, out var hs, out var hn)) { MmLine($"  mask {mask}: hashes out of bounds"); continue; }
            MmLine($"  mask {mask} (layer {l}): {hn} bones, humanBodyPartsAvatarMask=0x{BitConverter.ToUInt32(b, mo + 8):X}");
            for (int h = 0; h < hn; h++) { var hex = ApHex(b, hs + h * 16, 16); MmLine($"    {hex} {MmBoneName(hex)}"); }
        }
    }

    // Every ctrlBlobPtrMap entry (key, ptr, layer count); the head's own pointer marked.
    private unsafe void MmCtrlMapList(long headCtrl)
    {
        try
        {
            byte* fld = stackalloc byte[16];
            if (!ApStaticFieldRaw("resourceDataPtr_", fld, 8)) { MmLine("ctrlBlobPtrMap: resourceDataPtr_ unreadable"); return; }
            long res = (long)*(IntPtr*)fld;
            if (res == 0 || (res & 7) != 0 || !MpReadable(res + 0x30, 8)) { MmLine($"ctrlBlobPtrMap: resourceDataPtr_ 0x{res:X} bad"); return; }
            var m = ApMapRead((IntPtr)MpI64(res + 0x30), 16, ApVebpSz, "ctrlBlobPtrMap");
            if (m == null) { MmLine("ctrlBlobPtrMap: map header failed its checks"); return; }
            MmLine($"ctrlBlobPtrMap: {m.Used.Count} controller blobs");
            foreach (var idx in m.Used)
            {
                long p = BitConverter.ToInt64(m.Vals, idx * ApVebpSz);
                int layers = p != 0 && MpReadable(p, 8) ? MpI32(p + 4) : -1;
                MmLine($"  {ApHex(m.Keys, idx * 16, 16)} ptr=0x{p:X} layers={layers}{(p == headCtrl && p != 0 ? "   ← the head's" : "")}");
            }
        }
        catch (Exception ex) { MmLine($"ctrlBlobPtrMap: {ApMsg(ex)}"); }
    }

    // Header-gated (ValidationPtr == root, sane Length, VirtualQuery'd) copy of any blob root.
    private byte[]? MmBlobCopy(long root, string tag)
    {
        if (root == 0 || (root & 7) != 0 || !MpReadable(root - 32, 32)) { MmLine($"{tag}: root 0x{root:X} null/misaligned/unreadable"); return null; }
        long valid = MpI64(root - 32);
        int len = MpI32(root - 24);
        if (valid != root || len < 16 || len > 16 << 20 || !MpReadable(root, len))
        { MmLine($"{tag}: header gate failed (ValidationPtr 0x{valid:X} {(valid == root ? "== root" : "!= root")}, Length {len})"); return null; }
        var b = new byte[len];
        Marshal.Copy((IntPtr)root, b, 0, len);
        return b;
    }

    // ── state ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MmStateCmd(int slot)
    {
        MmLine(_mmClip == null
            ? $"probe: idle{(_mmAfter != null ? $" (waiting for clip loads: {_mmWhat})" : "")}"
            : $"probe: PLAYING '{_mmDesc}' on {(_mmSlot >= 0 && _mmSlot < MpSlotNames.Length ? MpSlotNames[_mmSlot] : "?")} head uid={_mmUid} " +
              $"layer={_mmLayer} w={MmF(_mmW)} normT={MmF(_mmNorm)} fade={MmF(_mmFade)} root=0x{(long)_mmClip.Root:X} frames={_mmFrames} errs={_mmErrs}" +
              $"{(_mmLastErr.Length > 0 ? " last error: " + _mmLastErr : "")}");
        var t = MmResolve(slot);
        if (t == null || t.HeadUid == 0) return;
        try
        {
            var ecs = ApCastIfRuntime(t.Hc, "Panda.ZGame.ECSAnimHeadComp");
            var ctrl = ecs == null ? null : ApGet(ecs, "controller_");
            if (ctrl != null)
            {
                var sb = new StringBuilder();
                if (ApGet(ctrl, "curManualClips_") is { } arr && ApGet(arr, "Length") is int n)
                    for (int i = 0; i < n; i++) sb.Append(' ').Append(i).Append('=').Append(ApListItem(arr, i)?.ToString() ?? "-");
                MmLine($"head controller: curLipClip_={ApGet(ctrl, "curLipClip_") ?? "-"} curManualClips_:{sb}");
            }
        }
        catch (Exception ex) { MmLine($"head controller read failed {ApMsg(ex)}"); }
        var rows = MmReadLayers(t.HeadUid, out var how);
        if (rows == null) { MmLine($"layers: not read — {how}"); return; }
        long ours = _mmClip == null ? -1 : (long)_mmClip.Root;
        MmLine($"layers {t.Who} head uid={t.HeadUid} ({how}) — clip0? = first qword of clipPtrs (layout unverified)");
        foreach (var r in rows)
            MmLine($"  L{r.Layer}: w={MmF(r.Weight)} speed={MmF(r.Speed)} trans={MmF(r.Trans)} " +
                   $"src[id={r.Src.Id} norm={MmF(r.Src.Norm)} end={MmF(r.Src.End)} fade={MmF(r.Src.Fade)} mask={r.Src.Mask} state=0x{r.Src.State:X} clip0?=0x{r.Src.Clip0:X}{(r.Src.Clip0 == ours ? " OURS" : "")} +8=0x{r.Src.Clip1:X}] " +
                   $"dst[id={r.Dst.Id} norm={MmF(r.Dst.Norm)} mask={r.Dst.Mask} clip0?=0x{r.Dst.Clip0:X}{(r.Dst.Clip0 == ours ? " OURS" : "")}]");
    }

    // Il2Cpp array element (string[] → Il2CppStringArray indexer). Cold.
    private static object? ApListItem(object arr, int i)
    {
        var p = arr.GetType().GetProperty("Item");
        return p?.GetValue(arr, new object[] { i });
    }
}
