using System;
using System.Collections.Generic;

namespace Stellar.PhotoStudio.Vmd;

// Partial body F frame: which way is UP (Retargeter.PartialFrame). The head-based up (mid(L_Arm_J,R_Arm_J)→Head_J) mixes
// two things: an FBX Z-up bind (rest lying flat, ~90° off +Y — must be corrected) and plain anatomy (the arachnocrab
// 08FCE6BC's head sits in FRONT of its claw roots: head-up 42° off +Y on a rest that is already Y-up — tilting by it
// pitched the whole dance 42°, "still weird" 11-30). Auto tells them apart by size. Picked live (`mppartial up`), no tuning.
internal enum PartialUp
{
    Auto,   // rig +Y when the head-based up is within PartialUpAutoDeg of +Y (anatomy tilt, ignored), else head-based
    Head,   // always head-based (the 3728145 behaviour)
    Y,      // always rig +Y
}

// Retargeter — the PARTIAL BODY pieces (split from Retarget.cs, 500-line cap): the F frame a hipless / standless rig's
// world deltas are conjugated by, and the arm chains it stance-aligns. The partial transfer itself lives in the ctor and
// Frame (Retarget.cs).
internal sealed partial class Retargeter
{
    // Partial body: F = the turn taking the rig's rest world frame onto the model frame — same construction as
    // GameRig.Upright (up onto +Y, then the left→right side squared onto +X about Y), but from the bones a hipless rig still
    // has. UP by the rule (PartialUp): head-based = mid(L_Arm_J,R_Arm_J)→Head_J; `auto` keeps rig +Y unless that is more
    // than PartialUpAutoDeg off +Y (a bind lying flat), and without Head_J has nothing to judge by → +Y. SIDE (yaw) =
    // L_Arm_J→R_Arm_J; q1 takes up onto +Y, so q1·side's XZ part IS the side projected onto the plane ⟂ up. false = no
    // frame (F = identity; the note says why).
    internal static bool PartialFrame(GameRig rig, PartialUp rule, out Q4 f, out string note)
    {
        f = Q4.Identity;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var wp = rig.RestWPos;
        int head = BoneMapping.FindGame(rig, "Head_J"), la = BoneMapping.FindGame(rig, "L_Arm_J"), ra = BoneMapping.FindGame(rig, "R_Arm_J");
        string mode = "up " + rule.ToString().ToLowerInvariant();
        if (la < 0 || ra < 0 || (head < 0 && rule == PartialUp.Head))
        {
            note = $"no frame ({mode}; missing:{(head < 0 ? " Head_J" : "")}{(la < 0 ? " L_Arm_J" : "")}{(ra < 0 ? " R_Arm_J" : "")}) — " +
                   "deltas applied in the rig's rest frame unchanged, no arm stance alignment";
            return false;
        }
        var yAxis = new V3(0, 1, 0);
        var side = wp[ra] - wp[la];
        V3 headUp = head >= 0 ? wp[head] - (wp[la] + wp[ra]) * 0.5 : yAxis;
        if (headUp.Len < 1e-6) headUp = yAxis;
        double tilt = Math.Acos(Math.Clamp(headUp.Norm().Y, -1.0, 1.0)) * (180.0 / Math.PI);   // head-based up vs rig +Y
        bool useY = rule == PartialUp.Y || (rule == PartialUp.Auto && (head < 0 || tilt <= PartialUpAutoDeg));
        string why = rule switch
        {
            PartialUp.Y => "rig +Y (forced)",
            PartialUp.Head => "head-based (forced)",
            _ when head < 0 => "rig +Y (no Head_J to judge by)",
            _ => useY ? $"rig +Y (head-based up {tilt.ToString("0.#", inv)}° ≤ {PartialUpAutoDeg.ToString("0", inv)}° = anatomy tilt, ignored)"
                      : $"head-based (head-based up {tilt.ToString("0.#", inv)}° > {PartialUpAutoDeg.ToString("0", inv)}° = bind lying flat, corrected)",
        };
        var up = useY ? yAxis : headUp;
        var q1 = useY ? Q4.Identity : Q4.FromTo(up, yAxis);
        var s = q1.Rotate(side);
        double flat = Math.Sqrt(s.X * s.X + s.Z * s.Z);
        if (side.Len < 1e-6 || flat < 1e-3 * side.Len)
        {
            note = $"no frame ({mode} → {why}; degenerate: up {Fv(up.Norm())} side {Fv(side.Norm())}) — deltas applied in the rig's rest frame unchanged, no arm stance alignment";
            return false;
        }
        // yaw about +Y taking (s.X, s.Z) onto +X: AxisAngle(Y, θ) maps x' = x·cosθ + z·sinθ, z' = −x·sinθ + z·cosθ → θ = atan2(z, x).
        // (Not FromTo: for a side pointing −X its 180° fallback axis can leave the XZ plane and flip up.)
        f = Q4.AxisAngle(yAxis, Math.Atan2(s.Z, s.X)) * q1;
        double deg = 2.0 * Math.Acos(Math.Min(1.0, Math.Abs(f.W))) * (180.0 / Math.PI);
        note = string.Format(inv,
            "F frame {0} → {1}; up {2} side {3} (rig rest; side = L_Arm_J→R_Arm_J ⟂ up) → F turns the rig {4:0.#}°",
            mode, why, Fv(up.Norm()), Fv(side.Norm()), deg);
        return true;
    }

    private static string Fv(V3 v) =>
        string.Format(System.Globalization.CultureInfo.InvariantCulture, "({0:0.00}, {1:0.00}, {2:0.00})", v.X, v.Y, v.Z);

    // Parents-first rig bones at/below L_Arm_J or R_Arm_J — the bones the partial path stance-aligns.
    private int[] ArmChains() => Chains("L_Arm_J", "R_Arm_J");

    // Parents-first rig bones at/below any of the named chain roots (missing ones skipped).
    private int[] Chains(params string[] roots)
    {
        var ri = Array.ConvertAll(roots, r => BoneMapping.FindGame(Rig, r));
        var outp = new List<int>();
        foreach (var gi in Rig.Order)
            foreach (var r in ri)
                if (r >= 0 && (gi == r || Rig.IsDescendant(gi, r))) { outp.Add(gi); break; }
        return outp.ToArray();
    }
}
