using System.Numerics;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Rendering;
using Line.Framework.Default.IO.Input;
using Line.Framework.IO;

namespace Line.Framework.DepthScope.UIWidgets;

/// <summary>
/// 3D 视口控件：把一个 <see cref="Scope"/> 从相机看的样子渲染到离屏纹理，
/// 再当成一个 quad 合成回 UI。
/// <para>
/// <b>缩放</b>：<c>CanScale</c> 为 true（继承自 <see cref="UIContainer"/>），
/// 也就是「按缩放重画」—— 渲染目标按最终像素尺寸分配，放大了依然清晰；
/// 相机的 aspect 取同一个尺寸的宽高比，Scope 内部坐标完全不受缩放影响。
/// 目标尺寸按 64 像素一档量化，缩放动画不会逐帧重建纹理。
/// </para>
/// <para>
/// <b>透明</b>：画面背景是透明的（清成透明黑），需要实底时自己在下面垫一个
/// <c>UIBox</c> 之类的控件。
/// </para>
/// <para>
/// <b>重渲时机</b>：Scope / 相机的版本号或尺寸变了才重渲；
/// <see cref="Continuous"/> 打开时每帧都重渲（外部动画驱动用）。
/// </para>
/// </summary>
public sealed class ScopeView : UIContainer
{
    private readonly ScopeRenderer renderer;
    private readonly VertexClipper quadClipper = new();

    private Scope scope;
    private ScopeCamera camera;
    private InputManager inputSource;
    private float resolutionScale = 1f;
    private float renderDistance = 0f;
    private float renderDistanceFade = 0f;
    private float lastRenderDistance = float.NaN;
    private float lastRenderDistanceFade = float.NaN;
    private bool rgss;
    private bool asyncRender = true;
    private bool continuous;
    private bool dirty = true;

    // ---- 脏判定 ----
    private long lastScopeVersion = -1;
    private long lastCameraVersion = -1;
    private Vector2 lastPixelSize = new(float.NaN, float.NaN);
    private float lastResolutionScale = float.NaN;
    private UIContext lastViewContext;

    /// <param name="device">渲染线程所属设备。</param>
    /// <param name="quadLayout">UI 主渲染器采样纹理用的资源布局（合成 quad 用）。</param>
    /// <param name="scope">要呈现的 3D 空间。</param>
    /// <param name="camera">相机；null = 使用 <see cref="Scope.Camera"/>。</param>
    /// <param name="bufferCount">离屏槽位数（最低 1，默认 2）。</param>
    /// <param name="immediateMode">即时模式：渲染完当帧就呈现（忽略双缓冲的延迟）。</param>
    public ScopeView(
        IGraphicsDevice device,
        IResourceLayout quadLayout,
        Scope scope = null,
        ScopeCamera camera = null,
        int bufferCount = 2,
        bool immediateMode = false
    )
    {
        renderer = new ScopeRenderer(device, quadLayout, bufferCount, immediateMode);
        this.scope = scope;
        this.camera = camera;
    }

    /// <summary>要呈现的 3D 空间。</summary>
    public Scope Scope
    {
        get
        {
            lock (FrameworkSync.Gate)
                return scope;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(scope, value))
                    return;
                scope = value;
                dirty = true;
            }
        }
    }

    /// <summary>相机；<c>null</c> 表示使用 <see cref="DepthScope.Scope.Camera"/>。</summary>
    public ScopeCamera Camera
    {
        get
        {
            lock (FrameworkSync.Gate)
                return camera;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(camera, value))
                    return;
                camera = value;
                dirty = true;
            }
        }
    }

    /// <summary>
    /// 渲染视距（世界单位；&lt;= 0 = 不限制，默认 0）。
    /// <para>
    /// 按三角面裁剪：顶点到相机沿相机朝向的深度超过视距时，
    /// 该三角形会被「深度平面」截断（跨边界的面按交点截断），完全在外的剔除；
    /// 视距外是否再淡出一条带见 <see cref="RenderDistanceFade"/>。
    /// </para>
    /// </summary>
    public float RenderDistance
    {
        get
        {
            lock (FrameworkSync.Gate)
                return renderDistance;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                float v = MathF.Max(value, 0f);
                if (renderDistance == v)
                    return;
                renderDistance = v;
                dirty = true;
            }
        }
    }

    /// <summary>
    /// 渲染视距的淡出距离（世界单位；默认 0 = 硬裁）。
    /// <para>
    /// 大于 0 时，视距之外再多渲染这么远的一条带：透明度从视距边界的 1 线性淡出到
    /// 外边界（视距 + 淡出距离）的 0；这部分顶点会走透明混合。
    /// </para>
    /// </summary>
    public float RenderDistanceFade
    {
        get
        {
            lock (FrameworkSync.Gate)
                return renderDistanceFade;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                float v = MathF.Max(value, 0f);
                if (renderDistanceFade == v)
                    return;
                renderDistanceFade = v;
                dirty = true;
            }
        }
    }

    /// <summary>
    /// 超采样倍率（正数，夹在 0.05..8）：按该倍数渲染再降采样回 1×。
    /// 渲染分辨率取「较长边 × 倍数（向上取整）」，另一边按原宽高比（向上取整）。
    /// 是否用 RGSS 见 <see cref="RGSS"/>。
    /// </summary>
    public float ResolutionScale
    {
        get
        {
            lock (FrameworkSync.Gate)
                return resolutionScale;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                float v = Math.Clamp(value, 0.05f, 8f);
                if (resolutionScale == v)
                    return;
                resolutionScale = v;
                dirty = true;
            }
        }
    }

    /// <summary>
    /// 是否使用 RGSS（旋转网格 4 点）降采样；可与任意 <see cref="ResolutionScale"/> 正数倍率叠加。
    /// </summary>
    public bool RGSS
    {
        get
        {
            lock (FrameworkSync.Gate)
                return rgss;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (rgss == value)
                    return;
                rgss = value;
                dirty = true;
            }
        }
    }

    /// <summary>
    /// 锁定光标（窗口相对鼠标模式）时，用它驱动虚拟光标的位置：
    /// <see cref="Coord2.Offset"/> 是 UI 空间坐标（左上原点、像素）。为 <c>null</c>（默认）时不接管，
    /// 虚拟光标仍由鼠标增量累加。每帧 Compose 读取一次并写回输入层（锁定模式下只改虚拟位置、不挪系统光标）。
    /// </summary>
    private DynamicValue<Coord2> _cursorPosition;

    public DynamicValue<Coord2> CursorPosition
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _cursorPosition;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _cursorPosition = value;
        }
    }

    /// <summary>
    /// 异步渲染（默认开启）：上一帧的提交还没完成时不再阻塞等待，
    /// 这一帧沿用上一张已完成的纹理（<see cref="ScopeRenderer.Async"/>）。
    /// 关掉后渲染会在需要时同步等待前一次提交完成。
    /// </summary>
    public bool AsyncRender
    {
        get
        {
            lock (FrameworkSync.Gate)
                return asyncRender;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (asyncRender == value)
                    return;
                asyncRender = value;
                renderer.Async = value;
                dirty = true;
            }
        }
    }

    /// <summary>连续重渲：每帧都重新渲染（默认 false = 只在内容/相机/尺寸变化时重渲）。</summary>
    public bool Continuous
    {
        get
        {
            lock (FrameworkSync.Gate)
                return continuous;
        }
        set
        {
            lock (FrameworkSync.Gate)
                continuous = value;
        }
    }

    /// <summary>上一帧 Compose 是否真的触发了重渲（诊断用）。</summary>
    private bool lastFrameRendered;

    public bool LastFrameRendered
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lastFrameRendered;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                lastFrameRendered = value;
        }
    }

    /// <summary>上一帧提交的顶点数（诊断用）。</summary>
    public int LastVertexCount => renderer.LastVertexCount;

    private ScopeCamera ActiveCamera => camera ?? scope?.Camera;

    /// <summary>锁光标时把 <see cref="CursorPosition"/> 写回输入层的虚拟光标位置。</summary>
    private void ApplyLockedCursor()
    {
        if (CursorPosition == null || inputSource == null)
            return;
        if (inputSource.Host is not { EnableMouseRelative: true })
            return;
        if (!inputSource.TryGetHandler<MouseHandler>(out var mouse))
            return;

        Coord2 v = CursorPosition.Value;
        mouse.Position = v.Offset;
    }

    /// <inheritdoc/>
    public override (int start, int count) Compose(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale = 1f,
        UIClipRegion inheritedClip = default
    )
    {
        lock (FrameworkSync.Gate)
            return ComposeCore(arena, transform, size, opacity, frame, inheritedScale, inheritedClip);
    }

    private (int start, int count) ComposeCore(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 size,
        float opacity,
        int frame,
        float inheritedScale,
        UIClipRegion inheritedClip
    )
    {
        ArgumentNullException.ThrowIfNull(arena);

        int start = arena.Mark();
        try
        {
            if (!Visible.Value)
            {
                arena.Rewind(start);
                return (start, 0);
            }

            // 本层内容在屏幕上的实际大小 = 布局尺寸 × 累积缩放（布局尺寸本身未缩放）。
            float scale = inheritedScale * EffectiveScale;
            Vector2 pixelSize = size * scale;

            // 锁定光标时按 CursorPosition（DynamicValue<Coord2>）驱动虚拟光标
            ApplyLockedCursor();

            // 先让上一帧的成品上屏，再决定本帧要不要渲新的。
            renderer.PromotePresentation();

            if (inheritedClip.IsEmpty)
            {
                // 完全在祖级裁剪区外：没有可见内容，保持已有材质不动。
                LastFrameRendered = false;
            }
            else if (NeedsRefresh(pixelSize))
            {
                LastFrameRendered = true;
                Render(pixelSize, scale);
            }
            else
            {
                LastFrameRendered = false;
            }

            // 组透明度只在合成时乘一次：3D 画面内部按原始透明度渲染。
            float groupOpacity = Math.Clamp(
                opacity * Math.Clamp(Opacity.Value, 0f, 1f),
                0f,
                1f
            );

            WriteQuad(arena, transform, pixelSize, groupOpacity, inheritedClip);
        }
        catch (Exception ex)
        {
            arena.Rewind(start);
            Log.Error($"[DepthScope] ScopeView '{Name ?? GetType().Name}' compose failed: {ex}");
        }

        return (start, arena.Count - start);
    }

    private bool NeedsRefresh(Vector2 pixelSize)
    {
        if (scope == null)
            return false;

        var cam = ActiveCamera;
        if (cam == null)
            return false;

        if (continuous || dirty)
            return true;
        if (lastPixelSize != pixelSize)
            return true;
        if (lastResolutionScale != resolutionScale)
            return true;
        if (lastRenderDistance != renderDistance)
            return true;
        if (lastRenderDistanceFade != renderDistanceFade)
            return true;
        if (lastScopeVersion != scope.Version)
            return true;
        if (lastCameraVersion != cam.Version)
            return true;
        // 本 View 的上下文变了（例如环境服务挂上来 / 换根）：对象内容可能依赖上下文 → 重渲。
        if (!ReferenceEquals(lastViewContext, Context))
            return true;
        if (renderer.PresentedTextureSet == null)
            return true;

        return false;
    }

    private void Render(Vector2 pixelSize, float scale)
    {
        var cam = ActiveCamera;
        // 渲染分辨率 / 降采样方式都由 resolutionScale 决定，在 ScopeRenderer 里算。
        // 异步模式下槽位还没空出来时这一帧不提交：保持 last* 不变，下一帧还会再试
        // （期间继续呈现上一张已完成的纹理）。
        // 本 View 的 Context（沿 UI 父链解析）一并传下去：Scope 未绑定 Context 时，
        // 3D 对象从它取环境能力（见 ScopeBuildContext.ViewContext）。
        if (
            !renderer.Submit(
                scope,
                cam,
                pixelSize,
                resolutionScale,
                rgss,
                scale,
                Context,
                renderDistance,
                renderDistanceFade
            )
        )
            return;

        lastScopeVersion = scope.Version;
        lastCameraVersion = cam.Version;
        lastPixelSize = pixelSize;
        lastResolutionScale = resolutionScale;
        lastRenderDistance = renderDistance;
        lastRenderDistanceFade = renderDistanceFade;
        lastViewContext = Context;
        dirty = false;
    }

    private void WriteQuad(
        IArenaWriter arena,
        in Matrix3x2 transform,
        Vector2 pixelSize,
        float opacity,
        in UIClipRegion inheritedClip
    )
    {
        var textureSet = renderer.PresentedTextureSet;
        if (textureSet == null || opacity <= 0f || pixelSize.X <= 0f || pixelSize.Y <= 0f)
            return;

        var color = new RgbaFloat(1f, 1f, 1f, opacity);

        // 渲染目标尺寸是量化过的，内容只画在左上角的有效区域里，UV 上限是两者之比。
        Vector2 uvMax = renderer.PresentedUvMax;

        // 离屏目标里画面顶部对应纹理 v=0（NDC y=+1），采样时不需要 V 翻转。
        var topLeft = new Vertex(
            Vector2.Transform(Vector2.Zero, transform),
            color,
            new Vector2(0f, 0f),
            textureSet
        );
        var topRight = new Vertex(
            Vector2.Transform(new Vector2(pixelSize.X, 0f), transform),
            color,
            new Vector2(uvMax.X, 0f),
            textureSet
        );
        var bottomLeft = new Vertex(
            Vector2.Transform(new Vector2(0f, pixelSize.Y), transform),
            color,
            new Vector2(0f, uvMax.Y),
            textureSet
        );
        var bottomRight = new Vertex(
            Vector2.Transform(pixelSize, transform),
            color,
            new Vector2(uvMax.X, uvMax.Y),
            textureSet
        );

        // 祖级裁剪：quad 是离屏视口的唯一输出，必须在屏幕空间做几何裁剪。
        if (!inheritedClip.HasClip)
        {
            arena.Quad(topLeft, topRight, bottomLeft, bottomRight);
            return;
        }

        if (inheritedClip.IsEmpty)
            return;

        var clipPolygon = inheritedClip.Points;
        quadClipper.ClipAndEmit(clipPolygon, topLeft, topRight, bottomLeft, arena);
        quadClipper.ClipAndEmit(clipPolygon, topRight, bottomLeft, bottomRight, arena);
    }

    /// <summary>
    /// 把 UI 空间的指针坐标换算成 Scope 世界射线：先经本控件 view 的逆矩阵得到控件局部坐标，
    /// 再按控件实际像素尺寸反投影（指针在控件外 / 没有相机时返回 false）。
    /// </summary>
    public bool TryGetRay(Vector2 uiPoint, out ScopeRay ray)
    {
        lock (FrameworkSync.Gate)
            return TryGetRayCore(uiPoint, out ray);
    }

    private bool TryGetRayCore(Vector2 uiPoint, out ScopeRay ray)
    {
        ray = default;
        if (scope == null)
            return false;

        var cam = ActiveCamera;
        if (cam == null)
            return false;

        var view = ParentContainer?.FindView(this);
        if (view == null)
            return false;

        Vector2 size = view.Rect.Size;
        if (size.X <= 0f || size.Y <= 0f)
            return false;

        if (!Matrix3x2.Invert(view.Matrix, out var inverse))
            return false;

        Vector2 local = Vector2.Transform(uiPoint, inverse);
        if (local.X < 0f || local.Y < 0f || local.X > size.X || local.Y > size.Y)
            return false;

        return cam.TryUnproject(local, size, out ray);
    }

    /// <summary>
    /// 把输入源接到本 View 所属 Scope 的根 <c>ScopeInputManager</c> 上：
    /// 事件坐标按 <paramref name="ingressScale"/> 换算到 UI 空间，
    /// 拾取时再经 <see cref="TryGetRay"/> 转成世界射线。
    /// </summary>
    /// <param name="source">输入源（通常是 <c>InputModule.Input</c>）</param>
    /// <param name="ingressScale">窗口/UI 坐标缩放（和 UI 根容器用同一个值）</param>
    /// <param name="pointerPosition">可选：相对鼠标模式下的权威指针 UI 坐标</param>
    public void ConnectScopeInput(
        InputManager source,
        float ingressScale = 1f,
        Func<Vector2?> pointerPosition = null
    )
    {
        lock (FrameworkSync.Gate)
        {
            if (scope == null)
                throw new InvalidOperationException("ScopeView has no Scope; cannot connect input.");
            inputSource = source;
            scope.Input.ConnectTo(source, TryGetRay, ingressScale, pointerPosition);
        }
    }

    /// <inheritdoc/>
    public override void Dispose()
    {
        lock (FrameworkSync.Gate)
        {
            renderer.Dispose();
            base.Dispose();
        }
    }
}
