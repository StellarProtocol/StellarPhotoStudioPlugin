using System;
using System.Reflection;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — models that are NOT clones of you ("ghost" kinds), model side. Since the Clone player moved onto the
// framework summon service (MotionStudio.Summon.cs; the probe ghosts and the plugin's own absent-player chain are at PS
// 4cc57ed), only the Add monster path makes such models here (MotionStudio.Monster.cs):
//   MpEcsClone     ZModelManager.CloneModel(src, null, null, EModelLod 1, isManualUpdate false, EModelCreator.ECS = 2)
//                  (dump.cs 262117) — the ECS twin of a loaded model (the monster's clone route).
//   MpGhostRecycle ZModelManager.RecycleModelByLua for a Lua-made model (what photo mode uses for its Lua models,
//                  camerasys_member_data.lua:685) and RecycleModel for a C# one; dropped from the model registry
//                  (MotionStudio.Made.cs). A summon's model is never recycled here — the framework owns it.
// Plus the yaw helper every placement path shares (MpYawDeg).
internal sealed partial class MotionStudio
{
    private const int MpGhostLuaKind = 1, MpGhostEcsKind = 2;
    private const string ApModelMgr = "Panda.ZGame.ZModelManager";

    // ZModelManager.CloneModel(src, null, null, EModelLod 1, isManualUpdate false, EModelCreator.ECS = 2). Cold path.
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

    // A model of ours that needs the visibility re-assert (MotionStudio.ModelShow.cs) is on the stage: a monster. Clone
    // player summons are re-asserted by the framework (weapon hidden too) — running our pass on them would fight it.
    private bool MpGhostOnStage()
    {
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i] is { Ghost: not 0, Summon: null, Model: not null }) return true;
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

    // Heading of a rotation in degrees (0 = +Z, +90 = +X, range -180..180) = atan2 of its horizontal forward vector.
    // NEVER eulerAngles.y / Euler y alone: a heading past ±90° can come back as Euler (±180, 180−yaw, ±180) (the game's
    // GoComp rotation does), and the y term alone is then the MIRROR of the real heading (162.8° reads 17.2°).
    private static float MpYawDeg(Quaternion q) =>
        MathF.Atan2(2f * (q.x * q.z + q.w * q.y), 1f - 2f * (q.x * q.x + q.y * q.y)) * (180f / MathF.PI);
}
