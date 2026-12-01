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
// MUSIC: row 1 = 100 px "Camera" chip + pill dropdown of the camera files; row 2 = Offset slider (±2 s, 0.01 s) + 64 px
// Neutral "Tune…" pill (Camera tune child window, addendum CAMERA TUNE 2026-11-19) + 84 px "Hide HUD" chip.
// No camera files → chip + dropdown recessed ("No camera files · add a camera .vmd").
//
// Camera files = .vmd with camera keys and NO bone keys, found by the folder scan's header peek (VmdReader.PeekLastFrame
// cameraOnly: empty bone section → morph count → one seek → camera count). They are listed ONLY here: a cached one never
// enters the dancer list (MpRefresh), a freshly scanned one is moved out of it when its scan lands (MpCamFileFound).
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
    private const float MpCamHudW = 84f;
    // Row 2 (addendum CAMERA TUNE): Offset label · slider · value · "Tune…" pill · Hide HUD chip, fixed cells summing to
    // MpInnerW (432 = 52 + 148 + 52 + 64 + 84 + 4×8). "Tune…" bold 13 ≈ 38 px label + 24 (house pill = label + 24).
    private const float MpCamTuneW = 64f;
    private const float MpCamOffSliderW = MpInnerW - MpLabelW - MpValueW - MpCamTuneW - MpCamHudW - 4f * MpRowGap;   // 148
    private const string MpCamNoFiles = "No camera files · add a camera .vmd";

    private bool _mpCamWant;                       // the Camera chip (persisted)
    private int _mpCamHold = -1;                   // group serial the camera stays off for (after any exit)
    private List<MpFile> _mpCamFiles = new();
    private readonly List<string> _mpCamOptions = new();
    private string _mpCamPick = "";                // file name incl. .vmd (persisted); "" = none yet
    private int _mpCamIdx;
    private readonly MpText _mpCamOffText = new();

    private void InitMpCamUi()
    {
        _mpCamWant = _cfg.Get<bool>("motionstudio_camera_on", false);
        _mpCamHudHide = _cfg.Get<bool>("motionstudio_camera_hide_hud", false);
        _mpCamOffset = Math.Clamp(_cfg.Get<float>("motionstudio_camera_offset", 0f), -2f, 2f) * 30.0;
        _mpCamPick = _cfg.Get<string>("motionstudio_camera_file", "") ?? "";
        InitMpCamTune();          // per-file Height / Distance / Zoom (MotionStudio.CameraTune.cs), before any track load
        InitMpCamTuneWindow();    // its child window (MotionStudio.CameraTuneWindow.cs)
    }

    // Inside MpSaveMusicCfg, before its _cfg.Save().
    private void MpCamWriteCfg()
    {
        _cfg.Set<bool>("motionstudio_camera_on", _mpCamWant);
        _cfg.Set<bool>("motionstudio_camera_hide_hud", _mpCamHudHide);
        _cfg.Set<float>("motionstudio_camera_offset", (float)Math.Round(_mpCamOffset / 30.0, 2));
        _cfg.Set<string>("motionstudio_camera_file", _mpCamPick);
        MpCamTuneWriteCfg();
    }

    private string MpCamSuffix => _mpCamOn ? " · camera" : "";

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

    // ── camera file list (window open / scan results) ─────────────────────────────────────────────────────────────
    private void MpCamSetFiles(List<MpFile> cams)
    {
        cams.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        _mpCamFiles = cams;
        MpCamResolve();
    }

    // MAIN THREAD (scan result): a just-scanned file is a camera file → out of the dancer list, into CAMERA.
    private void MpCamFileFound(string path, DateTime mtime, int camLast)
    {
        MpFile? f = null;
        foreach (var x in _mpFiles)
            if (x.Mtime == mtime && x.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) { f = x; break; }
        if (f == null) return;   // re-listed since
        if (_mpState == MpState.Loading && MpAssigned(f)) MpCancel();   // its conversion would only fail
        _mpFiles.Remove(f);
        f.CamLast = camLast;
        MpSetLast(f, MpCameraFile);
        _mpCamFiles.Add(f);
        _mpCamFiles.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        MpRemapMotions();          // a dancer that had picked it → Stand still; the others keep their file by path
        MpRebuildMotionOptions();
        MpCamResolve();
        MpStatusDirty();
    }

    // Options + the remembered pick → index. No pick yet (or it's gone) and nothing loaded → the first file is loaded.
    private void MpCamResolve()
    {
        _mpCamOptions.Clear();
        foreach (var f in _mpCamFiles) _mpCamOptions.Add(f.Name);
        _mpCamIdx = MpCamIndexOf(_mpCamPick);
        if (_mpCamFiles.Count == 0) { _mpCamIdx = 0; return; }
        if (_mpCamIdx < 0)
        {
            _mpCamIdx = 0;
            if (_mpCamTrack != null) return;   // a probe `mpcam load` of a file outside the list keeps running
        }
        var pick = _mpCamFiles[_mpCamIdx];
        if (_mpCamTrack == null || !_mpCamFile.Equals(Path.GetFileName(pick.Path), StringComparison.OrdinalIgnoreCase))
        {
            var err = MpCamLoadTrack(pick.Path);
            if (err.Length > 0) _services.Log.Warning($"[MpCam] {pick.Name}: {err}");
        }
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
        MpCamFpsRefresh();
        MpCamTuneLoad();   // that file's Height / Distance / Zoom (MotionStudio.CameraTune.cs)
        _mpCamPick = _mpCamFile;
        int i = MpCamIndexOf(_mpCamPick);
        if (i >= 0) _mpCamIdx = i;
        MsInfo($"[MpCam] camera {_mpCamFile} ({track.Count} keys, 0..{track.LastFrame} at {_mpCamFps} fps, {track.Cuts} cuts, {track.Blended} blended){(_mpCamOn ? " — swapped live" : "")}");
        return "";
    }

    // Cold: a track load / a 60 FPS chip change. The engine reads _mpCamFps every frame (no lookup on the hot path).
    private void MpCamFpsRefresh() =>
        _mpCamFps = _mpCamFile.Length > 0 ? MpFpsOf(Path.GetFileNameWithoutExtension(_mpCamFile)) : 30;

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

    private float MpCamOffsetGet() => Math.Clamp(((float)(_mpCamOffset / 30.0) + 2f) / 4f, 0f, 1f);

    private void MpCamOffsetSet(float v)
    {
        float sec = MathF.Round((Math.Clamp(v, 0f, 1f) * 4f - 2f) * 100f) / 100f;
        _mpCamOffset = sec * 30.0;   // 30 fps frames = seconds × 30 (MpCamFrameAt adds offset/30 s to the shared time)
        MpMusicCfgDirty();
    }

    private string MpCamOffsetText()
    {
        int k = (int)Math.Round(_mpCamOffset / 30.0 * 100.0);
        if (_mpCamOffText.Key != k)
        {
            _mpCamOffText.Key = k;
            _mpCamOffText.Text = (k > 0 ? "+" : k < 0 ? "-" : "") +
                                 (Math.Abs(k) / 100f).ToString("0.00", CultureInfo.InvariantCulture) + " s";
        }
        return _mpCamOffText.Text;
    }

    // ── CAMERA panel ──────────────────────────────────────────────────────────────────────────────────────────────
    private HudElement MpCameraPanel() => SectionPanel(() => "Camera", () => "only you see it · mouse locked while on",
        new RowElement(new HudElement[]
        {
            new ConditionalElement(() => _mpCamFiles.Count > 0,
                TabChip("Camera", MpMusicChipW, () => _mpCamWant, MpCamToggle),
                MpRecessedChip("Camera", MpMusicChipW)),
            new CellElement(new ConditionalElement(() => _mpCamFiles.Count > 0,
                new DropdownElement(() => _mpCamIdx, () => _mpCamOptions, MpCamPickIdx, Width: MpMusicDropW)
                    { Style = DropdownStyle.Pill, CornerRadius = RoundRadius(MpStageRowH), MaxVisibleRows = 6 },
                RecessedButton(() => MpCamNoFiles, PanelColor, MpMusicDropW - MpPillInset)), Width: MpMusicDropW),
        }, Gap: MpRowGap),
        // MpSliderRow's three cells (shorter slider) + Neutral "Tune…" (opens Camera tune, .CameraTuneWindow.cs) + Hide HUD.
        new RowElement(new HudElement[]
        {
            new CellElement(new TextElement(() => "Offset", Color: () => MutedColor(), NoWrap: true), Width: MpLabelW),
            new CellElement(new SliderElement(MpCamOffsetGet, MpCamOffsetSet, 0f, 1f) { SquareHandle = true, HandleSize = 14f },
                Width: MpCamOffSliderW),
            new CellElement(new TextElement(MpCamOffsetText, Color: () => TextColor(), Width: MpValueW, Align: TextAlign.Right,
                NoWrap: true), Width: MpValueW),
            MpPillCell(NeutralButton(() => "Tune…", OpenCameraTune, MpCamTuneW - MpPillInset), MpCamTuneW),
            TabChip("Hide HUD", MpCamHudW, () => _mpCamHudHide, MpCamToggleHud),
        }, Gap: MpRowGap));

    // Recessed (disabled) twin of a TabChip: same cell / strut / radius, sunken fill + faint label, no click (house rule
    // 22: disabled = recessed; RecessedLabel / RecessShade from Plugin.Style.cs).
    private HudElement MpRecessedChip(string label, float width) => new CellElement(
        new BubbleElement(new RowElement(new HudElement[]
            {
                new SpacerElement(0f, ChipStrutHeight),
                new TextElement(() => label, Color: () => RecessedLabel(PanelColor()), Align: TextAlign.Center, NoWrap: true)
                    { CenterCaps = true },
            }, Gap: 0.01f, Justify: RowJustify.Center))
        { FillColorFn = () => RecessShade, PaddingX = 4f, PaddingY = 1f, MaxWidth = width, CornerRadius = RoundRadius(ChipStrutHeight + 2f) },
        Width: width);
}
