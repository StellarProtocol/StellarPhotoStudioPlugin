using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Fields only the Experiment plugin's research probe commands set (`mp…`, not ported) keep their default values here.
#pragma warning disable CS0649

// Motion Studio — photo-copy clock fix. In-game 11-18: on the photo copy (CloneModelForPhoto) a speed-0 PlayClip at a
// normTime (Freeze) shows the right pose, but a speed-1 Play never advances past the first frame, on layer 0 AND 1 —
// the copy's animation clock is stopped. Static suspects (dump.cs release_3.7, untested):
//   (A) model-level speed 0: ZModel.AnimComp / ecsAnimComp_@0xE8 (259119) → AnimCompBase.Speed {get;set;} (246274,
//       speed_@0x38) forwards to ECSAnimController.Speed (251127, speed_@0x1EC) → AnimatorControllerComponent.speed.
//       The player's speed comes from entity attrs (GetAttrAnimSpeed); the copy has no entity [inferred].
//   (B) the Animator switch off on the copy: static ECSModelResourceManager.SetSwitchEnable(uint uid, ESwitch, bool)
//       (1429886), ESwitch.Animator = 1 (1428833). No getter exists (state is a BitField32 in ECSModelSwitchData), so
//       mpcopyinfo can only say what WE last set.
//   (C) a leftover persist/freeze: ZAnimActionPlayMgr.SetActionPersistTime(ZModel, float) (161216); −1 clears.
// Before every speed>0 PlayClip on the COPY (Play, Resume, loop re-issue — never on "Me", never Freeze/scrub) each fix
// is logged then applied, each toggleable (`mpcopyfix`) so the in-game run can bisect which one matters. Cold path (a
// button press / once per loop): MethodInfo/PropertyInfo bound once, values boxed per call.
// In-game 11-18 (22600d0): Speed was already 1 and none of A/B/C made the copy advance → all OFF by default; the copy is
// now scrubbed by speed-0 PlayClips every tick (MotionStudio.CopyDrive.cs). With the drive on, copy PlayClips
// are speed 0, so these only run again with `mpcopydrive off` + `mpcopyfix … on`.
internal sealed partial class MotionStudio
{
    private bool _mpFixSpeed, _mpFixSwitch, _mpFixPersist;
    private string _mpSwitchSet = "never";   // what we last passed to SetSwitchEnable on the copy (no readback exists)

    private MethodInfo? _mpSwitchMi, _mpPersistMi;
    private object? _mpSwitchAnimator;       // boxed ESwitch.Animator, built from the bound parameter type
    private readonly Dictionary<Type, PropertyInfo?> _mpSpeedProp = new();

    // MpPlayOn hook. uid must be the live copy's (a Play on "Me" passes the player's uid → no-op).
    private void MpCopyFix(uint uid)
    {
        if (_apClone == null || !(_mpFixSpeed || _mpFixSwitch || _mpFixPersist)) return;
        var cm = ApResolveModel(clone: true);
        if (cm == null || cm.Uid == 0 || cm.Uid != uid) return;

        if (_mpFixSpeed)
        {
            var me = ApPlayerEntity() == null ? null : ApResolveModel(clone: false);
            ApLine($"[MpCopy] before  copy {MpSpeeds(cm)}  |  me {(me == null ? "-" : MpSpeeds(me))}");
            // AnimCompBase.Speed first (forwards to the controller); the controller directly only if that is unreachable.
            var ac = MpAnimComp(cm);
            if (ac != null && MpSetSpeed(ac, 1f)) ApLine("[MpCopy] (A) copy AnimComp.Speed = 1 ok");
            else
            {
                var ctl = ac == null ? null : MpController(ac);
                ApLine(ctl != null && MpSetSpeed(ctl, 1f) ? "[MpCopy] (A) copy controller.Speed = 1 ok (AnimComp.Speed unreachable)"
                                                          : "[MpCopy] (A) no reachable Speed on the copy");
            }
            ApLine($"[MpCopy] after   copy {MpSpeeds(cm)}");
        }
        if (_mpFixSwitch)
        {
            try
            {
                if (_mpSwitchMi == null)
                {
                    var t = StellarInterop.FindType(ApResMgr) ?? throw new TypeLoadException(ApResMgr);
                    _mpSwitchMi = ApFindMethod(t, "SetSwitchEnable", 3, ApStatic, "UInt32");
                    if (_mpSwitchMi != null) _mpSwitchAnimator = Enum.ToObject(ApElem(_mpSwitchMi.GetParameters()[1].ParameterType), 1);
                }
                if (_mpSwitchMi == null) ApLine("[MpCopy] (B) SetSwitchEnable not found");
                else
                {
                    _mpSwitchMi.Invoke(null, new object?[] { uid, _mpSwitchAnimator, true });
                    _mpSwitchSet = $"Animator=true on uid {uid}";
                    ApLine($"[MpCopy] (B) SetSwitchEnable(uid={uid}, Animator=1, true) ok (was: not readable)");
                }
            }
            catch (Exception ex) { ApLine($"[MpCopy] (B) SetSwitchEnable failed {ApMsg(ex)}"); }
        }
        if (_mpFixPersist)
        {
            try
            {
                var mgr = ApSingleton(ApAnimMgr);
                if (mgr == null) ApLine("[MpCopy] (C) ZAnimActionPlayMgr not created");
                else
                {
                    _mpPersistMi ??= ApFindMethod(mgr.GetType(), "SetActionPersistTime", 2, ApInst, "ZModel");
                    if (_mpPersistMi == null) ApLine("[MpCopy] (C) SetActionPersistTime(ZModel,float) not found");
                    else { _mpPersistMi.Invoke(mgr, new object[] { cm.Model, -1f }); ApLine("[MpCopy] (C) SetActionPersistTime(copy, -1) ok"); }
                }
            }
            catch (Exception ex) { ApLine($"[MpCopy] (C) SetActionPersistTime failed {ApMsg(ex)}"); }
        }
    }

    // ZModel.AnimComp (declared AnimCompBase); ecsAnimComp_ field as the fallback.
    private static object? MpAnimComp(ApModel m)
    {
        try { return ApGet(m.Model, "AnimComp") ?? ApGet(m.Model, "ecsAnimComp_"); }
        catch { return null; }
    }

    // AnimCompBase.animController_ (declared IAnimController) → the runtime ECSAnimController when it is one.
    private static object? MpController(object animComp)
    {
        try
        {
            var c = ApGet(animComp, "animController_");
            return c == null ? null : ApCastIfRuntime(c, "Panda.ZGame.ECSAnimController") ?? c;
        }
        catch { return null; }
    }

    private PropertyInfo? MpSpeedPropOf(Type t)
    {
        if (_mpSpeedProp.TryGetValue(t, out var p)) return p;
        for (var cur = t; cur != null && p == null; cur = cur.BaseType) p = cur.GetProperty("Speed", ApInst);
        _mpSpeedProp[t] = p;
        return p;
    }

    private string MpReadSpeed(object? o)
    {
        if (o == null) return "null";
        try
        {
            var p = MpSpeedPropOf(o.GetType());
            return p?.GetValue(o) is float f ? f.ToString("0.###", CultureInfo.InvariantCulture) : "n/a";
        }
        catch (Exception ex) { return "err " + ApMsg(ex); }
    }

    private bool MpSetSpeed(object o, float v)
    {
        try
        {
            var p = MpSpeedPropOf(o.GetType());
            if (p == null || !p.CanWrite) return false;
            p.SetValue(o, v);
            return true;
        }
        catch (Exception ex) { ApLine($"[MpCopy] set Speed on {ApRtType(o)} failed {ApMsg(ex)}"); return false; }
    }

    private string MpSpeeds(ApModel m)
    {
        var ac = MpAnimComp(m);
        var ctl = ac == null ? null : MpController(ac);
        return $"uid={m.Uid} AnimComp({ApRtType(ac)}).Speed={MpReadSpeed(ac)} controller({ApRtType(ctl)}).Speed={MpReadSpeed(ctl)}";
    }
}
