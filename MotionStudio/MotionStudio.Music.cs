using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;

namespace Stellar.PhotoStudio;

// Motion Studio — MUSIC (stage redesign 2026-11-18, motion-player-APPROVED.md): ONE song for the whole group, a free
// pick from every .wav/.mp3 in the motions folder + "None" — no longer matched to motion names. The pick is remembered
// globally (config, by file name); a picked file that has gone from the folder reads as None. Plays on YOUR speakers in
// step with the shared clock (local only, never team voice). Engine: MotionMusicPlayer (winmm waveOut on its own thread,
// seek / pause / position).
//
// Sync is STATE-FOLLOWING: MpMusicSync (10 Hz tick + right after every Play all / Freeze / Resume / Stop) derives what the
// music should be doing from the group state and applies only the difference:
//   music time = part start + shared time + Offset (the shared clock — the sampler isn't readable)
//   Playing → play from there · Frozen → pause AT the frozen time (a scrub only repositions, silently) · Resume →
//   continue · Stop / everyone left → stop · Loop wrap (shared time jumps back) → re-seek to part start + offset ·
//   non-looping part ran out → pause on its end. Drift: ≤ 2 Hz, |music − clock| > 80 ms → re-seek.
// Perf: the tick does a few float compares when nothing changed; no allocation (strings cached on change); the folder
// listing runs only at open. Pick / Volume / Offset / Play music are saved ~0.5 s after the last change (sliders fire every
// drag frame — Plugin-Performance-Rules.md §5), flushed on dispose.
internal sealed partial class MotionStudio
{
    private const float MpMusicDrift = 0.08f, MpMusicDriftEvery = 0.5f, MpMusicSaveDelay = 0.5f;
    private const float MpMusicChipW = 100f, MpMusicDropW = MpInnerW - MpMusicChipW - MpRowGap;   // 324
    private const string MpMusicFileKey = "motionstudio_music_file";
    internal const double MsOffsetSliderMax = 10.0, MsOffsetMax = 600.0;   // music + camera Offset: slider ±10 s, typed ±600 s

    private MotionMusicPlayer? _mpMusic;
    private readonly List<string> _mpMusicOptions = new() { "None" };
    private readonly List<string> _mpMusicPaths = new() { "" };   // parallel to _mpMusicOptions
    private string _mpMusicFile = "";      // the pick (file name, "" = None) — persisted
    private string _mpMusicPickPath = "";  // the pick's full path this session ("" = by name only)
    private int    _mpMusicIdx;            // its index in _mpMusicOptions (0 = None / not in the folder)
    private string _mpMusicPath = "", _mpSongName = "";
    private bool  _mpMusicOn = true;
    private float _mpVolume = 0.7f, _mpOffset;
    private float _mpCfgSaveAt;
    private readonly MpText _mpVolText = new(), _mpOffText = new();

    // Last applied sync state.
    private MotionMusicPlayer.Mode _mpMusMode;
    private string _mpMusSrc = "";
    private int _mpMusGroup = -1, _mpMusReady;
    private double _mpMusPausedAt;
    private float _mpMusLastRel = -1f, _mpMusNextDrift, _mpMusOffApplied;

    private void InitMpMusic()
    {
        _mpMusicOn   = _cfg.Get<bool>("motionstudio_music_on", true);
        _mpVolume    = Math.Clamp(_cfg.Get<float>("motionstudio_music_volume", 0.7f), 0f, 1f);
        _mpMusicFile = _cfg.Get<string>(MpMusicFileKey, "") ?? "";
        var fw = _services.Framework; var log = _services.Log;
        _mpMusic = new MotionMusicPlayer(msg => fw.Post(() => log.Warning(msg))) { Volume = _mpVolume };
    }

    private void DisposeMpMusic()
    {
        if (_mpCfgSaveAt > 0f) MpSaveMusicCfg();
        try { _mpMusic?.Dispose(); } catch { }
        _mpMusic = null;
    }

    private void MpSaveMusicCfg()
    {
        _mpCfgSaveAt = 0f;
        _cfg.Set<bool>("motionstudio_music_on", _mpMusicOn);
        _cfg.Set<float>("motionstudio_music_volume", _mpVolume);
        _cfg.Set<string>(MpMusicFileKey, _mpMusicFile);
        MpCamWriteCfg();   // CAMERA section settings share this debounced save (MotionStudio.CameraPanel.cs)
        _cfg.Save();
    }

    // 10 Hz tick, before its idle early-out (a drag can end right before the window closes).
    private void MpMusicSaveTick() { if (_mpCfgSaveAt > 0f && MpNow >= _mpCfgSaveAt) MpSaveMusicCfg(); }
    private void MpMusicCfgDirty() => _mpCfgSaveAt = MpNow + MpMusicSaveDelay;

    // ── folder (window open) ──────────────────────────────────────────────────────────────────────────────────────
    // Music files of every song (song-major, file order) — from the library listing (MpRelist), no folder read here.
    private void MpMusicRefresh()
    {
        _mpMusicOptions.Clear(); _mpMusicPaths.Clear();
        _mpMusicOptions.Add("None"); _mpMusicPaths.Add("");
        foreach (var f in _msAll)
            if (f.IsMusic) { _mpMusicOptions.Add(Path.GetFileName(f.Path)); _mpMusicPaths.Add(f.Path); }
        MpMusicResolve();
    }

    // The remembered pick → index / path / song name: by path first (song folders may share file names), else by file
    // name (None when it isn't in the folder any more; the pick itself stays remembered, so it comes back once the file does).
    private void MpMusicResolve()
    {
        _mpMusicIdx = 0;
        if (_mpMusicPickPath.Length > 0)
            for (int i = 1; i < _mpMusicPaths.Count; i++)
                if (_mpMusicPaths[i].Equals(_mpMusicPickPath, StringComparison.OrdinalIgnoreCase)) { _mpMusicIdx = i; break; }
        if (_mpMusicIdx == 0 && _mpMusicFile.Length > 0)
            for (int i = 1; i < _mpMusicOptions.Count; i++)
                if (_mpMusicOptions[i].Equals(_mpMusicFile, StringComparison.OrdinalIgnoreCase)) { _mpMusicIdx = i; break; }
        _mpMusicPath = _mpMusicPaths[_mpMusicIdx];
        _mpSongName = _mpMusicIdx == 0 ? "" : Path.GetFileNameWithoutExtension(_mpMusicOptions[_mpMusicIdx]);
        MpStatusDirty();
    }

    private void MpMusicPick(int i)
    {
        if (i < 0 || i >= _mpMusicOptions.Count) return;
        _mpMusicFile = i == 0 ? "" : _mpMusicOptions[i];
        _mpMusicPickPath = _mpMusicPaths[i];
        MpMusicResolve();
        MpMusicCfgDirty();
        MpMusicSync();
    }

    private bool MpHasMusic => _mpMusicPath.Length > 0;
    private string MpSongSuffix => _mpMusicOn && _mpSongName.Length > 0 ? " · " + _mpSongName : "";

    // ── sync ──────────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpMusicSync()
    {
        var mus = _mpMusic;
        if (mus == null) return;
        string src = MpGroupActive && _mpMusicOn ? _mpMusicPath : "";
        if (src.Length == 0)
        {
            if (_mpMusMode != MotionMusicPlayer.Mode.Stopped) { mus.Stop(); _mpMusMode = MotionMusicPlayer.Mode.Stopped; }
            _mpMusGroup = -1; _mpMusLastRel = -1f;
            return;
        }
        if (src != _mpMusSrc) { mus.SetSource(src); _mpMusSrc = src; _mpMusMode = MotionMusicPlayer.Mode.Stopped; }

        bool frozen = _mpState == MpState.Frozen;
        float rel = MpSharedT();
        bool ended = !frozen && !_mpLoop && rel >= MpPartLen - 0.001f;   // non-looping part holds its last pose
        double want = _mpGroupStart / (double)_mpGroupFps + rel + _mpOffset;   // seconds, whatever the files' rates
        int ready = mus.ReadySerial;
        bool reseek = _mpGroupSerial != _mpMusGroup || ready != _mpMusReady || _mpOffset != _mpMusOffApplied;
        _mpMusGroup = _mpGroupSerial; _mpMusReady = ready; _mpMusOffApplied = _mpOffset;

        if (frozen || ended)
        {
            if (_mpMusMode != MotionMusicPlayer.Mode.Paused || reseek || Math.Abs(want - _mpMusPausedAt) > 0.5 / _mpGroupFps)
            { mus.Pause(want); _mpMusMode = MotionMusicPlayer.Mode.Paused; _mpMusPausedAt = want; }
        }
        else if (_mpMusMode != MotionMusicPlayer.Mode.Playing)
        {
            if (_mpMusMode == MotionMusicPlayer.Mode.Paused && !reseek && Math.Abs(want - _mpMusPausedAt) < 0.02) mus.Resume();
            else mus.Play(want);
            _mpMusMode = MotionMusicPlayer.Mode.Playing;
            _mpMusNextDrift = MpNow + MpMusicDriftEvery;
        }
        else if (reseek || rel < _mpMusLastRel - 0.2f) mus.Seek(want);   // new group / source ready / offset / loop wrap
        else if (MpNow >= _mpMusNextDrift)
        {
            _mpMusNextDrift = MpNow + MpMusicDriftEvery;
            if (mus.TryGetPosition(out var pos) && Math.Abs(pos - want) > MpMusicDrift) mus.Seek(want);
        }
        _mpMusLastRel = rel;
    }

    // ── MUSIC panel ───────────────────────────────────────────────────────────────────────────────────────────────
    private void MpToggleMusic() { _mpMusicOn = !_mpMusicOn; MpMusicCfgDirty(); MpMusicSync(); MpStatusDirty(); }

    private void MpSetVolume(float v)
    {
        _mpVolume = MathF.Round(Math.Clamp(v, 0f, 1f) * 100f) / 100f;
        if (_mpMusic != null) _mpMusic.Volume = _mpVolume;
        MpMusicCfgDirty();
    }

    // Slider 0..1 ↔ ±MsOffsetSliderMax s (the typed API MsSetMusicOffset takes more).
    private void MpSetOffset(float v) => MsSetMusicOffset((Math.Clamp(v, 0f, 1f) * 2.0 - 1.0) * MsOffsetSliderMax);

    /// <summary>Music Offset in seconds (slider ±10 s; a typed value up to ±600 s), 0.01 s steps, saved into the selected
    /// song's song.json (debounced). Re-seeks the music at the next sync.</summary>
    internal void MsSetMusicOffset(double sec)
    {
        _mpOffset = (float)(Math.Round(Math.Clamp(double.IsFinite(sec) ? sec : 0, -MsOffsetMax, MsOffsetMax) * 100.0) / 100.0);
        MsSongMusicChanged();   // MotionStudio.SongStore.cs
    }

    internal double MsMusicOffset => _mpOffset;

    private string MpVolumeText()
    {
        int k = (int)MathF.Round(_mpVolume * 100f);
        if (_mpVolText.Key != k) { _mpVolText.Key = k; _mpVolText.Text = k.ToString(CultureInfo.InvariantCulture) + "%"; }
        return _mpVolText.Text;
    }

    private string MpOffsetText()
    {
        int k = (int)MathF.Round(_mpOffset * 100f);
        if (_mpOffText.Key != k)
        {
            _mpOffText.Key = k;
            _mpOffText.Text = (k > 0 ? "+" : k < 0 ? "-" : "") +
                              (Math.Abs(k) / 100f).ToString("0.00", CultureInfo.InvariantCulture) + " s";
        }
        return _mpOffText.Text;
    }

    // Row 1: "Play music" chip + the pill dropdown (always pickable while the folder has a sound file; recessed "None"
    // pill when it has none). Rows 2–3: Volume / Offset sliders (recessed while None is picked). Same rows in every state.
    private HudElement MpMusicPanel() => SectionPanel(() => "Music", () => "only you hear it",
        // Chip then the dropdown filling the rest of the row right after it (fixed widths summing to MpInnerW; the old
        // flexible spacer + 200 px dropdown left it floating at the right edge).
        new RowElement(new HudElement[]
        {
            TabChip("Play music", MpMusicChipW, () => _mpMusicOn, MpToggleMusic),
            new CellElement(new ConditionalElement(() => _mpMusicOptions.Count > 1,
                new DropdownElement(() => _mpMusicIdx, () => _mpMusicOptions, MpMusicPick, Width: MpMusicDropW)
                    { Style = DropdownStyle.Pill, CornerRadius = RoundRadius(MpStageRowH), MaxVisibleRows = 6 },
                RecessedButton(() => "None", PanelColor, MpMusicDropW - MpPillInset)), Width: MpMusicDropW),
        }, Gap: MpRowGap),
        MpSliderRow("Volume", () => _mpVolume, MpSetVolume, () => MpHasMusic, MpVolumeText),
        MpSliderRow("Offset", () => Math.Clamp((_mpOffset / (float)MsOffsetSliderMax + 1f) * 0.5f, 0f, 1f), MpSetOffset, () => MpHasMusic, MpOffsetText));
}
