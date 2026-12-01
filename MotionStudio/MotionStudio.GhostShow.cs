using System;
using System.Reflection;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — the shared constants + cold reflection helpers of the ghost / clone visibility re-assert
// (MotionStudio.CloneShow.cs). Kept from the Experiment plugin's MotionStudio.GhostDiag.cs; its render
// diagnostics (`mpghostdiag` / `mpghostshow`) are research probes and were not ported.
internal sealed partial class MotionStudio
{
    private const uint MpAllRender = 0x3FFFFFFFu;           // EModelRenderMask.All
    private const float MpGhostShowEvery = 0.4f;            // re-assert throttle (≤ 3 Hz)
    private const string ApModelHelper = "Panda.ZGame.ZModelHelper";

    private bool _mpGhostShowOn;
    private float _mpGhostShowNext;

    // ── helpers (cold paths) ──────────────────────────────────────────────────────────────────────────────────────
    private static string MpP(object o, string name)
    {
        try { return ApGet(o, name)?.ToString() ?? "n/a"; } catch (Exception ex) { return "err " + ApMsg(ex); }
    }

    private static MethodInfo MpFindStatic(string type, string name, int argc, Func<ParameterInfo[], bool> pick)
    {
        var t = StellarInterop.FindType(type) ?? throw new TypeLoadException(type);
        foreach (var m in t.GetMethods(ApStatic))
            if (m.Name == name && m.GetParameters() is { } ps && ps.Length == argc && pick(ps)) return m;
        throw new MissingMethodException(type, name);
    }

    // Static readonly data fields surface as PROPERTIES under Il2CppInterop (Model-Rendering-Control.md).
    private static object? MpStatic(string type, string name)
    {
        var t = StellarInterop.FindType(type);
        const BindingFlags f = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.FlattenHierarchy;
        return t?.GetProperty(name, f)?.GetValue(null) ?? t?.GetField(name, f)?.GetValue(null);
    }

    private static int?  MpStaticInt(string type, string name)  => MpStatic(type, name) is int i ? i : null;
    private static uint? MpStaticUInt(string type, string name) => MpStatic(type, name) is uint u ? u : null;
}
