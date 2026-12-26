using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 3D 容器：唯一能拥有子对象的地方，负责把子对象的顶点收集、变换并合并后提交。
/// <para>
/// 与 UI 的 <see cref="Line.Framework.UI.UIContainer"/> 同构：
/// 叶子只产出本地顶点，容器做变换、裁剪、分批与脏标记。
/// 容器自身的 <see cref="ScopeObject.BuildContent"/> 为空 —— 它不代表几何。
/// </para>
/// </summary>
public class ScopeContainer : ScopeObject
{
    private readonly List<ScopeObject> children = [];

    /// <summary>
    /// 子对象（顺序 = 绘制/遍历顺序）。运行期增删走 <see cref="AddChild"/> / <see cref="RemoveChild"/>；
    /// 构造期可以用 <c>Children = [...]</c> 一次性给齐。
    /// </summary>
    public IReadOnlyList<ScopeObject> Children
    {
        get => children;
        init
        {
            if (value == null)
                return;
            foreach (var child in value)
                AddChild(child);
        }
    }

    /// <summary>追加子对象（已挂在别的容器下时会先摘下）。</summary>
    public void AddChild(ScopeObject child)
    {
        ArgumentNullException.ThrowIfNull(child);
        if (ReferenceEquals(child.Parent, this))
            return;
        child.Parent?.RemoveChild(child);
        child.Parent = this;
        children.Add(child);
        child.ReparentInput();
        NotifyChanged();
    }

    /// <summary>移除子对象。</summary>
    public bool RemoveChild(ScopeObject child)
    {
        if (child == null || !children.Remove(child))
            return false;
        if (ReferenceEquals(child.Parent, this))
            child.Parent = null;
        child.ReparentInput();
        NotifyChanged();
        return true;
    }

    /// <summary>清空子对象。</summary>
    public void ClearChildren()
    {
        if (children.Count == 0)
            return;
        foreach (var child in children)
        {
            if (ReferenceEquals(child.Parent, this))
                child.Parent = null;
            child.ReparentInput();
        }
        children.Clear();
        NotifyChanged();
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        // 容器自己不带几何：子对象的顶点由合并阶段统一收集。
    }
}
