using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.IO.Input;
using Line.Framework.Default.UIWidgets;
using Line.Framework.DepthScope.Graphics;
using Line.Framework.DepthScope.Input;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Objects;
using Line.Framework.DepthScope.Rendering;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.UIWidgets;
using Line.Framework.Graphics;
using Line.Framework.IO;
using Line.Framework.IO.Events;
using Line.Framework.Resource;
using Line.Framework.Resource.Graphic;
using Line.Framework.Types;
using Line.Framework.UI;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Example;

/// <summary>
/// Line.Framework.DepthScope 的最小示例：
/// 左边是一个 <see cref="ScopeView"/>（盒体 / 球体 / 透明玻璃 / OBJ 金字塔），
/// 右边是性能图表与 FPS / UpdateMs 文字。
/// </summary>
public static class Program
{
    /// <summary>内联的 OBJ 金字塔（Y 向上，加载时会换算到本框架的 Y 向下）。</summary>
    private const string PyramidObj = """
        # 四棱锥：底面 y=-50，顶点 y=+50
        v -60 -50 -60
        v  60 -50 -60
        v  60 -50  60
        v -60 -50  60
        v   0  50   0
        g side
        f 1 5 2
        f 2 5 3
        f 3 5 4
        f 4 5 1
        g base
        f 1 3 4
        f 1 2 3
        """;

    public static async Task Main(string[] args)
    {
        Log.EnableConsole(true);

        var app = new Application { Name = "DepthScope Example", AppModules = [] };

        var windowModule = new SDL3WindowModule(
            new WindowCreateInfo
            {
                Title = "Line.Framework.DepthScope Example",
                Width = 1280,
                Height = 720,
                Flags = WindowFlags.Resizable | WindowFlags.MouseFocus | WindowFlags.InputFocus,
            }
        );

        // 默认走 SDL3 自带的 GPU 后端；--veldrid 切 Veldrid；
        // --vgpu 把后端设备包进 VGraphicsDevice（可运行中切换后端，验证 VGPU 兼容性）
        GPUModule gpuModule =
            args.Contains("--vgpu") ? new VGraphicsGPUModule { Backend = GraphicBackend.Vulkan }
            : args.Contains("--veldrid") ? new VeldridGPUModule { Backend = GraphicBackend.Vulkan }
            : new SDL3GPUModule { Backend = GraphicBackend.Vulkan };
        var inputModule = new InputModule { AutoMountDefaultHandlers = true };
        var ui = new UIModule();
        var rendererModule = new UIRendererModule { FramePerSecond = 240 };
        var resourceModule = new ResourceModule();

        app.AddModule(windowModule);
        app.AddModule(gpuModule);
        app.AddModule(inputModule);
        app.AddModule(ui);
        app.AddModule(rendererModule);
        app.AddModule(resourceModule);

        LoadFont(resourceModule.Resource);

        // 测试钩子：--vgpu-switch 在启动 3 秒后把 VGPU 切到 Veldrid，验证切换后仍能正常渲染
        if (args.Contains("--vgpu-switch") && gpuModule is VGraphicsGPUModule vgpuTest)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(3000);
                vgpuTest.RequestSwitchTo(false);
            });
        }

        // UI 树、ScopeView 与它的 GPU 资源必须在渲染线程（设备线程）上创建。
        gpuModule.OnGpuThread(
            () => BuildUI(gpuModule, inputModule, ui, rendererModule),
            "build UI"
        );

        bool quit = false;
        windowModule.Window.CloseRequested += () => quit = true;

        while (!quit && (windowModule.Window?.Exists ?? false))
            await Task.Delay(10);

        app.Dispose();
    }

    /// <summary>从内嵌资源加载字体：等宽字体 Cascadia Mono + 中文字体 Noto Sans SC（OFL 许可）。</summary>
    private static void LoadFont(ResourceManager res)
    {
        var assembly = Assembly.GetExecutingAssembly();

        void Load(string resource, string id, string alias)
        {
            using var stream = assembly.GetManifestResourceStream(resource);
            if (stream == null)
            {
                Log.Warning($"[Example] Embedded font '{resource}' not found.");
                return;
            }

            res.Create("Font", id, stream).GetAwaiter().GetResult();
            res.GetResource<Font>(id).GetAwaiter().GetResult();
            res.AddAlias(alias, id);
        }

        Load("Example.assets.CascadiaMono.ttf", "mono", "Cascadia Mono");
        Load("Example.assets.NotoSansSC.ttf", "cjk", "Noto Sans SC");
    }

    private static void BuildUI(
        GPUModule gpuModule,
        InputModule inputModule,
        UIModule ui,
        UIRendererModule rendererModule
    )
    {
        var root = ui.Root;

        // ---- 背景（实底，ScopeView 本身是透明底，直接叠在上面） ----
        root.AddChild(
            new UIBox
            {
                Name = "Background",
                color = new RgbaFloat(0.07f, 0.07f, 0.10f, 1f),
                Position = new Coord2(Vector2.Zero, Vector2.Zero),
                Size = new Coord2(Vector2.Zero, Vector2.One),
                TouchMode = TouchMode.None,
            }
        );

        // ---- 3D 场景：1 坐标单位 = 1 UI offset ----
        var scope = new Scope();
        scope.Camera.Position = new Vector3d(0f, 0f, -520f);
        scope.Camera.FieldOfView = 55f;

        // ---- 多光源：一盏方向光（主光）+ 一盏绕场转的点光（暖色）----
        var sunLight = new ScopeLight
        {
            Type = ScopeLightType.Directional,
            Direction = new Vector3d(0.3d, -0.7d, -0.5d),
            Color = new RgbaFloat(1f, 0.96f, 0.9f, 1f),
            Intensity = 0.7f,
            CastShadows = new(true, false),
            ShadowBias = new(0.002f),
        };
        var lampLight = new ScopeLight
        {
            Type = ScopeLightType.Point,
            Position = new Vector3d(-180d, 40d, -140d),
            Color = new RgbaFloat(1f, 0.55f, 0.25f, 1f),
            Intensity = 4f,
            Range = 420f,
        };
        scope.AddChild(sunLight);
        scope.AddChild(lampLight);

        var boxMat = new ScopeMaterial
        {
            Color = new RgbaFloat(0.45f, 0.55f, 1f, 1f),
            Roughness = 0.55f,
        };
        var boxModel = new ScopeBox
        {
            Name = "Box",
            Size = new Vector3(140f, 140f, 140f),
            Material = boxMat,
        };
        scope.AddChild(boxModel);

        // 3D 拾取演示：点中盒子 → 材质在蓝 / 品红之间切换
        var boxHandler = new ScopeMouseHandler(boxModel.Input);
        boxHandler.HitDown += (_, _, _) =>
        {
            boxMat.Color =
                boxMat.Color.Value.B > 0.9f
                    ? new RgbaFloat(0.9f, 0.3f, 0.8f, 1f)
                    : new RgbaFloat(0.45f, 0.55f, 1f, 1f);
        };
        boxModel.Input.Manager.RegisterHandler(boxHandler);

        // 键盘输入：只有盒子在 Scope 焦点链上（点中它之后）才收键 —— 按 R 换色
        var boxKeys = new ScopeKeyboardHandler(boxModel.Input);
        boxKeys.KeyDown += key =>
        {
            if (key != KeyCode.R)
                return;
            boxMat.Color =
                boxMat.Color.Value.B > 0.9f
                    ? new RgbaFloat(0.9f, 0.3f, 0.8f, 1f)
                    : new RgbaFloat(0.45f, 0.55f, 1f, 1f);
        };
        boxModel.Input.Manager.RegisterHandler(boxKeys);

        // ---- 贴图：解码内嵌的 PNG 并只绑到盒子的 -Z 面（index 5，默认相机看到的那面）----
        using (
            var logoStream = Assembly
                .GetExecutingAssembly()
                .GetManifestResourceStream("Example.assets.-L-F.png")
        )
        {
            if (logoStream != null)
            {
                var logoTex = TextureDecoder.DecodeToTexture(gpuModule.Device, logoStream);
                boxModel.SetFaceMaterial(5, new ScopeMaterial { Texture = logoTex });
            }
            else
            {
                Log.Warning("[Example] Embedded texture '-L-F.png' not found.");
            }
        }

        // 程序化法线贴图（64x64 波纹）：切线空间法线，正常化后打包成 RGB
        var normalTex = CreateRippleNormalTexture(gpuModule.Device, 64);

        var ball = new ScopeBall
        {
            Name = "Ball",
            Radius = 70f,
            Material = new ScopeMaterial
            {
                Color = new RgbaFloat(1f, 0.55f, 0.35f, 1f),
                Metallic = 0.35f,
                Roughness = 0.4f,
                NormalTexture = normalTex,
                NormalStrength = 0.6f,
            },
        };
        ball.Position = new Vector3d(-210f, 20f, -40f);
        scope.AddChild(ball);

        // 透明对象：不写深度、按到相机的距离排序（垫在背景下可以看出透明叠色）
        var glass = new ScopeBox
        {
            Name = "Glass",
            Size = new Vector3(90f, 90f, 90f),
            Material = new ScopeMaterial
            {
                Color = new RgbaFloat(0.4f, 0.9f, 0.8f, 0.35f),
                Transparent = true,
                Roughness = 0.2f,
            },
        };
        glass.Position = new Vector3d(210f, -30f, 30f);
        scope.AddChild(glass);

        // OBJ 模型（按 g 分组切成子网格，可以按分组名单独指定材质）
        var pyramid = ScopeOBJ.Parse(PyramidObj);
        pyramid.Name = "Pyramid";
        pyramid.Position = new Vector3d(0f, 150f, 40f);
        pyramid.Material = new ScopeMaterial
        {
            Color = new RgbaFloat(0.6f, 0.9f, 0.5f, 1f),
            Roughness = 0.45f,
        };
        pyramid.SetMaterial(
            "base",
            new ScopeMaterial { Color = new RgbaFloat(0.35f, 0.5f, 0.3f, 1f) }
        );
        scope.AddChild(pyramid);

        // ---- ScopeContainer 组合演示：容器把一组子对象当成一个整体来摆 ----
        // 子对象的位置 / 朝向都相对容器；转容器整组跟着转。
        // 子对象没显式给 Material 时继承容器的（黄色 BoxB 自己带了材质，不继承）。
        var cluster = new ScopeContainer
        {
            Name = "Cluster",
            Position = new Vector3d(-150f, 105f, 125f),
            Material = new ScopeMaterial { Color = new RgbaFloat(0.35f, 0.85f, 0.95f, 1f) },
            // 3D Clip：容器把子树裁到这个本地盒里（±55 × ±50 × ±30）——
            // 超出盒子的部分被剔除 / 截断，整组旋转时裁剪盒跟着一起转
            ClipChildren = new(true, false),
            ClipSize = new Vector3d(110f, 100f, 60f),
            ClipBackFaces = new(true, false), // 裁开后露出的内壁也画出来
            Children =
            [
                new ScopeBox
                {
                    Name = "ClusterBoxA",
                    Size = new Vector3(46f, 46f, 46f),
                    Position = new Vector3d(-45f, 0f, 0f),
                },
                new ScopeBox
                {
                    Name = "ClusterBoxB",
                    Size = new Vector3(30f, 30f, 30f),
                    Position = new Vector3d(45f, -10f, 20f),
                    Material = new ScopeMaterial { Color = new RgbaFloat(1f, 0.8f, 0.3f, 1f) },
                },
                new ScopeBall
                {
                    Name = "ClusterBall",
                    Radius = 22f,
                    Position = new Vector3d(0f, -46f, 0f),
                },
                new ScopeBox
                {
                    Name = "ClusterBoxC",
                    Size = new Vector3(24f, 24f, 24f),
                    Position = new Vector3d(0f, 40f, 30f),
                    Scale = new Vector3d(1.6f, 1f, 1f), // 只拉伸自己
                },
            ],
        };
        scope.AddChild(cluster);

        // 地面（实心薄板）：让阴影贴图有个能看出投影的平面（细网格线上看不出来）
        var floor = new ScopeBox
        {
            Name = "Floor",
            Size = new Vector3(1400f, 8f, 1400f),
            Position = new Vector3d(0f, 236f, 200f),
            Material = new ScopeMaterial
            {
                Color = new RgbaFloat(0.26f, 0.28f, 0.34f, 1f),
                Roughness = 0.9f,
            },
        };
        scope.AddChild(floor);

        // 地面网格：XZ 平面上的等距线，放到物体下方（世界 +Y 向下）
        var grid = new ScopeGrid
        {
            Name = "Grid",
            CellSize = 80f,
            HalfCells = 12,
            LineWidth = 1.5f,
            Position = new Vector3d(0f, 230f, 0f),
        };
        scope.AddChild(grid);

        // ---- 3D 视口（铺满全屏，后加的 FPS 文字与图表叠在它上面） ----
        // TouchMode.All：点它才能拿到焦点（焦点是「锁光标操作视角」的前提）。
        var view = new ScopeView(gpuModule.Device, rendererModule.ResourceLayout, scope)
        {
            Name = "ScopeView",
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(Vector2.Zero, Vector2.One),
            TouchMode = TouchMode.All,
            ResolutionScale = 0.5f, // 渲染倍率（0.5 = 半分辨率渲染再放大）
            RGSS = true, // 旋转网格 4 点降采样（按钮切换）
        };
        root.AddChild(view);

        // 3D 输入：把输入源接到这个 View 所属 Scope 的根输入管理器上
        // （事件坐标按 UI 缩放换算到 UI 空间；拾取时再经 View 的逆矩阵 + 相机反投影成射线）
        view.ConnectScopeInput(
            inputModule.Input,
            ui.Scale,
            () => inputModule.Legacy.CursorPosition
        );

        // 视口自己的鼠标处理器：LockCursor 需要控件在焦点链上才生效，由它把请求
        // 转发给根链宿主（窗口的相对鼠标模式）。
        var viewInput = view.Input.GetOrCreateUIManager();
        var viewMouse = new UIMouseHandler(viewInput);
        viewInput.Manager.RegisterHandler(viewMouse);

        // ---- 左上角朝向指示：三个坐标轴（X 红 / Y 绿 / Z 蓝） ----
        // 用一个小 ScopeView 画另一个 Scope：相机位置固定、旋转跟随主相机，
        // 所以看到的就是主视角下世界的朝向。
        var gizmoScope = new Scope { AmbientLight = 0.85f };
        gizmoScope.AddChild(
            new ScopeBox
            {
                Name = "AxisX",
                Size = new Vector3(1f, 0.12f, 0.12f),
                Position = new Vector3d(0.5f, 0f, 0f),
                Material = new ScopeMaterial { Color = new RgbaFloat(1f, 0.3f, 0.3f, 1f) },
            }
        );
        gizmoScope.AddChild(
            new ScopeBox
            {
                Name = "AxisY",
                Size = new Vector3(0.12f, 1f, 0.12f),
                Position = new Vector3d(0f, 0.5f, 0f),
                Material = new ScopeMaterial { Color = new RgbaFloat(0.35f, 1f, 0.4f, 1f) },
            }
        );
        gizmoScope.AddChild(
            new ScopeBox
            {
                Name = "AxisZ",
                Size = new Vector3(0.12f, 0.12f, 1f),
                Position = new Vector3d(0f, 0f, 0.5f),
                Material = new ScopeMaterial { Color = new RgbaFloat(0.4f, 0.6f, 1f, 1f) },
            }
        );
        gizmoScope.AddChild(
            new ScopeBall
            {
                Name = "Origin",
                Radius = 0.09f,
                Material = new ScopeMaterial { Color = new RgbaFloat(0.9f, 0.9f, 0.9f, 1f) },
            }
        );
        const float GizmoDistance = 2.2f;
        var gizmoCamera = gizmoScope.Camera;
        gizmoCamera.Position = -gizmoCamera.Forward * GizmoDistance;
        gizmoCamera.FieldOfView = 55f;
        gizmoCamera.Near = 0.1f;
        gizmoCamera.Far = 20f;

        var gizmoView = new ScopeView(gpuModule.Device, rendererModule.ResourceLayout, gizmoScope)
        {
            Name = "AxisGizmo",
            Position = new Coord2(new Vector2(16f, 16f), Vector2.Zero),
            Size = new Coord2(new Vector2(110f, 110f), Vector2.Zero),
            TouchMode = TouchMode.None,
            CursorPosition = new Coord2() { Scale = new(0.5f) },
        };
        root.AddChild(gizmoView);

        // ---- 性能图表 + FPS / UpdateMs 文字 ----
        var mono = new List<string> { "Cascadia Mono" };

        var perfText = new UIText()
        {
            Name = "PerfText",
            FontId = mono,
            FontSize = 30,
            color = new RgbaFloat(0.85f, 0.9f, 1f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Left,
            Text = "-- FPS\n-- ms",
            Position = new Coord2(new Vector2(140f, 20f), Vector2.Zero),
            Size = new Coord2(new Vector2(360f, 90f), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        root.AddChild(perfText);

        // 输入 ResolutionScale 的输入框：失焦（Esc / 点到别处）时解析文本并应用
        var scaleInput = new ScaleInput(value =>
        {
            if (value > 0f)
                view.ResolutionScale = value;
        })
        {
            Name = "ResolutionScaleInput",
            FontId = mono,
            FontSize = 22,
            Text = "2",
            Hint = "ResolutionScale (正数 = 渲染倍率)",
            BackgroundColor = new RgbaFloat(0.12f, 0.13f, 0.18f, 1f),
            Position = new Coord2(new Vector2(140f, 118f), Vector2.Zero),
            Size = new Coord2(new Vector2(320f, 44f), Vector2.Zero),
        };
        root.AddChild(scaleInput);

        // RGSS 开关按钮（文字用单独的 UIText 叠在按钮上）
        var rgssOnColor = new RgbaFloat(0.2f, 0.45f, 0.3f, 1f);
        var rgssOffColor = new RgbaFloat(0.22f, 0.25f, 0.36f, 1f);
        var rgssButton = new UIButton
        {
            Name = "RGSSButton",
            color = view.RGSS ? rgssOnColor : rgssOffColor,
            Position = new Coord2(new Vector2(470f, 118f), Vector2.Zero),
            Size = new Coord2(new Vector2(130f, 44f), Vector2.Zero),
        };
        var rgssLabel = new UIText()
        {
            Name = "RGSSButtonLabel",
            FontId = mono,
            FontSize = 22,
            color = new RgbaFloat(0.9f, 0.95f, 1f, 1f),
            XAlignment = Alignment.Center,
            YAlignment = Alignment.Center,
            Text = view.RGSS ? "RGSS: ON" : "RGSS: OFF",
            Position = new Coord2(new Vector2(470f, 118f), Vector2.Zero),
            Size = new Coord2(new Vector2(130f, 44f), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        rgssButton.WhenClick += (_, _) =>
        {
            view.RGSS = !view.RGSS;
            rgssButton.color = view.RGSS ? rgssOnColor : rgssOffColor;
            rgssLabel.Text = view.RGSS ? "RGSS: ON" : "RGSS: OFF";
        };
        root.AddChild(rgssButton);
        root.AddChild(rgssLabel);

        // 渲染视距输入框：失焦时解析并应用（0 = 不限制）。渲染视距外的三角面会被裁掉。
        var renderDistanceInput = new ScaleInput(value => view.RenderDistance = MathF.Max(value, 0f))
        {
            Name = "RenderDistanceInput",
            FontId = mono,
            FontSize = 22,
            Text = "0",
            Hint = "RenderDistance (0=off)",
            BackgroundColor = new RgbaFloat(0.12f, 0.13f, 0.18f, 1f),
            Position = new Coord2(new Vector2(140f, 170f), Vector2.Zero),
            Size = new Coord2(new Vector2(320f, 44f), Vector2.Zero),
        };
        root.AddChild(renderDistanceInput);

        // 渲染视距淡出距离输入框（0 = 硬裁）
        var renderFadeInput = new ScaleInput(value => view.RenderDistanceFade = MathF.Max(value, 0f))
        {
            Name = "RenderDistanceFadeInput",
            FontId = mono,
            FontSize = 22,
            Text = "0",
            Hint = "RenderDistanceFade (0=hard)",
            BackgroundColor = new RgbaFloat(0.12f, 0.13f, 0.18f, 1f),
            Position = new Coord2(new Vector2(480f, 170f), Vector2.Zero),
            Size = new Coord2(new Vector2(320f, 44f), Vector2.Zero),
        };
        root.AddChild(renderFadeInput);

        var chart = new PerformanceChart(
            null,
            gpuModule.Device,
            rendererModule.ResourceLayout,
            rendererModule.DefaultResourceSet
        )
        {
            Name = "FrameTimeChart",
            Num = 256,
            BufferSize = 1024,
            MarkFontId = mono,
            MarkPrefix = d => $"{d}ms",
            Multiple = 5,
            Position = new Coord2(Vector2.Zero, new Vector2(1f, 0f)),
            Origin = new Vector2(1f, 0f),
            Size = new Coord2(Vector2.Zero, new Vector2(0.34f, 0.45f)),
            TouchMode = TouchMode.None,
        };
        root.AddChild(chart);

        // 屏内文字用「等宽 + 中文」字体链（UIText 按字形回退到 Noto Sans SC，中文才显示得出来）
        var screenFonts = new List<string> { "Cascadia Mono", "Noto Sans SC" };

        // ---- 3D 里的 2D UI 屏：ScopeScreen（UI 子树 → 离屏纹理 → 无光照 quad） ----
        // 屏里放一套小 UI 示例：标题、实时 FPS 文本、输入框、按钮、装饰条（设计尺寸 240×150）
        var screen = new ScopeScreen(gpuModule.Device, rendererModule, new Vector2(240f, 150f))
        {
            Name = "Screen",
            Position = new Vector3d(0f, -195f, 40f),
        };
        screen.Root.AddChild(
            new UIBox
            {
                Name = "ScreenBg",
                color = new RgbaFloat(0.10f, 0.14f, 0.24f, 1f),
                Position = new Coord2(Vector2.Zero, Vector2.Zero),
                Size = new Coord2(Vector2.Zero, Vector2.One),
                TouchMode = TouchMode.None,
            }
        );
        screen.Root.AddChild(
            new UIText()
            {
                Name = "ScreenTitle",
                FontId = screenFonts,
                FontSize = 22,
                color = new RgbaFloat(0.95f, 0.85f, 0.55f, 1f),
                XAlignment = Alignment.Left,
                YAlignment = Alignment.Center,
                Text = "Scope UI",
                Position = new Coord2(new Vector2(10f, 6f), Vector2.Zero),
                Size = new Coord2(new Vector2(220f, 26f), Vector2.Zero),
                TouchMode = TouchMode.None,
            }
        );

        var screenText = new UIText()
        {
            Name = "ScreenText",
            FontId = screenFonts,
            FontSize = 20,
            color = new RgbaFloat(0.75f, 0.9f, 1f, 1f),
            XAlignment = Alignment.Left,
            YAlignment = Alignment.Center,
            Text = "-- FPS",
            Position = new Coord2(new Vector2(10f, 34f), Vector2.Zero),
            Size = new Coord2(new Vector2(220f, 24f), Vector2.Zero),
            TouchMode = TouchMode.None,
        };
        screen.Root.AddChild(screenText);

        // 输入框：点它可以把内部 UI 的焦点给到它；Screen 聚焦时键盘/文本会转发进来
        var screenInput = new UIInput()
        {
            Name = "ScreenInput",
            FontId = screenFonts,
            FontSize = 18,
            Text = "hello from 3D screen",
            Hint = "type here...",
            BackgroundColor = new RgbaFloat(0.16f, 0.2f, 0.32f, 1f),
            Position = new Coord2(new Vector2(10f, 62f), Vector2.Zero),
            Size = new Coord2(new Vector2(220f, 30f), Vector2.Zero),
        };
        screen.Root.AddChild(screenInput);

        // 屏内按钮：点击计数 +1（走 Scope → Screen 的输入转发）
        int screenClicks = 0;
        var screenButton = new UIButton
        {
            Name = "ScreenButton",
            color = new RgbaFloat(0.25f, 0.4f, 0.7f, 1f),
            Position = new Coord2(new Vector2(152f, 102f), Vector2.Zero),
            Size = new Coord2(new Vector2(78f, 34f), Vector2.Zero),
        };
        screenButton.WhenClick += (_, _) =>
        {
            screenClicks++;
            Log.Info($"[Example] Screen TAP clicked: {screenClicks}");
        };
        screen.Root.AddChild(screenButton);
        screen.Root.AddChild(
            new UIText()
            {
                Name = "ScreenButtonText",
                FontId = screenFonts,
                FontSize = 18,
                color = new RgbaFloat(0.9f, 0.95f, 1f, 1f),
                XAlignment = Alignment.Center,
                YAlignment = Alignment.Center,
                Text = "TAP",
                Position = new Coord2(new Vector2(152f, 102f), Vector2.Zero),
                Size = new Coord2(new Vector2(78f, 34f), Vector2.Zero),
                TouchMode = TouchMode.None,
            }
        );

        // 底部装饰条
        screen.Root.AddChild(
            new UIBox
            {
                Name = "ScreenBar",
                color = new RgbaFloat(0.45f, 0.55f, 1f, 1f),
                Position = new Coord2(new Vector2(10f, 104f), Vector2.Zero),
                Size = new Coord2(new Vector2(120f, 6f), Vector2.Zero),
                TouchMode = TouchMode.None,
            }
        );

        // 十字准心：跟随指针在屏上的位置（PointerUV 由 ScopeScreenMouseHandler 维护），锁光标时看指针在哪
        var crossH = new UIBox
        {
            Name = "ScreenCrossH",
            color = new RgbaFloat(1f, 0.35f, 0.35f, 1f),
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(new Vector2(18f, 2f), Vector2.Zero),
            TouchMode = TouchMode.None,
            Visible = false,
        };
        var crossV = new UIBox
        {
            Name = "ScreenCrossV",
            color = new RgbaFloat(1f, 0.35f, 0.35f, 1f),
            Position = new Coord2(Vector2.Zero, Vector2.Zero),
            Size = new Coord2(new Vector2(2f, 18f), Vector2.Zero),
            TouchMode = TouchMode.None,
            Visible = false,
        };
        screen.Root.AddChild(crossH);
        screen.Root.AddChild(crossV);

        // Scope → Screen 的输入转发（鼠标/触摸/键盘）；传入输入根，内部输入框才能读 Ctrl/Shift 与剪贴板
        screen.EnableInput(inputModule.Legacy);
        scope.AddChild(screen);

        // ---- 坐标轴标签（X / Y / Z）：按 gizmo 相机的投影把文字摆到轴尖附近 ----
        const float GizmoSize = 110f;
        var gizmoOrigin = new Vector2(16f, 16f);

        UIText MakeAxisLabel(string name, string text, RgbaFloat color)
        {
            var label = new UIText()
            {
                Name = name,
                FontId = mono,
                FontSize = 20,
                color = color,
                XAlignment = Alignment.Left,
                YAlignment = Alignment.Left,
                Text = text,
                Position = new Coord2(gizmoOrigin, Vector2.Zero),
                Size = new Coord2(new Vector2(24f, 24f), Vector2.Zero),
                TouchMode = TouchMode.None,
            };
            root.AddChild(label);
            return label;
        }

        (UIText Label, Vector3 Tip)[] axisLabels =
        [
            (
                MakeAxisLabel("AxisLabelX", "X", new RgbaFloat(1f, 0.4f, 0.4f, 1f)),
                new Vector3(1.3f, 0f, 0f)
            ),
            (
                MakeAxisLabel("AxisLabelY", "Y", new RgbaFloat(0.45f, 1f, 0.5f, 1f)),
                new Vector3(0f, 1.3f, 0f)
            ),
            (
                MakeAxisLabel("AxisLabelZ", "Z", new RgbaFloat(0.5f, 0.7f, 1f, 1f)),
                new Vector3(0f, 0f, 1.3f)
            ),
        ];

        // ---- 自由相机输入：WASD 前后左右、Space 上升、Shift 下降、鼠标锁相对模式控制视角 ----
        // 视角只在视口拿到焦点时跟鼠标：点击 3D 视口 → 焦点落到 ScopeView →
        // viewMouse.LockCursor = true → 窗口进入相对鼠标模式（光标被锁）；按 Esc（或 Tab）
        // 清掉焦点 → 自动解锁光标。未锁定时鼠标照常当指针用。
        // 键盘移动（WASD / Space / Shift）只在视口聚焦时处理。
        var input = inputModule.Legacy;
        var pressed = new HashSet<KeyCode>();
        var keyLock = new object();
        bool releaseRequested = false;
        input.KeyDown += key =>
        {
            lock (keyLock)
                pressed.Add(key);
            if (key == KeyCode.Tab || key == KeyCode.Escape)
                releaseRequested = true;
        };
        input.KeyUp += key =>
        {
            lock (keyLock)
                pressed.Remove(key);
        };

        bool IsPressed(KeyCode key)
        {
            lock (keyLock)
                return pressed.Contains(key);
        }

        static bool IsFocused(UIContainer focusRoot, UIWidget widget)
        {
            foreach (var focused in focusRoot.Focus)
            {
                for (UIWidget w = focused; w != null; w = w.ParentContainer)
                    if (ReferenceEquals(w, widget))
                        return true;
            }
            return false;
        }

        // 视角用原始事件里的鼠标位移增量：相对模式下事件坐标不可用，Delta 才可靠。
        Vector2 mouseDeltaAccum = Vector2.Zero;
        var mouseDeltaLock = new object();
        input.RawEvent += evt =>
        {
            if (evt is MouseMotionEvent motion)
            {
                lock (mouseDeltaLock)
                    mouseDeltaAccum += motion.Delta;
            }
        };

        const float MoveSpeed = 420f; // Scope 单位/秒（= UI offset/秒）
        const float LookSensitivity = 0.12f; // 度/像素

        var camera = scope.Camera;

        // ---- 动画 + 帧统计（ui.OnRender 在每帧合成前触发的渲染线程回调） ----
        var clock = Stopwatch.StartNew();
        int frames = 0;
        double lastReport = 0;
        double updateMs = 0;

        ui.OnRender += dt =>
        {
            long t0 = Stopwatch.GetTimestamp();

            // -- 光标锁定：视口在焦点链上就锁光标，否则释放 --
            if (releaseRequested)
            {
                releaseRequested = false;
                // 视口铺满全屏，点哪儿都会落在它身上，所以 Tab 直接清空位置焦点
                // → 下一行判定为未聚焦 → 解锁光标
                ui.Root.ClearFocusPosition();
            }

            bool viewFocused = IsFocused(ui.Root, view);
            if (viewMouse.LockCursor != viewFocused)
                viewMouse.LockCursor = viewFocused;

            Vector2 mouseDelta;
            lock (mouseDeltaLock)
            {
                mouseDelta = mouseDeltaAccum;
                mouseDeltaAccum = Vector2.Zero;
            }

            // -- 鼠标视角（只在锁定光标时） --
            if (viewMouse.LockCursor)
            {
                // 抓取/释放鼠标的那一刻系统可能补发一次巨大的位移（指针被挪到窗口中心），
                // 单帧超过这个阈值就当作伪影丢掉，否则视角会突然甩飞。
                if (mouseDelta.LengthSquared() > 250f * 250f)
                    mouseDelta = Vector2.Zero;

                Vector3d rot = camera.Rotation;
                double yaw = rot.Y + mouseDelta.X * LookSensitivity;
                double pitch = Math.Clamp(rot.X - mouseDelta.Y * LookSensitivity, -89d, 89d);
                camera.Rotation = new Vector3d(pitch, yaw, 0d);
            }

            // -- WASD 只改水平面（Y 强制为 0）；上下只由 Space / Shift 控制 --
            // 只有视口在焦点链上、且没有输入框激活时才处理这些按键（打字时不移动）。
            if (viewFocused && UIInput.FocusedInput == null)
            {
                float dtSec = Math.Clamp((float)(dt / 1000.0), 0f, 0.1f);
                double yawRad = camera.Rotation.Value.Y * (Math.PI / 180d);
                // 相机 yaw=0 时朝 +Z（屏幕里），+X 朝右
                Vector3 forward = new((float)Math.Sin(yawRad), 0f, (float)Math.Cos(yawRad));
                Vector3 right = new((float)Math.Cos(yawRad), 0f, -(float)Math.Sin(yawRad));

                Vector3 horizontal = Vector3.Zero;
                if (IsPressed(KeyCode.W))
                    horizontal += forward;
                if (IsPressed(KeyCode.S))
                    horizontal -= forward;
                if (IsPressed(KeyCode.D))
                    horizontal += right;
                if (IsPressed(KeyCode.A))
                    horizontal -= right;
                horizontal.Y = 0f;

                Vector3 vertical = Vector3.Zero;
                if (IsPressed(KeyCode.Space))
                    vertical -= Vector3.UnitY; // 上升（世界 +Y 向下）
                if (IsPressed(KeyCode.LShift) || IsPressed(KeyCode.RShift))
                    vertical += Vector3.UnitY;

                Vector3 move = horizontal + vertical;
                if (move.LengthSquared() > 1e-6f && dtSec > 0f)
                    camera.Position += (Vector3d)(Vector3.Normalize(move) * MoveSpeed * dtSec);
            }

            // 朝向指示器的相机：旋转跟随主相机，位置放在「主轴原点正前方 D 处」——
            // 只转旋转的话原点会偏离画面中心（相机绕自己转，绕的不是指示器的原点）。
            gizmoCamera.Rotation = camera.Rotation;
            gizmoCamera.Position = -camera.Forward * GizmoDistance;

            // 轴标签：把轴尖投影到 gizmo 视口里，再换算成根容器坐标摆过去
            foreach (var (label, tip) in axisLabels)
            {
                if (!gizmoCamera.TryProject(new Vector2(GizmoSize, GizmoSize), tip, out Vector2 p))
                    continue;
                // 轴几乎指到相机上时投影点会跑出小视口，夹回框内，标签不跑远
                p = Vector2.Clamp(p, Vector2.Zero, new Vector2(GizmoSize, GizmoSize));
                Vector2 pos = gizmoOrigin + p - new Vector2(8f, 10f);
                if (label.Position.Value.Offset != pos)
                    label.Position = new Coord2(pos, Vector2.Zero);
            }

            float t = (float)clock.Elapsed.TotalSeconds;
            boxModel.Rotation = new Vector3d(t * 25f, t * 40f, 0f);
            ball.Position = new Vector3d(-210f, 20f + MathF.Sin(t * 1.5f) * 35f, -40f);
            glass.Rotation = new Vector3d(0f, t * 60f, 0f);
            pyramid.Rotation = new Vector3d(0f, t * 30f + 45f, 0f);
            // 容器整组旋转（子对象的位置/朝向都跟着转）
            cluster.Rotation = new Vector3d(0f, t * 55f, t * 18f);
            // 点光绕场景转（暖色灯从左前扫到右前）
            lampLight.Position = new Vector3d(
                Math.Sin(t * 0.8) * 260d,
                40d + Math.Sin(t * 1.3) * 60d,
                -160d
            );

            // 十字准心：每帧用当前指针（UI 空间）做一次拾取，更新屏上的准心位置
            // （不依赖鼠标移动事件：锁光标 / 程序改光标位置时也能跟手）
            Vector2 pointerUi = inputModule.Legacy.CursorPosition;
            ScopeHit screenHit = default;
            bool pointerOnScreen = false;
            if (
                view.TryGetRay(pointerUi, out var pointerRay)
                && scope.TryPick(pointerRay, out screenHit)
            )
                pointerOnScreen = ReferenceEquals(screenHit.Target, screen);
            screen.SetPointer(pointerOnScreen, pointerOnScreen ? screenHit.UV : screen.PointerUV);

            if (screen.PointerInside)
            {
                Vector2 p = screen.PointerUV * screen.Size;
                crossH.Position = new Coord2(new Vector2(p.X - 9f, p.Y - 1f), Vector2.Zero);
                crossV.Position = new Coord2(new Vector2(p.X - 1f, p.Y - 9f), Vector2.Zero);
                crossH.Visible = true;
                crossV.Visible = true;
            }
            else
            {
                crossH.Visible = false;
                crossV.Visible = false;
            }

            // UI 屏：左右摇摆着面向相机；每帧把 UI 子树重画到离屏纹理（必须在主 UI 合成之前）
            screen.Rotation = new Vector3d(0f, MathF.Sin(t * 0.7f) * 28f, 0f);
            screen.Render();

            double spent = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            updateMs = updateMs <= 0 ? spent : updateMs * 0.9 + spent * 0.1;

            chart.Update(dt);

            frames++;
            double now = clock.Elapsed.TotalSeconds;
            if (now - lastReport >= 0.25)
            {
                double fps = frames / (now - lastReport);
                frames = 0;
                lastReport = now;
                string text = $"{fps:0} FPS\n{updateMs:0.000} ms";
                if (!string.Equals(perfText.Text.Value, text, StringComparison.Ordinal))
                    perfText.Text = text;

                string screenLine = $"{fps:0} FPS  #{screenClicks}";
                if (!string.Equals(screenText.Text.Value, screenLine, StringComparison.Ordinal))
                    screenText.Text = screenLine;
            }
        };
    }

    /// <summary>程序化法线贴图：正弦波纹（切线空间法线编码成 RGBA8），示例用。</summary>
    static ITexture CreateRippleNormalTexture(IGraphicsDevice device, int size)
    {
        var bytes = new byte[size * size * 4];
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            float u = x / (float)size;
            float v = y / (float)size;
            // 高度场 h = sin，法线 = 高度场的梯度（取负）
            float dhdu = MathF.Cos(u * MathF.PI * 2f * 4f) * MathF.PI * 2f * 4f;
            float dhdv = MathF.Cos(v * MathF.PI * 2f * 4f) * MathF.PI * 2f * 4f;
            var n = Vector3.Normalize(new Vector3(-dhdu, -dhdv, 6f));
            int o = (y * size + x) * 4;
            bytes[o + 0] = (byte)Math.Clamp((n.X * 0.5f + 0.5f) * 255f, 0f, 255f);
            bytes[o + 1] = (byte)Math.Clamp((n.Y * 0.5f + 0.5f) * 255f, 0f, 255f);
            bytes[o + 2] = (byte)Math.Clamp((n.Z * 0.5f + 0.5f) * 255f, 0f, 255f);
            bytes[o + 3] = 255;
        }
        var tex = device.ResourceFactory.CreateTexture(
            new TextureCreateInfo
            {
                Width = (uint)size,
                Height = (uint)size,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                ArrayLayers = 1,
            }
        );
        tex.Update(bytes);
        return tex;
    }
}
