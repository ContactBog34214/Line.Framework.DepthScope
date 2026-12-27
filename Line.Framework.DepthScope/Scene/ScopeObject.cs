using System.Numerics;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.DepthScope.Graphics;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Materials;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 3D 版「控件」：只产出<b>本地空间</b>的顶点（位置 / 法线 / 顶点色 / UV），
/// 没有屏幕位置概念。位置与朝向由自身的局部变换表达，父容器的变换在合并时再乘上去。
/// <para>
/// 局部变换：<c>M = S × Rz × Ry × Rx × T</c>（行向量约定），
/// 即先缩放、再按 Z→Y→X 依次绕各轴旋转、最后平移；旋转角度单位为度。
/// </para>
/// <para>
/// <b>坐标系</b>：+X 右、+Y 下、+Z 朝屏幕里（右手系）；根空间 1 单位 = 1 个 UI offset。
/// </para>
/// </summary>
public abstract class ScopeObject
{
    #region 归属

    /// <summary>名称（调试 / 查找用）。</summary>
    public string Name { get; set; }

    private ScopeContainer _parent;

    /// <summary>所属容器；<c>null</c> 表示尚未挂到任何容器。</summary>
    public ScopeContainer Parent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _parent;
        }
        internal set
        {
            lock (FrameworkSync.Gate)
                _parent = value;
        }
    }

    /// <summary>本对象所属的根 <see cref="Scope"/>（沿父链找）；未挂在任何 Scope 下时为 <c>null</c>。</summary>
    public Scope RootScope
    {
        get
        {
            lock (FrameworkSync.Gate)
            {
                for (var c = this as ScopeContainer ?? Parent; c != null; c = c.Parent)
                    if (c is Scope s)
                        return s;
                return null;
            }
        }
    }

    #endregion

    #region 变换（DynamicValue：可 SetValue 触发重渲，也可挂 lambda 每帧求值）

    private DynamicValue<Vector3d> position = new(Vector3d.Zero);
    private DynamicValue<Vector3d> rotation = new(Vector3d.Zero);
    private DynamicValue<Vector3d> scale = new(Vector3d.One);
    private DynamicValue<bool> visible = new(true, false);
    private DynamicValue<float> opacity = new(1f);

    /// <summary>本地位置（相对父容器原点）。</summary>
    public DynamicValue<Vector3d> Position
    {
        get
        {
            lock (FrameworkSync.Gate)
                return position;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(position, value))
                    return;
                if (position != null)
                    position.OnChange -= HandleChanged;
                position = value ?? new(Vector3d.Zero);
                position.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>
    /// 三向旋转（度）：X / Y / Z 三个分量，依次绕 X、Y、Z 轴旋转（X → Y → Z）。
    /// <para>
    /// 顺序选成这个是为了让 <c>(俯仰, 水平角, 0)</c> 表现得像第一人称相机：
    /// 先在本地的 X（右）轴上俯仰，再绕世界 Y 轴转向 —— 不会因为转向而带出倾侧。
    /// </para>
    /// </summary>
    public DynamicValue<Vector3d> Rotation
    {
        get
        {
            lock (FrameworkSync.Gate)
                return rotation;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(rotation, value))
                    return;
                if (rotation != null)
                    rotation.OnChange -= HandleChanged;
                rotation = value ?? new(Vector3d.Zero);
                rotation.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>本地缩放（普通倍数，同时作用于自身几何与子对象的位置）。</summary>
    public DynamicValue<Vector3d> Scale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return scale;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(scale, value))
                    return;
                if (scale != null)
                    scale.OnChange -= HandleChanged;
                scale = value ?? new(Vector3d.One);
                scale.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>是否可见（不可见的整棵子树不参与绘制）。</summary>
    public DynamicValue<bool> Visible
    {
        get
        {
            lock (FrameworkSync.Gate)
                return visible;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(visible, value))
                    return;
                if (visible != null)
                    visible.OnChange -= HandleChanged;
                visible = value ?? new(true, false);
                visible.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>自身不透明度（沿父链累乘后乘进顶点 alpha，合并时夹到 0..1）。</summary>
    public DynamicValue<float> Opacity
    {
        get
        {
            lock (FrameworkSync.Gate)
                return opacity;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(opacity, value))
                    return;
                if (opacity != null)
                    opacity.OnChange -= HandleChanged;
                opacity = value ?? new(1f);
                opacity.OnChange += HandleChanged;
                NotifyChanged();
            }
        }
    }

    private void HandleChanged<T>(T _)
    {
        lock (FrameworkSync.Gate)
            NotifyChanged();
    }

    private ScopeMaterial material;
    private ScopeMaterial subscribedMaterial;

    /// <summary>
    /// 显式材质；<c>null</c> 表示沿用父级材质（最终兜底为不透明白）。
    /// </summary>
    public ScopeMaterial Material
    {
        get
        {
            lock (FrameworkSync.Gate)
                return material;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(material, value))
                    return;
                if (subscribedMaterial != null)
                    subscribedMaterial.Changed -= HandleMaterialChanged;
                material = value;
                subscribedMaterial = value;
                if (subscribedMaterial != null)
                    subscribedMaterial.Changed += HandleMaterialChanged;
                NotifyChanged();
            }
        }
    }

    private void HandleMaterialChanged(ScopeMaterial m)
    {
        lock (FrameworkSync.Gate)
            NotifyChanged();
    }

    /// <summary>本地 → 父空间的变换矩阵（缩放 → 旋转 → 平移，双精度）。</summary>
    public Matrix4x4d GetLocalMatrix()
    {
        lock (FrameworkSync.Gate)
            return Matrix4x4d.CreateScale(scale.Value)
                * RotationFromEuler(rotation.Value)
                * Matrix4x4d.CreateTranslation(position.Value);
    }

    /// <summary>世界矩阵（本地 → 世界：沿父链把各级局部矩阵乘起来，双精度）。</summary>
    public Matrix4x4d GetWorldMatrix()
    {
        lock (FrameworkSync.Gate)
        {
            Matrix4x4d world = GetLocalMatrix();
            for (var p = Parent; p != null; p = p.Parent)
                world *= p.GetLocalMatrix();
            return world;
        }
    }

    #region 布局管线

    /// <summary>
    /// 最近一次布局（<see cref="UpdateLayout"/>）得到的世界矩阵（本地 → 世界，双精度）。
    /// <para>
    /// 渲染（顶点管线）与拾取前由 <c>Scope.Layout()</c> 统一刷新，
    /// 顶点管线只读这份缓存，不再自己沿父链乘矩阵。
    /// </para>
    /// </summary>
    private Matrix4x4d worldMatrix = Matrix4x4d.Identity;

    public Matrix4x4d WorldMatrix
    {
        get
        {
            lock (FrameworkSync.Gate)
                return worldMatrix;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                worldMatrix = value;
        }
    }

    /// <summary>布局：由父级世界矩阵推出本对象的世界矩阵（容器会被 <c>ScopeContainer</c> 覆写以递归子级）。</summary>
    internal virtual void UpdateLayout(in Matrix4x4d parentWorld)
    {
        lock (FrameworkSync.Gate)
            worldMatrix = GetLocalMatrix() * parentWorld;
    }

    #endregion

    #region 焦点

    /// <summary>成为焦点（位置焦点：带这次命中的信息）。</summary>
    public virtual void WhenFocus(ScopeHit hit) { }

    /// <summary>成为焦点（常焦点）。</summary>
    public virtual void WhenFocus() { }

    /// <summary>失去全部焦点（位置焦点与常焦点都不再包含本对象）。</summary>
    public virtual void WhenFocusLost() { }

    #endregion

    #region 拾取与输入

    private ScopeInputManager input;

    /// <summary>
    /// 本对象的输入管理器（懒创建，父级自动成为它的 parent —— 沿父链组成与 UI 同构的输入树）。
    /// </summary>
    public ScopeInputManager Input
    {
        get
        {
            lock (FrameworkSync.Gate)
                return input ??= CreateInput();
        }
    }

    internal ScopeInputManager InputIfCreated
    {
        get
        {
            lock (FrameworkSync.Gate)
                return input;
        }
    }

    private ScopeInputManager CreateInput()
    {
        var m = new ScopeInputManager(this);
        m.SetParent(Parent?.Input);
        return m;
    }

    /// <summary>父级变化时把已创建的管理器挂到新的父级下。</summary>
    internal void ReparentInput()
    {
        lock (FrameworkSync.Gate)
            input?.SetParent(Parent?.Input);
    }

    /// <summary>
    /// 候选命中的补充判定（对应 UI 控件的 <c>HitTest(local, size)</c>）：
    /// <c>Scope.TryPick</c> 算出几何命中后调用；返回 <c>false</c> 时这次命中作废，
    /// 继续找更远的候选。默认 <c>true</c>。
    /// <para>例如 <c>ScopeScreen</c> 用它把「点上没有 UI 控件」的位置排除掉。</para>
    /// </summary>
    public virtual bool HitTest(in ScopeHit hit) => true;

    /// <summary>
    /// 本地空间射线拾取（<paramref name="localRay"/> 的 Direction 可以未归一化，
    /// 此时 <see cref="ScopeHit.Distance"/> 与入参同一尺度）。
    /// <para>默认实现：本地包围盒（AABB）求交 —— 对 Box 这类几何就是精确的。</para>
    /// </summary>
    public virtual bool TryPick(in ScopeRay localRay, out ScopeHit hit)
    {
        lock (FrameworkSync.Gate)
            return TryPickCore(localRay, out hit);
    }

    private bool TryPickCore(in ScopeRay localRay, out ScopeHit hit)
    {
        hit = default;
        EnsureContent(default);

        var snap = content;
        if (snap == null || snap.Vertices.Length == 0)
            return false;

        Vector3d min = snap.Min;
        Vector3d max = snap.Max;

        // 退化的轴（例如纯平面）给一点厚度，避免除 0
        const double Eps = 1e-6;
        if (max.X - min.X < Eps) { min.X -= Eps; max.X += Eps; }
        if (max.Y - min.Y < Eps) { min.Y -= Eps; max.Y += Eps; }
        if (max.Z - min.Z < Eps) { min.Z -= Eps; max.Z += Eps; }

        Vector3d o = localRay.Origin;
        Vector3d d = localRay.Direction;
        double tMin = 0d;
        double tMax = double.MaxValue;

        for (int a = 0; a < 3; a++)
        {
            double da = a == 0 ? d.X : a == 1 ? d.Y : d.Z;
            double oa = a == 0 ? o.X : a == 1 ? o.Y : o.Z;
            double lo = a == 0 ? min.X : a == 1 ? min.Y : min.Z;
            double hi = a == 0 ? max.X : a == 1 ? max.Y : max.Z;

            if (Math.Abs(da) < 1e-12)
            {
                if (oa < lo || oa > hi)
                    return false;
                continue;
            }

            double t1 = (lo - oa) / da;
            double t2 = (hi - oa) / da;
            if (t1 > t2)
                (t1, t2) = (t2, t1);

            if (t1 > tMin) tMin = t1;
            if (t2 < tMax) tMax = t2;
            if (tMin > tMax)
                return false;
        }

        if (tMax < 0d)
            return false;

        // 起点在盒内时取较远的出口面（总得给个前进方向上的命中）
        double t = tMin > 0d ? tMin : tMax;
        if (t < 0d)
            return false;

        hit = new ScopeHit
        {
            Target = this,
            Distance = t,
            LocalPoint = o + d * t,
            WorldPoint = Vector3d.Zero, // 世界坐标由 Scope.TryPick 填
            UV = default,
        };
        return true;
    }

    #endregion

    /// <summary>
    /// 三向旋转（度）→ 旋转矩阵（行向量约定）：依次绕 X、Y、Z 旋转。
    /// <para>对象与相机共用同一个顺序，避免两处各写一份公式。</para>
    /// </summary>
    public static Matrix4x4d RotationFromEuler(Vector3d rotationDegrees)
    {
        const double Deg2Rad = Math.PI / 180d;
        return Matrix4x4d.CreateRotationX(rotationDegrees.X * Deg2Rad)
            * Matrix4x4d.CreateRotationY(rotationDegrees.Y * Deg2Rad)
            * Matrix4x4d.CreateRotationZ(rotationDegrees.Z * Deg2Rad);
    }

    #endregion

    #region 内容缓存

    private long contentVersion;

    /// <summary>内容版本号：任何使本地顶点失效的自身变化都应让它 +1。</summary>
    public long ContentVersion
    {
        get
        {
            lock (FrameworkSync.Gate)
                return contentVersion;
        }
    }

    /// <summary>让内容缓存失效（版本号 +1 并通知根 Scope）。</summary>
    protected void InvalidateContent()
    {
        lock (FrameworkSync.Gate)
        {
            contentVersion++;
            NotifyChanged();
        }
    }

    /// <summary>手工通知“我变了”：沿父链冒泡到 Scope，触发 ScopeView 重渲。</summary>
    public virtual void NotifyChanged()
    {
        lock (FrameworkSync.Gate)
            Parent?.NotifyChanged();
    }

    private sealed class ContentSnapshot
    {
        public ScopeVertex[] Vertices;
        public Vector3d Min;
        public Vector3d Max;
    }

    private readonly ScopeVertexSink localVertices = new();
    private volatile ContentSnapshot content;
    private long builtVersion = -1;
    private bool built;
    private ScopeBuildContext lastContext;

    /// <summary>
    /// 从上下文取环境能力（例如 <see cref="Line.Framework.Resource.IResourceProvider"/> 资源管理器）。
    /// 查找顺序：
    /// <list type="number">
    /// <item>所属容器的 <see cref="ScopeContext"/> 链（本容器及其父容器）；</item>
    /// <item><see cref="Scope.BoundContext"/>（显式绑定的 UI 上下文）；</item>
    /// <item><paramref name="context"/> 里的渲染 View 上下文（<see cref="ScopeBuildContext.ViewContext"/>）
    /// <b>仅当 Scope 未绑定 Context</b> 时才会走到这一步。</item>
    /// </list>
    /// <para>
    /// 取不到时不抛异常：只记一次警告（每种能力全局一次），返回 <c>false</c>；
    /// 由调用方（对象）决定后续行为（通常是不渲染）。
    /// </para>
    /// </summary>
    public bool TryGetCapability<T>(in ScopeBuildContext context, out T value, string consumer = null)
    {
        lock (FrameworkSync.Gate)
            return TryGetCapabilityCore(context, out value, consumer);
    }

    private bool TryGetCapabilityCore<T>(in ScopeBuildContext context, out T value, string consumer)
    {
        var container = this as ScopeContainer ?? Parent;
        if (container != null && container.Context.TryGet<T>(out value))
            return true;

        // Scope 绑定了 Context 后就用绑定的那份：不再看渲染 View 的上下文（“绑定优先于 View”）。
        var bound = RootScope?.BoundContext;
        if (bound != null && bound.TryGet<T>(out value))
            return true;

        if (bound == null && context.ViewContext != null && context.ViewContext.TryGet<T>(out value))
            return true;

        value = default;
        ContextCapabilities.WarnOnce<T>(consumer ?? Name ?? GetType().Name);
        return false;
    }

    /// <summary>
    /// 产出本对象的本地空间顶点。只在内容版本变化（或上下文变了、且 <see cref="DependsOnBuildContext"/> 为 true）时调用。
    /// <paramref name="context"/> 是当前 View 的缩放 / 渲染像素尺寸（不需要的几何直接忽略）。
    /// </summary>
    protected abstract void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context);

    /// <summary>
    /// 内容是否依赖 <see cref="ScopeBuildContext"/>（缩放 / View 像素尺寸）。
    /// 为 true 时上下文变化会触发 <see cref="BuildContent"/> 重建（例如 UI 屏按分辨率重画）。
    /// </summary>
    protected virtual bool DependsOnBuildContext => false;

    /// <summary>
    /// 按本地顶点下标取该顶点使用的材质（<c>null</c> = 用对象自己的 <see cref="Material"/> / 继承材质）。
    /// <para>给「同一个对象里不同部分用不同材质」用（例如 <see cref="ScopeBox"/> 的六个面）。</para>
    /// </summary>
    public virtual ScopeMaterial GetVertexMaterial(int vertexIndex) => null;

    /// <summary>确认本地顶点缓存是最新的（渲染器合并前调用）。</summary>
    public void EnsureContent(ScopeBuildContext context)
    {
        lock (FrameworkSync.Gate)
        {
            if (
                built
                && builtVersion == contentVersion
                && (!DependsOnBuildContext || lastContext == context)
            )
                return;

            localVertices.Clear();
            BuildContent(localVertices, context);
            lastContext = context;
            builtVersion = contentVersion;
            built = true;

            // 本地包围盒由顶点自动求出（没有内容时中心=原点、半径为 0）。
            var span = localVertices.SpanRaw;
            var snapshot = new ContentSnapshot
            {
                Vertices = span.ToArray(),
                Min = Vector3d.Zero,
                Max = Vector3d.Zero,
            };
            if (span.Length > 0)
            {
                Vector3d min = span[0].Position;
                Vector3d max = span[0].Position;
                for (int i = 1; i < span.Length; i++)
                {
                    Vector3d p = span[i].Position;
                    min = new Vector3d(Math.Min(min.X, p.X), Math.Min(min.Y, p.Y), Math.Min(min.Z, p.Z));
                    max = new Vector3d(Math.Max(max.X, p.X), Math.Max(max.Y, p.Y), Math.Max(max.Z, p.Z));
                }
                snapshot.Min = min;
                snapshot.Max = max;
            }
            content = snapshot;
        }
    }

    /// <summary>本地空间顶点快照（线程安全；调用前需已 <see cref="EnsureContent"/>）。</summary>
    public ReadOnlySpan<ScopeVertex> LocalVertices => content?.Vertices ?? [];

    /// <summary>本地包围盒中心。</summary>
    public Vector3d LocalCenter
    {
        get
        {
            var snap = content;
            return snap == null ? Vector3d.Zero : (snap.Min + snap.Max) * 0.5d;
        }
    }

    /// <summary>本地包围盒最小角（调用前需已 <see cref="EnsureContent"/>）。</summary>
    public Vector3d LocalBoundsMin => content?.Min ?? Vector3d.Zero;

    /// <summary>本地包围盒最大角（调用前需已 <see cref="EnsureContent"/>）。</summary>
    public Vector3d LocalBoundsMax => content?.Max ?? Vector3d.Zero;

    #endregion
}
