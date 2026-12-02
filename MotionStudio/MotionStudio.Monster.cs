using System;
using System.Globalization;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — `mpmon` DIAGNOSTIC probe (no UI): a LOCAL copy of a monster model, and, when its rig has a humanoid
// body chain, a stage dancer. Target / rig reads = MotionStudio.MonsterRig.cs. Mirrors the Clone player job
// (MotionStudio.Clone.cs): make the model → place it where you stand, facing your way → wait (4 Hz probe poll,
// 15 s timeout) for an ECSUid + a mesh → report → insert as a normal copy row, recycled like every copy (✕ / Remove copies
// / logout / dispose). Nothing here is sent to the server: ZModelManager models are client-side, like photo-mode pets.
//
//   mpmon [target]          your current target (must be EntMonster) → its ZEntity.ModelId, route A
//   mpmon <modelId>         that model id directly, route A
//   … clone                 route B: CloneModel(entity.Model, null, null, lod 1, manual false, creator ECS = 2) (target only)
//   … lua                   route A': GenerateNormalModelByLua(modelId, null, isCameraScene true, false, ECS, lod 1, false)
//                           (photo-mode pets, camera_member_vm.lua:586) — if plain GenerateModel misbehaves
//   … force                 insert even with no moving bone (dances on YOUR rig — see below)
//   mpmon clear | status    recycle the probe model | print the job
// Route A = ZModelManager.GenerateModel(modelId, inCutscene false, creator ECS = 2, preCreate null, lod 1, manual false)
// (dump.cs 264409). No managed delegate crosses into IL2CPP (every Action<ZModel> is null), no Lua callback.
//
// Visibility: the same pass as cloned players (.CloneShow.cs, MpVisApply — layer 10 + render masks; the ECS/clone paths put
// new models on layer 30 'Invisible', ECS-Animation-Rukhanka.md), no weapon hide, re-asserted every MpGhostShowEvery while
// the probe model stands; once inserted it is a Ghost dancer, so the stage's own re-assert keeps it.
//
// Rig: Play all converts each dancer's clip on THAT dancer's own rig (MotionStudio.Rigs.cs), so a monster dances
// with its own proportions and hip height. Inserted when the rig has at least ONE moving retarget bone (MpIsMovingBone —
// Root_J / toes don't count): the full body chain (MpBodyChainBones: Hip_J, Spine1_J, Head_J, both UpLeg/Leg/Foot — tier
// A humanoids, tier B beasts/birds) dances whole; anything less "moves partly" (addendum MOVES PARTLY 2026-11-30: the
// converter's partial body mode — no hip motion / stand-up, the matched bones move from its own rest pose). Not one
// moving bone → NOT inserted unless `force` — then it dances with clips converted on YOUR rig (same-name bones animate).
// A model that is not inserted stays standing MpMonLingerSec (20 s), then is recycled (or on `mpmon clear`).
//
// ONE job path for the probe and the "Add monster" window (.MonsterWindow.cs, addendum ADD MONSTER 2026-11-30): both start
// through MpMonStart. A window job (Body != null) differs only in its endings: no full rig report (one log line), a body
// without one moving bone (Can't dance) is recycled AT ONCE instead of left standing, any other give-up (load timeout, stage
// kept loading, stage full) recycles it and marks the row failed, and the copy is labelled with the monster's name. Both
// record what the body turned out to be (Dances / Beast / Moves partly / Can't dance, MpMonClassify) in the config, keyed by ModelID
// (.MonsterList.cs). A classic (non-ECS) model is answered at creation, never polled (MpMonClassic). While it loads or waits to insert, a job holds a stage slot (MpStageUsed) like a Clone player add,
// and only one add (clone or monster) runs at a time.
internal sealed partial class MotionStudio
{
    private const float MpMonLoadSec = 15f, MpMonInsertSec = 30f, MpMonLingerSec = 20f;

    private enum MpMonStep { Load, Insert, Standing }

    private sealed class MpMonJob
    {
        public object Model = null!;
        public int Kind;                         // MpGhostEcsKind (RecycleModel) / MpGhostLuaKind (RecycleModelByLua)
        public int ModelId;                      // the body (0 = unknown: `mpmon target clone` of a model-less read)
        public string Label = "", Route = "";
        public MpMonStep Step;
        public float Started, Until, NextShow;
        public bool Force;
        public MpmBody? Body;                    // the "Add monster" row that started it (null = `mpmon` command)
        public readonly MpDancer Probe = new(); // MpTargetReady scratch (Uid / Mesh / Hip)
    }

    private MpMonJob? _mpMon;

    // Loading or waiting to insert: it holds a stage slot (a model left standing by the probe does not).
    private bool MpMonBusy => _mpMon is { Step: MpMonStep.Load or MpMonStep.Insert };

    // ── command ───────────────────────────────────────────────────────────────────────────────────────────────────

    // The shared start (command + Add monster): make the model (route A / A' / B), place it where you stand facing your
    // way, and start the job (polled by the 4 Hz probe poll, MpMonTick). null = the model couldn't be made (logged).
    private MpMonJob? MpMonStart(int modelId, object? cloneSrc, bool lua, bool force, string label, MpmBody? body)
    {
        bool clone = cloneSrc != null;
        string route = clone ? "B CloneModel(entity.Model, ECS)" : lua ? $"A' GenerateNormalModelByLua({modelId}, cameraScene, ECS)" : $"A GenerateModel({modelId}, ECS)";
        object? model;
        MpMonLog((body != null ? $"Add monster '{label}': " : "") + "about to call " + route);
        try { model = clone ? MpEcsClone(cloneSrc!) : MpMonGenerate(modelId, lua); }
        catch (Exception ex) { MpMonLog($"{route} threw {ApMsg(ex)}"); return null; }
        if (model == null) { MpMonLog($"{route} returned null"); return null; }
        MsMadeAdd(model, lua ? MpGhostLuaKind : MpGhostEcsKind, "monster " + label);   // model registry (MotionStudio.Made.cs)
        if (MpMonClassic(model, lua, route, body)) return null;

        var j = new MpMonJob
        {
            Model = model, Kind = lua ? MpGhostLuaKind : MpGhostEcsKind, ModelId = modelId, Label = label, Route = route,
            Force = force, Body = body, Step = MpMonStep.Load, Started = MpNow, Until = MpNow + MpMonLoadSec, NextShow = MpNow,
        };
        _mpMon = j;
        MpStatusDirty();   // it holds a stage slot now
        if (MpPlayerSpot(out var pos, out var rot, out var where))
        {
            try { ApCall(model, "SetAttrGoPosition", pos); ApCall(model, "SetAttrGoRotation", rot); MpMonLog($"placed at {ApF(pos)} ({where})"); }
            catch (Exception ex) { MpMonLog($"place failed {ApMsg(ex)}"); }
        }
        else MpMonLog("your position isn't readable — the model stays where the game put it");
        MpMonLog($"made {ApRtType(model)} IsECSModel={MpP(model, "IsECSModel")} CreateType={MpP(model, "CreateType")} " +
                 $"— waiting ≤ {MpMonLoadSec:0} s for ECSUid + mesh");
        return j;
    }

    // A classic (non-ECS) model — e.g. GenerateModel(30000) gave a ZModelSimple with IsECSModel=False even though we asked
    // for creator ECS — never gets an ECSUid, so the readiness poll used to wait the full MpMonLoadSec for nothing. It has
    // no ECS rig for the animation path to drive, so stop at once: recycle it, and (window add) tag the body Can't dance
    // like a missing body chain. `mpmon` keeps its hint (other routes may give an ECS model). true = handled, no job.
    private bool MpMonClassic(object model, bool lua, string route, MpmBody? body)
    {
        bool classic;
        try { classic = ApGet(model, "IsECSModel") is false; } catch { classic = false; }   // unreadable → let the poll decide
        if (!classic) return false;
        MpMonLog($"classic (non-ECS) model {ApRtType(model)} → can't dance (route {route}, CreateType={MpP(model, "CreateType")})" +
                 (body == null ? " — try `lua` / `clone`; recycled" : "; recycled"));
        MpGhostRecycle(model, lua ? MpGhostLuaKind : MpGhostEcsKind);
        if (body != null)
        {
            MpmLearn(body.ModelId, MpmTag.Cant);       // .MonsterList.cs: saved like any other Can't dance verdict
            MpmCantDance(body, classic: true);
        }
        return true;
    }

    // ZModelManager.GenerateModel(int, bool, EModelCreator, Action<ZModel>, EModelLod, bool) — or the Lua-exported
    // GenerateNormalModelByLua(int, Action<ZModel>, bool isCameraScene, bool, EModelCreator, EModelLod, bool). Cold.
    private static object? MpMonGenerate(int modelId, bool lua)
    {
        var mgr = ApSingleton(ApModelMgr) ?? throw new InvalidOperationException("ZModelManager not created");
        var mi = ApFindMethod(mgr.GetType(), lua ? "GenerateNormalModelByLua" : "GenerateModel", lua ? 7 : 6, ApInst, "Int32")
                 ?? throw new MissingMethodException("ZModelManager", lua ? "GenerateNormalModelByLua(7)" : "GenerateModel(6)");
        var ps = mi.GetParameters();
        object Ecs(int k) => Enum.ToObject(ApElem(ps[k].ParameterType), 2);
        object Lod(int k) => Enum.ToObject(ApElem(ps[k].ParameterType), 1);
        return mi.Invoke(mgr, lua
            ? new object?[] { modelId, null, true, false, Ecs(4), Lod(5), false }
            : new object?[] { modelId, false, Ecs(2), null, Lod(4), false });
    }

    // ── 4 Hz probe poll, only while a probe model exists ──────────────────────────────────────────────────────────
    private void MpMonTick()
    {
        var j = _mpMon;
        if (j == null || _services.ClientState.Phase != Stellar.Abstractions.Domain.GamePhase.World) return;
        if (MpNow >= j.NextShow && j.Probe.Uid != 0 && MpVisReady())
        {
            j.NextShow = MpNow + MpGhostShowEvery;
            MpVisApply(j.Model, j.Probe.Uid, hideWeapon: false);
        }
        switch (j.Step)
        {
            case MpMonStep.Load:
            {
                bool err = false;
                try { err = ApGet(j.Model, "LoadErr") is true; } catch { }
                try { MpTargetReady(ApModelOf(j.Model), j.Probe); } catch { }
                if (err || j.Probe.Uid == 0 || !j.Probe.Mesh)
                {
                    if (err || MpNow > j.Until)
                    {
                        MpMonLog($"NOT ready after {(MpNow - j.Started):0.0} s: LoadErr={err} Loaded={MpP(j.Model, "Loaded")} " +
                                 $"LoadStatus={MpP(j.Model, "LoadStatus")} IsECSModel={MpP(j.Model, "IsECSModel")} ECSUid={j.Probe.Uid} " +
                                 $"mesh={j.Probe.Mesh} — {(j.Probe.Uid == 0 ? "no ECSUid (classic model? try `lua` / `clone`)" : "no mesh")}; recycled");
                        MpMonClear(null);
                        if (j.Body != null) MpmFailed(j.Body);
                    }
                    return;
                }
                if (MpVisReady()) MpVisApply(j.Model, j.Probe.Uid, hideWeapon: false);   // visible from now on
                j.NextShow = MpNow + MpGhostShowEvery;
                MpMonReady(j);
                return;
            }
            case MpMonStep.Insert:
                if (_mpState == MpState.Loading)
                {
                    if (MpNow > j.Until) MpMonGiveUp(j, $"the stage kept loading for {MpMonInsertSec:0} s");
                    return;
                }
                MpMonInsert(j);
                return;
            case MpMonStep.Standing:
                if (MpNow > j.Until) { MpMonLog($"{j.Label}: {MpMonLingerSec:0} s up — recycled"); MpMonClear(null); }
                return;
        }
    }

    // Ready: classify + remember the body, then (probe) one report block → insert or keep it standing, or (window) insert or
    // recycle at once.
    private void MpMonReady(MpMonJob j)
    {
        var tag = MpMonClassify(j.Probe.Uid, out var missing, out var moves);   // .MonsterRig.cs
        MpmLearn(j.ModelId, tag);                                                // .MonsterList.cs (no-op when already known)
        if (j.Body != null)
        {
            MpMonLog($"Add monster '{j.Label}' (body {j.ModelId}) ready after " +
                     $"{(MpNow - j.Started).ToString("0.00", CultureInfo.InvariantCulture)} s: {tag}" +
                     (missing.Length > 0 ? $" (missing: {missing})" : ""));
            if (tag == MpmTag.Partly) MpMonLog($"Add monster '{j.Label}' moves partly — moves: {moves}");
            if (tag == MpmTag.Cant)
            {
                var body = j.Body;
                MpMonClear(null);   // Can't dance: the model goes at once
                MpmCantDance(body);
                return;
            }
            j.Step = MpMonStep.Insert;
            j.Until = MpNow + MpMonInsertSec;
            if (_mpState != MpState.Loading) MpMonInsert(j);
            return;
        }
        Mesh? mesh = null;
        try { mesh = ApCall(ApModelOf(j.Model).Ecs!, "GetMesh") as Mesh; } catch { }
        MpMonLog($"{j.Label} READY after {(MpNow - j.Started).ToString("0.00", CultureInfo.InvariantCulture)} s: route {j.Route}, " +
                 $"type={ApRtType(j.Model)} IsECSModel={MpP(j.Model, "IsECSModel")} CreateType={MpP(j.Model, "CreateType")} " +
                 $"ECSUid={j.Probe.Uid} mesh={(mesh == null ? "no" : $"yes ({mesh.vertexCount} verts, {mesh.bindposes.Length} bindposes)")} " +
                 $"Hip_J={j.Probe.Hip} Root_J={ApHasTransform(j.Probe.Uid, "Root_J") == true} Head_J={ApHasTransform(j.Probe.Uid, "Head_J") == true}");
        var r = MpMonRigReport(j.Probe.Uid);
        string rig = r.Read ? MpRigShort(r.Hash) : "unreadable";
        if (!r.Core && r.Moves.Length == 0)   // Can't dance: not one moving bone
        {
            if (!j.Force)
            {
                MpMonStand(j, $"no bone the dance moves (rig {rig}, missing: {r.Missing}) — `mpmon … force` inserts it anyway " +
                              "(it would dance on clips converted on YOUR rig)");
                return;
            }
            MpMonLog($"no bone the dance moves (missing: {r.Missing}), `force` → inserting; Play all converts its clips on YOUR rig " +
                     "(same-name bones animate, its own rest pose is NOT used)");
        }
        else if (!r.Core)
            MpMonLog($"no full body chain (missing: {r.Missing}) — MOVES PARTLY on its own rig {rig} (no hip motion / stand-up; " +
                     $"bones move from its own rest pose) — moves: {r.Moves}");
        else if (r.Same) MpMonLog($"rig {rig} = yours — dances on your clips");
        else MpMonLog($"humanoid body chain present — Play all converts its clips on its OWN rig {rig} (yours " +
                      $"{MpRigShort(r.YourHash)}): own proportions + hip height");
        j.Step = MpMonStep.Insert;
        j.Until = MpNow + MpMonInsertSec;
        if (_mpState != MpState.Loading) MpMonInsert(j);
    }

    private void MpMonInsert(MpMonJob j)
    {
        // The job's own reserved slot is part of MpStageUsed, so test the copies alone (as MpCloneInsert does).
        if (_mpCopyCount >= MpMaxCopies) { MpMonGiveUp(j, $"the stage is full ({MpMaxCopies})"); return; }
        var you = MpYou;
        int n = _mpCopyCount + 1;
        var d = new MpDancer
        {
            Model = j.Model, Ptr = MpPtrOf(j.Model), Created = MpNow, NextPoll = MpNow, Ghost = j.Kind, Label = j.Label, IsMonster = true,
            SrcModelId = j.ModelId,
            Uid = j.Probe.Uid, Ready = true, Mesh = j.Probe.Mesh, Hip = j.Probe.Hip,
            Motion = you.Motion, MotionIdx = you.MotionIdx,   // You's motion, else Stand still
        };
        _mpDancers[n] = d;
        _mpCopyCount = n;
        _mpMon = null;   // the stage owns it now (✕ / Remove copies / logout recycle it as a ghost)
        MpStageAppended();
        if (MpVisReady()) MpVisApply(j.Model, d.Uid, hideWeapon: false);
        MpIdleSnap(d, "landed");   // its game idle clip, before anything of ours is laid (Stop replays it, .ReleaseIdle.cs)
        _mpGhostShowNext = MpNow + MpGhostShowEvery;
        MpPartRecalc();
        MpStatusDirty();
        MpMonLog($"{j.Label} in as {MpSlotNames[n]} (uid {d.Uid}, motion '{d.Motion?.Name ?? "Stand still"}') — Play all drives it");
        if (j.Body != null) MpmAdded(j.Body, n);
    }

    // Probe: leave it standing (MpMonStand). Window add: recycle it and mark the row failed.
    private void MpMonGiveUp(MpMonJob j, string why)
    {
        if (j.Body == null) { MpMonStand(j, why); return; }
        MpMonLog($"Add monster '{j.Label}' NOT inserted: {why} — recycled");
        var body = j.Body;
        MpMonClear(null);
        MpmFailed(body);
    }

    private void MpMonStand(MpMonJob j, string why)
    {
        j.Step = MpMonStep.Standing;
        j.Until = MpNow + MpMonLingerSec;
        MpMonLog($"{j.Label} NOT inserted: {why} — left standing, recycled in {MpMonLingerSec:0} s (or `mpmon clear`)");
    }

    // `mpmon clear`, a failure, the linger timeout, logout / dispose (MpShutdown). why = null → no extra line.
    private void MpMonClear(string? why)
    {
        var j = _mpMon;
        _mpMon = null;
        if (j == null) { if (why != null) MpMonLog($"nothing to clear ({why})"); return; }
        try { ApClipForgetUid(j.Probe.Uid); } catch { }
        bool ok = MpGhostRecycle(j.Model, j.Kind);
        if (why != null) MpMonLog($"{j.Label} recycled={ok} ({why})");
        MpStatusDirty();   // its reserved stage slot is free again
        MpmUiTick();
    }
}
