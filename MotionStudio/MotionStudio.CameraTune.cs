using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// MMD camera — CAMERA TUNE state (addendum "CAMERA TUNE (option A, child window)", motion-player-APPROVED.md, user-approved
// 2026-11-19). Three manual offsets on top of the camera file (Rule 12: manual, defaults 0 / 0 / 100 %, never learned):
//   Height    ±0.5 m   world-up offset added to the camera position (raises / lowers the whole camera path)
//   Distance  ±1 m     along the camera's OWN view axis, + = back: eye −= forward·d (forward = the written rotation's +Z)
//   Zoom      70–130 % written fov = file fov / zoom (MpCamFovOut, MotionStudio.CameraFov.cs — composes with
//                      fovscale and the fovfix gate correction)
// ONE state shared by the Camera tune window (MotionStudio.CameraTuneWindow.cs) and the probe (`mpcam tune`).
// Saved PER CAMERA FILE (key = file name incl. .vmd, as _mpCamFile): config `motionstudio_camera_tune` =
// "name=h,d,zoom|…" (only non-default files; '|' can't occur in a Windows file name, '=' can → split on the LAST '=').
// Loaded when a camera track loads (MpCamLoadTrack → MpCamTuneLoad); written by the music/camera debounced save.
// Hot path: MpCamWorld / MpCamFovOut read three doubles — no lookup, no allocation per frame.
internal sealed partial class MotionStudio
{
    private const string MpCamTuneKey = "motionstudio_camera_tune";
    private const double MpCamTuneHMax = 0.5, MpCamTuneDMax = 1.0, MpCamTuneZMin = 0.7, MpCamTuneZMax = 1.3;

    private double _mpCamTuneH, _mpCamTuneD, _mpCamTuneZ = 1.0;   // metres, metres, zoom factor (1 = the file's fov)
    private readonly Dictionary<string, (double H, double D, double Z)> _mpCamTunes = new(StringComparer.OrdinalIgnoreCase);

    // Value labels, pre-built (the window's value Funcs index them; no per-refresh formatting). ASCII +/- like Offset.
    private static readonly string[] MpCamTuneHText = BuildMpTuneMetres(50), MpCamTuneDText = BuildMpTuneMetres(100);
    private static readonly string[] MpCamTuneZText = BuildMpTuneZoom();

    private static string[] BuildMpTuneMetres(int maxCm)
    {
        var a = new string[2 * maxCm + 1];
        for (int k = -maxCm; k <= maxCm; k++)
            a[k + maxCm] = (k > 0 ? "+" : k < 0 ? "-" : "") + (Math.Abs(k) / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + " m";
        return a;
    }

    private static string[] BuildMpTuneZoom()
    {
        var a = new string[61];
        for (int i = 0; i < a.Length; i++) a[i] = (70 + i).ToString(CultureInfo.InvariantCulture) + " %";
        return a;
    }

    private bool MpCamTuneDefault => _mpCamTuneH == 0 && _mpCamTuneD == 0 && _mpCamTuneZ == 1.0;

    // From InitMpCamUi (before any track load).
    private void InitMpCamTune()
    {
        var inv = CultureInfo.InvariantCulture;
        foreach (var e in (_cfg.Get<string>(MpCamTuneKey, "") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = e.LastIndexOf('=');
            if (eq <= 0) continue;
            var v = e.Substring(eq + 1).Split(',');
            if (v.Length != 3 ||
                !double.TryParse(v[0], NumberStyles.Float, inv, out var h) ||
                !double.TryParse(v[1], NumberStyles.Float, inv, out var d) ||
                !double.TryParse(v[2], NumberStyles.Float, inv, out var z)) continue;
            _mpCamTunes[e.Substring(0, eq)] = (MpTuneH(h), MpTuneD(d), MpTuneZ(z));
        }
    }

    // Inside MpCamWriteCfg (the shared debounced save).
    private void MpCamTuneWriteCfg()
    {
        var inv = CultureInfo.InvariantCulture;
        var names = new List<string>(_mpCamTunes.Keys);
        names.Sort(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();
        foreach (var n in names)
        {
            var t = _mpCamTunes[n];
            if (sb.Length > 0) sb.Append('|');
            sb.Append(n).Append('=').Append(t.H.ToString("0.##", inv)).Append(',')
              .Append(t.D.ToString("0.##", inv)).Append(',').Append(t.Z.ToString("0.##", inv));
        }
        _cfg.Set<string>(MpCamTuneKey, sb.ToString());
    }

    // Cold: a camera track loaded (MpCamLoadTrack) → that file's tune, or the defaults.
    private void MpCamTuneLoad()
    {
        if (_mpCamFile.Length > 0 && _mpCamTunes.TryGetValue(_mpCamFile, out var t))
        { _mpCamTuneH = t.H; _mpCamTuneD = t.D; _mpCamTuneZ = t.Z; }
        else { _mpCamTuneH = 0; _mpCamTuneD = 0; _mpCamTuneZ = 1.0; }
    }

    private static double MpTuneH(double h) => Math.Round(Math.Clamp(h, -MpCamTuneHMax, MpCamTuneHMax), 2);
    private static double MpTuneD(double d) => Math.Round(Math.Clamp(d, -MpCamTuneDMax, MpCamTuneDMax), 2);
    private static double MpTuneZ(double z) => Math.Round(Math.Clamp(z, MpCamTuneZMin, MpCamTuneZMax), 2);

    // Window slider / Reset / probe: clamp + snap (0.01 m, 1 %), remember for the loaded file (default → entry dropped),
    // debounced save. Applies from the next camera frame (the engine reads the fields).
    private void MpCamTuneSet(double h, double d, double z)
    {
        _mpCamTuneH = MpTuneH(h); _mpCamTuneD = MpTuneD(d); _mpCamTuneZ = MpTuneZ(z);
        if (_mpCamFile.Length == 0) return;   // nothing loaded: live only (the probe says so)
        if (MpCamTuneDefault) _mpCamTunes.Remove(_mpCamFile);
        else _mpCamTunes[_mpCamFile] = (_mpCamTuneH, _mpCamTuneD, _mpCamTuneZ);
        MpMusicCfgDirty();
    }

    private void MpCamTuneReset() => MpCamTuneSet(0, 0, 1.0);

    // Per frame (MpCamWorld): world position w of a camera whose world rotation is wq → + height (world up) − forward·dist.
    // Value-type math only.
    private V3 MpCamTuneApply(V3 w, Q4 wq)
    {
        if (_mpCamTuneH == 0 && _mpCamTuneD == 0) return w;
        var f = wq.Rotate(new V3(0, 0, 1));
        return new V3(w.X - f.X * _mpCamTuneD, w.Y + _mpCamTuneH - f.Y * _mpCamTuneD, w.Z - f.Z * _mpCamTuneD);
    }

    // ── window slider bindings (MotionStudio.CameraTuneWindow.cs) ─────────────────────────────────────────────
    private float MpCamTuneHGet() => (float)_mpCamTuneH;
    private void MpCamTuneHSet(float v) => MpCamTuneSet(v, _mpCamTuneD, _mpCamTuneZ);
    private float MpCamTuneDGet() => (float)_mpCamTuneD;
    private void MpCamTuneDSet(float v) => MpCamTuneSet(_mpCamTuneH, v, _mpCamTuneZ);
    private float MpCamTuneZGet() => (float)(_mpCamTuneZ * 100.0);
    private void MpCamTuneZSet(float v) => MpCamTuneSet(_mpCamTuneH, _mpCamTuneD, Math.Round(v) / 100.0);

    private string MpCamTuneHLabel() => MpCamTuneHText[Math.Clamp((int)Math.Round(_mpCamTuneH * 100) + 50, 0, 100)];
    private string MpCamTuneDLabel() => MpCamTuneDText[Math.Clamp((int)Math.Round(_mpCamTuneD * 100) + 100, 0, 200)];
    private string MpCamTuneZLabel() => MpCamTuneZText[Math.Clamp((int)Math.Round(_mpCamTuneZ * 100) - 70, 0, 60)];
}
