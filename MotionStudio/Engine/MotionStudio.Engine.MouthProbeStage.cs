using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio;

// `mpmouth stage` (probe header: Engine.MouthProbe.cs; Developer Mode gated like every mpmouth command). Answers "does
// anything we made still play after Stop?" (bug 2026-12-02, cloned players kept dancing): lists You, every model in the
// registry (MotionStudio.Made.cs — copies, clone helpers / ECS clones, monsters, probe ghosts), and any stage dancer the
// registry somehow lacks, each with uid, who holds it ("in list" — NO = an orphan Stop can't reach), the dancer's
// Laid / Driven / clip, our per-layer record (MsLaidOn) and the BODY rig's animator layers read raw (MmReadLayers, the
// `mpmouth state` reader pointed at the body uid): weight, speed, src/dst state id, normT, first clip pointer (layout
// unverified, compared with every clip blob we hold → "OURS <name>" if we made it,
// "HELD <name>" if it is a game clip we hold). After a good Stop a clone's L0 src clip0 should NOT
// be one of ours. The last recycled models are listed too, with how many render entities still carry their uid (> 0 =
// the recycle did not remove the ECS model). Cold, one command; reflection + raw ECS reads are fine here.
internal sealed partial class MotionStudio
{
    private void MmStageCmd()
    {
        MmLine($"stage: state={_mpState} driving={_mpDriving} layer={_mpPlayLayer} copies={_mpCopyCount} registry={_msMade.Count} " +
               $"recycled-kept={_msGone.Count} cloneJob={(_mpCloneJob == null ? "-" : _mpCloneJob.Match.Name + " @" + _mpCloneJob.Step)} " +
               $"monJob={(_mpMon == null ? "-" : _mpMon.Label + " @" + _mpMon.Step)} restore={(_msRestore == null ? "-" : _msRestore.Done ? "done" : "running")}");
        var roots = new Dictionary<long, string>();
        // OURS = a blob we created; HELD = a game clip we only hold a LoadClip ref on (base idles, face / mouth shapes) —
        // the game's own idle plays that same shared blob, so it must not read as ours (Stop take 3, .ReleaseIdle.cs).
        foreach (var kv in _apClips)
            if (kv.Value.Root != IntPtr.Zero) roots[(long)kv.Value.Root] = (kv.Value.FromLoad ? "HELD " : "OURS ") + kv.Key;

        uint me = 0;
        try { me = ApPlayerEntity() == null ? 0 : ApResolveModel(clone: false)?.Uid ?? 0; } catch { }
        MmStageRow("You", me, "You", MpYou, roots);
        foreach (var m in _msMade)
        {
            if (m.Uid == 0) m.Uid = MsUidOf(m.Model);
            MmStageRow($"{m.What} ({MmKindName(m.Kind)}, {MmAgo(m.Born)} old)", m.Uid, MsMadeOwner(m) ?? "NO — ORPHAN", MmDancerOf(m.Model), roots);
        }
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Model: not null } d && MsMadeFind(d.Model) == null)
                MmStageRow($"{MpRowName(i)} (NOT in the registry)", d.Uid, MpSlotNames[i], d, roots);
        for (int i = _msGone.Count - 1; i >= 0; i--)
        {
            var g = _msGone[i];
            MmLine($"recycled {MmAgo(g.GoneAt)} ago: {g.What} uid={g.Uid} — render entities still carrying that uid: {MmUidEntities(g.Uid)}");
        }
    }

    private void MmStageRow(string what, uint uid, string owner, MpDancer? d, Dictionary<long, string> roots)
    {
        MmLine($"{what}: uid={uid} in list={owner} laid={(d == null ? "-" : d.Laid.ToString())} driven={(d == null ? "-" : d.Driven.ToString())} " +
               $"clip={d?.Clip?.Name ?? "-"} our layers={MsLaidOn(uid)}");
        if (uid == 0) { MmLine("  body layers: no uid (not loaded)"); return; }
        var rows = MmReadLayers(uid, out var how);
        if (rows == null) { MmLine($"  body layers: not read — {how}"); return; }
        MmLine($"  body layers ({how}):");
        foreach (var r in rows)
            MmLine($"  L{r.Layer}: w={MmF(r.Weight)} speed={MmF(r.Speed)} trans={MmF(r.Trans)} " +
                   $"src[id={r.Src.Id} norm={MmF(r.Src.Norm)} fade={MmF(r.Src.Fade)} clip0?=0x{r.Src.Clip0:X}{MmOurs(roots, r.Src.Clip0)}] " +
                   $"dst[id={r.Dst.Id} norm={MmF(r.Dst.Norm)} clip0?=0x{r.Dst.Clip0:X}{MmOurs(roots, r.Dst.Clip0)}]");
    }

    private static string MmOurs(Dictionary<long, string> roots, long p) =>
        p != 0 && roots.TryGetValue(p, out var n) ? " " + n : "";   // n = "OURS <name>" or "HELD <name>"

    private MpDancer? MmDancerOf(object model)
    {
        var p = MpPtrOf(model);
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Model: { } m } d && (ReferenceEquals(m, model) || (p != IntPtr.Zero && MpPtrOf(m) == p))) return d;
        return null;
    }

    private static string MmKindName(int kind) =>
        kind == MsMadePhoto ? "photo" : kind == MpGhostLuaKind ? "lua" : kind == MpGhostEcsKind ? "ecs" : "kind " + kind;

    private string MmAgo(float t) => (MpNow - t).ToString("0.0", CultureInfo.InvariantCulture) + " s";

    // Render entities whose ECSModelComponent.uid == uid (0 = the ECS model is gone). A uid the game re-used for a newer
    // model would also count — the registry rows above show whether a live model has it.
    private string MmUidEntities(uint uid)
    {
        if (uid == 0) return "- (uid never known)";
        var x = MpEcsOpen(out var err);
        if (x == null) return "? " + err;
        int n = 0;
        foreach (var c in MpQueryChunks(x, "ECSModel.ECSModelComponent"))
        {
            int cm = MpCol(x, c, "ECSModel.ECSModelComponent", 0x50);
            if (cm < 0) continue;
            for (int i = 0; i < c.Count; i++) if ((uint)MpI32(MpAddr(c, cm, i)) == uid) n++;
        }
        foreach (var m in _msMade) if (m.Uid == uid) return n.ToString(CultureInfo.InvariantCulture) + $" (uid re-used by live {m.What})";
        return n == 0 ? "0 (gone)" : n.ToString(CultureInfo.InvariantCulture) + " — STILL THERE (the recycle did not remove it)";
    }
}
