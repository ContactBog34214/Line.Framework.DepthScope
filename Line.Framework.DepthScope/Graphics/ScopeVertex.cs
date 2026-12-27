using System.Numerics;
using System.Runtime.InteropServices;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Graphics;

/// <summary>
/// 3D 顶点：世界/局部空间的位置、法线、顶点色与 UV。
/// <para>
/// 与 UI 的 <see cref="Line.Framework.UI.Vertex"/> 不同，这里是<b>纯数值</b>结构：
/// 没有资源集之类的托管引用，可以整段拷贝上 GPU。
/// 坐标约定：+X 右、+Y 下、+Z 朝屏幕里（右手系，相机沿 +Z 看），
/// 根空间 1 单位 = 1 个 UI offset。
/// </para>
/// </summary>
[StructLayout(LayoutKind.Explicit, Size = SizeInBytes)]
public struct ScopeVertex
{
    /// <summary>顶点字节数（48）。</summary>
    public const int SizeInBytes = 60;

    /// <summary>位置。</summary>
    [FieldOffset(0)]
    public Vector3 Position;

    /// <summary>法线（受光用，应与几何一起变换）。</summary>
    [FieldOffset(12)]
    public Vector3 Normal;

    /// <summary>顶点色（含材质色与对象透明度后的乘色）。</summary>
    [FieldOffset(24)]
    public RgbaFloat Color;

    /// <summary>纹理坐标。</summary>
    [FieldOffset(40)]
    public Vector2 UV;

    /// <summary>
    /// 材质参数：x = Metallic，y = Roughness，z = NormalStrength
    /// （由合并阶段按材质写入；对象自己产出的本地顶点里是占位值）。
    /// </summary>
    [FieldOffset(48)]
    public Vector3 Material;

    public ScopeVertex(
        Vector3 position,
        Vector3 normal,
        RgbaFloat color,
        Vector2 uv = default,
        Vector3 material = default
    )
    {
        Position = position;
        Normal = normal;
        Color = color;
        UV = uv;
        Material = material;
    }
}
