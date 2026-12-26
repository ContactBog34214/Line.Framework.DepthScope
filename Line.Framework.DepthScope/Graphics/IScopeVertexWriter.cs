namespace Line.Framework.DepthScope.Graphics;

/// <summary>
/// 3D 顶点写入器：与 UI 的 <c>IVertexWriter</c> 同款约束 —— 只允许写三角形和四边形。
/// <para>
/// 坐标是对象<b>本地空间</b>（没有父级变换）；父级的变换由容器在合并时统一施加。
/// </para>
/// </summary>
public interface IScopeVertexWriter
{
    /// <summary>已写入的顶点数。</summary>
    int Count { get; }

    /// <summary>写入一个三角形。</summary>
    void Triangle(in ScopeVertex v0, in ScopeVertex v1, in ScopeVertex v2);

    /// <summary>
    /// 写入一个四边形，拆成两个<b>绕序一致</b>的三角形：tl/tr/bl 与 tr/br/bl。
    /// <para>绕序不一致的两个三角形在开启背面剔除时会被剔掉一半。</para>
    /// </summary>
    void Quad(in ScopeVertex tl, in ScopeVertex tr, in ScopeVertex bl, in ScopeVertex br);
}
