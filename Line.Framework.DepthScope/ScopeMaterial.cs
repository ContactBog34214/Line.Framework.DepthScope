using Line.Framework.Types;

namespace Line.Framework.DepthScope;

/// <summary>
/// 3D 材质：颜色 + 透明分类。
/// <para>
/// 首版没有贴图，也不做材质对象到管线的切换 —— 材质色在合并顶点时直接乘进顶点色，
/// 只有 <see cref="Transparent"/> 决定顶点落到不透明段还是透明段（透明段单独一条管线、
/// 不写深度、按到相机的距离从远到近排序）。
/// </para>
/// <para>材质对象可共享；改属性会让所有引用它的对象在下一帧重排（顶点缓存不失效）。</para>
/// </summary>
public sealed class ScopeMaterial
{
    private RgbaFloat color = new(1f, 1f, 1f, 1f);
    private bool transparent;

    /// <summary>材质色（与顶点色、对象透明度相乘）。</summary>
    public RgbaFloat Color
    {
        get => color;
        set
        {
            if (color.Equals(value))
                return;
            color = value;
            Changed?.Invoke(this);
        }
    }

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
