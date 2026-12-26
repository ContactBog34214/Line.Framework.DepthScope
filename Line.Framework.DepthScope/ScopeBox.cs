using System.Numerics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope;

/// <summary>
/// 盒体：以对象原点为中心，六个面各自带法线。几何单位与 Scope 坐标一致。
/// </summary>
public sealed class ScopeBox : ScopeObject
{
    private Vector3 size = Vector3.One;

    /// <summary>盒体尺寸（X 宽、Y 高、Z 深）。</summary>
    public Vector3 Size
    {
        get => size;
        set
        {
            if (size == value)
                return;
            size = value;
            InvalidateContent();
        }
    }

    /// <inheritdoc/>
    protected internal override void BuildContent(IScopeVertexWriter writer)
    {
        float hx = size.X * 0.5f;
        float hy = size.Y * 0.5f;
        float hz = size.Z * 0.5f;
        if (hx <= 0f || hy <= 0f || hz <= 0f)
            return;

        var white = new RgbaFloat(1f, 1f, 1f, 1f);

        // 每个面：给外法线 + 四个角，绕序统一校正成「从外面看逆时针」（(p1-p0)×(p2-p0) 与外法线同向）。
        // 渲染器默认开了背面剔除，绕序反的面会被整面剔掉。
        void Face(Vector3 normal, Vector3 p0, Vector3 p1, Vector3 p2, Vector3 p3)
        {
            if (Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), normal) < 0f)
                (p1, p2) = (p2, p1);

            ScopeVertex V(Vector3 p) => new(p, normal, white);

            writer.Quad(V(p0), V(p1), V(p2), V(p3));
        }

        // +X / -X
        Face(
            new Vector3(1f, 0f, 0f),
            new Vector3(hx, -hy, -hz),
            new Vector3(hx, -hy, hz),
            new Vector3(hx, hy, -hz),
            new Vector3(hx, hy, hz)
        );
        Face(
            new Vector3(-1f, 0f, 0f),
            new Vector3(-hx, -hy, hz),
            new Vector3(-hx, -hy, -hz),
            new Vector3(-hx, hy, hz),
            new Vector3(-hx, hy, -hz)
        );
        // +Y（下）/ -Y（上）
        Face(
            new Vector3(0f, 1f, 0f),
            new Vector3(-hx, hy, -hz),
            new Vector3(hx, hy, -hz),
            new Vector3(-hx, hy, hz),
            new Vector3(hx, hy, hz)
        );
        Face(
            new Vector3(0f, -1f, 0f),
            new Vector3(-hx, -hy, hz),
            new Vector3(hx, -hy, hz),
            new Vector3(-hx, -hy, -hz),
            new Vector3(hx, -hy, -hz)
        );
        // +Z / -Z
        Face(
            new Vector3(0f, 0f, 1f),
            new Vector3(-hx, -hy, hz),
            new Vector3(hx, -hy, hz),
            new Vector3(-hx, hy, hz),
            new Vector3(hx, hy, hz)
        );
        Face(
            new Vector3(0f, 0f, -1f),
            new Vector3(hx, -hy, -hz),
            new Vector3(-hx, -hy, -hz),
            new Vector3(hx, hy, -hz),
            new Vector3(-hx, hy, -hz)
        );
    }
}
