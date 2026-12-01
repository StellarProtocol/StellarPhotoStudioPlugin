using System;
using System.Reflection;

namespace Stellar.PhotoStudio;

// Motion Studio — clear the game's own action / emote off a dancer before we drive it (user bug 2026-12-02: a copy added
// WHILE you were mid-emote came up doing that emote, and the emote then fought our clip on the copy).
//
// Root cause [inferred, not disassembled]: "Add copy here" = ZAnimActionPlayMgr.CloneModelForPhoto(PlayerEnt), and the
// private cloneModel behind it copies your LIVE model — including the action/emote state it is in at that moment — so the
// copy starts inside that action instead of idle. (The game's photo mode always resets a member's action itself before
// using it: camerasys_main_pc_view.lua:2916-2929.) Clone player copies come from a social-data helper, not your live model,
// so they shouldn't inherit one — they get the same clear anyway (cheap, cold, user suspected them too).
//
// The clear is the photo UI's own per-model reset sequence (camerasys_main_pc_view.lua:2916-2929, dump release_4.7):
//   SetActionPersistTime(model, -1)   — drops a freeze-frame hold (ExpressionVM.FreezeFrameCtrl)
//   ResetAction(model, noExitState: TRUE) — ends the action/dance at once: no "_end" exit clip, which would otherwise
//                                       play after our first PlayClip and fight it (Stop keeps noExitState false)
//   ResetEmote(model)                 — the separate emote channel
// then, only when the dancer is NOT about to be driven (a copy that just loaded), AnimComp.PlayCurrentState so it
// visibly snaps to idle (MpResetModel's second half). Before a first lay we skip that: our layer-0 PlayClip follows.
//
// When:
//   • a photo copy turns ready (MpCheckReady) and a Clone player copy is inserted (MpCloneInsert) → full clear + idle;
//   • right before a dancer's FIRST PlayClip in a group (MpPushDancer: Play all, posed-from-stopped, a copy joining a
//     running group, Body ON re-lay) → clear without PlayCurrentState, once per dancer per group (ActCleared, reset by
//     MpStartGroup). Hot-swap / seek never re-lay a dancer, so they are covered by the group-start clear. For You this
//     cancels the emote you are doing — LOCALLY: the model overload, as Stop's validated hand-back uses; whether other
//     players stop seeing a server-synced emote is unverified.
// Monster dancers are skipped (no emotes; Stop's reset already covers their action).
// Cost: a few reflection Invokes (object[] each) per dancer per Play / per copy add — cold paths only, never per frame.
// Out of scope: the game re-triggering an emote on a dancer DURING playback (an emote key on You) — it lays its own action
// on the model while our per-frame scrub keeps re-sending our clip; expected to flicker/fight, untested.
internal sealed partial class MotionStudio
{
    private MethodInfo? _mpActPersistMi, _mpResetEmoteMi, _mpResetActNoExitMi;

    // what: log tag ("copy 3 ready", "first pose"). idle: also PlayCurrentState (not when our clip is laid next).
    private void MpClearGameAction(MpDancer d, string what, bool idle)
    {
        d.ActCleared = true;
        if (d.IsMonster) return;
        object? model;
        try { model = d.IsYou ? (ApPlayerEntity() is { } ent ? ApGet(ent, "Model") : null) : d.Model; }
        catch { model = null; }
        if (model == null) { MpStageLog($"clear action ({what}): NO MODEL"); return; }
        var mgr = ApSingleton(ApAnimMgr);
        if (mgr == null) { MpStageLog($"clear action ({what}): NO MANAGER"); return; }
        var t = mgr.GetType();
        string r = "clear action (" + what + "):";
        r += MpActCall(ref _mpActPersistMi, t, mgr, "SetActionPersistTime", 2, model, -1f, " persist");
        r += MpActCall(ref _mpResetActNoExitMi, t, mgr, "ResetAction", 2, model, true, " action");
        r += MpActCall(ref _mpResetEmoteMi, t, mgr, "ResetEmote", 1, model, null, " emote");
        if (idle)
        {
            // PlayCurrentState half of the Stop hand-back (forced on here, whatever `mpcfg reset` says).
            var keep = _mpReset;
            _mpReset = MpReset.Current;
            try { r += " · " + MpResetModel(d); } finally { _mpReset = keep; }
        }
        MpStageLog(r);
    }

    // One `(ZModel[, arg])` instance call on the anim manager; returns " name ok" / " name FAILED …" for the log line.
    private string MpActCall(ref MethodInfo? mi, Type t, object mgr, string name, int argc, object model, object? arg, string tag)
    {
        try
        {
            mi ??= ApFindMethod(t, name, argc, ApInst, "ZModel");
            if (mi == null) return tag + " NOT FOUND";
            mi.Invoke(mgr, argc == 1 ? new[] { model } : new[] { model, arg! });
            return tag + " ok";
        }
        catch (Exception ex) { return tag + " FAILED " + ApMsg(ex); }
    }
}
