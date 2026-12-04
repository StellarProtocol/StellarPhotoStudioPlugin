using System;
using System.Collections.Generic;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio blob shadow — the COLD half (MotionStudio.BlobShadow.cs has the why + the per-frame half): dancer → its
// blob Transform (ZModel.ShadowComp.simpleShadowTransform_) and its hip pose source (rig entity, Hip_J → root bone chain,
// world path). Runs at bind / rebind (≤ 1/s: first laid dancer, a dancer added / removed, pose lost for BsMissRebind
// frames) and the 1 Hz blob refresh only — reflection and allocation are fine here.
//
// Dancer → rig: render entities ECSModelComponent{uid @0} + AnimatedSkinnedMeshComponent{animatedRigEntity @0} (the
// ClothColliders / HairSmooth route), all dancers in ONE chunk walk. World path + bone indices: MotionStudio.TrueWorld.cs
// (MpTwForRig) — run once per dancer per rig, kept across rebinds while the rig entity stays the same.
internal sealed partial class MotionStudio
{
    private bool BsReady()
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Driven: true, Laid: true } d && d.Uid != 0) return true;
        return false;
    }

    private void BsBind()
    {
        var x = MpEcsOpen(out var err);
        if (x == null) { BsBindFailed("ECS open failed: " + err); return; }

        // 1. driven dancers whose first pose is in (model loaded), by uid.
        var byUid = new Dictionary<uint, MpDancer>();
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Driven: true, Laid: true } d && d.Uid != 0) byUid[d.Uid] = d;
        if (byUid.Count == 0) { BsBindFailed("no driven dancer with an ECS uid"); return; }

        // 2. their rig entities, one walk.
        var rigOf = new Dictionary<uint, long>();
        foreach (var c in MpQueryChunks(x, "ECSModel.ECSModelComponent"))
        {
            int cm = MpCol(x, c, "ECSModel.ECSModelComponent", 0x50), cs = MpCol(x, c, "ECSModel.AnimatedSkinnedMeshComponent", 0x28);
            if (cm < 0 || cs < 0) continue;
            for (int i = 0; i < c.Count; i++)
            {
                uint uid = (uint)MpI32(MpAddr(c, cm, i));
                if (byUid.ContainsKey(uid) && !rigOf.ContainsKey(uid)) rigOf[uid] = MpEnt(MpAddr(c, cs, i));
            }
        }

        // 3. the RuntimeAnimationData singleton (bone buffers + offset map).
        long rad = 0;
        foreach (var c in MpQueryChunks(x, "ECSModel.RuntimeAnimationData"))
        {
            int col = MpCol(x, c, "ECSModel.RuntimeAnimationData", MpCcRadSz);
            if (col >= 0 && c.Count > 0) { rad = MpAddr(c, col, 0); break; }
        }
        if (rad == 0) { BsBindFailed("RuntimeAnimationData not found " + x.LastErr); return; }

        // 4. per dancer: blob + pose source (an entry whose dancer and rig are unchanged keeps its path — no re-read).
        var next = new List<BsEntry>();
        int noRig = 0, noHip = 0, noBlob = 0;
        string how = "", why = "";
        foreach (var d in byUid.Values)
        {
            var model = d.IsYou ? MpPlayerModel() : d.Model;
            if (model == null || !rigOf.TryGetValue(d.Uid, out long rig) || rig == 0) { noRig++; continue; }
            BsEntry? e = null;
            foreach (var o in _bsAll) if (ReferenceEquals(o.D, d) && !o.Gone) { e = o; break; }
            e ??= new BsEntry { D = d };
            if (e.Rig != rig)
            {
                var t = MpTwForRig(x, rig, model, out var w);
                int hipIdx = t == null ? -1 : MpTwIdx(t.Rig, "Hip_J");
                if (t == null || hipIdx < 0 || BsChain(t, hipIdx) is not { } chain)
                {
                    noHip++;   // no pose / no hip (partial-body monster): its blob is left where the game put it
                    if (why.Length == 0) why = $"{BsName(d)}: {(t == null ? w : hipIdx < 0 ? "no Hip_J in the rig" : "hip chain too long")}";
                    if (e.S != null) BsRestoreOne(e.S);
                    continue;
                }
                e.Rig = rig; e.Count = t.Rig.Count; e.Chain = chain; e.Parent = t.Parent; e.Slot = -1; e.Miss = 0;
                if (how.Length == 0) how = t.How;
            }
            BsResolveBlob(e, model);
            if (e.S == null) noBlob++;   // kept: the 1 Hz refresh adopts a blob that loads later
            next.Add(e);
        }

        // Entries no longer bound (dancer gone / no pose now): originals back.
        foreach (var o in _bsAll)
            if (!next.Contains(o) && o.S != null) BsRestoreOne(o.S);
        _bsAll.Clear();
        _bsAll.AddRange(next);
        _bsRad = rad;
        _bsMap = _bsList = 0; _bsMapOk = _bsBonesOk = false;   // re-validated on the next frame
        _bsLaid = HsLaidCount();
        bool rebind = _bsBound;
        _bsBound = true; _bsLost = false;
        // A dancer whose pose isn't readable yet right after landing: retried a few times (≤ 1/s), then left alone.
        if (noRig + noHip > 0 && ++_bsBindTries < HsMaxBindTries) _bsLost = true;
        else if (noRig + noHip == 0) _bsBindTries = 0;
        if (rebind) _bsRebinds++;
        int moving = 0;
        foreach (var e in next) if (e.S != null) moving++;
        if (!_bsLogged)
        {
            _bsLogged = true;
            _services.Log.Info($"[BlobShadow] on {moving} dancers");
        }
        MsInfo($"[BlobShadow] bound {next.Count}/{byUid.Count} dancers: blob {moving}, no blob {noBlob}, no rig {noRig}, no hip {noHip}" +
               $"{(how.Length > 0 ? "; path " + how : "")}{(why.Length > 0 ? "; " + why : "")}{(rebind ? $" (rebind {_bsRebinds})" : "")}");
    }

    private string BsName(MpDancer d)
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (ReferenceEquals(_mpDancers[i], d)) return MpRowName(i);
        return "a dancer";
    }

    private void BsBindFailed(string why)
    {
        _bsBindTries++;
        _bsBound = false;
        _bsFailWhy = why;
    }

    // Hip_J … rig root, as bone indices (FK order = reversed). null = a broken / over-long parent chain.
    private static int[]? BsChain(MpTw t, int hip)
    {
        var list = new List<int>();
        for (int j = hip; j >= 0; j = t.Rig.Parent[j])
        {
            if (j >= t.Rig.Count || list.Count == BsMaxBones) return null;
            list.Add(j);
        }
        return list.ToArray();
    }

    // The model's ShadowComp + its current blob. The comp is re-read each bind (a model reload gives a new one); a blob
    // seen for the first time this Play has its local position captured as the original.
    private void BsResolveBlob(BsEntry e, object model)
    {
        try
        {
            var sc = ApGet(model, "ShadowComp");
            IntPtr scPtr = sc == null ? IntPtr.Zero : MpPtrOf(sc);
            if (scPtr != e.ScPtr)
            {
                if (e.S != null) BsRestoreOne(e.S);
                e.Sc = scPtr == IntPtr.Zero ? null : sc;
                e.ScPtr = scPtr;
                e.T = null; e.TPtr = IntPtr.Zero; e.S = null;
            }
            BsAdoptBlob(e);
        }
        catch (Exception ex) { MsInfo($"[BlobShadow] {BsName(e.D)}: ShadowComp read failed: {ApMsg(ex)}"); }
    }

    private void BsAdoptBlob(BsEntry e)
    {
        if (e.Sc == null) return;
        var t = ApGet(e.Sc, "simpleShadowTransform_") as Transform;
        if (t == null) return;                       // Unity null: none (shadow-map level) or destroyed
        IntPtr p = t.Pointer;
        if (p == IntPtr.Zero || p == e.TPtr) return;
        if (e.S != null) BsRestoreOne(e.S);         // a different blob than the one we had
        if (!_bsState.TryGetValue(p, out var s))
        {
            s = new BsState { T = t, Orig = t.localPosition };
            s.Last = s.Orig;
            _bsState[p] = s;
        }
        e.T = t; e.TPtr = p; e.S = s;
    }

    // 1 Hz: entries still without a blob (loaded late, or swapped by a LOD change) try again. Reflection, cold.
    private void BsRefreshBlobs()
    {
        foreach (var e in _bsAll)
        {
            if (e.Gone || e.S != null || e.Rig == 0) continue;
            try { BsAdoptBlob(e); } catch { }
        }
    }
}
