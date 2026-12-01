using System;
using System.Globalization;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — FACE (diagnostic, no UI). Validates driving the game face from MMD morphs (あいうお / まばたき / 笑い …).
// Static research it tests: Knowledge Base\Face-Expression-Animation.md. Everything is client-side, no Harmony.
//
// How each API is reached (dump.cs release_3.7):
//   head anim comp  ZModel.AnimHeadComp (abstract property, 259199) → declared AnimHeadCompBase; on the ECS path the
//                   runtime type is ECSAnimHeadComp (252480), whose private controller_ is the ECSAnimHeadController
//                   (251439: curManualClips_[] / curLipClip_ / PlayLipClip).
//   blink           ZModel.GetZModelComp<T>() (259594, shared <object> instantiation → MakeGenericMethod(AnimBlinkComp));
//                   on/off = ZModelComp.Enabled (internal set, enabled_ 0x18). "stall" = intervalTime_ pushed far out.
//   look-at         static ZModelHelper.SetLookAtPos(ZModel, Vector3, bool main) / ResetLookAt(ZModel, bool) (261482/261490).
//   clip calls      AnimHeadCompBase.PlayManualClip / PlayDefault — abstract slots, Il2CppInterop dispatches virtually.
//
// Target: last arg `me` (default) or `copy<N>` = Motion Player stage copy N (_mpDancers[N], 1-based, as in mpstage).
internal sealed partial class MotionStudio
{
    private const string ApFaceBlinkT = "Panda.ZGame.AnimBlinkComp";

    private static object? ApFaceHeadComp(object model) => ApGet(model, "AnimHeadComp");

    private static object? ApFaceBlink(object model)
    {
        var t = StellarInterop.FindType(ApFaceBlinkT);
        var mi = t == null ? null : ApFindMethod(model.GetType(), "GetZModelComp", 0, ApInst, null);
        return mi == null ? null : mi.MakeGenericMethod(t!).Invoke(model, null);
    }

    // ── faceinfo ──────────────────────────────────────────────────────────────────────────────────────────────────

    // ── faceclip ──────────────────────────────────────────────────────────────────────────────────────────────────

    // ── facelip ───────────────────────────────────────────────────────────────────────────────────────────────────

    // ── faceblink ─────────────────────────────────────────────────────────────────────────────────────────────────

    // ── facedefault / facelook ────────────────────────────────────────────────────────────────────────────────────
}
