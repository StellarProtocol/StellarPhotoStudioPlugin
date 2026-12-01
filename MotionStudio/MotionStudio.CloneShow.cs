using System;
using System.Collections;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — make absent-player models DRAW, and hide the weapon on cloned players. Shared by the Clone player stage
// clones (MotionStudio.Clone.cs) and the ghost probe (mpghostshow / mpghostplay, .Ghost*.cs): ONE re-assert pass
// covers both, so they never fight over a model.
//
// Why (ECS-Animation-Rukhanka.md "Absent-player ghost VISIBLE"): GenModelByLuaSocialData AND CloneModel(…, ECS) put the
// model on Unity layer 30 'Invisible' (not in Camera.main's culling mask). The in-game fix (aec80aa, mpghostshow) copies
// your model's layer 10 'Player' onto it; streaming / attr refreshes put render state back (Model-Rendering-Control.md),
// so it is re-asserted every MpGhostShowEvery (0.4 s) while a ghost or clone exists. The steps kept (bits of
// _mpVisSteps, `mpclone steps <hex>` switches them for an in-game isolation — which one is really needed is not known):
//   1  ZModel.SetAttrGoLayer(<your layer>)
//   2  ZModelHelper.SetRenderLayerMaskByRenderType(model, RENDERING_LAYER_MASK_DEFAULT, All — or All minus Weapon on a
//      clone whose weapon is hidden, so DEFAULT never touches the weapon parts)
//   4  ECSModelResourceManager.SetLayer(uid, <your layer>)
//   8  ECSModelResourceManager.SetRenderLayerMask(uid, <your ECS renderingLayerMask_>)
//   16 weapon hide (clones only): SetRenderLayerMaskByRenderType(model, RENDERING_LAYER_MASK_INVISIBLE, Weapon = 24576),
//      sent LAST in the same pass. The weapon is its own render part (WeaponR 13 / WeaponL 14) registered in the model's
//      RenderComp — its own ECS object with its own uid, so the uid-level steps 4/8 on the BODY uid don't reach it, and the
//      by-render-type mask is the game's own per-part hide (verified on the local player's ECS model, Model-Rendering-
//      Control.md). The weapon streams in after the body → the re-assert catches it. ⚠️ Not yet seen on an ECS CLONE.
//   32 keep the classic helper model alive until the clone is removed (default OFF = recycled as soon as the clone is in)
//   64 once, when a clone joins the stage: RenderComp.SetRenderActive(true, every source) — part of the validated
//      mpghostshow run, but the diag showed the renderers already enabled, so it is not re-asserted (reflection, cold)
// Never ECSZModelGameObject.SetRenderActive (throws NotImplementedException). The pass costs no reflection: every call is
// bound once into a delegate (expression trees bind IL2CPP proxies fine — Plugin-Performance-Rules.md §6) and the layer /
// masks are read once per login from your model, so a pass is a few native calls per model and 0 B.
internal sealed partial class MotionStudio
{
    private const int MpVisGoLayer = 1, MpVisMask = 2, MpVisEcsLayer = 4, MpVisEcsMask = 8, MpVisNoWeapon = 16, MpVisKeepHelper = 32,
                      MpVisRenderActive = 64;
    private const int MpVisDefaultSteps = MpVisGoLayer | MpVisMask | MpVisEcsLayer | MpVisEcsMask | MpVisNoWeapon | MpVisRenderActive;
    private const uint MpWeaponRender = 24576u;                        // EModelRenderMask.Weapon = WeaponR 8192 | WeaponL 16384
    private const uint MpBodyRender = MpAllRender & ~MpWeaponRender;   // every part but the weapon

    private int _mpVisSteps = MpVisDefaultSteps;   // probe-tunable, not persisted

    private static bool _mpVisBound, _mpVisBindTried;
    private static Action<object, int>? _mpSetGoLayer;
    private static Action<object, uint, uint>? _mpSetMaskByType;
    private static Action<uint, int>? _mpEcsSetLayer;
    private static Action<uint, uint>? _mpEcsSetMask;
    private static uint _mpMaskDefault = 1u, _mpMaskInvisible;

    private int _mpVisLayer = -1;      // your model's layer (-1 = read it on the next pass; reset at logout)
    private uint _mpVisEcsMask;
    private bool _mpVisErrLogged;

    // ── re-assert pass (Anim Probe 4 Hz poll → every MpGhostShowEvery) ────────────────────────────────────────────
    private void MpGhostShowTick()
    {
        if (MpNow < _mpGhostShowNext) return;
        _mpGhostShowNext = MpNow + MpGhostShowEvery;
        if (_services.ClientState.Phase != Stellar.Abstractions.Domain.GamePhase.World || !MpVisReady()) return;
        bool any = false;
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Ghost: not 0, Model: { } m } d) { any = true; MpVisApply(m, d.Uid, d.NoWeapon); }
        if (_mpGhostShowOn)
            foreach (var g in _mpGhosts)
            {
                any = true;
                if (g.Uid == 0) { try { g.Uid = ApModelOf(g.Model).Uid; } catch { } }   // probe ghosts only, until the uid is in
                MpVisApply(g.Model, g.Uid, false);
            }
        if (!any) _mpGhostShowOn = false;
    }

    // One model: the kept steps in order, weapon hide last. A failing call is logged once per login (cold).
    private void MpVisApply(object model, uint uid, bool hideWeapon)
    {
        int st = _mpVisSteps;
        bool noWeapon = hideWeapon && (st & MpVisNoWeapon) != 0;
        try
        {
            if ((st & MpVisGoLayer) != 0) _mpSetGoLayer!(model, _mpVisLayer);
            if ((st & MpVisMask) != 0) _mpSetMaskByType!(model, _mpMaskDefault, noWeapon ? MpBodyRender : MpAllRender);
            if (uid != 0)
            {
                if ((st & MpVisEcsLayer) != 0) _mpEcsSetLayer!(uid, _mpVisLayer);
                if ((st & MpVisEcsMask) != 0) _mpEcsSetMask!(uid, _mpVisEcsMask);
            }
            if (noWeapon) _mpSetMaskByType!(model, _mpMaskInvisible, MpWeaponRender);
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
                   $"INVISIBLE 0x{_mpMaskInvisible:X}, steps 0x{_mpVisSteps:X}");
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
