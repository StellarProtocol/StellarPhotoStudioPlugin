using System;
using System.Globalization;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// "Motion Studio" window (photostudio.motionstudio) — ported 1:1 from the Experiment plugin's Motion Player (multi-dancer
// STAGE, user-approved 2026-11-18; _scratch\prototypes\motion-player-APPROVED.md). "You" + up to 20 local photo copies
// each dance their own MMD .vmd motion on ONE shared clock, with one shared Part, Loop, Freeze / Frame / Resume, and one
// song on your speakers. Everything is local-only (client-side ECS calls, no RPC). Engine: Engine\MotionStudio.Engine*.cs
// (ECS-Animation-Rukhanka.md). Opened from its own launcher tile (MotionStudio.Host.cs).
//
//   ToolHeader   accent tile + dancing-figure art, live status (Ready / Loading X of Y / Playing / Frozen / error)
//   STAGE        MotionStudio.StagePanel.cs (dancers + copies: .Stage.cs, layers: .Layers.cs, listing: .List.cs + .Scan.cs)
//   SONGS        song folders + song.json: .Songs.cs, .SongStore.cs; Use this song / Save setup: .SongUse.cs (pure: Songs\)
//   PART / PLAY  MotionStudio.Panels.cs      MUSIC  MotionStudio.Music.cs (engine MotionMusicPlayer.cs)
//   CAMERA       MotionStudio.CameraPanel.cs (MMD camera VMD; engine MotionStudio.Camera*.cs)
// Game side: conversion queue + clip cache .Load.cs · group / shared clock .Play.cs · per-tick drive .CopyDrive.cs ·
// layer / release / readiness .Anim.cs · VMD face (Face chip) .Face.cs + .FaceBind.cs · Body chip .Body.cs ·
// "move copy here" pin .Move.cs · Clone player (absent player → copy): window .CloneWindow.cs + .CloneRows.cs, add job
// .Clone.cs, visibility + weapon hide .CloneShow.cs, Lua search / look .GhostLua.cs, ghost models .Ghost.cs.
// Add monster (a monster body → copy): window .MonsterWindow.cs + .MonsterRows.cs, list + tags .MonsterList.cs, add job
// .Monster.cs + .MonsterRig.cs.
// "Motion fixes" (T-pose motions): window .FixesWindow.cs + help popover .FixesTip.cs, state + re-conversion .Fixes.cs.
// START row (count-in, Hide window, unbound hotkeys, countdown badge): .Start.cs.
//
// Performance (Plugin-Performance-Rules.md): one 10 Hz tick that returns after a few field checks unless the window is
// shown, a group loads / plays, or a copy is still loading; the status string is rebuilt only when what it shows changes
// (state, counts, tenth of a second); row/value Funcs read cached strings. Conversion runs on a worker (managed data
// only). The per-tick drive (N dancers × ~0.01 ms, 0 B) is subscribed only while playing. Prebuild = true: every value
// Func reads managed fields only.
internal sealed partial class MotionStudio
{
    private enum MpState { Idle, Loading, Playing, Frozen }

    private IWindowControl _mpWindow = null!;
    private IDisposable? _mpTick;
    private MpState _mpState;
    private string _mpErr = "";                        // non-empty = red status until the next action

    private string _mpStatus = $"Ready · 1 dancer · 0 copies of {MpMaxCopies}";
    private int _mpStatusTone;                         // 0 muted · 1 green · 2 red
    private long _mpStatusKey = -1;
    // Amber tail of the header while playing with MpManyDancers+ dancers (addendum 20 COPIES); "" otherwise. Its own
    // text element (not rich text in _mpStatus) so the status Ellipsize can never cut through a colour tag.
    private string _mpStatusWarn = "";
    private const string MpManyDancersNote = " · many dancers, FPS may drop";
    private static readonly ColorRgba MpWarnAmber = Rgb(0xffcc73);   // house amber (Caution wash colour)

    private static readonly string[] MpIconFiles = { "16", "18", "24", "32", "36", "48", "64" };
    private static readonly int[]    MpIconSizes = { 16, 18, 24, 32, 36, 48, 64 };   // keep in sync with Resources/motion

    private void InitMotionPlayer()
    {
        _ = MpYou;   // slot 0 exists from the start
        _mpWindow = RegisterWindow("photostudio.motionstudio", _loc.T("ms.title"), 28, BuildMotionPlayerRoot(), 476f,
                                   MpInWorld, prebuild: true);
        InitMpMusic();   // before the window is used: config + the (idle, threadless) music player
        InitMpCamUi();   // CAMERA section: chip, pick, offset, Hide HUD (config; MotionStudio.CameraPanel.cs)
        InitMpFace();    // Face chip (persisted)
        InitMpBody();    // Body chip (persisted; after Face — both off is refused)
        InitMpClone();   // Clone player child window (MotionStudio.CloneWindow.cs)
        InitMpMonster(); // Add monster child window + remembered body tags (.MonsterWindow.cs; list built on first open)
        InitMpFixes();         // Motion fixes: per-motion T-pose fix + angle (MotionStudio.Fixes.cs)
        InitMpFixesWindow();   // its child window + help popover (.FixesWindow.cs, .FixesTip.cs)
        InitMpStart();         // START row: count-in, Hide window, hotkeys, countdown badge (.Start.cs)
        _services.ClientState.Logout += OnMpLogout;
        _mpTick = _services.Framework.Every(TimeSpan.FromMilliseconds(100), MpTickFn);
    }

    private void DisposeMotionPlayer()
    {
        try { _services.ClientState.Logout -= OnMpLogout; } catch { }
        _mpTick?.Dispose(); _mpTick = null;
        DisposeMpStart();   // hotkeys + any running count-in
        CloseClonePlayer();
        DisposeMpMonster();   // list-build timer + the Add monster window
        CloseMotionFixes();
        CloseCameraTune();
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
        bool wasShown = _mpWindow.IsShown;
        _mpWindow.SetVisible(true);
        if (wasShown) _mpWindow.BringToFront();
    }

    // Logout (phase stays World through the transition, so the game objects are still alive here): stop, reset You,
    // recycle every copy, free the clips, close.
    private void OnMpLogout()
    {
        MpStartLogout();   // count-in dropped, badge hidden, nothing to bring back
        try { MpShutdown(); } catch (Exception ex) { _services.Log.Warning($"[MotionStudio] logout cleanup: {ex.Message}"); }
        _mpWindow.SetVisible(false);
        CloseClonePlayer();
        CloseAddMonster();
        CloseMotionFixes();
        CloseCameraTune();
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
        MpCountTick();       // count-in deadline → Play all at 0 (window may be hidden; MotionStudio.Start.cs)
        bool shown = _mpWindow.IsShown;
        if (_mpState == MpState.Idle && !shown && (_mpCopyCount == 0 || !MpAnyCopyLoading())) return;   // idle: a few checks
        if (_services.ClientState.Phase != GamePhase.World) return;
        try
        {
            if (_mpState == MpState.Loading) MpPumpLoad();   // next conversion (a Motion fixes re-conversion may have held it)
            MpPollReady();       // copies still loading (MotionStudio.Stage.cs)
            MpWatchPlayback();   // you walked / frozen re-pose (MotionStudio.Play.cs)
            MpDriveSync();       // backstop: per-tick drive on/off (MotionStudio.CopyDrive.cs)
            MpMusicSync();       // music follows the shared clock (MotionStudio.Music.cs)
            MpCamSync();         // MMD camera follows the Camera chip + the group (MotionStudio.CameraPanel.cs)
            if (shown) MpThemeCheck();
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] tick: {ex.Message}"); }
        if (shown) MpUpdateStatus();
    }

    // ── status ────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpStatusDirty() => _mpStatusKey = -1;

    private void MpUpdateStatus()
    {
        if (MpMoveStatus()) { _mpStatusWarn = ""; return; }   // "✓ Moved Copy N to your spot" ~3 s (MotionStudio.Move.cs)
        long key;
        int onStage = MpOnStage();
        if (_mpErr.Length > 0) key = 1L << 40;
        else if (MpCounting) key = (6L << 40) | (uint)MpCountLeft;
        else switch (_mpState)
        {
            case MpState.Loading: key = (2L << 40) | ((long)MpNeedsDone() << 8) | (uint)_mpNeeds.Count; break;
            case MpState.Playing: key = (3L << 40) | ((long)onStage << 32) | (uint)MathF.Round(MpSharedT() * 10f); break;
            case MpState.Frozen:  key = (4L << 40) | (uint)MathF.Round(_mpFrozenT * 10f); break;
            default:              key = (5L << 40) | ((long)MpStageUsed << 8) | (uint)_mpCopyCount; break;   // used: full note
        }
        if (key == _mpStatusKey) return;
        _mpStatusKey = key;
        _mpStatusWarn = _mpErr.Length == 0 && _mpState == MpState.Playing && onStage >= MpManyDancers ? MpManyDancersNote : "";
        if (_mpErr.Length > 0) { _mpStatus = _mpErr; _mpStatusTone = 2; return; }
        // Count-in with the window left up (Hide window off): "Starting in N…" in the Caution amber.
        if (MpCounting) { _mpStatus = MpStartingText[MpCountLeft]; _mpStatusTone = 3; return; }
        var inv = CultureInfo.InvariantCulture;
        switch (_mpState)
        {
            case MpState.Loading:
                int y = _mpNeeds.Count, x = Math.Min(MpNeedsDone() + 1, y);
                _mpStatus = $"Loading {x.ToString(inv)} of {y.ToString(inv)} {(y == 1 ? "motion" : "motions")}…";
                _mpStatusTone = 0; break;
            case MpState.Playing:
                _mpStatus = $"Playing · {onStage.ToString(inv)} {(onStage == 1 ? "dancer" : "dancers")} · " +
                            $"{MpTime(MpSharedT())} / {MpTime(MpPartLen)}{MpSongSuffix}{MpCamSuffix}{MpHideSuffix}";
                _mpStatusTone = 1; break;
            case MpState.Frozen:
                _mpStatus = $"Frozen at {MpTime(_mpFrozenT)} · move the slider to pick another pose{MpCamSuffix}{MpHideSuffix}";
                _mpStatusTone = 1; break;
            default:
                // At 20 (a Clone player add in flight holds a slot too): the same line as the Clone player window.
                if (MpStageUsed >= MpMaxCopies) { _mpStatus = MpcFullNote + MpHideSuffix; _mpStatusTone = 0; break; }
                int n = 1 + _mpCopyCount;
                _mpStatus = $"Ready · {n.ToString(inv)} {(n == 1 ? "dancer" : "dancers")} · " +
                            $"{_mpCopyCount.ToString(inv)} {(_mpCopyCount == 1 ? "copy" : "copies")} of {MpMaxCopies.ToString(inv)}{MpHideSuffix}";
                _mpStatusTone = 0; break;
        }
    }

    private ColorRgba MpStatusColor() => _mpStatusTone switch
    {
        1 => StatusOn, 2 => ErrorText, 3 => EnsureContrast(MpWarnAmber, Menu.MenuBackground, PillMinContrast), _ => MutedColor(),
    };

    // ── header art: one pre-drawn glyph per pixel size (tools/icons/gen-motion-icon.py) ──────────────────────────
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

    // ── layout ────────────────────────────────────────────────────────────────────────────────────────────────────
    // Fixed height in every state: the STAGE keeps You + a 6-row scrolling copy list, the PLAY Stop slot swaps for Cancel
    // at the same width, the MUSIC row swaps its dropdown for a recessed "None" pill of the same size.
    // Header status = [weighted cell: the status, ellipsized] + [natural-width amber tail, 0 wide when empty].
    private HudElement BuildMotionPlayerRoot() => new ColumnElement(new HudElement[]
    {
        ToolHeader(AccentIconBox(MpIconPng, ToolIconSize, ToolGlyphSize), () => _loc.T("ms.title"),
            new RowElement(new HudElement[]
            {
                new CellElement(new TextElement(() => _mpStatus, Color: () => MpStatusColor(), NoWrap: true) { Ellipsize = true },
                    Weight: 1f),
                new TextElement(() => _mpStatusWarn, Color: () => EnsureContrast(MpWarnAmber, Menu.MenuBackground, PillMinContrast),
                    NoWrap: true),
            }, Gap: 0.01f)),
        MpStagePanel(),   // MotionStudio.StagePanel.cs
        MpPartPanel(),    // MotionStudio.Panels.cs
        MpMusicPanel(),   // MotionStudio.Music.cs
        MpCameraPanel(),  // MotionStudio.CameraPanel.cs
        MpPlayPanel(),    // MotionStudio.Panels.cs
    }, Gap: 8f);
}
