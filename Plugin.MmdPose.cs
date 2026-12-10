using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Posing;

namespace Stellar.PhotoStudio;

// POSE panel "MMD files" (approved prototype _scratch\prototypes\ps-mmd-pose.html) — the panel half: the pose-files folder
// <game>\stellar\plugindata\stellar.photostudio.data\poses (made on first use), its worker scan, and the per-person flow. The engine half
// (convert → cache → lay on layer 0 → hand back) is Motion Studio's (MotionStudio\MotionStudio.Pose*.cs); the list UI is
// Plugin.MmdPoseList.cs.
//
// Who: the PERSON row's selection, like a game pose — you (posed live) or another player (the framework's photo copy, made
// here by a facing write if they weren't posed yet). NPC stand-ins are refused (a note): their bodies aren't player rigs and
// the idle hand-back is only proven on player bodies. While Motion Studio dances with you, the list is off for you (a note) —
// simpler and safer than stopping the dance from here; if Motion Studio starts dancing on you later, it takes over and your
// pose file comes off (PoseEnded). The first move on you makes a copy of you (fw 2.38) that the framework only replays its own
// intent into: a file worn on the live you then moves onto the copy, once (MmdFollowCopyOfYou, PoseFileHomes).
// The copy's ZModel: the framework's public IPosing.PosedModel (fw 2.38.0; no game read, no allocation). Polled only while
// a pick waits (cold). While it answers null the pick waits and then fails with the toast, nothing else breaks.
// Lifetime: like a game pose the choice belongs to the scene — not saved across sessions; Reset this person / Remove copy /
// a game pose / the scene ending / leaving the world / logout take it off (Reset this person with the hand-back to idle —
// the person stays; on you always).
// Performance: a 10 Hz step only while a pick waits for its model or a pose plays with the panel up; the folder scan runs on
// a worker (listing + one content peek per new / changed file, cached by path + mtime + size for the session).
public sealed partial class Plugin
{
    private const float MmdPickWait = 20f;   // s a pick may wait for the copy to be made / loaded
    private MmdPoseSettings _mmdSettings = null!;
    private readonly Dictionary<long, MmdPending> _mmdPending = new();
    private readonly HashSet<long> _mmdWorn = new();   // handed to the engine (PoseApply)
    private readonly PoseFileHomes _mmdHomes = new();   // which of them sit on the live you (moved once onto a copy of you)
    private readonly List<long> _mmdScratch = new();
    private float _mmdTickIn;

    private sealed class MmdPending
    {
        public IPoseTarget T = null!;
        public PoseFile F = null!;
        public bool Self;
        public float Since;
    }

    // <game>\stellar\plugindata\stellar.photostudio.data\poses — moved there once from plugindata\photostudio\poses (DataFolders.cs).
    private string PoseDir => _data.Poses;

    // Plugin.cs, right after Motion Studio exists.
    private void StartMmdPoses()
    {
        _mmdSettings = new MmdPoseSettings(_services.Config.GetSection("photostudio"));
        _motionStudio.PoseEnded += OnMmdPoseEnded;
        _motionStudio.PoseFrozen = () => SceneFrozen;   // the scene freeze holds an animated pose too
    }

    private long SelfKey => _services.CombatSnapshot.LocalEntityId.Value;

    /// <summary>Why the selected person can't wear a pose file now ("" = they can). Catalog strings: no allocation.</summary>
    private string MmdBlockWhy()
    {
        if (_posingCtl.SubjectIsSelf) return _motionStudio.PoseYouBusy ? T("pz.mmd.busy") : "";
        return _posingCtl.Person?.Kind == PersonKind.Npc ? T("pz.mmd.npc") : "";
    }

    private bool MmdCanPick() => PoseEnabled() && MmdBlockWhy().Length == 0;

    // A list row: the selected person wears the file at once (a held pose) / from frame 0, playing (an animated .vmd).
    private void PickPoseFile(PoseFile f)
    {
        if (!f.Usable || !MmdCanPick()) return;
        var key = _posingCtl.Subject.Value;
        if (_posingCtl.TouchForFile() is not { } t) return;
        var s = _posingCtl.State;
        s.Action = null;
        s.Detected = false;
        s.ActionUnlocked = true;
        s.UserPosed = true;   // no more following the person's own emote (PosingController.PollCurrentAction)
        s.Mmd = f;
        s.Moment = 0f;
        s.Playing = f.Animated;
        _mmdPending[key] = new MmdPending { T = t, F = f, Self = _posingCtl.SubjectIsSelf, Since = _services.Framework.TimeNow };
        _poseListOpen = false;
        MmdPump();
        _panelWin.MarkDirty();
    }

    // From TickPosing (in the world, panel up or not): ~10 Hz while a pick waits or the subject's pose plays (Moment redraw).
    private void TickMmdPoses(float dt)
    {
        bool playing = _panelWin.IsShown && _posingCtl.StateFor(_posingCtl.Subject.Value) is { Mmd: { Animated: true }, Playing: true };
        if (_mmdPending.Count == 0 && !playing) return;
        _mmdTickIn -= dt;
        if (_mmdTickIn > 0f) return;
        _mmdTickIn = PosePollInterval;
        if (_mmdPending.Count > 0) MmdPump();
        if (playing) _panelWin.MarkDirty();
    }

    // Hand waiting picks to the engine once their target is ready (you: at once; a copy: once the framework made it).
    private void MmdPump()
    {
        _mmdScratch.Clear();
        _mmdScratch.AddRange(_mmdPending.Keys);
        foreach (var key in _mmdScratch)
        {
            var p = _mmdPending[key];
            var s = _posingCtl.StateFor(key);
            if (s?.Mmd != p.F) { _mmdPending.Remove(key); continue; }   // picked something else meanwhile
            // A copy of you stands in (fw 2.38: made by a move; the real you is hidden): the file goes on the copy, never on
            // the hidden live you.
            if (p.Self && p.T.IsCopy) p.Self = false;
            var state = p.T.State;
            if (state is PoseTargetState.Failed or PoseTargetState.Full or PoseTargetState.Released) { MmdDrop(key, s, failed: false); continue; }
            object? model = null;
            if (!p.Self && (state != PoseTargetState.Ready ||
                            (model = _services.Posing.PosedModel(new EntityId(key))) is null))
            {
                if (_services.Framework.TimeNow - p.Since > MmdPickWait) MmdDrop(key, s, failed: true);
                continue;
            }
            _mmdPending.Remove(key);
            var f = p.F;
            var stamp = f.Mtime.Ticks.ToString(CultureInfo.InvariantCulture) + ":" + f.Size.ToString(CultureInfo.InvariantCulture);
            _motionStudio.PoseApply(key, model, p.Self ? "you" : "copy", f.Path, stamp, f.Kind == PoseFileKind.Vpd, f.Frames,
                s.Moment, s.Playing);
            _mmdWorn.Add(key);
            _mmdHomes.Worn(key, live: p.Self);
        }
        _mmdScratch.Clear();
    }

    private void MmdDrop(long key, PersonUiState? s, bool failed)
    {
        _mmdPending.Remove(key);
        if (s != null) { s.Mmd = null; s.Playing = false; s.Moment = 0f; }
        if (failed) _services.Notifications.Notify(T("pz.mmd.failed"), NotificationKind.Warning);
        _panelWin.MarkDirty();
    }

    /// <summary>Takes a person's pose file off. reset = hand the body back to idle; verify = check layer 0 ≥ 0.3 s later
    /// (a game pose follows).</summary>
    private void MmdTakeOff(long key, bool reset, bool verify = false)
    {
        _mmdPending.Remove(key);
        if (_mmdWorn.Remove(key)) _motionStudio.PoseRelease(key, reset, verify);
        _mmdHomes.Off(key);
        if (_posingCtl.StateFor(key) is { Mmd: not null } s) { s.Mmd = null; s.Playing = false; }
    }

    /// <summary>Reset this person = the pose and place only, the person stays (user decision 2026-12-02 — same rule for
    /// everyone; fw 2.38 IPoseTarget.ResetPose via PosingController.ResetPose): the pose file off first WITH the hand-back to
    /// idle, since every model now stays. Remove copy is <see cref="RemovePoseCopy"/> (Plugin.Section.Pose.cs).</summary>
    private void ResetPoseSubject()
    {
        MmdTakeOff(_posingCtl.Subject.Value, reset: true);
        _posingCtl.ResetPose();
        _panelWin.MarkDirty();
    }

    /// <summary>Every pose file off — the scene reset / leaving the world (copies are removed by the framework: no reset).</summary>
    private void MmdTakeOffAll()
    {
        if (_mmdWorn.Count == 0 && _mmdPending.Count == 0) return;
        _mmdPending.Clear();
        _mmdWorn.Clear();
        _mmdHomes.Clear();
        _motionStudio.PoseReleaseAll(resetCopies: false, "scene reset / left the world");
    }

    /// <summary>IPosing.Changed: a person whose target the framework released (they left, the scene ended) loses the file.
    /// A file on the live you gets the hand-back (you keep your model); one on a copy (incl. the copy of you) doesn't.</summary>
    private void MmdPrune()
    {
        if (_mmdWorn.Count == 0 && _mmdPending.Count == 0) return;
        _mmdScratch.Clear();
        foreach (var k in _mmdWorn) if (!_posingCtl.HasTarget(k)) _mmdScratch.Add(k);
        foreach (var k in _mmdPending.Keys) if (!_posingCtl.HasTarget(k) && !_mmdScratch.Contains(k)) _mmdScratch.Add(k);
        foreach (var k in _mmdScratch) MmdTakeOff(k, reset: _mmdHomes.OnLive(k));
        _mmdScratch.Clear();
    }

    /// <summary>The copy of you (fw 2.38: the first move on you clones you, hides the real you and replays only the
    /// framework's own intent — action, face, look, facing, place — into the copy): a pose file worn on the live you moves
    /// onto it, once. Off the real you WITH the hand-back to idle (hidden, but no clip of ours may stay on its layer 0; the
    /// release verify reads it back), then the same file at its live Moment / play state queued for the copy through the
    /// pick path (waits for PosedModel, times out with the toast). The reverse is the usual paths: Remove copy / Reset this
    /// person / leaving take it off the copy. From IPosing.Changed (raised right after the copy is made) and after a PLACE
    /// write — one count check when nothing is worn.</summary>
    private void MmdFollowCopyOfYou()
    {
        if (_mmdWorn.Count == 0) return;
        long key = SelfKey;
        if (_posingCtl.TargetOf(new EntityId(key)) is not { } t || !_mmdHomes.TakeMoveToCopy(key, t.IsCopy)) return;
        if (_posingCtl.StateFor(key) is not { Mmd: { } f } s) { MmdTakeOff(key, reset: true); return; }
        if (_motionStudio.PoseStateOf(key) != MotionStudio.PoseState.None) s.Moment = _motionStudio.PoseMoment(key);
        _mmdWorn.Remove(key);
        _motionStudio.PoseRelease(key, reset: true);
        _services.Log.Info($"[PhotoStudio] pose file {f.Name} moves onto the copy of you");
        _mmdPending[key] = new MmdPending { T = t, F = f, Self = false, Since = _services.Framework.TimeNow };
        MmdPump();
        _panelWin.MarkDirty();
    }

    // The engine let a pose go by itself (failed conversion, Motion Studio took you, you walked away).
    private void OnMmdPoseEnded(long key, bool failed)
    {
        _mmdWorn.Remove(key);
        _mmdHomes.Off(key);
        MmdDrop(key, _posingCtl.StateFor(key), failed);
    }

    // ── panel actions on the worn file (the game-pose controls route here while State.Mmd is set) ────────────────────
    private float MmdMoment(PersonUiState s) =>
        _motionStudio.PoseStateOf(_posingCtl.Subject.Value) != MotionStudio.PoseState.None ? _motionStudio.PoseMoment(_posingCtl.Subject.Value) : s.Moment;

    private void MmdTogglePlay()
    {
        var s = _posingCtl.State;
        if (s.Mmd is not { Animated: true }) return;
        if (s.Playing) { s.Moment = PoseFrames.Snap(MmdMoment(s), s.Mmd.Frames); s.Playing = false; }
        else s.Playing = true;
        _motionStudio.PoseSetMoment(_posingCtl.Subject.Value, s.Moment);
        if (s.Playing) _motionStudio.PoseSetPlaying(_posingCtl.Subject.Value, true);
    }

    private void MmdRestart()
    {
        var s = _posingCtl.State;
        if (s.Mmd is not { Animated: true }) return;
        s.Moment = 0f;
        s.Playing = true;
        _motionStudio.PoseSetMoment(_posingCtl.Subject.Value, 0f);
        _motionStudio.PoseSetPlaying(_posingCtl.Subject.Value, true);
    }

    private void MmdSetMoment(float v)
    {
        var s = _posingCtl.State;
        if (s.Mmd is not { Animated: true } f) return;
        s.Moment = PoseFrames.Snap(Math.Clamp(v, 0f, 1f), f.Frames);
        s.Playing = false;
        _motionStudio.PoseSetMoment(_posingCtl.Subject.Value, s.Moment);
    }

    // ── the folder ────────────────────────────────────────────────────────────────────────────────────────────────
    private List<PoseFile> _mmdFiles = new();
    private readonly Dictionary<string, (DateTime Mtime, long Size, int Frames)> _mmdPeekCache = new(StringComparer.OrdinalIgnoreCase);
    private int _mmdScanGen;
    private bool _mmdScanning;

    /// <summary>Re-list the folder on a worker (new / changed files peeked, the rest from the cache). Cold: on opening the
    /// list, switching to MMD files and Refresh.</summary>
    private void MmdRescan()
    {
        int gen = ++_mmdScanGen;
        _mmdScanning = true;
        var cache = new Dictionary<string, (DateTime Mtime, long Size, int Frames)>(_mmdPeekCache, StringComparer.OrdinalIgnoreCase);
        var dir = PoseDir;
        var moved = _data.Moved;
        var fw = _services.Framework;
        var warn = _services.Log.Warning;
        Task.Run(() =>
        {
            List<PoseFile> files;
            try
            {
                moved.Wait();   // the one-time folder move (worker; never faults, done long before a panel opens)
                Directory.CreateDirectory(dir);
                files = PoseFiles.List(dir);
                foreach (var f in files)
                    f.Frames = cache.TryGetValue(f.Path, out var c) && c.Mtime == f.Mtime && c.Size == f.Size
                        ? c.Frames : PoseFiles.PeekFrames(f.Path, f.Kind);
            }
            catch (Exception ex) { files = new List<PoseFile>(); warn($"[PhotoStudio] pose files: {ex.Message}"); }
            fw.Post(() => MmdScanDone(gen, files));
        });
    }

    private void MmdScanDone(int gen, List<PoseFile> files)
    {
        if (gen != _mmdScanGen) return;
        _mmdScanning = false;
        _mmdFiles = files;
        foreach (var f in files) _mmdPeekCache[f.Path] = (f.Mtime, f.Size, f.Frames);
        _mmdViewDirty = true;
        _panelWin.MarkDirty();
    }

    // ── auto refresh (user-approved "auto", 2026-12-02; the Refresh pill stays as the manual trigger) ────────────────
    // While the POSE section shows the MMD files list in the world, FolderPoller (FolderWatch.cs) walks the poses tree every
    // 2 s on a worker and hands back a "changed" flag; a change runs the same worker rescan as Refresh (peek only new /
    // changed files) — never while one is still running. Folders aren't tracked (an empty sub-folder shows nothing).
    // Main-thread cost: a few field checks per frame.
    private FolderPoller? _mmdWatch;

    private void TickMmdWatch()
    {
        bool shown = _panelWin.IsShown && _settings.Section == StudioSections.Pose && _mmdSettings is { MmdSource: true }
                     && _poseListOpen && PoseEnabled() && InWorld();
        if (_mmdWatch == null)
        {
            if (!shown) return;   // built on the first show
            _mmdWatch = new FolderPoller(new FolderWatch(PoseDir, PoseFiles.IsPoseFile, dirs: false),
                a => Task.Run(a), _services.Framework.Post);
        }
        _mmdWatch.Tick(shown, _services.Framework.TimeNow);
        if (!_mmdWatch.Pending || _mmdScanning || !_mmdWatch.Take(out var d)) return;
        _services.Log.Info($"[PoseScan] folder changed: +{d.Added} new, -{d.Removed} removed, ~{d.Changed} changed → refresh");
        MmdRescan();
    }

    private void OpenPoseFolder()
    {
        var dir = PoseDir;
        Task.Run(() =>
        {
            try { Directory.CreateDirectory(dir); } catch { }
            FolderOpener.Open(dir);
        });
    }
}
