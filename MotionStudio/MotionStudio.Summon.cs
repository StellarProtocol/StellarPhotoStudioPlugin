using System;
using System.Collections.Generic;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Songs;

namespace Stellar.PhotoStudio;

// Motion Studio — "Clone player" on the framework summon service (fw 2.38.0 ISummons, Knowledge Base\
// Framework-Summon-Service.md "Adoption" 2; until PS 4cc57ed this was the plugin's own MotionStudio.Clone.cs / .GhostLua.cs /
// .CloneShow.cs chain, which the framework service was ported from). A player who isn't nearby becomes a normal copy row
// (name label, motion pick, place, ✕; counts toward the 20 slots); the framework fetches the look, builds the ECS model,
// keeps it visible and hides the weapon. Motion Studio drives the summon's model (ISummoned.Model) like any copy: clip
// drive, face / mouth, Place mode, cloth, and its OWN Stop hand-back + verify (.ReleaseIdle.cs / .StopVerify.cs — the
// framework's PlayIdle has no landing snapshot and no verify, so it is not used).
//   • Summon(charId, { At, Yaw }) — NO Unique (two of the same player allowed), NO HideReal (the real player stays), NO
//     SceneBound (a dancer ends only by what ends it here, plus the framework's zone change / logout / unload release).
//     A window add stands where you stand, facing your way (At / Yaw left null); a saved line-up's player stands on its
//     saved place from the start (At / Yaw = anchor ⊕ saved offsets, .SongRestore.cs).
//   • An add holds a stage slot from the Summon call on (MpStageUsed). On Ready (ISummoned.StateChanged, raised on the
//     framework's tick) it joins the stage at once — unless the group is loading (held ≤ 60 s, re-tried by the add chain's
//     poll) or it is a line-up player whose turn hasn't come (the queue claims it in saved order). Failed / released before
//     it landed → the window row shows "failed" / the line-up says "Couldn't load".
//   • Same plugin = same ISummons list: the summons also show in Photo Studio's Pose PERSON list (user decision 2026-12-02).
//     Pose › Remove copy (or a framework release: zone change, logout) on one → its dancer leaves this stage cleanly:
//     the dancer's own StateChanged hook sees Released, and — the model is already recycled by then — the row is dropped
//     WITHOUT a single game call on it (MsSummonGone). Pose's Reset scene leaves Motion Studio's summons alone (OwnsSummon).
//   • Our own removal (✕, Clear, logout / dispose) lets go of the dancer first (the model still lives), then Release().
// Timing: one "[MpStage] clone <name>: summon X ms (Summon → Ready) · total T ms" line per landing (the framework logs its
// own look / model / clone split as "[Summons] summon … ready").
// Performance: no per-frame work. The framework polls the build; we react to its events; the add chain's poll walks the
// pending list (≤ 20) only while an add is pending.
internal sealed partial class MotionStudio
{
    private const float MsSumInsertSec = 60f;   // a ready summon waits this long for a loading stage

    private sealed class MsSumAdd
    {
        public SummonMatch? Match;   // window add: its search row (the row's feedback goes by identity); null = line-up
        public RestoreStep? Step;    // line-up add: started early, joins when the queue CLAIMS it (saved order)
        public bool Claimed;
        public string Name = "";
        public long CharId;
        public ISummoned H = null!;
        public float Started, ReadyAt, ClaimedAt, Until;   // Until = the insert hold's deadline (from Ready)
        public Action OnState = null!;
    }

    private readonly List<MsSumAdd> _msSumAdds = new();
    private MsSumAdd? _mpcAdd;   // the window's add in flight (one at a time, as before)
    private bool _msDeadRows;    // a dancer's summon was released elsewhere while the group loaded: its row goes after

    // ── start ─────────────────────────────────────────────────────────────────────────────────────────────────────
    // Add on a match row.
    private void MpcAdd(SummonMatch m)
    {
        if (!MpcCanAdd) return;
        _mpcFailFor = null;
        var a = MsSumStart(m.Name, m.CharId, null, null);
        if (a == null) { MpcFailed(m); return; }
        a.Match = m;
        _mpcAdd = a;
        _mpErr = "";
        MpStatusDirty();
        MpcUiTick();
        MsSumState(a);   // a summon the framework failed on the spot (Lua not ready) answers now
    }

    // null = refused (logged): not available, or the framework's 20-summon cap (all plugins together) is reached.
    private MsSumAdd? MsSumStart(string name, long charId, Position3D? at, float? yaw)
    {
        var s = _services.Summons;
        if (!s.IsAvailable) { MpStageLog($"clone {name} ({charId}): can't summon now (not in the world / the scene is settling)"); return null; }
        var h = s.Summon(charId, new SummonOptions { At = at, Yaw = yaw });
        if (h == null)
        {
            MpStageLog($"clone {name} ({charId}): the framework refused the summon (limit {SummonOptions.MaxSummons} across all plugins?)");
            return null;
        }
        var a = new MsSumAdd { Name = name, CharId = charId, H = h, Started = MpNow };
        a.OnState = () => MsSumState(a);
        h.StateChanged += a.OnState;
        _msSumAdds.Add(a);
        MpStageLog($"clone {name} ({charId}): summoning" + (at.HasValue ? " at its saved place" : " where you stand"));
        MpStatusDirty();
        return a;
    }

    // ISummoned.StateChanged of a pending add (framework tick), or called right after a start / claim.
    private void MsSumState(MsSumAdd a)
    {
        if (!_msSumAdds.Contains(a)) return;
        try
        {
            switch (a.H.State)
            {
                case SummonState.Ready:
                    if (a.ReadyAt == 0f) { a.ReadyAt = MpNow; a.Until = MpNow + MsSumInsertSec; }
                    MsSumTryInsert(a);
                    if (_msRestore is { } r) MsPreFill(r);   // a loading slot freed: start the next saved player
                    break;
                case SummonState.Failed: MsSumFail(a, "summon failed: " + (a.H.FailReason ?? "?")); break;
                case SummonState.Released: MsSumFail(a, "released before it joined the stage"); break;
            }
        }
        catch (Exception ex) { MpStageLog($"clone {a.Name}: state handler threw {ApMsg(ex)}"); }
    }

    // The add chain's poll (MotionStudio.FastPoll.cs), only while adds are pending: a ready one held by a loading stage.
    private void MsSumTick()
    {
        for (int i = _msSumAdds.Count - 1; i >= 0; i--)
            if (i < _msSumAdds.Count && _msSumAdds[i] is { H.State: SummonState.Ready } a) MsSumTryInsert(a);
    }

    private void MsSumTryInsert(MsSumAdd a)
    {
        if (a.Step != null && !a.Claimed) return;   // a line-up player waits for its turn (saved order)
        if (_mpState == MpState.Loading)
        {
            if (MpNow > a.Until) MsSumFail(a, $"the stage kept loading for {MsSumInsertSec:0} s");
            return;
        }
        MsSumInsert(a);
    }

    private void MsSumInsert(MsSumAdd a)
    {
        if (_mpCopyCount >= MpMaxCopies) { MsSumFail(a, "the stage is full"); return; }   // the reservation should prevent it
        var h = a.H;
        var model = h.Model;
        if (model == null) { MsSumFail(a, "ready, but the framework gave no model"); return; }
        MsSumForget(a);
        var you = MpYou;
        int n = _mpCopyCount + 1;
        string label = h.Name.Length > 0 ? h.Name : a.Name;
        var d = new MpDancer
        {
            Model = model, Ptr = MpPtrOf(model), Created = MpNow, NextPoll = MpNow, Ghost = MpGhostEcsKind,
            Label = label, Summon = h, SrcCharId = a.CharId.ToString(CultureInfo.InvariantCulture),
            Motion = you.Motion, MotionIdx = you.MotionIdx,   // You's motion, else Stand still
        };
        // Uid / mesh / Hip_J (cold reflection, once): the framework only calls a summon Ready after the same test.
        try { d.Ready = MpTargetReady(ApModelOf(model), d); } catch { d.Ready = false; }
        d.SummonHook = () => MsSummonState(d);
        h.StateChanged += d.SummonHook;
        _mpDancers[n] = d;
        _mpCopyCount = n;
        MpStageAppended();   // the STAGE list scrolls to the new bottom row (.StagePanel.cs)
        if (d.Ready)
        {
            MpIdleSnap(d, "landed");   // its game idle clip, before anything of ours is laid (Stop replays it, .ReleaseIdle.cs)
            MpClearGameAction(d, $"clone {label} in", idle: true);   // plain idle, never an inherited action (.ActionClear.cs)
        }
        MpPartRecalc();
        MpStatusDirty();
        float now = MpNow;
        string turn = a.Step == null ? ""
            : a.ReadyAt <= a.ClaimedAt ? $" (started early: ready {MsMs(a.ClaimedAt - a.ReadyAt)} ms before its turn)"
            : $" (started early: ready {MsMs(a.ReadyAt - a.ClaimedAt)} ms into its turn)";
        MpStageLog($"clone {label}: in as {MpSlotNames[n]} (uid {d.Uid}, motion '{d.Motion?.Name ?? "Stand still"}')" +
                   (d.Ready ? "" : $" — NOT ready by our check (uid {d.Uid} mesh {d.Mesh} Hip_J {d.Hip}): polled like a photo copy"));
        MpStageLog($"clone {label}: summon {MsMs(a.ReadyAt - a.Started)} ms (Summon → Ready) · total {MsMs(now - a.Started)} ms{turn}");
        if (a.Match != null) MpcAdded(a.Match, n);
        if (a.Step != null) MsRestoreDone(a, n);
    }

    private void MsSumFail(MsSumAdd a, string why)
    {
        MpStageLog($"clone {a.Name} ({a.CharId}) FAILED: {why}");
        MsSumForget(a);
        if (a.H.State is SummonState.Loading or SummonState.Ready) a.H.Release();
        if (a.Match != null) MpcFailed(a.Match);
        if (a.Step == null) return;
        if (a.Claimed) MsRestoreDone(a, -1);
        else _msRestore?.PreFailed.Add(a.Step);   // started early and lost before its turn: that step fails when reached
    }

    private void MsSumForget(MsSumAdd a)
    {
        _msSumAdds.Remove(a);
        a.H.StateChanged -= a.OnState;
        if (_mpcAdd == a) _mpcAdd = null;
        MpStatusDirty();
    }

    // Not wanted any more (Clear, a line-up cancelled / done, logout, dispose): forgotten, then released.
    private void MsSumCancel(MsSumAdd a, string why)
    {
        MpStageLog($"clone {a.Name}: cancelled while {a.H.State} ({why})");
        MsSumForget(a);
        a.H.Release();
    }

    // The window's add (Clear). A line-up's adds go with MsSumDropRestore.
    private void MsSumCancelWindow(string why)
    {
        if (_mpcAdd is { } a) { MsSumCancel(a, why); MpcUiTick(); }
    }

    private void MsSumCancelAll(string why)
    {
        for (int i = _msSumAdds.Count - 1; i >= 0; i--) if (i < _msSumAdds.Count) MsSumCancel(_msSumAdds[i], why);
    }

    // ── a summon on the stage ─────────────────────────────────────────────────────────────────────────────────────
    // The dancer's own StateChanged: Released by someone else (Pose › Remove copy, a zone change / logout / unload). Our
    // own release clears d.Summon first, so it never comes here.
    private void MsSummonState(MpDancer d)
    {
        if (d.Summon is not { State: SummonState.Released }) return;
        try { MsSummonGone(d); }
        catch (Exception ex) { MpStageLog($"clone {d.Label}: drop after release threw {ApMsg(ex)}"); }
    }

    // The framework has ALREADY recycled the model (Release: posing → hides → recycle → Released): nothing below may call
    // the game on it — no let-go, no face reset, no layer stop (a recycled model / uid can be handed to someone else).
    private void MsSummonGone(MpDancer d)
    {
        int slot = MpSlotOf(d);
        d.Summon = null;
        if (slot < 1) return;
        MpStageLog($"clone {d.Label}: its summon was released elsewhere (Photo Studio Pose / zone change / logout) — leaves the stage");
        if (d == _plD) MpPlaceExit("copy removed");
        ApClipForgetUid(d.Uid);
        MpClothForgetUid(d.Uid);
        MsFaceForgetDead(d);
        MsSwapDrop(d);
        d.Need = null; d.Clip = null; d.Driven = false; d.Laid = false; d.LastNorm = -1f;
        d.Model = null; d.Ready = false; d.Uid = 0; d.IdleRetryUntil = 0f; d.Gone = true;
        if (_mpState == MpState.Loading) { _msDeadRows = true; MpStatusDirty(); return; }   // rows can't shift mid-load
        MpRemoveCopyAt(slot);   // nothing left to let go or recycle: only the row goes
    }

    // Engine poll while _msDeadRows: the group finished loading → the dead rows go.
    private void MsDeadRowsTick()
    {
        if (_mpState == MpState.Loading) return;
        _msDeadRows = false;
        for (int i = _mpCopyCount; i >= 1; i--) if (_mpDancers[i] is { Gone: true }) MpRemoveCopyAt(i);
    }

    // A dead model's face: our bookkeeping only (mouth clip refs), no PlayDefault / layer stop.
    private void MsFaceForgetDead(MpDancer d)
    {
        d.FaceTried = false;
        var f = d.Face;
        if (f == null) return;
        d.Face = null;
        if (f.Mouth is { } m)
        {
            f.Mouth = null;
            MpMouthRef(m.Bake, -1);
            MpMouthRef(m.Want, -1);
            m.Bake = m.Want = null;
            m.Played = m.Sent = false;
        }
    }

    /// <summary>A summon Motion Studio holds (on the stage or still being added): Photo Studio's Pose › Reset scene leaves
    /// it alone (Plugin.Summon.cs ReleaseSummons).</summary>
    internal bool OwnsSummon(EntityId id)
    {
        for (int i = 1; i <= _mpCopyCount; i++) if (_mpDancers[i]?.Summon is { } s && s.Id == id) return true;
        foreach (var a in _msSumAdds) if (a.H.Id == id) return true;
        return false;
    }

    private static string MsMs(float sec) => ((int)MathF.Round(sec * 1000f)).ToString(CultureInfo.InvariantCulture);
}
