using System;
using System.Globalization;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// MMD camera — CAMERA TUNE state (Motion Studio redesign 2026-12-01; first approved as the CAMERA TUNE child window
// 2026-11-19). Four manual offsets on top of the camera file (Rule 12: manual, Reset = 0 / 0 / 0 / 100 %, never learned):
//   Height    ±5 m      world-up offset added to the camera position (raises / lowers the whole camera path)
//   Distance  ±10 m     along the camera's OWN view axis, + = back: eye −= forward·d (forward = the written rotation's +Z)
//   Side      ±5 m      NEW: shifts the whole path along the stage's RIGHT axis at the anchor — the right of a camera in
//                       front of the dancers looking at them (anchor · local −X: the converter's yaw 180 maps MMD +X, the
//                       MMD camera's right, onto local −X). A constant vector for the group, like Height's world up.
//   Zoom      25–300 %  on the slider (typed 10–500 %): written fov = file fov / zoom (MpCamFovOut, MotionStudio.CameraFov.cs)
// Saved PER SONG in song.json "camera" (with the camera Offset) — written at once on change (debounced, MotionStudio.SongStore.cs);
// loaded when a song is selected (MsApplySongPrefs). No song selected → live only.
// Hot path: MpCamWorld → MpCamTuneApply reads four doubles + one quaternion rotate — no lookup, no allocation per frame.
internal sealed partial class MotionStudio
{
    // UI ranges (phase-2b sliders) and the clamps a typed value gets.
    internal const double MsCamHeightMax = 5.0, MsCamDistMax = 10.0, MsCamSideMax = 5.0;
    internal const double MsCamZoomSliderMin = 0.25, MsCamZoomSliderMax = 3.0, MsCamZoomMin = 0.10, MsCamZoomMax = 5.0;

    private double _mpCamTuneH, _mpCamTuneD, _mpCamTuneS, _mpCamTuneZ = 1.0;   // m, m, m, zoom factor (1 = the file's fov)
    private readonly MpText _mpCamTuneHText = new(), _mpCamTuneDText = new(), _mpCamTuneSText = new(), _mpCamTuneZText = new();

    private bool MpCamTuneDefault => _mpCamTuneH == 0 && _mpCamTuneD == 0 && _mpCamTuneS == 0 && _mpCamTuneZ == 1.0;

    private static double MpTuneH(double h) => Math.Round(Math.Clamp(h, -MsCamHeightMax, MsCamHeightMax), 2);
    private static double MpTuneD(double d) => Math.Round(Math.Clamp(d, -MsCamDistMax, MsCamDistMax), 2);
    private static double MpTuneS(double s) => Math.Round(Math.Clamp(s, -MsCamSideMax, MsCamSideMax), 2);
    private static double MpTuneZ(double z) => Math.Round(Math.Clamp(double.IsFinite(z) ? z : 1.0, MsCamZoomMin, MsCamZoomMax), 2);

    /// <summary>Camera tune (slider, typed box, Reset, probe): clamp + snap (0.01 m, 1 %), applies from the next camera
    /// frame, saved into the selected song's song.json (debounced).</summary>
    internal void MsSetCameraTune(double height, double distance, double side, double zoom)
    {
        _mpCamTuneH = MpTuneH(height); _mpCamTuneD = MpTuneD(distance); _mpCamTuneS = MpTuneS(side); _mpCamTuneZ = MpTuneZ(zoom);
        MsSongCameraChanged();   // MotionStudio.SongStore.cs
    }

    internal void MsResetCameraTune() => MsSetCameraTune(0, 0, 0, 1.0);

    internal double MsCamHeight => _mpCamTuneH;
    internal double MsCamDistance => _mpCamTuneD;
    internal double MsCamSide => _mpCamTuneS;
    internal double MsCamZoom => _mpCamTuneZ;

    // Per frame (MpCamWorld): world position w of a camera whose world rotation is wq → + height (world up) + side (stage
    // right at the anchor) − forward·distance. Value-type math only.
    private V3 MpCamTuneApply(V3 w, Q4 wq)
    {
        if (_mpCamTuneH == 0 && _mpCamTuneD == 0 && _mpCamTuneS == 0) return w;
        var f = wq.Rotate(new V3(0, 0, 1));
        var r = _mpCamAnchorRot.Rotate(new V3(-1, 0, 0));   // pure yaw → horizontal
        return new V3(w.X - f.X * _mpCamTuneD + r.X * _mpCamTuneS,
                      w.Y + _mpCamTuneH - f.Y * _mpCamTuneD,
                      w.Z - f.Z * _mpCamTuneD + r.Z * _mpCamTuneS);
    }

    // ── Camera tune window bindings (MotionStudio.CameraTuneWindow.cs; removed with that window in phase 2b) ────────
    private float MpCamTuneHGet() => (float)_mpCamTuneH;
    private void MpCamTuneHSet(float v) => MsSetCameraTune(v, _mpCamTuneD, _mpCamTuneS, _mpCamTuneZ);
    private float MpCamTuneDGet() => (float)_mpCamTuneD;
    private void MpCamTuneDSet(float v) => MsSetCameraTune(_mpCamTuneH, v, _mpCamTuneS, _mpCamTuneZ);
    private float MpCamTuneSGet() => (float)_mpCamTuneS;
    private void MpCamTuneSSet(float v) => MsSetCameraTune(_mpCamTuneH, _mpCamTuneD, v, _mpCamTuneZ);
    private float MpCamTuneZGet() => (float)(_mpCamTuneZ * 100.0);
    private void MpCamTuneZSet(float v) => MsSetCameraTune(_mpCamTuneH, _mpCamTuneD, _mpCamTuneS, Math.Round(v) / 100.0);

    private string MpCamTuneHLabel() => MpMetres(_mpCamTuneHText, _mpCamTuneH);
    private string MpCamTuneDLabel() => MpMetres(_mpCamTuneDText, _mpCamTuneD);
    private string MpCamTuneSLabel() => MpMetres(_mpCamTuneSText, _mpCamTuneS);

    private string MpCamTuneZLabel()
    {
        int k = (int)Math.Round(_mpCamTuneZ * 100);
        if (_mpCamTuneZText.Key != k) { _mpCamTuneZText.Key = k; _mpCamTuneZText.Text = k.ToString(CultureInfo.InvariantCulture) + " %"; }
        return _mpCamTuneZText.Text;
    }

    // "+1.25 m" — rebuilt only when the centimetre value changes (ASCII +/- like Offset).
    private static string MpMetres(MpText t, double m)
    {
        int k = (int)Math.Round(m * 100);
        if (t.Key != k)
        {
            t.Key = k;
            t.Text = (k > 0 ? "+" : k < 0 ? "-" : "") + (Math.Abs(k) / 100.0).ToString("0.00", CultureInfo.InvariantCulture) + " m";
        }
        return t.Text;
    }
}
