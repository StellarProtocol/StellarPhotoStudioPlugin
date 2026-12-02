using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — absent-player clone PROBE, model side (no UI; Lua side + mpfind/mpghost = .GhostLua.cs). Question it
// answers: can we spawn a LOCAL-ONLY model of a player who isn't nearby and dance our motion on it?
//   mpghost       the GenModelByLuaSocialData model ("ghost", kind Lua) is placed 1.5 m in front of you, facing your way
//                 (ZModel.SetAttrGoPosition/Rotation, as the STAGE pin — MotionStudio.Move.cs). Expected: a classic
//                 ZModelHuman (no ECSUid → our PlayClip route can't drive it).
//   mpghostecs    ZModelManager.CloneModel(ghost, null, null, EModelLod 1, isManualUpdate false, EModelCreator.ECS = 2)
//                 (dump.cs 262117), placed 1 m to the ghost's right; reports type, ECSUid, face comp, mesh.
//   mpghostinfo   every ghost again (they load asynchronously: re-run until Loaded / uid appear).
//   mpghostplay   the newest ghost WITH an ECSUid joins the STAGE as an extra copy (MpDancer.Ghost ≠ 0) with your row's
//                 motion (else the first copy's), and Play all (re)starts the group — the same manual drive on the shared
//                 clock as the photo copies. ✕ / Remove copies on that row recycle it the ghost way.
//   mpghostclear  recycle every ghost (list + stage, Clone player copies included). Logout (MpShutdown) and plugin dispose
//                 recycle them too. Stop does NOT (user 11-18): ghosts on the stage stay like any copy.
// Recycle = ZModelManager.RecycleModelByLua for the Lua-made model (what photo mode uses for its Lua models,
// camerasys_member_data.lua:685) and RecycleModel for our C# CloneModel. In-game 11-18 (aec80aa): find → ghost → ECS
// clone → mpghostshow → play drew and danced. The production "Clone player" (MotionStudio.Clone.cs) runs the SAME
// code — Lua fetch slot (.GhostLua.cs), MpEcsClone, MpGhostRecycle, the visibility pass (.CloneShow.cs) — so probe ghosts
// and production clones share one owner per resource and never fight.
internal sealed partial class MotionStudio
{
    private const int MpGhostLuaKind = 1, MpGhostEcsKind = 2;
    private const string ApModelMgr = "Panda.ZGame.ZModelManager";

    private sealed class MpGhost
    {
        public object Model = null!;
        public int Kind;
        public string Label = "";
        public uint Uid;   // ECSUid once known (visibility re-assert, MotionStudio.CloneShow.cs)
    }

    private readonly List<MpGhost> _mpGhosts = new();
    private int _mpGhostSerial;

    // The fetched model (MotionStudio.GhostLua.cs) → our list, placed in front of you.
    private void MpGhostTake(object model)
    {
        var g = new MpGhost { Model = model, Kind = MpGhostLuaKind, Label = "ghost " + (++_mpGhostSerial).ToString(CultureInfo.InvariantCulture) };
        _mpGhosts.Add(g);
        if (MpPlayerSpot(out var pos, out var rot, out var src))
        {
            Vector3 f = MpYawDir(rot, forward: true);
            MpGhostPlace(g, new Vector3(pos.x + f.x * 1.5f, pos.y, pos.z + f.z * 1.5f), rot, $"1.5 m in front of you ({src})");
        }
        else ApLine("[MpGhost] your position isn't readable — the ghost stays where the game put it");
        MpGhostReport(g);
    }

    // ── mpghostecs ────────────────────────────────────────────────────────────────────────────────────────────────

    // ZModelManager.CloneModel(src, null, null, EModelLod 1, isManualUpdate false, EModelCreator.ECS = 2) — the ECS twin
    // of any loaded model (shared by mpghostecs and the Clone player job, MotionStudio.Clone.cs). Cold path.
    private static MethodInfo? _mpCloneModelMi;

    private static object? MpEcsClone(object src)
    {
        var mgr = ApSingleton(ApModelMgr) ?? throw new InvalidOperationException("ZModelManager not created");
        var mi = _mpCloneModelMi ??= ApFindMethod(mgr.GetType(), "CloneModel", 6, ApInst, null)
                 ?? throw new MissingMethodException("ZModelManager", "CloneModel(6)");
        var ps = mi.GetParameters();
        return mi.Invoke(mgr, new[]
        {
            src, null, null, Enum.ToObject(ApElem(ps[3].ParameterType), 1), false, Enum.ToObject(ApElem(ps[5].ParameterType), 2),
        });
    }

    // ── mpghostplay ───────────────────────────────────────────────────────────────────────────────────────────────

    // ── mpghostinfo / mpghostclear ────────────────────────────────────────────────────────────────────────────────

    // stage: also take ghost dancers off the stage (not while the group loads — ✕ is refused then too).
    private int MpGhostClearAll(bool stage)
    {
        int n = 0;
        foreach (var g in _mpGhosts) { if (MpGhostRecycle(g.Model, g.Kind)) n++; }
        _mpGhosts.Clear();
        if (stage && _mpState != MpState.Loading)
            for (int i = _mpCopyCount; i >= 1; i--)
                if (_mpDancers[i] is { Ghost: not 0 }) { MpRemoveCopyAt(i); n++; }
        return n;
    }

    private bool MpGhostOnStage()
    {
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Ghost: not 0 }) return true;
        return false;
    }

    private bool MpGhostRecycle(object model, int kind)
    {
        var mgr = ApSingleton(ApModelMgr);
        if (mgr == null) return false;
        var made = MsMadeRecycling(model);   // model registry (MotionStudio.Made.cs): uid noted while still readable
        try { ApCall(mgr, kind == MpGhostLuaKind ? "RecycleModelByLua" : "RecycleModel", model); MsMadeGone(made); return true; }
        catch (Exception ex) { ApLine($"[MpGhost] recycle failed {ApMsg(ex)}"); return false; }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpGhostPlace(MpGhost g, Vector3 pos, Quaternion rot, string where)
    {
        try
        {
            ApCall(g.Model, "SetAttrGoPosition", pos);
            ApCall(g.Model, "SetAttrGoRotation", rot);
            ApLine($"[MpGhost] {g.Label} placed {where}: {ApF(pos)}");
        }
        catch (Exception ex) { ApLine($"[MpGhost] {g.Label} place failed {ApMsg(ex)}"); }
    }

    // Heading of a rotation in degrees (0 = +Z, +90 = +X, range -180..180) = atan2 of its horizontal forward vector.
    // NEVER eulerAngles.y / Euler y alone: a heading past ±90° can come back as Euler (±180, 180−yaw, ±180) (the game's
    // GoComp rotation does), and the y term alone is then the MIRROR of the real heading (162.8° reads 17.2°).
    private static float MpYawDeg(Quaternion q) =>
        MathF.Atan2(2f * (q.x * q.z + q.w * q.y), 1f - 2f * (q.x * q.x + q.y * q.y)) * (180f / MathF.PI);

    // Horizontal forward / right of a rotation (yaw only), without Unity's Quaternion * Vector3.
    private static Vector3 MpYawDir(Quaternion q, bool forward)
    {
        Vector3 v = forward
            ? new Vector3(2f * (q.x * q.z + q.w * q.y), 0f, 1f - 2f * (q.x * q.x + q.y * q.y))
            : new Vector3(1f - 2f * (q.y * q.y + q.z * q.z), 0f, 2f * (q.x * q.z - q.w * q.y));
        float len = MathF.Sqrt(v.x * v.x + v.z * v.z);
        return len < 1e-4f ? new Vector3(0f, 0f, 1f) : new Vector3(v.x / len, 0f, v.z / len);
    }

    private void MpGhostReport(MpGhost g)
    {
        var m = g.Model;
        string pos = "?", face = "?", mesh = "-";
        try { pos = ApCall(m, "GetAttrGoPosition") is Vector3 p ? ApF(p) : "?"; } catch (Exception ex) { pos = ApMsg(ex); }
        ApModel? am = null;
        try { am = ApModelOf(m); } catch (Exception ex) { ApLine($"[MpGhost] {g.Label}: ApModelOf failed {ApMsg(ex)}"); }
        try { var hc = ApFaceHeadComp(m); face = hc == null ? "none" : ApRtType(hc); } catch (Exception ex) { face = ApMsg(ex); }
        if (am?.Ecs != null)
            try { mesh = ApCall(am.Ecs, "GetMesh") is Mesh mm ? $"{mm.vertexCount} verts" : "null"; } catch (Exception ex) { mesh = ApMsg(ex); }
        ApLine($"[MpGhost] {g.Label}: type={ApRtType(m)} loaded={ApGet(m, "Loaded")} loadErr={ApGet(m, "LoadErr")} " +
               $"status={ApGet(m, "LoadStatus")} pos={pos}");
        ApLine($"[MpGhost]   goComp={ApRtType(am?.GoComp)} mgo={ApRtType(am?.MgoRaw)} ecs={am?.Ecs != null} " +
               $"ECSUid={(am == null || am.Uid == 0 ? "-" : am.Uid.ToString(CultureInfo.InvariantCulture))} mesh={mesh} face={face}");
    }
}
