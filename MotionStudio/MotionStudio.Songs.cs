using System;
using System.Collections.Generic;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — SONG state + the engine API the SONG panel / dancer cards / Motion fixes window read and call (redesign
// 2026-12-01, motion-player-APPROVED.md "MOTION STUDIO"; UI = phase 2b). A song = one folder (Songs/SongLibrary.cs) + its
// song.json (Songs/SongDoc.cs, kept in memory and written back by MotionStudio.SongStore.cs).
// The SELECTED song (the SONG combo) owns the per-song prefs: music Offset, camera Offset and the camera tune (Height /
// Distance / Side / Zoom) — selecting a song loads them, changing one writes it into that song's song.json. The selected
// song is remembered in config (motionstudio_song: folder name, "" = Loose files).
// Everything here is cold (refresh, a click); nothing runs per frame.
internal sealed partial class MotionStudio
{
    private sealed class MsSong
    {
        public SongFolder Folder = null!;
        public MsDocState D = null!;                 // its song.json (shared across refreshes, by folder)
        public readonly List<MpFile> Files = new();  // every listed file, file order (Rel)
        public SongDoc Doc => D.Doc;
        public bool IsLoose => Folder.IsLoose;
        public string Name => Folder.Name;           // "" for Loose files (the UI localizes it)
        public bool HasSetup => D.Doc.Setup is { Dancers.Count: > 0 };
    }

    /// <summary>What the SONG panel's kind tags show ("N dances · N face / lip · camera · music" or "saved setup · N dancers").</summary>
    private readonly struct MsSongSummary
    {
        public readonly int Dances, Faces, Cameras, Music, Scanning, Unreadable, SetupDancers;
        public readonly bool HasSetup;
        public MsSongSummary(int dances, int faces, int cams, int music, int scanning, int bad, bool hasSetup, int setupDancers)
        { Dances = dances; Faces = faces; Cameras = cams; Music = music; Scanning = scanning; Unreadable = bad; HasSetup = hasSetup; SetupDancers = setupDancers; }
    }

    private const string MsSongKey = "motionstudio_song";
    private List<MsSong> _msSongs = new();
    private MsSong? _msSong;   // the selected song (per-song prefs); null = no songs

    private IReadOnlyList<MsSong> MsSongs => _msSongs;
    private MsSong? MsSelectedSong => _msSong;

    // After a refresh: the same folder again (a new MsSong object), else the remembered one, else the first.
    private void MsRestoreSong()
    {
        MsSong? pick = null;
        if (_msSong != null) pick = _msSongs.Find(s => s.Folder.Dir.Equals(_msSong.Folder.Dir, StringComparison.OrdinalIgnoreCase));
        if (pick == null)
        {
            string want = _cfg.Get<string>(MsSongKey, "") ?? "";
            pick = _msSongs.Find(s => s.Name.Equals(want, StringComparison.OrdinalIgnoreCase)) ?? (_msSongs.Count > 0 ? _msSongs[0] : null);
        }
        MsSelectSong(pick);
    }

    /// <summary>SONG combo pick: select the song (its offsets + camera tune apply now; nothing else changes — files are
    /// assigned by MsUseSong).</summary>
    private void MsSelectSong(MsSong? s)
    {
        bool changed = !ReferenceEquals(s, _msSong);
        // Another song picked while a saved line-up is being rebuilt: that rebuild stops (.SongRestore.cs). Same folder (a
        // Refresh hands back a new MsSong object) keeps it.
        if (_msRestore != null && (s == null || !s.Folder.Dir.Equals(_msRestore.Song.Folder.Dir, StringComparison.OrdinalIgnoreCase)))
            MsRestoreCancel("another song picked");
        _msSong = s;
        MsApplySongPrefs();
        if (changed && s != null && !(_cfg.Get<string>(MsSongKey, "") ?? "").Equals(s.Name, StringComparison.Ordinal))
        {
            _cfg.Set<string>(MsSongKey, s.Name);
            _cfg.Save();
        }
        MpStatusDirty();
    }

    // The selected song's music / camera prefs → the live fields (no write back). No song → defaults.
    private void MsApplySongPrefs()
    {
        var doc = _msSong?.Doc;
        double mo = doc?.Music.Offset ?? 0, co = doc?.Camera.Offset ?? 0;
        _mpOffset = (float)(Math.Round(Math.Clamp(double.IsFinite(mo) ? mo : 0, -MsOffsetMax, MsOffsetMax) * 100.0) / 100.0);
        _mpCamOffset = Math.Round(Math.Clamp(double.IsFinite(co) ? co : 0, -MsOffsetMax, MsOffsetMax) * 100.0) / 100.0 * 30.0;
        var c = doc?.Camera;
        _mpCamPl.Up = MpTuneH(c?.Height ?? 0); _mpCamTuneD = MpTuneD(c?.Distance ?? 0);
        _mpCamPl.Side = MpTuneS(c?.Side ?? 0); _mpCamTuneZ = MpTuneZ(c?.Zoom ?? 1.0);
        _mpCamPl.Fwd = MpTuneF(c?.Forward ?? 0); _mpCamPl.Turn = MpTuneT(c?.Turn ?? 0);   // camera base (.CameraBase.cs)
        MpCamBaseRefresh();
        _plShDirty = true;
    }

    private MsSongSummary MsSummary(MsSong s)
    {
        int d = 0, f = 0, c = 0, m = 0, scan = 0, bad = 0;
        foreach (var x in s.Files)
        {
            if (!x.Scanned && !x.IsMusic) { scan++; continue; }
            switch (x.Kind)
            {
                case VmdKind.Dance: d++; break;
                case VmdKind.FaceLip: f++; break;
                case VmdKind.Camera: c++; break;
                case VmdKind.Music: m++; break;
                default: bad++; break;
            }
        }
        return new MsSongSummary(d, f, c, m, scan, bad, s.HasSetup, s.Doc.Setup?.Dancers.Count ?? 0);
    }

    /// <summary>True while any .vmd of the song is still being scanned (kinds not known yet → Use this song waits).</summary>
    private static bool MsScanning(MsSong s)
    {
        foreach (var f in s.Files) if (!f.Scanned && !f.IsMusic) return true;
        return false;
    }

    // ── per-file (dancer card hint, Motion fixes window) ──────────────────────────────────────────────────────────
    /// <summary>T-pose HINT for a dance file (fixed rule, Vmd/TposeRule.cs: first-key arm rotation > 75°). deg = the
    /// measured mean (NaN = not a scanned dance / arms not keyed). Never switches the fix on.</summary>
    private static bool MsLooksTpose(MpFile f, out double deg)
    {
        deg = f.ArmDeg;
        return f.Kind == VmdKind.Dance && TposeRule.LooksTpose(deg);
    }

    private bool MsTposeOn(MpFile f) => _mpfRows.TryGetValue(f.Path, out var r) && r.On;
    private void MsSetTpose(MpFile f, bool on) => MpfSetOn(MpfRowFor(f), on);   // re-converts (MotionStudio.Fixes.cs)
    private void MsSetFps(MpFile f, int fps) => MpfSetFps60(MpfRowFor(f), fps == 60);   // MotionStudio.Fps.cs

    /// <summary>Motion fixes Kind combo: override what the content says (null or the content kind = back to auto). Saved in
    /// song.json; the file moves between the dancer / camera lists at once.</summary>
    private void MsSetKind(MpFile f, VmdKind? kind)
    {
        if (f.IsMusic) return;   // a sound file is always music
        var k = kind == f.Auto ? null : kind;
        if (k == f.KindOverride) return;
        f.KindOverride = k;
        MsFileFixChanged(f.Path);
        MpSetKindLast(f);
        if (_mpState == MpState.Loading && MpAssigned(f)) MpCancel();
        MpRelist();
        MpPartRecalc();
    }

    // Files of a song by effective kind, in file order (scanned only).
    private static List<MpFile> MsFilesOfKind(MsSong s, VmdKind kind)
    {
        var r = new List<MpFile>();
        foreach (var f in s.Files) if ((f.Scanned || f.IsMusic) && f.Kind == kind) r.Add(f);
        return r;
    }

    private MpFile? MsFileByPath(string path)
    {
        foreach (var f in _msAll) if (f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) return f;
        return null;
    }
}
