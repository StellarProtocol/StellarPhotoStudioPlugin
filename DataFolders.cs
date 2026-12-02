using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace Stellar.PhotoStudio;

/// <summary>Photo Studio's user folders — Motion Studio's <c>motions</c> and the POSE panel's MMD <c>poses</c> — inside the
/// framework's per-plugin data folder (<see cref="Stellar.Abstractions.Services.IPluginDownloads.DataFolder"/> =
/// <c>&lt;game&gt;\stellar\plugindata\stellar.photostudio.data</c>, the same folder the ReShade packs / presets live in).
/// Plugin data goes there, never in a hand-built <c>plugindata\&lt;name&gt;</c> folder. Until 2026-12-02 both lived in the
/// hand-built <c>&lt;game&gt;\stellar\plugindata\photostudio\</c>; <see cref="Moved"/> is the one-time move out of it
/// (<see cref="DataFolderMigration"/>), run on a worker at plugin start. Readers that list a folder wait for it (the pose
/// scan on its worker; Motion Studio's main-thread listing re-runs when it completes) — a rename is milliseconds, and the
/// windows that read these folders only open in the world, long after the plugin loads.</summary>
internal sealed class DataFolders
{
    public string Motions { get; }
    public string Poses { get; }

    /// <summary>The one-time move from the old folder. Never faults (every IO fault is logged and swallowed).</summary>
    public Task Moved { get; }

    private DataFolders(string motions, string poses, Task moved) { Motions = motions; Poses = poses; Moved = moved; }

    /// <summary>For tests / tools: folders with no move to wait for.</summary>
    internal static DataFolders Fixed(string motions, string poses) => new(motions, poses, Task.CompletedTask);

    public static DataFolders Start(string dataFolder, string gameRoot, Action<string> info, Action<string> warn)
    {
        var old = Path.Combine(gameRoot, "stellar", "plugindata", "photostudio");
        if (string.IsNullOrWhiteSpace(dataFolder))
        {
            // No framework data folder (should not happen on fw >= 2.x): keep using the old folder rather than guess one.
            warn("[PhotoStudio] no framework data folder — motions / poses stay in " + old);
            return new DataFolders(Path.Combine(old, "motions"), Path.Combine(old, "poses"), Task.CompletedTask);
        }
        var motions = Path.Combine(dataFolder, "motions");
        var poses = Path.Combine(dataFolder, "poses");
        var moved = Task.Run(() =>
        {
            try { DataFolderMigration.Run(old, new[] { ("motions", motions), ("poses", poses) }, RealFileOps.Instance, info, warn); }
            catch (Exception ex) { warn("[PhotoStudio] data folder move failed: " + ex.Message); }
        });
        return new DataFolders(motions, poses, moved);
    }
}

/// <summary>The file system calls <see cref="DataFolderMigration"/> makes — injected so the move is unit-testable.</summary>
internal interface IFileOps
{
    bool DirExists(string path);
    bool Exists(string path);   // a file OR a folder of that name
    IEnumerable<string> Entries(string dir);   // full paths of the direct children (files and folders)
    void Move(string from, string to);   // a file or a whole folder
    void CreateDir(string path);
    bool DeleteDirIfEmpty(string path);   // true = deleted
}

internal sealed class RealFileOps : IFileOps
{
    public static readonly RealFileOps Instance = new();
    public bool DirExists(string path) => Directory.Exists(path);
    public bool Exists(string path) => File.Exists(path) || Directory.Exists(path);
    public IEnumerable<string> Entries(string dir) => Directory.EnumerateFileSystemEntries(dir);

    public void Move(string from, string to)
    {
        // Same volume (both under <game>\stellar\plugindata) → a rename: song folders keep their song.json untouched.
        if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
    }

    public void CreateDir(string path) => Directory.CreateDirectory(path);

    public bool DeleteDirIfEmpty(string path)
    {
        if (!Directory.Exists(path)) return false;
        using (var e = Directory.EnumerateFileSystemEntries(path).GetEnumerator()) if (e.MoveNext()) return false;
        Directory.Delete(path, recursive: false);   // non-recursive: never deletes anything but an empty folder
        return true;
    }
}

/// <summary>The one-time move of Photo Studio's user folders out of <c>plugindata\photostudio\</c>. Per folder: every
/// direct entry (a song folder with its song.json, a loose file, a pose sub-folder) moves to the new folder under the
/// same name; a name the new folder already has is SKIPPED (left in the old folder, logged — never overwritten). Then
/// the old folder is deleted only if empty, and the old parent only if empty. A failing move is logged and the rest
/// carry on. Idempotent: once the old folder is gone it does nothing. Everything persisted stays valid after the move —
/// song.json keys are paths relative to the song folder, the config stores a song folder NAME / file names, and pose
/// favourites are relative to the poses folder.</summary>
internal static class DataFolderMigration
{
    internal readonly record struct Result(int Moved, int Skipped, int Failed);

    /// <summary>Moves <c>&lt;oldParent&gt;\&lt;sub&gt;</c> → each target. Returns one result per sub (zeros when its old
    /// folder doesn't exist).</summary>
    public static Result[] Run(string oldParent, IReadOnlyList<(string Sub, string Target)> folders, IFileOps fs,
        Action<string> info, Action<string> warn)
    {
        var results = new Result[folders.Count];
        if (!fs.DirExists(oldParent)) return results;
        for (int i = 0; i < folders.Count; i++)
        {
            var (sub, target) = folders[i];
            var from = Path.Combine(oldParent, sub);
            if (!fs.DirExists(from)) continue;
            results[i] = MoveOne(sub, from, target, fs, warn);
            var r = results[i];
            if (r.Moved + r.Skipped + r.Failed > 0)
                info($"[PhotoStudio] data folder move: {sub} {r.Moved} moved, {r.Skipped} skipped (exists)"
                     + (r.Failed > 0 ? $", {r.Failed} failed" : "") + " → " + target);
            TryDelete(from, fs, warn);
        }
        TryDelete(oldParent, fs, warn);
        return results;
    }

    private static Result MoveOne(string sub, string from, string target, IFileOps fs, Action<string> warn)
    {
        List<string> entries;
        try { entries = new List<string>(fs.Entries(from)); }
        catch (Exception ex) { warn($"[PhotoStudio] data folder move: can't list {from}: {ex.Message}"); return new Result(0, 0, 1); }
        if (entries.Count == 0) return default;
        try { fs.CreateDir(target); }
        catch (Exception ex) { warn($"[PhotoStudio] data folder move: can't create {target}: {ex.Message}"); return new Result(0, 0, entries.Count); }

        int moved = 0, skipped = 0, failed = 0;
        foreach (var src in entries)
        {
            var name = Path.GetFileName(src);
            var dst = Path.Combine(target, name);
            if (fs.Exists(dst))
            {
                skipped++;
                warn($"[PhotoStudio] data folder move: {sub}\\{name} already exists in the new folder — left in {from}");
                continue;
            }
            try { fs.Move(src, dst); moved++; }
            catch (Exception ex) { failed++; warn($"[PhotoStudio] data folder move: {sub}\\{name} failed: {ex.Message}"); }
        }
        return new Result(moved, skipped, failed);
    }

    private static void TryDelete(string dir, IFileOps fs, Action<string> warn)
    {
        try { fs.DeleteDirIfEmpty(dir); }
        catch (Exception ex) { warn($"[PhotoStudio] data folder move: can't remove empty {dir}: {ex.Message}"); }
    }
}
