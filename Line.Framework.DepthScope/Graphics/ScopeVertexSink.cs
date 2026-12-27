namespace Line.Framework.DepthScope.Graphics;

/// <summary>
/// 基于 <see cref="List{T}"/> 的顶点写入器：对象内容缓存与临时构建都用它。
/// </summary>
public sealed class ScopeVertexSink : IScopeVertexWriter
{
    private readonly Lock _lock = FrameworkSync.Gate;
    private readonly List<ScopeVertex> list = [];

    /// <summary>已写入的顶点数。</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return list.Count;
        }
    }

    /// <summary>已写入的顶点（线程安全的只读快照）。</summary>
    public ReadOnlySpan<ScopeVertex> Span
    {
        get
        {
            lock (_lock)
                return list.ToArray();
        }
    }

    /// <summary>内部读取（调用方需持有框架共享门且不跨操作保存 span）。</summary>
    internal ReadOnlySpan<ScopeVertex> SpanRaw =>
        System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list);

    /// <summary>内部访问原始列表（调用方需持有框架共享门）。</summary>
    internal List<ScopeVertex> Raw => list;

    /// <summary>清空。</summary>
    public void Clear()
    {
        lock (_lock)
            list.Clear();
    }

    /// <inheritdoc/>
    public void Triangle(in ScopeVertex v0, in ScopeVertex v1, in ScopeVertex v2)
    {
        lock (_lock)
        {
            list.Add(v0);
            list.Add(v1);
            list.Add(v2);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 两个三角形绕序一致：(tl, tr, bl) 与 (tr, br, bl)。
    /// 对比 UI 那套 Quad（tr, bl, br）：UI 不剔除背面所以无所谓，3D 开背面剔除后
    /// 两个三角形绕序相反会让每个四边形少一半（被剔掉一半）。
    /// </remarks>
    public void Quad(in ScopeVertex tl, in ScopeVertex tr, in ScopeVertex bl, in ScopeVertex br)
    {
        Triangle(tl, tr, bl);
        Triangle(tr, br, bl);
    }

    /// <summary>直接追加一个顶点（供合并 / 缓存复制路径使用）。</summary>
    public void Add(in ScopeVertex v)
    {
        lock (_lock)
            list.Add(v);
    }

    /// <summary>批量追加。</summary>
    public void AddRange(ReadOnlySpan<ScopeVertex> vertices)
    {
        lock (_lock)
        {
            for (int i = 0; i < vertices.Length; i++)
                list.Add(vertices[i]);
        }
    }

    /// <summary>丢掉最后一个顶点（对齐到三角形边界用）。</summary>
    public void RemoveLast()
    {
        lock (_lock)
        {
            if (list.Count > 0)
                list.RemoveAt(list.Count - 1);
        }
    }
}
