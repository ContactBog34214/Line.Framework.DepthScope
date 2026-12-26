using System.Numerics;
using Line.Framework.Types;
using Line.Framework.DepthScope.Graphics;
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

    /// <summary>所属容器；<c>null</c> 表示尚未挂到任何容器。</summary>
    public ScopeContainer Parent { get; internal set; }

    #endregion

    #region 变换

    private Vector3 position;
    private Vector3 rotation;
    private Vector3 scale = Vector3.One;

    /// <summary>本地位置（相对父容器原点）。</summary>
    public Vector3 Position
    {
        get => position;
        set
        {
            if (position == value)
                return;
            position = value;
            NotifyChanged();
        }
    }

    /// <summary>
    /// 三向旋转（度）：X / Y / Z 三个分量，依次绕 X、Y、Z 轴旋转（X → Y → Z）。
    /// <para>
    /// 顺序选成这个是为了让 <c>(俯仰, 水平角, 0)</c> 表现得像第一人称相机：
    /// 先在本地的 X（右）轴上俯仰，再绕世界 Y 轴转向 —— 不会因为转向而带出倾侧。
    /// </para>
    /// </summary>
    public Vector3 Rotation
    {
        get => rotation;
        set
        {
            if (rotation == value)
                return;
            rotation = value;
            NotifyChanged();
        }
    }

    /// <summary>本地缩放（普通倍数，同时作用于自身几何与子对象的位置）。</summary>
    public Vector3 Scale
    {
        get => scale;
        set
        {
            if (scale == value)
                return;
            scale = value;
            NotifyChanged();
        }
    }

    /// <summary>是否可见（不可见的整棵子树不参与绘制）。</summary>
    public bool Visible
    {
        get => visible;
        set
        {
            if (visible == value)
                return;
            visible = value;
            NotifyChanged();
        }
    }

    private bool visible = true;

    private float opacity = 1f;

    /// <summary>自身不透明度（沿父链累乘后乘进顶点 alpha）。</summary>
    public float Opacity
    {
        get => opacity;
        set
        {
            float v = Math.Clamp(value, 0f, 1f);
            if (opacity == v)
                return;
            opacity = v;
            NotifyChanged();
        }
    }

    private ScopeMaterial material;
    private ScopeMaterial subscribedMaterial;

    /// <summary>
    /// 显式材质；<c>null</c> 表示沿用父级材质（最终兜底为不透明白）。
    /// </summary>
    public ScopeMaterial Material
    {
        get => material;
        set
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

    private void HandleMaterialChanged(ScopeMaterial m) => NotifyChanged();

    /// <summary>本地 → 父空间的变换矩阵（缩放 → 旋转 → 平移）。</summary>
    public Matrix4x4 GetLocalMatrix() =>
        Matrix4x4.CreateScale(scale)
        * RotationFromEuler(rotation)
        * Matrix4x4.CreateTranslation(position);

    /// <summary>
    /// 三向旋转（度）→ 旋转矩阵（行向量约定）：依次绕 X、Y、Z 旋转。
    /// <para>对象与相机共用同一个顺序，避免两处各写一份公式。</para>
    /// </summary>
    public static Matrix4x4 RotationFromEuler(Vector3 rotationDegrees)
    {
        const float Deg2Rad = MathF.PI / 180f;
        return Matrix4x4.CreateRotationX(rotationDegrees.X * Deg2Rad)
            * Matrix4x4.CreateRotationY(rotationDegrees.Y * Deg2Rad)
            * Matrix4x4.CreateRotationZ(rotationDegrees.Z * Deg2Rad);
    }

    #endregion

    #region 内容缓存

    /// <summary>内容版本号：任何使本地顶点失效的自身变化都应让它 +1。</summary>
    public long ContentVersion { get; private set; }

    /// <summary>让内容缓存失效（版本号 +1 并通知根 Scope）。</summary>
    protected void InvalidateContent()
    {
        ContentVersion++;
        NotifyChanged();
    }

    /// <summary>手工通知“我变了”：沿父链冒泡到 Scope，触发 ScopeView 重渲。</summary>
    public virtual void NotifyChanged()
    {
        Parent?.NotifyChanged();
    }

    private readonly ScopeVertexSink localVertices = new();
    private long builtVersion = -1;
    private bool built;
    private ScopeBuildContext lastContext;
    private Vector3 boundsMin;
    private Vector3 boundsMax;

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
        if (
            built
            && builtVersion == ContentVersion
            && (!DependsOnBuildContext || lastContext == context)
        )
            return;

        localVertices.Clear();
        BuildContent(localVertices, context);
        lastContext = context;
        builtVersion = ContentVersion;
        built = true;

        // 本地包围盒由顶点自动求出（没有内容时中心=原点、半径为 0）。
        if (localVertices.Count == 0)
        {
            boundsMin = Vector3.Zero;
            boundsMax = Vector3.Zero;
            return;
        }

        var span = localVertices.Span;
        Vector3 min = span[0].Position;
        Vector3 max = span[0].Position;
        for (int i = 1; i < span.Length; i++)
        {
            Vector3 p = span[i].Position;
            min = Vector3.Min(min, p);
            max = Vector3.Max(max, p);
        }
        boundsMin = min;
        boundsMax = max;
    }

    /// <summary>本地空间顶点（调用前需已 <see cref="EnsureContent"/>）。</summary>
    public ReadOnlySpan<ScopeVertex> LocalVertices => localVertices.Span;

    /// <summary>本地包围盒中心。</summary>
    public Vector3 LocalCenter => (boundsMin + boundsMax) * 0.5f;

    #endregion
}
