using System.Numerics;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 双精度 4×4 变换矩阵（行向量约定：<c>v × M</c>，与 <see cref="Matrix4x4"/> 同一套字段布局）。
/// Scope 内部的变换矩阵都用它算，提交给 GPU 前再 <see cref="ToFloat"/> 转成 float。
/// </summary>
public struct Matrix4x4d
{
    public double M11,
        M12,
        M13,
        M14;
    public double M21,
        M22,
        M23,
        M24;
    public double M31,
        M32,
        M33,
        M34;
    public double M41,
        M42,
        M43,
        M44;

    public static readonly Matrix4x4d Identity = new() { M11 = 1d, M22 = 1d, M33 = 1d, M44 = 1d };

    public static Matrix4x4d CreateScale(Vector3d s) =>
        new() { M11 = s.X, M22 = s.Y, M33 = s.Z, M44 = 1d };

    public static Matrix4x4d CreateTranslation(Vector3d t) =>
        new() { M11 = 1d, M22 = 1d, M33 = 1d, M41 = t.X, M42 = t.Y, M43 = t.Z, M44 = 1d };

    // 三个旋转矩阵与 System.Numerics 的字段布局逐项一致
    public static Matrix4x4d CreateRotationX(double radians)
    {
        double c = Math.Cos(radians),
            s = Math.Sin(radians);
        return new Matrix4x4d
        {
            M11 = 1d,
            M22 = c,
            M23 = s,
            M32 = -s,
            M33 = c,
            M44 = 1d,
        };
    }

    public static Matrix4x4d CreateRotationY(double radians)
    {
        double c = Math.Cos(radians),
            s = Math.Sin(radians);
        return new Matrix4x4d
        {
            M11 = c,
            M13 = -s,
            M22 = 1d,
            M31 = s,
            M33 = c,
            M44 = 1d,
        };
    }

    public static Matrix4x4d CreateRotationZ(double radians)
    {
        double c = Math.Cos(radians),
            s = Math.Sin(radians);
        return new Matrix4x4d
        {
            M11 = c,
            M12 = s,
            M21 = -s,
            M22 = c,
            M33 = 1d,
            M44 = 1d,
        };
    }

    public static Matrix4x4d operator *(Matrix4x4d a, Matrix4x4d b) => Multiply(a, b);

    public static Matrix4x4d Multiply(in Matrix4x4d a, in Matrix4x4d b) =>
        new()
        {
            M11 = a.M11 * b.M11 + a.M12 * b.M21 + a.M13 * b.M31 + a.M14 * b.M41,
            M12 = a.M11 * b.M12 + a.M12 * b.M22 + a.M13 * b.M32 + a.M14 * b.M42,
            M13 = a.M11 * b.M13 + a.M12 * b.M23 + a.M13 * b.M33 + a.M14 * b.M43,
            M14 = a.M11 * b.M14 + a.M12 * b.M24 + a.M13 * b.M34 + a.M14 * b.M44,
            M21 = a.M21 * b.M11 + a.M22 * b.M21 + a.M23 * b.M31 + a.M24 * b.M41,
            M22 = a.M21 * b.M12 + a.M22 * b.M22 + a.M23 * b.M32 + a.M24 * b.M42,
            M23 = a.M21 * b.M13 + a.M22 * b.M23 + a.M23 * b.M33 + a.M24 * b.M43,
            M24 = a.M21 * b.M14 + a.M22 * b.M24 + a.M23 * b.M34 + a.M24 * b.M44,
            M31 = a.M31 * b.M11 + a.M32 * b.M21 + a.M33 * b.M31 + a.M34 * b.M41,
            M32 = a.M31 * b.M12 + a.M32 * b.M22 + a.M33 * b.M32 + a.M34 * b.M42,
            M33 = a.M31 * b.M13 + a.M32 * b.M23 + a.M33 * b.M33 + a.M34 * b.M43,
            M34 = a.M31 * b.M14 + a.M32 * b.M24 + a.M33 * b.M34 + a.M34 * b.M44,
            M41 = a.M41 * b.M11 + a.M42 * b.M21 + a.M43 * b.M31 + a.M44 * b.M41,
            M42 = a.M41 * b.M12 + a.M42 * b.M22 + a.M43 * b.M32 + a.M44 * b.M42,
            M43 = a.M41 * b.M13 + a.M42 * b.M23 + a.M43 * b.M33 + a.M44 * b.M43,
            M44 = a.M41 * b.M14 + a.M42 * b.M24 + a.M43 * b.M34 + a.M44 * b.M44,
        };

    public static Matrix4x4d Transpose(in Matrix4x4d m) =>
        new()
        {
            M11 = m.M11,
            M12 = m.M21,
            M13 = m.M31,
            M14 = m.M41,
            M21 = m.M12,
            M22 = m.M22,
            M23 = m.M32,
            M24 = m.M42,
            M31 = m.M13,
            M32 = m.M23,
            M33 = m.M33,
            M34 = m.M43,
            M41 = m.M14,
            M42 = m.M24,
            M43 = m.M34,
            M44 = m.M44,
        };

    /// <summary>求逆（高斯消元 + 列主元）；奇异矩阵返回 false。</summary>
    public static bool Invert(in Matrix4x4d m, out Matrix4x4d inverse)
    {
        // 4×8 增广矩阵 [m | I]
        double[,] a = new double[4, 8];
        double[,] src =
        {
            { m.M11, m.M12, m.M13, m.M14 },
            { m.M21, m.M22, m.M23, m.M24 },
            { m.M31, m.M32, m.M33, m.M34 },
            { m.M41, m.M42, m.M43, m.M44 },
        };

        for (int r = 0; r < 4; r++)
        {
            for (int c = 0; c < 4; c++)
                a[r, c] = src[r, c];
            a[r, 4 + r] = 1d;
        }

        for (int col = 0; col < 4; col++)
        {
            int pivot = col;
            double best = Math.Abs(a[col, col]);
            for (int r = col + 1; r < 4; r++)
            {
                double v = Math.Abs(a[r, col]);
                if (v > best)
                {
                    best = v;
                    pivot = r;
                }
            }

            if (best < 1e-18)
            {
                inverse = Identity;
                return false;
            }

            if (pivot != col)
            {
                for (int c = 0; c < 8; c++)
                    (a[col, c], a[pivot, c]) = (a[pivot, c], a[col, c]);
            }

            double div = a[col, col];
            for (int c = 0; c < 8; c++)
                a[col, c] /= div;

            for (int r = 0; r < 4; r++)
            {
                if (r == col)
                    continue;
                double f = a[r, col];
                if (f == 0d)
                    continue;
                for (int c = 0; c < 8; c++)
                    a[r, c] -= f * a[col, c];
            }
        }

        inverse = new Matrix4x4d
        {
            M11 = a[0, 4],
            M12 = a[0, 5],
            M13 = a[0, 6],
            M14 = a[0, 7],
            M21 = a[1, 4],
            M22 = a[1, 5],
            M23 = a[1, 6],
            M24 = a[1, 7],
            M31 = a[2, 4],
            M32 = a[2, 5],
            M33 = a[2, 6],
            M34 = a[2, 7],
            M41 = a[3, 4],
            M42 = a[3, 5],
            M43 = a[3, 6],
            M44 = a[3, 7],
        };
        return true;
    }

    /// <summary>转成 float 矩阵（交 GPU 前用）。</summary>
    public Matrix4x4 ToFloat() =>
        new()
        {
            M11 = (float)M11,
            M12 = (float)M12,
            M13 = (float)M13,
            M14 = (float)M14,
            M21 = (float)M21,
            M22 = (float)M22,
            M23 = (float)M23,
            M24 = (float)M24,
            M31 = (float)M31,
            M32 = (float)M32,
            M33 = (float)M33,
            M34 = (float)M34,
            M41 = (float)M41,
            M42 = (float)M42,
            M43 = (float)M43,
            M44 = (float)M44,
        };
}
