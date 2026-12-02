using System;
using System.Globalization;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — photo clone + emote baseline. ZAnimActionPlayMgr (ZSingleton, dump.cs 161179):
//   CloneModelForPhoto(ZEntity) / RecyclePhotoModel(ZModel) — the photo mode's LOCAL clone model
//     (camera_member_vm.lua:210), the natural local-only puppet for a pose feature.
//   PlayEmote(ZModel, emoteId, syncServer, startTime) — syncServer is ALWAYS false here (no server traffic).
internal sealed partial class MotionStudio
{
    private const string ApAnimMgr = "Panda.ZAnim.ZAnimActionPlayMgr";

    // One CloneModelForPhoto(PlayerEnt) call → the new ZModel (null = failed, reason printed). The caller owns it and
    // must RecyclePhotoModel it (ApRecyclePhotoModel). Shared by `clone` and the Motion Player stage copies.
    private object? ApClonePhotoModel()
    {
        var mgr = ApSingleton(ApAnimMgr);
        if (mgr == null) { ApLine("ZAnimActionPlayMgr not created"); return null; }
        var ent = ApPlayerEntity();
        if (ent == null) { ApLine("no player entity"); return null; }

        var mi = ApFindMethod(mgr.GetType(), "CloneModelForPhoto", 1, ApInst, null);
        if (mi == null) { ApLine("CloneModelForPhoto not found"); return null; }
        var model = mi.Invoke(mgr, new[] { ent });
        if (model == null) ApLine("CloneModelForPhoto returned null");
        MsMadeAdd(model, MsMadePhoto, "photo copy");   // model registry (MotionStudio.Made.cs)
        return model;
    }

    // RecyclePhotoModel(model). false = the manager is gone (reference dropped, nothing to recycle into).
    private bool ApRecyclePhotoModel(object model)
    {
        var mgr = ApSingleton(ApAnimMgr);
        if (mgr == null) { ApLine("ZAnimActionPlayMgr gone — clone reference dropped"); return false; }
        var made = MsMadeRecycling(model);   // model registry (MotionStudio.Made.cs)
        ApCall(mgr, "RecyclePhotoModel", model);
        MsMadeGone(made);
        return true;
    }

    // Pose › Reset this person on a nearby player's / NPC's copy (Plugin.ResetPoseSubject): the game action off the copy,
    // which STAYS — ResetAction(ZModel, noExitState = false), the very call the framework's own copy close makes (fw
    // PoseActionCalls.ResetModel), since fw 2.38 IPoseTarget has no keep-copy reset. false = manager / method missing.
    // Cold (one click).
    internal bool StopModelAction(object model)
    {
        var mgr = ApSingleton(ApAnimMgr);
        if (mgr == null) return false;
        var mi = ApFindMethod(mgr.GetType(), "ResetAction", 2, ApInst, "ZModel");
        if (mi == null) return false;
        mi.Invoke(mgr, new[] { model, (object)false });
        return true;
    }

    private void ApUnclone()
    {
        if (_apClone == null) { ApLine("no clone held"); return; }
        var clone = _apClone;
        ApClipForgetUid(ApResolveModel(clone: true)?.Uid ?? 0);   // its layers die with the model
        _apClone = null;
        if (ApRecyclePhotoModel(clone)) ApLine("clone recycled");
    }
}
