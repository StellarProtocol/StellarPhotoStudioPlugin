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
// Height and Side ARE the camera base's Y height / X side (_mpCamPl.Up / .Side, MotionStudio.CameraBase.cs — one value
// each, folded into the base point); the base adds Forward + Turn (Place popover only). Reset (panel) zeroes all of them.
//   Zoom      25–300 %  on the slider (typed 10–500 %): written fov = file fov / zoom (MpCamFovOut, MotionStudio.CameraFov.cs)
// Saved PER SONG in song.json "camera" (with the camera Offset) — written at once on change (debounced, MotionStudio.SongStore.cs);
// loaded when a song is selected (MsApplySongPrefs). No song selected → live only.
// Hot path: MpCamWorld → MpCamTuneApply reads four doubles + one quaternion rotate — no lookup, no allocation per frame.
internal sealed partial class MotionStudio
{
    // UI ranges (phase-2b sliders) and the clamps a typed value gets.
    internal const double MsCamHeightMax = 5.0, MsCamDistMax = 10.0, MsCamSideMax = 5.0;
    internal const double MsCamZoomSliderMin = 0.25, MsCamZoomSliderMax = 3.0, MsCamZoomMin = 0.10, MsCamZoomMax = 5.0;

    private double _mpCamTuneD, _mpCamTuneZ = 1.0;   // m, zoom factor (1 = the file's fov); Height / Side: _mpCamPl.Up / .Side
    private readonly MpText _mpCamTuneHText = new(), _mpCamTuneDText = new(), _mpCamTuneSText = new(), _mpCamTuneZText = new();

    private bool MpCamTuneDefault => _mpCamTuneD == 0 && _mpCamTuneZ == 1.0 && _mpCamPl.Up == 0 && _mpCamPl.Side == 0
                                     && _mpCamPl.Fwd == 0 && _mpCamPl.Turn == 0;

    private static double MpTuneH(double h) => Math.Round(Math.Clamp(h, -MsCamHeightMax, MsCamHeightMax), 2);
    private static double MpTuneD(double d) => Math.Round(Math.Clamp(d, -MsCamDistMax, MsCamDistMax), 2);
    private static double MpTuneS(double s) => Math.Round(Math.Clamp(s, -MsCamSideMax, MsCamSideMax), 2);
    private static double MpTuneF(double f) => Math.Round(Math.Clamp(double.IsFinite(f) ? f : 0, -MsCamFwdMax, MsCamFwdMax), 2);
    private static double MpTuneT(double t) => Math.Round(PlaceMath.WrapDeg(double.IsFinite(t) ? t : 0), 1);
    private static double MpTuneZ(double z) => Math.Round(Math.Clamp(double.IsFinite(z) ? z : 1.0, MsCamZoomMin, MsCamZoomMax), 2);

    /// <summary>Camera tune (slider, typed box, Reset, probe): clamp + snap (0.01 m, 1 %), applies from the next camera
    /// frame, saved into the selected song's song.json (debounced).</summary>
    internal void MsSetCameraTune(double height, double distance, double side, double zoom)
    {
        _mpCamPl.Up = MpTuneH(height); _mpCamTuneD = MpTuneD(distance); _mpCamPl.Side = MpTuneS(side); _mpCamTuneZ = MpTuneZ(zoom);
        MpCamBaseChanged();   // base point + song.json (MotionStudio.CameraBase.cs / .SongStore.cs)
        _plShDirty = true;    // the Place popover shows the panel's Height / Side at once
    }

    // Panel Reset (decision 12-02): everything this panel tunes AND the base's Forward / Turn — "the camera back as the file
    // has it". The Place popover's Reset only zeroes the four base values.
    internal void MsResetCameraTune()
    {
        _mpCamPl.Fwd = 0; _mpCamPl.Turn = 0;
        MsSetCameraTune(0, 0, 0, 1.0);
    }

    internal double MsCamHeight => _mpCamPl.Up;
    internal double MsCamDistance => _mpCamTuneD;
    internal double MsCamSide => _mpCamPl.Side;
    internal double MsCamZoom => _mpCamTuneZ;

    // Per frame (MpCamWorld): world position w of a camera whose world rotation is wq → − forward·distance (height and
    // side are already in the base point). Value-type math only.
    private V3 MpCamTuneApply(V3 w, Q4 wq)
    {
        if (_mpCamTuneD == 0) return w;
        var f = wq.Rotate(new V3(0, 0, 1));
        return new V3(w.X - f.X * _mpCamTuneD, w.Y - f.Y * _mpCamTuneD, w.Z - f.Z * _mpCamTuneD);
    }

    private string MpCamTuneHLabel() => MsSigned(_mpCamTuneHText, _mpCamPl.Up, " m");
    private string MpCamTuneDLabel() => MsSigned(_mpCamTuneDText, _mpCamTuneD, " m");
    private string MpCamTuneSLabel() => MsSigned(_mpCamTuneSText, _mpCamPl.Side, " m");

    private string MpCamTuneZLabel()
    {
        int k = (int)Math.Round(_mpCamTuneZ * 100);
        if (_mpCamTuneZText.Key != k) { _mpCamTuneZText.Key = k; _mpCamTuneZText.Text = k.ToString(CultureInfo.InvariantCulture) + " %"; }
        return _mpCamTuneZText.Text;
    }
}
