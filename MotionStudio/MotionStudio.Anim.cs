using System;
using System.Globalization;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio — which animator layer we drive, how we hand the body back to the game, and when the photo copy is
// ready. Static findings behind it (ECS-Animation-Rukhanka.md, dump.cs release_3.7):
//   • Body layers = EAnimLayer {BaseLayer=0, UpperLayer=1, AdditiveLayer=2} (162072); the ECS layerIndex is that value.
//   • Layer 0 is OWNED by ECSAnimController (251092): it re-asserts idle through ECS state events (onBaseStateEnd →
//     PlayDefaultState) — the inferred reason a layer-0 PlayClip on the photo copy got overridden (copy kept idling).
//   • Stopping layer 0 EMPTIES the base layer and the game never re-plays it → "Me" froze in a weapon/upper pose. So we
//     NEVER StopAnimatorLayer(…, 0, …); with layer 0 configured we only forget our entry and let the reset re-play it.
//   • SetAnimatorLayerData(uid, int layer, speed, weight) (1429989) sets the layer's speed/weight only; blend mode + mask
//     are per layer in the controller blob. PlayClip's overrideAvatarMaskIndex −1 = the layer's own mask [inferred].
//     Layer 2 is likely Additive — don't use it.
//   • Clean hand-back: ZAnimActionPlayMgr.ResetAction(ZModel, noExitState=false) (161210, the photo UI uses it) and/or
//     ZModel.AnimComp (AnimCompBase, 259196) .PlayCurrentState(noneFade=false, frozenRecovery=false) (246395).
// Layer / mask / reset are runtime settings so they can be bisected in-game with the probe file channel (`mpcfg`), no
// rebuild. Defaults: layer 0, mask −1, reset both — user-confirmed in-game 11-18 on "Me" (layer 1 = upper-body masked,
// legs keep idling). Photo-copy clock fix (Play never advancing): MotionStudio.CopyFix.cs.
internal sealed partial class MotionStudio
{
    private enum MpReset { None, Action, Current, Both }

    private ushort _mpLayer = 0;              // layer the NEXT Play/Freeze uses (mpcfg layer)
    private int _mpMask = -1;                 // PlayClip overrideAvatarMaskIndex (mpcfg mask)
    private MpReset _mpReset = MpReset.Both;  // hand-back after Stop (mpcfg reset)
    private ushort _mpPlayLayer;              // layer the group on stage plays on (scrub / stop use it)

    private MethodInfo? _mpSetLayerMi, _mpResetActionMi, _mpPlayCurMi;
    private Type? _mpPlayCurType;

    // ── play / release ────────────────────────────────────────────────────────────────────────────────────────────
    // setLayer: SetAnimatorLayerData(uid, layer, 1, 1) first (a layer the game left at weight 0 would play invisibly).
    // Skipped on the ≤ 10 Hz scrub re-poses: same layer, already set.
    private bool MpPlayOn(ApClip c, uint uid, ushort layer, float fade, float speed, float norm, bool quiet, bool setLayer)
    {
        if (setLayer) MpSetLayerData(uid, layer, quiet);
        if (speed > 0f) MpCopyFix(uid);   // photo copy only: un-stop its clock (MotionStudio.CopyFix.cs)
        return ApClipPlayOn(c, uid, layer, fade, speed, norm, quiet, _mpMask);
    }

    private void MpSetLayerData(uint uid, ushort layer, bool quiet)
    {
        try
        {
            _mpSetLayerMi ??= ApFindMethod(StellarInterop.FindType(ApResMgr) ?? throw new TypeLoadException(ApResMgr),
                                           "SetAnimatorLayerData", 4, ApStatic, "UInt32");
            if (_mpSetLayerMi == null) { ApLine("SetAnimatorLayerData not found"); return; }
            _mpSetLayerMi.Invoke(null, new object[] { uid, (int)layer, 1f, 1f });
            if (!quiet) ApLine($"SetAnimatorLayerData(uid={uid}, layer={layer}, 1, 1) ok");
        }
        catch (Exception ex) { ApLine($"SetAnimatorLayerData failed {ApMsg(ex)}"); }
    }

    // Take our clip off a dancer. Never stops layer 0 (see header). reset = hand the body back to the game's own state
    // (configured by mpcfg reset): used on Stop / a new pick / shutdown, NOT when You walked away — there the game is
    // already driving locomotion and ResetAction / PlayCurrentState would restart (snap) the state it is in.
    // Returns what happened, for the per-dancer Stop log line (MotionStudio.Stop.cs) — a reset that fails on one copy
    // (e.g. no AnimComp on an ECS clone) used to be visible only in the diagnostics trace.
    private string MpRelease(MpDancer d, float fade, bool reset)
    {
        uint uid = d.Uid;
        ushort layer = _mpPlayLayer;
        string r = "released";
        if (uid != 0)
        {
            if (layer != 0) { try { ApStopLayer(uid, layer, fade); } catch (Exception ex) { r = $"stop layer {layer} failed {ApMsg(ex)}"; ApLine(r); } }
            else _apLayerClip.Remove((uid, 0));   // a later clip free must not stop the game's base layer either
        }
        return reset ? r + ", " + MpResetModel(d) : r + ", no reset";
    }

    // Cold (Stop / pick / shutdown): allocates the outcome string.
    private string MpResetModel(MpDancer d)
    {
        if (_mpReset == MpReset.None) return "reset off";
        // Fresh: You from PlayerEnt, a copy from its own model (never a model cached from an earlier copy).
        ApModel? m = d.IsYou ? (ApPlayerEntity() == null ? null : ApResolveModel(clone: false))
                             : d.Model == null ? null : ApModelOf(d.Model);
        if (m == null) return "reset: NO MODEL";
        string r = "reset";
        if (_mpReset is MpReset.Action or MpReset.Both)
        {
            try
            {
                var mgr = ApSingleton(ApAnimMgr);
                if (mgr == null) r += " action: NO MANAGER";
                else
                {
                    _mpResetActionMi ??= ApFindMethod(mgr.GetType(), "ResetAction", 2, ApInst, "ZModel");
                    if (_mpResetActionMi == null) { ApLine("ResetAction(ZModel,bool) not found"); r += " action: NOT FOUND"; }
                    else { _mpResetActionMi.Invoke(mgr, new object[] { m.Model, false }); ApLine("ResetAction(model, false) ok"); r += " action ok"; }
                }
            }
            catch (Exception ex) { ApLine($"ResetAction failed {ApMsg(ex)}"); r += " action FAILED " + ApMsg(ex); }
        }
        if (_mpReset is MpReset.Current or MpReset.Both)
        {
            try
            {
                var ac = ApGet(m.Model, "AnimComp");   // ZModel.AnimComp (abstract on ZModel, declared AnimCompBase)
                if (ac == null) { ApLine("AnimComp null"); return r + " · current: ANIMCOMP NULL"; }
                var t = ac.GetType();
                if (t != _mpPlayCurType) { _mpPlayCurType = t; _mpPlayCurMi = ApFindMethod(t, "PlayCurrentState", 2, ApInst, "Boolean"); }
                if (_mpPlayCurMi == null) { ApLine("PlayCurrentState(bool,bool) not found"); return r + " · current: NOT FOUND on " + t.Name; }
                _mpPlayCurMi.Invoke(ac, new object[] { false, false });
                ApLine("AnimComp.PlayCurrentState(false, false) ok");
                r += " · current ok (" + t.Name + ")";
            }
            catch (Exception ex) { ApLine($"PlayCurrentState failed {ApMsg(ex)}"); r += " · current FAILED " + ApMsg(ex); }
        }
        // Every non-You dancer: PlayCurrentState is no hand-back on a Clone player / monster (no game entity, bug 12-02)
        // and proved unreliable on a photo copy too (take 4, live Babel: OURS mp5 kept playing) — replay its landing idle
        // clip on L0 (MotionStudio.ReleaseIdle.cs); MpDancerLetGo then verifies L0 (MotionStudio.StopVerify.cs).
        if (!d.IsYou) r += MpPlayIdle(d, m.Model);
        return r;
    }

    // ── target readiness ──────────────────────────────────────────────────────────────────────────────────────────
    // A photo copy (CloneModelForPhoto loads asynchronously) is ready when ECSUid != 0 AND its mesh is in (GetMesh,
    // vertexCount > 0) AND the rig answers HasTransform(uid, "Hip_J") — a PlayClip sent before that returned a handle
    // but never showed. Polled by the 10 Hz tick while the copy loads (MotionStudio.Stage.cs), so a few
    // reflection calls per poll only during that window. Writes the flags onto the dancer (mpstage prints them).
    private static bool MpTargetReady(ApModel m, MpDancer d)
    {
        d.Uid = m.Uid;
        d.Mesh = d.Hip = false;
        if (m.Uid == 0 || m.Ecs == null) return false;
        try { d.Mesh = ApCall(m.Ecs, "GetMesh") is Mesh mesh && mesh.vertexCount > 0; } catch { }
        d.Hip = ApHasTransform(m.Uid, "Hip_J") == true;
        return d.Mesh && d.Hip;
    }
}
