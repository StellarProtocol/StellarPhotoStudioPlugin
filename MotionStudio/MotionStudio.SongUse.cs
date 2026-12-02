using System;
using System.Collections.Generic;
using System.IO;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — "Use this song" + "Save setup" (redesign 2026-12-01). Planning is pure (Songs/SongPlanner.cs); this
// applies a plan to the stage:
//   - the song becomes the selected one (its offsets + camera tune apply);
//   - a running load is cancelled; copies are added where you stand until there is one dancer per planned position
//     (≤ 20 copies; a full stage / blocked clone just leaves the rest out — CopiesShort);
//   - positions 0..n−1 (You, Copy 1, …) get their dance + layers; existing copies / cloned players / monsters are kept
//     (only their files change); dancers beyond the plan keep their files;
//   - camera + music: picked and switched on/off as planned (automatic: on when the song has one, off when it has none).
// The result is STRUCTURED (MsUseResult) — the window localizes "You, Copy 1 and Copy 2 got a dance · lip added to all
// three" from it. Save setup writes the stage by position into song.json "setup" at once (overwrite, no confirm).
// A setup saved WITH sources (who each dancer is + where) is rebuilt as that line-up instead: MotionStudio.SongRestore.cs.
internal sealed partial class MotionStudio
{
    private enum MsUseError { None, NoSong, Scanning, NothingToUse }

    private sealed class MsUseResult
    {
        public MsUseError Error;
        public string Song = "";
        public bool IsLoose, FromSetup;
        public readonly List<int> DanceSlots = new();     // positions that got a dance (0 = You)
        public int Positions;                             // positions the plan filled (dance or stand still)
        public int CopiesAdded, CopiesShort;              // copies made now · planned positions with no copy (stage full)
        public int LayeredSlots;                          // positions that got ≥ 1 layer
        public bool LayerOnAll;                           // automatic: the one face / lip file went to every dancer
        public string Camera = "", Music = "";            // file names picked ("" = none)
        public bool CameraOn, MusicOn;
        public readonly List<string> UnusedFaces = new(); // automatic: face files no dance matched
        public readonly List<string> Missing = new();     // saved setup: files not found in the folder
        public int DancesDropped;                         // automatic: more dances than 21 positions
    }

    private MsUseResult? _msLastUse;    // for the header "✓ Loaded <song> · …" flash
    private float _msLastUseAt, _msSavedAt;   // MpNow of the last Use this song / Save setup ("✓ Saved" flash)

    // Plan inputs: the song's own files (file order), then — for a saved setup only — every other song's files, named
    // relative to this song's folder ("../Other/x.vmd"), so a setup may point into another song.
    private List<MpFile> MsPlanSources(MsSong s, bool others)
    {
        var list = new List<MpFile>(s.Files);
        if (others) foreach (var f in _msAll) if (f.Song != s) list.Add(f);
        return list;
    }

    private static string MsRelTo(MsSong s, MpFile f) =>
        f.Song == s ? f.Rel : Path.GetRelativePath(s.Folder.Dir, f.Path).Replace('\\', '/');

    private static List<PlanFile> MsPlanFiles(MsSong s, List<MpFile> src)
    {
        var r = new List<PlanFile>(src.Count);
        foreach (var f in src) r.Add(new PlanFile(MsRelTo(s, f), f.Name, f.Size, f.Sha1, f.Scanned || f.IsMusic ? f.Kind : VmdKind.Bad));
        return r;
    }

    /// <summary>"Use this song". Kinds must be known (Scanning → try again when the scan lands).</summary>
    private MsUseResult MsUseSong(MsSong? s)
    {
        var res = new MsUseResult();
        if (s == null) { res.Error = MsUseError.NoSong; return res; }
        res.Song = s.Name; res.IsLoose = s.IsLoose;
        if (MsScanning(s)) { res.Error = MsUseError.Scanning; return res; }
        bool setup = s.HasSetup;
        var src = MsPlanSources(s, others: setup);
        var files = MsPlanFiles(s, src);
        var plan = setup ? SongPlanner.FromSetup(s.Doc.Setup!, files, MpSlots) : SongPlanner.Auto(files, MpSlots);
        if (plan.Dancers.Count == 0 && plan.Camera < 0 && plan.Music < 0) { res.Error = MsUseError.NothingToUse; return res; }
        res.FromSetup = plan.FromSetup;
        res.DancesDropped = plan.DancesDropped;
        res.Missing.AddRange(plan.Missing);
        foreach (int i in plan.UnusedFaces) res.UnusedFaces.Add(src[i].Name);

        MsSelectSong(s);
        MsRestoreCancel("Use this song");   // a line-up still being rebuilt (.SongRestore.cs)
        if (_mpState == MpState.Loading) MpCancel();
        _mpErr = "";
        if (setup && s.Doc.Setup!.HasSources)
        {
            // Saved WITH sources: the line-up itself is rebuilt — who + where — one add at a time (.SongRestore.cs).
            MsRestoreStart(s, src, plan, res);
        }
        else
        {
            while (1 + _mpCopyCount < plan.Dancers.Count && MpCanAddCopy)
            {
                int before = _mpCopyCount;
                MpAddCopy();   // where you stand (CloneModelForPhoto); loads over the next ticks
                if (_mpCopyCount == before) break;
                res.CopiesAdded++;
            }
            int n = Math.Min(plan.Dancers.Count, 1 + _mpCopyCount);
            res.CopiesShort = plan.Dancers.Count - n;
            res.Positions = n;
            for (int k = 0; k < n; k++)
            {
                MsApplyPlanned(k, plan.Dancers[k], src);
                var d = _mpDancers[k]!;
                if (d.Motion != null) res.DanceSlots.Add(k);
                if (d.Layers.Count > 0) res.LayeredSlots++;
            }
        }
        res.LayerOnAll = !plan.FromSetup && plan.FaceFiles == 1 && res.Positions > 0 && res.LayeredSlots == res.Positions;

        // Camera
        int ci = plan.Camera >= 0 ? MpCamIndexOfPath(src[plan.Camera].Path) : -1;
        if (ci >= 0) { MpCamPickIdx(ci); res.Camera = _mpCamFiles[ci].Name; }
        MsSetCameraOn(ci >= 0 && plan.CameraOn);
        res.CameraOn = _mpCamWant;
        // Music
        int mi = plan.Music >= 0 ? _mpMusicPaths.IndexOf(src[plan.Music].Path) : -1;
        MpMusicPick(mi > 0 ? mi : 0);
        if (mi > 0) res.Music = _mpMusicOptions[mi];
        if (_mpMusicOn != (mi > 0 && plan.MusicOn)) MpToggleMusic();
        res.MusicOn = _mpMusicOn && mi > 0;

        MpPartRecalc();
        MpStatusDirty();
        _msLastUse = res;
        _msLastUseAt = MpNow;
        MsInfo($"[MotionStudio] use song '{(s.IsLoose ? "(loose files)" : s.Name)}': {(res.FromSetup ? "saved setup" : "automatic")}, " +
               $"{res.DanceSlots.Count} dancer(s), {res.CopiesAdded} cop(ies) added, {res.LayeredSlots} layered, camera '{res.Camera}' {(res.CameraOn ? "on" : "off")}, " +
               $"music '{res.Music}' {(res.MusicOn ? "on" : "off")}{(res.Missing.Count > 0 ? ", missing " + string.Join(", ", res.Missing) : "")}");
        return res;
    }

    private void MsSetCameraOn(bool on)
    {
        if (_mpCamWant == on) return;
        if (on && _mpCamFiles.Count == 0) return;
        _mpCamWant = on;
        _mpCamHold = -1;
        MpMusicCfgDirty();
        MpCamSync();
        MpStatusDirty();
    }

    /// <summary>"Save setup": the stage by position (dance + layers + who / where, .SongRestore.cs), the camera file + on/off, the music file + on/off →
    /// the selected song's song.json "setup", written at once. false = no song / its song.json is read-only.</summary>
    private bool MsSaveSetup()
    {
        var s = _msSong;
        if (s == null || s.Doc.ReadOnly) return false;
        var setup = new SongSetup();
        // Who + where (.SongRestore.cs): each dancer's source, and its place relative to YOUR spot + facing right now.
        bool haveYou = MpPlayerSpot(out var yp, out var yr, out _);
        var you = new V3(yp.x, yp.y, yp.z);
        double youYaw = haveYou ? MpYawDeg(yr) : 0;
        for (int i = 0; i <= _mpCopyCount; i++)
        {
            var d = _mpDancers[i];
            var sd = new SongSetupDancer { Dance = d?.Motion == null ? null : MsRef(s, d.Motion) };
            if (d != null)
            {
                foreach (var l in d.Layers) sd.Layers.Add(MsRef(s, l));
                sd.Source = MsSourceOf(d);
                sd.Place = MsPlaceOf(d, haveYou, you, youYaw);
            }
            setup.Dancers.Add(sd);
        }
        var cam = _mpCamTrack != null ? MsFileByPath(_mpCamPath) : null;
        if (cam != null) setup.Camera = new SongSetupPick { File = MsRef(s, cam), On = _mpCamWant };
        var mus = _mpMusicPath.Length > 0 ? MsFileByPath(_mpMusicPath) : null;
        if (mus != null) setup.Music = new SongSetupPick { File = MsRef(s, mus), On = _mpMusicOn };
        s.Doc.Setup = setup;
        MsWrite(s.D, sync: false);
        _msSavedAt = MpNow;
        MpStatusDirty();
        return true;
    }

    private static SongFileRef MsRef(MsSong s, MpFile f) => new() { Name = MsRelTo(s, f), Size = f.Size, Sha1 = f.Sha1 };
}
