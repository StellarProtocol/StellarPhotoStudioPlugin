using System;

namespace Stellar.PhotoStudio.Vmd;

// Vector / quaternion math for the VMD → clip converter — a 1:1 port of tools\vmd2clip\mathutil.py.
// DOUBLE precision on purpose: the Python reference (user-validated in-game) works in doubles and only rounds to float32
// when the blob is written, so doing the same keeps the C# output within ~1e-7 of it (parity test). Plain structs, no
// allocation. Conventions = Unity.Mathematics: quaternion (x, y, z, w), Hamilton product, rotate v = q v q⁻¹; MMD and
// Unity are both LEFT-handed Y-up, so the algebra is identical and only the facing differs (yaw 180°).
internal struct V3
{
    public double X, Y, Z;
    public V3(double x, double y, double z) { X = x; Y = y; Z = z; }
    public static readonly V3 Zero = default;

    public static V3 operator +(V3 a, V3 b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    public static V3 operator -(V3 a, V3 b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    public static V3 operator *(V3 a, double s) => new(a.X * s, a.Y * s, a.Z * s);
    public double this[int i] => i == 0 ? X : i == 1 ? Y : Z;
    public V3 MulC(V3 b) => new(X * b.X, Y * b.Y, Z * b.Z);
    public static double Dot(V3 a, V3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    public double Len => Math.Sqrt(Dot(this, this));

    public static V3 Cross(V3 a, V3 b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    public V3 Norm()
    {
        double n = Len;
        return n > 1e-12 ? new V3(X / n, Y / n, Z / n) : Zero;
    }
}

internal struct Q4
{
    public double X, Y, Z, W;
    public Q4(double x, double y, double z, double w) { X = x; Y = y; Z = z; W = w; }
    public static readonly Q4 Identity = new(0, 0, 0, 1);

    public double this[int i] => i == 0 ? X : i == 1 ? Y : i == 2 ? Z : W;

    public static Q4 operator *(Q4 a, Q4 b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    /// <summary>Inverse of a UNIT quaternion (= conjugate).</summary>
    public Q4 Inv() => new(-X, -Y, -Z, W);
    public Q4 Neg() => new(-X, -Y, -Z, -W);
    public static double Dot(Q4 a, Q4 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    public Q4 Norm()
    {
        double n = Math.Sqrt(Dot(this, this));
        return n > 1e-12 ? new Q4(X / n, Y / n, Z / n, W / n) : Identity;
    }

    /// <summary>Rotate v by this unit quaternion (expanded q v q⁻¹, same term order as mathutil.qrot).</summary>
    public V3 Rotate(V3 v)
    {
        double tx = 2.0 * (Y * v.Z - Z * v.Y);
        double ty = 2.0 * (Z * v.X - X * v.Z);
        double tz = 2.0 * (X * v.Y - Y * v.X);
        return new V3(v.X + W * tx + (Y * tz - Z * ty),
                      v.Y + W * ty + (Z * tx - X * tz),
                      v.Z + W * tz + (X * ty - Y * tx));
    }

    public static Q4 AxisAngle(V3 axis, double angle)
    {
        var ax = axis.Norm();
        double s = Math.Sin(angle * 0.5);
        return new Q4(ax.X * s, ax.Y * s, ax.Z * s, Math.Cos(angle * 0.5));
    }

    /// <summary>Shortest-arc rotation taking direction a onto direction b (no twist about the arc).</summary>
    public static Q4 FromTo(V3 a, V3 b)
    {
        a = a.Norm(); b = b.Norm();
        double d = V3.Dot(a, b);
        if (d > 1.0 - 1e-9) return Identity;
        if (d < -1.0 + 1e-9)   // opposite: any perpendicular axis
        {
            var perp = V3.Cross(a, new V3(1, 0, 0));
            if (perp.Len < 1e-6) perp = V3.Cross(a, new V3(0, 1, 0));
            return AxisAngle(perp, Math.PI);
        }
        var c = V3.Cross(a, b);
        return new Q4(c.X, c.Y, c.Z, 1.0 + d).Norm();
    }

    public static Q4 Slerp(Q4 a, Q4 b, double t)
    {
        double d = Dot(a, b);
        if (d < 0.0) { b = b.Neg(); d = -d; }
        if (d > 0.9995)
            return new Q4(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t, a.W + (b.W - a.W) * t).Norm();
        double th = Math.Acos(Math.Min(1.0, d));
        double s = Math.Sin(th);
        double wa = Math.Sin((1.0 - t) * th) / s, wb = Math.Sin(t * th) / s;
        return new Q4(a.X * wa + b.X * wb, a.Y * wa + b.Y * wb, a.Z * wa + b.Z * wb, a.W * wa + b.W * wb);
    }

    /// <summary>Euler (rx, ry, rz) for R = Rx·Ry·Rz (MMD IK limit convention, as in saba/MMD).</summary>
    public V3 ToEulerXyz()
    {
        double m02 = 2 * (X * Z + W * Y), m12 = 2 * (Y * Z - W * X), m22 = 1 - 2 * (X * X + Y * Y);
        double m01 = 2 * (X * Y - W * Z), m00 = 1 - 2 * (Y * Y + Z * Z);
        return new V3(Math.Atan2(-m12, m22), Math.Asin(Math.Max(-1.0, Math.Min(1.0, m02))), Math.Atan2(-m01, m00));
    }

    public static Q4 FromEulerXyz(double rx, double ry, double rz) =>
        AxisAngle(new V3(1, 0, 0), rx) * AxisAngle(new V3(0, 1, 0), ry) * AxisAngle(new V3(0, 0, 1), rz);
}

internal static class Facing
{
    public static Q4 Yaw(double deg) => Q4.AxisAngle(new V3(0, 1, 0), deg * (Math.PI / 180.0));   // = Python math.radians

    /// <summary>MMD space → game space: rotate by the facing yaw (180°: (x,y,z) → (−x,y,−z)).</summary>
    public static V3 ConvVec(V3 v, Q4 yaw) => yaw.Rotate(v);

    /// <summary>Conjugate a rotation into the yawed frame: yaw·q·yaw⁻¹.</summary>
    public static Q4 ConvQuat(Q4 q, Q4 yaw) => yaw * q * yaw.Inv();

    /// <summary>Python's float `%` (result takes the divisor's sign) — C# `%` truncates; the IK angle wrap needs floor.</summary>
    public static double PyMod(double a, double m)
    {
        double r = a % m;
        if (r != 0 && (r < 0) != (m < 0)) r += m;
        return r;
    }

    public static double WrapPi(double a) => PyMod(a + Math.PI, 2.0 * Math.PI) - Math.PI;
}
