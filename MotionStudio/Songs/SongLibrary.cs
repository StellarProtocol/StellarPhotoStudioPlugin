using System;
using System.Collections.Generic;
using System.IO;

namespace Stellar.PhotoStudio.Songs;

// SONGS (Motion Studio redesign 2026-12-01, motion-player-APPROVED.md "MOTION STUDIO"): each SUBFOLDER of the motions
// folder is a song (name = folder name; its files include those in nested subfolders, listed by their path relative to
// the song folder), and the files lying directly in the motions folder form the "Loose files" song (IsLoose; listed
// first, only when it has files — the UI localizes its name). Only .vmd / .wav / .mp3 are listed; what a .vmd IS
// (dance / face-lip / camera) is decided by content later (VmdPeek). A directory listing only — run on refresh / window
// open, never per frame. PURE (no game types; unit-tested on temp folders).
internal sealed class SongFile
{
    public string Path = "";      // full path
    public string Rel = "";       // path relative to the song folder, '/'-separated (the song.json key), e.g. "lip/a.vmd"
    public string Name = "";      // file name without extension
    public long Size;
    public DateTime Mtime;        // UTC
    public bool IsMusic;          // .wav / .mp3 (else .vmd)
}

internal sealed class SongFolder
{
    public string Name = "";      // folder name ("" for Loose files)
    public string Dir = "";       // where its song.json lives (Loose files: the motions folder itself)
    public bool IsLoose;
    public List<SongFile> Files = new();   // ordinal-ignore-case by Rel (= "file order")
    public string SongJsonPath => System.IO.Path.Combine(Dir, SongDoc.FileName);
}

internal static class SongLibrary
{
    public static bool IsListed(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".vmd", StringComparison.OrdinalIgnoreCase) || IsMusicExt(ext);
    }

    private static bool IsMusicExt(string ext) =>
        ext.Equals(".wav", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase);

    /// <summary>Loose files first (when any), then the song folders by name. A missing motions folder → empty list.
    /// An unreadable subfolder is skipped (note added), never thrown.</summary>
    public static List<SongFolder> Scan(string motionsDir, List<string>? notes = null)
    {
        var songs = new List<SongFolder>();
        if (!Directory.Exists(motionsDir)) return songs;
        var loose = new SongFolder { IsLoose = true, Dir = motionsDir };
        AddFiles(loose, motionsDir, SearchOption.TopDirectoryOnly, notes);
        if (loose.Files.Count > 0) songs.Add(loose);
        string[] dirs;
        try { dirs = Directory.GetDirectories(motionsDir); }
        catch (Exception ex) { notes?.Add("folder list failed: " + ex.Message); return songs; }
        Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
        foreach (var d in dirs)
        {
            var s = new SongFolder { Name = Path.GetFileName(d), Dir = d };
            AddFiles(s, d, SearchOption.AllDirectories, notes);
            songs.Add(s);   // an empty song folder still shows (the user just made it)
        }
        return songs;
    }

    private static void AddFiles(SongFolder s, string dir, SearchOption opt, List<string>? notes)
    {
        try
        {
            foreach (var p in Directory.EnumerateFiles(dir, "*", opt))
            {
                // Exact extension (a "*.vmd" pattern would also match ".vmdx" on Windows — 8.3 rule).
                if (!IsListed(p)) continue;
                var fi = new FileInfo(p);
                s.Files.Add(new SongFile
                {
                    Path = p, Rel = Path.GetRelativePath(dir, p).Replace('\\', '/'), Name = Path.GetFileNameWithoutExtension(p),
                    Size = fi.Length, Mtime = fi.LastWriteTimeUtc, IsMusic = IsMusicExt(fi.Extension),
                });
            }
        }
        catch (Exception ex) { notes?.Add($"{dir}: {ex.Message}"); }
        s.Files.Sort((a, b) => string.Compare(a.Rel, b.Rel, StringComparison.OrdinalIgnoreCase));
    }
}
