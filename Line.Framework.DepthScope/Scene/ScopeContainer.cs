using Line.Framework.DepthScope.Graphics;
using Line.Framework.Types;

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

    public ScopeContainer()
    {
        Context = new ScopeContext(this);
    }

    /// <summary>
    /// 本容器独有的上下文（<see cref="ScopeContext"/>）。
    /// <para>
    /// 用来统一「一棵 3D 子树的环境能力」：<c>Context.Set&lt;IResourceProvider&gt;(…)</c> 之后，
    /// 本容器与它的所有后代都能从上下文取到；子容器可以覆盖一个类型。
    /// 查找顺序见 <see cref="ScopeObject.TryGetCapability{T}"/>。
    /// </para>
    /// </summary>
    public ScopeContext Context { get; }

    /// <summary>
    /// 子对象（顺序 = 绘制/遍历顺序）。运行期增删走 <see cref="AddChild"/> / <see cref="RemoveChild"/>；
    /// 构造期可以用 <c>Children = [...]</c> 一次性给齐。
    /// </summary>
    public IReadOnlyList<ScopeObject> Children
    {
        get
        {
            lock (FrameworkSync.Gate)
                return children.ToArray();
        }
        init
        {
            lock (FrameworkSync.Gate)
            {
                if (value == null)
                    return;
                foreach (var child in value)
                    AddChild(child);
            }
        }
    }

    /// <summary>内部遍历用（调用方需持有框架共享门）。</summary>
    internal List<ScopeObject> ChildrenRaw => children;

    /// <summary>追加子对象（已挂在别的容器下时会先摘下）。</summary>
    public void AddChild(ScopeObject child)
    {
        ArgumentNullException.ThrowIfNull(child);
        lock (FrameworkSync.Gate)
        {
            if (ReferenceEquals(child.Parent, this))
                return;
            child.Parent?.RemoveChild(child);
            child.Parent = this;
            children.Add(child);
            child.ReparentInput();
            NotifyChanged();
        }
    }

    /// <summary>移除子对象。</summary>
    public bool RemoveChild(ScopeObject child)
    {
        if (child == null)
            return false;
        lock (FrameworkSync.Gate)
        {
            if (!children.Remove(child))
                return false;
            if (ReferenceEquals(child.Parent, this))
                child.Parent = null;
            child.ReparentInput();
            NotifyChanged();
            return true;
        }
    }

    /// <summary>清空子对象。</summary>
    public void ClearChildren()
    {
        lock (FrameworkSync.Gate)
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
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        // 容器自己不带几何：子对象的顶点由顶点管线统一收集。
    }

    /// <summary>
    /// 射线获取指定位置的控件（对应 UI 的 <c>UIContainer.GetWidgetAt</c>，3D 版用射线）。
    /// <para>
    /// 传入世界空间原点、方向（内部归一化）与最大距离；返回该子树里沿射线最先碰到的对象
    /// （没有则 <c>null</c>）。几何上碰到的是容器就递归进它的子对象找真正碰到的控件。
    /// </para>
    /// <para>
    /// 与 <see cref="Scope.TryPick"/> 同一套规则：遵守 3D Clip、对象的
    /// <see cref="ScopeObject.HitTest"/> 与 <see cref="Scope.HitTestFilter"/>；
    /// 结果通过 <paramref name="hit"/> 带回。
    /// </para>
    /// </summary>
    public ScopeObject GetObjectAt(
        Vector3d origin,
        Vector3d direction,
        double distance,
        out ScopeHit hit
    )
    {
        lock (FrameworkSync.Gate)
            return GetObjectAtCore(origin, direction, distance, out hit);
    }

    private ScopeObject GetObjectAtCore(
        Vector3d origin,
        Vector3d direction,
        double distance,
        out ScopeHit hit
    )
    {
        hit = default;
        double len = direction.Length();
        if (len < 1e-12 || distance <= 0d)
            return null;
        var ray = new ScopeRay(origin, direction / len);

        // 找到所属的 Scope 根：拾取要用整棵树的世界矩阵与裁剪链
        Scope scope = this as Scope;
        if (scope == null)
        {
            for (var p = Parent; p != null; p = p.Parent)
            {
                if (p is Scope s)
                {
                    scope = s;
                    break;
                }
            }
        }

        if (scope != null)
            return scope.PickFrom(this, ray, distance, out hit);

        // 没挂在 Scope 下：把本子树当作独立世界（恒等变换）刷新布局后直接拾取
        UpdateLayout(Matrix4x4d.Identity);
        bool found = false;
        double best = distance;
        Scope.PickWalk(this, ray, default, null, ref found, ref best, ref hit);
        return found ? hit.Target : null;
    }

    /// <summary>同上，不需要命中详情时用。</summary>
    public ScopeObject GetObjectAt(Vector3d origin, Vector3d direction, double distance) =>
        GetObjectAt(origin, direction, distance, out _);

    #region 布局管线（递归子级）

    /// <inheritdoc/>
    internal override void UpdateLayout(in Matrix4x4d parentWorld)
    {
        lock (FrameworkSync.Gate)
        {
            base.UpdateLayout(parentWorld);
            var children = this.children;
            for (int i = 0; i < children.Count; i++)
                children[i].UpdateLayout(WorldMatrix);
        }
    }

    #endregion

    #region 裁剪（3D Clip）

    private DynamicValue<bool> clipChildren = new(false, false);
    private DynamicValue<Vector3d> clipSize = new(Vector3d.Zero);

    /// <summary>
    /// 是否把子树裁剪到本容器的裁剪盒里（3D 版 <c>UIContainer</c> 的裁剪语义）。
    /// <para>
    /// 为 true 时，顶点管线会把超出 <see cref="ClipSize"/> 盒子的三角形<b>剔除 / 截断</b>：
    /// 完全在外的整片丢弃，被穿过的沿交点裁开并插值法线 / 顶点色 / UV。
    /// 多层裁剪沿父链取交集（对应 UI 的 <c>inheritedClip</c>）。
    /// 拾取同样遵守裁剪（被裁掉的像素点不可点）。
    /// </para>
    /// </summary>
    public DynamicValue<bool> ClipChildren
    {
        get
        {
            lock (FrameworkSync.Gate)
                return clipChildren;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(clipChildren, value))
                    return;
                if (clipChildren != null)
                    clipChildren.OnChange -= HandleChanged;
                clipChildren = value ?? new(false, false);
                clipChildren.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>
    /// 裁剪盒尺寸（本地轴对齐盒，以本容器原点为中心）。
    /// <para>任一轴非正 → 裁剪区为空（子树什么都不画）。</para>
    /// </summary>
    public DynamicValue<Vector3d> ClipSize
    {
        get
        {
            lock (FrameworkSync.Gate)
                return clipSize;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(clipSize, value))
                    return;
                if (clipSize != null)
                    clipSize.OnChange -= HandleChanged;
                clipSize = value ?? new(Vector3d.Zero);
                clipSize.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    private DynamicValue<bool> clipBackFaces = new(false, false);

    /// <summary>
    /// 裁剪后是否连「原本被挡住的面」一起画（默认 false）。
    /// <para>
    /// 闭合网格（盒子 / 球）被裁开后会露出朝里的那一侧：那原本是被前面挡住的背面，
    /// 开背面剔除时根本不画，看到的就是破洞。打开本开关后，顶点管线把裁剪区里的每个
    /// 三角形再以<b>反向绕序 + 反向法线</b>写一份（内壁），于是被剪开露出的内侧面会被渲染出来。
    /// </para>
    /// <para>
    /// 仍被挡住的那些由深度测试自然隐掉，不做特殊处理 —— 也正因如此，这个开关只在
    /// <see cref="ClipChildren"/> 生效且裁剪区非空时才有意义。
    /// </para>
    /// </summary>
    public DynamicValue<bool> ClipBackFaces
    {
        get
        {
            lock (FrameworkSync.Gate)
                return clipBackFaces;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(clipBackFaces, value))
                    return;
                if (clipBackFaces != null)
                    clipBackFaces.OnChange -= HandleChanged;
                clipBackFaces = value ?? new(false, false);
                clipBackFaces.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    private void HandleChanged<T>(T _)
    {
        lock (FrameworkSync.Gate)
            NotifyChanged();
    }

    /// <summary>本地空间的裁剪盒（<see cref="ClipSize"/> 换算成凸体裁剪区）。</summary>
    public ScopeClipVolume LocalClipVolume
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                Vector3d size = clipSize.Value;
                return ScopeClipVolume.FromBox(Vector3d.Zero, new Vector3d(size.X * 0.5d, size.Y * 0.5d, size.Z * 0.5d));
            }
        }
    }

    #endregion
}
