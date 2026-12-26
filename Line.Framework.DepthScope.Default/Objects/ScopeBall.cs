using System.Numerics;
using Line.Framework.Types;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 球体：UV 球（经纬分段），法线就是归一化后的位置方向。
/// </summary>
public sealed class ScopeBall : ScopeObject
{
    private int segments = 16;
    private int rings = 12;

    /// <summary>半径。</summary>
    public DynamicValue<float> Radius
    {
        get => radius;
        set
        {
            if (ReferenceEquals(radius, value))
                return;
            if (radius != null)
                radius.OnChange -= HandleRadiusChanged;
            radius = value ?? new(0.5f);
            radius.OnChange += HandleRadiusChanged;
            InvalidateContent();
        }
    }

    private DynamicValue<float> radius = new(0.5f);

    private void HandleRadiusChanged(float _) => InvalidateContent();

    /// <summary>经线分段数（绕 Y 轴，最小 3）。</summary>
    public int Segments
    {
        get => segments;
        set
        {
            int v = Math.Clamp(value, 3, 256);
            if (segments == v)
                return;
            segments = v;
            InvalidateContent();
        }
    }

    /// <summary>纬线分段数（最小 2）。</summary>
    public int Rings
    {
        get => rings;
        set
        {
            int v = Math.Clamp(value, 2, 256);
            if (rings == v)
                return;
            rings = v;
            InvalidateContent();
        }
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        float radiusValue = radius.Value;
        if (radiusValue <= 0f)
            return;

        var white = new RgbaFloat(1f, 1f, 1f, 1f);

        ScopeVertex V(float theta, float phi)
        {
            // theta: 经度 0..2π；phi: 纬度 0..π（0 = 上极）
            float sinPhi = MathF.Sin(phi);
            float nx = sinPhi * MathF.Cos(theta);
            float ny = -MathF.Cos(phi); // 极轴沿 Y
            float nz = sinPhi * MathF.Sin(theta);
            var n = new Vector3(nx, ny, nz);
            return new ScopeVertex(n * radiusValue, n, white);
        }

        for (int r = 0; r < rings; r++)
        {
            float phi0 = MathF.PI * r / rings;
            float phi1 = MathF.PI * (r + 1) / rings;
            for (int s = 0; s < segments; s++)
            {
                float theta0 = MathF.Tau * s / segments;
                float theta1 = MathF.Tau * (s + 1) / segments;

                var a = V(theta0, phi0);
                var b = V(theta1, phi0);
                var c = V(theta0, phi1);
                var d = V(theta1, phi1);

                // 两极处的退化三角形（面积 0）直接跳过。
                // 绕序按「从外面看逆时针」写（和 Box / Grid / OBJ 一致），这样开启背面剔除后不会翻面。
                if (r != 0)
                    writer.Triangle(a, c, b);
                if (r != rings - 1)
                    writer.Triangle(b, c, d);
            }
        }
    }
}
