using System;
using System.Collections.Generic;
using System.IO;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio.Posing;

internal enum PoseFileKind { Vpd, Vmd }

/// <summary>One file of the POSE panel's "MMD files" list (approved prototype ps-mmd-pose.html).</summary>
internal sealed class PoseFile
{
    public const int Unread = 0, Unreadable = -1;

    public string Path = "";
    /// <summary>Relative to the poses folder, '/' separators — the ★ favourite key (stable across installs).</summary>
    public string Rel = "";
    /// <summary>The file name without its extension (the row text and the pose name).</summary>
    public string Name = "";
    /// <summary>The sub-folder it sits in, relative, '/' separators; "" = the poses folder itself (no group header).</summary>
    public string Group = "";
    public PoseFileKind Kind;
    public DateTime Mtime;
    public long Size;
    /// <summary><see cref="Unread"/> until the worker scan read it, <see cref="Unreadable"/> when it holds no body pose,
    /// 1 = a held pose (every .vpd; a one-frame .vmd), N = an animated .vmd of N frames (last bone key + 1).</summary>
    public int Frames;

    public bool Animated => Frames > 1;
    public bool Usable => Frames > 0;
}

/// <summary>A list row: a group header (<see cref="File"/> null) or a file.</summary>
internal readonly record struct PoseRow(PoseFile? File, string Header);

/// <summary>
/// The "MMD files" list: every .vmd / .vpd under the poses folder (sub-folders = groups), what each file holds (read on a
/// worker — <see cref="PeekFrames"/>), and the search / ★ view. PURE MANAGED (managed file I/O only; unit-tested).
/// </summary>
internal static class PoseFiles
{
    public static bool IsPoseFile(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        return ext.Equals(".vmd", StringComparison.OrdinalIgnoreCase) || ext.Equals(".vpd", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The folder listing (names, sizes, dates — no content read): the poses folder's own files first, then each
    /// sub-folder in name order; files by name inside each. Empty when the folder does not exist.</summary>
    public static List<PoseFile> List(string root)
    {
        var files = new List<PoseFile>();
        if (!Directory.Exists(root)) return files;
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            if (!IsPoseFile(path)) continue;
            var rel = System.IO.Path.GetRelativePath(root, path).Replace('\\', '/');
            int slash = rel.LastIndexOf('/');
            var info = new FileInfo(path);
            files.Add(new PoseFile
            {
                Path = path, Rel = rel, Group = slash < 0 ? "" : rel.Substring(0, slash),
                Name = System.IO.Path.GetFileNameWithoutExtension(path),
                Kind = path.EndsWith(".vpd", StringComparison.OrdinalIgnoreCase) ? PoseFileKind.Vpd : PoseFileKind.Vmd,
                Mtime = info.LastWriteTimeUtc, Size = info.Length,
            });
        }
        files.Sort(Compare);
        return files;
    }

    private static int Compare(PoseFile a, PoseFile b)
    {
        if (a.Group.Length == 0 != (b.Group.Length == 0)) return a.Group.Length == 0 ? -1 : 1;
        int g = string.Compare(a.Group, b.Group, StringComparison.OrdinalIgnoreCase);
        return g != 0 ? g : string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>WORKER THREAD: what the file holds — 1 for any readable .vpd, the frame count of a .vmd's body keys
    /// (last bone key + 1), or <see cref="PoseFile.Unreadable"/> (not a pose file, no body keys — a camera / face-only
    /// .vmd —, unreadable). Never throws.</summary>
    public static int PeekFrames(string path, PoseFileKind kind)
    {
        try
        {
            if (kind == PoseFileKind.Vpd) return VpdReader.Parse(File.ReadAllBytes(path)).Bones.Count > 0 ? 1 : PoseFile.Unreadable;
            var info = VmdPeek.Scan(path);
            return info.Kind != VmdKind.Bad && info.BoneKeys > 0 ? info.BoneLast + 1 : PoseFile.Unreadable;
        }
        catch (Exception) { return PoseFile.Unreadable; }
    }

    /// <summary>The list as shown: files whose name (or group) contains <paramref name="query"/> (case-insensitive), the
    /// poses folder's own files first, then one header row per sub-folder that still has a match (the folder path,
    /// upper-case — prototype "CUTE"). Inside each group ★ favourites come first, as in the game pose list.</summary>
    public static List<PoseRow> View(IReadOnlyList<PoseFile> files, string query, Func<string, bool> isFavourite)
    {
        var q = query.Trim();
        var rows = new List<PoseRow>();
        var fav = new List<PoseFile>();
        var rest = new List<PoseFile>();
        string? group = null;
        foreach (var f in files)
        {
            if (q.Length > 0 && f.Name.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0
                && f.Group.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
            if (group != f.Group)
            {
                Flush(rows, fav, rest);
                group = f.Group;
                if (group.Length > 0) rows.Add(new PoseRow(null, group.ToUpperInvariant()));
            }
            (isFavourite(f.Rel) ? fav : rest).Add(f);
        }
        Flush(rows, fav, rest);
        return rows;
    }

    private static void Flush(List<PoseRow> rows, List<PoseFile> fav, List<PoseFile> rest)
    {
        foreach (var f in fav) rows.Add(new PoseRow(f, ""));
        foreach (var f in rest) rows.Add(new PoseRow(f, ""));
        fav.Clear();
        rest.Clear();
    }

    /// <summary>The file-only count of a view (an empty search shows the no-match line, not a lone header).</summary>
    public static int FileCount(IReadOnlyList<PoseRow> rows)
    {
        int n = 0;
        foreach (var r in rows) if (r.File != null) n++;
        return n;
    }
}

/// <summary>Frame ↔ Moment for a pose file's clip. An animated .vmd of N frames is converted over frames 0…N−1, so the
/// clip's normalized time IS the Moment (0…1) and frame = round(Moment × (N − 1)); a held pose (N = 1) is converted over
/// 0…1 (two equal keys — a zero-length clip is avoided) and always shows normalized time 0. Play advances at MMD's 30 fps
/// and loops. PURE (unit-tested).</summary>
internal static class PoseFrames
{
    public const float Fps = 30f;

    public static int FrameOf(float moment, int frames) =>
        frames <= 1 ? 0 : (int)MathF.Round(Math.Clamp(moment, 0f, 1f) * (frames - 1));

    public static float MomentOf(int frame, int frames) =>
        frames <= 1 ? 0f : Math.Clamp(frame, 0, frames - 1) / (float)(frames - 1);

    /// <summary>The Moment snapped to a whole frame (a paused / scrubbed pose shows exactly the frame the readout names).</summary>
    public static float Snap(float moment, int frames) => MomentOf(FrameOf(moment, frames), frames);

    /// <summary>Playing: <paramref name="dt"/> s later at 30 fps, wrapping past the last frame back to the first.</summary>
    public static float Advance(float moment, float dt, int frames)
    {
        if (frames <= 1) return 0f;
        float m = Math.Clamp(moment, 0f, 1f) + dt * Fps / (frames - 1);
        if (m >= 1f) m -= MathF.Floor(m);
        return Math.Clamp(m, 0f, 1f);
    }

    /// <summary>The frame range to convert: (0, N − 1), or (0, 1) for a held pose.</summary>
    public static (int Start, int End) Range(int frames) => (0, Math.Max(1, frames - 1));
}
