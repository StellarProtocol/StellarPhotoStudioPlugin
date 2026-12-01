using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio `mpcull` — scheduling + the cheap re-assert paths (perf fix 2026-11-19; costs in MotionStudio.CullCache.cs
// header). The 2 Hz cycle (MpCullCycle) now only:
//   • hashes the dancer list from plain managed fields (MpCullSig: dancer object, copy ptr, uid, Ready, motion, clip) — a
//     change (copy added, clone landed, motion changed, copy recycled) schedules ONE full pass 1 s later;
//   • camfade: one bound static call on the cached player entity;
//   • every MpCbVerifyEvery: lod0 = two bound float getters (+ setters only if the game reset them) + a bound LodLimit
//     getter per dancer model; bounds = MpCbVerify.
// Everything reflective (ApSingleton/ApGet/ApCall, MpCullModels, the ECS collect) runs only in MpCullFull: at activation,
// on a dancer change, on a lever/pad command, after a loading screen, and when a verify finds the cache invalid — at most
// once per MpCbFullMinGap except the forced ones (activation, command).
internal sealed partial class MotionStudio
{
    private bool _mpCullBuilt;                 // lever caches match the current dancers
    private string? _mpCullFullReason;         // a full pass is wanted (why), null = none
    private float _mpCullFullDue, _mpCullLastFull = -999f;
    private bool _mpCullFullForce;             // skip the MpCbFullMinGap throttle
    private long _mpCullSig;
    private long _mpCullAllocMax;

    // lod0: bound against the ZModelLodManager instance + per dancer model (rebuilt every full pass).
    private Func<float>? _mpLodGetH, _mpLodGetB;
    private Action<float>? _mpLodSetH, _mpLodSetB;
    private readonly List<(object model, Func<object, int> lim)> _mpLodModels = new();
    private readonly Dictionary<Type, Func<object, int>?> _mpLodLimGet = new();
    // camfade: the player entity (per full pass) + SetEntityCameraAlpha(ent, 1) bound once.
    private object? _mpCullPlayerEnt;
    private Action<object>? _mpCamFadeFn;

    private void MpCullWantFull(string why, float delay, bool force)
    {
        if (_mpCullFullReason == null || force) { _mpCullFullReason = why; _mpCullFullDue = MpNow + delay; }
        _mpCullFullForce |= force;
    }

    // Loading screen / restore: every cached pointer and bound instance may die with the map.
    private void MpCullDropCaches()
    {
        MpCbDrop();
        _mpCullBuilt = false;
        _mpLodModels.Clear();
        _mpLodGetH = _mpLodGetB = null; _mpLodSetH = _mpLodSetB = null;
        _mpCullPlayerEnt = null;
    }

    // Plain managed fields only (no game calls, no allocation).
    private long MpCullSig()
    {
        long h = _mpCopyCount;
        for (int i = 0; i <= _mpCopyCount && i < _mpDancers.Length; i++)
        {
            h *= 1000003;
            if (_mpDancers[i] is not { } d) continue;
            h ^= RuntimeHelpers.GetHashCode(d) ^ ((long)d.Ptr << 1) ^ ((long)d.Uid << 32) ^ (d.Ready ? 0x5bd1e995L : 0L)
                 ^ ((long)RuntimeHelpers.GetHashCode(d.Motion) << 16) ^ ((long)RuntimeHelpers.GetHashCode(d.Clip) << 24);
        }
        return h;
    }

    // Every MpCullEvery from MpCullTick while active.
    private void MpCullCycle()
    {
        long sig = MpCullSig();
        if (sig != _mpCullSig)
        {
            _mpCullSig = sig;
            _mpLodModels.Clear();   // a recycled copy may already belong to someone else: stop touching it now
            if (_mpCullBuilt) MpCullWantFull("dancer joined / changed", 1f, false);
        }
        if (!_mpCullBuilt && _mpCullFullReason == null)
            MpCullWantFull(_mpCbInvalidWhy.Length > 0 ? "cache invalid: " + _mpCbInvalidWhy : "rebuild", 0f, false);
        if (_mpCullFullReason != null && MpNow >= _mpCullFullDue && (_mpCullFullForce || MpNow - _mpCullLastFull >= MpCbFullMinGap))
        { MpCullFull(); return; }

        long t0 = Stopwatch.GetTimestamp(), a0 = GC.GetAllocatedBytesForCurrentThread();
        try
        {
            if (_mpCullCamFade && _mpCamFadeFn != null && _mpCullPlayerEnt != null) _mpCamFadeFn(_mpCullPlayerEnt);
            if (MpNow >= _mpCbNextVerify)
            {
                _mpCbNextVerify = MpNow + MpCbVerifyEvery;
                if (_mpCullLod0) MpCullLodFast();
                if (_mpCullBounds && !MpCbVerify()) _mpCullBuilt = false;
            }
        }
        catch (Exception ex) { _mpCullErr = ApMsg(ex); _services.Log.Warning($"[MpCull] cycle: {_mpCullErr}"); _mpCullBuilt = false; }
        long alloc = GC.GetAllocatedBytesForCurrentThread() - a0;
        if (alloc > _mpCullAllocMax) _mpCullAllocMax = alloc;
        double us = (Stopwatch.GetTimestamp() - t0) * 1e6 / Stopwatch.Frequency;
        _mpCullPasses++; _mpCullUsSum += us; if (us > _mpCullUsMax) _mpCullUsMax = us;
    }

    // The expensive pass for every lever (reflection + the bounds collect). Scheduled through MpCullWantFull only.
    private void MpCullFull()
    {
        string why = _mpCullFullReason ?? "rebuild";
        _mpCullFullReason = null; _mpCullFullForce = false; _mpCullLastFull = MpNow;
        try
        {
            _mpCullSig = MpCullSig();
            if (_mpCullLod0) { MpCullLodApply(); MpCullLodBind(); }
            if (_mpCullOffscreen) MpCullOffApply();
            if (_mpCullCamFade) { MpCullCamFadeBind(); if (_mpCullPlayerEnt != null) _mpCamFadeFn?.Invoke(_mpCullPlayerEnt); }
            if (_mpCullBounds) MpCbFull(why);   // MotionStudio.CullCache.cs (logs its own cost)
            _mpCullBuilt = !_mpCullBounds || _mpCbCached;
        }
        catch (Exception ex) { _mpCullErr = ApMsg(ex); _services.Log.Warning($"[MpCull] full pass ({why}): {_mpCullErr}"); _mpCullBuilt = false; }
        _mpCbNextVerify = MpNow + MpCbVerifyEvery;
    }

    // ── lod0 ─────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCullLodBind()
    {
        _mpLodGetH = _mpLodGetB = null; _mpLodSetH = _mpLodSetB = null;
        if (ApSingleton("Panda.ZGame.ZModelLodManager") is { } mgr)
        {
            try { (_mpLodGetH, _mpLodSetH) = MpBindFloatProp(mgr, "HeadLod0SqrRH"); (_mpLodGetB, _mpLodSetB) = MpBindFloatProp(mgr, "BodyLod0SqrRH"); }
            catch (Exception ex) { _mpLodGetH = _mpLodGetB = null; _services.Log.Warning($"[MpCull] bind LOD thresholds failed: {ApMsg(ex)}"); }
        }
        _mpLodModels.Clear();
        foreach (var (_, model) in MpCullModels())
        {
            var t = model.GetType();
            if (!_mpLodLimGet.TryGetValue(t, out var g))
            {
                try { g = MpBindIntGetter(t, "LodLimit"); }
                catch (Exception ex) { g = null; _services.Log.Warning($"[MpCull] bind {t.Name}.LodLimit failed: {ApMsg(ex)}"); }
                _mpLodLimGet[t] = g;
            }
            if (g != null) _mpLodModels.Add((model, g));
        }
    }

    // Steady state: 2 bound getter calls + 1 per dancer; a setter / SetLodLimit only when the game reset something.
    private void MpCullLodFast()
    {
        if (!float.IsNaN(_mpCullHeadLod0))
        {
            if (_mpLodGetH != null && _mpLodGetH() != 0f) _mpLodSetH!(0f);
            if (_mpLodGetB != null && _mpLodGetB() != 0f) _mpLodSetB!(0f);
        }
        for (int i = 0; i < _mpLodModels.Count; i++)
        {
            var (model, lim) = _mpLodModels[i];
            if (lim(model) == 5) MpCullLodLift(model);   // ECulling again (rare → reflection is fine)
        }
    }

    // Getter + setter of a float property (found up the declared chain) on a fixed instance.
    private static (Func<float>, Action<float>) MpBindFloatProp(object o, string name)
    {
        var p = MpFindProp(o.GetType(), name) ?? throw new MissingMemberException(o.GetType().FullName, name);
        var inst = Expression.Constant(o, p.DeclaringType!);
        var v = Expression.Parameter(typeof(float), "v");
        var get = Expression.Lambda<Func<float>>(Expression.Convert(Expression.Property(inst, p), typeof(float))).Compile();
        var set = Expression.Lambda<Action<float>>(Expression.Assign(Expression.Property(inst, p), Expression.Convert(v, p.PropertyType)), v).Compile();
        return (get, set);
    }

    // object → (int)obj.Prop for one runtime wrapper type (enum props convert to their int value).
    private static Func<object, int>? MpBindIntGetter(Type t, string name)
    {
        var p = MpFindProp(t, name);
        if (p == null) return null;
        var o = Expression.Parameter(typeof(object), "o");
        return Expression.Lambda<Func<object, int>>(
            Expression.Convert(Expression.Property(Expression.Convert(o, p.DeclaringType!), p), typeof(int)), o).Compile();
    }

    private static System.Reflection.PropertyInfo? MpFindProp(Type? t, string name)
    {
        for (; t != null; t = t.BaseType)
            if (t.GetProperty(name, ApInst) is { } p && p.GetIndexParameters().Length == 0) return p;
        return null;
    }

    // ── camfade ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCullCamFadeBind()
    {
        _mpCullPlayerEnt = ApPlayerEntity();
        if (_mpCamFadeFn != null) return;
        try
        {
            var t = StellarInterop.FindType("Panda.ZGame.ZEntityHelper") ?? throw new TypeLoadException("ZEntityHelper");
            var mi = ApFindMethod(t, "SetEntityCameraAlpha", 2, ApStatic, "ZEntity") ?? throw new MissingMethodException("ZEntityHelper", "SetEntityCameraAlpha");
            var ps = mi.GetParameters();
            if (ps[0].ParameterType.IsByRef || ps[1].ParameterType != typeof(float)) throw new NotSupportedException("unexpected signature");
            var ent = Expression.Parameter(typeof(object), "ent");
            _mpCamFadeFn = Expression.Lambda<Action<object>>(
                Expression.Call(mi, Expression.Convert(ent, ps[0].ParameterType), Expression.Constant(1f)), ent).Compile();
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpCull] bind SetEntityCameraAlpha failed ({ApMsg(ex)}) — reflection fallback");
            _mpCamFadeFn = e => ApStaticCall("Panda.ZGame.ZEntityHelper", "SetEntityCameraAlpha", "ZEntity", e, 1f);
        }
    }
}
