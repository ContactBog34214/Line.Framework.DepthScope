using System.Numerics;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.DepthScope.Graphics;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Scene;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 3D 里的 2D UI 屏：把一个 <see cref="UIRootContainer"/> 的 UI 子树渲染到离屏纹理，
/// 再作为一张不受光照的贴图 quad 贴在 Scope 里（正对 -Z，默认相机在 -Z 侧）。
/// <para>
/// <b>驱动方式</b>：在渲染线程上调用 <see cref="Render"/> 重新合成 UI 子树并画到离屏纹理；
/// 因为纹理内容变了不会自动触发 ScopeView 重渲（Scope 的版本号没变），
/// 需要调用方在 <see cref="Render"/> 之后让 Scope 重渲（例如 <c>scope.Invalidate()</c>，
/// 或者场景里本来就有别的动画每帧在改 Scope）。
/// </para>
/// <para>
/// 离屏目标用 UI 渲染器管线的输出格式（它只接受与初始化 Swapchain 相同格式的目标），
/// 纹理在 <see cref="Render"/> 里首次创建，尺寸变化时会重建。
/// </para>
/// </summary>
public sealed class ScopeScreen : ScopeObject
{
    private readonly IGraphicsDevice device;
    private readonly UIRendererModule uiRenderer;
    private readonly UIRootContainer root = new();
    private readonly ScopeMaterial material = new() { Unlit = true };

    private Vector2 size;
    private IRenderTarget target;
    private PixelFormat targetFormat;

    /// <param name="device">渲染线程所属设备（离屏目标在它上面创建）。</param>
    /// <param name="uiRenderer">UI 渲染器模块（用它的 Render(root, target) 画子树）。</param>
    /// <param name="size">屏幕世界尺寸（也决定离屏纹理的像素大小）。</param>
    public ScopeScreen(IGraphicsDevice device, UIRendererModule uiRenderer, Vector2 size)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.uiRenderer = uiRenderer ?? throw new ArgumentNullException(nameof(uiRenderer));
        this.size = new Vector2(MathF.Max(1f, size.X), MathF.Max(1f, size.Y));
        root.Name = "ScopeScreen.Root";
        Material = material;
    }

    /// <summary>UI 子树的根容器：往它下面 AddChild 控件即可。</summary>
    public UIRootContainer Root => root;

    /// <summary>屏幕的世界尺寸（= UI 子树按 1:1 像素布局的尺寸）。</summary>
    public Vector2 Size
    {
        get => size;
        set
        {
            var v = new Vector2(MathF.Max(1f, value.X), MathF.Max(1f, value.Y));
            if (size == v)
                return;
            size = v;
            InvalidateContent();
        }
    }

    /// <summary>把 UI 子树合成并渲染到离屏纹理。必须在渲染线程上调用。</summary>
    public void Render()
    {
        uint w = (uint)MathF.Ceiling(size.X);
        uint h = (uint)MathF.Ceiling(size.Y);
        EnsureTarget(w, h);
        uiRenderer.Render(root, target);
    }

    private void EnsureTarget(uint width, uint height)
    {
        // UI 渲染器的管线按交换链格式建的：目标格式必须与它一致
        PixelFormat format =
            uiRenderer.Swapchain?.RenderTarget?.OutputFormat.ColorAttachments is { Length: > 0 } a
                ? a[0].Format
                : PixelFormat.R8G8B8A8UNorm;

        if (target != null && target.Width == width && target.Height == height && targetFormat == format)
            return;

        if (target != null)
            device.DisposeWhenIdle(target);

        target = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = width,
                Height = height,
                ColorFormats = [format],
            }
        );
        targetFormat = format;

        // 材质贴图指向新的离屏纹理（Texture 的 setter 会通知 Scope 版本 +1）
        material.Texture = target.ColorTextures[0];
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer)
    {
        float hw = size.X * 0.5f;
        float hh = size.Y * 0.5f;
        var white = new RgbaFloat(1f, 1f, 1f, 1f);
        var normal = new Vector3(0f, 0f, -1f); // 朝 -Z（默认相机方向）；Unlit 材质下会被置零

        var tl = new ScopeVertex(new Vector3(-hw, -hh, 0f), normal, white, new Vector2(0f, 0f));
        var bl = new ScopeVertex(new Vector3(-hw, hh, 0f), normal, white, new Vector2(0f, 1f));
        var tr = new ScopeVertex(new Vector3(hw, -hh, 0f), normal, white, new Vector2(1f, 0f));
        var br = new ScopeVertex(new Vector3(hw, hh, 0f), normal, white, new Vector2(1f, 1f));

        // 绕序：从 -Z 侧（相机一侧）看逆时针
        writer.Quad(tl, bl, tr, br);
    }
}
