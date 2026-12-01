using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio;

// Motion Studio — per-file "60 FPS" (approved addendum EXACT FRAME + 60 FPS chip, 2026-11-19). MMD counts 30 frames a
// second; some dance VMDs are authored at 60 (frame numbers twice as dense). The chip lives in the Motion fixes window
// (MOTION FILES list, MotionStudio.FixesWindow.cs) for motion AND camera files alike.
//
// Rule (manual, CLAUDE.md Rule 12 — no detection): default ON when the file name contains "60fps" (any case), else OFF;
// the user's click overrides and is remembered per file name. Only overrides are stored: `motionstudio_fps60_files`
// (forced 60) and `motionstudio_fps30_files` (a "60fps"-named file forced back to 30), names joined by '|'.
//
// Effect — fps only changes how THAT file's frame numbers map to seconds (frame k ↔ k/fps s); the group keeps ONE clock in
// seconds, so dancers, music and camera stay in step whatever mix of rates is on stage:
//   dancers  the converter bakes one key per file frame at 1/fps (VmdConvertInput.Fps); clip Start/Length → seconds by
//            the clip's own fps (MpClip.Fps); the cache key carries "|fps 60".
//   camera   camera frame = (shared absolute seconds + Offset) × the camera file's fps (_mpCamFps, Camera.cs).
//   PART     Start / End / longest run in REFERENCE frames: the rate of You's file (or the first dancer's, else 30) —
//            _mpRefFps. Each dancer converts the part mapped to its own frames (MpDancerPart). A reference change
//            rescales the part so it keeps its place in seconds.
//   PLAY     a group keeps the reference rate it started with (_mpGroupFps): MpPartLen, the Frame slider, the exact-frame
//            box ("f · 60 fps") and ‹ / › steps count in it. abs frame = _mpGroupStart + rel·fps = MMD's timeline.
// A toggle re-converts a motion through the Motion fixes queue (same as a T-pose toggle; dancers pick the new clip up at
// the next Play all) and applies to a camera file at once (no conversion).
internal sealed partial class MotionStudio
{
    private const string MpFps60Key = "motionstudio_fps60_files", MpFps30Key = "motionstudio_fps30_files";

    private int _mpRefFps = 30;     // PART units (You's / first dancer's file rate) — MpPartRecalc
    private int _mpGroupFps = 30;   // the group on stage (captured at Play all)

    // Rate shown next to the frame box: the group's while one is on stage, else what the next Play all would use.
    private int MpBoxFps => MpGroupActive ? _mpGroupFps : _mpRefFps;

    private static bool MpFps60ByName(string name) => name.Contains("60fps", StringComparison.OrdinalIgnoreCase);

    private void InitMpFps()
    {
        foreach (var n in (_cfg.Get<string>(MpFps60Key, "") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            MpfRowFor(n).FpsOverride = 60;
        foreach (var n in (_cfg.Get<string>(MpFps30Key, "") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
            MpfRowFor(n).FpsOverride = 30;
    }

    // Inside MpfSaveCfg, before its _cfg.Save().
    private void MpFpsWriteCfg()
    {
        var on = new List<string>();
        var off = new List<string>();
        foreach (var r in _mpfRows.Values)
        {
            if (r.FpsOverride == 60) on.Add(r.Name);
            else if (r.FpsOverride == 30) off.Add(r.Name);
        }
        on.Sort(StringComparer.OrdinalIgnoreCase);
        off.Sort(StringComparer.OrdinalIgnoreCase);
        _cfg.Set<string>(MpFps60Key, string.Join("|", on));
        _cfg.Set<string>(MpFps30Key, string.Join("|", off));
    }

    // Cold (listing, a toggle, a camera load): the rate of the file with this name (no extension).
    private int MpFpsOf(string name) =>
        _mpfRows.TryGetValue(name, out var r) && r.FpsOverride != 0 ? r.FpsOverride : MpFps60ByName(name) ? 60 : 30;

    // Window chip / probe. Stores an override only when it differs from the name rule (so a rename-free file follows it).
    private void MpfSetFps60(MpfRow r, bool on)
    {
        int want = on ? 60 : 30;
        if (MpFpsOf(r.Name) == want) return;
        r.FpsOverride = (MpFps60ByName(r.Name) ? 60 : 30) == want ? 0 : want;
        MpfSaveCfg();
        bool motion = false;
        foreach (var f in _mpFiles)
            if (f.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)) { MpSetFileFps(f, want); motion = true; }
        foreach (var f in _mpCamFiles)
            if (f.Name.Equals(r.Name, StringComparison.OrdinalIgnoreCase)) MpSetFileFps(f, want);
        MpCamFpsRefresh();          // the loaded camera follows at once (Camera.cs reads _mpCamFps per frame)
        MpRebuildMotionOptions();   // dropdown lengths follow the chip
        MpPartRecalc();             // longest dancer / reference rate may change
        MpStatusDirty();
        if (motion) MpfEnqueue(r);  // re-convert at the new rate (MotionStudio.Fixes.cs)
        else MpfApplied(r);         // camera: nothing to convert — the row flashes "✓ applied" now
    }

    private void MpSetFileFps(MpFile f, int fps)
    {
        f.Fps = fps;
        MpSetLast(f, f.Last);   // length text follows the chip
    }

    // Reference rate for the PART units: You's file, else the first dancer with a scanned motion, else 30.
    private int MpRefFpsNow()
    {
        for (int i = 0; i <= _mpCopyCount; i++)
            if (_mpDancers[i]?.Motion is { Last: > 0 } f) return f.Fps;
        return 30;
    }

    // A file's last frame in reference frames (rounded up, so the longest dancer is never cut short).
    private static int MpToRef(int frames, int fileFps, int refFps) =>
        fileFps == refFps ? frames : (int)MathF.Ceiling(frames * (float)refFps / fileFps);

    // Part (reference frames) → this file's frames.
    private static int MpFromRef(int frames, int fileFps, int refFps) =>
        fileFps == refFps ? frames : (int)MathF.Round(frames * (float)fileFps / refFps);
}
