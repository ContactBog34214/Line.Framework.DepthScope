using System.Numerics;
using Line.Framework.Types;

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
    public long Version => version;

    /// <summary>默认相机（ScopeView 未指定相机时使用）。</summary>
    public ScopeCamera Camera { get; } = new();

    /// <summary>
    /// 光照方向：<b>指向光源</b>的世界空间方向（合并时会归一化）。
    /// 默认光从左上方打来（+Y 向下，所以光源在上方 = Y 为负）。
    /// </summary>
    public DynamicValue<Vector3> LightDirection
    {
        get => lightDirection;
        set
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

    private DynamicValue<Vector3> lightDirection = new(new Vector3(0.3f, -0.7f, -0.5f));

    /// <summary>环境光强度（0..1，读取时夹取）：法线背向光源时保留的最小亮度。</summary>
    public DynamicValue<float> AmbientLight
    {
        get => ambient;
        set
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

    private DynamicValue<float> ambient = new(0.35f);

    private void HandleChanged<T>(T _) => version++;

    /// <inheritdoc/>
    public override void NotifyChanged() => version++;

    /// <summary>手动让版本号 +1（例如外部驱动的数据变了）。</summary>
    public void Invalidate() => version++;

    #region 焦点链

    private readonly HashSet<ScopeObject> persistentFocus = [];
    private readonly Dictionary<ScopeObject, ScopeHit> positionFocus = new();
    private readonly List<ScopeObject> focusUnion = [];
    private readonly List<ScopeObject> previousFocus = [];

    /// <summary>当前焦点对象（常焦点 ∪ 位置焦点，无重复）。</summary>
    public IReadOnlyList<ScopeObject> Focus => focusUnion;

    /// <summary>把「位置焦点」交给射线命中的对象；没命中则清空位置焦点（常焦点不受影响）。</summary>
    public void FocusAt(ScopeRay worldRay)
    {
        positionFocus.Clear();
        if (TryPick(worldRay, out var hit))
            positionFocus[hit.Target] = hit;
        ApplyFocusDiff();
    }

    /// <summary>把「位置焦点」直接交给指定对象（<c>null</c> 清空位置焦点）。</summary>
    public void SetFocusPosition(ScopeObject target, ScopeHit hit = default)
    {
        positionFocus.Clear();
        if (target != null)
            positionFocus[target] = hit;
        ApplyFocusDiff();
    }

    /// <summary>清空位置焦点（常焦点不变）。</summary>
    public void ClearFocusPosition()
    {
        if (positionFocus.Count == 0)
            return;
        positionFocus.Clear();
        ApplyFocusDiff();
    }

    /// <summary>整体替换常焦点名单。</summary>
    public void SetPersistentFocus(IEnumerable<ScopeObject> targets)
    {
        persistentFocus.Clear();
        if (targets != null)
            foreach (var t in targets)
                if (t != null)
                    persistentFocus.Add(t);
        ApplyFocusDiff();
    }

    /// <summary>追加常焦点。</summary>
    public void AddPersistentFocus(ScopeObject target)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (persistentFocus.Add(target))
            ApplyFocusDiff();
    }

    /// <summary>移除常焦点。</summary>
    public void RemovePersistentFocus(ScopeObject target)
    {
        if (target != null && persistentFocus.Remove(target))
            ApplyFocusDiff();
    }

    /// <summary>
    /// 基于<b>并集</b>做差异派发（与 UI 的焦点系统同一套语义）：
    /// 离开并集的调 <see cref="ScopeObject.WhenFocusLost"/>，新进并集的调
    /// <see cref="ScopeObject.WhenFocus(ScopeHit)"/>（位置焦点，带命中）/ <see cref="ScopeObject.WhenFocus()"/>（常焦点）。
    /// </summary>
    private void ApplyFocusDiff()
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
    public void Layout() => UpdateLayout(Matrix4x4d.Identity);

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
            if (value != null)
                hitTestFilters.Add(value);
        }
        remove
        {
            if (value != null)
                hitTestFilters.Remove(value);
        }
    }

    /// <summary>依次执行拾取过滤器：全部通过才返回 true。</summary>
    private bool PassesHitTest(ScopeRay ray, in ScopeHit candidate)
    {
        for (int i = 0; i < hitTestFilters.Count; i++)
        {
            if (!hitTestFilters[i](ray, candidate))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 射线拾取：遍历整棵（可见的）对象树，返回沿射线最近的命中。
    /// <para>遵守 3D Clip（命中点必须在裁剪区内）与 <see cref="HitTestFilter"/> 的追加条件。</para>
    /// </summary>
    public bool TryPick(ScopeRay worldRay, out ScopeHit hit)
    {
        hit = default;
        Layout();
        bool found = false;
        double best = double.MaxValue;
        PickWalk(this, worldRay, default, ref found, ref best, ref hit);
        return found;
    }

    private void PickWalk(
        ScopeObject obj,
        ScopeRay worldRay,
        ScopeClipVolume inheritedClip,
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

            if (obj.TryPick(localRay, out var localHit) && localHit.Distance > 0d && localHit.Distance < best)
            {
                Vector3d worldPoint = worldRay.PointAt(localHit.Distance);
                // 裁剪：命中点必须在裁剪区内（硬性前提）
                if (clip.Contains(worldPoint))
                {
                    localHit.Target = obj;
                    localHit.WorldPoint = worldPoint;
                    // 追加的检测流程（HitTestFilter）
                    if (PassesHitTest(worldRay, localHit))
                    {
                        best = localHit.Distance;
                        hit = localHit;
                        found = true;
                    }
                }
            }
        }

        if (obj is ScopeContainer childrenOwner)
        {
            var children = childrenOwner.Children;
            for (int i = 0; i < children.Count; i++)
                PickWalk(children[i], worldRay, clip, ref found, ref best, ref hit);
        }
    }
}
