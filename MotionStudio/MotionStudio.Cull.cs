using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using Stellar.Abstractions.Domain;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio — dancer culling levers (`mpcull`). Bug 2026-11-18: under the MMD camera (route brain), after a hard cut a
// dancer — a Clone player copy in a close-up — showed ONLY its head + hair for the whole shot (still missing while Frozen,
// back at the next cut). KB MMD-Camera.md §"Missing body after a cut". Static findings (release_3.7 dump.cs + GameAssembly):
//   • BOUNDS (the lead): this Rukhanka fork has NO bone-driven skinned-bounds job. SkinnedMeshBounds is written once, from
//     the mesh's bind-pose AABB (ECSModelSyncSystem.SetECSModelMeshMaterialJob, ≈1430427), and only COPIED to the renderers'
//     RenderBounds (AnimationApplicationSystem.CopySkinnedMeshBoundsToChildRenderers, ≈1423364). So a body's culling box
//     stays around the MODEL ORIGIN while Hip_J translation (Snow Halation formation, ≈4 m) carries the drawn body away;
//     a narrow close-up on the dancer misses the origin box → Entities Graphics frustum-culls the body. The head + hair
//     are a separate model attached to the head bone, so their box moves with the head and survives.
//   • updateWhenOffscreen: ECSZModelGameObject.SetUpdateWhenOffscreen is `mov [rcx+0x10],dl; ret` (RVA 0xB80A70) — a
//     dead field store on ECS models. Kept as a lever only to prove it changes nothing (default off).
//   • LOD: ZModel.getLod (0x41E19B0) = screen size (radius² / (dist² · tan²(fov/2))) from CameraManager.trans_ (= the
//     camera we write), head and body checked separately against ZModelLodManager Head/BodyLod{0,1,2}SqrRH; it never
//     returns ECulling (max ELod3). The lever forces Lod0 thresholds to 0 (global, restored) + lifts a dancer's
//     LodLimit = ECulling to ELod0.
//   • camera fade: CameraAlphaCheckComp (entity component; <3 m, 50°) sets the ENTITY camera alpha → only You can be
//     faded (copies / clones are entity-less models) and it fades every part, not the body alone. Lever = re-assert
//     ZEntityHelper.SetEntityCameraAlpha(PlayerEnt, 1).
// Active while a group is on stage AND the MMD camera drives the view (scope `camera`, default) or always (scope `stage`).
// The expensive apply (reflection + the bounds chunk scan, ~40 ms with 9 dancers) runs ONCE at activation and on dancer
// changes; the 10 Hz tick (before its idle early-out, so Stop restores with the window closed) only runs a cheap 2 Hz
// cycle — MotionStudio.CullLevers.cs (scheduling, bound lod0/camfade) + .CullCache.cs (bounds address cache +
// 3 s verify). Everything changed is restored when the scope ends, on Stop, on `off`, and in MpShutdown.
//   mpcull status [slot]           levers, costs (cheap cycle / full passes / verify / rewrites), LOD manager, per dancer: useCulling / LodLimit / LOD head+body / offscreen /
//                                  alpha; with a slot: every render entity's bounds vs the animated hip + a frustum test
//   mpcull offscreen|lod0|bounds|camfade on|off
//   mpcull bounds pad <m>          half-size of the enlarged culling box (default 6 m)
//   mpcull scope camera|stage
internal sealed partial class MotionStudio
{
    private const float MpCullEvery = 0.5f;

    private bool _mpCullOffscreen, _mpCullLod0 = true, _mpCullBounds = true, _mpCullCamFade = true, _mpCullStage;
    private float _mpCullPad = 6f;
    private bool _mpCullActive;
    private float _mpCullNext;
    private int _mpCullPasses;
    private double _mpCullUsMax, _mpCullUsSum;
    private string _mpCullErr = "";

    // lod0: the manager's Lod0 thresholds as found (NaN = not saved) + dancers whose LodLimit we lifted (by object ptr).
    private float _mpCullHeadLod0 = float.NaN, _mpCullBodyLod0 = float.NaN;
    private readonly Dictionary<IntPtr, int> _mpCullLodLimit = new();
    // offscreen: per model ptr the (ECS field, RendererComp property) values before we set them.
    private readonly Dictionary<IntPtr, (bool? ecs, bool? comp)> _mpCullOffOrig = new();

    private bool MpCullAnyLever => _mpCullOffscreen || _mpCullLod0 || _mpCullBounds || _mpCullCamFade;

    // 10 Hz (MpTickFn, before the idle early-out): a few bool checks while nothing is active.
    private void MpCullTick()
    {
        bool want = MpCullAnyLever && MpGroupActive && (_mpCamOn || _mpCullStage) && _services.ClientState.Phase == GamePhase.World;
        if (!want) { if (_mpCullActive) MpCullRestore(MpGroupActive ? "scope ended" : "group stopped"); return; }
        // Loading screen inside the world: pause, don't restore — but cached pointers / bound instances die with the map.
        if (!MpInWorld())
        {
            if (_mpCullBuilt) { MpCullDropCaches(); MpCullWantFull("after loading screen", 1f, false); }
            return;
        }
        if (!_mpCullActive)
        {
            _mpCullActive = true; _mpCullNext = 0f;
            _mpCullPasses = 0; _mpCullUsSum = 0; _mpCullUsMax = 0; _mpCullAllocMax = 0; MpCbResetCosts();
            MpCullWantFull("activation", 0f, force: true);
            MsInfo($"[MpCull] on ({MpCullLevers()})");
        }
        if (MpNow < _mpCullNext) return;
        _mpCullNext = MpNow + MpCullEvery;
        MpCullCycle();   // MotionStudio.CullLevers.cs
    }

    private void MpCullRestore(string why)
    {
        _mpCullActive = false;
        try { MpCullLodRestore(); } catch (Exception ex) { _services.Log.Warning($"[MpCull] lod restore: {ApMsg(ex)}"); }
        try { MpCullOffRestore(); } catch (Exception ex) { _services.Log.Warning($"[MpCull] offscreen restore: {ApMsg(ex)}"); }
        try { MpCbRestore(); } catch (Exception ex) { _services.Log.Warning($"[MpCull] bounds restore: {ApMsg(ex)}"); }
        MpCullDropCaches();
        _mpCullFullReason = null; _mpCullFullForce = false;
        MsInfo($"[MpCull] off ({why}); cheap cycle {_mpCullPasses}x avg {(_mpCullPasses > 0 ? _mpCullUsSum / _mpCullPasses : 0):0} µs max {_mpCullUsMax:0} µs; " +
                           $"bounds full passes {_mpCbFullN} (max {_mpCbFullUsMax / 1000:0.0} ms), verify {_mpCbVerifyN}x avg " +
                           $"{(_mpCbVerifyN > 0 ? _mpCbVerUsSum / _mpCbVerifyN : 0):0} µs max {_mpCbVerUsMax:0} µs, rewrites {_mpCbRewrites}, invalidations {_mpCbInvalidN}");
    }

    // Logout / dispose (MpShutdown — models still alive).
    private void MpCullShutdown() { if (_mpCullActive) MpCullRestore("logout / dispose"); }

    // Every dancer model on stage: You (fresh lookup) + ready copies. Cold-ish: one pass per MpCullEvery.
    private List<(int slot, object model)> MpCullModels()
    {
        var list = new List<(int, object)>();
        try { if (ApPlayerEntity() is { } ent && ApGet(ent, "Model") is { } me) list.Add((0, me)); } catch { }
        for (int i = 1; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Ready: true, Model: { } m }) list.Add((i, m));
        return list;
    }

    private static IntPtr MpCullPtr(object o) => o is Il2CppInterop.Runtime.InteropTypes.Il2CppObjectBase b ? b.Pointer : IntPtr.Zero;

    // ── lod0 ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCullLodApply()
    {
        var mgr = ApSingleton("Panda.ZGame.ZModelLodManager");
        if (mgr != null)
        {
            if (float.IsNaN(_mpCullHeadLod0) && ApGet(mgr, "HeadLod0SqrRH") is float h && ApGet(mgr, "BodyLod0SqrRH") is float b)
            { _mpCullHeadLod0 = h; _mpCullBodyLod0 = b; }
            // metric > threshold ⇒ ELod0 (getLod); 0 ⇒ every model at any distance. Re-asserted: a map load may reset it.
            if (!float.IsNaN(_mpCullHeadLod0))
            {
                if (ApGet(mgr, "HeadLod0SqrRH") is float hc && hc != 0f) MpSetProp(mgr, "HeadLod0SqrRH", 0f);
                if (ApGet(mgr, "BodyLod0SqrRH") is float bc && bc != 0f) MpSetProp(mgr, "BodyLod0SqrRH", 0f);
            }
        }
        foreach (var (_, model) in MpCullModels())
            if (ApGet(model, "LodLimit") is { } lim && Convert.ToInt32(lim, CultureInfo.InvariantCulture) == 5) MpCullLodLift(model);   // ECulling
    }

    // LodLimit ECulling → ELod0 (as the ghost probe does), original kept for restore. Cold (reflection): full pass, or the
    // 3 s fast check (CullLevers.cs) when the game set ECulling again.
    private void MpCullLodLift(object model)
    {
        if (ApGet(model, "LodLimit") is not { } lim) return;
        var ptr = MpCullPtr(model);
        if (!_mpCullLodLimit.ContainsKey(ptr)) _mpCullLodLimit[ptr] = Convert.ToInt32(lim, CultureInfo.InvariantCulture);
        ApCall(model, "SetLodLimit", Enum.ToObject(lim.GetType(), 1));
    }

    private void MpCullLodRestore()
    {
        if (!float.IsNaN(_mpCullHeadLod0) && ApSingleton("Panda.ZGame.ZModelLodManager") is { } mgr)
        {
            MpSetProp(mgr, "HeadLod0SqrRH", _mpCullHeadLod0);
            MpSetProp(mgr, "BodyLod0SqrRH", _mpCullBodyLod0);
        }
        _mpCullHeadLod0 = _mpCullBodyLod0 = float.NaN;
        if (_mpCullLodLimit.Count > 0)
            foreach (var (_, model) in MpCullModels())   // only models still ours (a recycled copy may be pooled for someone else)
                if (_mpCullLodLimit.TryGetValue(MpCullPtr(model), out var old) && ApGet(model, "LodLimit") is { } lim)
                    ApCall(model, "SetLodLimit", Enum.ToObject(lim.GetType(), old));
        _mpCullLodLimit.Clear();
    }

    // ── offscreen (proven dead on ECS models; kept to show it) ───────────────────────────────────────────────────
    private void MpCullOffApply()
    {
        foreach (var (_, model) in MpCullModels())
        {
            var m = ApModelOf(model);
            var comp = ApGet(model, "RenderComp") is { } rc ? ApCastIfRuntime(rc, "Panda.ZGame.RendererComp") : null;
            var ptr = MpCullPtr(model);
            if (!_mpCullOffOrig.ContainsKey(ptr))
                _mpCullOffOrig[ptr] = (m.Ecs != null ? ApCall(m.Ecs, "GetUpdateWhenOffscreen") as bool? : null,
                                       comp != null ? ApGet(comp, "UpdateWhenOffScreen") as bool? : null);
            if (m.Ecs != null) ApCall(m.Ecs, "SetUpdateWhenOffscreen", true);
            if (comp != null && ApGet(comp, "UpdateWhenOffScreen") is false) MpSetProp(comp, "UpdateWhenOffScreen", true);
        }
    }

    private void MpCullOffRestore()
    {
        if (_mpCullOffOrig.Count == 0) return;
        foreach (var (_, model) in MpCullModels())
        {
            if (!_mpCullOffOrig.TryGetValue(MpCullPtr(model), out var o)) continue;
            var m = ApModelOf(model);
            if (o.ecs is bool e && m.Ecs != null) ApCall(m.Ecs, "SetUpdateWhenOffscreen", e);
            if (o.comp is bool c && ApGet(model, "RenderComp") is { } rc && ApCastIfRuntime(rc, "Panda.ZGame.RendererComp") is { } comp)
                MpSetProp(comp, "UpdateWhenOffScreen", c);
        }
        _mpCullOffOrig.Clear();
    }

    // camfade (You only — the camera alpha is an ENTITY attribute): bound + re-asserted in MotionStudio.CullLevers.cs.

    // Property write up the declared chain (IL2CPP fields surface as properties). Cold paths only.
    private static void MpSetProp(object o, string name, object value)
    {
        for (var t = o.GetType(); t != null; t = t.BaseType)
            if (t.GetProperty(name, ApInst) is { CanWrite: true } p) { p.SetValue(o, value); return; }
        throw new MissingMemberException(o.GetType().FullName, name);
    }

    private string MpCullLevers() =>
        $"offscreen {(_mpCullOffscreen ? "on" : "off")}, lod0 {(_mpCullLod0 ? "on" : "off")}, bounds {(_mpCullBounds ? "on" : "off")} " +
        $"(pad {_mpCullPad.ToString("0.#", CultureInfo.InvariantCulture)} m), camfade {(_mpCullCamFade ? "on" : "off")}, scope {(_mpCullStage ? "stage" : "camera")}";
}
