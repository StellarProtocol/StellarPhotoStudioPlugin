using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — the motions folder <game>\stellar\plugindata\stellar.photostudio.data\motions\ (created on first use), as SONGS
// (redesign 2026-12-01): every subfolder = a song, files lying directly in the folder = "Loose files" (Songs/SongLibrary.cs).
// Listed on the main thread on Refresh / window open (a directory listing, cold). What each file IS — dance / face-lip /
// camera / music, its length, its first-key arm angle (T-pose hint) and its content fingerprint (song.json rename
// matching) — needs a pass over the file, so that runs on a worker (MotionStudio.Scan.cs) and comes back through
// IFramework.Post; results are cached by path + mtime + size, so a re-open rescans only new or changed files.
//
// The current window's lists are views of the whole library (song-major, file order inside a song): _mpFiles = dance +
// face-lip (+ not yet scanned / unreadable) .vmd, offered in the dancer cards' Dance / layer combos; _mpCamFiles = camera
// files (CAMERA combo); the MUSIC combo = music files. A Kind change (scan result or a song.json override) moves a file
// between them (MpRelist) — the same classification everywhere.
//
// _mpMotionOptions ("Stand still" + one name per _mpFiles entry) only keeps MpDancer.MotionIdx in step with Motion; the
// combos build their own rows (MotionStudio.Combos.cs). MpRebuildMotionOptions is the one hook every listing / scan /
// Kind / 60 FPS / theme / language change runs through, so it also bumps _msListGen — the combos rebuild their cached
// rows (at open) only when it moved. Never per refresh.
internal sealed partial class MotionStudio
{
    private sealed class MpFile
    {
        public string Path = "", Name = "";
        public DateTime Mtime;
        public long Size;
        public int Last = MpScanning;   // last frame of its kind; MpScanning while the worker reads it, MpBad if unreadable,
                                        // MpCameraFile for a camera file
        public int CamLast;             // camera file (Last == MpCameraFile): its last camera-key frame
        public int Fps = 30;            // frame rate (the Motion fixes "60 FPS" chip, MotionStudio.Fps.cs)
        public string LenText = "";     // muted length, built when Last arrives / the chip changes
        // Songs (2026-12-01)
        public MsSong? Song;            // the song folder it lives in
        public string Rel = "";         // path relative to the song folder ('/'), its song.json key
        public bool IsMusic;            // .wav / .mp3
        public VmdKind Auto = VmdKind.Bad;   // kind by content (valid once scanned; music = Music at once)
        public VmdKind? KindOverride;   // song.json "kind" (Motion fixes Kind combo)
        public VmdPeekInfo? Info;       // scan result (.vmd; null until scanned)
        public string Sha1 = "";        // content fingerprint ("" until scanned)
        public double ArmDeg = double.NaN;   // T-pose hint measure (Vmd/TposeRule.cs; dances only)
        public int MouthPct = 100;      // Motion fixes MOUTH "Open wider" 100..300 % (song.json "mouthOpen"; .MouthPanel.cs)
        public int MouthShift;          // MOUTH "Timing" −15..+15 frames at 30 fps, + = later (song.json "mouthShift")
        public bool Scanned;

        public VmdKind Kind => KindOverride ?? Auto;
    }

    private const int MpScanning = -2, MpBad = -1, MpCameraFile = -3;   // -3: camera keys, no bone keys (CAMERA section)

    private List<MpFile> _mpFiles = new();
    private List<MpFile> _msAll = new();   // every listed file of every song, song-major
    private readonly List<string> _mpMotionOptions = new() { "" };
    private ColorRgba _mpOptMuted;
    private int _msListGen;   // bumped on every listing / scan / kind / theme / language change (combo row caches)

    // <game>\stellar\plugindata\stellar.photostudio.data\motions — in the framework's data folder for Photo Studio (never the
    // Experiment plugin's), created on first use (refresh / Open folder). Moved there once from the old hand-built
    // plugindata\photostudio\motions at plugin start (DataFolders.cs).
    private string MpDir => _data.Motions;
    private bool _mpRefreshAfterMove;

    private MpFile? MpFileAt(int i) => i >= 0 && i < _mpFiles.Count ? _mpFiles[i] : null;

    // ── refresh (Refresh / window open) ───────────────────────────────────────────────────────────────────────────
    /// <summary>Re-list the songs (cold: directory listing + each song.json), start the worker scan for new / changed
    /// files. Skipped while a group loads (the queue points at these MpFile objects — re-listed next open).</summary>
    internal void MpRefresh()
    {
        if (_mpState == MpState.Loading) return;
        if (!_data.Moved.IsCompleted)
        {
            // The one-time folder move still runs (a reload straight into an open window): list once it is done instead of
            // listing a half-moved folder. One continuation at most.
            if (_mpRefreshAfterMove) return;
            _mpRefreshAfterMove = true;
            _data.Moved.ContinueWith(_ => _services.Framework.Post(() => { _mpRefreshAfterMove = false; MpRefresh(); }));
            return;
        }
        var scan = new List<MpFile>();
        var notes = new List<string>();
        List<SongFolder> folders;
        try { Directory.CreateDirectory(MpDir); folders = SongLibrary.Scan(MpDir, notes); }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] folder read failed: {ex.Message}"); folders = new(); }
        foreach (var n in notes) _services.Log.Warning("[MotionStudio] folder: " + n);
        var songs = new List<MsSong>(folders.Count);
        var all = new List<MpFile>();
        foreach (var folder in folders)
        {
            var song = MsSongFor(folder);   // keeps a song.json with unsaved changes (MotionStudio.SongStore.cs)
            foreach (var sf in folder.Files)
            {
                var f = new MpFile { Path = sf.Path, Name = sf.Name, Mtime = sf.Mtime, Size = sf.Size, Song = song, Rel = sf.Rel,
                                     IsMusic = sf.IsMusic, Auto = sf.IsMusic ? VmdKind.Music : VmdKind.Bad };
                song.Files.Add(f);
                all.Add(f);
                if (_mpScanCache.TryGetValue(f.Path, out var c) && c.Mtime == f.Mtime && c.Size == f.Size) MpApplyScan(f, c.Info, c.Sha1);
                else scan.Add(f);
            }
            MsApplyDoc(song);   // per-file fixes + Kind overrides from song.json
            songs.Add(song);
        }
        _msSongs = songs;
        _msAll = all;
        foreach (var f in all) { f.Fps = MpFpsOf(f); MpSetKindLast(f); }
        MsImportOldConfig();   // one-time: old config T-pose / FPS name lists → song.json (MotionStudio.SongStore.cs)
        MpRelist();
        MsRestoreSong();       // the remembered song (or the first) → offsets + camera tune (MotionStudio.Songs.cs)
        if (scan.Count > 0) MpScan(scan);   // MotionStudio.Scan.cs
    }

    // The window's views of the library by EFFECTIVE kind (cold: refresh, a scan result that changed a kind, a Kind
    // override). Dancers keep their files by path; a file that left the dancer list → that dancer stands still.
    private void MpRelist()
    {
        var motions = new List<MpFile>();
        var cams = new List<MpFile>();
        foreach (var f in _msAll)
        {
            if (f.IsMusic) continue;                      // MUSIC dropdown (MpMusicRefresh)
            if (f.Kind == VmdKind.Camera) cams.Add(f);
            else if (f.Kind != VmdKind.Music) motions.Add(f);   // dance, face-lip, still scanning, unreadable ("—")
        }
        if (_mpState == MpState.Loading)
            foreach (var c in cams) if (MpAssigned(c)) { MpCancel(); break; }   // its conversion would only fail
        _mpFiles = motions;
        MpCamSetFiles(cams);       // CAMERA dropdown (MotionStudio.CameraPanel.cs)
        MpRemapMotions();          // each dancer keeps its file + layers by path (MotionStudio.Stage.cs, .Layers.cs)
        MpRebuildMotionOptions();
        MpMusicRefresh();          // music listing (MotionStudio.Music.cs)
        MpStatusDirty();
    }

    private bool MpAssigned(MpFile f)
    {
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i] is { } d && (d.Motion == f || d.Layers.Contains(f))) return true;
        return false;
    }

    // Last / length text from the effective kind (a Kind override changes what "length" means).
    private static void MpSetKindLast(MpFile f)
    {
        if (f.IsMusic || !f.Scanned) { MpSetLast(f, f.IsMusic ? 0 : MpScanning); return; }
        var info = f.Info;
        if (info == null || info.Kind == VmdKind.Bad) { MpSetLast(f, MpBad); return; }
        switch (f.Kind)
        {
            case VmdKind.Camera: f.CamLast = info.CameraLast; MpSetLast(f, MpCameraFile); break;
            case VmdKind.FaceLip: MpSetLast(f, Math.Max(info.BoneLast, info.MorphLast)); break;
            default: MpSetLast(f, info.BoneLast > 0 ? info.BoneLast : info.MorphLast); break;
        }
    }

    // Length text at the file's own rate (a camera file: its last camera key).
    private static void MpSetLast(MpFile f, int last)
    {
        f.Last = last;
        f.LenText = last == MpBad ? "—" : last == MpCameraFile ? (f.CamLast > 0 ? MpTime(f.CamLast / (float)f.Fps) : "")
                  : last < 0 ? "" : MpTime(last / (float)f.Fps);
    }

    private void MpRebuildMotionOptions()
    {
        _mpOptMuted = MutedColor();
        _msListGen++;
        _mpMotionOptions.Clear();
        _mpMotionOptions.Add(L("ms.standStill"));
        foreach (var f in _mpFiles) _mpMotionOptions.Add(f.Name);
    }

    // Window shown, 10 Hz: a theme switch re-tints the muted group-header spans of the combo rows (rebuilt only then).
    private void MpThemeCheck() { if (!MutedColor().Equals(_mpOptMuted)) MpRebuildMotionOptions(); }

    /// <summary>Open the motions folder (or a song's folder) in Explorer.</summary>
    private void MpOpenFolder(MsSong? song = null)
    {
        string dir = song?.Folder.Dir ?? MpDir;
        try
        {
            Directory.CreateDirectory(dir);
            if (!FolderOpener.Open(dir)) _services.Log.Warning("[MotionStudio] open folder failed: " + dir);   // Explorer / winebrowser (PS)
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] open folder failed: {ex.Message}"); }
    }

    // m:ss.s from seconds, rounded to the tenth (59.96 s → "1:00.0", never "0:60.0").
    private static string MpTime(float sec)
    {
        int t = (int)MathF.Round(MathF.Max(0f, sec) * 10f);
        int m = t / 600, r = t % 600;
        return string.Create(CultureInfo.InvariantCulture, $"{m}:{r / 10:00}.{r % 10}");
    }
}
