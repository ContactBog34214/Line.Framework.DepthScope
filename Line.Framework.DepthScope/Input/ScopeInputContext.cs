using Line.Framework.DepthScope.Scene;

namespace Line.Framework.DepthScope.Input;

/// <summary>
/// Scope 输入处理器的公用上下文：所属对象、指针射线、命中判断。
/// 对应 UI 的 <c>UIInputContext</c>。
/// </summary>
public sealed class ScopeInputContext
{
    public ScopeInputContext(ScopeInputManager manager)
    {
        Manager = manager ?? throw new System.ArgumentNullException(nameof(manager));
    }

    /// <summary>本处理器所属的管理器。</summary>
    public ScopeInputManager Manager { get; }

    /// <summary>所属的 3D 对象。</summary>
    public ScopeObject Owner => Manager.Owner;

    /// <summary>当前指针（最近一次事件位置）对应的世界射线。</summary>
    public bool TryGetPointerRay(out ScopeRay ray) => Manager.TryGetPointerRay(out ray);

    /// <summary>
    /// 所属对象（或其后代）是否在所属 Scope 的焦点链上（= 当前有焦点）。
    /// 与 UI 的 <c>UIInputContext.IsOwnerFocused</c> 同一套判断。
    /// </summary>
    public bool IsOwnerFocused
    {
        get
        {
            ScopeObject root = Owner;
            while (root.Parent != null)
                root = root.Parent;
            if (root is not Scope scope)
                return false;

            foreach (var focused in scope.Focus)
            {
                for (ScopeObject o = focused; o != null; o = o.Parent)
                    if (ReferenceEquals(o, Owner))
                        return true;
            }

            return false;
        }
    }

    /// <summary>
    /// 指针射线当前是否命中 <see cref="Owner"/>（且它是这条射线命中的<b>最近</b>对象）。
    /// </summary>
    public bool TryHitOwner(out ScopeHit hit)
    {
        hit = default;
        if (!Manager.TryGetPointerRay(out var ray))
            return false;

        ScopeObject root = Owner;
        while (root.Parent != null)
            root = root.Parent;
        if (root is not Scope scope)
            return false;

        if (!scope.TryPick(ray, out hit))
            return false;

        return ReferenceEquals(hit.Target, Owner);
    }
}
