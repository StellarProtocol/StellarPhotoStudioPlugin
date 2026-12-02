using System;
using System.Globalization;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — "Clone player" add job (approved addendum CLONE PLAYER, 2026-11-18): a player who isn't nearby becomes a
// normal copy row (name label, motion dropdown, pin, ✕; counts toward the 20 slots), weapon always hidden. Window =
// MotionStudio.CloneWindow.cs, Lua side = .GhostLua.cs, visibility + weapon = .CloneShow.cs. The chain is the one
// validated in-game with the probe (11-18 17:20: find → ghost → ECS clone → show → play, SugarMahiru danced in sync):
//   1 Fetch   AsyncGetSocialData(charId) + GenModelByLuaSocialData → the classic ZModelHuman "helper" (layer 30, never
//             drawn), placed where you stood at the click.
//   2 Helper  wait until it is Loaded (LoadErr = fail).
//   3 Clone   ZModelManager.CloneModel(helper, …, creator ECS) → the ECS twin, placed where you stood; wait until it has an
//             ECSUid, a mesh and Hip_J (MpTargetReady, the photo copies' test).
//   4 Insert  recycle the helper at once (RecycleModelByLua — it is never left alive; `mpclone steps` bit 32 keeps it for a
//             test), add the clone as copy N with the You row's motion (or Stand still) and its name as the label, place
//             it again, run the visibility pass on it immediately (layer 10 + masks, weapon INVISIBLE last), and let the
//             0.4 s re-assert keep it so. Waits (≤ 60 s) while the group is loading, like Add copy here is held then.
// Every wait is polled with a timeout (fetch 15 s, helper 15 s, clone 15 s) — at 30 Hz from the frame hook while the add
// runs (MotionStudio.FastPoll.cs), else the 4 Hz engine poll; the reflection in steps 2–3 runs only during that second or
// so of a user-started add. A saved line-up hands the job a PREFETCHED look (MpcStartPre, .SongPrefetch.cs): step 1 is
// then usually done (and the helper often loaded) before the job starts. Each landing logs its step timings
// ("fetch X ms · helper Y ms · clone Z ms · total T ms"). Any failure → both models recycled, the row shows "failed".
// One add at a time: it reserves a stage slot from the click on (MpStageUsed), so Add copy here can't overfill the stage.
// Cancelled (both models recycled) by Remove copies, logout and plugin dispose (MpCloneCancel). NOT by Stop (user 11-18):
// Stop leaves the stage Idle, so an add in flight simply lands as a normal idle row; once in, Stop never removes it.
internal sealed partial class MotionStudio
{
    private const float MpCloneStepSec = 15f, MpCloneInsertSec = 60f;

    private enum MpCloneStep { Fetch, Helper, Clone, Insert }

    private sealed class MpCloneJob
    {
        public MpMatch Match = null!;
        public MpCloneStep Step;
        public float Started, Until;            // Until = this step's deadline (Fetch: GhostLua's own timeout)
        public float FetchedAt, MadeAt, ReadyAt; // step timings (the landing's log line)
        public MsPre? Pre;                      // a line-up's prefetched look, until it hands its helper over
        public string PreNote = "";             // "look prefetched …" for the timing line
        public object? Helper, Clone;
        public Vector3 Pos;
        public Quaternion Rot;
        public bool HaveSpot;
        public readonly MpDancer Probe = new();  // MpTargetReady scratch (Uid / Mesh / Hip)
    }

    private MpCloneJob? _mpCloneJob;

    // Add on a match row (and `mpclone add <#i>`): Lua fetches match #i of the last search (the exact charId it holds).
    private void MpcAdd(MpMatch m)
    {
        if (!MpcCanAdd) return;
        MpcStart(m, "'#" + m.Index.ToString(CultureInfo.InvariantCulture) + "'");
    }

    // luaArg = the fetch's Lua literal: '#i' (a search match) or a charId number (a saved song re-fetching its player,
    // .SongRestore.cs — digits only, ≤ 15 of them, so the Lua number is exact). false = Lua not ready (row marked failed).
    private bool MpcStart(MpMatch m, string luaArg)
    {
        _mpcFailFor = null;
        var j = new MpCloneJob { Match = m, Step = MpCloneStep.Fetch, Started = MpNow };
        j.HaveSpot = MpPlayerSpot(out j.Pos, out j.Rot, out _);
        if (!MpFetchStart(luaArg, MpFetchOwner.Clone))
        {
            MpStageLog($"clone {m.Name} (UID {m.ShowId}): Lua not ready");
            MpcFailed(m);
            return false;
        }
        _mpCloneJob = j;
        _mpErr = "";
        MpStatusDirty();
        MpStageLog($"clone {m.Name} (UID {m.ShowId}, #{m.Index}): fetching their look" + (j.HaveSpot ? "" : " (your position isn't readable)"));
        MpcUiTick();
        MsFastSync();   // its waits checked at 30 Hz from now on (.FastPoll.cs)
        return true;
    }

    // A saved line-up's player whose look was PREFETCHED (.SongPrefetch.cs): no new fetch — the job takes the prefetch
    // (answered or still in flight; the job polls it itself from here on). Always true (a failed prefetch fails the add
    // through the normal path, MpCloneFetched with no model).
    private bool MpcStartPre(MpMatch m, MsPre p)
    {
        _mpcFailFor = null;
        var j = new MpCloneJob { Match = m, Step = MpCloneStep.Fetch, Started = MpNow, Pre = p };
        j.HaveSpot = MpPlayerSpot(out j.Pos, out j.Rot, out _);
        _mpCloneJob = j;
        _mpErr = "";
        MpStatusDirty();
        MpStageLog($"clone {m.Name}: look prefetched" + (p.Done ? "" : " (still in flight)") + (j.HaveSpot ? "" : " (your position isn't readable)"));
        MpcUiTick();
        MpClonePreTick(j);
        MsFastSync();
        return true;
    }

    // Fetch step of a prefetched job: hand the helper over once the prefetch answered.
    private void MpClonePreTick(MpCloneJob j)
    {
        var p = j.Pre!;
        if (!p.Done) MsPreTake(p);
        if (!p.Done) return;
        j.Pre = null;
        j.PreNote = string.Format(CultureInfo.InvariantCulture, " (look prefetched: fetched in {0} ms, {1})", MsMs(p.DoneAt - p.Started),
            p.DoneAt <= j.Started ? MsMs(j.Started - p.DoneAt) + " ms before its turn" : "landed " + MsMs(p.DoneAt - j.Started) + " ms into its turn");
        var model = p.Helper;
        p.Helper = null;
        MpCloneFetched(model, model != null ? p.Msg + " (prefetched)" : p.Msg);
    }

    private static string MsMs(float sec) => ((int)MathF.Round(sec * 1000f)).ToString(CultureInfo.InvariantCulture);

    // GhostLua's fetch answer for the job (model = the helper, or null with why).
    private void MpCloneFetched(object? model, string msg)
    {
        var j = _mpCloneJob;
        if (j == null || j.Step != MpCloneStep.Fetch)
        {
            if (model != null) MpGhostRecycle(model, MpGhostLuaKind);   // the add was cancelled meanwhile
            return;
        }
        if (model == null) { MpCloneFail(j, "fetch: " + msg); return; }
        j.Helper = model;
        j.FetchedAt = MpNow;
        MpClonePlace(model, j);
        j.Step = MpCloneStep.Helper;
        j.Until = MpNow + MpCloneStepSec;
        MpStageLog($"clone {j.Match.Name}: look fetched ({msg}) — waiting for the model");
    }

    private void MpCloneJobTick()
    {
        var j = _mpCloneJob;
        if (j == null || _services.ClientState.Phase != Stellar.Abstractions.Domain.GamePhase.World) return;
        switch (j.Step)
        {
            case MpCloneStep.Fetch:   // MpFetchPoll answers (with its own timeout); a prefetch is polled here
                if (j.Pre != null) MpClonePreTick(j);
                return;
            case MpCloneStep.Helper:
            {
                object? loaded = null, err = null;
                try { loaded = ApGet(j.Helper!, "Loaded"); err = ApGet(j.Helper!, "LoadErr"); } catch { }
                if (err is true) { MpCloneFail(j, "the social-data model reports LoadErr"); return; }
                if (loaded is not true)
                {
                    if (MpNow > j.Until) MpCloneFail(j, $"the social-data model isn't loaded after {MpCloneStepSec:0} s");
                    return;
                }
                object? c;
                try { c = MpEcsClone(j.Helper!); }
                catch (Exception ex) { MpCloneFail(j, "CloneModel threw " + ApMsg(ex)); return; }
                if (c == null) { MpCloneFail(j, "CloneModel returned null"); return; }
                MsMadeAdd(c, MpGhostEcsKind, "clone " + j.Match.Name);   // model registry (MotionStudio.Made.cs)
                j.Clone = c;
                j.MadeAt = MpNow;
                MpClonePlace(c, j);
                j.Step = MpCloneStep.Clone;
                j.Until = MpNow + MpCloneStepSec;
                MpStageLog($"clone {j.Match.Name}: ECS clone made ({ApRtType(c)}) — waiting for it to load");
                return;
            }
            case MpCloneStep.Clone:
            {
                bool ready;
                try { ready = MpTargetReady(ApModelOf(j.Clone!), j.Probe); } catch { ready = false; }
                if (!ready)
                {
                    if (MpNow > j.Until)
                        MpCloneFail(j, $"the ECS clone isn't ready after {MpCloneStepSec:0} s (uid {j.Probe.Uid} mesh {j.Probe.Mesh} Hip_J {j.Probe.Hip})");
                    return;
                }
                if ((_mpVisSteps & MpVisKeepHelper) == 0 && j.Helper != null)
                {
                    MpGhostRecycle(j.Helper, MpGhostLuaKind);   // never left alive behind the clone
                    j.Helper = null;
                }
                j.ReadyAt = MpNow;
                j.Step = MpCloneStep.Insert;
                j.Until = MpNow + MpCloneInsertSec;
                goto case MpCloneStep.Insert;
            }
            case MpCloneStep.Insert:
                if (_mpState == MpState.Loading)
                {
                    if (MpNow > j.Until) MpCloneFail(j, $"the stage kept loading for {MpCloneInsertSec:0} s");
                    return;
                }
                MpCloneInsert(j);
                return;
        }
    }

    private void MpCloneInsert(MpCloneJob j)
    {
        if (_mpCopyCount >= MpMaxCopies) { MpCloneFail(j, "the stage is full"); return; }   // the reservation should prevent it
        var you = MpYou;
        int n = _mpCopyCount + 1;
        var d = new MpDancer
        {
            Model = j.Clone, Ptr = MpPtrOf(j.Clone!), Created = MpNow, NextPoll = MpNow, Ghost = MpGhostEcsKind,
            Label = j.Match.Name, NoWeapon = true, Helper = j.Helper,
            SrcCharId = j.Match.CharId,
            Uid = j.Probe.Uid, Ready = true, Mesh = j.Probe.Mesh, Hip = j.Probe.Hip,
            Motion = you.Motion, MotionIdx = you.MotionIdx,   // You's motion, else Stand still
        };
        _mpDancers[n] = d;
        _mpCopyCount = n;
        MpStageAppended();   // the STAGE list scrolls to the new bottom row (.StagePanel.cs)
        _mpCloneJob = null;
        MpClonePlace(j.Clone!, j);
        if ((_mpVisSteps & MpVisRenderActive) != 0)
        {
            try { ApCall(ApGet(j.Clone!, "RenderComp")!, "SetRenderActive", true, 0xFFFFFFFFu); }
            catch (Exception ex) { MpStageLog($"clone {j.Match.Name}: RenderComp.SetRenderActive failed {ApMsg(ex)}"); }
        }
        if (MpVisReady()) MpVisApply(j.Clone!, d.Uid, hideWeapon: true);   // visible from its first frame, no weapon
        MpIdleSnap(d, "landed");   // its game idle clip, before anything of ours is laid (Stop replays it, .ReleaseIdle.cs)
        MpClearGameAction(d, $"clone {j.Match.Name} in", idle: true);   // plain idle, never an inherited action (.ActionClear.cs)
        _mpGhostShowNext = MpNow + MpGhostShowEvery;
        MpPartRecalc();
        MpStatusDirty();
        MpStageLog($"clone {j.Match.Name}: in as {MpSlotNames[n]} (uid {d.Uid}, motion '{d.Motion?.Name ?? "Stand still"}') " +
                   $"after {(MpNow - j.Started).ToString("0.00", CultureInfo.InvariantCulture)} s" +
                   (d.Helper != null ? " — helper kept (steps bit 32)" : ""));
        // Step timings (speed-up 12-02): fetch = waiting for the look (≈ 0 when prefetched), helper = the social-data model
        // loading, clone = the ECS twin's uid + mesh + Hip_J, total includes a stage-loading hold before the insert.
        float now = MpNow;
        MpStageLog($"clone {j.Match.Name}: fetch {MsMs(j.FetchedAt - j.Started)} ms · helper {MsMs(j.MadeAt - j.FetchedAt)} ms · " +
                   $"clone {MsMs(j.ReadyAt - j.MadeAt)} ms · total {MsMs(now - j.Started)} ms{j.PreNote}");
        MpcAdded(j.Match, n);
    }

    private void MpCloneFail(MpCloneJob j, string why)
    {
        MpStageLog($"clone {j.Match.Name} FAILED at {j.Step}: {why}");
        MpCloneDrop(j);
        MpcFailed(j.Match);
    }

    // Remove copies / logout / dispose: the add in flight goes away without a trace (Stop lets it finish).
    private void MpCloneCancel(string why)
    {
        var j = _mpCloneJob;
        if (j == null) return;
        MpStageLog($"clone {j.Match.Name}: cancelled at {j.Step} ({why})");
        MpCloneDrop(j);
        MpcUiTick();
    }

    private void MpCloneDrop(MpCloneJob j)
    {
        if (j.Clone != null) MpGhostRecycle(j.Clone, MpGhostEcsKind);
        if (j.Helper != null) MpGhostRecycle(j.Helper, MpGhostLuaKind);
        j.Clone = j.Helper = null;
        if (j.Pre != null) { MsPreRelease(j.Pre, "its add was dropped"); j.Pre = null; }   // in flight → drained (.SongPrefetch.cs)
        if (_mpCloneJob == j) _mpCloneJob = null;   // a fetch still pending recycles its model on arrival (MpCloneFetched)
        MpStatusDirty();
    }

    // Where you stood at the click, facing your way (the "Add copy here" / pin placement, MotionStudio.Move.cs).
    private void MpClonePlace(object model, MpCloneJob j)
    {
        if (!j.HaveSpot) return;
        try
        {
            ApCall(model, "SetAttrGoPosition", j.Pos);
            ApCall(model, "SetAttrGoRotation", j.Rot);
        }
        catch (Exception ex) { MpStageLog($"clone {j.Match.Name}: place failed {ApMsg(ex)}"); }
    }
}
