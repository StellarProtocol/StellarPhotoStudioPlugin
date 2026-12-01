using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Stellar.Abstractions.Domain;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio MMD camera — game-side plumbing (engine: MotionStudio.Camera.cs; KB MMD-Camera.md): binding the
// ModelTalk setters into compiled delegates, enum-arg calls, the brain blend save / restore, the input ignore, the HUD
// hide (game HUD + Stellar HUD windows, one SceneVisibility token) and the [MpCam] report. All cold except the bound
// delegates, which the frame handler calls.
internal sealed partial class MotionStudio
{
    // ── binding (cold, once per CameraManager proxy type) ─────────────────────────────────────────────────────────
    private bool MpCamBind(Type t, out string why)
    {
        why = "";
        if (_mpCamBoundType == t && _mpCamSetTrans != null && _mpCamSetFov != null) return true;
        _mpCamSetTrans = null; _mpCamSetFov = null; _mpCamBoundType = null;
        var mt = ApFindMethod(t, "SetModelTalkCameraTrans", 2, ApInst, "Vector3");
        var mf = ApFindMethod(t, "SetModelTalkCameraFov", 1, ApInst, null);
        if (mt == null || mf == null) { why = "SetModelTalkCameraTrans / SetModelTalkCameraFov not found"; return false; }
        try
        {
            // Compiled `(object o, …) => ((CameraManager)o).M(…)` — expression trees bind interop instance methods fine
            // (Plugin-Performance-Rules.md §6): no object[] / boxing per frame.
            var o = Expression.Parameter(typeof(object), "o");
            var p = Expression.Parameter(typeof(Vector3), "p");
            var r = Expression.Parameter(typeof(Quaternion), "r");
            var f = Expression.Parameter(typeof(float), "f");
            var self = Expression.Convert(o, mt.DeclaringType!);
            _mpCamSetTrans = Expression.Lambda<Action<object, Vector3, Quaternion>>(Expression.Call(self, mt, p, r), o, p, r).Compile();
            _mpCamSetFov = Expression.Lambda<Action<object, float>>(
                Expression.Call(Expression.Convert(o, mf.DeclaringType!), mf, Expression.Convert(f, mf.GetParameters()[0].ParameterType)), o, f).Compile();
        }
        catch (Exception ex)
        {
            // Reflection fallback (allocates per frame — logged so a perf regression is visible).
            _services.Log.Warning($"[MpCam] bind failed, using reflection: {ApMsg(ex)}");
            _mpCamSetTrans = (obj, pp, rr) => mt.Invoke(obj, new object[] { pp, rr });
            _mpCamSetFov = (obj, ff) => mf.Invoke(obj, new object[] { ff });
        }
        _mpCamBoundType = t;
        return true;
    }

    // Instance call whose single argument is a game enum given as its int value (SetBrainBlendStyle, ForceToTransit).
    private static void MpCamCall(object o, string name, int enumValue)
    {
        var mi = ApFindMethod(o.GetType(), name, 1, ApInst, null) ?? throw new MissingMethodException(o.GetType().FullName, name);
        var pt = mi.GetParameters()[0].ParameterType;
        mi.Invoke(o, new[] { pt.IsEnum ? Enum.ToObject(pt, enumValue) : Convert.ChangeType(enumValue, pt, CultureInfo.InvariantCulture) });
    }

    private static int MpCamState(object mgr)
    {
        try { return ApGet(mgr, "CurrentState") is { } v ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : -99; }
        catch { return -99; }
    }

    private static int MpCamMaskNow(Camera cam) { try { return cam.cullingMask; } catch { return 0; } }

    private void MpCamTry(Action a, string what)
    {
        try { a(); } catch (Exception ex) { _services.Log.Warning($"[MpCam] restore {what}: {ApMsg(ex)}"); }
    }

    // ── brain blend ───────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCamSaveBlend(object mgr)
    {
        _mpCamBlendSaved = null; _mpCamBlendStyleSaved = -1;
        try
        {
            var brain = ApGet(mgr, "Brain");
            var def = brain == null ? null : ApGet(brain, "m_DefaultBlend");
            if (def == null) return;
            _mpCamBlendSaved = def;
            if (ApGet(def, "m_Style") is { } st) _mpCamBlendStyleSaved = Convert.ToInt32(st, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] blend read: {ApMsg(ex)}"); }
    }

    // Write the saved m_DefaultBlend struct back; fall back to SetBrainBlendStyle(saved style) (EaseInOut when unknown).
    private void MpCamRestoreBlend()
    {
        _mpCamBlendRestoreAt = 0f;
        var mgr = _mpCamMgr;
        if (!_mpCamBlendPending || mgr == null) return;   // never touch the blend we didn't change
        _mpCamBlendPending = false;
        bool done = false;
        try
        {
            var brain = ApGet(mgr, "Brain");
            if (brain != null && _mpCamBlendSaved != null)
                for (var t = brain.GetType(); t != null && !done; t = t.BaseType)
                {
                    var p = t.GetProperty("m_DefaultBlend", ApInst);
                    if (p?.GetSetMethod(true) == null) continue;
                    p.SetValue(brain, _mpCamBlendSaved);
                    done = true;
                }
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] blend write-back: {ApMsg(ex)}"); }
        if (!done) MpCamTry(() => MpCamCall(mgr, "SetBrainBlendStyle", _mpCamBlendStyleSaved >= 0 ? _mpCamBlendStyleSaved : 1), "SetBrainBlendStyle");
        MsInfo($"[MpCam] blend restored ({(done ? "m_DefaultBlend written back" : "SetBrainBlendStyle")}, style {_mpCamBlendStyleSaved})");
    }

    // ── input / HUD ───────────────────────────────────────────────────────────────────────────────────────────────
    // ZIgnoreMgr.SetInputIgnore(ulong mask, bool, EIgnoreMaskSource, long id) — picked by param TYPES (the int-source
    // overload shares the RVA, but the enum one is the declared API). Cold: on / off only.
    private bool MpCamInputIgnore(bool on)
    {
        try
        {
            var mgr = ApSingleton("Panda.ZGame.ZIgnoreMgr");
            if (mgr == null) { _services.Log.Warning("[MpCam] ZIgnoreMgr not created — input not blocked"); return false; }
            MethodInfo? mi = null;
            for (var t = mgr.GetType(); t != null && mi == null; t = t.BaseType)
                foreach (var m in t.GetMethods(ApInst))
                {
                    if (m.Name != "SetInputIgnore") continue;
                    var ps = m.GetParameters();
                    if (ps.Length == 4 && ps[0].ParameterType == typeof(ulong) && ps[2].ParameterType.IsEnum) { mi = m; break; }
                }
            if (mi == null) { _services.Log.Warning("[MpCam] SetInputIgnore(ulong, bool, EIgnoreMaskSource, long) not found"); return false; }
            mi.Invoke(mgr, new object[] { MpCamInputMask, on, Enum.ToObject(mi.GetParameters()[2].ParameterType, MpCamIgnoreSource), MpCamOperateId });
            return true;
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] input ignore {(on ? "set" : "clear")}: {ApMsg(ex)}"); return false; }
    }

    // Hide HUD = ONE framework SceneVisibility token: GameHud (ZUiRoot.SetUIInvisible, the whole game UI root — a superset
    // of the Lua Z.UIMgr:HideAllActiveViews() this used before, and re-asserted by the framework after a cutscene / UI
    // rebuild) + StellarHud (fw 2.38.0+: only Stellar windows of the HUD category; Tools windows such as this one stay
    // up, so the player always has Stop / the chip — no Esc way-out needed, and Esc would open the game menu anyway).
    // NOT StellarOverlay: that hides every Stellar window, this one included. Nameplates are NOT hidden: the dancers
    // are players / copies. Tokens are ref-counted per layer, so a Photo Studio Hide All held at the same time keeps
    // its layers hidden when this one is released (and vice versa).
    // fw 2.38.0 VisibilityLayers.StellarHud; replace with the enum member when the SDK is bumped
    private const VisibilityLayers MsStellarHud = (VisibilityLayers)2097152;
    private IDisposable? _mpCamHudToken;
    private VisibilityLayers _mpCamHudLayers;   // resolved once (MpCamHudLayers)

    // GameHud, plus StellarHud only when the RUNNING framework is >= 2.38.0. FrameworkVersion.Value is a `const`, so
    // reading it directly would bake in the SDK's 2.37.0; reflection's GetRawConstantValue reads the loaded framework
    // assembly's metadata instead. (On 2.37 the unknown bit would be harmless anyway — SceneVisibilityService only ORs
    // it into the request and GameVisibilityBackend steps named layers only — but gating keeps the request honest.)
    private VisibilityLayers MpCamHudLayers
    {
        get
        {
            if (_mpCamHudLayers != VisibilityLayers.None) return _mpCamHudLayers;
            var layers = VisibilityLayers.GameHud;
            try
            {
                var raw = typeof(FrameworkVersion).GetField(nameof(FrameworkVersion.Value),
                    BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;
                var core = raw?.Split('-', '+')[0];
                if (Version.TryParse(core, out var v) && v >= new Version(2, 38, 0)) layers |= MsStellarHud;
                _services.Log.Info($"[MpCam] Hide HUD layers: {layers} (framework {raw ?? "?"})");
            }
            catch (Exception ex) { _services.Log.Warning($"[MpCam] framework version read: {ApMsg(ex)}"); }
            return _mpCamHudLayers = layers;
        }
    }

    private void MpCamHud(bool hide)
    {
        if (hide == (_mpCamHudToken != null)) return;
        try
        {
            if (hide) _mpCamHudToken = _services.SceneVisibility.Hide(MpCamHudLayers);
            else { var t = _mpCamHudToken; _mpCamHudToken = null; t?.Dispose(); }
        }
        catch (Exception ex) { _services.Log.Warning($"[MpCam] HUD {(hide ? "hide" : "show")}: {ApMsg(ex)}"); }
        _mpCamHudHidden = _mpCamHudToken != null;
    }

    // ── report ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCamResetReport()
    {
        _mpCamN = 0; _mpCamTicks = _mpCamMaxTicks = _mpCamAlloc = 0;
        _mpCamUpdDriven = 0;
        _mpCamDrR.ResetWindow(); _mpCamDrL.ResetWindow();
        _mpCamWin = Stopwatch.GetTimestamp();
    }

    // Cold: every 10 s while on + once at off. drift render = sampled at Update (what was drawn); late = sampled in the
    // LateUpdate postfix before writing (what the game's camera update did to last frame's write).
    private void MpCamReport(bool final)
    {
        double sec = (Stopwatch.GetTimestamp() - _mpCamWin) / (double)Stopwatch.Frequency, us = 1e6 / Stopwatch.Frequency;
        var inv = CultureInfo.InvariantCulture;
        if (MsDiag && (_mpCamN > 0 || final))   // built only with diagnostics on
            MsInfo($"[MpCam] {(final ? "stop " : "")}route={MpCamRouteName(_mpCamOnRoute)} hook={MpCamHookName} " +
                               $"{sec.ToString("0.0", inv)}s frames={_mpCamN} ({(sec > 0 ? _mpCamN / sec : 0).ToString("0.0", inv)}/s, update-driven {_mpCamUpdDriven}) " +
                               $"avg={(_mpCamN > 0 ? _mpCamTicks * us / _mpCamN : 0).ToString("0.0", inv)}us max={(_mpCamMaxTicks * us).ToString("0.0", inv)}us " +
                               $"alloc={(_mpCamN > 0 ? _mpCamAlloc / _mpCamN : 0)}B/frame errs={_mpCamErrs} " +
                               $"drift render [{_mpCamDrR.Window(inv)}] late [{_mpCamDrL.Window(inv)}] " +
                               $"brain enabled={MpCamBrainEnabledText()} re-enabled={_mpCamBrainReEnabled} " +
                               $"frame={_mpCamFrame.ToString("0.0", inv)} effectiveHz={_services.Framework.EffectiveUpdateRateHz}");
        MpCamResetReport();
    }
}
