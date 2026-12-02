using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.PhotoStudio.Songs;

namespace Stellar.PhotoStudio;

// Motion Studio — PREFETCH of a saved line-up's player looks (speed-up, user-approved 2026-12-02). Rebuilding a line-up
// adds its dancers one at a time (.SongRestore.cs), and each Clone player add starts with a server round trip
// (AsyncGetSocialData) + GenModelByLuaSocialData before its model can even begin to load. Those fetches don't depend on
// each other, so the restore starts them UP FRONT: up to MsPreWindow players ahead (in saved order) are fetched at once
// through GhostLua's keyed fetch (__stPsMsFetchTo into __stPsMsPreRes<n> / __stPsMsPreModel<n>; n is never reused, so a
// late answer can't be mistaken for a newer request). When the queue reaches a player, MpcStartPre hands its prefetch to
// the normal clone job (.Clone.cs): the look is usually in and the helper model often already loaded, so only the ECS
// clone step is left. The other steps (copies, monsters) are unaffected.
//   • Answers are POLLED (no Lua → C# callback): ≤ MsPreWindow result-string reads per pass, by the add chain's poll
//     (30 Hz while the rebuild runs, MotionStudio.FastPoll.cs).
//   • A landed helper is registered (MotionStudio.Made.cs, owner "line-up prefetch") and placed on your spot so it loads
//     where its clone will stand.
//   • Unused prefetches are RECYCLED: the step failed / was skipped, the line-up finished or was cancelled (another song,
//     Use again, Clear, Stop / Cancel, logout, dispose). One still in flight goes to the DRAIN list: its keyed answer is
//     still awaited (up to MsPreDrainSec from its start) and the model it parks is recycled at once — the late-answer
//     leak the shared fetch slot still has (ECS-Animation-Rukhanka.md "Stop on a Clone player") can't happen here.
// Cold: one fetch start per saved player; nothing runs while no line-up is being rebuilt.
internal sealed partial class MotionStudio
{
    private const int MsPreWindow = 4;          // looks fetched or held (not yet handed to an add) at once
    private const float MsPreDrainSec = 45f;    // a dropped in-flight fetch: its late model is still collected this long

    private sealed class MsPre
    {
        public RestoreStep Step = null!;
        public string Name = "", ResG = "", ModelG = "";
        public float Started, Until, DoneAt;
        public bool Done;                       // answered (Helper = the model, or null + Msg = why) or timed out
        public object? Helper;
        public string Msg = "";
    }

    private readonly List<MsPre> _msPreDrain = new();
    private int _msPreSeq;

    // Start fetches for the next saved players (from the queue's position on) until MsPreWindow are fetched / held.
    private void MsPreFill(MsRestore r)
    {
        if (r.Done || _msRestore != r) return;
        if (r.PreNext < r.Next) r.PreNext = r.Next;   // steps already started use their own path
        while (r.Pre.Count < MsPreWindow && r.PreNext < r.Steps.Count)
        {
            var st = r.Steps[r.PreNext++];
            if (st.Kind != RestoreKind.Player || !st.Valid) continue;
            int n = ++_msPreSeq;
            string k = n.ToString(CultureInfo.InvariantCulture);
            var p = new MsPre { Step = st, Name = st.Name, ResG = "__stPsMsPreRes" + k, ModelG = "__stPsMsPreModel" + k, Started = MpNow };
            p.Until = p.Started + MpGhostWaitSec;
            bool ok;
            try { ok = MpFetchToStart(st.CharId, p.ResG, p.ModelG); }
            catch (Exception ex) { ok = false; MpStageLog($"song setup: prefetch of '{st.Name}' threw {ApMsg(ex)}"); }
            if (!ok) continue;   // Lua not ready: that step fetches on its own when its turn comes
            r.Pre.Add(p);
            MpStageLog($"song setup: prefetching the look of '{st.Name}' (saved position {st.Pos})");
        }
    }

    // The add chain's poll: answers of the line-up's prefetches, then the drain.
    private void MsPrePoll()
    {
        var r = _msRestore;
        if (r != null)
        {
            bool landed = false;
            foreach (var p in r.Pre) if (!p.Done && MsPreTake(p) && p.Helper != null) { MsPreSpot(p.Helper); landed = true; }
            if (landed || r.Pre.Count < MsPreWindow) MsPreFill(r);
        }
        for (int i = _msPreDrain.Count - 1; i >= 0; i--)
        {
            var p = _msPreDrain[i];
            if (!MsPreTake(p)) continue;
            _msPreDrain.RemoveAt(i);
            if (p.Helper != null) MsPreRecycle(p, "answered after it was dropped");
        }
    }

    // Read a prefetch's answer. true = Done now (just answered / timed out).
    private bool MsPreTake(MsPre p)
    {
        if (p.Done) return true;
        if (!MpTakeResult(p.ResG, p.Until, out var res)) return false;
        p.Done = true;
        p.DoneAt = MpNow;
        if (res == null)
        {
            p.Msg = $"fetch: no answer after {(p.Until - p.Started):0} s";
            // Not answered yet ≠ never: keep collecting its model for a while (a no-op when this IS the drain's entry).
            if (p.Until < p.Started + MsPreDrainSec)
                _msPreDrain.Add(new MsPre { Step = p.Step, Name = p.Name, ResG = p.ResG, ModelG = p.ModelG, Started = p.Started, Until = p.Started + MsPreDrainSec });
            return true;
        }
        if (!res.StartsWith("OK", StringComparison.Ordinal)) { p.Msg = "fetch: " + res; return true; }
        p.Helper = MpTakeLuaModel(p.ModelG, out var why);   // registered in the model registry
        p.Msg = p.Helper != null ? res : "fetch: " + why;
        return true;
    }

    // A prefetched helper loads where its clone will stand (never drawn: layer 30, recycled once the clone is ready).
    private void MsPreSpot(object model)
    {
        if (!MpPlayerSpot(out var pos, out var rot, out _)) return;
        try { ApCall(model, "SetAttrGoPosition", pos); ApCall(model, "SetAttrGoRotation", rot); }
        catch (Exception ex) { MpStageLog($"song setup: prefetched helper place failed {ApMsg(ex)}"); }
    }

    // The queue reached a player: its prefetch, removed from the restore (the clone job owns it from now on). null = none.
    private MsPre? MsPreClaim(MsRestore r, RestoreStep st)
    {
        for (int i = 0; i < r.Pre.Count; i++)
        {
            if (!ReferenceEquals(r.Pre[i].Step, st)) continue;
            var p = r.Pre[i];
            r.Pre.RemoveAt(i);
            return p;
        }
        return null;
    }

    // A step that won't be added (failed / skipped): its prefetch goes.
    private void MsPreDropStep(MsRestore r, RestoreStep st, string why)
    {
        var p = MsPreClaim(r, st);
        if (p != null) MsPreRelease(p, why);
    }

    private void MsPreDropAll(MsRestore r, string why)
    {
        foreach (var p in r.Pre) MsPreRelease(p, why);
        r.Pre.Clear();
    }

    // Not wanted any more: a held helper is recycled, one still in flight is drained.
    private void MsPreRelease(MsPre p, string why)
    {
        if (!p.Done)
        {
            p.Until = Math.Max(p.Started + MsPreDrainSec, MpNow + 1f);
            _msPreDrain.Add(p);
            return;
        }
        if (p.Helper != null) MsPreRecycle(p, why);
    }

    private void MsPreRecycle(MsPre p, string why)
    {
        var m = p.Helper!;
        p.Helper = null;
        bool ok;
        try { ok = MpGhostRecycle(m, MpGhostLuaKind); }
        catch (Exception ex) { ok = false; why += "; recycle threw " + ApMsg(ex); }
        MpStageLog($"song setup: prefetched look of '{p.Name}' not used ({why}) — recycled={ok}");
    }

    // Model registry owner check (MotionStudio.Made.cs): a held prefetch helper is not an orphan.
    private bool MsPreOwns(object? model)
    {
        if (model == null || _msRestore == null) return false;
        foreach (var p in _msRestore.Pre)
            if (p.Helper != null && (ReferenceEquals(p.Helper, model) || MpPtrOf(p.Helper) == MpPtrOf(model))) return true;
        return false;
    }

    // Logout / dispose: the Lua state goes with the session, nothing can answer any more.
    private void MsPreReset() => _msPreDrain.Clear();
}
