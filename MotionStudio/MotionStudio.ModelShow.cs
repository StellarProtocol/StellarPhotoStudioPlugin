using System;
using System.Linq.Expressions;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — make our own non-copy models DRAW: the Add monster models (MotionStudio.Monster.cs). Clone player summons
// are kept visible (and weaponless) by the framework's summon service, so this pass skips them (MpGhostOnStage /
// MpGhostShowTick) — two passes on one model would fight. Until PS 4cc57ed this file (then MotionStudio.CloneShow.cs) also
// hid the cloned players' weapon and kept / recycled their classic helper model.
//
// Why (ECS-Animation-Rukhanka.md "Absent-player ghost VISIBLE"): GenModelByLuaSocialData AND CloneModel(…, ECS) put the
// model on Unity layer 30 'Invisible' (not in Camera.main's culling mask). The in-game fix (aec80aa, mpghostshow) copies
// your model's layer 10 'Player' onto it; streaming / attr refreshes put render state back (Model-Rendering-Control.md),
// so it is re-asserted every MpGhostShowEvery (0.4 s) while such a model is on the stage. The steps (bits of MpVisSteps;
// which one is really needed was never isolated):
//   1  ZModel.SetAttrGoLayer(<your layer>)
//   2  ZModelHelper.SetRenderLayerMaskByRenderType(model, RENDERING_LAYER_MASK_DEFAULT, All)
//   4  ECSModelResourceManager.SetLayer(uid, <your layer>)
//   8  ECSModelResourceManager.SetRenderLayerMask(uid, <your ECS renderingLayerMask_>)
// Never ECSZModelGameObject.SetRenderActive (throws NotImplementedException). The pass costs no reflection: every call is
// bound once into a delegate (expression trees bind IL2CPP proxies fine — Plugin-Performance-Rules.md §6) and the layer /
// masks are read once per login from your model, so a pass is a few native calls per model and 0 B. HIDE ME
// (MotionStudio.HideMe.cs) shares the bound mask call and the DEFAULT / INVISIBLE masks.
internal sealed partial class MotionStudio
{
    private const int MpVisGoLayer = 1, MpVisMask = 2, MpVisEcsLayer = 4, MpVisEcsMask = 8;
    private const int MpVisSteps = MpVisGoLayer | MpVisMask | MpVisEcsLayer | MpVisEcsMask;

    private static bool _mpVisBound, _mpVisBindTried;
    private static Action<object, int>? _mpSetGoLayer;
    private static Action<object, uint, uint>? _mpSetMaskByType;
    private static Action<uint, int>? _mpEcsSetLayer;
    private static Action<uint, uint>? _mpEcsSetMask;
    private static uint _mpMaskDefault = 1u, _mpMaskInvisible;

    private int _mpVisLayer = -1;      // your model's layer (-1 = read it on the next pass; reset at logout)
    private uint _mpVisEcsMask;
    private bool _mpVisErrLogged;

    // ── re-assert pass (engine 4 Hz poll → every MpGhostShowEvery, while a monster is on the stage) ─────────────────
    private void MpGhostShowTick()
    {
        if (MpNow < _mpGhostShowNext) return;
        _mpGhostShowNext = MpNow + MpGhostShowEvery;
        if (_services.ClientState.Phase != Stellar.Abstractions.Domain.GamePhase.World || !MpVisReady()) return;
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Ghost: not 0, Summon: null, Model: { } m } d) MpVisApply(m, d.Uid);
    }

    // One model: the steps in order. A failing call is logged once per login (cold).
    private void MpVisApply(object model, uint uid)
    {
        const int st = MpVisSteps;
        try
        {
            if ((st & MpVisGoLayer) != 0) _mpSetGoLayer!(model, _mpVisLayer);
            if ((st & MpVisMask) != 0) _mpSetMaskByType!(model, _mpMaskDefault, MpAllRender);
            if (uid != 0)
            {
                if ((st & MpVisEcsLayer) != 0) _mpEcsSetLayer!(uid, _mpVisLayer);
                if ((st & MpVisEcsMask) != 0) _mpEcsSetMask!(uid, _mpVisEcsMask);
            }
        }
        catch (Exception ex)
        {
            if (_mpVisErrLogged) return;
            _mpVisErrLogged = true;
            MpStageLog($"visibility pass failed (uid {uid}): {ApMsg(ex)} — logged once");
        }
    }

    // Bind the four calls once; read your layer + ECS mask once per login.
    private bool MpVisReady()
    {
        if (!_mpVisBound)
        {
            if (_mpVisBindTried) return false;
            _mpVisBindTried = true;
            try { MpVisBind(); _mpVisBound = true; }
            catch (Exception ex) { MpStageLog($"visibility: bind failed {ApMsg(ex)} — clones will stay invisible"); return false; }
        }
        if (_mpVisLayer >= 0) return true;
        int layer = -1;
        uint ecsMask = 0;
        try
        {
            var ent = ApPlayerEntity();
            if (ent != null && ApGet(ent, "Model") is { } me)
            {
                var am = ApModelOf(me);
                if (am.GoComp != null && ApGet(am.GoComp, "Layer") is int l) layer = l;
                if (am.Ecs != null && ApGet(am.Ecs, "renderingLayerMask_") is uint em) ecsMask = em;
            }
        }
        catch { }
        if (layer < 0) layer = MpStaticInt("Panda.Utility.ZLayerUtils", "LAYER_PLAYER") ?? 10;
        _mpVisLayer = layer;
        _mpVisEcsMask = ecsMask != 0 ? ecsMask : _mpMaskDefault;
        MpStageLog($"visibility: layer {_mpVisLayer}, ECS mask 0x{_mpVisEcsMask:X}, DEFAULT 0x{_mpMaskDefault:X}, " +
                   $"INVISIBLE 0x{_mpMaskInvisible:X}, steps 0x{MpVisSteps:X}");
        return true;
    }

    private static void MpVisBind()
    {
        var zm = StellarInterop.FindType("Panda.ZGame.ZModel") ?? throw new TypeLoadException("ZModel");
        var goLayer = ApFindMethod(zm, "SetAttrGoLayer", 1, ApInst, "Int32") ?? throw new MissingMethodException("ZModel", "SetAttrGoLayer");
        var o = Expression.Parameter(typeof(object), "o");
        var li = Expression.Parameter(typeof(int), "layer");
        _mpSetGoLayer = Expression.Lambda<Action<object, int>>(
            Expression.Call(Expression.Convert(o, goLayer.DeclaringType!), goLayer, li), o, li).Compile();

        var byType = MpFindStatic(ApModelHelper, "SetRenderLayerMaskByRenderType", 3, ps => true);
        var bp = byType.GetParameters();
        var mask = Expression.Parameter(typeof(uint), "mask");
        var part = Expression.Parameter(typeof(uint), "part");
        _mpSetMaskByType = Expression.Lambda<Action<object, uint, uint>>(
            Expression.Call(byType, Expression.Convert(o, bp[0].ParameterType), mask, Expression.Convert(part, bp[2].ParameterType)),
            o, mask, part).Compile();

        _mpEcsSetLayer = (Action<uint, int>)Delegate.CreateDelegate(typeof(Action<uint, int>),
            MpFindStatic(ApResMgr, "SetLayer", 2, ps => ps[0].ParameterType == typeof(uint) && ps[1].ParameterType == typeof(int)));
        _mpEcsSetMask = (Action<uint, uint>)Delegate.CreateDelegate(typeof(Action<uint, uint>),
            MpFindStatic(ApResMgr, "SetRenderLayerMask", 2, ps => ps[0].ParameterType == typeof(uint) && ps[1].ParameterType == typeof(uint)));

        // Static readonly data → PROPERTIES under Il2CppInterop; INVISIBLE may legitimately be 0, so check presence.
        _mpMaskDefault = MpStaticUInt("Panda.Utility.ZRenderingLayerUtils", "RENDERING_LAYER_MASK_DEFAULT")
                         ?? throw new MissingMemberException("ZRenderingLayerUtils", "RENDERING_LAYER_MASK_DEFAULT");
        _mpMaskInvisible = MpStaticUInt("Panda.Utility.ZRenderingLayerUtils", "RENDERING_LAYER_MASK_INVISIBLE")
                           ?? throw new MissingMemberException("ZRenderingLayerUtils", "RENDERING_LAYER_MASK_INVISIBLE");
    }

    private void MpVisReset() { _mpVisLayer = -1; _mpVisErrLogged = false; }
}
