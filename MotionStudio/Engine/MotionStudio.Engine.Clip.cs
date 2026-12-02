using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio engine (from the Experiment Anim Probe) — route 3 (ECS-Animation-Rukhanka.md "Ranked routes"): play a game clip BLOB, or a modified copy of one,
// on the photo clone through ECSModelResourceManager (dump.cs 1429817). Local-only: LoadClip/PlayClip/StopAnimatorLayer
// are client-side ECS calls, no RPC. Commands (see ApClipHelp): clipload · clipunload · clipdump · clipplay · clipstop
// · clipmod · clipmodall · clipfree. Blob parsing + the modified copy live in Engine/MotionStudio.Engine.ClipBlob.cs.
//
// Interop shapes (Il2CppInterop, verified by decompiling BepInEx\interop\ECSModel.dll / UniTask.dll):
//   • ExternalBlobPtr<AnimationClipBlob> is a CLASS wrapper (generic structs are never blittable in Il2CppInterop) with a
//     `void* ptr` property → reflection hands back System.Reflection.Pointer; set it with Pointer.Box.
//   • LoadClip returns UniTask<ExternalBlobPtr<…>>, also a class wrapper. We never block on it: the 250 ms probe poll reads
//     its `Status` (Pending=0 Succeeded=1 Faulted=2 Canceled=3) and, once not Pending, calls GetAwaiter().GetResult()
//     exactly ONCE (that consumes the pooled UniTask source and rethrows a fault). No continuation is registered, so no
//     native→managed callback exists (those crash this game — Lua-Injection-from-CSharp.md).
//   • FixedString128Bytes is a blittable struct; built with its op_Implicit(string).
// Freeing: a clip may still be sampled by the animation system after StopAnimatorLayer, so every release/free is
// deferred 1 s after the stop (fade 0). On plugin dispose native clip memory is LEAKED on purpose (a few hundred KB at
// most) — freeing memory the ECS may still read would be a use-after-free in Burst code, i.e. a hard crash.
internal sealed partial class MotionStudio
{
    private sealed class ApClip
    {
        public string Name = "";
        public object Ptr = null!;   // ExternalBlobPtr<AnimationClipBlob> wrapper
        public IntPtr Root;          // ExternalBlobPtr.ptr = the blob ROOT (AnimationClipBlob)
        public int Length;           // BlobAssetHeader.Length; 0 until the header was checked
        public ulong HeaderHash;     // BlobAssetHeader.Hash (copied into a raw custom header)
        public bool FromLoad;        // LoadClip result → ReleaseClip when unloaded
        public object? BlobRef;      // clipmod (default): BlobAssetReference<AnimationClipBlob> → Dispose
        public IntPtr RawAlloc;      // clipmod raw: AllocHGlobal base (32-byte header + root) → FreeHGlobal
        public string Source = "";
    }

    private sealed class ApClipLoad
    {
        public string Name = "";
        public object Task = null!;  // UniTask<ExternalBlobPtr<AnimationClipBlob>>
        public float Started, Deadline;
    }

    private sealed class ApClipApi
    {
        public MethodInfo LoadClip = null!, FsFromString = null!, PlayClip = null!, ReleaseClip = null!, StopLayer = null!;
        public MethodInfo? CancelRent;
        public Type Ebp = null!;           // ExternalBlobPtr<AnimationClipBlob> (closed, from PlayClip's parameter)
        public PropertyInfo PtrProp = null!;
    }

    private ApClipApi? _apClipApi;
    private readonly Dictionary<string, ApClip> _apClips = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ApClipLoad> _apClipLoads = new();
    private readonly List<(float Due, ApClip Clip)> _apClipFree = new();
    private readonly Dictionary<(uint Uid, ushort Layer), string> _apLayerClip = new();   // last clip we played per layer

    private ApClipApi? ApClipApiGet()
    {
        if (_apClipApi != null) return _apClipApi;
        var rm = StellarInterop.FindType(ApResMgr);
        if (rm == null) { ApLine("ECSModelResourceManager type not found"); return null; }
        var load = ApFindMethod(rm, "LoadClip", 2, ApStatic, "FixedString128Bytes");
        var play = ApFindMethod(rm, "PlayClip", 9, ApStatic, "UInt32");
        var rel  = ApFindMethod(rm, "ReleaseClip", 1, ApStatic, "ExternalBlobPtr`1");
        var stop = ApFindMethod(rm, "StopAnimatorLayer", 3, ApStatic, "UInt32");
        if (load == null || play == null || rel == null || stop == null)
        { ApLine($"clip api missing: LoadClip={load != null} PlayClip={play != null} ReleaseClip={rel != null} StopAnimatorLayer={stop != null}"); return null; }

        var fsT = ApElem(load.GetParameters()[0].ParameterType);
        MethodInfo? fs = null;
        foreach (var m in fsT.GetMethods(BindingFlags.Public | BindingFlags.Static))
            if (m.Name == "op_Implicit" && m.ReturnType == fsT && m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(string))
                fs = m;
        var ebp = ApElem(play.GetParameters()[2].ParameterType);
        var ptr = ebp.GetProperty("ptr", BindingFlags.Public | BindingFlags.Instance);
        if (fs == null || ptr == null) { ApLine($"clip api missing: FixedString128Bytes(string)={fs != null} ExternalBlobPtr.ptr={ptr != null}"); return null; }
        var rent = ApElem(load.GetParameters()[1].ParameterType).GetMethod("Rent", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
        return _apClipApi = new ApClipApi
        { LoadClip = load, FsFromString = fs, PlayClip = play, ReleaseClip = rel, StopLayer = stop, CancelRent = rent, Ebp = ebp, PtrProp = ptr };
    }

    private unsafe IntPtr ApPtrOf(object ebp) =>
        _apClipApi!.PtrProp.GetValue(ebp) is { } boxed ? (IntPtr)Pointer.Unbox(boxed) : IntPtr.Zero;

    // ── clipload <name> ───────────────────────────────────────────────────────────────────────────────────────────

    // ── LoadClip(<name>): the idle clips a conversion reads its standing hip from (Engine.Vmd.cs) ─────────────────────
    private void ApClipLoadStart(string name)
    {
        if (_apClips.TryGetValue(name, out var have)) { ApLine($"{name} already held ptr=0x{(long)have.Root:X}"); return; }
        foreach (var l in _apClipLoads) if (l.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) { ApLine($"{name} already loading"); return; }
        var api = ApClipApiGet();
        if (api == null) return;

        // ZUtil.ZCancelSource.Rent(): the pooled source the game's own callers pass; never cancelled by us.
        object? cancel = null;
        try { cancel = api.CancelRent?.Invoke(null, null); }
        catch (Exception ex) { ApLine($"ZCancelSource.Rent failed ({ApMsg(ex)}) — passing null"); }
        var fs = api.FsFromString.Invoke(null, new object[] { name });
        ApLine($"about to call LoadClip(\"{name}\", cancel={(cancel == null ? "null" : "rented")})");
        var task = api.LoadClip.Invoke(null, new[] { fs, cancel });
        if (task == null) { ApLine("LoadClip returned null"); return; }
        float now = _services.Framework.TimeNow;
        var load = new ApClipLoad { Name = name, Task = task, Started = now, Deadline = now + 10f };
        if (!ApClipLoadStep(load)) { _apClipLoads.Add(load); ApLine($"{name}: pending — polled every 250 ms, 10 s timeout"); }
    }

    // true = finished (success or failure) → drop from the pending list.
    private bool ApClipLoadStep(ApClipLoad load)
    {
        float now = _services.Framework.TimeNow;
        int st;
        try { st = Convert.ToInt32(ApGet(load.Task, "Status"), CultureInfo.InvariantCulture); }
        catch (Exception ex) { ApLine($"clipload {load.Name}: Status read failed {ApMsg(ex)}"); return true; }
        if (st == 0)
        {
            if (now < load.Deadline) return false;
            ApLine($"clipload {load.Name}: TIMEOUT after 10 s (still Pending) — dropped; if it completes later its refcount leaks");
            return true;
        }

        object? res;
        try { res = ApCall(ApCall(load.Task, "GetAwaiter")!, "GetResult"); }
        catch (Exception ex) { ApLine($"clipload {load.Name}: status={st} GetResult threw {ApMsg(ex)}"); return true; }
        if (res == null) { ApLine($"clipload {load.Name}: status={st} result null"); return true; }
        var root = ApPtrOf(res);
        ApLine($"clipload {load.Name}: status={st} ptr=0x{(long)root:X} after {(now - load.Started).ToString("0.00", CultureInfo.InvariantCulture)} s");
        if (root == IntPtr.Zero) { ApLine("  null blob ptr — clip name unknown?"); return true; }
        _apClips[load.Name] = new ApClip { Name = load.Name, Ptr = res, Root = root, FromLoad = true, Source = load.Name };
        ApLine("  kept. Next: clipdump / clipplay / clipmod");
        return true;
    }

    // Runs from the 250 ms poll only while something is pending (idle cost: two Count reads).
    private void ApClipTick()
    {
        for (int i = _apClipLoads.Count - 1; i >= 0; i--)
        {
            bool done;
            try { done = ApClipLoadStep(_apClipLoads[i]); }
            catch (Exception ex) { ApException(ex); done = true; }
            if (done) _apClipLoads.RemoveAt(i);
        }
        float now = _services.Framework.TimeNow;
        for (int i = _apClipFree.Count - 1; i >= 0; i--)
            if (now >= _apClipFree[i].Due) { var c = _apClipFree[i].Clip; _apClipFree.RemoveAt(i); ApClipFreeNow(c); }
    }

    // ── clipplay / clipstop ───────────────────────────────────────────────────────────────────────────────────────

    // Shared by `clipplay` and the Motion Player window. quiet = no trace lines: the Motion Player's Freeze slider
    // re-poses at up to 10 Hz while dragged, and every ApLine is a file append. false = the clip API isn't available.
    private bool ApClipPlayOn(ApClip c, uint uid, ushort layer, float fade, float speed, float normTime, bool quiet, int mask = -1)
    {
        var api = ApClipApiGet();
        if (api == null) return false;
        if (!quiet) ApLine($"about to call PlayClip(uid={uid}, layer={layer}, {c.Name}@0x{(long)c.Root:X}, fade={fade}, normTime={normTime}, speed={speed}, mask={mask})");
        // PlayClip(uid, layer, ptr, fade, normTime, speed, weight, maskIdx, normEnd) — dump.cs 1429979
        var r = api.PlayClip.Invoke(null, new object?[] { uid, layer, c.Ptr, fade, normTime, speed, 1f, mask, 1f });
        _apLayerClip[(uid, layer)] = c.Name;
        if (!quiet) ApLine($"PlayClip -> {r} (uid {uid}, frame {UnityEngine.Time.frameCount})");
        return true;
    }

    // Shared by `clipstop` and the Motion Player: stop one layer and forget which clip it played.
    private bool ApStopLayer(uint uid, ushort layer, float fade)
    {
        var api = ApClipApiGet();
        if (api == null) return false;
        api.StopLayer.Invoke(null, new object[] { uid, layer, fade });
        _apLayerClip.Remove((uid, layer));
        return true;
    }

    // ── unload / free ─────────────────────────────────────────────────────────────────────────────────────────────
    private void ApClipRemove(string name)
    {
        if (!_apClips.Remove(name, out var c)) { ApLine($"no clip '{name}' held"); return; }
        ApClipStopLayersFor(c.Name);
        _apClipFree.Add((_services.Framework.TimeNow + 1f, c));
        ApLine($"{c.Name}: dropped; native release/free runs in 1 s (after the layer stop has settled)");
    }

    // StopAnimatorLayer (fade 0) on every layer whose last PlayClip was this clip, so nothing samples it once freed.
    private void ApClipStopLayersFor(string name)
    {
        var api = _apClipApi;
        var keys = new List<(uint Uid, ushort Layer)>();
        foreach (var kv in _apLayerClip) if (kv.Value.Equals(name, StringComparison.OrdinalIgnoreCase)) keys.Add(kv.Key);
        foreach (var k in keys)
        {
            _apLayerClip.Remove(k);
            if (api == null) continue;
            try { api.StopLayer.Invoke(null, new object[] { k.Uid, k.Layer, 0f }); ApLine($"  stopped uid={k.Uid} layer={k.Layer}"); }
            catch (Exception ex) { ApLine($"  stop uid={k.Uid} layer={k.Layer} failed {ApMsg(ex)}"); }
        }
    }

    private void ApClipFreeNow(ApClip c)
    {
        try
        {
            if (c.FromLoad) { _apClipApi?.ReleaseClip.Invoke(null, new[] { c.Ptr }); ApLine($"{c.Name}: ReleaseClip ok"); }
            else if (c.BlobRef != null) { ApCall(c.BlobRef, "Dispose"); ApLine($"{c.Name}: BlobAssetReference disposed"); }
            else if (c.RawAlloc != IntPtr.Zero) { Marshal.FreeHGlobal(c.RawAlloc); c.RawAlloc = IntPtr.Zero; ApLine($"{c.Name}: raw blob freed"); }
        }
        catch (Exception ex) { ApLine($"{c.Name}: free failed {ApMsg(ex)}"); }
    }

    // The clone's uid dies with RecyclePhotoModel — forget its layers so a later free doesn't stop a stale uid.
    private void ApClipForgetUid(uint uid)
    {
        if (uid == 0) return;
        var keys = new List<(uint Uid, ushort Layer)>();
        foreach (var k in _apLayerClip.Keys) if (k.Uid == uid) keys.Add(k);
        foreach (var k in keys) _apLayerClip.Remove(k);
    }

    // Plugin dispose: stop our layers, then LEAK the native clips (see header) — never free under a live ECS.
    private void ApClipDispose()
    {
        foreach (var name in new List<string>(_apLayerClip.Values)) ApClipStopLayersFor(name);
        if (_apClips.Count + _apClipFree.Count + _apClipLoads.Count > 0)
            MsInfo($"[MotionStudio] dispose: leaking {_apClips.Count + _apClipFree.Count} clip(s), {_apClipLoads.Count} pending load(s) on purpose");
        _apClips.Clear(); _apClipFree.Clear(); _apClipLoads.Clear();
    }
}
