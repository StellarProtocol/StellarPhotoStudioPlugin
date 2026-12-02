using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using Il2CppInterop.Runtime;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — FACE clip preload + pending-send diagnostics (MotionStudio.Face.cs has the mapping and sends).
// Why (disassembly of release_3.7 GameAssembly.dll, 2026-11-18 — Face-Expression-Animation.md "Manual clip internals"):
//   • Every PlayManualClip → ECSAnimHeadController.playManualStateAsync: returns + re-rents cancelSources_[layer] (a
//     still-pending earlier call on that layer is CANCELLED), then awaits ECSModelResourceManager.LoadClip(name). LoadClip
//     is synchronous only when the blob is already in the clip cache (BlobAssets.RetainAsset hit); otherwise it goes
//     through ZResLoader.LoadAssetAsync<TextAsset> → the clip lands frames later. After playing, the loaded clip is
//     released again, so a vowel the mouth switched away from can drop out of the cache and load async AGAIN on its
//     next use → "the mouth lags behind sometimes".
//   • So we hold our own reference on every clip the dancer's motion actually KEYS (MpFaceSetTrack → MpFace.Use; 11-20:
//     the map has 28 clips, a typical lip-sync VMD needs 6): LoadClip once per prefixed name (shared by every dancer with
//     that face type) at attach / part change and NEVER release it while the plugin runs — the game's own sends then
//     always hit the cache. Never released on purpose: dropping a ref the ECS may still sample is a use-after-free in
//     Burst code (Engine/MotionStudio.Engine.Clip.cs header); the cost is ≤ 28 small face clips per face type, leaked at dispose.
//   • Missing clips (11-20): a hold that ends with a null task / null blob / GetResult throw / never loading marks the
//     CLIP bad (MpFaceHold.Missing); every dancer using it then retries it once under the eye-base prefix (when it came
//     from a region prefix, FacePrefix.cs) or drops it from Use — its channels are skipped, logged once per (dancer, clip).
//   • Loads are never awaited (no continuation = no native→managed callback): polled ≤ 10 Hz through UniTask.Status,
//     then GetAwaiter().GetResult() exactly once (the AnimProbe clipload pattern). Polling allocates (reflection) but
//     only while something is pending (≤ 10 s per clip). The clock is NOT held for it: faces send from t=0 as before
//     (the game's own async path still covers a clip that isn't held yet); [MpFace] preload <dancer> <ms> says when a
//     dancer's set was fully held.
//   • pending diagnostic: right after a send, cancelSources_[layer] != null ⇔ that send's load is still in flight
//     (the sync path Returns it to null before PlayManualClip returns). Read raw — ECSAnimHeadComp.controller_,
//     ECSAnimHeadController.cancelSources_ (offsets resolved by field name once, MpFaceResolveOffsets; S4 = 0x40 / 0x178),
//     IL2CPP array length @0x18 / data @0x20 — zero allocation, ECSAnimHeadComp only (another head-comp type → no sampling).
internal sealed partial class MotionStudio
{
    private const float MpFacePollSec = 0.1f, MpFacePreloadMaxSec = 2f, MpFaceLoadMaxSec = 10f;

    private sealed class MpFaceHold
    {
        public object? Task;      // UniTask<ExternalBlobPtr<AnimationClipBlob>> while pending
        public object? Ptr;       // ExternalBlobPtr wrapper once held (kept alive, never released)
        public float Started;
        public int State;         // 0 pending, 1 held, 2 failed
        public bool Missing;      // failed because the CLIP is bad (null task/blob, GetResult threw, never loaded) — not the API
    }

    private readonly Dictionary<string, MpFaceHold> _mpFaceHolds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _mpFaceMissLogged = new(StringComparer.Ordinal);   // "<dancer>|<clip>" logged once
    private int _mpFaceLoadsPending;
    private float _mpFacePollAt;
    private bool _mpFaceMissNew;                   // a hold just failed as Missing → rescan attached faces at the next poll
    private object? _mpFaceCancel;                 // one rented ZCancelSource for all our loads; never cancelled
    private int _mpFacePendSends;                  // [MpFace] window: sends whose clip load was still in flight

    // Attach / new part: Use = the clips this track's KEYED channels feed (minus known-missing ones), then hold only those —
    // a motion that keys only あいうえお loads 5 mouth clips, not all 28. Cold (once per attach / part change).
    private void MpFaceSetTrack(MpFace f, VmdFaceTrack tr)
    {
        f.Track = tr;
        Array.Clear(f.Use);
        foreach (var (ch, clip, _) in MpFaceMap)
            if (ch < tr.Ch.Length && tr.Ch[ch] != null && !f.Missing[clip]) f.Use[clip] = true;
        MpFaceResend(f);
        MpFacePreloadStart(f);
    }

    // Start a held load for every USED clip of this face not held yet. Cold (≤ 28 reflection calls per new face type).
    private void MpFacePreloadStart(MpFace f)
    {
        f.PreT0 = Stopwatch.GetTimestamp();
        f.PreDone = false;
        var api = MpFaceHoldApi();
        if (api == null) { f.PreDone = true; ApLine($"[MpFace] preload {f.Who}: clip API unavailable — not preloading"); return; }
        float now = MpNow;
        for (int c = 0; c < f.Full.Length; c++)
            if (f.Use[c]) MpFaceHoldStart(api, f.Full[c], now);
        MpFaceScanMissing(f);
        MpFacePreloadCheck(f);
    }

    // The clip API + our one rented ZCancelSource. null = the API isn't available. Cold.
    private ApClipApi? MpFaceHoldApi()
    {
        var api = ApClipApiGet();
        if (api != null && _mpFaceCancel == null)
        {
            try { _mpFaceCancel = api.CancelRent?.Invoke(null, null); }
            catch (Exception ex) { ApLine($"[MpFace] ZCancelSource.Rent failed {ApMsg(ex)}"); }
        }
        return api;
    }

    // One held load per prefixed clip name, shared by every dancer (and the baked mouth, MouthBake.cs). Already held /
    // loading / failed → nothing. Cold.
    private void MpFaceHoldStart(ApClipApi api, string name, float now)
    {
        if (_mpFaceHolds.ContainsKey(name)) return;
        var h = new MpFaceHold { Started = now };
        _mpFaceHolds[name] = h;
        try
        {
            var fs = api.FsFromString.Invoke(null, new object[] { name });
            h.Task = api.LoadClip.Invoke(null, new[] { fs, _mpFaceCancel });
            if (h.Task == null) { h.State = 2; h.Missing = true; _mpFaceMissNew = true; return; }
            _mpFaceLoadsPending++;
            MpFaceHoldStep(name, h, now);   // a cached clip completes synchronously
        }
        catch (Exception ex) { h.State = 2; ApLine($"[MpFace] preload {name}: LoadClip failed {ApMsg(ex)}"); }
    }

    // Managed copy of a HELD clip's blob (header-gated, Engine.ClipBlob.cs). null = not held / gate failed. Cold.
    private byte[]? MpFaceHoldBytes(string name)
    {
        if (!_mpFaceHolds.TryGetValue(name, out var h) || h.State != 1 || h.Ptr == null) return null;
        var root = ApPtrOf(h.Ptr);
        if (root == IntPtr.Zero) return null;
        var c = new ApClip { Name = name, Ptr = h.Ptr, Root = root, FromLoad = true };   // transient: never freed (the hold owns it)
        if (!ApClipHeader(c, force: false)) return null;
        var b = new byte[c.Length];
        Marshal.Copy(c.Root, b, 0, c.Length);
        return b;
    }

    // From MpFaceApply; real work ≤ 10 Hz and only while a load or a dancer's preload line is outstanding.
    private void MpFacePreloadPoll(float now)
    {
        if (now < _mpFacePollAt) return;
        _mpFacePollAt = now + MpFacePollSec;
        if (_mpFaceLoadsPending > 0)
            foreach (var kv in _mpFaceHolds)
                if (kv.Value.State == 0) MpFaceHoldStep(kv.Key, kv.Value, now);
        bool scan = _mpFaceMissNew;
        _mpFaceMissNew = false;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            if (_mpDancers[i]?.Face is not { } f) continue;
            if (scan) MpFaceScanMissing(f);
            if (!f.PreDone) MpFacePreloadCheck(f);
        }
    }

    // Every used clip whose shared hold failed as Missing → MpFaceClipMissing (retry with the fallback prefix, or skip).
    private void MpFaceScanMissing(MpFace f)
    {
        for (int c = 0; c < f.Full.Length; c++)
            if (f.Use[c] && _mpFaceHolds.TryGetValue(f.Full[c], out var h) && h.Missing) MpFaceClipMissing(f, c, "did not load");
    }

    // A clip failed for this dancer. Region prefix (FacePrefix.cs) ≠ the eye-base prefix and not retried yet → retry the
    // clip under the fallback prefix. Otherwise stop using it (its channels are skipped; the layer's other clips still
    // play) and log ONCE per (dancer, clip). Safe from the per-tick path: string work only on this one-shot transition.
    private void MpFaceClipMissing(MpFace f, int c, string why)
    {
        if (!f.Use[c]) return;
        string old = f.Full[c];
        if (!f.Retried[c] && !old.StartsWith(f.Prefix, StringComparison.Ordinal))
        {
            f.Retried[c] = true;
            f.Full[c] = f.Prefix + MpFaceClips[c];
            ApLine($"[MpFace] {f.Who}: {old} {why} — retrying as {f.Full[c]}");
            MpFacePreloadStart(f);
            return;
        }
        f.Use[c] = false;
        f.Missing[c] = true;
        for (int li = 0; li < f.Playing.Length; li++) if (f.Playing[li] == c) f.Playing[li] = -1;
        if (_mpFaceMissLogged.Add(f.Who + "|" + old))
            ApLine($"[MpFace] {f.Who}: clip {old} {why} — skipping it (channels → {MpFaceClips[c]} not driven)");
    }

    private void MpFaceHoldStep(string name, MpFaceHold h, float now)
    {
        int st;
        try { st = Convert.ToInt32(ApGet(h.Task!, "Status"), CultureInfo.InvariantCulture); }
        catch (Exception ex) { MpFaceHoldEnd(h, 2); ApLine($"[MpFace] preload {name}: Status read failed {ApMsg(ex)}"); return; }
        if (st == 0)
        {
            if (now - h.Started < MpFaceLoadMaxSec) return;
            MpFaceHoldEnd(h, 2, missing: true);   // if it completes later its refcount leaks (harmless, see header)
            ApLine($"[MpFace] preload {name}: still pending after {MpFaceLoadMaxSec:0} s — dropped");
            return;
        }
        try
        {
            h.Ptr = ApCall(ApCall(h.Task!, "GetAwaiter")!, "GetResult");   // once: consumes the pooled UniTask source
            bool ok = h.Ptr != null && ApPtrOf(h.Ptr) != IntPtr.Zero;
            MpFaceHoldEnd(h, ok ? 1 : 2, missing: !ok);
            if (!ok) ApLine($"[MpFace] preload {name}: null blob (clip name unknown?)");
        }
        catch (Exception ex) { MpFaceHoldEnd(h, 2, missing: true); ApLine($"[MpFace] preload {name}: status={st} GetResult threw {ApMsg(ex)}"); }
    }

    private void MpFaceHoldEnd(MpFaceHold h, int state, bool missing = false)
    {
        h.State = state;
        h.Missing = missing;
        if (missing) _mpFaceMissNew = true;
        h.Task = null;
        _mpFaceLoadsPending--;
    }

    // One line per dancer once its whole USED set is held (or failed / 2 s passed).
    private void MpFacePreloadCheck(MpFace f)
    {
        int held = 0, failed = 0, used = 0;
        for (int c = 0; c < f.Full.Length; c++)
        {
            if (!f.Use[c] && !f.Missing[c]) continue;   // not keyed by this motion → never loaded
            used++;
            if (f.Missing[c]) failed++;
            else if (_mpFaceHolds.TryGetValue(f.Full[c], out var h)) { if (h.State == 1) held++; else if (h.State == 2) failed++; }
        }
        double ms = (Stopwatch.GetTimestamp() - f.PreT0) * 1000.0 / Stopwatch.Frequency;
        bool all = held + failed == used;
        if (!all && ms < MpFacePreloadMaxSec * 1000) return;
        f.PreDone = true;
        ApLine($"[MpFace] preload {f.Who} {ms.ToString("0", CultureInfo.InvariantCulture)}ms held={held}/{used}" +
               (failed > 0 ? $" failed={failed}" : "") + (all ? "" : " TIMEOUT (still loading — sends use the game's async path)"));
    }

    // ECSAnimHeadComp.controller_ / ECSAnimHeadController.cancelSources_ offsets, resolved ONCE by field name from the
    // interop wrappers' NativeFieldInfoPtr_<field> (il2cpp FieldInfo*) → il2cpp_field_get_offset, so a game update that adds
    // a field can't silently shift them again. Fallback = the release_4.7 values verified in dump.cs (252838 / 253945):
    // controller_ @0x40; cancelSources_ @0x178 — S4 added curManualClips_ @0x170, which is where S3's cancelSources_ was
    // (reading 0x170 on S4 = the clip-name string[]: non-null after any send → every send counted as "pending").
    private static int _mpFaceCtrlOff = -1, _mpFaceCancelOff = -1;
    private static string _mpFaceOffSrc = "";

    private static void MpFaceResolveOffsets()
    {
        if (_mpFaceCtrlOff >= 0) return;
        int ctrl = MpFaceFieldOffset("Panda.ZGame.ECSAnimHeadComp", "controller_");
        int cancel = MpFaceFieldOffset("Panda.ZGame.ECSAnimHeadController", "cancelSources_");
        _mpFaceOffSrc = $"controller_=0x{(ctrl > 0 ? ctrl : 0x40):X}{(ctrl > 0 ? "" : " (S4 const)")} " +
                        $"cancelSources_=0x{(cancel > 0 ? cancel : 0x178):X}{(cancel > 0 ? "" : " (S4 const)")}";
        _mpFaceCtrlOff = ctrl > 0 ? ctrl : 0x40;
        _mpFaceCancelOff = cancel > 0 ? cancel : 0x178;
    }

    private static int MpFaceFieldOffset(string type, string field)
    {
        try
        {
            var t = StellarInterop.FindType(type);
            var fi = t?.GetField("NativeFieldInfoPtr_" + field, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
            return fi?.GetValue(null) is IntPtr p && p != IntPtr.Zero ? (int)IL2CPP.il2cpp_field_get_offset(p) : -1;
        }
        catch { return -1; }
    }

    // Raw read of the head controller's cancelSources_[layer] right after a send (see header). Zero allocation.
    private static bool MpFaceLayerPending(MpFace f, int layer)
    {
        if (f.HcPtr == IntPtr.Zero || _mpFaceCtrlOff < 0) return false;
        var ctrl = Marshal.ReadIntPtr(f.HcPtr, _mpFaceCtrlOff);
        if (ctrl == IntPtr.Zero) return false;
        var arr = Marshal.ReadIntPtr(ctrl, _mpFaceCancelOff);
        if (arr == IntPtr.Zero || (uint)layer >= (uint)Marshal.ReadInt32(arr, 0x18)) return false;
        return Marshal.ReadIntPtr(arr, 0x20 + layer * 8) != IntPtr.Zero;
    }
}
