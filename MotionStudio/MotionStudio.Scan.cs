using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — the per-file content scan (worker). ONE streaming pass per file: VmdPeek reads the section counts +
// frame numbers + the first 左腕/右腕 keys through a hashing stream, which then drains the rest of the file so the SHA-1
// fingerprint covers every byte (music files: hash only). Managed I/O only — never a game API on the worker; every result
// is posted back on its own (IFramework.Post) so the lists fill in as it goes. Cached by path + mtime + size for the
// session (Plugin-Performance-Rules.md: no file I/O or hashing on the main thread).
internal sealed partial class MotionStudio
{
    private readonly Dictionary<string, (DateTime Mtime, long Size, VmdPeekInfo? Info, string Sha1)> _mpScanCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _msTposeLogged = new(StringComparer.OrdinalIgnoreCase);   // diagnostics: once per file

    // WORKER: kind + length + arm angle + fingerprint per file.
    private void MpScan(List<MpFile> files)
    {
        var fw = _services.Framework;
        var jobs = new List<(string Path, DateTime Mtime, long Size, bool Music)>(files.Count);
        foreach (var f in files) jobs.Add((f.Path, f.Mtime, f.Size, f.IsMusic));
        _msScanLeft += jobs.Count;   // auto refresh waits until these are back (MotionStudio.FolderWatch.cs)
        Task.Run(() =>
        {
            foreach (var (path, mtime, size, music) in jobs)
            {
                VmdPeekInfo? info = null;
                string sha1 = "";
                try { (info, sha1) = FileFingerprint.Scan(path, music); }
                catch (Exception ex) { info = music ? null : new VmdPeekInfo { Kind = VmdKind.Bad, Error = ex.Message }; }
                fw.Post(() => MpScanDone(path, mtime, size, info, sha1));
            }
        });
    }

    // MAIN THREAD (Post).
    private void MpScanDone(string path, DateTime mtime, long size, VmdPeekInfo? info, string sha1)
    {
        if (_msScanLeft > 0) _msScanLeft--;
        _mpScanCache[path] = (mtime, size, info, sha1);
        bool relist = false;
        foreach (var f in _msAll)
        {
            if (f.Mtime != mtime || !f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) continue;
            var before = MpListOf(f);
            MpApplyScan(f, info, sha1);
            if (f.Song != null) MsFileScanned(f);   // fingerprint → song.json entry (rename match), MotionStudio.SongStore.cs
            f.Fps = MpFpsOf(f);
            MpSetKindLast(f);
            if (MpListOf(f) != before) relist = true;
            if (f.Last == MpBad && MpAssigned(f)) MpFailBadFile(f);
            MsLogTpose(f);
        }
        if (relist) MpRelist();
        else MpRebuildMotionOptions();
        MpPartRecalc();
        MpStatusDirty();
    }

    // 0 = dancer list, 1 = camera list, 2 = music / not listed — a change re-lists.
    private static int MpListOf(MpFile f) => f.IsMusic || f.Kind == VmdKind.Music ? 2 : f.Kind == VmdKind.Camera ? 1 : 0;

    private static void MpApplyScan(MpFile f, VmdPeekInfo? info, string sha1)
    {
        f.Scanned = true;
        f.Sha1 = sha1;
        if (f.IsMusic) { f.Auto = VmdKind.Music; return; }
        f.Info = info;
        f.Auto = info?.Kind ?? VmdKind.Bad;
        f.ArmDeg = info != null && info.Kind == VmdKind.Dance ? TposeRule.MeanArmAngleDeg(info) : double.NaN;
    }

    // Diagnostics: every dance file's first-key arm angles, once per file per session — the data behind the 75° cutoff.
    private void MsLogTpose(MpFile f)
    {
        if (!MsDiag || f.Kind != VmdKind.Dance || f.Info == null || !_msTposeLogged.Add(f.Path)) return;
        var inv = CultureInfo.InvariantCulture;
        double l = TposeRule.ArmAngleDeg(f.Info.ArmL), r = TposeRule.ArmAngleDeg(f.Info.ArmR);
        MsInfo($"[MotionStudio] T-pose check {f.Song?.Folder.Name}/{f.Rel}: arms {l.ToString("0.0", inv)}/{r.ToString("0.0", inv)}°, " +
               $"mean {f.ArmDeg.ToString("0.0", inv)}° → {(TposeRule.LooksTpose(f.ArmDeg) ? "HINT (> 75°)" : "standard")}");
    }
}
