using Line.Framework.Types;

namespace Line.Framework.DepthScope.Scene;

/// <summary>光源类型。</summary>
public enum ScopeLightType
{
    /// <summary>方向光（平行光）：只有方向，没有位置，不衰减。</summary>
    Directional = 0,

    /// <summary>点光源：有位置与照射半径 Range，平方反比衰减 + 半径处平滑归零。</summary>
    Point = 1,
}

/// <summary>
/// 一盏光源（挂在 <see cref="Scope.Lights"/> 上，最多 <see cref="Scope.MaxLights"/> 盏参与着色）。
/// <para>
/// 所有属性都是 <see cref="DynamicValue{T}"/>：改 / 挂 lambda 每帧求值都会让 Scope 版本号 +1
/// （光源自己订阅了 change 并通知所属 Scope）。
/// </para>
/// </summary>
public sealed class ScopeLight
{
    private ScopeLightType type;
    private DynamicValue<RgbaFloat> color = new(new RgbaFloat(1f, 1f, 1f, 1f));
    private DynamicValue<float> intensity = new(1f);
    private DynamicValue<Vector3d> direction = new(new Vector3d(0.3d, -0.7d, -0.5d));
    private DynamicValue<Vector3d> position = new(Vector3d.Zero);
    private DynamicValue<float> range = new(500f);

    /// <summary>参数变化（Scope 靠它把版本号 +1）。</summary>
    public event Action<ScopeLight> Changed;

    private void Notify() => Changed?.Invoke(this);

    /// <summary>类型（方向光 / 点光）。</summary>
    public ScopeLightType Type
    {
        get => type;
        set
        {
            if (type == value)
                return;
            type = value;
            Notify();
        }
    }

    /// <summary>颜色（乘在强度上；rgb 是颜色，a 暂不起作用）。</summary>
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
            Notify();
        }
    }

    /// <summary>强度（方向光 / 点光都乘在颜色上）。</summary>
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
            Notify();
        }
    }

    /// <summary>方向（仅方向光用）：<b>指向光源</b>的世界空间方向（渲染时归一化）。</summary>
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
            Notify();
        }
    }

    /// <summary>位置（仅点光用）：世界空间位置（双精度，渲染时换算成相机相对）。</summary>
    public DynamicValue<Vector3d> Position
    {
        get => position;
        set
        {
            if (ReferenceEquals(position, value))
                return;
            if (position != null)
                position.OnChange -= HandleChanged;
            position = value ?? new(Vector3d.Zero);
            position.OnChange += HandleChanged;
            Notify();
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
            Notify();
        }
    }

    private void HandleChanged<T>(T _) => Notify();
}
