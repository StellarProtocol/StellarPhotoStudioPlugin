using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio;

// Raw read of a model's animator layers — READ-ONLY raw ECS, through MotionStudio.EcsRaw.cs. Used by Stop's verify-after-
// release (MotionStudio.StopVerify.cs) and the idle hand-back (MotionStudio.ReleaseIdle.cs MpL0Clip) to see which clip a
// body's L0 is really playing. Born as the `mpmouth state` / `stage` reader of the (removed) mouth dev probe.
//   uid → render entities with ECSModelComponent.uid == uid → AnimatedSkinnedMeshComponent.animatedRigEntity (the cloth
//   route, MpCcRigByUid) → that entity's DynamicBuffer<AnimatorControllerLayerComponent> (dump.cs release_4.7 1435325):
//   ctrlPtr (VersionedExternalBlobPtr<ControllerBlob> {void* ptr@0, Version@8, VersionPtr@0x10}) @0 · layerIndex @0x18 ·
//   weight @0x1C · speed @0x20 · srcState @0x28 · dstState @0x158 · transitionDuration @0x288 → element 0x290 (0x28C
//   rounded to 8). RuntimeStateData (1435272, 0x130): stateID @0 · double normalizedDuration @8 · normalizedEndTime @0x10 ·
//   fadeDuration @0x14 · overrideAvatarMaskIndex @0x18 · statePtr @0x28 · clipPtrs @0x30 (FixedPtrArray256: the first
//   qword = a clip blob ROOT, verified live by matching our own clip roots; the second = a blend state's 2nd clip, if any).
// Cold only (a Stop / let-go and its one delayed re-check): allocates a small row list per call.
internal sealed partial class MotionStudio
{
    private const int MsLayerSz = 0x290, MsStateOff0 = 0x28, MsStateOff1 = 0x158;

    private sealed class MsLayerRow
    {
        public int Layer;
        public float Weight, Speed, Trans;
        public long Ctrl;
        public readonly MsStateRow Src = new(), Dst = new();
    }

    private sealed class MsStateRow { public uint Id; public double Norm; public float End, Fade; public int Mask; public long State, Clip0, Clip1; }

    private List<MsLayerRow>? MsReadLayers(uint uid, out string err)
    {
        err = "";
        var x = MpEcsOpen(out err);
        if (x == null) return null;
        MpCompleteFor(x, "ECSModel.AnimatorControllerLayerComponent");   // no animation job writes the buffer while we copy
        long rig = MpCcRigByUid(x, uid, out var how);
        if (rig == 0) { err = $"no rig entity for uid {uid} ({how}) {x.LastErr}"; return null; }
        var loc = MpLocate(x, rig);
        if (loc == null) { err = $"rig entity {MpEntS(rig)} not located {x.LastErr}"; return null; }
        var (c, i) = loc.Value;
        int col = MpCol(x, c, "ECSModel.AnimatorControllerLayerComponent", MsLayerSz, buffer: true);
        if (col < 0) { err = $"rig entity {MpEntS(rig)} has no AnimatorControllerLayerComponent buffer (elem 0x{MsLayerSz:X}) {x.LastErr}"; return null; }
        var (data, len) = MpBufAt(MpAddr(c, col, i), MsLayerSz);
        if (data == 0) { err = $"layer buffer empty/unreadable on {MpEntS(rig)}"; return null; }
        var rows = new List<MsLayerRow>(len);
        for (int k = 0; k < len; k++)
        {
            long e = data + (long)k * MsLayerSz;
            var r = new MsLayerRow
            {
                Ctrl = MpI64(e), Layer = MpI32(e + 0x18), Weight = MpF32(e + 0x1C), Speed = MpF32(e + 0x20), Trans = MpF32(e + 0x288),
            };
            MsReadState(e + MsStateOff0, r.Src);
            MsReadState(e + MsStateOff1, r.Dst);
            rows.Add(r);
        }
        err = $"rig entity {MpEntS(rig)} via {how}";
        return rows;
    }

    private static void MsReadState(long a, MsStateRow s)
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
}
