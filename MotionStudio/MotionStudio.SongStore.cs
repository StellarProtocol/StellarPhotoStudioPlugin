using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Stellar.PhotoStudio.Songs;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio — song.json persistence (Songs/SongDoc.cs has the schema). One in-memory SongDoc per song FOLDER, kept
// across refreshes (MsDocState): re-read from disk only when the file changed on disk since we last read / wrote it and
// nothing of ours is pending — so an edit made outside the game is picked up at the next Refresh, and our own pending
// write is never lost to a stale re-read.
// Writes: per-file fixes, Kind overrides, music / camera Offset and the camera tune mark the song dirty and are written
// ~0.5 s after the last change (sliders fire every drag frame); Save setup writes at once. Each write = serialise on the
// main thread (a few KB) → worker: temp file + replace, one write at a time (a lock) → mtime posted back. Flushed
// synchronously on dispose. A corrupt song.json is renamed song.json.bad (never overwritten) and the song starts fresh;
// one that can't even be renamed is read-only for the session (SongDoc.Load).
// One-time import: the old config name lists (T-pose / 60 FPS / 30 FPS) → the matching files' song.json entries.
internal sealed partial class MotionStudio
{
    private sealed class MsDocState
    {
        public string Path = "";
        public SongDoc Doc = new();
        public DateTime DiskMtime;   // song.json mtime when last read / written by us (missing file: the 1601 sentinel)
        public float SaveAt;         // > 0 = a write is due at this MpNow
        public int InFlight;         // writes queued on the worker
    }

    private const float MsSaveDelay = 0.5f;
    private readonly Dictionary<string, MsDocState> _msDocs = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _msWriteGate = new();

    private MsSong MsSongFor(SongFolder folder)
    {
        string path = folder.SongJsonPath;
        DateTime disk = SafeMtime(path);
        if (!_msDocs.TryGetValue(folder.Dir, out var st) || (st.SaveAt <= 0f && st.InFlight == 0 && disk != st.DiskMtime))
        {
            var doc = SongDoc.Load(path, out var note);
            if (note.Length > 0) _services.Log.Warning($"[MotionStudio] {path}: {note}");
            _msDocs[folder.Dir] = st = new MsDocState { Path = path, Doc = doc, DiskMtime = SafeMtime(path) };
        }
        return new MsSong { Folder = folder, D = st };
    }

    private static DateTime SafeMtime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); } catch { return DateTime.MinValue; }
    }

    // ── song.json → files (refresh) ───────────────────────────────────────────────────────────────────────────────
    private void MsApplyDoc(MsSong s)
    {
        var present = MsPresent(s);
        foreach (var f in s.Files) MsApplyEntry(s, f, present);
    }

    private static HashSet<string> MsPresent(MsSong s)
    {
        var p = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in s.Files) p.Add(f.Rel);
        return p;
    }

    // Name first, else size + fingerprint (a renamed file: the entry takes the new name → dirty).
    private void MsApplyEntry(MsSong s, MpFile f, HashSet<string> present)
    {
        bool byName = s.Doc.Files.Exists(e => e.Name.Equals(f.Rel, StringComparison.OrdinalIgnoreCase));
        var e = s.Doc.Find(f.Rel, f.Size, f.Sha1, present);
        if (e != null && !byName) MsSongDirty(s);   // renamed: written under the new name
        f.KindOverride = f.IsMusic ? null : KindOf(e?.Kind);
        if (f.IsMusic) return;
        var r = MpfRowFor(f);
        r.On = e?.Tpose == true;
        r.FpsOverride = e?.Fps is 30 or 60 ? e.Fps.Value : 0;
        f.MouthPct = MsMouthPctClamp(e?.MouthOpen ?? MouthCurve.MinPercent);   // MotionStudio.MouthPanel.cs
        f.MouthShift = Math.Clamp(e?.MouthShift ?? 0, -MsMouthShiftMax, MsMouthShiftMax);
    }

    // Scan landed (fingerprint known): fill the entry's fingerprint, or find a renamed file's entry by content.
    private void MsFileScanned(MpFile f)
    {
        var s = f.Song!;
        var e = s.Doc.Files.Find(x => x.Name.Equals(f.Rel, StringComparison.OrdinalIgnoreCase));
        if (e != null)
        {
            if (f.Sha1.Length > 0 && (e.Sha1 != f.Sha1 || e.Size != f.Size)) { e.Sha1 = f.Sha1; e.Size = f.Size; MsSongDirty(s); }
            return;
        }
        if (s.Doc.FindByContent(f.Size, f.Sha1, MsPresent(s)) != null) MsApplyEntry(s, f, MsPresent(s));
    }

    // ── files → song.json ─────────────────────────────────────────────────────────────────────────────────────────
    // A fix / Kind change on one file (Motion fixes row, card "Fix arms", MsSetKind).
    private void MsFileFixChanged(string path)
    {
        var f = MsFileByPath(path);
        if (f?.Song is not { } s) return;
        var e = s.Doc.Ensure(f.Rel, f.Size, f.Sha1, MsPresent(s));
        _mpfRows.TryGetValue(f.Path, out var r);
        e.Tpose = r?.On == true ? true : null;
        e.Fps = r != null && r.FpsOverride != 0 ? r.FpsOverride : null;
        e.Kind = KindName(f.KindOverride);
        e.MouthOpen = f.MouthPct != MouthCurve.MinPercent ? f.MouthPct : null;
        e.MouthShift = f.MouthShift != 0 ? f.MouthShift : null;
        s.Doc.Prune();
        MsSongDirty(s);
    }

    private void MsSongMusicChanged()
    {
        if (_msSong is not { } s) return;   // no song: live only
        s.Doc.Music.Offset = _mpOffset;
        MsSongDirty(s);
    }

    private void MsSongCameraChanged()
    {
        if (_msSong is not { } s) return;
        var c = s.Doc.Camera;
        c.Offset = Math.Round(_mpCamOffset / 30.0, 2);
        c.Height = Math.Round(_mpCamPl.Up, 3); c.Distance = _mpCamTuneD; c.Side = Math.Round(_mpCamPl.Side, 3); c.Zoom = _mpCamTuneZ;
        c.Forward = Math.Round(_mpCamPl.Fwd, 3); c.Turn = Math.Round(_mpCamPl.Turn, 1);   // camera base (gizmo drags are unrounded)
        MsSongDirty(s);
    }

    private void MsSongDirty(MsSong s) { if (!s.Doc.ReadOnly) s.D.SaveAt = MpNow + MsSaveDelay; }

    // 10 Hz tick (before its idle early-out): due writes.
    private void MsSongSaveTick()
    {
        if (_msDocs.Count == 0) return;
        foreach (var st in _msDocs.Values) if (st.SaveAt > 0f && MpNow >= st.SaveAt) MsWrite(st, sync: false);
    }

    private void MsFlushSongs()
    {
        foreach (var st in _msDocs.Values) if (st.SaveAt > 0f) MsWrite(st, sync: true);
    }

    private void MsWrite(MsDocState st, bool sync)
    {
        st.SaveAt = 0f;
        if (st.Doc.ReadOnly) return;
        string json = st.Doc.ToJson(), path = st.Path;
        if (sync)
        {
            try { lock (_msWriteGate) SongDoc.Save(path, json); st.DiskMtime = SafeMtime(path); }
            catch (Exception ex) { _services.Log.Warning($"[MotionStudio] {path}: write failed: {ex.Message}"); }
            return;
        }
        st.InFlight++;
        var fw = _services.Framework;
        var log = _services.Log;
        Task.Run(() =>
        {
            string err = "";
            DateTime mt = DateTime.MinValue;
            try { lock (_msWriteGate) { SongDoc.Save(path, json); mt = SafeMtime(path); } }
            catch (Exception ex) { err = ex.Message; }
            fw.Post(() =>
            {
                st.InFlight--;
                if (err.Length > 0) log.Warning($"[MotionStudio] {path}: write failed: {err}");
                else st.DiskMtime = mt;
            });
        });
    }

    // ── one-time import of the old config lists (Motion Player name lists) ───────────────────────────────────────
    // Matching names (file name without extension, any song) → their song.json entries; the imported names leave the
    // config lists, names with no file yet stay there for a later refresh.
    private void MsImportOldConfig()
    {
        var keys = new[] { MpfFilesKey, MpFps60Key, MpFps30Key };
        bool any = false;
        var lists = new List<string>[3];
        for (int k = 0; k < 3; k++)
        {
            lists[k] = new List<string>((_cfg.Get<string>(keys[k], "") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries));
            any |= lists[k].Count > 0;
        }
        if (!any) return;
        int moved = 0;
        for (int k = 0; k < 3; k++)
        {
            var left = new List<string>();
            foreach (var name in lists[k])
            {
                bool hit = false;
                foreach (var f in _msAll)
                {
                    if (f.IsMusic || !f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
                    var r = MpfRowFor(f);
                    if (k == 0) r.On = true; else r.FpsOverride = k == 1 ? 60 : 30;
                    f.Fps = MpFpsOf(f);
                    MsFileFixChanged(f.Path);
                    hit = true;
                }
                if (hit) moved++; else left.Add(name);
            }
            _cfg.Set<string>(keys[k], string.Join("|", left));
        }
        if (moved == 0) return;   // nothing matched: config untouched on disk
        _cfg.Save();
        _services.Log.Info($"[MotionStudio] imported {moved} old Motion fixes name(s) into song.json");
    }

    private static VmdKind? KindOf(string? s) => s?.ToLowerInvariant() switch
    {
        "dance" => VmdKind.Dance, "facelip" => VmdKind.FaceLip, "camera" => VmdKind.Camera, "music" => VmdKind.Music, _ => null,
    };

    private static string? KindName(VmdKind? k) => k switch
    {
        VmdKind.Dance => "dance", VmdKind.FaceLip => "facelip", VmdKind.Camera => "camera", VmdKind.Music => "music", _ => null,
    };
}
