using System;
using System.Reflection;

namespace Stellar.PhotoStudio;

// Motion Studio — hand a CLONE PLAYER / MONSTER back to idle (user bug 2026-12-02: after Stop, the cloned players kept their
// dance while You stopped; photo copies of you were fine).
//
// Evidence (BepInEx log of the repro): Stop reached both clones — "[MpStage] stop: Qeno (slot 1, clone player) uid=234 …
// laid=True driven=True -> released, reset action ok · current ok (AnimCompBase)" — and the clones made before the saved
// line-up was rebuilt (uid 201 / 221) had been recycled ("copy N: recycled (uid …) (ghost)") and never played. So nothing
// was orphaned and nothing kept sending: the hand-back itself didn't take on a clone.
//
// Why [inferred, consistent with the log; `mpmouth stage` shows the layer state to confirm]: we play on body layer 0 and
// NEVER stop it (stopping layer 0 empties the base layer and the game never re-plays it, MotionStudio.Anim.cs header) —
// the hand-back relies on AnimComp.PlayCurrentState re-playing the game's current base state OVER our clip. On You and on
// a photo copy (CloneModelForPhoto of your entity) that state is the entity's idle. A Clone player / monster is a bare
// model (ZModelManager.CloneModel / GenerateModel, no ZEntity, no state machine driving it), so there is no game state for
// PlayCurrentState to re-play: the call returns "ok" and our clip stays the layer's source state (held, or — if the
// controller re-plays the manual state at speed 1 — dancing on by itself).
//
// Fix: for those dancers (Ghost != 0) the reset also plays the base IDLE state explicitly:
// AnimCompBase.PlayBaseState(EAnimBase.EIdle = 1, normalizedTime −1, param Vector2.zero, fade, stayLastFrame false,
// startTime −1) (dump.cs release_4.7 AnimCompBase 247581+, EAnimBase 162630). All by-value params (no `in` struct). The game's
// own bare UI models are idled the same way through their anim base (SetLuaAnimBase(AnimBaseData.Rent(EIdle)),
// equip_change_window_view.lua:127). Cold: Stop / a clone landing / an orphan sweep — reflection Invoke is fine.
internal sealed partial class MotionStudio
{
    private const int MpEAnimBaseIdle = 1;   // EAnimBase.EIdle
    private MethodInfo? _mpPlayBaseMi;
    private object?[]? _mpIdleArgs;          // built once from the bound parameter types

    // Returns " · idle ok" / " · idle …FAILED…" for the stop line.
    private string MpPlayIdle(object model)
    {
        try
        {
            var ac = ApGet(model, "AnimComp");
            if (ac == null) return " · idle: ANIMCOMP NULL";
            if (_mpPlayBaseMi == null)
            {
                _mpPlayBaseMi = ApFindMethod(ac.GetType(), "PlayBaseState", 6, ApInst, "EAnimBase");
                if (_mpPlayBaseMi == null) { ApLine("PlayBaseState(EAnimBase, …6) not found"); return " · idle: NOT FOUND"; }
                var ps = _mpPlayBaseMi.GetParameters();
                _mpIdleArgs = new[]
                {
                    Enum.ToObject(ApElem(ps[0].ParameterType), MpEAnimBaseIdle), (object)(-1f),
                    Activator.CreateInstance(ApElem(ps[2].ParameterType)), MpStopFade, false, -1d,
                };
            }
            _mpPlayBaseMi.Invoke(ac, _mpIdleArgs);
            ApLine("AnimComp.PlayBaseState(EIdle) ok");
            return " · idle ok";
        }
        catch (Exception ex) { ApLine($"PlayBaseState(EIdle) failed {ApMsg(ex)}"); return " · idle FAILED " + ApMsg(ex); }
    }
}
