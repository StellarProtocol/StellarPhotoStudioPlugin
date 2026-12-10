using System;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Motion Studio Place mode — the pure anchor ⊕ offsets math (no game / Unity references, unit-tested).
//
// A copy has an ANCHOR = the spot + facing (yaw) where it was added, or where "To me" last put it. Its placement is four
// offsets measured in the anchor's OWN frame: Side along the anchor's right, Forward along its facing, Height along world
// up (metres), Turn = degrees of yaw added to the anchor facing. Unity is left-handed, Y up: a yaw ψ turns forward (0,0,1)
// toward +X, so forward(ψ) = (sin ψ, 0, cos ψ) and right(ψ) = (cos ψ, 0, −sin ψ) — the same convention as
// Quaternion.AngleAxis(ψ, up) and Q4.AxisAngle(up, ψ), so the yaw read back from a game rotation round-trips.
// The gizmo's red / blue arrows ARE these right / forward axes (user addendum 12-02: "X side" slider = X arrow), the green
// arrow is world up; only the free-drag point works on the ground plane and is converted back with ToOffsets.
//
// The CAMERA BASE (MotionStudio.CameraBase.cs) is the same anchor ⊕ offsets with ONE difference: its "X side" runs along
// the stage right AS THE MMD CAMERA SEES IT = anchor-local −X (the converter's yaw 180 maps MMD +X, the camera's right,
// onto local −X — the CAMERA panel's Side since 12-01). sideSign −1 flips the side axis, and the gizmo's red arrow is drawn
// on that flipped axis, so dragging X still moves only Side, in the arrow's direction. Forward stays the anchor's +Z.
// Side / Forward are along the UNTURNED anchor axes (like a copy); Turn spins the whole camera path about the BASE point:
// path(local) = base + yaw(anchorYaw + turn)·local (TurnedPath).
internal static class PlaceMath
{
    public const double SideMax = 50.0, FwdMax = 50.0, UpMax = 50.0, TurnMax = 180.0;   // copies: ±50 m on every axis (user 12-02)
    public const double SnapStepDeg = 15.0;   // Ctrl on the ring

    public static V3 Up => new(0, 1, 0);
    public static V3 Right(double yawDeg) { double r = yawDeg * Math.PI / 180.0; return new V3(Math.Cos(r), 0, -Math.Sin(r)); }
    public static V3 Forward(double yawDeg) { double r = yawDeg * Math.PI / 180.0; return new V3(Math.Sin(r), 0, Math.Cos(r)); }

    /// <summary>Side of the MMD camera base: the stage right seen from the camera = anchor-local −X.</summary>
    public const double CamSideSign = -1.0;

    /// <summary>The axis "X side" moves along: the anchor's right, flipped by <paramref name="sideSign"/> (−1 = camera base).</summary>
    public static V3 SideAxis(double yawDeg, double sideSign) => Right(yawDeg) * sideSign;

    /// <summary>World foot position of a copy: anchor + side·right + fwd·forward + up·Y (anchor frame).</summary>
    public static V3 World(V3 anchor, double anchorYaw, double side, double fwd, double up) =>
        anchor + Right(anchorYaw) * side + Forward(anchorYaw) * fwd + Up * up;

    /// <summary>World point with a signed side axis (camera base: sideSign = CamSideSign).</summary>
    public static V3 World(V3 anchor, double anchorYaw, double side, double fwd, double up, double sideSign) =>
        anchor + SideAxis(anchorYaw, sideSign) * side + Forward(anchorYaw) * fwd + Up * up;

    /// <summary>A camera-path point: <paramref name="local"/> (the camera's anchor-frame offset) turned by the anchor yaw +
    /// Turn about the BASE point — Turn pivots the whole path round the base, not round the world origin.</summary>
    public static V3 TurnedPath(V3 basePt, double anchorYaw, double turn, V3 local) => basePt + YawRot(anchorYaw + turn).Rotate(local);

    /// <summary>World facing (yaw degrees, wrapped) of a copy.</summary>
    public static double WorldYaw(double anchorYaw, double turn) => WrapDeg(anchorYaw + turn);

    /// <summary>A horizontal WORLD displacement split into the anchor's side / forward components (Y ignored).</summary>
    public static void ToOffsets(V3 worldDelta, double anchorYaw, out double side, out double fwd)
    {
        var flat = new V3(worldDelta.X, 0, worldDelta.Z);
        side = V3.Dot(flat, Right(anchorYaw));
        fwd = V3.Dot(flat, Forward(anchorYaw));
    }

    /// <summary>ToOffsets with a signed side axis (camera base).</summary>
    public static void ToOffsets(V3 worldDelta, double anchorYaw, double sideSign, out double side, out double fwd)
    {
        ToOffsets(worldDelta, anchorYaw, out side, out fwd);
        side *= sideSign;
    }

    /// <summary>The inverse of <see cref="World(V3,double,double,double,double)"/> + <see cref="WorldYaw"/>: the placement
    /// that puts a copy anchored at <paramref name="anchor"/> / <paramref name="anchorYaw"/> on <paramref name="world"/>,
    /// facing <paramref name="worldYaw"/> (Photo Studio's Sync position: the copy onto where the real player stands now).
    /// Side / forward along the anchor's right / forward, height = world Y difference, turn wrapped to (−180, 180].
    /// False when any axis would be beyond <paramref name="max"/> metres (the outputs are still the unclamped values).</summary>
    public static bool PlacementFor(V3 anchor, double anchorYaw, V3 world, double worldYaw, double max,
        out double side, out double fwd, out double up, out double turn)
    {
        var d = world - anchor;
        ToOffsets(d, anchorYaw, out side, out fwd);
        up = d.Y;
        turn = TurnFor(anchorYaw, worldYaw);
        return Math.Abs(side) <= max && Math.Abs(fwd) <= max && Math.Abs(up) <= max;
    }

    public static double ClampSide(double v) => Math.Clamp(v, -SideMax, SideMax);
    public static double ClampFwd(double v) => Math.Clamp(v, -FwdMax, FwdMax);
    public static double ClampUp(double v) => Math.Clamp(v, -UpMax, UpMax);
    public static double Clamp(double v, double max) => Math.Clamp(v, -max, max);

    /// <summary>Degrees wrapped into (−180, 180]; 180 stays 180, −180 becomes 180.</summary>
    public static double WrapDeg(double d)
    {
        d %= 360.0;
        if (d > 180.0) d -= 360.0;
        else if (d <= -180.0) d += 360.0;
        return d;
    }

    /// <summary>Nearest multiple of <paramref name="step"/>, wrapped.</summary>
    public static double SnapDeg(double d, double step = SnapStepDeg) =>
        step > 0 ? WrapDeg(Math.Round(d / step, MidpointRounding.AwayFromZero) * step) : WrapDeg(d);

    /// <summary>Yaw (degrees) of a rotation: where it turns forward (0,0,1), projected on the ground. A rotation that
    /// points straight up / down has no yaw → 0.</summary>
    public static double YawOf(Q4 q)
    {
        var f = q.Rotate(new V3(0, 0, 1));
        return Math.Abs(f.X) < 1e-9 && Math.Abs(f.Z) < 1e-9 ? 0.0 : Math.Atan2(f.X, f.Z) * 180.0 / Math.PI;
    }

    /// <summary>Yaw rotation (about world up) for a facing in degrees.</summary>
    public static Q4 YawRot(double yawDeg) => Q4.AxisAngle(Up, yawDeg * Math.PI / 180.0);

    /// <summary>Yaw (degrees) that faces from <paramref name="from"/> toward <paramref name="to"/> on the ground; false
    /// when they stand on the same spot (no direction).</summary>
    public static bool YawToward(V3 from, V3 to, out double yawDeg)
    {
        double dx = to.X - from.X, dz = to.Z - from.Z;
        yawDeg = 0;
        if (dx * dx + dz * dz < 1e-6) return false;
        yawDeg = Math.Atan2(dx, dz) * 180.0 / Math.PI;
        return true;
    }

    /// <summary>The Turn offset that makes a copy anchored at <paramref name="anchorYaw"/> face <paramref name="yawDeg"/>.</summary>
    public static double TurnFor(double anchorYaw, double yawDeg) => WrapDeg(yawDeg - anchorYaw);

    /// <summary>True when the offsets differ from the anchor (the card's move icon is lit). Sub-millimetre / sub-0.05°
    /// leftovers of a drag back count as zero.</summary>
    public static bool IsOffset(double side, double fwd, double up, double turn) =>
        Math.Abs(side) >= 5e-4 || Math.Abs(fwd) >= 5e-4 || Math.Abs(up) >= 5e-4 || Math.Abs(WrapDeg(turn)) >= 0.05;

    /// <summary>A placement change big enough to whip cloth (a jump, not a drag frame): ≥ 0.5 m or ≥ 45° at once.</summary>
    public static bool IsJump(V3 before, double yawBefore, V3 after, double yawAfter) =>
        (after - before).Len >= 0.5 || Math.Abs(WrapDeg(yawAfter - yawBefore)) >= 45.0;
}
