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

        void Face(ScopeVertex a, ScopeVertex b, ScopeVertex c, ScopeVertex d)
        {
            writer.Quad(a, b, c, d);
        }

        ScopeVertex V(float x, float y, float z, float nx, float ny, float nz) =>
            new(new Vector3(x, y, z), new Vector3(nx, ny, nz), white);

        // +X / -X
        Face(
            V(hx, -hy, -hz, 1, 0, 0),
            V(hx, -hy, hz, 1, 0, 0),
            V(hx, hy, -hz, 1, 0, 0),
            V(hx, hy, hz, 1, 0, 0)
        );
        Face(
            V(-hx, -hy, hz, -1, 0, 0),
            V(-hx, -hy, -hz, -1, 0, 0),
            V(-hx, hy, hz, -1, 0, 0),
            V(-hx, hy, -hz, -1, 0, 0)
        );
        // +Y（下）/ -Y（上）
        Face(
            V(-hx, hy, -hz, 0, 1, 0),
            V(hx, hy, -hz, 0, 1, 0),
            V(-hx, hy, hz, 0, 1, 0),
            V(hx, hy, hz, 0, 1, 0)
        );
        Face(
            V(-hx, -hy, hz, 0, -1, 0),
            V(hx, -hy, hz, 0, -1, 0),
            V(-hx, -hy, -hz, 0, -1, 0),
            V(hx, -hy, -hz, 0, -1, 0)
        );
        // +Z / -Z
        Face(
            V(-hx, -hy, hz, 0, 0, 1),
            V(hx, -hy, hz, 0, 0, 1),
            V(-hx, hy, hz, 0, 0, 1),
            V(hx, hy, hz, 0, 0, 1)
        );
        Face(
            V(hx, -hy, -hz, 0, 0, -1),
            V(-hx, -hy, -hz, 0, 0, -1),
            V(hx, hy, -hz, 0, 0, -1),
            V(-hx, hy, -hz, 0, 0, -1)
        );
    }
}
