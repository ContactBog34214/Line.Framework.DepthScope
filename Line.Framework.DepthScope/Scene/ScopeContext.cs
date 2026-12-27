namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 3D 容器的上下文：挂在 <see cref="ScopeContainer"/> 上的「按类型取放的对象表」。
/// <para>
/// 与 UI 的 <see cref="Line.Framework.UI.UIContext"/> 同构：<see cref="Set{T}"/> 的值
/// 在本容器与其所有后代里可见，查找不到时沿 <see cref="ScopeObject.Parent"/> 往上问，
/// 直到根 <see cref="Scope"/>（根上还挂着一个 <see cref="Scope.BoundContext"/> 作为
/// 进一步的回退，见 <see cref="ScopeObject.TryGetCapability{T}"/>）。
/// </para>
/// <para>
/// <b>查找的完整顺序</b>（见 <see cref="ScopeObject.TryGetCapability{T}"/>）：
/// ① 所属容器的 ScopeContext 链 → ② <see cref="Scope.BoundContext"/>（显式绑定的 UI 上下文）→
/// ③ 本次渲染 View 的 <see cref="Line.Framework.UI.UIContext"/>
/// （<see cref="ScopeBuildContext.ViewContext"/>）。
/// </para>
/// <para>
/// <b>线程</b>：所有读写由框架共享门保护，可跨线程安全调用。
/// </para>
/// </summary>
public sealed class ScopeContext
{
    private readonly Dictionary<Type, object> values = new();

    /// <summary>本上下文所属的容器（查找的起点）。</summary>
    public ScopeContainer Owner { get; }

    internal ScopeContext(ScopeContainer owner)
    {
        Owner = owner;
    }

    /// <summary>
    /// 取一个上下文值：本容器没有就沿父容器链往上找，直到根 <see cref="Scope"/>。
    /// </summary>
    /// <exception cref="InvalidOperationException">整条链上都没设过 <typeparamref name="T"/>。</exception>
    public T Get<T>()
    {
        lock (FrameworkSync.Gate)
        {
            if (TryGet<T>(out var value))
                return value;
        }

        throw new InvalidOperationException(
            $"ScopeContext: no value for {typeof(T).Name} found on '{Owner.Name ?? "(object)"}' "
                + "or any ancestor container."
        );
    }

    /// <summary>尝试取一个上下文值：本容器没有就沿父容器链往上找，直到根 <see cref="Scope"/>。</summary>
    /// <returns>是否找到（找到时 <paramref name="value"/> 非默认）。</returns>
    public bool TryGet<T>(out T value)
    {
        lock (FrameworkSync.Gate)
        {
            var key = typeof(T);

            for (var c = Owner; c != null; c = c.Parent)
            {
                if (c.Context.values.TryGetValue(key, out var found))
                {
                    value = (T)found;
                    return true;
                }
            }

            value = default;
            return false;
        }
    }

    /// <summary>
    /// 在本容器的上下文里设置一个值（覆盖同类型的旧值）。
    /// <para>只写本容器，不影响父容器；后代查找时优先命中这里。</para>
    /// </summary>
    public void Set<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (FrameworkSync.Gate)
            values[typeof(T)] = value;
    }

    /// <summary>
    /// 移除本容器上下文里设过的 <typeparamref name="T"/>。
    /// <para>只删本容器自己的那项，不动父容器；之后查找会继续往上问。</para>
    /// </summary>
    /// <returns>本容器上是否确实删掉了一项。</returns>
    public bool Remove<T>()
    {
        lock (FrameworkSync.Gate)
            return values.Remove(typeof(T));
    }
}
