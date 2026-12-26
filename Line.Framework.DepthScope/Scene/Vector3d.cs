using System.Numerics;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 双精度三维向量。Scope 内部的坐标（位置 / 旋转 / 射线 / 命中点 / 包围盒）都用它存储，
/// 大坐标下不会像 float 那样抖动；到 GPU 边界才转成 float。
/// </summary>
public struct Vector3d : IEquatable<Vector3d>
{
    public double X;
    public double Y;
    public double Z;

    public Vector3d(double x, double y, double z)
    {
        X = x;
        Y = y;
        Z = z;
    }

    public static readonly Vector3d Zero = new(0d, 0d, 0d);
    public static readonly Vector3d One = new(1d, 1d, 1d);
    public static readonly Vector3d UnitX = new(1d, 0d, 0d);
    public static readonly Vector3d UnitY = new(0d, 1d, 0d);
    public static readonly Vector3d UnitZ = new(0d, 0d, 1d);

    public double LengthSquared() => X * X + Y * Y + Z * Z;

    public double Length() => Math.Sqrt(LengthSquared());

    public Vector3d Normalized()
    {
        double len = Length();
        return len > 1e-12 ? new Vector3d(X / len, Y / len, Z / len) : Zero;
    }

    public static double Dot(Vector3d a, Vector3d b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

    public static Vector3d Cross(Vector3d a, Vector3d b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

    /// <summary>点变换（按行向量约定：v × M，w = 1）。</summary>
    public static Vector3d Transform(Vector3d p, in Matrix4x4d m) =>
        new(
            p.X * m.M11 + p.Y * m.M21 + p.Z * m.M31 + m.M41,
            p.X * m.M12 + p.Y * m.M22 + p.Z * m.M32 + m.M42,
            p.X * m.M13 + p.Y * m.M23 + p.Z * m.M33 + m.M43
        );

    /// <summary>方向变换（w = 0，不受平移影响）。</summary>
    public static Vector3d TransformNormal(Vector3d n, in Matrix4x4d m) =>
        new(
            n.X * m.M11 + n.Y * m.M21 + n.Z * m.M31,
            n.X * m.M12 + n.Y * m.M22 + n.Z * m.M32,
            n.X * m.M13 + n.Y * m.M23 + n.Z * m.M33
        );

    public static Vector3d operator +(Vector3d a, Vector3d b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    public static Vector3d operator -(Vector3d a, Vector3d b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);

    public static Vector3d operator -(Vector3d a) => new(-a.X, -a.Y, -a.Z);

    public static Vector3d operator *(Vector3d a, double s) => new(a.X * s, a.Y * s, a.Z * s);

    public static Vector3d operator *(double s, Vector3d a) => new(a.X * s, a.Y * s, a.Z * s);

    public static Vector3d operator /(Vector3d a, double s) => new(a.X / s, a.Y / s, a.Z / s);

    public static bool operator ==(Vector3d a, Vector3d b) => a.X == b.X && a.Y == b.Y && a.Z == b.Z;

    public static bool operator !=(Vector3d a, Vector3d b) => !(a == b);

    /// <summary>float 向量 → 双精度（无损）。</summary>
    public static implicit operator Vector3d(Vector3 v) => new(v.X, v.Y, v.Z);

    /// <summary>双精度 → float 向量（只应在交 GPU / 投影结果时显式转换）。</summary>
    public static explicit operator Vector3(Vector3d v) => new((float)v.X, (float)v.Y, (float)v.Z);

    public Vector3 ToVector3() => new((float)X, (float)Y, (float)Z);

    public bool Equals(Vector3d other) => X == other.X && Y == other.Y && Z == other.Z;

    public override bool Equals(object obj) => obj is Vector3d other && Equals(other);

    public override int GetHashCode() => HashCode.Combine(X, Y, Z);

    public override string ToString() => $"<{X:0.###}, {Y:0.###}, {Z:0.###}>";
}
