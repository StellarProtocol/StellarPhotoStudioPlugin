using System;
using System.Collections.Generic;
using System.Globalization;

namespace Stellar.PhotoStudio.Vmd;

// BEASTS ON FOUR LEGS (`mpbeast four`; default `stand` = the old behaviour, byte-identical clips). A beast = a rig with the
// FULL named body chain (stands up: GameRig.CanStandUp + HasLegChains) whose spine is horizontal — tier B Foxen 33042,
// boar 33036, Nappo 33410 (front legs = the L/R_Arm_J chain, NO fingers). The full path stands every such rig up on its
// hind legs (GameRig.Upright aligns hip→head with +Y); `four` keeps the rig's own horizontal pose instead.
//
// DETECTION (geometric; the window's Beast tag rule — body chain but no arms/hands/fingers, MpMonClassify — is only logged
// next to it for comparison). The refPose may be an FBX Z-up bind lying flat (player rig: body along −Z), so "up" can't be
// read off +Y blindly, and hip→head can't be the judge of itself. The LEGS are: legUp = mid(L_Foot_J, R_Foot_J)→Hip_J. UP
// follows the partial up rule (Retargeter.PartialUpAutoDeg): rig +Y when legUp is within 60° of +Y (a Y-up rest; leg
// anatomy tilt ignored), else legUp (bind lying flat, corrected). Beast ⇔ the Hip_J→Head_J rest direction is > SpineDeg
// (45°) off that up — more horizontal than vertical. Player rig: hip→head ≈ legUp (≈ 0°), never a beast.
//
// FRAME F (rig rest → model frame): up onto +Y, then FORWARD (Hip_J→Head_J projected onto the ground plane) onto +Z about
// Y — the facing the converter's MMD frame uses (character faces +Z). A rotation keeps handedness, so a correctly named
// rig's L_ side lands on −X; the note logs the side check (R_UpLeg_J − L_UpLeg_J along +X) to catch a mirrored rig.
internal sealed class BeastInfo
{
    public Q4 F;
    public V3 Up, Forward;     // rig rest frame: the up F takes onto +Y, the forward it takes onto +Z
    public double SpineDeg;    // Hip_J→Head_J vs Up
    public bool UpFromLegs;    // the bind lay flat → up = legUp (else rig +Y)
    public bool TagBeast;      // the window's tag rule (no arms / hands / fingers) — logged for comparison only
    public string Note = "";
}

internal static class BeastPose
{
    public const double SpineDeg = 45.0;

    private static readonly string[] TagArms = { "L_Arm_J", "R_Arm_J", "L_ForeArm_J", "R_ForeArm_J", "L_Hand_J", "R_Hand_J" };
    private static readonly string[] TagFingers = { "Thumb", "Index", "Middle", "Ring", "Pinky" };

    /// <summary>The beast frame, or null = not a beast (no full body chain / legs, or the spine is within SpineDeg of up).
    /// Cold: a handful of rest positions.</summary>
    public static BeastInfo? Detect(GameRig rig, string hipName)
    {
        int hi = rig.Find(hipName), head = rig.Find("Head_J"), lf = rig.Find("L_Foot_J"), rf = rig.Find("R_Foot_J");
        if (hi < 0 || head < 0 || lf < 0 || rf < 0 || !rig.CanStandUp(hipName) || !rig.HasLegChains()) return null;
        var wp = rig.RestWPos;
        var y = new V3(0, 1, 0);
        var legUp = wp[hi] - (wp[lf] + wp[rf]) * 0.5;
        var spine = wp[head] - wp[hi];
        if (legUp.Len < 1e-6 || spine.Len < 1e-6) return null;
        double legDeg = Deg(legUp, y);
        bool fromLegs = legDeg > Retargeter.PartialUpAutoDeg;
        var up = fromLegs ? legUp.Norm() : y;
        double spineDeg = Deg(spine, up);
        if (spineDeg <= SpineDeg) return null;
        var q1 = fromLegs ? Q4.FromTo(up, y) : Q4.Identity;
        var s = q1.Rotate(spine);
        if (Math.Sqrt(s.X * s.X + s.Z * s.Z) < 1e-3 * spine.Len) return null;   // spine straight down: no forward
        // yaw about +Y taking (s.X, s.Z) onto +Z: AxisAngle(Y, θ) maps x' = x·cosθ + z·sinθ → 0 at θ = atan2(−x, z).
        var f = Q4.AxisAngle(y, Math.Atan2(-s.X, s.Z)) * q1;
        var inv = CultureInfo.InvariantCulture;
        int lu = rig.Find("L_UpLeg_J"), ru = rig.Find("R_UpLeg_J");
        double sideX = f.Rotate(wp[ru] - wp[lu]).X;
        var b = new BeastInfo
        {
            F = f, Up = up, Forward = (spine - up * V3.Dot(spine, up)).Norm(), SpineDeg = spineDeg, UpFromLegs = fromLegs,
            TagBeast = TagRule(rig),
        };
        double turn = 2.0 * Math.Acos(Math.Min(1.0, Math.Abs(f.W))) * (180.0 / Math.PI);
        b.Note = string.Format(inv,
            "beast: Hip_J→Head_J {0:0.#}° off up (> {1:0}°; window tag rule says {2}); up {3} = {4}, forward {5} (Hip_J→Head_J on the ground) → F turns the rig {6:0.#}°; side {7}",
            spineDeg, SpineDeg, b.TagBeast ? "Beast" : "Dances (disagrees)", Fv(up),
            fromLegs ? string.Format(inv, "legs (feet→hip {0:0.#}° off +Y = bind lying flat, corrected)", legDeg)
                     : string.Format(inv, "rig +Y (feet→hip {0:0.#}° off +Y)", legDeg),
            Fv(b.Forward), turn, sideX > 0 ? "ok (R_UpLeg_J on +X)" : "MIRRORED (R_UpLeg_J on −X)");
        return b;
    }

    // The window's Beast rule (MpMonClassify, by name here): any arm / hand / finger bone missing.
    private static bool TagRule(GameRig rig)
    {
        foreach (var n in TagArms) if (rig.Find(n) < 0) return true;
        foreach (var s in new[] { "L_", "R_" })
            foreach (var fn in TagFingers)
                for (int k = 1; k <= 3; k++)
                    if (rig.Find(s + fn + k.ToString(CultureInfo.InvariantCulture) + "_J") < 0) return true;
        return false;
    }

    private static double Deg(V3 a, V3 b) => Math.Acos(Math.Clamp(V3.Dot(a.Norm(), b.Norm()), -1.0, 1.0)) * (180.0 / Math.PI);

    internal static string Fv(V3 v) =>
        string.Format(CultureInfo.InvariantCulture, "({0:0.00}, {1:0.00}, {2:0.00})", v.X, v.Y, v.Z);
}

// Retargeter side of `four` (Retarget.cs ctor + Frame). The transfer is the partial world delta WITHOUT the F⁻¹ back into
// the rig rest frame — the result IS the model frame (Y-up, faces +Z), so a lying-flat bind comes out standing on its feet:
//   W(g) = D(m)·Align(g)·F·gameRestWorld(g)
// Align = the full path's direction FromTo (in F) for the LIMB chains only — MMD legs → hind legs (L/R_UpLeg_J chain), MMD
// arms → front legs (L/R_Arm_J chain) — so a dancer standing (legs down, arms hanging) = the beast standing on four legs.
// Spine / neck / head / clavicles take the MMD delta from the beast's own horizontal rest (no Align: aligning the spine to
// the MMD's vertical one IS the stand-up). The HIP turns by the twist about +Y of D(下半身) only (yaw/twist of the dance; no
// pitch/roll, so the body never tips upright) and translates by the dance's VERTICAL bob only: hip world = (F·hip rest X,
// h + bob·s, F·hip rest Z), h = the hind legs' straight height in the MMD stance (hip→UpLeg drop + each leg segment's game
// length along its MMD rest direction, toe included), s = h / the MMD model's own hip height over its toe (same formula), mean
// of both legs. Horizontal travel is dropped (per the design: bob + twist only).
internal sealed partial class Retargeter
{
    private readonly bool _four;
    private V3 _fourHip;        // beast four: hip world position at the dance's rest (model frame)
    private double _fourScale;  // game m per MMD unit for the vertical bob

    // Twist of q about +Y (swing-twist): the yaw part only.
    private static Q4 TwistY(Q4 q)
    {
        double l = Math.Sqrt(q.Y * q.Y + q.W * q.W);
        return l < 1e-9 ? Q4.Identity : new Q4(0, q.Y / l, 0, q.W / l);
    }

    private int[] LimbChains() => Chains("L_Arm_J", "R_Arm_J", "L_UpLeg_J", "R_UpLeg_J");

    private void FourHip(BoneMapping mapping, Dictionary<string, int> byKey, V3[] gpos, V3[] mpos)
    {
        var inv = CultureInfo.InvariantCulture;
        var hip = gpos[HipG];
        double hg = 0, hm = 0;
        int n = 0;
        foreach (var s in new[] { "L_", "R_" })
        {
            int[] g = { Rig.Find(s + "UpLeg_J"), Rig.Find(s + "Leg_J"), Rig.Find(s + "Foot_J"), Rig.Find(s + "Toe_J") };
            if (g[0] < 0 || g[1] < 0 || g[2] < 0 || !Map.TryGetValue(g[0], out var m0) || !Map.TryGetValue(g[1], out var m1) ||
                !Map.TryGetValue(g[2], out var m2)) continue;
            int m3 = mapping.Aim.TryGetValue(s + "Foot_J", out var aim) && byKey.TryGetValue(MmdNames.Norm(aim.Mmd), out var t) ? t : -1;
            int[] m = { m0, m1, m2, m3 };
            double h = hip.Y - gpos[g[0]].Y;
            for (int k = 0; k < 3; k++)
            {
                if (g[k + 1] < 0 || m[k + 1] < 0) break;   // no toe on either side: the ankle is the floor
                var md = mpos[m[k + 1]] - mpos[m[k]];
                if (md.Len < 1e-9) continue;
                h += (gpos[g[k + 1]] - gpos[g[k]]).Len * -md.Norm().Y;
            }
            int floorM = g[3] >= 0 && m3 >= 0 ? m3 : m2;
            hg += h;
            hm += mpos[HipM].Y - mpos[floorM].Y;
            n++;
        }
        if (n > 0 && hg > 1e-3 && hm > 1e-3)
        {
            hg /= n; hm /= n;
            _fourScale = hg / hm;
            _fourHip = new V3(hip.X, hg, hip.Z);
            Notes.Add(string.Format(inv, "beast four: hip at ({0:0.000}, {1:0.000}, {2:0.000}) m = straight hind legs in the MMD stance " +
                "(MMD hip {3:0.00} u over its toe) → vertical bob {4:0.0000} m/unit; hip turns about up only, no horizontal travel",
                _fourHip.X, _fourHip.Y, _fourHip.Z, hm, _fourScale));
            return;
        }
        // Legs not measurable (shouldn't happen: Detect requires both leg chains): lowest limb bone on the floor, leg ratio.
        double lo = double.PositiveInfinity;
        foreach (var gi in LimbChains()) lo = Math.Min(lo, gpos[gi].Y);
        if (double.IsInfinity(lo)) lo = 0;
        _fourScale = Scale;
        _fourHip = new V3(hip.X, hip.Y - lo, hip.Z);
        Notes.Add(string.Format(inv, "beast four: hind legs not measurable — hip at rest height over the lowest limb bone ({0:0.000} m), bob {1:0.0000} m/unit",
            _fourHip.Y, _fourScale));
    }
}
