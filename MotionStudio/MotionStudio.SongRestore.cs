using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — saved LINE-UP (user decisions 2026-12-02). Save setup also writes WHO each dancer is ("source": you /
// copy / player {charId, name} / monster {modelId, name}) and WHERE it stands ("place": Side / Forward / Height / Turn
// relative to YOUR spot + facing at save time). "Use this song" on such a setup rebuilds the line-up (plan: the pure
// Songs/SongRestore.cs):
//   - the stage already IS that line-up (same kinds + charIds / model ids, same order) → nothing is removed or re-fetched;
//     files + places are applied to the dancers on stage;
//   - otherwise every copy goes (Clear), then the saved list is re-made IN ORDER, one add at a time: a copy = Add copy
//     here (instant), a player = a framework summon by charId (.Summon.cs), a monster = the Add monster job (.Monster.cs).
//     Each dancer gets its saved dance + layers and its place the moment it lands; a photo copy that is still loading gets
//     its place written again once ready. The players' summons are STARTED EARLY (MsPreFill, MsPreWindow loading at
//     once, saved order) right at their saved place, so when the queue reaches a player it is usually Ready and lands at
//     once (the queue claims it; stage order = saved order). A started summon that fails before its turn fails its step.
//   - place: anchor = YOUR spot + facing when Use this song was clicked (captured once, so walking during the rebuild
//     doesn't bend the formation), the saved offsets on top = Place mode's anchor ⊕ offsets (the card's move icon shows
//     it as moved; Reset puts it on your spot).
//   - a player / monster that can't be re-made (fetch fails / times out, model doesn't load, nothing valid was saved) is
//     NOT replaced by a copy of you (user rule: "only spawn my own copy when there is no data saved"): the add's own
//     failure handling runs (models recycled, no row), the header shows "Couldn't load <names>" (ms.err.couldntLoad) and
//     the rest of the list continues. Old setups (no source anywhere) keep the old path: copies of you.
// Cancelled (pending queue dropped + the restore's own add in flight recycled) by: Use this song again, another song
// picked, Clear, Stop / Cancel, logout, dispose. The queue moves on the add jobs' own answers (MsRestoreDone, called from
// MsSumInsert / MsSumFail / MpmAdded / MpmFailed / MpmCantDance) and the add chain's poll (30 Hz from the frame hook while
// the rebuild runs, MotionStudio.FastPoll.cs).
internal sealed partial class MotionStudio
{
    private const float MsRestWaitSec = 60f;    // a step that can't start yet (stage loading, another add, loading screen)
    private const float MsRestReadySec = 30f;   // photo copies still loading: their place is re-written when ready
    private const int MsPreWindow = 4;          // saved players' summons LOADING at once (started early, saved order)

    private sealed class MsRestore
    {
        public MsSong Song = null!;
        public List<MpFile> Src = null!;            // the plan's file list (MsPlanSources)
        public SongPlan Plan = null!;
        public List<RestoreStep> Steps = null!;
        public int Next;                            // next step to start
        public RestoreStep? Cur;                    // player / monster add in flight
        public object? CurKey;                      // its MsSumAdd / MpmBody (the job answers by reference)
        public int CurSlot = MsRestPending;         // the answer: slot it landed in, −1 = failed
        public float WaitUntil;
        public bool HaveAnchor, Done;
        public V3 Anchor;
        public double AnchorYaw;
        public float ReadyUntil;
        public int Landed, Short;
        public readonly List<string> Failed = new();
        public readonly List<MpDancer> PlaceOnReady = new();
        public int PreNext;                         // next step to consider for an early summon (MsPreFill)
        public readonly HashSet<RestoreStep> PreFailed = new();   // early summons that failed before their turn
        public float StartedAt;                     // the "done … in T ms" line
    }

    private const int MsRestPending = int.MinValue;
    private MsRestore? _msRestore;
    private bool _msRestPump;

    // ── start (MsUseSong, a setup with sources) ───────────────────────────────────────────────────────────────────
    private void MsRestoreStart(MsSong s, List<MpFile> src, SongPlan plan, MsUseResult res)
    {
        var steps = SongRestore.Steps(s.Doc.Setup!, plan.Dancers.Count);
        var r = new MsRestore { Song = s, Src = src, Plan = plan, Steps = steps, WaitUntil = MpNow + MsRestWaitSec, StartedAt = MpNow };
        if (MpPlayerSpot(out var pos, out var rot, out _))
        {
            r.HaveAnchor = true;
            r.Anchor = new V3(pos.x, pos.y, pos.z);
            r.AnchorYaw = MpYawDeg(rot);
        }
        var stage = new List<StageSource>(_mpCopyCount);
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i] is { } d) stage.Add(MsStageSource(d));
        bool keep = _msSumAdds.Count == 0 && !MpMonBusy && SongRestore.StageMatches(stage, steps);
        if (plan.Dancers.Count > 0) MsApplyPlanned(0, plan.Dancers[0], src);   // You
        res.Positions = plan.Dancers.Count;
        for (int k = 0; k < plan.Dancers.Count; k++)
        {
            if (plan.Dancers[k].Dance >= 0) res.DanceSlots.Add(k);
            if (plan.Dancers[k].Layers.Count > 0) res.LayeredSlots++;
        }
        if (keep)
        {
            // Same line-up already on stage: files + places only (no re-fetch).
            for (int k = 0; k < steps.Count; k++)
            {
                MsApplyPlanned(k + 1, plan.Dancers[steps[k].Pos], src);
                if (MpDancerAt(k + 1) is { } d) MsRestorePlace(r, d, steps[k].Place);
            }
            MsInfo($"[MpStage] song setup: the stage already is the saved line-up ({steps.Count} beside you) — files + places applied");
            return;
        }
        if (_mpCopyCount > 0 || _msSumAdds.Count > 0 || MpMonBusy) MpRemoveAllCopies();
        MsSumCancelAll("song setup");   // a window add the Clear left (only window adds are cancelled there) goes too
        MsOrphanSweep("song setup");   // nothing we made may stay behind the rebuilt line-up (MotionStudio.Made.cs)
        res.CopiesAdded = steps.Count;   // queued (the log line)
        _msRestore = r;
        MsInfo($"[MpStage] song setup: rebuilding {steps.Count} dancer(s) beside you" + (r.HaveAnchor ? "" : " (your position isn't readable: no placement)"));
        MsPreFill(r);      // the saved players' summons started up front, MsPreWindow loading at a time
        MsRestorePump();
        MsFastSync();      // the rebuild's waits checked at 30 Hz from the frame hook (.FastPoll.cs)
    }

    // ── the queue ─────────────────────────────────────────────────────────────────────────────────────────────────
    private void MsRestorePump()
    {
        var r = _msRestore;
        if (r == null || r.Done || _msRestPump) return;
        _msRestPump = true;
        try
        {
            while (_msRestore == r && !r.Done)
            {
                if (r.Cur != null)
                {
                    if (r.CurSlot == MsRestPending)
                    {
                        if (MsRestoreJobAlive(r)) return;   // the job answers through MsRestoreDone
                        r.CurSlot = -1;                     // gone without an answer (cancelled elsewhere)
                    }
                    var st = r.Cur;
                    int slot = r.CurSlot;
                    r.Cur = null; r.CurKey = null; r.CurSlot = MsRestPending;
                    if (slot >= 1 && MpDancerAt(slot) != null) MsRestoreLand(r, st, slot);
                    else MsRestoreFail(r, st, "the add failed");
                    continue;
                }
                if (r.Next >= r.Steps.Count) { MsRestoreFinish(r); return; }
                var next = r.Steps[r.Next];
                if (!next.Valid)
                {
                    r.Next++;
                    MsRestoreFail(r, next, "nothing usable was saved for it");
                    continue;
                }
                if (!MsRestoreCanStart(next, out bool never))
                {
                    if (!never && MpNow <= r.WaitUntil) return;   // try again on the next poll
                    r.Next++;
                    r.WaitUntil = MpNow + MsRestWaitSec;
                    MsRestoreFail(r, next, never ? "the stage is full" : $"couldn't start within {MsRestWaitSec:0} s");
                    continue;
                }
                r.Next++;
                r.WaitUntil = MpNow + MsRestWaitSec;
                MsRestoreBegin(r, next);
            }
        }
        finally { _msRestPump = false; }
    }

    private bool MsRestoreCanStart(RestoreStep st, out bool never)
    {
        never = _mpCopyCount >= MpMaxCopies || (st.Kind == RestoreKind.Copy && _mpCloneBlocked);
        if (never) return false;
        if (st.Kind == RestoreKind.Copy) return MpCanAddCopy;   // waits while the group loads / an add holds the last slot
        if (st.Kind == RestoreKind.Monster && MpmTagOf(st.ModelId) == MpmTag.Cant) { never = true; return false; }
        if (_mpState == MpState.Loading || !MpInWorld()) return false;
        // A player started early already holds its slot (MpStageUsed counts it): not counted twice.
        if (st.Kind == RestoreKind.Player) return MpStageUsed - (MsSumFor(st) != null ? 1 : 0) < MpMaxCopies;
        return !MpMonBusy && MpStageUsed < MpMaxCopies;
    }

    private void MsRestoreBegin(MsRestore r, RestoreStep st)
    {
        switch (st.Kind)
        {
            case RestoreKind.Copy:
            {
                int before = _mpCopyCount;
                MpAddCopy();   // where you stand; loads over the next ticks
                if (_mpCopyCount > before) MsRestoreLand(r, st, _mpCopyCount);
                else MsRestoreFail(r, st, "the game made no copy");
                return;
            }
            case RestoreKind.Player:
            {
                r.Cur = st; r.CurKey = null; r.CurSlot = MsRestPending;
                if (r.PreFailed.Remove(st)) { r.CurSlot = -1; return; }   // its early summon failed (logged then)
                var a = MsSumFor(st);   // started early (MsPreFill) — else now
                if (a == null)
                {
                    MsRestoreSpot(r, st, out var at, out var yaw);
                    a = MsSumStart(st.Name, SongRestore.CharIdOf(st.CharId), at, yaw);
                    if (a == null) { r.CurSlot = -1; return; }
                    a.Step = st;
                }
                a.Claimed = true;
                a.ClaimedAt = MpNow;
                r.CurKey = a;
                MsSumState(a);   // already Ready → lands now (MsRestoreDone records the slot); failed → −1
                return;
            }
            default:
            {
                if (_mpMon != null) MpMonClear("replaced by a saved song line-up");   // an `mpmon` model left standing
                var b = new MpmBody { ModelId = st.ModelId, Name = st.Name };
                r.Cur = st; r.CurKey = b; r.CurSlot = MsRestPending;
                _mpErr = "";
                if (MpMonStart(st.ModelId, null, lua: false, force: false, st.Name, b) == null && r.CurSlot == MsRestPending) r.CurSlot = -1;
                return;
            }
        }
    }

    private bool MsRestoreJobAlive(MsRestore r) => r.CurKey switch
    {
        MsSumAdd a => _msSumAdds.Contains(a),
        MpmBody b => _mpMon != null && ReferenceEquals(_mpMon.Body, b),
        _ => false,
    };

    // The add jobs' answers (MsSumInsert / MsSumFail / MpmAdded / MpmFailed / MpmCantDance): slot it landed in, −1 = failed.
    // Not ours (a window add, a probe) → ignored.
    private void MsRestoreDone(object key, int slot)
    {
        var r = _msRestore;
        if (r?.Cur == null || !ReferenceEquals(r.CurKey, key)) return;
        r.CurSlot = slot;
        MsRestorePump();   // no-op when called from inside the pump (it picks the answer up itself)
    }

    private void MsRestoreLand(MsRestore r, RestoreStep st, int slot)
    {
        var d = MpDancerAt(slot)!;
        MsApplyPlanned(slot, r.Plan.Dancers[st.Pos], r.Src);
        MsRestorePlace(r, d, st.Place);
        if (!d.Ready && r.HaveAnchor) { r.PlaceOnReady.Add(d); r.ReadyUntil = MpNow + MsRestReadySec; }
        r.Landed++;
        MsRestoreShowFailures(r);   // applying files clears the header error: keep "Couldn't load …" up
        MpStageLog($"song setup: {st.Kind} '{st.Name}' (saved position {st.Pos}) in as {MpSlotNames[slot]}" +
                   (st.Place != null ? string.Format(CultureInfo.InvariantCulture, " at side {0:0.##} m, forward {1:0.##} m, height {2:0.##} m, turn {3:0.#}°",
                       st.Place.Side, st.Place.Forward, st.Place.Height, st.Place.Turn) : ""));
    }

    private void MsRestoreFail(MsRestore r, RestoreStep st, string why)
    {
        MpStageLog($"song setup: {st.Kind} '{st.Name}' (saved position {st.Pos}) NOT loaded: {why}");
        MsSumDropStep(r, st, "not loaded");   // an early summon for a step that never started
        if (st.Kind == RestoreKind.Copy) { r.Short++; return; }   // Add copy here posted its own reason
        r.Failed.Add(st.Name);
        MsRestoreShowFailures(r);
    }

    private void MsRestoreShowFailures(MsRestore r)
    {
        if (r.Failed.Count > 0) MpFail("ms.err.couldntLoad", string.Join(", ", r.Failed));
    }

    private void MsRestoreFinish(MsRestore r)
    {
        r.Done = true;
        MsSumDropRestore("line-up done");   // normally none: every early summon was claimed or dropped with its step
        MpStageLog($"song setup: done — {r.Landed} of {r.Steps.Count} in" +
                   (r.Failed.Count > 0 ? $", couldn't load {string.Join(", ", r.Failed)}" : "") + (r.Short > 0 ? $", {r.Short} cop(ies) short" : "") +
                   $" — total {MsMs(MpNow - r.StartedAt)} ms");
        if (r.PlaceOnReady.Count == 0 && _msRestore == r) _msRestore = null;
        MpPartRecalc();
        MpStatusDirty();
    }

    // 4 Hz engine poll while a restore exists: start the next step when it can, re-place copies that turned ready.
    private void MsRestoreTick()
    {
        var r = _msRestore;
        if (r == null) return;
        if (!r.Done) MsPreFill(r);   // more early summons as loading ones land (cheap: a walk over ≤ 20 adds)
        MsRestorePump();
        if (r.PlaceOnReady.Count > 0)
        {
            for (int i = r.PlaceOnReady.Count - 1; i >= 0; i--)
            {
                var d = r.PlaceOnReady[i];
                if (d.Model == null) { r.PlaceOnReady.RemoveAt(i); continue; }   // removed meanwhile
                if (!d.Ready) continue;
                if (d.Place != null) { d.Place.Applied = false; MpPlaceApply(d); }   // the loaded model: write the place again
                r.PlaceOnReady.RemoveAt(i);
            }
            if (MpNow > r.ReadyUntil) r.PlaceOnReady.Clear();
        }
        if (r.Done && r.PlaceOnReady.Count == 0 && _msRestore == r) _msRestore = null;
    }

    /// <summary>Drop the pending queue and recycle the restore's own add in flight (a window add is left alone).</summary>
    private void MsRestoreCancel(string why)
    {
        var r = _msRestore;
        if (r == null) return;
        _msRestore = null;
        if (r.Cur != null && r.CurKey is MpmBody && MsRestoreJobAlive(r)) MpMonClear(why);
        MsSumDropRestore("cancelled: " + why);   // its summons, claimed or started early, are released
        if (!r.Done) MpStageLog($"song setup: cancelled ({why}) — {r.Landed} of {r.Steps.Count} in");
        MsOrphanSweep("song setup cancelled: " + why);   // an add answering after the cancel can't leave a model behind
        MpStatusDirty();
    }

    // ── players started early (the framework summons them in parallel; the queue claims each in saved order) ─────────
    // Start summons for the next saved players until MsPreWindow of this line-up's are LOADING (ready ones waiting for
    // their turn don't count). Each stands on its saved place from the start.
    private void MsPreFill(MsRestore r)
    {
        if (r.Done || _msRestore != r) return;
        if (r.PreNext < r.Next) r.PreNext = r.Next;   // steps already started use their own path
        int loading = 0;
        foreach (var a in _msSumAdds) if (a.Step != null && a.H.State == Stellar.Abstractions.Domain.SummonState.Loading) loading++;
        while (loading < MsPreWindow && r.PreNext < r.Steps.Count)
        {
            var st = r.Steps[r.PreNext++];
            if (st.Kind != RestoreKind.Player || !st.Valid || MsSumFor(st) != null) continue;
            MsRestoreSpot(r, st, out var at, out var yaw);
            var a = MsSumStart(st.Name, SongRestore.CharIdOf(st.CharId), at, yaw);
            if (a == null) { r.PreFailed.Add(st); continue; }   // refused (logged): that step fails when reached
            a.Step = st;
            loading++;
            MsSumState(a);   // failed on the spot → PreFailed
        }
    }

    private MsSumAdd? MsSumFor(RestoreStep st)
    {
        foreach (var a in _msSumAdds) if (ReferenceEquals(a.Step, st)) return a;
        return null;
    }

    // A step that won't be added (failed / skipped): its early summon goes.
    private void MsSumDropStep(MsRestore r, RestoreStep st, string why)
    {
        r.PreFailed.Remove(st);
        if (MsSumFor(st) is { } a) MsSumCancel(a, why);
    }

    // Every line-up summon not on the stage (done / cancelled).
    private void MsSumDropRestore(string why)
    {
        for (int i = _msSumAdds.Count - 1; i >= 0; i--)
            if (i < _msSumAdds.Count && _msSumAdds[i].Step != null) MsSumCancel(_msSumAdds[i], why);
    }

    // Where a saved player is summoned: the restore's anchor ⊕ its saved offsets (no anchor = where you stand now).
    private static void MsRestoreSpot(MsRestore r, RestoreStep st, out Stellar.Abstractions.Domain.Position3D? at, out float? yaw)
    {
        at = null;
        yaw = null;
        if (!r.HaveAnchor) return;
        SongRestore.WorldAt(r.Anchor, r.AnchorYaw, st.Place, out var p, out double y);
        at = new Stellar.Abstractions.Domain.Position3D((float)p.X, (float)p.Y, (float)p.Z);
        yaw = (float)y;
    }

    // ── shared by both paths ──────────────────────────────────────────────────────────────────────────────────────
    // A planned position's dance + layers onto a stage slot. Files are re-found by path when a Refresh replaced the
    // listing since the plan was made (the restore can run for a while).
    private void MsApplyPlanned(int slot, PlanDancer pd, List<MpFile> src)
    {
        var d = MpDancerAt(slot);
        if (d == null) return;
        MsSetDance(slot, pd.Dance >= 0 ? MsLiveFile(src[pd.Dance]) : null);
        d.Layers.Clear();
        foreach (int li in pd.Layers)
        {
            var f = MsLiveFile(src[li]);
            if (f != null && d.Layers.Count < MsMaxLayers && _mpFiles.Contains(f) && f.Kind != VmdKind.Camera) d.Layers.Add(f);
        }
        MsDancerFilesChanged(d);
    }

    private MpFile? MsLiveFile(MpFile f) => _mpFiles.Contains(f) ? f : MsFileByPath(f.Path);

    // Place a dancer: anchor = your spot at load, the saved offsets on top (none saved = on your spot, your facing).
    private void MsRestorePlace(MsRestore r, MpDancer d, SongPlace? sp)
    {
        if (!r.HaveAnchor || d.Model == null) return;
        var p = MpPlaceOf(d);
        p.HasAnchor = true;
        p.Anchor = r.Anchor;
        p.AnchorYaw = r.AnchorYaw;
        if (sp != null) SongRestore.ToOffsets(sp, out p.Side, out p.Fwd, out p.Up, out p.Turn);
        else p.Side = p.Fwd = p.Up = p.Turn = 0;
        p.Applied = false;   // write it (no cloth reset: the copy was just made / is jumping into the formation once)
        MpPlaceApply(d);
        if (d == _plD) _plShDirty = true;
    }

    // ── save (MsSaveSetup) ────────────────────────────────────────────────────────────────────────────────────────
    private static StageSource MsStageSource(MpDancer d) =>
        d.IsYou ? new StageSource(RestoreKind.You)
        : d.Ghost == 0 ? new StageSource(RestoreKind.Copy)
        : d.IsMonster ? new StageSource(RestoreKind.Monster, ModelId: d.SrcModelId)
        : new StageSource(RestoreKind.Player, d.SrcCharId);   // a probe ghost has no charId → saved, but can't be re-made

    private static SongSource MsSourceOf(MpDancer d)
    {
        var s = MsStageSource(d);
        return SongRestore.Source(s.Kind, s.CharId, s.ModelId, d.Label);
    }

    // Where a dancer stands relative to you (cold: Save setup). Place mode's last write when it has one, else the model.
    private static SongPlace? MsPlaceOf(MpDancer d, bool haveYou, V3 you, double youYaw)
    {
        if (!haveYou || d.IsYou || d.Model == null) return null;
        V3 pos;
        double yaw;
        if (d.Place is { HasAnchor: true, Applied: true } p) { pos = p.LastPos; yaw = p.LastYaw; }
        else
        {
            try
            {
                if (ApCall(d.Model, "GetAttrGoPosition") is not Vector3 v || ApCall(d.Model, "GetAttrGoRotation") is not Quaternion q) return null;
                pos = new V3(v.x, v.y, v.z);
                yaw = MpYawDeg(q);
            }
            catch { return null; }
        }
        return SongRestore.ToPlace(you, youYaw, pos, yaw);
    }
}
