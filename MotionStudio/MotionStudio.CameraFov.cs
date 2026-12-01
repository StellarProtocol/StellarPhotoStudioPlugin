using System;
using System.Globalization;
using UnityEngine;

namespace Stellar.PhotoStudio;

// MMD camera — field of view check (user 2026-11-18: "might zoom in too much"). A VMD camera's fov is VERTICAL degrees.
// Unity's Camera.fieldOfView is ALSO vertical, whatever Camera.fieldOfViewAxis says (that axis only changes how the
// Inspector shows it), so a plain write matches MMD. Two things can still make the drawn view narrower/wider:
//   • usePhysicalProperties + a gateFit: the projection is fitted from sensorSize/focalLength to the screen, and when the
//     sensor aspect ≠ screen aspect the RENDERED vertical fov differs from fieldOfView (e.g. gate Horizontal on a screen
//     taller than the sensor);
//   • a custom projectionMatrix set by the game / a pipeline.
// Ground truth = the projection matrix: vertical fov drawn = 2·atan(1 / P[1,1]). At camera on we measure
//   k = tan(drawn/2) / tan(fieldOfView/2)
// (a pure ratio — the gate fit scales tan, so it holds for every fov at the same screen) and, with `fovfix on` (default),
// write 2·atan(tan(want/2) / k) so the DRAWN vertical fov equals the VMD's. k outside 0.5..2 is treated as a bad read (1).
// `mpcam fovscale <x>` multiplies the VMD fov (default 1, manual, not persisted — Rule 12) for tuning by eye.
// `mpcam status` prints axis, physical props, sensor / focal / gate, aspect, P[1,1], drawn vs written fov and k.
internal sealed partial class MotionStudio
{
    private double _mpCamFovScale = 1.0;
    private bool _mpCamFovFix = true;
    private double _mpCamFovK = 1.0;
    private string _mpCamFovKWhy = "not measured";

    // Fov to WRITE for this frame's VMD fov (per frame: two tan/atan, no allocation).
    private float MpCamFovOut(double vmdFov)
    {
        double want = Math.Clamp(vmdFov * _mpCamFovScale / _mpCamTuneZ, 1.0, 170.0);   // ÷ Camera tune zoom (.CameraTune.cs)
        if (!_mpCamFovFix || _mpCamFovK == 1.0) return (float)want;
        double t = Math.Tan(want * Math.PI / 360.0) / _mpCamFovK;
        return (float)Math.Clamp(Math.Atan(t) * 360.0 / Math.PI, 1.0, 170.0);
    }

    // Drawn vertical fov from the projection matrix (degrees); NaN = unreadable.
    private static double MpCamDrawnFov(Camera cam)
    {
        float m11 = cam.projectionMatrix.m11;
        return m11 > 1e-4f && float.IsFinite(m11) ? Math.Atan(1.0 / m11) * 360.0 / Math.PI : double.NaN;
    }

    // Camera on (before the first write): k from the game's current projection.
    private void MpCamMeasureFovK(Camera cam)
    {
        _mpCamFovK = 1.0;
        try
        {
            double drawn = MpCamDrawnFov(cam), set = cam.fieldOfView;
            if (double.IsNaN(drawn) || set <= 0.5) { _mpCamFovKWhy = "projection unreadable"; return; }
            double k = Math.Tan(drawn * Math.PI / 360.0) / Math.Tan(set * Math.PI / 360.0);
            if (k < 0.5 || k > 2.0) { _mpCamFovKWhy = $"k {k:0.###} out of range — ignored"; return; }
            _mpCamFovK = Math.Abs(k - 1.0) < 0.002 ? 1.0 : k;   // ≈1 → exact 1 (skip the per-frame math)
            _mpCamFovKWhy = $"drawn {drawn:0.##}° at fieldOfView {set:0.##}°";
        }
        catch (Exception ex) { _mpCamFovKWhy = "measure failed: " + ApMsg(ex); }
    }
}
