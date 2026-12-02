using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — CAMERA section (addendum "CAMERA section", motion-player-APPROVED.md, user-approved 2026-11-18): the
// window's UI over the MMD camera engine (MotionStudio.Camera*.cs, route brain — KB MMD-Camera.md). Layout copies
// MUSIC (redesign 2026-12-01 §1): row 1 = On chip + camera ComboBox + the camera base move button (12-02); then the fine-tune rows Offset (±10 s on the slider,
// typed ±600 s) / Height / Distance / Side / Zoom (MotionStudio.StepRow.cs — the old Camera tune child window is gone, its
// rows live here); last row = Hide HUD chip + muted "mouse is locked while on" + Reset (tune → 0 / 0 / 0 / 100 %).
// No camera files → chip + combo recessed ("No camera files · add a camera .vmd"), every fine-tune row recessed.
//
// Camera files = kind Camera (camera keys, no bone keys — the folder scan's content rule, Vmd/VmdPeek.cs — or a song.json
// Kind override). They are listed ONLY here: a cached one never
// enters the dancer list; a freshly scanned one moves when its scan lands (MpRelist, MotionStudio.List.cs).
//
// ONE state shared with the `mpcam` probe, so the two can't fight: chip = _mpCamWant (`mpcam on` / `off` set it too),
// pick = _mpCamFile / _mpCamTrack (`mpcam load` picks too), Offset = _mpCamOffset in 30 fps FRAMES (= seconds × 30, a
// time unit whatever the camera file's rate; `mpcam offset`), Hide HUD = _mpCamHudHide (`mpcam hud`). The camera file's
// own rate (_mpCamFps: 30, or 60 when its Motion fixes "60 FPS" chip is on — MotionStudio.Fps.cs) maps the shared
// seconds to its frames (MpCamFrameAt). Engagement is state-following (MpCamSync, 10 Hz + right after Play
// all / a chip or file change): chip on + a track + a group on stage → enter; chip off → exit at once. Any exit (Stop,
// loading, logout, dispose, error, chip off) holds the camera off for THAT group (_mpCamHold = group serial), so an error
// never re-enters every tick; the next Play all, a chip-on or a file pick lifts the hold. A file pick while on swaps the
// track live (MpCamFrame reads _mpCamTrack every frame). With the chip off nothing camera-related runs.
// Saved with the music settings (one debounced save, MpSaveMusicCfg → MpCamWriteCfg).
internal sealed partial class MotionStudio
{
    private const float MpCamHudW = 96f, MsCamResetW = 80f;

    private bool _mpCamWant;                       // the Camera chip (persisted)
    private int _mpCamHold = -1;                   // group serial the camera stays off for (after any exit)
    private List<MpFile> _mpCamFiles = new();
    private readonly List<string> _mpCamOptions = new();
    private string _mpCamPick = "";                // file name incl. .vmd (persisted); "" = none yet
    private string _mpCamPath = "";                // full path of the loaded camera file (song folders may share names)
    private int _mpCamIdx;
    private readonly MpText _mpCamOffText = new();

    private void InitMpCamUi()
    {
        _mpCamWant = _cfg.Get<bool>("motionstudio_camera_on", false);
        _mpCamHudHide = _cfg.Get<bool>("motionstudio_camera_hide_hud", false);
        _mpCamPick = _cfg.Get<string>("motionstudio_camera_file", "") ?? "";
    }

    // Inside MpSaveMusicCfg, before its _cfg.Save().
    private void MpCamWriteCfg()
    {
        _cfg.Set<bool>("motionstudio_camera_on", _mpCamWant);
        _cfg.Set<bool>("motionstudio_camera_hide_hud", _mpCamHudHide);
        _cfg.Set<string>("motionstudio_camera_file", _mpCamPick);
    }

    private string MpCamSuffix => _mpCamOn ? " · " + L("ms.st.camera") : "";

    // ── engagement (10 Hz tick + after Play all / chip / pick) ────────────────────────────────────────────────────
    private void MpCamSync()
    {
        if (!_mpCamWant) { if (_mpCamOn) MpCamExit("camera chip off", final: false); return; }
        if (_mpCamOn || _mpCamTrack == null || !MpGroupActive || _mpCamHold == _mpGroupSerial || !MpInWorld()) return;
        if (!MpCamEnter(out var why))
        {
            _mpCamHold = _mpGroupSerial;   // no retry loop: the next Play all / chip / pick tries again
            _services.Log.Warning($"[MpCam] camera chip: not on: {why}");
        }
    }

    // ── camera file list (MpRelist: window open / scan results / a Kind change) ───────────────────────────────────
    // Camera files = every file whose kind (by content, Vmd/VmdPeek.cs, or the song.json override) is Camera, in song
    // order (MpRelist sorts the library song-major).
    private void MpCamSetFiles(List<MpFile> cams)
    {
        _mpCamFiles = cams;
        MpCamResolve();
    }

    // Options + the remembered pick → index (by path first, else by file name). No pick yet (or it's gone) and nothing
    // loaded → the first file is loaded.
    private void MpCamResolve()
    {
        _mpCamOptions.Clear();
        foreach (var f in _mpCamFiles) _mpCamOptions.Add(f.Name);
        _mpCamIdx = MpCamIndexOfPath(_mpCamPath);
        if (_mpCamIdx < 0) _mpCamIdx = MpCamIndexOf(_mpCamPick);
        if (_mpCamFiles.Count == 0) { _mpCamIdx = 0; return; }
        if (_mpCamIdx < 0)
        {
            _mpCamIdx = 0;
            if (_mpCamTrack != null) return;   // a probe `mpcam load` of a file outside the list keeps running
        }
        var pick = _mpCamFiles[_mpCamIdx];
        if (_mpCamTrack == null || !_mpCamPath.Equals(pick.Path, StringComparison.OrdinalIgnoreCase))
        {
            var err = MpCamLoadTrack(pick.Path);
            if (err.Length > 0) _services.Log.Warning($"[MpCam] {pick.Name}: {err}");
        }
    }

    private int MpCamIndexOfPath(string path)
    {
        if (path.Length == 0) return -1;
        for (int i = 0; i < _mpCamFiles.Count; i++)
            if (_mpCamFiles[i].Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    private int MpCamIndexOf(string fileName)
    {
        if (fileName.Length == 0) return -1;
        for (int i = 0; i < _mpCamFiles.Count; i++)
            if (Path.GetFileName(_mpCamFiles[i].Path).Equals(fileName, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    // Cold (a pick / `mpcam load`; a camera file is ~100–300 KB). Shared by the UI and the probe. A running camera swaps
    // to the new track live — no exit. "" = ok, else why not.
    private string MpCamLoadTrack(string path)
    {
        VmdCameraTrack? track;
        try { track = VmdCameraTrack.From(VmdReader.Read(File.ReadAllBytes(path)).Camera); }
        catch (Exception ex) { return "read failed: " + ex.Message; }
        if (track == null) return "has no camera keys";
        _mpCamTrack = track;
        _mpCamFile = Path.GetFileName(path);
        _mpCamPath = path;
        MpCamFpsRefresh();
        _mpCamPick = _mpCamFile;
        int i = MpCamIndexOf(_mpCamPick);
        if (i >= 0) _mpCamIdx = i;
        MsInfo($"[MpCam] camera {_mpCamFile} ({track.Count} keys, 0..{track.LastFrame} at {_mpCamFps} fps, {track.Cuts} cuts, {track.Blended} blended){(_mpCamOn ? " — swapped live" : "")}");
        return "";
    }

    // Cold: a track load / a 60 FPS chip change. The engine reads _mpCamFps every frame (no lookup on the hot path).
    private void MpCamFpsRefresh()
    {
        _mpCamFps = _mpCamFile.Length > 0 && MpFps60ByName(Path.GetFileNameWithoutExtension(_mpCamFile)) ? 60 : 30;
        foreach (var f in _mpCamFiles)
            if (f.Path.Equals(_mpCamPath, StringComparison.OrdinalIgnoreCase)) { _mpCamFps = MpFpsOf(f); break; }
    }

    // Camera frame at shared absolute time absSec (seconds; MpAbsSec, MotionStudio.Play.cs): + the Offset, at the
    // camera file's own rate. Allocation-free (per frame from MpCamDrive).
    private double MpCamFrameAt(double absSec) => (absSec + _mpCamOffset / 30.0) * _mpCamFps;

    // ── handlers ──────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpCamPickIdx(int i)
    {
        if (i < 0 || i >= _mpCamFiles.Count) return;
        var err = MpCamLoadTrack(_mpCamFiles[i].Path);
        if (err.Length > 0) { _services.Log.Warning($"[MpCam] {_mpCamFiles[i].Name}: {err}"); return; }
        _mpCamHold = -1;
        MpMusicCfgDirty();
        MpCamSync();
    }

    private void MpCamToggle()
    {
        if (_mpCamFiles.Count == 0) return;
        _mpCamWant = !_mpCamWant;
        _mpCamHold = -1;
        MpMusicCfgDirty();
        MpCamSync();
        MpStatusDirty();
    }

    private void MpCamToggleHud()
    {
        _mpCamHudHide = !_mpCamHudHide;
        if (_mpCamOn && _mpCamHudHide != _mpCamHudHidden) MpCamHud(hide: _mpCamHudHide);   // live, like `mpcam hud`
        MpMusicCfgDirty();
    }

    /// <summary>Camera Offset in seconds (slider ±10 s; typed up to ±600 s), 0.01 s steps, saved into the selected song's
    /// song.json (debounced). Live from the next camera frame.</summary>
    internal void MsSetCameraOffset(double sec)
    {
        double s = Math.Round(Math.Clamp(double.IsFinite(sec) ? sec : 0, -MsOffsetMax, MsOffsetMax) * 100.0) / 100.0;
        _mpCamOffset = s * 30.0;   // 30 fps frames = seconds × 30 (MpCamFrameAt adds offset/30 s to the shared time)
        MsSongCameraChanged();   // MotionStudio.SongStore.cs
    }

    internal double MsCameraOffset => _mpCamOffset / 30.0;

    private string MpCamOffsetText() => MsSigned(_mpCamOffText, _mpCamOffset / 30.0, " s");   // MotionStudio.StepRow.cs

    // ── CAMERA panel ──────────────────────────────────────────────────────────────────────────────────────────────
    private bool MsCamHasFile() => _mpCamTrack != null;

    private HudElement MpCameraPanel()
    {
        const double half = MsOffsetSliderMax;
        Func<bool> on = MsCamHasFile;
        const float rl = MsCamResetW - MpPillInset;
        return SectionPanel(() => L("ms.cam.cap"), () => L("ms.cam.hint"),
            new RowElement(new HudElement[]
            {
                new ConditionalElement(() => _mpCamFiles.Count > 0,
                    TabChip("ms.on", MsOnChipW, () => _mpCamWant, MpCamToggle), MpRecessedChip("ms.on", MsOnChipW)),
                // combo 34 px narrower (its Width stays the minimum / caption box) + the camera base move button
                // (Place mode, .CameraBase.cs) — the copy card's four-arrow button, 6 px gap as on the cards
                new CellElement(new RowElement(new HudElement[]
                {
                    new CellElement(new ConditionalElement(() => _mpCamFiles.Count > 0, MsCamPicker(MsPickW - MsCamMoveW),
                        MsEmptyPicker("ms.cam.noFiles", MsPickW - MsCamMoveW)), Weight: 1f),
                    MsCamMoveButton(),
                }, Gap: MsCardRowGap), Weight: 1f),
            }, Gap: MpRowGap),
            MsStepRow("ms.offset", () => MsCameraOffset, MsSetCameraOffset, MsLinU(half), MsLinV(half), 0.01,
                -MsOffsetMax, MsOffsetMax, MpCamOffsetText, on),
            MsStepRow("ms.cam.height", () => _mpCamPl.Up, v => MsSetCameraTune(v, _mpCamTuneD, _mpCamPl.Side, _mpCamTuneZ),
                MsLinU(MsCamHeightMax), MsLinV(MsCamHeightMax), 0.05, -MsCamHeightMax, MsCamHeightMax, MpCamTuneHLabel, on),
            MsStepRow("ms.cam.distance", () => _mpCamTuneD, v => MsSetCameraTune(_mpCamPl.Up, v, _mpCamPl.Side, _mpCamTuneZ),
                MsLinU(MsCamDistMax), MsLinV(MsCamDistMax), 0.05, -MsCamDistMax, MsCamDistMax, MpCamTuneDLabel, on),
            MsStepRow("ms.cam.side", () => _mpCamPl.Side, v => MsSetCameraTune(_mpCamPl.Up, _mpCamTuneD, v, _mpCamTuneZ),
                MsLinU(MsCamSideMax), MsLinV(MsCamSideMax), 0.05, -MsCamSideMax, MsCamSideMax, MpCamTuneSLabel, on),
            // Zoom is shown and typed in % (the box parses "90" as 90 %); the setter takes the factor.
            MsStepRow("ms.cam.zoom", () => _mpCamTuneZ * 100.0, v => MsSetCameraTune(_mpCamPl.Up, _mpCamTuneD, _mpCamPl.Side, v / 100.0),
                v => MsZoomU(v / 100.0), u => MsZoomV(u) * 100.0, 1.0, MsCamZoomMin * 100.0, MsCamZoomMax * 100.0,
                MpCamTuneZLabel, on),
            new RowElement(new HudElement[]
            {
                TabChip("ms.cam.hideHud", MpCamHudW, () => _mpCamHudHide, MpCamToggleHud),
                MsFill(new TextElement(() => L("ms.cam.mouse"), Color: () => MutedColor())),
                MpPillCell(PillOrRecessed(() => on() && !MpCamTuneDefault,
                    NeutralButton(() => L("ms.cam.reset"), MsResetCameraTune, rl), () => L("ms.cam.reset"), PanelColor, rl), MsCamResetW),
            }, Gap: MpRowGap));
    }

    // Recessed (disabled) twin of a TabChip: same cell / strut / radius, sunken fill + faint label, no click (house rule
    // 22: disabled = recessed; RecessedLabel / RecessShade from Plugin.Style.cs).
    private HudElement MpRecessedChip(string labelKey, float width) => new CellElement(
        new BubbleElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, ChipStrutHeight),
                new TextElement(() => L(labelKey), Color: () => RecessedLabel(PanelColor()), Align: TextAlign.Center, NoWrap: true)
                    { CenterCaps = true },
            }, Gap: 0.01f, Justify: RowJustify.Center))
        { FillColorFn = () => RecessShade, PaddingX = 4f, PaddingY = 1f, MaxWidth = width, CornerRadius = RoundRadius(ChipStrutHeight + 2f) },
        Width: width);
}
