using System;

namespace Stellar.PhotoStudio.Vmd;

// T-pose HINT (Motion Studio redesign 2026-12-01): a FIXED rule that only shows a hint on the dancer card — it never
// switches the Motion fixes T-pose fix on by itself (CLAUDE.md Rule 12: the user decides).
//
// Measure = the ROTATION ANGLE of the FIRST 左腕 / 右腕 key (2·acos|w|), mean of the keyed sides; hint when > 75°.
// That is how far the motion swings the arm away from the MMD rest at its first key: an A-stance motion ≈45°, a motion
// authored on a model whose arms REST horizontal ≈90° (KB ECS-Animation-Rukhanka.md "T-pose source motions").
// Measured 2026-12-01 over 21 dance files (rotation angle, L/R):
//   standard   Babel 01 46.6/47.1 · Babel 02 36.9/49.7 · Radio Happy 38.4/38.3 · World is Mine 59.7/44.6 ·
//              AiScream C/R 52.1/59.8, L 39.1/60.2 · Caramel Pain 55.8/49.4 · Kyokiranbu 30.3/57.8 · bibbidiba 24.2/27.4
//   T-pose     Snow Halation ×9 73.9–106.0 (lowest mean: Umi 76.9) · shabon song 88.0/88.3
// ⚠️ NOT the arm's drop below horizontal (the first key of many T-pose files swings the arms FORWARD as much as down:
// Eli / Kotori read 44–49° "down" although they rotate 90–106°) and NOT composed with 肩 (shoulder keys made Babel 01
// read −53° on one side). The rotation angle alone separates the sets cleanly (max standard 60.2°, min T-pose mean 76.9°).
internal static class TposeRule
{
    public const double CutoffDeg = 75.0;

    /// <summary>Rotation angle (degrees, 0..180) of one arm's first key; NaN when the arm isn't keyed.</summary>
    public static double ArmAngleDeg(Q4? arm)
    {
        if (arm is not { } q) return double.NaN;
        return 2.0 * Math.Acos(Math.Min(1.0, Math.Abs(q.Norm().W))) * (180.0 / Math.PI);
    }

    /// <summary>Mean of the keyed arms (NaN = neither arm keyed).</summary>
    public static double MeanArmAngleDeg(VmdPeekInfo p)
    {
        double l = ArmAngleDeg(p.ArmL), r = ArmAngleDeg(p.ArmR);
        if (double.IsNaN(l)) return r;
        if (double.IsNaN(r)) return l;
        return (l + r) * 0.5;
    }

    public static bool LooksTpose(double meanDeg) => !double.IsNaN(meanDeg) && meanDeg > CutoffDeg;
}
