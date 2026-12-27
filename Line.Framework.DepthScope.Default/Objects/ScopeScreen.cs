using System.Numerics;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.DepthScope.Graphics;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Scene;
using Line.Framework.Graphics;
using Line.Framework.IO;
using Line.Framework.Types;
using Line.Framework.UI;

namespace Line.Framework.DepthScope.Objects;

/// <summary>
/// 3D 里的 2D UI 屏：把一个 <see cref="UIRootContainer"/> 的 UI 子树渲染到离屏纹理，
/// 再作为一张不受光照的贴图 quad 贴在 Scope 里（正对 -Z，默认相机在 -Z 侧）。
/// <para>
/// <b>分辨率</b>：UI 子树的离屏分辨率跟随 View 的实际渲染像素尺寸（<see cref="ScopeBuildContext.PixelSize"/>）——
/// 取 View 的较长轴作为本屏较长轴的像素数，另一边按屏的世界宽高比推出（向上取整）。
/// UI 子树本身仍按 <see cref="Size"/>（世界尺寸）布局：把 <c>Root.Scale</c> 设为
/// 「分辨率 / 世界尺寸」，UI 内容（文字等）就会按该倍率重新光栅化保持清晰；
/// View 的缩放（<see cref="ScopeBuildContext.Scale"/>）也通过这条链路作用到 UIContainer。
/// </para>
/// <para>
/// <b>驱动方式</b>：在渲染线程上调用 <see cref="Render"/> 重新合成 UI 子树并画到离屏纹理；
/// 因为纹理内容变了不会自动触发 ScopeView 重渲（Scope 的版本号没变），
/// 需要调用方在 <see cref="Render"/> 之后让 Scope 重渲（例如 <c>scope.Invalidate()</c>，
/// 或者场景里本来就有别的动画每帧在改 Scope）。
/// </para>
/// </summary>
public sealed class ScopeScreen : ScopeObject
{
    private readonly IGraphicsDevice device;
    private readonly UIRendererModule uiRenderer;
    private readonly UIRootContainer root = new();
    private readonly ScopeMaterial material = new() { Unlit = true };

    private DynamicValue<Vector2> size = new(new Vector2(256f, 256f));
    private ScopeBuildContext context;
    private IRenderTarget target;
    private PixelFormat targetFormat;
    private bool reportedNoContext;

    /// <param name="device">渲染线程所属设备（离屏目标在它上面创建）。</param>
    /// <param name="uiRenderer">UI 渲染器模块（用它的 Render(root, target) 画子树）。</param>
    /// <param name="size">屏幕世界尺寸（也是 UI 子树的设计/布局尺寸）。</param>
    public ScopeScreen(IGraphicsDevice device, UIRendererModule uiRenderer, Vector2 size)
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.uiRenderer = uiRenderer ?? throw new ArgumentNullException(nameof(uiRenderer));
        this.size = new DynamicValue<Vector2>(new Vector2(MathF.Max(1f, size.X), MathF.Max(1f, size.Y)));
        root.Name = "ScopeScreen.Root";
        // 整块屏都可以作为命中目标：子控件优先（前面的挡住后面的），空白处由根容器接住
        root.TouchMode = TouchMode.All;
        context = new ScopeBuildContext(1f, this.size);
        Material = material;
    }

    /// <summary>UI 子树的根容器：往它下面 AddChild 控件即可（按 <see cref="Size"/> 的世界尺寸布局）。</summary>
    public UIRootContainer Root => root;

    /// <summary>最近一次 <see cref="Render"/> 用的离屏分辨率（像素）：命中 UV 乘它得到内部 UI 坐标。</summary>
    private Vector2 lastResolution;

    public Vector2 LastResolution
    {
        get
        {
            lock (FrameworkSync.Gate)
                return lastResolution;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                lastResolution = value;
        }
    }

    /// <summary>指针最近一次命中本屏时的 UV（左上原点，0..1）。</summary>
    private Vector2 pointerUV;

    public Vector2 PointerUV
    {
        get
        {
            lock (FrameworkSync.Gate)
                return pointerUV;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                pointerUV = value;
        }
    }

    /// <summary>指针当前是否停在本屏上（由 <see cref="ScopeScreenMouseHandler"/> 维护）。</summary>
    private bool pointerInside;

    public bool PointerInside
    {
        get
        {
            lock (FrameworkSync.Gate)
                return pointerInside;
        }
        private set
        {
            lock (FrameworkSync.Gate)
                pointerInside = value;
        }
    }

    /// <summary>由指针处理器调用：更新指针是否在屏上及其 UV。</summary>
    public void SetPointer(bool inside, Vector2 uv)
    {
        lock (FrameworkSync.Gate)
        {
            PointerInside = inside;
            if (inside)
                PointerUV = uv;
        }
    }

    /// <summary>
    /// 屏内 UI 的命中测试（对应 UI 容器的 <c>HitTest</c> / <c>GetWidgetAt</c>）。
    /// <paramref name="uiPoint"/> 是屏内 UI 坐标（左上原点、像素；= UV × <see cref="LastResolution"/>）。
    /// <para>
    /// 用内部 UI 根容器的命中测试判断：命中了某个子控件（前面的控件会挡住后面的），
    /// 或者顶层容器的 <c>TouchMode</c> 本身就是 <c>All</c>（容器自己吃下点击）→ <c>true</c>；
    /// 都没碰到 → <c>false</c>。
    /// </para>
    /// <para>
    /// <b>线程安全</b>：UI 树归渲染线程所有，这里<b>只读</b>渲染线程在
    /// <see cref="Render"/> 末尾生成的命中快照（<see cref="HitSnapshot"/>），
    /// 不在输入线程上碰 UI 树 / 触发布局重建（那会和合成并发改视图集合）。
    /// </para>
    /// </summary>
    public bool HitTest(Vector2 uiPoint)
    {
        lock (FrameworkSync.Gate)
            return HitTestCore(uiPoint);
    }

    private bool HitTestCore(Vector2 uiPoint)
    {
        HitSnapshot snap = hitSnapshot;
        if (snap == null)
            return false;

        Vector2 res = snap.Resolution;
        if (uiPoint.X < 0f || uiPoint.Y < 0f || uiPoint.X >= res.X || uiPoint.Y >= res.Y)
            return false;

        if (snap.WholeScreen)
            return true; // 根容器 TouchMode == All：整块屏都是命中

        int cx = Math.Clamp((int)(uiPoint.X / snap.Cell), 0, snap.Cols - 1);
        int cy = Math.Clamp((int)(uiPoint.Y / snap.Cell), 0, snap.Rows - 1);
        return snap.Cells[cy * snap.Cols + cx];
    }

    /// <summary>按屏上 UV（0..1，左上原点）做屏内命中测试。</summary>
    public bool HitTestUV(Vector2 uv)
    {
        lock (FrameworkSync.Gate)
            return HitTestUVCore(uv);
    }

    private bool HitTestUVCore(Vector2 uv)
    {
        Vector2 res = LastResolution;
        if (res.X <= 0f || res.Y <= 0f)
            return false;
        return HitTest(new Vector2(uv.X * res.X, uv.Y * res.Y));
    }

    /// <inheritdoc/>
    /// <remarks>
    /// 3D 射线打到屏幕上时再用屏内 UI 的命中测试过滤：点到没有控件的地方不算命中本屏
    /// （射线继续往后找），因此屏上的鼠标 / 触摸输入只落在控件上（会被前面的控件挡住）。
    /// </remarks>
    public override bool HitTest(in ScopeHit hit) => HitTestUV(hit.UV);

    /// <summary>渲染线程在 <see cref="Render"/> 末尾生成的命中快照（不可变，供输入线程读）。</summary>
    private sealed class HitSnapshot
    {
        public Vector2 Resolution;
        public bool WholeScreen;
        public float Cell;
        public int Cols;
        public int Rows;
        public bool[] Cells;
    }

    private const int HitCellSize = 4;
    private volatile HitSnapshot hitSnapshot;
    private volatile bool pendingClearFocus;

    /// <summary>
    /// 渲染线程：按网格采样内部 UI 的命中结果（只在根容器不是 <c>TouchMode.All</c> 时需要）。
    /// </summary>
    private HitSnapshot BuildHitSnapshot(Vector2 resolution)
    {
        int cols = Math.Max(1, (int)MathF.Ceiling(resolution.X / HitCellSize));
        int rows = Math.Max(1, (int)MathF.Ceiling(resolution.Y / HitCellSize));
        var cells = new bool[cols * rows];
        for (int y = 0; y < rows; y++)
        {
            float py = MathF.Min(resolution.Y - 0.5f, y * HitCellSize + HitCellSize * 0.5f);
            for (int x = 0; x < cols; x++)
            {
                float px = MathF.Min(resolution.X - 0.5f, x * HitCellSize + HitCellSize * 0.5f);
                cells[y * cols + x] = root.HitTest(new Vector2(px, py), out _) != null;
            }
        }
        return new HitSnapshot
        {
            Resolution = resolution,
            WholeScreen = false,
            Cell = HitCellSize,
            Cols = cols,
            Rows = rows,
            Cells = cells,
        };
    }

    /// <summary>屏幕的世界尺寸（= UI 子树的设计分辨率；离屏分辨率按 View 像素尺寸换算）。</summary>
    public DynamicValue<Vector2> Size
    {
        get
        {
            lock (FrameworkSync.Gate)
                return size;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(size, value))
                    return;
                if (size != null)
                    size.OnChange -= HandleSizeChanged;
                size = value ?? new(new Vector2(256f, 256f));
                size.OnChange += HandleSizeChanged;
                InvalidateContent();
            }
        }
    }

    private void HandleSizeChanged(Vector2 _)
    {
        lock (FrameworkSync.Gate)
            InvalidateContent();
    }

    private DynamicValue<bool> doubleSided = new(true, false);

    /// <summary>
    /// 是否双面（默认 <c>true</c> = 正背两面都渲染、两侧都能点到）。
    /// <para>
    /// <c>true</c>：背面也渲染（多写一份反向绕序 + 反向法线的 quad），
    /// 点击两侧都能命中。
    /// </para>
    /// <para>
    /// <c>false</c>：只渲染正面（朝 -Z，默认相机一侧），背面不画也不可点
    /// —— 从屏背面点击不会被算作命中（射线继续往后找）。
    /// </para>
    /// </summary>
    public DynamicValue<bool> DoubleSided
    {
        get
        {
            lock (FrameworkSync.Gate)
                return doubleSided;
        }
        set
        {
            lock (FrameworkSync.Gate)
            {
                if (ReferenceEquals(doubleSided, value))
                    return;
                if (doubleSided != null)
                    doubleSided.OnChange -= HandleDoubleSidedChanged;
                doubleSided = value ?? new(true, false);
                doubleSided.OnChange += HandleDoubleSidedChanged;
                InvalidateContent();
            }
        }
    }

    private void HandleDoubleSidedChanged(bool _)
    {
        lock (FrameworkSync.Gate)
            InvalidateContent();
    }

    /// <summary>内容依赖 View 的缩放 / 像素尺寸（分辨率随 View 变）。</summary>
    protected override bool DependsOnBuildContext => true;

    /// <inheritdoc/>
    /// <remarks>
    /// 失去焦点时清掉内部 UI 子树的位置焦点（与 <c>UIWindow.WhenFocusLost</c> 同款）：
    /// 否则屏上的输入框会一直保持聚焦（<c>UIInput.FocusedInput</c> 不清空），
    /// 输入模式（窗口文本输入 / IME）不会自动关闭，键还会继续打进输入框。
    /// </remarks>
    public override void WhenFocusLost()
    {
        lock (FrameworkSync.Gate)
            WhenFocusLostCore();
    }

    private void WhenFocusLostCore()
    {
        base.WhenFocusLost();
        // UI 树归渲染线程：标记一下，在 Render()（渲染线程）开头清空内部 UI 位置焦点
        pendingClearFocus = true;
    }

    /// <summary>把 UI 子树合成并渲染到离屏纹理。必须在渲染线程上调用。</summary>
    public void Render()
    {
        lock (FrameworkSync.Gate)
            RenderCore();
    }

    private void RenderCore()
    {
        // 本屏的有效上下文：Scope 绑定的优先；未绑定则用渲染本屏的 View 的 Context
        // （ScopeView 在 Compose 时通过 ScopeBuildContext 传下来）。
        //
        // 两者都没有（典型：首帧，View 还没 Compose 过）时先不画：否则屏内控件会从空 Context
        // 取能力，误报一次「缺少 IResourceProvider」；等上下文到位后下一帧自动恢复。
        var uiContext = RootScope?.BoundContext ?? context.ViewContext;
        if (RootScope != null && uiContext == null)
        {
            if (!reportedNoContext)
            {
                reportedNoContext = true;
                Log.Debug(
                    $"[ScopeScreen] '{Name}' has no usable context yet: bind one via Scope.BindContext(...) "
                        + "or render the scope through a ScopeView. UI inside the screen is not rendered yet.",
                    foldKey: "ScopeScreen.NoContext"
                );
            }
            return;
        }

        Vector2 resolution = ResolveResolution(out float layoutScale);
        LastResolution = resolution;

        // 失焦后的清焦点必须在渲染线程做（UI 树归渲染线程所有）
        if (pendingClearFocus)
        {
            pendingClearFocus = false;
            root.ClearFocusPosition();
        }

        // UI 子树按世界尺寸设计，用 Scale 把它放大到离屏分辨率：
        // 子控件的 Rect 与文字 RenderScale 都会跟着放大（文字按该倍率重新光栅化）。
        root.Scale = layoutScale;

        // 内部 UI 根不在任何父 UI 树下（ParentContainer 为 null），看不到 3D 的上下文：
        // 把上面解析到的 Context 设为它的回退，屏内控件就能从同一份 Context 取环境能力。
        if (!ReferenceEquals(root.Context.Fallback, uiContext))
            root.Context.Fallback = uiContext;

        bool layoutWasDirty = root.LayoutDirty;

        EnsureTarget((uint)MathF.Ceiling(resolution.X), (uint)MathF.Ceiling(resolution.Y));
        uiRenderer.Render(root, target);

        // 命中快照：输入线程只读这份快照（不碰 UI 树，避免与合成并发改视图集合）
        if (root.TouchMode == TouchMode.All)
        {
            hitSnapshot = new HitSnapshot { Resolution = resolution, WholeScreen = true };
        }
        else
        {
            HitSnapshot prev = hitSnapshot;
            if (
                prev == null
                || prev.WholeScreen
                || layoutWasDirty
                || prev.Resolution != resolution
            )
            {
                hitSnapshot = BuildHitSnapshot(resolution);
            }
        }
    }

    /// <summary>
    /// 离屏分辨率：取 View 实际渲染像素尺寸的较长轴作为本屏较长轴的像素数，
    /// 另一边按屏的世界宽高比推出（向上取整）。
    /// </summary>
    private Vector2 ResolveResolution(out float layoutScale)
    {
        Vector2 sz = size.Value;
        sz = new Vector2(MathF.Max(1f, sz.X), MathF.Max(1f, sz.Y));
        Vector2 viewPx = context.PixelSize;
        float longView = MathF.Max(viewPx.X, viewPx.Y);
        if (!(longView >= 1f))
            longView = MathF.Max(sz.X, sz.Y);

        if (sz.X >= sz.Y)
        {
            float w = MathF.Max(1f, MathF.Ceiling(longView));
            float h = MathF.Max(1f, MathF.Ceiling(w * sz.Y / sz.X));
            layoutScale = w / sz.X;
            return new Vector2(w, h);
        }
        else
        {
            float h = MathF.Max(1f, MathF.Ceiling(longView));
            float w = MathF.Max(1f, MathF.Ceiling(h * sz.X / sz.Y));
            layoutScale = h / sz.Y;
            return new Vector2(w, h);
        }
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

    private bool inputEnabled;

    /// <summary>
    /// 启用指针输入转发：给本对象挂 <see cref="ScopeScreenMouseHandler"/>（射线命中 → UV → 内部 UI 坐标），
    /// 并让内部 UI 子树建好自己的输入处理器（内部树是独立的小世界，输入根传 null）。
    /// <para>需要根 <c>ScopeInputManager</c> 已经接入输入源（<c>ScopeView.ConnectScopeInput</c>）。</para>
    /// </summary>
    /// <param name="inputRoot">
    /// 内部 UI 子树的输入根（如 <c>InputModule.Legacy</c>）。输入框读修饰键（Ctrl/Shift）与剪贴板
    /// 需要它；传 <c>null</c> 时内部控件只能收指针与文本，键位处理（成组选择、Home/End 等）不会生效。
    /// </param>
    public void EnableInput(IInputRoot inputRoot = null)
    {
        lock (FrameworkSync.Gate)
        {
            if (inputEnabled)
                return;
            inputEnabled = true;

        // 内部 UI 控件（如 UIInput 的滚轮滚动）会用 IInputRoot.CursorPosition 判断指针在不在自己身上，
        // 而那是屏幕 UI 空间的坐标；用适配根把 CursorPosition 换成「屏内指针 × 离屏分辨率」。
        root.PropagateRootInput(inputRoot != null ? new ScopeScreenInputRoot(this, inputRoot) : null);
        Input.Manager.RegisterHandler(new ScopeScreenMouseHandler(Input, this));
        Input.Manager.RegisterHandler(new ScopeScreenTouchHandler(Input, this));
            Input.Manager.RegisterHandler(new ScopeScreenKeyboardHandler(Input, this));
        }
    }

    /// <inheritdoc/>
    /// <remarks>精确到平面 + 矩形：命中点在屏本地 z = 0 的四边形内，并给出 UV（左上原点）。</remarks>
    public override bool TryPick(in ScopeRay localRay, out ScopeHit hit)
    {
        lock (FrameworkSync.Gate)
            return TryPickCore(localRay, out hit);
    }

    private bool TryPickCore(in ScopeRay localRay, out ScopeHit hit)
    {
        hit = default;

        double dz = localRay.Direction.Z;
        if (Math.Abs(dz) < 1e-12)
            return false;

        // 单面时只从正面（-Z 侧朝 +Z 看）可点：背面来的射线不算命中，继续往后找
        if (!doubleSided.Value && dz <= 0d)
            return false;

        double t = -localRay.Origin.Z / dz;
        if (t <= 0d)
            return false;

        Vector3d p = localRay.Origin + localRay.Direction * t;
        Vector2 sz = size.Value;
        double hw = sz.X * 0.5d;
        double hh = sz.Y * 0.5d;
        if (p.X < -hw || p.X > hw || p.Y < -hh || p.Y > hh)
            return false;

        hit = new ScopeHit
        {
            Target = this,
            Distance = t,
            LocalPoint = p,
            UV = new Vector2(
                (float)((p.X + hw) / Math.Max(sz.X, 1e-6d)),
                (float)((p.Y + hh) / Math.Max(sz.Y, 1e-6d))
            ),
        };
        return true;
    }

    /// <inheritdoc/>
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        // 记下 View 的缩放 / 渲染像素尺寸，Render() 里按它决定离屏分辨率
        this.context = context;

        Vector2 sz = size.Value;
        float hw = sz.X * 0.5f;
        float hh = sz.Y * 0.5f;
        var white = new RgbaFloat(1f, 1f, 1f, 1f);
        var normal = new Vector3(0f, 0f, -1f); // 朝 -Z（默认相机方向）；Unlit 材质下会被置零

        var tl = new ScopeVertex(new Vector3(-hw, -hh, 0f), normal, white, new Vector2(0f, 0f));
        var bl = new ScopeVertex(new Vector3(-hw, hh, 0f), normal, white, new Vector2(0f, 1f));
        var tr = new ScopeVertex(new Vector3(hw, -hh, 0f), normal, white, new Vector2(1f, 0f));
        var br = new ScopeVertex(new Vector3(hw, hh, 0f), normal, white, new Vector2(1f, 1f));

        // 绕序：从 -Z 侧（相机一侧）看逆时针
        writer.Quad(tl, bl, tr, br);

        if (doubleSided.Value)
        {
            // 双面：背面再写一份（反向绕序 + 反向法线），从 +Z 侧看也是正面
            var backNormal = new Vector3(0f, 0f, 1f);
            var btl = new ScopeVertex(tl.Position, backNormal, white, tl.UV);
            var bbl = new ScopeVertex(bl.Position, backNormal, white, bl.UV);
            var btr = new ScopeVertex(tr.Position, backNormal, white, tr.UV);
            var bbr = new ScopeVertex(br.Position, backNormal, white, br.UV);
            writer.Quad(btl, btr, bbl, bbr); // 相对正面交换两个顶点（绕序反过来）
        }
    }
}
