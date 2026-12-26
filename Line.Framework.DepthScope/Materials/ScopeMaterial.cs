using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Materials;

/// <summary>
/// 3D 材质：颜色 + 可选贴图 + 透明分类。
/// <para>
/// 材质色与贴图都在合并 / 着色时乘进结果：<c>顶点色 × 材质色 × 贴图采样 × 光照</c>；
/// <see cref="Transparent"/> 决定顶点落到不透明段还是透明段（透明段单独一条管线、
/// 不写深度、按到相机的距离从远到近排序）。
/// </para>
/// <para>材质对象可共享；改属性会让所有引用它的对象在下一帧重排（顶点缓存不失效）。</para>
/// </summary>
public sealed class ScopeMaterial
{
    private DynamicValue<RgbaFloat> color = new(new RgbaFloat(1f, 1f, 1f, 1f));
    private bool transparent;
    private ITexture texture;

    /// <summary>
    /// 贴图（采样坐标是顶点 UV）；<c>null</c> = 不采样（片元按白色处理）。
    /// <para>纹理需以 <see cref="TextureUsage.Sampled"/> 创建；绑定的采样器用设备的默认采样器。</para>
    /// </summary>
    public ITexture Texture
    {
        get => texture;
        set
        {
            if (ReferenceEquals(texture, value))
                return;
            texture = value;
            Changed?.Invoke(this);
        }
    }

    /// <summary>材质色（与顶点色、对象透明度相乘）。</summary>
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
            Changed?.Invoke(this);
        }
    }

    private void HandleChanged(RgbaFloat _) => Changed?.Invoke(this);

    /// <summary>
    /// 是否不受光照（原色输出，亮度 = 顶点色 × 材质色 × 贴图）。
    /// <para>合并顶点时会把法线清零；着色器约定「法线长度为 0 = 无光照」。</para>
    /// </summary>
    public bool Unlit
    {
        get => unlit;
        set
        {
            if (unlit == value)
                return;
            unlit = value;
            Changed?.Invoke(this);
        }
    }

    private bool unlit;

    /// <summary>是否走透明段（不写深度、按距离排序）。</summary>
    public bool Transparent
    {
        get => transparent;
        set
        {
            if (transparent == value)
                return;
            transparent = value;
            Changed?.Invoke(this);
        }
    }

    /// <summary>由显式材质归属（<see cref="ScopeObject.Material"/>）触发，对象自己没有订阅它。</summary>
    internal event Action<ScopeMaterial> Changed;

    /// <summary>通知引用了自己的对象：材质参数变了。</summary>
    internal void NotifyChanged() => Changed?.Invoke(this);
}
