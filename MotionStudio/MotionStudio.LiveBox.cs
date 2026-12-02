using System;
using System.Reflection;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — live boxes for the hot readouts (fw 2.38.0 LiveBoxElement, KB WindowBuilder-Patterns "LiveBoxElement").
// Without a box, every live text / value write while playing re-lays-out and re-batches the WHOLE 900 px window
// (.LiveUi.cs: `[UiPerf.Queues] top uiLayout StellarWindowCanvas/photostudio.motionstudio`). A box is a fixed-size layout
// + batch boundary: a change inside re-lays-out and redraws only the box. Boxed (each at the exact size it had before, so
// nothing moves): the PLAY time label 48×28, the timeline slider (fill × 28), the frame box 70×28 and the header status
// line (fill × 18). Four boxes = four extra draw batches; nothing else in the window changes per step of the live clock.
//
// The plugin still builds against (and must keep loading on) fw 2.37, whose Stellar.Abstractions has no LiveBoxElement.
// So the box is built by REFLECTION from the loaded Stellar.Abstractions (the assembly of HudElement) — no compile-time
// reference to the type anywhere — and only when the RUNNING framework is >= 2.38.0 (an older builder would not know
// the record and drop it). Resolved once, at window build (cold). Missing type / ctor or any throw → MsTryBox returns
// false and the caller keeps its pre-2.38 element (the invisible fixed-width Bubble around the time label, the bare
// slider / frame box / status text), logged once.
internal sealed partial class MotionStudio
{
    private const string MsLiveBoxType = "Stellar.Abstractions.Services.LiveBoxElement";

    private static int _msFwVerState;          // 0 = unread, 1 = read
    private static Version? _msFwVer;          // the running framework's version (null = unreadable)
    private static string _msFwRaw = "?";

    /// <summary>The running framework's version string as read by <see cref="MsFwAtLeast"/> ("?" until read / unreadable).</summary>
    internal static string MsFwRaw => _msFwRaw;

    private int _msBoxState;                   // 0 = unresolved, 1 = available, -1 = unavailable
    private ConstructorInfo? _msBoxCtor;
    private PropertyInfo? _msBoxName, _msBoxClip;

    // The RUNNING framework's version. FrameworkVersion.Value is a `const`, so reading it directly would bake in the SDK's
    // (2.37.0); GetRawConstantValue reads the loaded framework assembly's metadata instead. Shared with Hide HUD
    // (.CameraGame.cs, VisibilityLayers.StellarHud) and the posed-model accessor (Posing/PoseTargetModel.cs, IPosing.PosedModel).
    internal static bool MsFwAtLeast(int major, int minor, int build = 0)
    {
        if (_msFwVerState == 0)
        {
            _msFwVerState = 1;
            try
            {
                var raw = typeof(FrameworkVersion).GetField(nameof(FrameworkVersion.Value),
                    BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string;
                _msFwRaw = raw ?? "?";
                if (Version.TryParse(raw?.Split('-', '+')[0], out var v)) _msFwVer = v;
            }
            catch { _msFwVer = null; }
        }
        return _msFwVer != null && _msFwVer >= new Version(major, minor, build);
    }

    // `child` in a fixed `w` × `h` live box (<= 0 = that axis from the parent). False = no box on this framework: the
    // caller uses its own fallback element. Clip off: every boxed element here fits its box, and an unclipped box can
    // never shave a knob, a rounded field edge or a descender (the box size stays fixed either way).
    private bool MsTryBox(string name, HudElement child, float w, float h, out HudElement box)
    {
        box = child;
        if (!MsBoxReady()) return false;
        try
        {
            var b = (HudElement)_msBoxCtor!.Invoke(new object[] { child, w, h });
            _msBoxName?.SetValue(b, name);
            _msBoxClip?.SetValue(b, false);
            box = b;
            return true;
        }
        catch (Exception ex)
        {
            _msBoxState = -1;
            _services.Log.Warning($"[MsUi] live box '{name}': {ApMsg(ex)} — readouts stay unboxed (whole-window re-layout)");
            return false;
        }
    }

    private bool MsBoxReady()
    {
        if (_msBoxState != 0) return _msBoxState > 0;
        _msBoxState = -1;
        try
        {
            if (!MsFwAtLeast(2, 38))
            {
                _services.Log.Info($"[MsUi] live boxes off: framework {_msFwRaw} < 2.38.0 (readouts re-lay-out the window)");
                return false;
            }
            var t = typeof(HudElement).Assembly.GetType(MsLiveBoxType, throwOnError: false);
            var ctor = t?.GetConstructor(new[] { typeof(HudElement), typeof(float), typeof(float) });
            if (t == null || ctor == null)
            {
                _services.Log.Warning($"[MsUi] live boxes off: {MsLiveBoxType} {(t == null ? "type" : "ctor")} not found " +
                                      $"(framework {_msFwRaw})");
                return false;
            }
            _msBoxCtor = ctor;
            _msBoxName = t.GetProperty("Name", BindingFlags.Public | BindingFlags.Instance);
            _msBoxClip = t.GetProperty("Clip", BindingFlags.Public | BindingFlags.Instance);
            _msBoxState = 1;
            _services.Log.Info($"[MsUi] live boxes on (framework {_msFwRaw})");
            return true;
        }
        catch (Exception ex)
        {
            _services.Log.Warning($"[MsUi] live boxes off: {ApMsg(ex)}");
            return false;
        }
    }
}
