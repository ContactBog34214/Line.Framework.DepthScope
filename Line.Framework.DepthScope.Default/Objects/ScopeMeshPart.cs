using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 已烘好的顶点块：把一组本地空间顶点原样作为内容提交。
/// <para>
/// 供 <see cref="ScopeOBJ"/> 这类解析得到的模型按 submesh 拆分后使用：
/// 每个 submesh 一个 <see cref="ScopeMeshPart"/>，于是「按 submesh 指定材质」
/// 就退化成「给子对象设置 <see cref="ScopeObject.Material"/>」。
/// </para>
/// </summary>
public sealed class ScopeMeshPart : ScopeObject
{
    private readonly ScopeVertex[] vertices;

    /// <summary>用一组本地空间顶点构造。</summary>
    public ScopeMeshPart(IEnumerable<ScopeVertex> vertices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        this.vertices = [.. vertices];
    }

    /// <summary>顶点数。</summary>
    public int VertexCount => vertices.Length;

    /// <summary>顶点（只读）。</summary>
    public ReadOnlySpan<ScopeVertex> Vertices => vertices;

    /// <inheritdoc/>
    /// <remarks>顶点按三角形列表展开（每 3 个一组），末尾不足 3 个的忽略。</remarks>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        for (int i = 0; i + 2 < vertices.Length; i += 3)
            writer.Triangle(vertices[i], vertices[i + 1], vertices[i + 2]);
    }
}
