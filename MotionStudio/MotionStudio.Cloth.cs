using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Services;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio — cloth-physics PROBE (no UI). Problem (11-18): while a dance plays, SKIRT cloth clips through the legs on
// every dancer (You, photo copies, cloned players). Cloth = ECS `ECSModel.DynamicboneSystem` (dump.cs 1426834), a Verlet
// Dynamic Bone port; its colliders are initialised from LocalTransform/Parent only (ColliderInitJob), so the suspicion is
// that colliders or particles carry stale state across our pose jumps (Play start, loop wrap, scrub, Move here).
//
// Lever: static ECSModelResourceManager.SetSwitchEnable(uint uid, ESwitch.DynamicBone = 2, bool) (1429886). It only
// QUEUES into SyncDataSingleton.syncSwitchMap (a hash map keyed by uid), applied by ECSModelSyncSystem in Initialization
// next frame. ⇒ an off and an on queued in the same frame collapse into the on (no reset). So a one-frame reset = off now,
// on from a LATER frame (Time.frameCount > the off frame) — the game's own `SitSystem.disableDynamicBoneOneFrame` (228792)
// is the precedent. No getter exists (switchBit is a BitField32), so "on/off" below is only what WE last set.
// ⚠️ Performance-Levers.md: per-model switches (incl. ECSZModelGameObject.SetDynamicBone) did NOT stop cloth on live crowd
// characters. This probe re-checks that with SetSwitchEnable + global enabled-component counts (MotionStudio.ClothDump.cs).
//
// Commands (out.txt):  mpcloth [status] · mpcloth off|on <slot|all> [switch|go|both] · mpcloth reset <slot|all> [switch|go|both]
//   · mpcloth autoreset on|off [jump on|off] · mpcloth dump [slot] · mpcloth tune (not implemented — see ClothDump.cs).
//   slot 0 = You, 1..20 = copies. `go` = ECSZModelGameObject.SetDynamicBone(bool) (manual commands only).
// Auto-reset (default OFF): one-frame switch reset per dancer at Play all start / a copy joining (its first PlayClip),
// Resume, Move here, and from the per-tick drive / frozen re-pose: shared time going BACKWARDS (loop wrap, scrub back) and,
// with `jump on` (default), any jump > 2 frames beyond the elapsed time. Hot path = one bool check when off, a few float
// compares when on; the switch call is a compiled delegate and the pending re-enables live in fixed arrays (0 B per frame).
internal sealed partial class MotionStudio
{
    private const int   MpClothSwitchDynBone = 2, MpClothPendMax = 2 * MpSlots;   // every dancer can be pending at once (+ manual resets)
    private const float MpClothJumpSec = 2f / 30f, MpClothBackEps = 1e-4f;
    private const byte  MpClothViaSwitch = 1, MpClothViaGo = 2;

    private bool _mpClothAuto, _mpClothJump = true;
    private float _mpClothLastAbs = -1f, _mpClothLastNow;
    private int _mpClothAutoResets, _mpClothAutoEvents;

    private readonly HashSet<uint> _mpClothOff = new();   // uids turned off by `mpcloth off` (auto-reset leaves them off)

    // Pending re-enables (fixed arrays, swap-remove): uid, the frame it was turned off, which lever, its model (go only).
    private readonly uint[] _mpClothPendUid = new uint[MpClothPendMax];
    private readonly int[] _mpClothPendFrame = new int[MpClothPendMax];
    private readonly byte[] _mpClothPendVia = new byte[MpClothPendMax];
    private readonly object?[] _mpClothPendEcs = new object?[MpClothPendMax];
    private int _mpClothPendN;
    private Action<float>? _mpClothTick;
    private bool _mpClothTicking;

    private delegate void MpSwitchFn(uint uid, bool on);
    private MpSwitchFn? _mpClothSw;
    private bool _mpClothSwTried;
    private MethodInfo? _mpClothSwMi;                      // reflection fallback (boxes; manual commands only)
    private object? _mpClothSwEnum;

    // ── switch binding ────────────────────────────────────────────────────────────────────────────────────────────
    // SetSwitchEnable(uint, ESwitch, bool) compiled as a static call with ESwitch.DynamicBone baked in (expression trees
    // bind interop statics fine — Plugin-Performance-Rules.md §6). Retried until the type is loaded.
    private MpSwitchFn? MpClothSwitch()
    {
        if (_mpClothSw != null || _mpClothSwTried) return _mpClothSw;
        var t = StellarInterop.FindType(ApResMgr);
        if (t == null) return null;
        _mpClothSwTried = true;
        _mpClothSwMi = ApFindMethod(t, "SetSwitchEnable", 3, ApStatic, "UInt32");
        if (_mpClothSwMi == null) { _services.Log.Warning("[MpCloth] SetSwitchEnable not found"); return null; }
        var ps = _mpClothSwMi.GetParameters();
        var enumT = ApElem(ps[1].ParameterType);
        _mpClothSwEnum = Enum.ToObject(enumT, MpClothSwitchDynBone);
        try
        {
            var uid = Expression.Parameter(typeof(uint), "uid");
            var on = Expression.Parameter(typeof(bool), "on");
            var call = Expression.Call(_mpClothSwMi, Expression.Convert(uid, ps[0].ParameterType),
                Expression.Constant(_mpClothSwEnum, enumT), Expression.Convert(on, ps[2].ParameterType));
            _mpClothSw = Expression.Lambda<MpSwitchFn>(call, uid, on).Compile();
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MpCloth] SetSwitchEnable bind failed, using reflection: {ApMsg(ex)}");
            var mi = _mpClothSwMi;
            var e = _mpClothSwEnum;
            _mpClothSw = (u, b) => mi.Invoke(null, new object?[] { u, e, b });
        }
        return _mpClothSw;
    }

    // One lever on one uid. go = the model's ECSZModelGameObject (resolved by the caller, cold).
    private bool MpClothSet(uint uid, bool on, byte via, object? ecs)
    {
        bool ok = false;
        if ((via & MpClothViaSwitch) != 0 && MpClothSwitch() is { } sw) { sw(uid, on); ok = true; }
        if ((via & MpClothViaGo) != 0 && ecs != null) { ApCall(ecs, "SetDynamicBone", on); ok = true; }
        return ok;
    }

    // ── one-frame reset ───────────────────────────────────────────────────────────────────────────────────────────
    // Off now, on from a later frame (MpClothFrame). A uid already pending just restarts its frame. Returns false when
    // the uid is turned off by hand, the switch isn't bound, or the pending table is full.
    private bool MpClothResetUid(uint uid, byte via = MpClothViaSwitch, object? ecs = null)
    {
        if (uid == 0 || _mpClothOff.Contains(uid)) return false;
        int i = 0;
        while (i < _mpClothPendN && _mpClothPendUid[i] != uid) i++;
        bool added = i == _mpClothPendN;
        if (added && _mpClothPendN == MpClothPendMax) return false;
        if (!MpClothSet(uid, false, via, ecs)) return false;
        if (added) { _mpClothPendN++; _mpClothPendVia[i] = 0; _mpClothPendEcs[i] = null; }
        _mpClothPendUid[i] = uid;
        _mpClothPendFrame[i] = Time.frameCount;
        _mpClothPendVia[i] |= via;
        _mpClothPendEcs[i] = ecs ?? _mpClothPendEcs[i];
        if (!_mpClothTicking)
        {
            _mpClothTick ??= MpClothFrame;
            _services.Framework.Update += _mpClothTick;
            _mpClothTicking = true;
        }
        return true;
    }

    // Update handler, subscribed only while a re-enable is pending. IFramework.Update is the plugin tick (≈30 Hz, not every
    // frame), so "next frame" is ≥ 1 frame later — the off has been applied by then, which is all a reset needs.
    private void MpClothFrame(float dt)
    {
        int f = Time.frameCount;
        for (int i = _mpClothPendN - 1; i >= 0; i--)
        {
            if (f <= _mpClothPendFrame[i]) continue;
            try { MpClothSet(_mpClothPendUid[i], true, _mpClothPendVia[i], _mpClothPendEcs[i]); }
            catch (Exception ex) { _services.Log.Warning($"[MpCloth] re-enable uid {_mpClothPendUid[i]} failed: {ApMsg(ex)}"); }
            MpClothPendRemove(i);
        }
        if (_mpClothPendN == 0) MpClothTickStop();
    }

    private void MpClothPendRemove(int i)
    {
        int last = --_mpClothPendN;
        _mpClothPendUid[i] = _mpClothPendUid[last];
        _mpClothPendFrame[i] = _mpClothPendFrame[last];
        _mpClothPendVia[i] = _mpClothPendVia[last];
        _mpClothPendEcs[i] = _mpClothPendEcs[last];
        _mpClothPendVia[last] = 0;
        _mpClothPendEcs[last] = null;
    }

    private void MpClothTickStop()
    {
        if (!_mpClothTicking) return;
        _mpClothTicking = false;
        try { if (_mpClothTick != null) _services.Framework.Update -= _mpClothTick; } catch { }
    }

    // ── auto-reset hooks (Play.cs / CopyDrive.cs / Move.cs) ───────────────────────────────────────────────────────
    // A dancer's first PlayClip in a group (Play all start, or a copy that turned ready and joins) / Move here.
    private void MpClothOnDancer(MpDancer d, string why)
    {
        if (!_mpClothAuto || d.Uid == 0) return;
        if (MpClothResetUid(d.Uid)) { _mpClothAutoResets++; _mpClothAutoEvents++; MsInfo($"[MpCloth] auto reset uid {d.Uid}: {why}"); }
    }

    // Every dancer on stage (Resume / time discontinuity). Logs one line per event (rare: a loop, a seek), not per frame.
    private void MpClothOnAll(string why)
    {
        if (!_mpClothAuto) return;
        int n = 0;
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { Clip: not null, Ready: true, Uid: not 0 } d && MpClothResetUid(d.Uid)) n++;
        _mpClothAutoResets += n;
        _mpClothAutoEvents++;
        MsInfo($"[MpCloth] auto reset {n} dancer(s): {why}");
    }

    // Shared-clock watch, called with the absolute time each drive tick (Playing) and each frozen re-pose. Zero allocation.
    private void MpClothWatch(float abs)
    {
        if (!_mpClothAuto) return;
        float now = MpNow, last = _mpClothLastAbs, lastNow = _mpClothLastNow;
        _mpClothLastAbs = abs;
        _mpClothLastNow = now;
        if (last < 0f) return;
        float d = abs - last;
        if (d < -MpClothBackEps)
            MpClothOnAll(_mpState == MpState.Playing && _mpLoop ? "loop wrap / seek back" : "seek back");
        else if (_mpClothJump && d - (_mpState == MpState.Playing ? now - lastNow : 0f) > MpClothJumpSec)
            MpClothOnAll("time jump > 2 frames");
    }

    private void MpClothNewGroup() => _mpClothLastAbs = -1f;

    // A recycled copy: drop its pending re-enable and manual-off mark (a dead uid must not get switch writes).
    private void MpClothForgetUid(uint uid)
    {
        if (uid == 0) return;
        _mpClothOff.Remove(uid);
        for (int i = _mpClothPendN - 1; i >= 0; i--) if (_mpClothPendUid[i] == uid) MpClothPendRemove(i);
        if (_mpClothPendN == 0) MpClothTickStop();
    }

    // Logout / dispose (MpShutdown, before copies are recycled): everything we turned off goes back on.
    private void MpClothShutdown()
    {
        for (int i = _mpClothPendN - 1; i >= 0; i--)
        {
            try { MpClothSet(_mpClothPendUid[i], true, _mpClothPendVia[i], _mpClothPendEcs[i]); } catch { }
            MpClothPendRemove(i);
        }
        foreach (var uid in _mpClothOff) { try { MpClothSet(uid, true, MpClothViaSwitch, null); } catch { } }
        _mpClothOff.Clear();
        MpClothTickStop();
        _mpClothLastAbs = -1f;
    }
}
