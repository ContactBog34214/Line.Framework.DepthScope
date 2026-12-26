using System.Numerics;
using Line.Framework.UI;

namespace Line.Framework.DepthScope.Scene;

/// <summary>
/// 构建对象本地顶点时提供的「呈现上下文」：当前 View 的缩放与渲染像素尺寸，
/// 以及<b>本次渲染该 Scope 的 View 的 UI 上下文</b>（<see cref="ViewContext"/>）。
/// <para>
/// 大多数几何（Box / Ball / Grid / OBJ）不关心这个；需要按分辨率重画的内容
/// （例如 <c>ScopeScreen</c> 这类 2D UI 屏）可以据此决定自己的贴图分辨率，
/// 就像 UI 的 <c>UIWidget.BuildContent</c> 收到缩放后的尺寸 / <c>RenderScale</c> 一样。
/// </para>
/// <para>
/// <b>为什么 View 的 Context 走参数而不是环境变量</b>：<see cref="Scope"/> 只是数据，
/// 可以被多个 View 同时呈现（每个 View 的上下文可能不同）。用「当前正在渲染的 View」
/// 这种隐式状态，在多视图 / 异步渲染 / 嵌套 UI 屏时会拿错。
/// </para>
/// </summary>
/// <param name="Scale">View 的累积缩放（祖先链 Scale × 自身 Scale），即控件被放大/缩小的倍数。</param>
/// <param name="PixelSize">View 本次实际渲染的像素尺寸（控件像素尺寸 × 超采样倍率）。</param>
/// <param name="ViewContext">
/// 本次渲染该 Scope 的 View 的 UI 上下文（<c>ScopeView.Context</c>）；可为 <c>null</c>。
/// 对象取环境能力时作为「Scope 未绑定 Context」时的回退，见 <see cref="ScopeObject.TryGetCapability{T}"/>。
/// </param>
public readonly record struct ScopeBuildContext(
    float Scale,
    Vector2 PixelSize,
    UIContext ViewContext = null
);
