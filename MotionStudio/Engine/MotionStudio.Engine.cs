using System;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace Stellar.PhotoStudio;

// Motion Studio engine — the parts of the Experiment plugin's Anim Probe that the player needs at runtime: custom clip
// load / play / free (Engine.Clip*.cs), the in-process VMD → clip conversion (Engine.Vmd.cs), photo copies
// (Engine.Clone.cs), face / lip (Engine.Face*.cs), rig blob reads (Engine.Rig*.cs) and the IL2CPP reflection helpers
// (Engine.Reflection.cs). Research: Knowledge Base\ECS-Animation-Rukhanka.md. Local-only: every game call is client-side.
//
// The probe's file command channel (C:\Users\Public\gamectl\animprobe\cmd.txt) and its research commands are NOT ported:
// Motion Studio is driven by its window only. ApLine is kept as the engine's log line (BepInEx log, no out.txt).
//
// Performance: one 250 ms poll that is a handful of field checks unless a clip load, a conversion, a Clone player add,
// a monster model or a ghost visibility re-assert is in flight. While an add is in flight its chain moves to a 30 Hz
// pass on the frame hook (MotionStudio.FastPoll.cs) and this poll skips it.
internal sealed partial class MotionStudio
{
    private IDisposable? _apPoll;

    private void InitEngine() =>
        _apPoll = _services.Framework.Every(TimeSpan.FromMilliseconds(250), EnginePoll);

    private void DisposeEngine()
    {
        try { _apPoll?.Dispose(); } catch { }
        _apPoll = null;
        _apVmdJob = null;   // a running conversion's result is dropped when it posts back (ApVmdFinish)
        try { MmDispose(); } catch { }        // `mpmouth` probe: stop its head layer before the clips are leaked (.MouthProbeBake.cs)
        try { ApClipDispose(); } catch { }    // stops our clip layers, leaks native clips on purpose (Engine.Clip.cs)
        try { if (_apClone != null) ApUnclone(); } catch { }   // don't leak the photo clone model across a plugin reload
    }

    private void EnginePoll()
    {
        if (_apClipLoads.Count > 0 || _apClipFree.Count > 0) ApClipTick();   // pending LoadClip polls / deferred frees
        if (_apVmdJob != null)   // a conversion waiting for idle clips
        {
            try { ApVmdTick(); }
            catch (Exception ex) { var j = _apVmdJob; _apVmdJob = null; ApException(ex); j?.Done?.Invoke(j, null); }
        }
        if (_mpFindPending) MpFindPoll();                                          // search answer pending (.GhostLua.cs)
        if (!MsFastLive) MsAddChainPoll();  // fetch / clone / monster / line-up adds — at 30 Hz from the frame hook while one runs (.FastPoll.cs)
        MsFastSync();                                                              // fast add poll on / off (cold)
        if (_mpIdleRetryAny) MpIdleRetryTick();                                    // landing idle snapshot retry, ≤ 2 s after an add (.IdleBase.cs)
        if (_mpVerifyAny) MpStopVerifyTick();                                      // post-release L0 check, ≥ 0.3 s after a Stop / let-go (.StopVerify.cs)
        if (_mpGhostShowOn || MpGhostOnStage()) MpGhostShowTick();                 // ghost / clone visibility re-assert, ≤ 2.5 Hz (.CloneShow.cs)
        if (_mpcWindow is { IsShown: true }) MpcUiTick();                         // Clone player window status / countdown (.CloneWindow.cs)
        if (_mpmWindow is { IsShown: true }) MpmUiTick();                         // Add monster window status (.MonsterWindow.cs)
        if (_mpMouthBakes.Count > 0) MpMouthPoll();                                // blended mouth bakes + 1 Hz head check (.MouthBake.cs)
        MmPoll();                                                                  // `mpmouth` dev probe: Developer Mode only (.MouthProbe*.cs)
    }

    // ── output ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Engine log line (cold paths only: a load, a conversion report, an add).
    private void ApLine(string s) => MsInfo("[MotionStudio] " + s);

    private void ApException(Exception ex)
    {
        var e = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
        _services.Log.Warning($"[MotionStudio] {e.GetType().FullName}: {e.Message}\n{e.StackTrace ?? "(no stack)"}");
    }

    private static string ApMsg(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } i } ? $"{i.GetType().Name}: {i.Message}" : $"{ex.GetType().Name}: {ex.Message}";

    private static string ApF(Vector3 v) =>
        string.Format(CultureInfo.InvariantCulture, "({0:0.###},{1:0.###},{2:0.###})", v.x, v.y, v.z);

    private static string ApF(Quaternion q) =>
        string.Format(CultureInfo.InvariantCulture, "q({0:0.####},{1:0.####},{2:0.####},{3:0.####}) e{4}",
            q.x, q.y, q.z, q.w, ApF(q.eulerAngles));
}
