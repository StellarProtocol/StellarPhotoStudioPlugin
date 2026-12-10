using System;
using Stellar.PhotoStudio.Vmd;
using Xunit;

namespace Stellar.PhotoStudio.Tests.MotionStudio;

// Place mode: anchor ⊕ offsets ↔ world, clamps, yaw wrap / snap, facing, and the gizmo's closest-point-on-axis math.
public sealed class PlaceMathTests
{
    private const double Eps = 1e-9;

    private static void Near(V3 want, V3 got, double eps = 1e-9)
    {
        Assert.Equal(want.X, got.X, eps);
        Assert.Equal(want.Y, got.Y, eps);
        Assert.Equal(want.Z, got.Z, eps);
    }

    [Fact]
    public void Yaw_axes_follow_unity_left_handed_convention()
    {
        Near(new V3(0, 0, 1), PlaceMath.Forward(0));
        Near(new V3(1, 0, 0), PlaceMath.Right(0));
        Near(new V3(1, 0, 0), PlaceMath.Forward(90));    // +90° turns forward toward +X
        Near(new V3(0, 0, -1), PlaceMath.Right(90));
        // the same rotation as Q4.AxisAngle(up, ψ) (= Quaternion.AngleAxis): forward / right are its images of +Z / +X
        var q = PlaceMath.YawRot(37);
        Near(q.Rotate(new V3(0, 0, 1)), PlaceMath.Forward(37), 1e-12);
        Near(q.Rotate(new V3(1, 0, 0)), PlaceMath.Right(37), 1e-12);
    }

    [Fact]
    public void Offsets_are_measured_in_the_anchor_frame()
    {
        var a = new V3(10, 2, -5);
        // anchor facing +X (yaw 90): Forward 2 m goes +X, Side 1 m goes −Z (its right), Height 0.5 goes up
        Near(new V3(12, 2.5, -6), PlaceMath.World(a, 90, side: 1, fwd: 2, up: 0.5));
        Near(a, PlaceMath.World(a, 123, 0, 0, 0));
        Assert.Equal(-90 + 45, PlaceMath.WorldYaw(-90, 45), 9);
    }

    [Theory]
    [InlineData(0, 1.2, -0.6)]
    [InlineData(90, -3, 4)]
    [InlineData(-135.5, 7.25, 0.01)]
    [InlineData(180, 0, -9)]
    public void Offsets_round_trip_through_a_world_delta(double yaw, double side, double fwd)
    {
        var a = new V3(1, 1, 1);
        var w = PlaceMath.World(a, yaw, side, fwd, 0.7);
        PlaceMath.ToOffsets(w - a, yaw, out double s, out double f);   // height ignored (ground plane)
        Assert.Equal(side, s, 9);
        Assert.Equal(fwd, f, 9);
    }

    [Fact]
    public void Clamps_hold_the_approved_ranges()
    {
        Assert.Equal(50, PlaceMath.ClampSide(52.5));
        Assert.Equal(-50, PlaceMath.ClampFwd(-50.01));
        Assert.Equal(50, PlaceMath.ClampUp(51));
        Assert.Equal(45.5, PlaceMath.ClampUp(45.5));
        Assert.Equal(-50, PlaceMath.ClampUp(-55));
        Assert.Equal(1.25, PlaceMath.ClampSide(1.25));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(180, 180)]
    [InlineData(-180, 180)]
    [InlineData(190, -170)]
    [InlineData(-190, 170)]
    [InlineData(725, 5)]
    [InlineData(-360, 0)]
    public void Turn_wraps_into_minus_180_to_180(double d, double want) => Assert.Equal(want, PlaceMath.WrapDeg(d), 9);

    [Theory]
    [InlineData(7.4, 0)]
    [InlineData(7.5, 15)]
    [InlineData(-22.6, -30)]
    [InlineData(44, 45)]
    [InlineData(173, 180)]
    [InlineData(-173, 180)]
    public void Ctrl_ring_snaps_to_15_degrees(double d, double want) => Assert.Equal(want, PlaceMath.SnapDeg(d), 9);

    [Theory]
    [InlineData(0)]
    [InlineData(45)]
    [InlineData(-120)]
    [InlineData(179.5)]
    public void Yaw_reads_back_from_its_rotation(double yaw) => Assert.Equal(yaw, PlaceMath.YawOf(PlaceMath.YawRot(yaw)), 9);

    [Fact]
    public void Face_me_turns_the_copy_toward_the_target()
    {
        Assert.True(PlaceMath.YawToward(new V3(0, 0, 0), new V3(5, 3, 0), out double y));
        Assert.Equal(90, y, 9);   // target at +X → yaw 90, height ignored
        Assert.False(PlaceMath.YawToward(new V3(1, 0, 1), new V3(1, 9, 1), out _));   // straight above: no direction
        Assert.Equal(-90, PlaceMath.TurnFor(anchorYaw: 180, yawDeg: 90), 9);
        Assert.Equal(180, PlaceMath.TurnFor(anchorYaw: 0, yawDeg: -180), 9);
    }

    [Fact]
    public void Lit_and_jump_thresholds()
    {
        Assert.False(PlaceMath.IsOffset(0, 0, 0, 0));
        Assert.False(PlaceMath.IsOffset(0.0001, -0.0001, 0, 360));
        Assert.True(PlaceMath.IsOffset(0, 0.01, 0, 0));
        Assert.True(PlaceMath.IsOffset(0, 0, 0, 1));
        var p = new V3(0, 0, 0);
        Assert.False(PlaceMath.IsJump(p, 0, new V3(0.05, 0, 0.05), 2));   // a drag frame
        Assert.True(PlaceMath.IsJump(p, 0, new V3(0.6, 0, 0), 0));        // To me / slider click
        Assert.True(PlaceMath.IsJump(p, 170, p, -170 + 40));              // 60° across the wrap
        Assert.False(PlaceMath.IsJump(p, 179, p, -179));                  // 2° across the wrap
    }

    [Fact]
    public void Arrow_drag_takes_the_closest_point_on_the_axis()
    {
        // axis = world X through (0,0,0); a ray straight down from (3, 5, 2) passes closest to x = 3
        Assert.True(GizmoMath.LineParam(new V3(0, 0, 0), new V3(1, 0, 0), new V3(3, 5, 2), new V3(0, -1, 0), out double t));
        Assert.Equal(3, t, 9);
        // oblique ray: o = (0, 2, -4) toward (1, 0, 0) on the line → closest point is exactly x = 1
        var dir = (new V3(1, 0, 0) - new V3(0, 2, -4)).Norm();
        Assert.True(GizmoMath.LineParam(new V3(0, 0, 0), new V3(1, 0, 0), new V3(0, 2, -4), dir, out t));
        Assert.Equal(1, t, 9);
        // a ray running along the line has no unique closest point
        Assert.False(GizmoMath.LineParam(new V3(0, 0, 0), new V3(1, 0, 0), new V3(-5, 0, 0), new V3(1, 0, 0), out _));
        // the closest point behind the ray origin is refused
        Assert.False(GizmoMath.LineParam(new V3(0, 0, 0), new V3(1, 0, 0), new V3(3, 5, 0), new V3(0, 1, 0), out _));
    }

    [Fact]
    public void Ground_plane_hit_and_ring_basis()
    {
        Assert.True(GizmoMath.RayPlane(new V3(0, 10, 0), new V3(0, -1, 1).Norm(), new V3(0, 1, 0), PlaceMath.Up, out var hit));
        Near(new V3(0, 1, 9), hit, 1e-9);
        Assert.False(GizmoMath.RayPlane(new V3(0, 10, 0), new V3(0, 1, 0), new V3(0, 1, 0), PlaceMath.Up, out _));
        GizmoMath.RingBasis(PlaceMath.Up, out var u, out var v);
        Assert.Equal(0, V3.Dot(u, PlaceMath.Up), 12);
        Assert.Equal(0, V3.Dot(v, PlaceMath.Up), 12);
        Assert.Equal(1, u.Len, 12);
        Assert.Equal(0, V3.Dot(u, v), 12);
    }

    [Fact]
    public void Projection_and_sweep_sign_of_the_turn_ring()
    {
        // camera at the origin looking down +Z (view = identity), 90° vertical FOV, 1000 × 1000 px:
        // VP rows 0/1/3 = (1,0,0,0) / (0,1,0,0) / (0,0,1,0) → screen = 500 + 500·x/z, 500 + 500·y/z
        var pr = new GizmoProj { M00 = 1, M11 = 1, M32 = 1, Fy = 1, Pw = 1000, Ph = 1000 };
        Assert.True(pr.Project(new V3(1, 0, 2), out double sx, out double sy, out double w));
        Assert.Equal(750, sx, 9); Assert.Equal(500, sy, 9); Assert.Equal(2, w, 9);
        Assert.False(pr.Project(new V3(0, 0, -1), out _, out _, out _));
        Assert.Equal(0.004, pr.MetresPerPx(2), 9);   // 2 m deep: 2 / (1 · 1000 · 0.5)
        // a ring about the VIEW axis (+Z, facing away from the camera): +θ about +Z turns +X toward +Y = CCW on screen
        Assert.Equal(1, GizmoMath.SweepSign(pr, new V3(0, 0, 5), new V3(0, 0, 1), 1.0));
        Assert.Equal(-1, GizmoMath.SweepSign(pr, new V3(0, 0, 5), new V3(0, 0, -1), 1.0));
        // edge-on ring (axis ⊥ view, a flat line on screen): the drag uses the screen TANGENT at the grabbed point instead —
        // at φ = 90° the point (1, 0, 5) moves toward the camera (−Z) → right on screen at 500 / z² = 20 px per radian
        Assert.True(GizmoMath.TangentPx(pr, new V3(0, 0, 5), new V3(0, 1, 0), 1.0, Math.PI / 2, out double tx, out double ty));
        Assert.Equal(20, tx, 1);
        Assert.Equal(0, ty, 9);
    }

    // ── camera base (MotionStudio.CameraBase.cs) ──────────────────────────────────────────────────────────────────
    [Fact]
    public void Camera_base_side_runs_along_anchor_local_minus_x()
    {
        var a = new V3(10, 2, -5);
        // anchor facing +Z: + Side goes −X (the stage right seen by the MMD camera), Forward +Z, Height up
        Near(new V3(9, 2.5, -3), PlaceMath.World(a, 0, side: 1, fwd: 2, up: 0.5, PlaceMath.CamSideSign));
        // the gizmo's red arrow (SideAxis) is that same direction, so dragging X moves Side positively along it
        Near(new V3(-1, 0, 0), PlaceMath.SideAxis(0, PlaceMath.CamSideSign));
        Near(new V3(0, 0, 1), PlaceMath.SideAxis(90, PlaceMath.CamSideSign));   // anchor facing +X: camera right = +Z
        // copies keep the unsigned axis
        Near(PlaceMath.World(a, 37, 1, 2, 3), PlaceMath.World(a, 37, 1, 2, 3, 1.0));
    }

    [Theory]
    [InlineData(0, 1.2, -0.6)]
    [InlineData(90, -3, 4)]
    [InlineData(-135.5, 4.25, 9.5)]
    public void Camera_base_offsets_round_trip_with_the_signed_side(double yaw, double side, double fwd)
    {
        var a = new V3(1, 1, 1);
        var w = PlaceMath.World(a, yaw, side, fwd, 0.7, PlaceMath.CamSideSign);
        PlaceMath.ToOffsets(w - a, yaw, PlaceMath.CamSideSign, out double s, out double f);
        Assert.Equal(side, s, 9);
        Assert.Equal(fwd, f, 9);
    }

    [Fact]
    public void Turn_spins_the_camera_path_about_the_base_point()
    {
        var b = new V3(5, 1, 5);
        Near(b, PlaceMath.TurnedPath(b, 30, 45, new V3(0, 0, 0)));   // the base itself never moves with Turn
        // anchor facing +Z, a camera 4 m in front (local +Z): Turn +90 swings it to +X of the BASE, not of the origin
        Near(new V3(9, 1, 5), PlaceMath.TurnedPath(b, 0, 90, new V3(0, 0, 4)));
        Near(new V3(5, 3, 1), PlaceMath.TurnedPath(b, 0, 180, new V3(0, 2, 4)));   // height untouched by the turn
        // Turn adds to the anchor yaw: anchor 90 + Turn −90 = no turn at all
        Near(new V3(5, 1, 9), PlaceMath.TurnedPath(b, 90, -90, new V3(0, 0, 4)));
        // the distance to the base is preserved for any turn
        var p = PlaceMath.TurnedPath(b, 12, 133, new V3(3, 0, -4));
        Assert.Equal(5, (p - b).Len, 9);
    }

    [Theory]
    [InlineData(0, 1.2, -3.4, 0.15, 75)]
    [InlineData(90, -7, 12.5, -2, -170)]
    [InlineData(-135, 49.9, -49.9, 0, 179)]
    [InlineData(178, 0, 0, 0, -45)]
    public void PlacementFor_round_trips_World(double anchorYaw, double side, double fwd, double up, double turn)
    {
        var a = new V3(-31, 104.5, 220);
        var world = PlaceMath.World(a, anchorYaw, side, fwd, up);
        var yaw = PlaceMath.WorldYaw(anchorYaw, turn);
        Assert.True(PlaceMath.PlacementFor(a, anchorYaw, world, yaw, 50, out var s, out var f, out var u, out var t));
        Assert.Equal(side, s, 9);
        Assert.Equal(fwd, f, 9);
        Assert.Equal(up, u, 9);
        Assert.Equal(turn, t, 9);
        Near(world, PlaceMath.World(a, anchorYaw, s, f, u));
    }

    [Fact]
    public void PlacementFor_turn_wraps_and_out_of_range_fails()
    {
        var a = new V3(0, 0, 0);
        // the real player faces 350° (entity yaws read [0, 360)), the anchor 10° → turn −20, not 340
        Assert.True(PlaceMath.PlacementFor(a, 10, a, 350, 50, out _, out _, out _, out var t));
        Assert.Equal(-20, t, 9);
        // anchor facing +X: a point 2 m along +X is 2 m forward, 0 side
        Assert.True(PlaceMath.PlacementFor(a, 90, new V3(2, 0, 0), 90, 50, out var s, out var f, out _, out _));
        Assert.Equal(0, s, 9);
        Assert.Equal(2, f, 9);
        // 60 m away on one axis, or 51 m up → beyond the ±50 m clamp
        Assert.False(PlaceMath.PlacementFor(a, 0, new V3(60, 0, 0), 0, 50, out _, out _, out _, out _));
        Assert.False(PlaceMath.PlacementFor(a, 0, new V3(0, 51, 0), 0, 50, out _, out _, out _, out _));
        // exactly on the limit still syncs
        Assert.True(PlaceMath.PlacementFor(a, 0, new V3(0, 0, 50), 0, 50, out _, out _, out _, out _));
    }

    [Fact]
    public void Per_target_clamp()
    {
        Assert.Equal(5, PlaceMath.Clamp(7, 5));
        Assert.Equal(-10, PlaceMath.Clamp(-12, 10));
        Assert.Equal(0.3, PlaceMath.Clamp(0.3, 5));
    }
}
