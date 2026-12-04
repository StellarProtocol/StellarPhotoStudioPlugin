using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Motion Studio" window (photostudio.motionstudio) — the redesigned two-column window (REDESIGN APPROVED 2026-12-01,
// _scratch\prototypes\motion-player-friendly.html + motion-player-APPROVED.md "MOTION STUDIO"). "You" + up to 20 local photo
// copies each dance their own MMD .vmd file (+ up to 3 layer files) on ONE shared clock, with one Part, Loop, Freeze /
// Frame / Resume, one song on your speakers and an optional MMD camera. Everything is local-only (client-side ECS calls,
// no RPC). Engine: Engine\MotionStudio.Engine*.cs (ECS-Animation-Rukhanka.md). Opened from its own launcher tile
// (MotionStudio.Host.cs). Every user-facing string is an ms.* catalog key (MotionStudio.Text.cs).
//
//   900 px, fixed height (MotionStudio.Window.cs): ToolHeader with the live status · LEFT = SONG (.SongPanel.cs) + DANCERS
//   (.Dancers.cs, card lines .DancerLines.cs) · RIGHT = PLAY (.PlayPanel.cs, frame row .FrameRow.cs, start row .Start.cs) +
//   MUSIC (.Music.cs) + CAMERA (.CameraPanel.cs, slider rows .StepRow.cs) + MORE (.MorePanel.cs) · footer line.
//   File pickers = framework ComboBoxElement (.Combos.cs). Songs: .Songs.cs, .SongStore.cs, .SongUse.cs (pure: Songs\).
// Game side: conversion queue + clip cache .Load.cs · group / shared clock .Play.cs · per-tick drive .CopyDrive.cs ·
// layer / release / readiness .Anim.cs · VMD face (Face chip) .Face.cs + .FaceBind.cs · Body chip .Body.cs ·
// "move copy here" pin .Move.cs · Clone player (absent player → copy, on the framework's ISummons): window
// .CloneWindow.cs + .CloneRows.cs, add + stage life .Summon.cs; our own non-copy models (monsters) .Ghost.cs + .ModelShow.cs.
// Add monster (a monster body → copy): window .MonsterWindow.cs + .MonsterRows.cs, list + tags .MonsterList.cs, add job
// .Monster.cs + .MonsterRig.cs. "Motion fixes" (per-file Kind / T-pose / 60 FPS): window .FixesWindow.cs + help popover
// .FixesTip.cs, state + re-conversion .Fixes.cs.
//
// Performance (Plugin-Performance-Rules.md): one 10 Hz tick that returns after a few field checks unless the window is
// shown, a group loads / plays, or a copy is still loading; the status string is rebuilt only when what it shows changes
// (state, counts, live-UI step — MotionStudio.LiveUi.cs, language); row/value Funcs read cached strings. Conversion runs on a worker (managed
// data only). The per-tick drive (N dancers × ~0.01 ms, 0 B) is subscribed only while playing. Prebuild = true: every
// value Func reads managed fields only.
internal sealed partial class MotionStudio
{
    private enum MpState { Idle, Loading, Playing, Frozen }

    private IWindowControl _mpWindow = null!;
    private IDisposable? _mpTick;
    private MpState _mpState;
    private string _mpErr = "";                        // non-empty = red status until the next action

    private string _mpStatus = "";
    private int _mpStatusTone;                         // 0 muted · 1 green · 2 red · 3 amber
    private bool _mpStatusCheck;                       // green "done" line: the check mark in front (no "✓" glyph)
    private long _mpStatusKey = -1;
    // Amber tail of the header while playing with MpManyDancers+ dancers (addendum 20 COPIES); "" otherwise. Its own
    // text element (not rich text in _mpStatus) so the status Ellipsize can never cut through a colour tag.
    private string _mpStatusWarn = "";
    private static readonly ColorRgba MpWarnAmber = Rgb(0xffcc73);   // house amber (Caution wash colour)

    private static readonly string[] MpIconFiles = { "16", "18", "24", "32", "36", "48", "64" };
    private static readonly int[]    MpIconSizes = { 16, 18, 24, 32, 36, 48, 64 };   // keep in sync with Resources/motion

    private void InitMotionPlayer()
    {
        _ = MpYou;   // slot 0 exists from the start
        InitMsText();    // language switch → cached composed strings rebuild (MotionStudio.Text.cs)
        _mpWindow = RegisterWindow("photostudio.motionstudio", _loc.T("ms.title"), 28, BuildMsRoot(), MsWinW,
                                   MpInWorld, prebuild: true);   // MotionStudio.Window.cs
        InitMpMusic();   // before the window is used: config + the (idle, threadless) music player
        InitMpCamUi();   // CAMERA section: chip, pick, Hide HUD (config; MotionStudio.CameraPanel.cs)
        InitMpFace();    // Face chip (persisted)
        InitMpBody();    // Body chip (persisted; after Face — both off is refused)
        InitMpClone();   // Clone player child window (MotionStudio.CloneWindow.cs)
        InitMpMonster(); // Add monster child window + remembered body tags (.MonsterWindow.cs; list built on first open)
        InitMpFixes();         // Motion fixes: per-motion T-pose fix + angle (MotionStudio.Fixes.cs)
        InitMpFixesWindow();   // its child window + help popover (.FixesWindow.cs, .FixesTip.cs)
        InitMpStart();         // START row: count-in, Hide window, hotkeys, countdown badge (.Start.cs)
        InitMpPlace();         // Place mode popover (.PlacePopover.cs; gizmo built on first use)
        InitMsLink();          // Maestro Link (Developer Mode only): room code + Start offset from config (.Link.cs; socket on Join)
        _services.ClientState.Logout += OnMpLogout;
        _mpTick = _services.Framework.Every(TimeSpan.FromMilliseconds(100), MpTickFn);
    }

    private void DisposeMotionPlayer()
    {
        try { _services.ClientState.Logout -= OnMpLogout; } catch { }
        _mpTick?.Dispose(); _mpTick = null;
        MsWatchDispose();   // a walk still in flight reports into nothing
        DisposeMsLink();    // Link socket closed (non-blocking), pending start dropped, Developer Mode unsubscribed (.Link.cs)
        DisposeMpStart();   // hotkeys + any running count-in
        CloseClonePlayer();
        MpcDetachSearch();   // a search still out answers into nothing (.CloneWindow.cs)
        DisposeMpMonster();   // list-build timer + the Add monster window
        CloseMotionFixes();
        MpPlaceDispose();   // Place mode off, gizmo overlay destroyed (.PlaceInput.cs)
        DisposeMsText();
        // POSE panel pose files off first (you / the copies handed back while they exist; their clips leak with the rest).
        try { PsShutdown("dispose", free: false); } catch { }
        // Stop (You reset), recycle every stage copy, drop the clips (the engine's dispose right after leaks them on purpose).
        try { MpShutdown(); } catch { }
        DisposeMpMusic();   // flush unsaved music settings, close the audio device, end its thread
        try { MsFlushSongs(); } catch { }   // pending song.json writes, synchronously
    }

    private bool MpInWorld() =>
        _services.ClientState.Phase == GamePhase.World && (_services.ClientState.UiState & GameUIState.Loading) == 0;

    // Launcher tile / show hotkey: fresh folder listing, then show. A window opening from hidden remounts on top by
    // itself; one already open behind another window is fronted (CLAUDE.md Rule 5 exception: re-open of a visible window).
    private void OpenMotionPlayer()
    {
        _mpHidByPlay = false;   // shown by hand (tile / show hotkey): a later Stop has nothing to bring back
        MpRefresh();
        MpUpdateStatus();   // IsShown stays false for a tick after the first SetVisible, so the tick wouldn't yet
        MsRateCheck();      // "may look choppy" line (MotionStudio.RateWarn.cs)
        bool wasShown = _mpWindow.IsShown;
        _mpWindow.SetVisible(true);
        if (wasShown) _mpWindow.BringToFront();
    }

    // Logout (phase stays World through the transition, so the game objects are still alive here): stop, reset You,
    // recycle every copy, free the clips, close.
    private void OnMpLogout()
    {
        MpLkLogout();      // Link socket closed now (the 10 Hz tick is the only other thing that would; .Link.cs)
        MpStartLogout();   // count-in dropped, badge hidden, nothing to bring back
        MpPlaceExit("logout");
        try { PsShutdown("logout", free: true); } catch (Exception ex) { _services.Log.Warning($"[MotionStudio] logout pose cleanup: {ex.Message}"); }
        try { MpShutdown(); } catch (Exception ex) { _services.Log.Warning($"[MotionStudio] logout cleanup: {ex.Message}"); }
        _mpWindow.SetVisible(false);
        MsWatchStop();
        CloseClonePlayer();
        CloseAddMonster();
        CloseMotionFixes();
        MpfCloseTip();
    }

    // ── tick (10 Hz) ──────────────────────────────────────────────────────────────────────────────────────────────
    private void MpTickFn()
    {
        MpMusicSaveTick();   // debounced settings save (a slider drag can end right before the window closes)
        MsSongSaveTick();    // debounced song.json writes (offsets / camera tune / file fixes — MotionStudio.SongStore.cs)
        MpfTick();           // Motion fixes: angle debounce + re-conversion queue (returns at once when idle + hidden)
        MpCamTick();         // MMD camera: deferred brain-blend restore after the camera turns off (MotionStudio.Camera.cs)
        MpHideTick();        // HIDE ME re-assert (holds with the window closed; MotionStudio.HideMe.cs)
        MpCullTick();        // dancer culling levers while the MMD camera drives (restore on Stop; MotionStudio.Cull.cs)
        MpLkTick();          // Maestro Link: inbox, clock, status, song over / drift (window may be hidden; .Link.cs)
        MpCountTick();       // count-in deadline → Play all at 0 (window may be hidden; MotionStudio.Start.cs)
        if (_psAny && _services.ClientState.Phase == GamePhase.World)   // POSE panel pose files (MotionStudio.Pose.cs)
        {
            try { PsTick(); } catch (Exception ex) { _services.Log.Warning($"[MotionStudio] pose tick: {ex.Message}"); }
        }
        bool shown = _mpWindow.IsShown;
        MsWatchTick(shown);  // motions folder auto refresh while shown (walk every 2 s off-thread; MotionStudio.FolderWatch.cs)
        if (_mpState == MpState.Idle && !shown && (_mpCopyCount == 0 || !MpAnyCopyLoading())) return;   // idle: a few checks
        if (_services.ClientState.Phase != GamePhase.World) return;
        try
        {
            if (_mpState == MpState.Loading) MpPumpLoad();   // next conversion (a Motion fixes re-conversion may have held it)
            MsSwapPump();        // a file swapped while playing, once the converter is free (one counter check when none)
            MsSeekTick();        // timeline dropped while playing → everyone jumps there (MotionStudio.Seek.cs)
            MpPollReady();       // copies still loading (MotionStudio.Stage.cs)
            MpWatchPlayback();   // you walked / frozen re-pose (MotionStudio.Play.cs)
            MpDriveSync();       // backstop: per-tick drive on/off (MotionStudio.CopyDrive.cs)
            BsPausedTick();      // paused: blob shadows stay under the held hips (MotionStudio.BlobShadow.cs)
            MpMusicSync();       // music follows the shared clock (MotionStudio.Music.cs)
            MpCamSync();         // MMD camera follows the Camera chip + the group (MotionStudio.CameraPanel.cs)
            if (shown) { MpThemeCheck(); MsRateTick(); MsUiPerfTick(); }   // rate line: ≤ 1 Hz (.RateWarn.cs); [MsUiPerf] (.LiveUi.cs)
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] tick: {ex.Message}"); }
        if (shown) MpUpdateStatus();
    }

    // ── status ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpStatusDirty() { _mpStatusKey = -1; _mlStatusKey = long.MinValue; }

    private void MpUpdateStatus()
    {
        if (MsFlashStatus()) { _mpStatusWarn = ""; return; }   // "Loaded / Saved / Moved …" green ~3 s (MotionStudio.Window.cs)
        // Maestro Link lines (Developer Mode, .LinkUi.cs) rank under the error / count-in lines; a local dance keeps its line.
        // _msStatusStep is taken so MsLiveStatus doesn't re-ask on every UI poll while the link owns the header.
        if (_mpErr.Length == 0 && !MpCounting && MpLkStatus())
        { _mpStatusKey = -1; _mpStatusWarn = ""; _mpStatusCheck = false; _msStatusStep = MsLiveStep(); return; }
        long key;
        int onStage = MpOnStage();
        if (_mpErr.Length > 0) key = 1L << 40;
        else if (MpCounting) key = (6L << 40) | (uint)MpCountLeft;
        else switch (_mpState)
        {
            case MpState.Loading: key = (2L << 40) | ((long)MpNeedsDone() << 8) | (uint)_mpNeeds.Count; break;
            // The live step (MotionStudio.LiveUi.cs), not the raw clock: the header changes in the same apply as the
            // PLAY time label, at MsLiveHz.
            case MpState.Playing: key = (3L << 40) | ((long)onStage << 32) | (uint)(_msStatusStep = MsLiveStep()); break;
            case MpState.Frozen:  key = (4L << 40) | (uint)MathF.Round(_mpFrozenT * 10f); break;
            default:              key = (5L << 40) | ((long)MpStageUsed << 8) | (uint)_mpCopyCount; break;   // used: full note
        }
        key ^= (long)(_msLangGen & 0x7f) << 48;   // a language switch rebuilds the line
        if (key == _mpStatusKey) return;
        _mpStatusKey = key;
        _mpStatusCheck = false;
        if (_mpState == MpState.Playing) MsUiCount(ref _msUiStatus);
        _mpStatusWarn = _mpErr.Length == 0 && _mpState == MpState.Playing && onStage >= MpManyDancers
            ? " · " + L("ms.st.many") : "";
        if (_mpErr.Length > 0) { _mpStatus = _mpErr; _mpStatusTone = 2; return; }
        // Count-in with the window left up (Hide window off): "Starting in N…" in the Caution amber.
        if (MpCounting) { _mpStatus = LF("ms.st.starting", Inv(MpCountLeft)); _mpStatusTone = 3; return; }
        string song = MsStatusSong();
        switch (_mpState)
        {
            case MpState.Loading:
                int y = _mpNeeds.Count, x = Math.Min(MpNeedsDone() + 1, y);
                _mpStatus = LF("ms.st.loading", Inv(x), Inv(y));
                _mpStatusTone = 0; break;
            case MpState.Playing:
                string t = MsNowText(), len = MsLenText();   // the PLAY row's cached strings: same values, no re-format
                _mpStatus = (song.Length > 0 ? LF("ms.st.playing", song, t, len) : LF("ms.st.playingNoSong", t, len))
                            + MpCamSuffix + MpHideSuffix;
                _mpStatusTone = 1; break;
            case MpState.Frozen:
                _mpStatus = LF("ms.st.paused", MpTime(_mpFrozenT)) + MpCamSuffix + MpHideSuffix;
                _mpStatusTone = 1; break;
            default:
                // At 20 (a Clone player add in flight holds a slot too): the same line as the Clone player window.
                if (MpStageUsed >= MpMaxCopies) { _mpStatus = MpcFullNote + MpHideSuffix; _mpStatusTone = 0; break; }
                _mpStatus = L("ms.st.ready") + (song.Length > 0 ? " · " + song : "") + " · " + MsDancers(1 + _mpCopyCount)
                            + MpCamSuffix + (_mpMusicOn && MpHasMusic ? " · " + L("ms.st.music") : "") + MpHideSuffix;
                _mpStatusTone = 0; break;
        }
    }

    // The selected song's name for the header ("" = no song; Loose files localized).
    private string MsStatusSong() => _msSong == null ? "" : _msSong.IsLoose ? L("ms.song.loose") : _msSong.Name;

    private ColorRgba MpStatusColor() => _mpStatusTone switch
    {
        1 => StatusOn, 2 => ErrorText, 3 => EnsureContrast(MpWarnAmber, Menu.MenuBackground, PillMinContrast), _ => MutedColor(),
    };

    // ── header art: one pre-drawn glyph per pixel size (tools/icons/gen-motionstudio-v2.py, concept C) ──────
    // ToolGlyphSize canvas units × the live canvas→screen scale picks the exact bitmap (±0.05 px), else the smallest
    // larger one. Cached until the scale changes, so the polled Func hands back the SAME array (ImageElement.Live
    // compares by reference).
    private float _mpIconScale = -1f;
    private byte[]? _mpIconPicked;

    private byte[]? MpIconPng()
    {
        var fw = _services.Framework;
        float scale = fw.CanvasWidth > 1 && fw.ScreenWidth > 0 ? (float)fw.ScreenWidth / fw.CanvasWidth : 1f;
        if (scale == _mpIconScale && _mpIconPicked != null) return _mpIconPicked;
        _mpIconScale = scale;
        float want = ToolGlyphSize * scale;
        int pick = MpIconSizes.Length - 1;
        for (int i = 0; i < MpIconSizes.Length; i++) if (MpIconSizes[i] >= want - 0.05f) { pick = i; break; }
        return _mpIconPicked = CachedPng("motionplayer-" + MpIconFiles[pick] + ".png") ?? _mpIconPicked;
    }
}
