using System.Numerics;
using Line.Framework.Types;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 盒体：以对象原点为中心，六个面各自带法线与 UV。几何单位与 Scope 坐标一致。
/// <para>
/// 每个面可以单独指定材质（<see cref="SetFaceMaterial"/>），例如只给某一面贴图。
/// </para>
/// </summary>
public sealed class ScopeBox : ScopeObject
{
    /// <summary>盒体尺寸（X 宽、Y 高、Z 深）。</summary>
    public DynamicValue<Vector3> Size
    {
        get => size;
        set
        {
            if (ReferenceEquals(size, value))
                return;
            if (size != null)
                size.OnChange -= HandleSizeChanged;
            size = value ?? new(Vector3.One);
            size.OnChange += HandleSizeChanged;
            InvalidateContent();
        }
    }

    private DynamicValue<Vector3> size = new(Vector3.One);

    private void HandleSizeChanged(Vector3 _) => InvalidateContent();

    /// <summary>
    /// 每面材质覆盖，下标：0 = +X、1 = -X、2 = +Y（下）、3 = -Y（上）、4 = +Z、5 = -Z。
    /// <c>null</c> 表示用对象自己的 <see cref="ScopeObject.Material"/>（或继承材质）。
    /// </summary>
    public ScopeMaterial[] FaceMaterials { get; } = new ScopeMaterial[6];

    /// <summary>给某一面指定材质（<c>null</c> 清除该面的覆盖）。</summary>
    public void SetFaceMaterial(int face, ScopeMaterial material)
    {
        lock (FrameworkSync.Gate)
            SetFaceMaterialCore(face, material);
    }

    private void SetFaceMaterialCore(int face, ScopeMaterial material)
    {
        if (face < 0 || face >= FaceMaterials.Length)
            throw new ArgumentOutOfRangeException(nameof(face));

        if (ReferenceEquals(FaceMaterials[face], material))
            return;

        FaceMaterials[face] = material;
        NotifyChanged();
    }

    /// <inheritdoc/>
    public override ScopeMaterial GetVertexMaterial(int vertexIndex)
    {
        lock (FrameworkSync.Gate)
            return GetVertexMaterialCore(vertexIndex);
    }

    private ScopeMaterial GetVertexMaterialCore(int vertexIndex)
    {
        int face = vertexIndex / 6; // 每个面写 6 个顶点（Quad = 2 个三角形）
        return face >= 0 && face < FaceMaterials.Length ? FaceMaterials[face] : null;
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        Vector3 sz = size.Value;
        float hx = sz.X * 0.5f;
        float hy = sz.Y * 0.5f;
        float hz = sz.Z * 0.5f;
        if (hx <= 0f || hy <= 0f || hz <= 0f)
            return;

        var white = new RgbaFloat(1f, 1f, 1f, 1f);

        // 每个面：给外法线 + 四个角（带 UV），绕序统一校正成「从外面看逆时针」
        //（(p1-p0)×(p2-p0) 与外法线同向，交换顶点时 UV 一起换）。
        // 渲染器默认开了背面剔除，绕序反的面会被整面剔掉。
        void Face(
            Vector3 normal,
            Vector3 p0,
            Vector2 uv0,
            Vector3 p1,
            Vector2 uv1,
            Vector3 p2,
            Vector2 uv2,
            Vector3 p3,
            Vector2 uv3
        )
        {
            if (Vector3.Dot(Vector3.Cross(p1 - p0, p2 - p0), normal) < 0f)
                (p1, uv1, p2, uv2) = (p2, uv2, p1, uv1);

            writer.Quad(
                new ScopeVertex(p0, normal, white, uv0),
                new ScopeVertex(p1, normal, white, uv1),
                new ScopeVertex(p2, normal, white, uv2),
                new ScopeVertex(p3, normal, white, uv3)
            );
        }

        // +X（0）/ -X（1）
        Face(
            new Vector3(1f, 0f, 0f),
            new Vector3(hx, -hy, hz),
            new Vector2(0f, 0f),
            new Vector3(hx, -hy, -hz),
            new Vector2(1f, 0f),
            new Vector3(hx, hy, hz),
            new Vector2(0f, 1f),
            new Vector3(hx, hy, -hz),
            new Vector2(1f, 1f)
        );
        Face(
            new Vector3(-1f, 0f, 0f),
            new Vector3(-hx, -hy, -hz),
            new Vector2(0f, 0f),
            new Vector3(-hx, -hy, hz),
            new Vector2(1f, 0f),
            new Vector3(-hx, hy, -hz),
            new Vector2(0f, 1f),
            new Vector3(-hx, hy, hz),
            new Vector2(1f, 1f)
        );
        // +Y（下，2）/ -Y（上，3）
        Face(
            new Vector3(0f, 1f, 0f),
            new Vector3(-hx, hy, -hz),
            new Vector2(0f, 0f),
            new Vector3(hx, hy, -hz),
            new Vector2(1f, 0f),
            new Vector3(-hx, hy, hz),
            new Vector2(0f, 1f),
            new Vector3(hx, hy, hz),
            new Vector2(1f, 1f)
        );
        Face(
            new Vector3(0f, -1f, 0f),
            new Vector3(-hx, -hy, hz),
            new Vector2(0f, 0f),
            new Vector3(hx, -hy, hz),
            new Vector2(1f, 0f),
            new Vector3(-hx, -hy, -hz),
            new Vector2(0f, 1f),
            new Vector3(hx, -hy, -hz),
            new Vector2(1f, 1f)
        );
        // +Z（4）/ -Z（5）
        Face(
            new Vector3(0f, 0f, 1f),
            new Vector3(hx, -hy, hz),
            new Vector2(0f, 0f),
            new Vector3(-hx, -hy, hz),
            new Vector2(1f, 0f),
            new Vector3(hx, hy, hz),
            new Vector2(0f, 1f),
            new Vector3(-hx, hy, hz),
            new Vector2(1f, 1f)
        );
        Face(
            new Vector3(0f, 0f, -1f),
            new Vector3(-hx, -hy, -hz),
            new Vector2(0f, 0f),
            new Vector3(hx, -hy, -hz),
            new Vector2(1f, 0f),
            new Vector3(-hx, hy, -hz),
            new Vector2(0f, 1f),
            new Vector3(hx, hy, -hz),
            new Vector2(1f, 1f)
        );
    }
}
