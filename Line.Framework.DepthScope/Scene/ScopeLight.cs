using Line.Framework.DepthScope.Graphics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Scene;

/// <summary>光源类型。</summary>
public enum ScopeLightType
{
    /// <summary>方向光（平行光）：方向由 <see cref="ScopeLight.Direction"/> 经世界变换得出，不衰减。</summary>
    Directional = 0,

    /// <summary>点光源：位置就是节点自己的 <see cref="ScopeObject.Position"/>（经世界变换），照到 <see cref="Range"/> 处平滑归零。</summary>
    Point = 1,
}

/// <summary>
/// 一盏光源 —— 也是场景树里的一个普通 <see cref="ScopeObject"/>（直接 <c>AddChild</c> 进容器 / Scope）。
/// <para>
/// 它和顶点一样吃 <b>布局管线</b>的世界变换：点光的位置 = 节点原点经世界矩阵变换；
/// 方向光的方向 = <see cref="Direction"/> 经世界矩阵的法线变换（所以挂在旋转的容器下跟着转）。
/// 顶点管线的合并阶段（<c>ScopeGeometryComposer</c>）在遍历对象树时顺手收集光源，
/// 和取几何完全同一条路径 —— 没有单独的光源列表，也没有脱离树的坐标。
/// </para>
/// <para>
/// 最多 <see cref="Scope.MaxLights"/> 盏参与着色（按遍历顺序取前面几盏）；
/// 不可见（<see cref="ScopeObject.Visible"/>）的光不参与。
/// </para>
/// </summary>
public sealed class ScopeLight : ScopeObject
{
    private ScopeLightType type = ScopeLightType.Directional;
    private DynamicValue<RgbaFloat> color = new(new RgbaFloat(1f, 1f, 1f, 1f));
    private DynamicValue<float> intensity = new(1f);
    private DynamicValue<Vector3d> direction = new(new Vector3d(0.3d, -0.7d, -0.5d));
    private DynamicValue<float> range = new(500f);
    private DynamicValue<bool> castShadows = new(false, false);
    private DynamicValue<float> shadowBias = new(0.003f);

    public ScopeLight()
    {
        Name = "Light";
    }

    /// <summary>类型（方向光 / 点光）。</summary>
    public ScopeLightType Type
    {
        get => type;
        set
        {
            if (type == value)
                return;
            type = value;
            NotifyChanged();
        }
    }

    /// <summary>颜色（rgb；乘在强度上）。</summary>
    public DynamicValue<RgbaFloat> Color
    {
        get => color;
        set
        {
            if (ReferenceEquals(color, value))
                return;
            if (color != null)
                color.OnChange -= HandleChanged;
            color = value ?? new(new RgbaFloat(1f, 1f, 1f, 1f));
            color.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    /// <summary>强度（乘在颜色上）。</summary>
    public DynamicValue<float> Intensity
    {
        get => intensity;
        set
        {
            if (ReferenceEquals(intensity, value))
                return;
            if (intensity != null)
                intensity.OnChange -= HandleChanged;
            intensity = value ?? new(1f);
            intensity.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    /// <summary>
    /// 方向（仅方向光用）：<b>本地空间</b>里「指向光源」的方向（渲染时经世界矩阵的法线变换，并归一化）。
    /// </summary>
    public DynamicValue<Vector3d> Direction
    {
        get => direction;
        set
        {
            if (ReferenceEquals(direction, value))
                return;
            if (direction != null)
                direction.OnChange -= HandleChanged;
            direction = value ?? new(new Vector3d(0.3d, -0.7d, -0.5d));
            direction.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    /// <summary>照射半径（仅点光用）：超过它完全衰减为 0。</summary>
    public DynamicValue<float> Range
    {
        get => range;
        set
        {
            if (ReferenceEquals(range, value))
                return;
            if (range != null)
                range.OnChange -= HandleChanged;
            range = value ?? new(500f);
            range.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    /// <summary>
    /// 是否投射阴影（默认 <c>false</c>；目前只支持方向光：每个 Scope 只有第一盏
    /// 开了此开关的方向光参与阴影贴图，点光阴影后续再做）。
    /// </summary>
    public DynamicValue<bool> CastShadows
    {
        get => castShadows;
        set
        {
            if (ReferenceEquals(castShadows, value))
                return;
            if (castShadows != null)
                castShadows.OnChange -= HandleChanged;
            castShadows = value ?? new(false, false);
            castShadows.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    /// <summary>阴影深度偏移（正交深度 0..1 空间；默认 0.003，调大减轻粉刺、调小防止阴影脱离）。</summary>
    public DynamicValue<float> ShadowBias
    {
        get => shadowBias;
        set
        {
            if (ReferenceEquals(shadowBias, value))
                return;
            if (shadowBias != null)
                shadowBias.OnChange -= HandleChanged;
            shadowBias = value ?? new(0.003f);
            shadowBias.OnChange += HandleChanged;
            NotifyChanged();
        }
    }

    private void HandleChanged<T>(T _) => NotifyChanged();

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        // 光源没有几何：位置/方向在顶点管线的遍历里按世界矩阵收集
    }
}
