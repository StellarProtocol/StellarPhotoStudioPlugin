using System;
using Stellar.PhotoStudio.Vmd;

namespace Stellar.PhotoStudio;

// Place-mode gizmo math — a port of the Experiment Pose Editor's validated PoseGizmo / GizmoProj (fix/raid-perf d945382,
// in game `pe state projErr` = 0.00 px). Pure managed, allocation free, no game references (unit-tested).
//
// Arrow drag = the handle slides along a WORLD line L(t) = p0 + t·a (|a| = 1). Each tick takes the point of L closest to
// the pointer ray O + s·D (|D| = 1): with b = a·D, w0 = p0 − O, d = a·w0, e = D·w0,
//   t = (b·e − d) / (1 − b²)      (s = e + t·b ≥ 0: the point is in front of the camera)
// and the drag moves by (t − t_press)·a, so the grab point stays under the pointer along the line. 1 − b² → 0 when the
// line points into the screen — those arrows are hidden (ArrowHideCos, ~8°).
//
// Ring drag = rotation about a WORLD axis k through the pivot by θ. Screen sweep: θ = sign · Σ wrap(Δ atan2(mouse − pivot
// on screen)); `sign` is CALIBRATED at press by projecting a small world rotation of ring points (SweepSign) — that one
// test covers "axis toward / away from the camera" AND Unity's left-handed screen. A ring seen nearly edge-on
// (|k · view| < EdgeOnCos) has no usable sweep: it falls back to a TANGENT drag at the grabbed ring point.
internal static class GizmoMath
{
    public const int RingSegs = 32;
    public const double ArrowHideCos = 0.990;   // cos 8°: an arrow this close to the view direction hides
    public const double EdgeOnCos = 0.2;        // |axis · view| below this (~78°+) → tangent drag

    /// <summary>Line parameter t of the point on p0 + t·a closest to the ray o + s·dir (both directions unit). False =
    /// the line runs (nearly) along the ray, or the closest point is behind the ray origin.</summary>
    public static bool LineParam(V3 p0, V3 a, V3 o, V3 dir, out double t)
    {
        t = 0;
        double b = V3.Dot(a, dir), den = 1.0 - b * b;
        if (den < 1e-6) return false;
        var w0 = p0 - o;
        double d = V3.Dot(a, w0), e = V3.Dot(dir, w0);
        t = (b * e - d) / den;
        return e + t * b >= 0;
    }

    /// <summary>Ray o + s·dir against the plane through p with normal n; false = parallel or behind the origin.</summary>
    public static bool RayPlane(V3 o, V3 dir, V3 p, V3 n, out V3 hit)
    {
        hit = default;
        double den = V3.Dot(dir, n);
        if (Math.Abs(den) < 1e-9) return false;
        double s = V3.Dot(p - o, n) / den;
        if (s < 0) return false;
        hit = o + dir * s;
        return true;
    }

    /// <summary>Any unit vector perpendicular to k.</summary>
    public static V3 Perp(V3 k)
    {
        var c = Math.Abs(k.X) < 0.9 ? new V3(1, 0, 0) : new V3(0, 1, 0);
        return V3.Cross(c, k).Norm();
    }

    /// <summary>Unit u ⊥ k and v = k × u (ring frame).</summary>
    public static void RingBasis(V3 k, out V3 u, out V3 v)
    {
        u = Perp(k);
        v = V3.Cross(k, u);
    }

    public static V3 RingPoint(V3 pivot, V3 u, V3 v, double radius, double phi) =>
        pivot + (u * Math.Cos(phi) + v * Math.Sin(phi)) * radius;

    /// <summary>Segment i's middle angle on the ring (grab point of a ring hit).</summary>
    public static double SegPhi(int seg) => (seg + 0.5) * (2.0 * Math.PI / RingSegs);

    public static double WrapPi(double a)
    {
        a %= 2.0 * Math.PI;
        if (a > Math.PI) a -= 2.0 * Math.PI;
        else if (a <= -Math.PI) a += 2.0 * Math.PI;
        return a;
    }

    /// <summary>+1 / −1: the sign that turns a counter-clockwise SCREEN sweep around the pivot into a world angle about k;
    /// 0 = undecidable (ring edge-on, point behind the camera). Projects ring points and the same points turned +0.2 rad.</summary>
    public static int SweepSign(in GizmoProj pr, V3 pivot, V3 k, double radius)
    {
        RingBasis(k, out var u, out var v);
        if (!pr.Project(pivot, out double cx, out double cy, out _)) return 0;
        int votes = 0;
        for (int q = 0; q < 4; q++)   // four points round the ring: an ellipse's thin ends alone can mislead
        {
            double phi = q * Math.PI / 2;
            if (!pr.Project(RingPoint(pivot, u, v, radius, phi), out double x1, out double y1, out _)
                || !pr.Project(RingPoint(pivot, u, v, radius, phi + 0.2), out double x2, out double y2, out _)) continue;
            double d = WrapPi(Math.Atan2(y2 - cy, x2 - cx) - Math.Atan2(y1 - cy, x1 - cx));
            if (Math.Abs(d) > 1e-4) votes += d > 0 ? 1 : -1;
        }
        return Math.Sign(votes);
    }

    /// <summary>The ring's screen tangent at angle phi, px per radian (central difference). False = behind the camera.</summary>
    public static bool TangentPx(in GizmoProj pr, V3 pivot, V3 k, double radius, double phi, out double tx, out double ty)
    {
        tx = ty = 0;
        RingBasis(k, out var u, out var v);
        const double h = 0.05;
        if (!pr.Project(RingPoint(pivot, u, v, radius, phi - h), out double x1, out double y1, out _)
            || !pr.Project(RingPoint(pivot, u, v, radius, phi + h), out double x2, out double y2, out _)) return false;
        tx = (x2 - x1) / (2 * h); ty = (y2 - y1) / (2 * h);
        return true;
    }

    /// <summary>Squared distance (px²) from (px, py) to the segment (ax, ay)–(bx, by).</summary>
    public static float SegDist2(float px, float py, float ax, float ay, float bx, float by)
    {
        float dx = bx - ax, dy = by - ay, l2 = dx * dx + dy * dy;
        float t = l2 > 1e-6f ? Math.Clamp(((px - ax) * dx + (py - ay) * dy) / l2, 0f, 1f) : 0f;
        float ex = ax + t * dx - px, ey = ay + t * dy - py;
        return ex * ex + ey * ey;
    }
}

/// <summary>World → screen projection, the same numbers as Camera.WorldToScreenPoint (y-UP pixels): clip = VP·(p, 1),
/// x = rect.x + (clip.x / w · 0.5 + 0.5) · width. VP = projectionMatrix · worldToCameraMatrix (rows 0, 1, 3), filled once
/// per frame (two struct reads) so the gizmo's ~40 points cost no interop call each. Fy = projection m11.</summary>
internal struct GizmoProj
{
    public double M00, M01, M02, M03, M10, M11, M12, M13, M30, M31, M32, M33;
    public double Fy, Rx, Ry, Pw, Ph;

    public double FocalY => Fy * Ph * 0.5;

    public bool Project(V3 p, out double sx, out double sy, out double w)
    {
        w = M30 * p.X + M31 * p.Y + M32 * p.Z + M33;
        sx = sy = 0;
        if (w <= 0.05) return false;
        double x = M00 * p.X + M01 * p.Y + M02 * p.Z + M03, y = M10 * p.X + M11 * p.Y + M12 * p.Z + M13;
        sx = Rx + (x / w * 0.5 + 0.5) * Pw;
        sy = Ry + (y / w * 0.5 + 0.5) * Ph;
        return true;
    }

    /// <summary>World metres per screen pixel at clip depth w (perspective).</summary>
    public double MetresPerPx(double w) => FocalY > 1e-9 ? w / FocalY : 0.0;

    public bool SameAs(in GizmoProj o) =>
        M00 == o.M00 && M01 == o.M01 && M02 == o.M02 && M03 == o.M03 && M10 == o.M10 && M11 == o.M11 && M12 == o.M12 && M13 == o.M13
        && M30 == o.M30 && M31 == o.M31 && M32 == o.M32 && M33 == o.M33 && Fy == o.Fy && Rx == o.Rx && Ry == o.Ry && Pw == o.Pw && Ph == o.Ph;
}
