using System.Numerics;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 构建对象本地顶点时提供的「呈现上下文」：当前 View 的缩放与渲染像素尺寸。
/// <para>
/// 大多数几何（Box / Ball / Grid / OBJ）不关心这个；需要按分辨率重画的内容
/// （例如 <c>ScopeScreen</c> 这类 2D UI 屏）可以据此决定自己的贴图分辨率，
/// 就像 UI 的 <c>UIWidget.BuildContent</c> 收到缩放后的尺寸 / <c>RenderScale</c> 一样。
/// </para>
/// </summary>
/// <param name="Scale">View 的累积缩放（祖先链 Scale × 自身 Scale），即控件被放大/缩小的倍数。</param>
/// <param name="PixelSize">View 本次实际渲染的像素尺寸（控件像素尺寸 × 超采样倍率）。</param>
public readonly record struct ScopeBuildContext(float Scale, Vector2 PixelSize);
