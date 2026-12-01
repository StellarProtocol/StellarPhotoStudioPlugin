using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using Stellar.Abstractions.Domain;
using Stellar.Abstractions.Services;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — the .vmd files in <game>\stellar\plugindata\experiment\motions\ (created on first use), offered in every
// STAGE row's pill dropdown. The folder is listed on the main thread when the window opens (a directory listing, cold).
// Each file's length needs its last bone-key frame, which means streaming the whole bone section (111 bytes per key, MBs
// for a long dance), so that runs on a worker (VmdReader.PeekLastFrame: managed I/O only) and comes back through
// IFramework.Post. Results are cached by path + mtime + size, so a re-open rescans only new or changed files.
//
// Dropdown options: ONE shared list for all stage rows — "Stand still" + "<name>  <muted length>". The muted length is a
// rich-text <color> span (the framework's labels render uGUI/TMP rich text; DropdownElement options are plain strings,
// SDK 2.33), rebuilt only on a listing / scan change or a theme switch (MpThemeCheck) — never per refresh.
internal sealed partial class MotionStudio
{
    private sealed class MpFile
    {
        public string Path = "", Name = "";
        public DateTime Mtime;
        public long Size;
        public int Last = MpScanning;   // last bone-key frame; MpScanning while the worker reads it, MpBad if unreadable
        public int CamLast;             // camera file (Last == MpCameraFile): its last camera-key frame
        public int Fps = 30;            // frame rate (the Motion fixes "60 FPS" chip, MotionStudio.Fps.cs)
        public string LenText = "";     // muted length, built when Last arrives / the chip changes
    }

    private const int MpScanning = -2, MpBad = -1, MpCameraFile = -3;   // -3: camera keys, no bone keys (CAMERA section)
    private const string MpStandStill = "Stand still";

    private List<MpFile> _mpFiles = new();
    private readonly Dictionary<string, (DateTime Mtime, long Size, int Last, int CamLast)> _mpScanCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _mpMotionOptions = new() { MpStandStill };
    private ColorRgba _mpOptMuted;

    // <game>\stellar\plugindata\photostudio\motions — Photo Studio's own folder (never the Experiment plugin's), created on
    // first use (refresh / Open folder). The game root comes from the same resolver Plugin.cs uses for the screenshots.
    private static readonly Lazy<string> MpDirLazy = new(() =>
    {
        var asmDir = Path.GetDirectoryName(typeof(MotionStudio).Assembly.Location) ?? "";
        var root = GameRootLocator.Resolve(AppContext.BaseDirectory, asmDir, Directory.Exists).Path;
        return Path.Combine(root, "stellar", "plugindata", "photostudio", "motions");
    });
    private static string MpDir => MpDirLazy.Value;

    private MpFile? MpFileAt(int i) => i >= 0 && i < _mpFiles.Count ? _mpFiles[i] : null;

    // ── refresh ───────────────────────────────────────────────────────────────────────────────────────────────────
    private void MpRefresh()
    {
        if (_mpState == MpState.Loading) return;   // the queue points at these MpFile objects — re-list next open
        var list = new List<MpFile>();
        var scan = new List<MpFile>();
        var cams = new List<MpFile>();   // camera-only .vmd (known from the cache) → the CAMERA dropdown, never a dancer's
        try
        {
            Directory.CreateDirectory(MpDir);
            foreach (var p in Directory.GetFiles(MpDir, "*.vmd"))
            {
                // "*.vmd" also matches ".vmdx" etc. on Windows (8.3 pattern rule) — keep the exact extension only.
                if (!Path.GetExtension(p).Equals(".vmd", StringComparison.OrdinalIgnoreCase)) continue;
                var fi = new FileInfo(p);
                var f = new MpFile { Path = p, Name = Path.GetFileNameWithoutExtension(p), Mtime = fi.LastWriteTimeUtc, Size = fi.Length };
                f.Fps = MpFpsOf(f.Name);
                if (_mpScanCache.TryGetValue(p, out var c) && c.Mtime == f.Mtime && c.Size == f.Size)
                {
                    f.CamLast = c.CamLast;
                    MpSetLast(f, c.Last);
                    if (c.Last == MpCameraFile) { cams.Add(f); continue; }
                }
                else scan.Add(f);
                list.Add(f);   // not scanned yet = listed as a motion; a camera result moves it out (MpScanDone)
            }
        }
        catch (Exception ex) { _services.Log.Warning($"[MotionStudio] folder read failed: {ex.Message}"); }
        list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        _mpFiles = list;
        MpCamSetFiles(cams);       // CAMERA dropdown (MotionStudio.CameraPanel.cs)
        MpRemapMotions();          // each dancer keeps its file by path (MotionStudio.Stage.cs)
        MpRebuildMotionOptions();
        MpMusicRefresh();          // .wav/.mp3 listing (MotionStudio.Music.cs)
        MpStatusDirty();
        if (scan.Count > 0) MpScan(scan);
    }

    // WORKER: header + last frame per file; each result is posted back on its own so the rows fill in as it goes.
    private void MpScan(List<MpFile> files)
    {
        var fw = _services.Framework;
        var jobs = new List<(string Path, DateTime Mtime, long Size)>(files.Count);
        foreach (var f in files) jobs.Add((f.Path, f.Mtime, f.Size));
        Task.Run(() =>
        {
            foreach (var (path, mtime, size) in jobs)
            {
                int last, camLast = 0;
                try { last = VmdReader.PeekLastFrame(path, out bool cam); if (cam) { camLast = last; last = MpCameraFile; } }
                catch { last = MpBad; }
                fw.Post(() => MpScanDone(path, mtime, size, last, camLast));
            }
        });
    }

    // MAIN THREAD (Post).
    private void MpScanDone(string path, DateTime mtime, long size, int last, int camLast)
    {
        _mpScanCache[path] = (mtime, size, last, camLast);
        if (last == MpCameraFile) { MpCamFileFound(path, mtime, camLast); return; }   // .CameraPanel.cs: out of the dancer list
        foreach (var f in _mpFiles)
        {
            if (f.Mtime != mtime || !f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            MpSetLast(f, last);
            if (last == MpBad && MpAssigned(f)) MpFailBadFile(f);
        }
        MpRebuildMotionOptions();
        MpPartRecalc();
        MpStatusDirty();
    }

    private bool MpAssigned(MpFile f)
    {
        for (int i = 0; i <= _mpCopyCount; i++) if (_mpDancers[i]?.Motion == f) return true;
        return false;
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
        string hex = "<color=#" + Hex(_mpOptMuted) + ">";
        _mpMotionOptions.Clear();
        _mpMotionOptions.Add(MpStandStill);
        foreach (var f in _mpFiles)
            _mpMotionOptions.Add(f.LenText.Length == 0 ? f.Name : string.Concat(f.Name, "  ", hex, f.LenText, "</color>"));
    }

    // Window shown, 10 Hz: a theme switch re-tints the muted length spans (the list is rebuilt only then).
    private void MpThemeCheck() { if (!MutedColor().Equals(_mpOptMuted)) MpRebuildMotionOptions(); }

    private void MpOpenFolder()
    {
        try
        {
            Directory.CreateDirectory(MpDir);
            if (!FolderOpener.Open(MpDir)) _services.Log.Warning("[MotionStudio] open folder failed: " + MpDir);   // Explorer / winebrowser (PS)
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
