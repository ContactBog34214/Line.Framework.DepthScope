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
        get
        {
            lock (FrameworkSync.Gate)
                return texture;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(texture, value))
                    return;
                texture = value;
                NotifyChanged();
            }
        }
    }

    /// <summary>材质色（与顶点色、对象透明度相乘）。</summary>
    public DynamicValue<RgbaFloat> Color
    {
        get
        {
            lock (FrameworkSync.Gate)
                return color;
        }
        set
        {
            lock (FrameworkSync.Gate)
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
    }

    private void HandleChanged(RgbaFloat _) => NotifyChanged();

    /// <summary>
    /// 是否不受光照（原色输出，亮度 = 顶点色 × 材质色 × 贴图）。
    /// <para>合并顶点时会把法线清零；着色器约定「法线长度为 0 = 无光照」。</para>
    /// </summary>
    public bool Unlit
    {
        get
        {
            lock (FrameworkSync.Gate)
                return unlit;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (unlit == value)
                    return;
                unlit = value;
                NotifyChanged();
            }
        }
    }

    private bool unlit;

    private DynamicValue<float> metallic = new(0f);
    private DynamicValue<float> roughness = new(0.8f);
    private DynamicValue<float> normalStrength = new(1f);
    private ITexture normalTexture;

    /// <summary>金属度（0 = 绝缘体，1 = 金属；PBR 的 F0 在 0.04 与反照率间混合）。</summary>
    public DynamicValue<float> Metallic
    {
        get
        {
            lock (FrameworkSync.Gate)
                return metallic;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(metallic, value))
                    return;
                if (metallic != null)
                    metallic.OnChange -= HandleFloatChanged;
                metallic = value ?? new(0f);
                metallic.OnChange += HandleFloatChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>粗糙度（0..1，默认 0.8；越小高光越锐利）。</summary>
    public DynamicValue<float> Roughness
    {
        get
        {
            lock (FrameworkSync.Gate)
                return roughness;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(roughness, value))
                    return;
                if (roughness != null)
                    roughness.OnChange -= HandleFloatChanged;
                roughness = value ?? new(0.8f);
                roughness.OnChange += HandleFloatChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>法线强度（默认 1；0 = 完全忽略法线贴图）。</summary>
    public DynamicValue<float> NormalStrength
    {
        get
        {
            lock (FrameworkSync.Gate)
                return normalStrength;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(normalStrength, value))
                    return;
                if (normalStrength != null)
                    normalStrength.OnChange -= HandleFloatChanged;
                normalStrength = value ?? new(1f);
                normalStrength.OnChange += HandleFloatChanged;
                NotifyChanged();
            }
        }
    }

    /// <summary>
    /// 法线贴图（切线空间；<c>null</c> = 平坦法线）。
    /// <para>
    /// 切线基用屏幕导数在片元里算，不需要顶点切线/副切线；纹理需以
    /// <see cref="TextureUsage.Sampled"/> 创建。
    /// </para>
    /// </summary>
    public ITexture NormalTexture
    {
        get
        {
            lock (FrameworkSync.Gate)
                return normalTexture;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(normalTexture, value))
                    return;
                normalTexture = value;
                NotifyChanged();
            }
        }
    }

    private void HandleFloatChanged(float _) => NotifyChanged();

    /// <summary>是否走透明段（不写深度、按距离排序）。</summary>
    public bool Transparent
    {
        get
        {
            lock (FrameworkSync.Gate)
                return transparent;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (transparent == value)
                    return;
                transparent = value;
                NotifyChanged();
            }
        }
    }

    /// <summary>由显式材质归属（<see cref="ScopeObject.Material"/>）触发，对象自己没有订阅它。</summary>
    private Action<ScopeMaterial> changed;

    internal event Action<ScopeMaterial> Changed
    {
        add
        {
            lock (FrameworkSync.Gate)
                changed += value;
        }
        remove
        {
            lock (FrameworkSync.Gate)
                changed -= value;
        }
    }

    /// <summary>通知引用了自己的对象：材质参数变了。</summary>
    internal void NotifyChanged()
    {
        lock (FrameworkSync.Gate)
            changed?.Invoke(this);
    }
}
