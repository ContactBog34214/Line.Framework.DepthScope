using System.Numerics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 3D 空间：整棵对象树的根容器（恒等变换 = 世界原点），
/// 同时保存渲染参数与版本号。
/// <para>
/// <b>Scope 只是数据</b>：不持有 GPU 资源，可以被多个 <c>ScopeView</c> 同时呈现
/// （每个视图有自己的相机与渲染目标）。
/// </para>
/// </summary>
public sealed class Scope : ScopeContainer
{
    private long version;

    /// <summary>内容/参数版本号：任何对象改动都会让它 +1，供 ScopeView 判断是否重渲。</summary>
    public long Version
    {
        get
        {
            lock (FrameworkSync.Gate)
                return version;
        }
    }

    /// <summary>默认相机（ScopeView 未指定相机时使用）。</summary>
    public ScopeCamera Camera { get; } = new();

    /// <summary>
    /// 光照方向：<b>指向光源</b>的世界空间方向（合并时会归一化）。
    /// 默认光从左上方打来（+Y 向下，所以光源在上方 = Y 为负）。
    /// </summary>
    public DynamicValue<Vector3> LightDirection
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lightDirection;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(lightDirection, value))
                    return;
                if (lightDirection != null)
                    lightDirection.OnChange -= HandleChanged;
                lightDirection = value ?? new(new Vector3(0.3f, -0.7f, -0.5f));
                lightDirection.OnChange += HandleChanged;
                version++;
            }
        }
    }

    private DynamicValue<Vector3> lightDirection = new(new Vector3(0.3f, -0.7f, -0.5f));

    /// <summary>环境光强度（0..1，读取时夹取）：法线背向光源时保留的最小亮度。</summary>
    public DynamicValue<float> AmbientLight
    {
        get
        {
            lock (FrameworkSync.Gate)
                return ambient;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(ambient, value))
                    return;
                if (ambient != null)
                    ambient.OnChange -= HandleChanged;
                ambient = value ?? new(0.35f);
                ambient.OnChange += HandleChanged;
                version++;
            }
        }
    }

    private DynamicValue<float> ambient = new(0.35f);

    /// <summary>参与着色的最大光源数。</summary>
    public const int MaxLights = 8;

    // 光源就是树里的 ScopeLight 节点（AddChild 进容器 / Scope），
    // 合并阶段遍历对象树时顺手收集 —— 这里不再维护单独的光源列表。

    private void HandleChanged<T>(T _)
    {
        lock (FrameworkSync.Gate)
            version++;
    }

    /// <inheritdoc/>
    public override void NotifyChanged()
    {
        lock (FrameworkSync.Gate)
            version++;
    }

    /// <summary>手动让版本号 +1（例如外部驱动的数据变了）。</summary>
    public void Invalidate()
    {
        lock (FrameworkSync.Gate)
            version++;
    }

    /// <summary>
    /// 显式绑定到本 Scope 的 UI 上下文；为 <c>null</c> 表示未绑定。
    /// <para>
    /// 未绑定时，对象取环境能力会回退到「本次渲染它的 View 的 Context」
    /// （<see cref="ScopeBuildContext.ViewContext"/>）；
    /// 本节只是数据，同一个 Scope 可以被多个 View 呈现（每个 View 的 Context 可能不同），
    /// 所以不绑定时上下文是跟着「那一帧渲染的 View」走的。
    /// </para>
    /// </summary>
    private UIContext boundContext;

    public UIContext BoundContext
    {
        get
        {
            lock (FrameworkSync.Gate)
                return boundContext;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                boundContext = value;
        }
    }

    /// <summary>
    /// 绑定一个 UI 上下文（通常是 UI 根容器的 <c>Context</c>）：
    /// 本 Scope 的子树在取环境能力找不到自己的 ScopeContext 时，会到它那里找。
    /// <para>
    /// 绑定后不需要再传 View 的上下文；不调用则用渲染时 View 的 Context。
    /// 绑定变化会触发重渲（对象内容可能依赖上下文）。
    /// </para>
    /// </summary>
    public void BindContext(UIContext context)
    {
        lock (FrameworkSync.Gate)
        {
            if (ReferenceEquals(BoundContext, context))
                return;
            BoundContext = context;
            Invalidate();
        }
    }

    /// <summary>解除显式绑定：恢复为使用渲染 View 的 Context。</summary>
    public void UnbindContext() => BindContext(null);

    #region 焦点链

    private readonly HashSet<ScopeObject> persistentFocus = [];
    private readonly Dictionary<ScopeObject, ScopeHit> positionFocus = new();
    private readonly List<ScopeObject> focusUnion = [];
    private readonly List<ScopeObject> previousFocus = [];

    /// <summary>当前焦点对象（常焦点 ∪ 位置焦点，无重复）。</summary>
    public IReadOnlyList<ScopeObject> Focus
    {
        get
        {
            lock (FrameworkSync.Gate)
                return focusUnion.ToArray();
        }
    }

    /// <summary>把「位置焦点」交给射线命中的对象；没命中则清空位置焦点（常焦点不受影响）。</summary>
    public void FocusAt(ScopeRay worldRay)
    {
        lock (FrameworkSync.Gate)
        {
            positionFocus.Clear();
            if (TryPick(worldRay, out var hit))
                positionFocus[hit.Target] = hit;
            ApplyFocusDiff();
        }
    }

    /// <summary>把「位置焦点」直接交给指定对象（<c>null</c> 清空位置焦点）。</summary>
    public void SetFocusPosition(ScopeObject target, ScopeHit hit = default)
    {
        lock (FrameworkSync.Gate)
        {
            positionFocus.Clear();
            if (target != null)
                positionFocus[target] = hit;
            ApplyFocusDiff();
        }
    }

    /// <summary>清空位置焦点（常焦点不变）。</summary>
    public void ClearFocusPosition()
    {
        lock (FrameworkSync.Gate)
        {
            if (positionFocus.Count == 0)
                return;
            positionFocus.Clear();
            ApplyFocusDiff();
        }
    }

    /// <summary>整体替换常焦点名单。</summary>
    public void SetPersistentFocus(IEnumerable<ScopeObject> targets)
    {
        lock (FrameworkSync.Gate)
        {
            persistentFocus.Clear();
            if (targets != null)
                foreach (var t in targets)
                    if (t != null)
                        persistentFocus.Add(t);
            ApplyFocusDiff();
        }
    }

    /// <summary>追加常焦点。</summary>
    public void AddPersistentFocus(ScopeObject target)
    {
        ArgumentNullException.ThrowIfNull(target);
        lock (FrameworkSync.Gate)
        {
            if (persistentFocus.Add(target))
                ApplyFocusDiff();
        }
    }

    /// <summary>移除常焦点。</summary>
    public void RemovePersistentFocus(ScopeObject target)
    {
        lock (FrameworkSync.Gate)
        {
            if (target != null && persistentFocus.Remove(target))
                ApplyFocusDiff();
        }
    }

    /// <summary>
    /// 基于<b>并集</b>做差异派发（与 UI 的焦点系统同一套语义）：
    /// 离开并集的调 <see cref="ScopeObject.WhenFocusLost"/>，新进并集的调
    /// <see cref="ScopeObject.WhenFocus(ScopeHit)"/>（位置焦点，带命中）/ <see cref="ScopeObject.WhenFocus()"/>（常焦点）。
    /// </summary>
    private void ApplyFocusDiff()
    {
        lock (FrameworkSync.Gate)
            ApplyFocusDiffCore();
    }

    private void ApplyFocusDiffCore()
    {
        focusUnion.Clear();
        foreach (var w in persistentFocus)
            focusUnion.Add(w);
        foreach (var kv in positionFocus)
            if (!persistentFocus.Contains(kv.Key))
                focusUnion.Add(kv.Key);

        foreach (var previous in previousFocus)
            if (!focusUnion.Contains(previous))
                previous.WhenFocusLost();

        foreach (var current in focusUnion)
            if (!previousFocus.Contains(current))
            {
                if (positionFocus.TryGetValue(current, out var hit))
                    current.WhenFocus(hit);
                else
                    current.WhenFocus();
            }

        previousFocus.Clear();
        previousFocus.AddRange(focusUnion);
    }

    #endregion

    /// <summary>
    /// 布局管线：从根开始刷新整棵对象树的 <see cref="ScopeObject.WorldMatrix"/>。
    /// 顶点管线（渲染）与拾取都先走这一步，再读缓存的世界矩阵。
    /// </summary>
    public void Layout()
    {
        lock (FrameworkSync.Gate)
            UpdateLayout(Matrix4x4d.Identity);
    }

    private readonly List<Func<ScopeRay, ScopeHit, bool>> hitTestFilters = [];

    /// <summary>
    /// 拾取（命中检测）的追加条件（检测流程）：<c>+= lambda</c> 添加、<c>-= lambda</c> 删除。
    /// <para>
    /// 每个候选命中在比较远近之前依次调用这些回调；任一返回 <c>false</c> 就作废这次候选，
    /// 继续找更远的候选（不会因为最近的对象被否决就返回空）。回调参数：
    /// <c>ray</c> 世界空间射线，<c>hit</c> 已经填好 <c>Target / Distance / LocalPoint / WorldPoint / UV</c> 的候选命中。
    /// </para>
    /// <para>
    /// 裁剪（<see cref="ScopeContainer.ClipChildren"/>）的「命中点必须在裁剪区内」是更前置的硬性条件，
    /// 先于这些过滤器生效。
    /// </para>
    /// </summary>
    public event Func<ScopeRay, ScopeHit, bool> HitTestFilter
    {
        add
        {
            lock (FrameworkSync.Gate)
            {
                if (value != null)
                    hitTestFilters.Add(value);
            }
        }
        remove
        {
            lock (FrameworkSync.Gate)
            {
                if (value != null)
                    hitTestFilters.Remove(value);
            }
        }
    }

    /// <summary>依次执行拾取过滤器：全部通过才返回 true。</summary>
    private bool PassesHitTest(ScopeRay ray, in ScopeHit candidate) =>
        PassesFilters(hitTestFilters, ray, candidate);

    private static bool PassesFilters(
        List<Func<ScopeRay, ScopeHit, bool>> filters,
        ScopeRay ray,
        in ScopeHit candidate
    )
    {
        if (filters == null)
            return true;
        for (int i = 0; i < filters.Count; i++)
        {
            if (!filters[i](ray, candidate))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 射线拾取：遍历整棵（可见的）对象树，返回沿射线最近的命中。
    /// <para>
    /// 遵守 3D Clip（命中点必须在裁剪区内）、对象的 <see cref="ScopeObject.HitTest"/>
    /// 与 <see cref="HitTestFilter"/> 的追加条件。
    /// </para>
    /// </summary>
    public bool TryPick(ScopeRay worldRay, out ScopeHit hit)
    {
        lock (FrameworkSync.Gate)
            return PickFrom(this, worldRay, double.MaxValue, out hit) != null;
    }

    /// <summary>
    /// 受限射线拾取：只从 <paramref name="start"/> 的子树里找（对应 UI 的
    /// <c>UIContainer.HitTest</c> / <c>GetWidgetAt</c>），并且只考虑距离 ≤
    /// <paramref name="maxDistance"/> 的命中。返回值是最近的对象（没有则 <c>null</c>）。
    /// <para>
    /// 容器命中后会递归进它的子对象找真正碰到的控件；祖先容器的裁剪区
    /// （<see cref="ScopeContainer.ClipChildren"/>）照样生效。
    /// </para>
    /// </summary>
    public ScopeObject PickFrom(
        ScopeObject start,
        ScopeRay worldRay,
        double maxDistance,
        out ScopeHit hit
    )
    {
        lock (FrameworkSync.Gate)
            return PickFromCore(start, worldRay, maxDistance, out hit);
    }

    private ScopeObject PickFromCore(
        ScopeObject start,
        ScopeRay worldRay,
        double maxDistance,
        out ScopeHit hit
    )
    {
        ArgumentNullException.ThrowIfNull(start);
        hit = default;
        if (maxDistance <= 0d)
            return null;

        Layout();

        // start 不在根下时，祖先容器的裁剪区也要继承
        ScopeClipVolume inheritedClip = default;
        if (!ReferenceEquals(start, this))
        {
            var ancestors = new List<ScopeContainer>();
            for (var p = start.Parent; p != null; p = p.Parent)
            {
                if (p is ScopeContainer container)
                    ancestors.Add(container);
            }
            for (int i = ancestors.Count - 1; i >= 0; i--)
            {
                var container = ancestors[i];
                if (container.ClipChildren.Value)
                {
                    inheritedClip = inheritedClip.Intersect(
                        container.LocalClipVolume.Transformed(container.WorldMatrix)
                    );
                }
            }
        }

        bool found = false;
        double best = maxDistance;
        PickWalk(start, worldRay, inheritedClip, hitTestFilters, ref found, ref best, ref hit);
        return found ? hit.Target : null;
    }

    internal static void PickWalk(
        ScopeObject obj,
        ScopeRay worldRay,
        ScopeClipVolume inheritedClip,
        List<Func<ScopeRay, ScopeHit, bool>> filters,
        ref bool found,
        ref double best,
        ref ScopeHit hit
    )
    {
        lock (FrameworkSync.Gate)
            PickWalkCore(obj, worldRay, inheritedClip, filters, ref found, ref best, ref hit);
    }

    private static void PickWalkCore(
        ScopeObject obj,
        ScopeRay worldRay,
        ScopeClipVolume inheritedClip,
        List<Func<ScopeRay, ScopeHit, bool>> filters,
        ref bool found,
        ref double best,
        ref ScopeHit hit
    )
    {
        if (!obj.Visible)
            return;

        // 容器带 ClipChildren → 裁剪区与本容器的盒求交（世界空间）
        ScopeClipVolume clip = inheritedClip;
        if (obj is ScopeContainer container && container.ClipChildren.Value)
            clip = clip.Intersect(container.LocalClipVolume.Transformed(obj.WorldMatrix));

        if (Matrix4x4d.Invert(obj.WorldMatrix, out var inv))
        {
            var localRay = new ScopeRay(
                Vector3d.Transform(worldRay.Origin, inv),
                Vector3d.TransformNormal(worldRay.Direction, inv)
            );

            if (obj.TryPick(localRay, out var localHit))
            {
                // 本地空间命中的距离不是世界距离（对象带缩放时差一个比例）：
                // 把命中点换回世界空间再投影到射线上得到真正的世界距离。
                Vector3d localWorldPoint = Vector3d.Transform(localHit.LocalPoint, obj.WorldMatrix);
                double worldDistance = Vector3d.Dot(localWorldPoint - worldRay.Origin, worldRay.Direction);
                if (worldDistance > 0d && worldDistance < best)
                {
                    Vector3d worldPoint = worldRay.PointAt(worldDistance);
                    // 裁剪：命中点必须在裁剪区内（硬性前提）
                    if (clip.Contains(worldPoint))
                    {
                        localHit.Target = obj;
                        localHit.Distance = worldDistance;
                        localHit.WorldPoint = worldPoint;
                        // 对象的补充判定（例如 ScopeScreen：点上没控件就不算命中）
                        // + 追加的检测流程（HitTestFilter）
                        if (obj.HitTest(localHit) && PassesFilters(filters, worldRay, localHit))
                        {
                            best = worldDistance;
                            hit = localHit;
                            found = true;
                        }
                    }
                }
            }
        }

        if (obj is ScopeContainer childrenOwner)
        {
            var children = childrenOwner.ChildrenRaw;
            for (int i = 0; i < children.Count; i++)
                PickWalkCore(children[i], worldRay, clip, filters, ref found, ref best, ref hit);
        }
    }
}
