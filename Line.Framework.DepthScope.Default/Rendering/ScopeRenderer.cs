using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Types;
using Line.Framework.UI;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Graphics;

namespace Line.Framework.DepthScope.Rendering;

/// <summary>
/// 把一棵 <see cref="Scope"/> 画成一张纹理（供 <see cref="ScopeView"/> 贴回 UI）。
/// <para>
/// <b>一帧分三段</b>：
/// <list type="number">
/// <item>3D pass：清成透明黑 + 深度 1，先画不透明段（写深度、覆盖混合），
///       再画透明段（不写深度、预乘 alpha 混合、对象间从远到近）。</item>
/// <item>预乘还原 / 降采样 pass：把场景纹理的预乘结果转回直通 alpha
///       （UI 主 pass 是 <c>SrcAlpha</c> 直通混合，拿到预乘纹理会被乘两次而发暗）。
///       开了 RGSS 或超采样倍数时，同一遍里把 N× 的渲染分辨率降采样回 1×：
///       RGSS = 2× 渲染 + 旋转网格 4 点；正数倍率 = 单点双线性降采样。</item>
/// <item>把还原后的纹理交给 UI 当 quad 采样。</item>
/// </list>
/// </para>
/// <para>
/// <b>交换槽位</b>：与 <c>ShaderContainer</c> 同一套思路 —— 双槽轮转 + fence，
/// 新结果下一帧才上屏，本帧继续呈现已完成的旧纹理。
/// </para>
/// <para>
/// <b>线程</b>：GPU 资源在渲染线程（调用 <see cref="Submit"/> 的那条线程）上惰性创建，
/// 构造时传入的设备必须属于那条线程。
/// </para>
/// </summary>
public sealed class ScopeRenderer : IDisposable
{
    /// <summary>
    /// 帧 UBO 大小：mat4 ViewProj(64) + vec4 AmbientInfo(16) + vec4 LightPos[8](128)
    /// + vec4 LightColor[8](128) + mat4 ShadowMatrix(64) + vec4 ShadowParams(16)
    /// + vec4 DepthInfo(16) + mat4 InvViewProj(64) + vec4 ProjInfo(16) + vec4 ScreenInfo(16)
    /// + vec4 RenderInfo(16) + vec4 CameraFwd(16) = 560。
    /// </summary>
    private const int FrameUniformBytes = 560;

    // 帧 UBO 末尾两个字段的 float 偏移（与所有着色器 Frame UBO 的 std140 布局一一对应）：
    // RenderInfo @ 132..135，CameraFwd @ 136..139（两者共同使总大小凑满 140 floats = 560 字节）。
    private const int FrameRenderInfoOffset = 132;
    private const int FrameCameraFwdOffset = 136;

    /// <summary>SSAO 参数 UBO：mat4 VP + mat4 InvVP + Params + Screen + Proj + CameraFwd = 192。</summary>
    private const int SsaoUniformBytes = 192;

    /// <summary>单颜色附件（RGBA8）的输出格式：Bloom / SSAO 等单目标全屏 pass 用。</summary>
    private static readonly OutputFormatDescription SingleColorOutput = new()
    {
        ColorAttachments = [new OutputAttachmentDescription { Format = PixelFormat.R8G8B8A8UNorm }],
    };

    /// <summary>阴影贴图边长（2048²）。</summary>
    private const uint ShadowMapSize = 3072;

    /// <summary>着色器里支持的最大光源数（与 Scope.MaxLights 一致）。</summary>
    private const int FrameMaxLights = 8;

    private const int SlotCountLimit = 2;

    /// <summary>
    /// 降采样 / 还原 pass 的 UBO：UvScaleAndStep / Params / Bloom / Flare / Tone / Fog /
    /// FogColor / Vignette = 8 × vec4 = 128 字节。
    /// </summary>
    private const int ResolveUniformBytes = 128;

    /// <summary>Bloom pass 的 UBO：vec4 Params + vec4 Params2。</summary>
    private const int BloomUniformBytes = 32;

    private readonly IGraphicsDevice device;
    private readonly IResourceLayout quadLayout;
    private readonly IResourceLayout frameLayout;
    private readonly IResourceLayout sampleLayout;
    private readonly IResourceLayout resolveSampleLayout;
    private readonly ISampler shadowSampler;
    private readonly IResourceLayout bloomParamsLayout;
    private readonly IResourceLayout bloomSampleLayout;

    // ---- Bloom（全屏后处理）----
    private IShader bloomFragmentShader;
    private IPipeline bloomPipeline;
    private IRenderTarget bloomTargetA;
    private IRenderTarget bloomTargetB;
    private IResourceSet bloomSampleA;
    private IResourceSet bloomSampleB;
    private IResourceSet bloomExtractSet;
    private IResourceSet bloomBlurHSet;
    private IResourceSet bloomBlurVSet;
    private IDeviceBuffer bloomExtractBuffer;
    private IDeviceBuffer bloomBlurHBuffer;
    private IDeviceBuffer bloomBlurVBuffer;
    private uint bloomW;
    private uint bloomH;

    /// <summary>是否开启 Bloom（默认开启）。</summary>
    public bool BloomEnabled { get; set; } = true;

    /// <summary>是否开启色调映射（ACES，默认开启）。</summary>
    public bool ToneMappingEnabled { get; set; } = true;

    /// <summary>曝光（色调映射前乘，默认 1.0）。</summary>
    public float Exposure { get; set; } = 1.0f;

    /// <summary>是否开启距离雾（默认开启；按相机视线深度从 FogStart 到 FogEnd 混到 FogColor）。</summary>
    public bool FogEnabled { get; set; } = true;

    /// <summary>雾起始深度（世界单位，默认 1200）。</summary>
    public float FogStart { get; set; } = 1200f;

    /// <summary>雾完全覆盖的深度（世界单位，默认 4000）。</summary>
    public float FogEnd { get; set; } = 4000f;

    /// <summary>雾颜色。</summary>
    public RgbaFloat FogColor { get; set; } = new(0.06f, 0.07f, 0.10f, 1f);

    /// <summary>是否开启暗角（默认开启）。</summary>
    public bool VignetteEnabled { get; set; } = true;

    /// <summary>暗角强度（0..1，默认 0.35）。</summary>
    public float VignetteStrength { get; set; } = 0.35f;

    /// <summary>暗角内径（归一化到屏幕中心距角 1.0，默认 0.55）。</summary>
    public float VignetteInner { get; set; } = 0.55f;

    /// <summary>暗角外径（默认 1.1）。</summary>
    public float VignetteOuter { get; set; } = 1.1f;

    /// <summary>Bloom 阈值：亮度超过它的像素才会溢光（0..1，默认 0.75）。</summary>
    public float BloomThreshold { get; set; } = 0.75f;

    /// <summary>Bloom 强度（默认 0.6）。</summary>
    public float BloomIntensity { get; set; } = 0.6f;

    // ---- SSAO（屏幕空间环境光遮蔽）----
    private readonly IResourceLayout ssaoParamsLayout;

    /// <summary>
    /// 相机远裁剪面自适应（默认开启）：每帧按「相机到场景几何包围盒最远角」的距离
    /// 自动决定投影用 far（至少 100，留 15% 余量）。相机再拉远也不会把场景裁出 far 外的「黑洞」，
    /// 也不用改用户相机自己的 Far 属性（只影响本次渲染用的投影矩阵）。
    /// </summary>
    public bool AutoFar { get; set; } = true;

    private float effectiveFar = 10000f;
    private float currentRenderDistance;
    private float currentRenderDistanceFade;

    /// <summary>是否开启 SSAO（默认开启）。</summary>
    public bool SsaoEnabled { get; set; } = true;

    /// <summary>SSAO 采样半径（世界单位，默认 70）。</summary>
    /// <summary>
    /// 阴影法线偏移（世界单位，默认 1.5）：采样阴影前把点沿几何法线外推一点，
    /// 消除斜面对光时的自阴影粉刺（大三角形上会出现半面变暗/斜条纹）。
    /// </summary>
    public float ShadowNormalBias { get; set; } = 2.0f;

    public float SsaoRadius { get; set; } = 32f;

    /// <summary>SSAO 深度偏移（世界单位，默认 3）。</summary>
    public float SsaoBias { get; set; } = 4f;

    /// <summary>SSAO 强度（0..1，默认 0.9：最终 ao = mix(1, ao, 强度)）。</summary>
    public float SsaoStrength { get; set; } = 0.7f;

    /// <summary>SSAO 对比度（pow 指数，默认 1.5）。</summary>
    public float SsaoPower { get; set; } = 1.5f;

    private readonly IResourceLayout ssrSampleLayout;

    /// <summary>是否开启 SSR（屏幕空间反射，默认开启）。</summary>
    public bool SsrEnabled { get; set; } = true;

    /// <summary>SSR 最大追踪距离（世界单位，默认 600）。</summary>
    public float SsrMaxDistance { get; set; } = 600f;

    /// <summary>SSR 深度厚度阈值（世界单位，默认 25：射线穿透深度在这个范围内算命中）。</summary>
    public float SsrThickness { get; set; } = 25f;

    /// <summary>SSR 强度（默认 0.8）。</summary>
    public float SsrIntensity { get; set; } = 0.8f;

    private IShader ssrFragmentShader;
    private IPipeline ssrPipeline;
    private IRenderTarget ssrTarget;
    private IRenderTarget ssrTargetB;
    private IResourceSet ssrSampleSet;
    private IResourceSet ssrBlurA;
    private IResourceSet ssrBlurB;
    private ITexture ssrSampleDepthTex;
    private IDeviceBuffer ssrParamBuffer;
    private IResourceSet ssrParamSet;
    private uint ssrW;
    private uint ssrH;

    /// <summary>是否开启镜头光晕（lens flare，默认开启）。</summary>
    public bool FlareEnabled { get; set; } = true;

    /// <summary>光晕强度（默认 0.6）。</summary>
    public float FlareIntensity { get; set; } = 1.0f;

    /// <summary>光晕的高亮阈值（只对超过它的像素产生光晕，默认 0.85）。</summary>
    public float FlareThreshold { get; set; } = 0.9f;

    private IRenderTarget flareTarget;
    private uint flareW;
    private uint flareH;

    private IShader ssaoFragmentShader;
    private IPipeline ssaoPipeline;
    private IDeviceBuffer ssaoParamBuffer;
    private IResourceSet ssaoParamSet;
    private IRenderTarget aoTargetA;
    private IRenderTarget aoTargetB;
    private IResourceSet aoSampleA;
    private IResourceSet aoSampleB;
    private IResourceSet ssaoDepthSet;
    private ITexture ssaoDepthTex;
    private uint aoW;
    private uint aoH;

    // ---- 阴影贴图 pass（首次需要时创建）----
    private IRenderTarget shadowTarget;
    private IDeviceBuffer shadowFrameBuffer;
    private IResourceSet shadowFrameSet;
    private IPipeline shadowPipeline;
    private IShader shadowVertexShader;
    private IShader shadowFragmentShader;
    private VertexLayoutDescription meshVertexLayout;
    private readonly IResourceLayout resolveLayout;
    private IResourceLayout resolveShaderHintLayout;
    private readonly int bufferCount;
    private bool simpleSlotMode;

    /// <summary>
    /// 显存预算（字节，默认 384 MiB；&lt;= 0 表示不限制）。
    /// <para>
    /// 槽位创建时会按「共享场景目标 + 每个槽位的直通目标」估算显存：
    /// 超出预算就把槽位数往下减（最少 1 个）—— 超高分辨率 / 超采样时自动退成单槽。
    /// </para>
    /// </summary>
    public long MemoryBudgetBytes { get; set; } = 384L << 20;

    /// <summary>当前实际使用的槽位数（诊断用）。</summary>
    public int SlotCount
    {
        get
        {
            lock (FrameworkSync.Gate)
                return slots.Length;
        }
    }
    private readonly bool immediateMode;

    private readonly ScopeGeometryComposer composer = new();
    private readonly Dictionary<(ITexture Texture, ITexture Normal, ITexture Shadow, ITexture GbufDepth), IResourceSet> textureSets = [];
    private ITexture whiteTexture;
    private ITexture flatNormalTexture;
    private IResourceSet whiteTextureSet;
    private IResourceLayout meshShaderHintLayout;

    // ---- 共享 GPU 资源（首次 Submit 时创建） ----
    private IShader meshVertexShader;
    private IShader meshFragmentShader;
    private IShader fullscreenVertexShader;
    private IShader fullscreenFragmentShader;
    private IPipeline transparentPipeline;
    private IPipeline unpremultiplyPipeline;
    private IDeviceBuffer fullscreenQuadBuffer;
    private ICommandList commandList;

    // ---- 槽位 ----
    private sealed class Slot
    {
        public uint StraightWidth;
        public uint StraightHeight;
        public IRenderTarget StraightTarget; // 直通 alpha 结果（1× 像素尺寸）
        public IResourceSet StraightSampleSet; // UI quad 采样直通纹理
        public IDeviceBuffer FrameBuffer;
        public IResourceSet FrameSet;
        public IDeviceBuffer ResolveBuffer;
        public IResourceSet ResolveSet;
        public IDeviceBuffer VertexBuffer;
        public IGraphicsFence Fence;
        public Vector2 UvMax;
    }

    private Slot[] slots = [];
    private int writeIndex;

    // ---- 共享场景目标（颜色 + 深度，渲染分辨率）----
    // 只有 3D pass 与还原 pass 用它，提交结束就没人再读；所有槽位共用一份。
    // 槽位只各自保留「直通 alpha 结果」（要给主 UI 采样、要跨帧存活）。
    // ---- 延迟渲染：G-Buffer 目标 + 最终颜色目标 ----
    private IRenderTarget gbufTarget;   // [0] albedo+metallic, [1] normal+roughness, [2] 线性深度+反射率, 带硬件深度
    private IRenderTarget litTarget;    // 最终颜色（延迟光照输出 + 透明混合）
    private IResourceLayout gbufSampleLayout;
    private IResourceLayout lightSampleLayout;
    private IShader forwardFragmentShader;   // 透明物体的 forward 着色器（原 MeshFragmentCode）
    private IShader gbufferFragmentShader;
    private IShader deferredLightFragmentShader;
    private IPipeline gbufferPipeline;
    private IPipeline lightingPipeline;
    private readonly Dictionary<(ITexture, ITexture), IResourceSet> gbufTextureSets = [];
    private IResourceSet gbufFallbackSet;
    private IResourceSet lightingSet;
    private ITexture lightingShadowTex;
    private ITexture lightingAlbedoTex;
    private ITexture lightingNormalTex;
    private ITexture lightingDepthTex;
    private IResourceSet sceneBloomSampleSet; // 场景纹理 + Bloom 内部采样布局
    private IResourceSet resolveSceneSet; // (场景, Bloom, SSAO) 三采样器，还原 pass 用
    private ITexture resolveSceneBloomTex;
    private ITexture resolveSceneAoTex;
    private ITexture resolveSceneSsrTex;
    private ITexture resolveSceneFlareTex;
    private ITexture resolveSceneDepthTex;
    private uint sceneWidth;
    private uint sceneHeight;
    private IGraphicsFence sceneFence; // 上一次提交的 fence：它跑完（还原 pass 读完场景目标）前不能复用场景目标

    private int pendingIndex = -1;
    private int presentedIndex = -1;

    private static readonly RgbaFloat White = new(1f, 1f, 1f, 1f);

    /// <summary>本次提交实际写入的顶点数（诊断用）。</summary>
    public int LastVertexCount { get; private set; }

    /// <summary>本次提交是否真的绘制了内容（诊断用）。</summary>
    public bool LastFrameRendered { get; private set; }

    /// <summary>
    /// 异步渲染（默认开启）：要写入的槽位上一次提交还没完成时不等待 ——
    /// 这一次 <see cref="Submit"/> 直接放弃、继续呈现上一张已完成的纹理，下一帧再试。
    /// 关闭时改为同步等待该槽位完成后再渲染。
    /// </summary>
    private bool _async = true;

    public bool Async
    {
        get
        {
            lock (FrameworkSync.Gate)
                return _async;
        }
        set
        {
            lock (FrameworkSync.Gate)
                _async = value;
        }
    }

    /// <param name="device">渲染线程所属设备。</param>
    /// <param name="quadLayout">UI 主渲染器采样纹理用的资源布局（合成 quad 用）。</param>
    /// <param name="bufferCount">离屏槽位数（最低 1，默认 2）。</param>
    /// <param name="immediateMode">即时模式：渲染完当帧就呈现（忽略双缓冲的延迟）。</param>
    public ScopeRenderer(
        IGraphicsDevice device,
        IResourceLayout quadLayout,
        int bufferCount = SlotCountLimit,
        bool immediateMode = false
    )
    {
        this.device = device ?? throw new ArgumentNullException(nameof(device));
        this.quadLayout = quadLayout ?? throw new ArgumentNullException(nameof(quadLayout));
        this.bufferCount = Math.Clamp(bufferCount, 1, SlotCountLimit);
        this.immediateMode = immediateMode;

        var factory = device.ResourceFactory;

        frameLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Frame",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Vertex | ShaderStage.Fragment,
                        SizeInBytes = FrameUniformBytes,
                    },
                ],
            }
        );

        sampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Texture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "NormalTexture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "ShadowMap",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "GbufDepth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        // 还原 pass 只采场景纹理一张：单元素采样器布局（与网格的两采样器布局分开）
        resolveSampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Scene",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Bloom",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Ssao",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Ssr",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Flare",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        // 阴影贴图采样：打包深度的 3 个字节不能被插值，用最近邻 + Clamp
        shadowSampler = factory.CreateSampler(
            new SamplerCreateInfo
            {
                MinFilter = SampleFilter.Nearest,
                MagFilter = SampleFilter.Nearest,
                MipmapMode = MipmapMode.Nearest,
                AddressU = SamplerAddressMode.Clamp,
                AddressV = SamplerAddressMode.Clamp,
                AddressW = SamplerAddressMode.Clamp,
                MaxLod = 0,
            }
        );

        gbufSampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Texture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "NormalTexture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        lightSampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Albedo",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Normal",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "ShadowMap",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        bloomParamsLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "BloomParams",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = BloomUniformBytes,
                    },
                ],
            }
        );

        bloomSampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Bloom",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        ssrSampleLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Color",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                ],
            }
        );

        ssaoParamsLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "SsaoParams",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = SsaoUniformBytes,
                    },
                ],
            }
        );

        resolveLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Resolve",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = ResolveUniformBytes,
                    },
                ],
            }
        );
    }

    #region 对外呈现状态

    /// <summary>当前可直接采样的直通 alpha 纹理资源集；还没有可用结果时为 null。</summary>
    public IResourceSet PresentedTextureSet
    {
        get
        {
            lock (FrameworkSync.Gate)
                return presentedIndex >= 0 && slots.Length > 0
                    ? slots[presentedIndex].StraightSampleSet
                    : null;
        }
    }

    /// <summary>呈现纹理里实际有效的 UV 区域（量化后目标尺寸可能大于内容区域）。</summary>
    public Vector2 PresentedUvMax
    {
        get
        {
            lock (FrameworkSync.Gate)
                return presentedIndex >= 0 && slots.Length > 0
                    ? slots[presentedIndex].UvMax
                    : Vector2.One;
        }
    }

    /// <summary>
    /// 把上一帧已提交的结果提升为呈现目标。每次 Compose 都要调用：
    /// 内容不再变化时不会再走 <see cref="Submit"/>，但「新结果晚一帧上屏」仍要完成。
    /// </summary>
    public void PromotePresentation()
    {
        lock (FrameworkSync.Gate)
        {
            if (immediateMode || slots.Length <= 1 || pendingIndex < 0)
                return;
            if (pendingIndex == presentedIndex)
                return;

            var fence = slots[pendingIndex].Fence;
            if (fence != null && !fence.IsSignaled)
                return;

            presentedIndex = pendingIndex;
        }
    }

    #endregion

    #region 提交

    /// <summary>
    /// 把 <paramref name="scope"/> 从 <paramref name="camera"/> 的视角渲染到下一张槽位并提交。
    /// </summary>
    /// <param name="scope">场景根</param>
    /// <param name="camera">相机</param>
    /// <param name="pixelSize">视口像素尺寸（= 控件在屏幕上的最终像素大小）</param>
    /// <param name="resolution">超采样倍率：<c>&gt; 0</c> = 按该倍数渲染再降采样回 1×；其余按 1×。</param>
    /// <param name="rgss">是否使用 RGSS（旋转网格 4 点）降采样；可与任意正数倍率叠加。</param>
    /// <param name="viewScale">View 的累积缩放（供 <see cref="ScopeBuildContext.Scale"/>）。</param>
    /// <param name="viewContext">
    /// 本次渲染该 Scope 的 View 的 UI 上下文（<c>ScopeView.Context</c>），
    /// 供 Scope 未绑定 Context 时回退 —— 见 <see cref="ScopeBuildContext.ViewContext"/>。
    /// </param>
    /// <returns>true = 本帧真的提交了一次渲染；false = 异步模式下因槽位未完成而跳过。</returns>
    public bool Submit(
        Scope scope,
        ScopeCamera camera,
        Vector2 pixelSize,
        float resolution,
        bool rgss = false,
        float viewScale = 1f,
        UIContext viewContext = null,
        float renderDistance = 0f,
        float renderDistanceFade = 0f
    )
    {
        lock (FrameworkSync.Gate)
            return SubmitCore(
                scope,
                camera,
                pixelSize,
                resolution,
                rgss,
                viewScale,
                viewContext,
                renderDistance,
                renderDistanceFade
            );
    }

    private bool SubmitCore(
        Scope scope,
        ScopeCamera camera,
        Vector2 pixelSize,
        float resolution,
        bool rgss,
        float viewScale,
        UIContext viewContext,
        float renderDistance,
        float renderDistanceFade
    )
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(camera);

        float outW = MathF.Max(pixelSize.X, 1f);
        float outH = MathF.Max(pixelSize.Y, 1f);

        // 渲染倍率只看正数（<=0 按 1×）；RGSS 是独立的开关，可与任意倍率叠加。
        bool rgssMode = rgss;
        float factor = resolution > 0f ? resolution : 1f;
        Vector2 renderSize = ComputeRenderSize(new Vector2(outW, outH), factor);

        // 目标尺寸按 64 像素一档量化：缩放动画不会每帧换纹理。
        uint sceneW = Quantize(renderSize.X);
        uint sceneH = Quantize(renderSize.Y);
        uint straightW = Quantize(outW);
        uint straightH = Quantize(outH);

        // 场景渲染尺寸 = 量化后的完整目标尺寸：这样 G-Buffer / 延迟光照 / SSAO / SSR 等各个
        // 全屏 pass 的 uv 都是 0..1 覆盖整张纹理，不存在「只画到目标左上子矩形」的错位
        // （此前渲染分辨率 0.5 时量化放大，右侧/下侧会缺一块）。
        renderSize = new Vector2(sceneW, sceneH);

        // 1× 且无 RGSS：场景目标与直通目标同尺寸、不需要降采样。
        // 单槽即可（不会出现「同一槽位被本帧渲染覆盖、上帧还在被主 UI 采样」）——
        // 省掉一份输出尺寸的直通纹理。同队列提交顺序保证先渲染后采样。
        bool simple = MathF.Abs(factor - 1f) < 1e-4f && !rgssMode;
        EnsureSlots(sceneW, sceneH, straightW, straightH, simple);

        var slot = slots[writeIndex];

        // 共享场景目标被上一次提交占用中（还原 pass 还在读它）：
        // 异步模式跳过本帧（继续用上一帧结果），同步模式等待。
        if (sceneFence != null && !sceneFence.IsSignaled)
        {
            if (Async)
                return false;
            sceneFence.Wait();
        }

        // 复用槽位前确认上一次使用它的提交已完成。
        // 异步模式：还没完成就跳过本帧（继续用上一帧结果），不在这里阻塞等待。
        if (slot.Fence != null)
        {
            if (!slot.Fence.IsSignaled)
            {
                if (Async)
                    return false;
                slot.Fence.Wait();
            }
            slot.Fence.Dispose();
            slot.Fence = null;
        }
        // 到这里上一次提交已结束（已 signaled 或已等待），场景目标可以安全复用
        sceneFence = null;

        // ---- CPU 侧合并（本地顶点 → 世界空间，材质色/不透明度烘进顶点色） ----
        // 传给对象的呈现上下文：View 的缩放 + View 实际渲染像素尺寸 + 该 View 的 UI 上下文
        float distFade = MathF.Max(renderDistanceFade, 0f);
        composer.Compose(
            scope,
            camera,
            new ScopeBuildContext(viewScale, renderSize, viewContext),
            renderDistance,
            distFade
        );
        // 自适应 far：相机到场景几何包围盒最远角的距离 × 1.15（+10 余量），至少 100
        if (AutoFar && composer.HasWorldBounds)
        {
            Vector3d camPos = camera.Position;
            Vector3d min = composer.WorldMin;
            Vector3d max = composer.WorldMax;
            double bestSq = 0d;
            for (int c = 0; c < 8; c++)
            {
                var corner = new Vector3d(
                    (c & 1) == 0 ? min.X : max.X,
                    (c & 2) == 0 ? min.Y : max.Y,
                    (c & 4) == 0 ? min.Z : max.Z
                );
                Vector3d d = corner - camPos;
                double sq = d.LengthSquared();
                if (sq > bestSq)
                    bestSq = sq;
            }
            effectiveFar = (float)Math.Clamp(Math.Sqrt(bestSq) * 1.15 + 10d, 100d, 1e8);
        }
        else
        {
            effectiveFar = MathF.Max(camera.Far.Value, 1e-3f);
        }

        currentRenderDistance = renderDistance;
        currentRenderDistanceFade = distFade;

        // 渲染视距：远裁剪面放到「视距 + 淡出距离」（几何本身已在顶点管线按球面裁过，
        // 远平面这里兜底避免被更近的 far 提前切掉淡出带）
        if (renderDistance > 0f)
        {
            float clipR = renderDistance + distFade;
            effectiveFar = MathF.Min(effectiveFar, MathF.Max(clipR, camera.Near.Value + 0.01f));
        }

        var arena = composer.Arena;
        LastVertexCount = arena.Count;

        // ---- 上传顶点 ----
        bool hasGeometry = arena.Count > 0;
        if (hasGeometry)
        {
            EnsureVertexBuffer(slot, (uint)(arena.Count * ScopeVertex.SizeInBytes));
            slot.VertexBuffer.Update(0, MemoryMarshal.AsBytes(arena.SpanRaw));
        }

        if (composer.HasShadowMap && hasGeometry)
            EnsureShadowResources();

        // ---- 更新 UBO ----
        UpdateFrameUniform(slot, scope, camera, renderSize.X, renderSize.Y);
        bool bloomOn = BloomEnabled;
        UpdateResolveUniform(
            slot,
            renderSize,
            new Vector2(outW, outH),
            rgssMode,
            bloomOn,
            SsrEnabled,
            FlareEnabled
        );

        // ---- 录制 ----
        commandList ??= device.ResourceFactory.CreateCommandList("ScopeRenderer");

        using (commandList.Record())
        {
            // 0) 阴影 pass：从光源方向把不透明几何画进阴影贴图（颜色目标里存打包的深度）
            if (composer.HasShadowMap && hasGeometry && shadowPipeline != null)
            {
                RecordShadowPass(slot);
            }

            // 1) GBuffer pass（不透明几何）→ G-Buffer 3 张附件 + 硬件深度
            commandList.SetRenderTarget(gbufTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));
            commandList.ClearColorTarget(1, new RgbaFloat(0.5f, 0.5f, 1f, 0f));
            commandList.ClearColorTarget(2, new RgbaFloat(1f, 1f, 1f, 0f));
            commandList.ClearDepthTarget(1f);
            DrawBatches(slot, gbufferPipeline, composer.OpaqueBatchesRaw, renderSize, gbuffer: true);

            // 1.1) 延迟光照 pass：全屏读 G-Buffer + 光源/阴影 → 写最终颜色
            commandList.SetRenderTarget(litTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));
            commandList.SetPipeline(lightingPipeline);
            commandList.SetViewport(0f, 0f, renderSize.X, renderSize.Y);
            commandList.SetGraphicsResourceSet(0, GetLightingSet());
            commandList.SetGraphicsResourceSet(1, slot.FrameSet);
            commandList.SetVertexBuffer(0, fullscreenQuadBuffer);
            commandList.Draw(6, 1, 0, 0);

            // 1.2) 透明 forward pass：混合进 litTarget（着色器里手动对比 G-Buffer 线性深度做遮挡）
            commandList.SetRenderTarget(litTarget);
            DrawBatches(slot, transparentPipeline, composer.TransparentBatchesRaw, renderSize);

            // 1.5) Bloom：提取高亮（1/4 分辨率）→ 横向模糊 → 纵向模糊，结果在 bloomTargetA
            if (bloomOn)
                RecordBloomPasses(sceneW, sceneH);

            // 1.6) SSAO：半分辨率算 AO → 横模糊 → 纵模糊，结果在 aoTargetA
            bool ssaoOn = SsaoEnabled;
            if (ssaoOn)
                RecordSsaoPasses(camera, renderSize, sceneW, sceneH);

            // 1.7) SSR：半分辨率屏幕空间反射（结果在 ssrTarget）
            bool ssrOn = SsrEnabled;
            if (ssrOn)
                RecordSsrPasses(camera, renderSize, sceneW, sceneH);

            // 1.8) 光晕源：1/4 分辨率高亮提取，供还原 pass 的鬼影/光环采样
            bool flareOn = FlareEnabled;
            if (flareOn)
                RecordFlarePass(sceneW, sceneH);

            // 2) 还原 / 降采样 pass → 1× 的直通 alpha 目标
            //    （RGSS 时同一遍里做旋转网格 4 点降采样；Bloom 在这一遍里加回去）
            commandList.SetRenderTarget(slot.StraightTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));
            commandList.SetPipeline(unpremultiplyPipeline);
            commandList.SetViewport(0f, 0f, outW, outH);
            commandList.SetGraphicsResourceSet(0, GetResolveSceneSet(bloomOn, ssaoOn, ssrOn, flareOn));
            commandList.SetGraphicsResourceSet(1, slot.ResolveSet);
            commandList.SetVertexBuffer(0, fullscreenQuadBuffer);
            commandList.Draw(6, 1, 0, 0);
        }

        // ---- 提交并取 fence ----
        IGraphicsFence fence = null;
        if (device is IGraphicsDeviceFences fences)
            fence = fences.SubmitCommandsAndAcquireFence(commandList);
        else
            device.SubmitCommands(commandList);
        slot.Fence = fence;
        sceneFence = fence;

        slot.UvMax = new Vector2(
            MathF.Min(outW / straightW, 1f),
            MathF.Min(outH / straightH, 1f)
        );

        // ---- 推进槽位 ----
        pendingIndex = writeIndex;
        bool presentNow = immediateMode || slots.Length == 1 || presentedIndex < 0;
        if (presentNow)
        {
            // 异步模式不在这里等 fence：同队列提交顺序保证后续采样发生在本次渲染之后
            if (fence != null && !Async)
                fence.Wait();
            presentedIndex = writeIndex;
        }
        writeIndex = (writeIndex + 1) % slots.Length;
        LastFrameRendered = true;
        return true;
    }

    /// <summary>
    /// 超采样渲染尺寸：以较长边为准乘倍数（向上取整），另一边按原宽高比（向上取整）。
    /// </summary>
    private static Vector2 ComputeRenderSize(Vector2 pixelSize, float factor)
    {
        float w = MathF.Max(pixelSize.X, 1f);
        float h = MathF.Max(pixelSize.Y, 1f);
        float f = MathF.Max(factor, 0.01f);

        if (w >= h)
        {
            float rw = MathF.Max(1f, MathF.Ceiling(w * f));
            float rh = MathF.Max(1f, MathF.Ceiling(rw * (h / w)));
            return new Vector2(rw, rh);
        }

        float rh2 = MathF.Max(1f, MathF.Ceiling(h * f));
        float rw2 = MathF.Max(1f, MathF.Ceiling(rh2 * (w / h)));
        return new Vector2(rw2, rh2);
    }

    /// <summary>降采样 / 还原 pass 的参数：输出 uv → 场景纹理 uv 的缩放、每输出像素的步长、RGSS 开关。</summary>
    private void UpdateResolveUniform(
        Slot slot,
        Vector2 renderSize,
        Vector2 outSize,
        bool rgss,
        bool bloomOn,
        bool ssrOn,
        bool flareOn
    )
    {
        float uvScaleX = renderSize.X / sceneWidth;
        float uvScaleY = renderSize.Y / sceneHeight;
        // 一个输出像素在场景纹理 uv 里的步长（RGSS 的偏移以“输出像素”为单位）
        float stepX = renderSize.X / outSize.X / sceneWidth;
        float stepY = renderSize.Y / outSize.Y / sceneHeight;

        Span<float> data = stackalloc float[ResolveUniformBytes / 4];
        data[0] = uvScaleX;
        data[1] = uvScaleY;
        data[2] = stepX;
        data[3] = stepY;
        data[4] = rgss ? 1f : 0f;
        data[5] = 0f;
        data[6] = 0f;
        data[7] = 0f;
        // vec4 Bloom：x = 强度，y = 是否启用
        // vec4 Bloom：x = 强度，y = 是否启用 Bloom，z = 是否启用 SSR
        data[8] = BloomIntensity;
        data[9] = bloomOn ? 1f : 0f;
        data[10] = ssrOn ? 1f : 0f;
        data[11] = 0f;
        // vec4 Flare：x = 强度，y = 是否启用
        data[12] = FlareIntensity;
        data[13] = flareOn ? 1f : 0f;
        data[14] = 0f;
        data[15] = 0f;
        // vec4 Tone：x = 曝光，y = 是否启用
        data[16] = Exposure;
        data[17] = ToneMappingEnabled ? 1f : 0f;
        data[18] = 0f;
        data[19] = 0f;
        // vec4 Fog：x = 起始深度，y = 结束深度，z = far（把打包线性深度还原成世界深度）
        data[20] = MathF.Max(FogStart, 0f);
        data[21] = MathF.Max(FogEnd, FogStart + 1e-3f);
        data[22] = MathF.Max(effectiveFar, 1e-3f);
        data[23] = FogEnabled ? 1f : 0f;
        // vec4 FogColor
        RgbaFloat fc = FogColor;
        data[24] = fc.R;
        data[25] = fc.G;
        data[26] = fc.B;
        data[27] = 0f;
        // vec4 Vignette：x = 强度，y = 内径，z = 外径，w = 是否启用
        data[28] = Math.Clamp(VignetteStrength, 0f, 1f);
        data[29] = VignetteInner;
        data[30] = MathF.Max(VignetteOuter, VignetteInner + 1e-3f);
        data[31] = VignetteEnabled ? 1f : 0f;

        slot.ResolveBuffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    #endregion

    #region 批次绘制

    /// <summary>按批次绘制一段顶点：每批换一次贴图（set = 1），同贴图连续批次复用绑定。</summary>
    private void DrawBatches(
        Slot slot,
        IPipeline pipeline,
        IReadOnlyList<ScopeBatch> batches,
        Vector2 renderSize,
        bool gbuffer = false
    )
    {
        ITexture currentShadowTex = shadowTarget != null && composer.HasShadowMap
            ? shadowTarget.ColorTextures[0]
            : whiteTexture;
        ITexture gbufDepthTex = gbufTarget.ColorTextures[2];
        if (batches.Count == 0)
            return;

        commandList.SetPipeline(pipeline);
        commandList.SetViewport(0f, 0f, renderSize.X, renderSize.Y);
        commandList.SetGraphicsResourceSet(1, slot.FrameSet);
        commandList.SetVertexBuffer(0, slot.VertexBuffer);

        IResourceSet current = null;
        for (int i = 0; i < batches.Count; i++)
        {
            var b = batches[i];
            int count = b.Count - b.Count % 3;
            if (count <= 0)
                continue;

            var set = gbuffer
                ? GetGbufTextureSet(b.Texture, b.NormalTexture)
                : GetTextureSet(b.Texture, b.NormalTexture, currentShadowTex, gbufDepthTex);
            if (!ReferenceEquals(set, current))
            {
                commandList.SetGraphicsResourceSet(0, set);
                current = set;
            }

            commandList.Draw((uint)count, 1, (uint)b.Start, 0);
        }
    }

    /// <summary>GBuffer pass 的（贴图, 法线贴图）资源集（2 采样器）。</summary>
    private IResourceSet GetGbufTextureSet(ITexture texture, ITexture normalTexture)
    {
        var tex = texture ?? whiteTexture;
        var nrm = normalTexture ?? flatNormalTexture;
        if (ReferenceEquals(tex, whiteTexture) && ReferenceEquals(nrm, flatNormalTexture))
            return gbufFallbackSet;

        var key = (tex, nrm);
        if (gbufTextureSets.TryGetValue(key, out var set))
            return set;

        set = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = gbufSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(tex),
                    ResourceBinding.FromTextureSampler(nrm),
                ],
            }
        );
        gbufTextureSets[key] = set;
        return set;
    }

    /// <summary>延迟光照 pass 的资源集：(albedo, normal, depth, shadow)。</summary>
    private IResourceSet GetLightingSet()
    {
        var shadowTex = shadowTarget != null && composer.HasShadowMap
            ? shadowTarget.ColorTextures[0]
            : whiteTexture;
        ITexture albedoTex = gbufTarget.ColorTextures[0];
        ITexture normalTex = gbufTarget.ColorTextures[1];
        ITexture depthTex = gbufTarget.ColorTextures[2];
        if (
            lightingSet != null
            && ReferenceEquals(lightingShadowTex, shadowTex)
            && ReferenceEquals(lightingAlbedoTex, albedoTex)
            && ReferenceEquals(lightingNormalTex, normalTex)
            && ReferenceEquals(lightingDepthTex, depthTex)
        )
            return lightingSet;

        Release(lightingSet);
        lightingSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = lightSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(albedoTex),
                    ResourceBinding.FromTextureSampler(normalTex),
                    ResourceBinding.FromTextureSampler(depthTex, shadowSampler),
                    ResourceBinding.FromTextureSampler(shadowTex, shadowSampler),
                ],
            }
        );
        lightingShadowTex = shadowTex;
        lightingAlbedoTex = albedoTex;
        lightingNormalTex = normalTex;
        lightingDepthTex = depthTex;
        return lightingSet;
    }

    /// <summary>按（贴图, 法线贴图, 阴影贴图）取并缓存资源集；null 用 1x1 白 / 平坦法线纹理兜底。</summary>
    private IResourceSet GetTextureSet(
        ITexture texture,
        ITexture normalTexture,
        ITexture shadowTexture,
        ITexture gbufDepthTexture
    )
    {
        var tex = texture ?? whiteTexture;
        var nrm = normalTexture ?? flatNormalTexture;
        var shadow = shadowTexture ?? whiteTexture;
        var gdepth = gbufDepthTexture ?? whiteTexture;
        if (
            ReferenceEquals(tex, whiteTexture)
            && ReferenceEquals(nrm, flatNormalTexture)
            && ReferenceEquals(shadow, whiteTexture)
            && ReferenceEquals(gdepth, whiteTexture)
        )
            return whiteTextureSet;

        var key = (tex, nrm, shadow, gdepth);
        if (textureSets.TryGetValue(key, out var set))
            return set;

        set = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = sampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(tex),
                    ResourceBinding.FromTextureSampler(nrm),
                    ResourceBinding.FromTextureSampler(shadow, shadowSampler),
                    ResourceBinding.FromTextureSampler(gdepth, shadowSampler),
                ],
            }
        );
        textureSets[key] = set;
        return set;
    }

    #endregion

    #region 槽位与 GPU 资源

    private static uint Quantize(float value) =>
        (uint)(MathF.Max(1f, MathF.Ceiling(value / 64f)) * 64f);

    private int EffectiveSlotCount => immediateMode ? 1 : bufferCount;

    private void EnsureSlots(
        uint sceneW,
        uint sceneH,
        uint straightW,
        uint straightH,
        bool simple
    )
    {
        if (
            slots.Length > 0
            && simpleSlotMode == simple
            && sceneWidth == sceneW
            && sceneHeight == sceneH
            && slots[0].StraightWidth == straightW
            && slots[0].StraightHeight == straightH
        )
            return;

        ReleaseSlots();

        sceneWidth = sceneW;
        sceneHeight = sceneH;
        simpleSlotMode = simple;

        // 槽位数：配置值 → 简单模式（无需双缓冲）降到 1 → 再按显存预算往下减
        int count = EffectiveSlotCount;
        if (simple)
            count = 1;

        // 显存估算：共享场景目标（颜色 4 字节 + 深度）+ 每槽位的直通目标（RGBA8）
        // 深度按后端实际占用取：D32S8 在 Vulkan 上是 8 字节打包，D24S8 是 4 字节
        bool d32 = device.Capabilities.IsTextureFormatSupported(
            PixelFormat.D32FloatS8UInt,
            TextureUsage.DepthStencilTarget
        );
        long sceneBytes = (long)sceneW * sceneH * (4 + (d32 ? 8 : 4));
        long slotBytes = (long)straightW * straightH * 4;
        if (MemoryBudgetBytes > 0)
        {
            long left = MemoryBudgetBytes - sceneBytes;
            int fit = left > 0 ? (int)Math.Max(1L, left / Math.Max(slotBytes, 1L)) : 1;
            if (count > fit)
                count = fit;
        }
        count = Math.Max(1, count);

        CreateSceneTarget(sceneW, sceneH);

        slots = new Slot[count];
        for (int i = 0; i < count; i++)
            slots[i] = CreateSlot(straightW, straightH);

        EnsurePipelines(slots[0]);

        writeIndex = 0;
        pendingIndex = -1;
        presentedIndex = -1;
    }

    /// <summary>创建共享的场景目标（颜色 + 深度，渲染分辨率）。</summary>
    private void CreateSceneTarget(uint sceneW, uint sceneH)
    {
        var factory = device.ResourceFactory;

        // 深度格式优先 D32FloatS8UInt：实测 SDL3/Vulkan 下 D24UNormS8UInt 在相机拉远
        // （两三千单位）后深度几乎分不出前后，远处的网格会穿到物体前面（看着像没开深度测试）。
        // 驱动不支持 D32 时退回 D24。
        PixelFormat depthFormat = device.Capabilities.IsTextureFormatSupported(
            PixelFormat.D32FloatS8UInt,
            TextureUsage.DepthStencilTarget
        )
            ? PixelFormat.D32FloatS8UInt
            : PixelFormat.D24UNormS8UInt;

        // G-Buffer：[0] albedo+metallic，[1] normal+roughness，[2] 线性深度+反射率；带硬件深度（不透明遮挡）
        gbufTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = sceneW,
                Height = sceneH,
                ColorFormats =
                [
                    PixelFormat.R8G8B8A8UNorm,
                    PixelFormat.R8G8B8A8UNorm,
                    PixelFormat.R8G8B8A8UNorm,
                ],
                DepthFormat = depthFormat,
            }
        );
        // 最终颜色目标（延迟光照写它，透明 forward 混合上来；无深度附件，透明靠 shader 手动深度遮挡）
        litTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = sceneW,
                Height = sceneH,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        sceneBloomSampleSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings = [ResourceBinding.FromTextureSampler(litTarget.ColorTextures[0])],
            }
        );
    }

    private Slot CreateSlot(uint straightW, uint straightH)
    {
        var factory = device.ResourceFactory;

        var straightTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = straightW,
                Height = straightH,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );

        var frameBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = FrameUniformBytes,
                Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
            }
        );

        var resolveBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = ResolveUniformBytes,
                Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
            }
        );

        return new Slot
        {
            StraightWidth = straightW,
            StraightHeight = straightH,
            StraightTarget = straightTarget,
            StraightSampleSet = factory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = quadLayout,
                    Texture = straightTarget.ColorTextures[0],
                }
            ),
            FrameBuffer = frameBuffer,
            FrameSet = factory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = frameLayout,
                    Bindings = [ResourceBinding.FromBuffer(frameBuffer)],
                }
            ),
            ResolveBuffer = resolveBuffer,
            ResolveSet = factory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = resolveLayout,
                    Bindings = [ResourceBinding.FromBuffer(resolveBuffer)],
                }
            ),
        };
    }

    private void EnsurePipelines(Slot template)
    {
        if (gbufferPipeline != null)
            return;

        var factory = device.ResourceFactory;

        // SDL3 只在创建着色器时统计资源数量：网格着色器用「帧 UBO + 贴图采样器」两份资源
        meshShaderHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Texture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "NormalTexture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "ShadowMap",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "GbufDepth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Frame",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Vertex | ShaderStage.Fragment,
                        SizeInBytes = FrameUniformBytes,
                    },
                ],
            }
        );
        meshVertexShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(MeshVertexCode),
                EntryPoint = "main",
                ResourceLayout = meshShaderHintLayout,
            }
        );
        forwardFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(ForwardFragmentCode),
                EntryPoint = "main",
                ResourceLayout = meshShaderHintLayout,
            }
        );

        // GBuffer 着色器：2 采样器（贴图/法线贴图）+ Frame UBO（片元用 DepthInfo）=> 写 3 张 G-Buffer
        var gbufHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Texture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "NormalTexture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Frame",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = FrameUniformBytes,
                    },
                ],
            }
        );
        gbufferFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(GbufferFragmentCode),
                EntryPoint = "main",
                ResourceLayout = gbufHintLayout,
            }
        );

        // 延迟光照着色器：4 采样器（albedo/normal/depth/shadow）+ Frame UBO（含 InvViewProj 等）
        var lightHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Albedo",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Normal",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "ShadowMap",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Frame",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = FrameUniformBytes,
                    },
                ],
            }
        );
        deferredLightFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(DeferredLightFragmentCode),
                EntryPoint = "main",
                ResourceLayout = lightHintLayout,
            }
        );
        fullscreenVertexShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(FullscreenVertexCode),
                EntryPoint = "main",
            }
        );
        // SDL3 只在创建着色器时统计资源数量：给一份合并提示（sampler + UBO）
        resolveShaderHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Texture",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Bloom",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Ssao",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Ssr",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Flare",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Resolve",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = ResolveUniformBytes,
                    },
                ],
            }
        );
        fullscreenFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(FullscreenFragmentCode),
                EntryPoint = "main",
                ResourceLayout = resolveShaderHintLayout,
            }
        );

        meshVertexLayout = new VertexLayoutDescription
        {
            Attributes =
            [
                new() { Format = VertexFormat.Float3, Offset = 0 }, // Position
                new() { Format = VertexFormat.Float3, Offset = 12 }, // Normal
                new() { Format = VertexFormat.Float4, Offset = 24 }, // Color
                new() { Format = VertexFormat.Float2, Offset = 40 }, // UV
                new() { Format = VertexFormat.Float3, Offset = 48 }, // Material (metallic, roughness, normalStrength)
            ],
            Stride = ScopeVertex.SizeInBytes,
        };

        var fullscreenLayout = new VertexLayoutDescription
        {
            Attributes =
            [
                new() { Format = VertexFormat.Float2, Offset = 0 }, // Position
                new() { Format = VertexFormat.Float2, Offset = 8 }, // UV
            ],
            Stride = FullscreenVertex.SizeInBytes,
        };

        var depthOpaque = new DepthStencilStateDescription
        {
            DepthTestEnabled = true,
            DepthWriteEnabled = true,
            DepthComparison = CompareFunction.LessOrEqual,
        };

        var depthTransparent = new DepthStencilStateDescription
        {
            DepthTestEnabled = true,
            DepthWriteEnabled = false,
            DepthComparison = CompareFunction.LessOrEqual,
        };

        // 预乘 alpha 混合：源已乘过 alpha，因子用 One。
        var premultipliedBlend = new BlendStateDescription
        {
            AttachmentStates =
            [
                new BlendAttachmentDescription
                {
                    BlendEnabled = true,
                    SourceColorFactor = BlendFactor.One,
                    DestinationColorFactor = BlendFactor.InverseSourceAlpha,
                    ColorFunction = BlendOperation.Add,
                    SourceAlphaFactor = BlendFactor.One,
                    DestinationAlphaFactor = BlendFactor.InverseSourceAlpha,
                    AlphaFunction = BlendOperation.Add,
                },
            ],
        };

        // 背面剔除：默认几何（Box / Ball / Grid / OBJ）的顶点都是「从外面看逆时针」，
        // 所以正面 = 逆时针。双面都可见的薄片请自己把两个面都写出来（或以后加材质字段）。
        var rasterizer = new RasterizerStateDescription
        {
            CullMode = FaceCullMode.Back,
            FillMode = PolygonFillMode.Solid,
            FrontFace = FrontFace.CounterClockwise,
            DepthClipEnabled = true,
            ScissorTestEnabled = true,
        };

        // GBuffer pass（不透明）：写 3 张 G-Buffer，深度测试+写入
        gbufferPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = rasterizer,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [meshVertexLayout],
                        Shaders = [meshVertexShader, gbufferFragmentShader],
                    },
                    Outputs = gbufTarget.OutputFormat,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = depthOpaque,
                },
                ResourceLayouts = [gbufSampleLayout, frameLayout],
            }
        );

        // 延迟光照 pass：全屏，输出最终颜色（无深度）
        lightingPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = new RasterizerStateDescription
                    {
                        CullMode = FaceCullMode.None,
                        FillMode = PolygonFillMode.Solid,
                        FrontFace = FrontFace.CounterClockwise,
                        DepthClipEnabled = false,
                        ScissorTestEnabled = true,
                    },
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [fullscreenLayout],
                        Shaders = [fullscreenVertexShader, deferredLightFragmentShader],
                    },
                    Outputs = litTarget.OutputFormat,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = DepthStencilStateDescription.Disabled,
                },
                ResourceLayouts = [lightSampleLayout, frameLayout],
            }
        );

        // 透明 forward pass：混合进 litTarget（无深度附件，着色器里手动对比 G-Buffer 深度）
        transparentPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = rasterizer,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [meshVertexLayout],
                        Shaders = [meshVertexShader, forwardFragmentShader],
                    },
                    Outputs = litTarget.OutputFormat,
                    BlendState = premultipliedBlend,
                    DepthStencilState = DepthStencilStateDescription.Disabled,
                },
                ResourceLayouts = [sampleLayout, frameLayout],
            }
        );

        // 1x1 白纹理：没有贴图的材质用它兜底（着色器总是采样）
        whiteTexture = factory.CreateTexture(
            new TextureCreateInfo
            {
                Width = 1,
                Height = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                ArrayLayers = 1,
            }
        );
        whiteTexture.Update(new byte[] { 255, 255, 255, 255 });

        // 1x1 平坦法线纹理：切线空间 (0, 0, 1) 编码成 (128, 128, 255)
        flatNormalTexture = factory.CreateTexture(
            new TextureCreateInfo
            {
                Width = 1,
                Height = 1,
                Format = PixelFormat.R8G8B8A8UNorm,
                Usage = TextureUsage.Sampled,
                MipLevels = 1,
                ArrayLayers = 1,
            }
        );
        flatNormalTexture.Update(new byte[] { 128, 128, 255, 255 });

        whiteTextureSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = sampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(whiteTexture),
                    ResourceBinding.FromTextureSampler(flatNormalTexture),
                    ResourceBinding.FromTextureSampler(whiteTexture, shadowSampler),
                    ResourceBinding.FromTextureSampler(whiteTexture, shadowSampler),
                ],
            }
        );

        gbufFallbackSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = gbufSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(whiteTexture),
                    ResourceBinding.FromTextureSampler(flatNormalTexture),
                ],
            }
        );

        var unpremultiplyRasterizer = new RasterizerStateDescription
        {
            CullMode = FaceCullMode.None,
            FillMode = PolygonFillMode.Solid,
            FrontFace = FrontFace.Clockwise,
            DepthClipEnabled = false,
            ScissorTestEnabled = true,
        };

        var unpremultiplyDescription = new GraphicsDescription
        {
            RasterizerState = unpremultiplyRasterizer,
            PrimitiveTopology = PrimitiveTopology.TriangleList,
            ShaderSet = new()
            {
                VertexLayouts = [fullscreenLayout],
                Shaders = [fullscreenVertexShader, fullscreenFragmentShader],
            },
            Outputs = template.StraightTarget.OutputFormat,
            BlendState = BlendStateDescription.SingleDisabled,
            DepthStencilState = DepthStencilStateDescription.Disabled,
        };

        unpremultiplyPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = unpremultiplyDescription,
                ResourceLayouts = [resolveSampleLayout, resolveLayout],
            }
        );

        // ---- Bloom 管线与参数 ----
        var bloomHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Bloom",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "BloomParams",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = BloomUniformBytes,
                    },
                ],
            }
        );
        bloomFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(BloomFragmentCode),
                EntryPoint = "main",
                ResourceLayout = bloomHintLayout,
            }
        );
        bloomPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = unpremultiplyRasterizer,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [fullscreenLayout],
                        Shaders = [fullscreenVertexShader, bloomFragmentShader],
                    },
                    Outputs = SingleColorOutput,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = DepthStencilStateDescription.Disabled,
                },
                ResourceLayouts = [bloomSampleLayout, bloomParamsLayout],
            }
        );

        IDeviceBuffer MakeBloomBuffer()
        {
            var buffer = factory.CreateBuffer(
                new BufferCreateInfo
                {
                    SizeInBytes = BloomUniformBytes,
                    Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
                }
            );
            return buffer;
        }

        IResourceSet MakeBloomParamSet(IDeviceBuffer buffer) =>
            factory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = bloomParamsLayout,
                    Bindings = [ResourceBinding.FromBuffer(buffer)],
                }
            );

        bloomExtractBuffer = MakeBloomBuffer();
        bloomBlurHBuffer = MakeBloomBuffer();
        bloomBlurVBuffer = MakeBloomBuffer();
        bloomExtractSet = MakeBloomParamSet(bloomExtractBuffer);
        bloomBlurHSet = MakeBloomParamSet(bloomBlurHBuffer);
        bloomBlurVSet = MakeBloomParamSet(bloomBlurVBuffer);

        // ---- SSAO 管线与参数 ----
        var ssaoHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "SsaoParams",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = SsaoUniformBytes,
                    },
                ],
            }
        );
        ssaoFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(SsaoFragmentCode),
                EntryPoint = "main",
                ResourceLayout = ssaoHintLayout,
            }
        );
        ssaoPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = unpremultiplyRasterizer,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [fullscreenLayout],
                        Shaders = [fullscreenVertexShader, ssaoFragmentShader],
                    },
                    Outputs = SingleColorOutput,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = DepthStencilStateDescription.Disabled,
                },
                ResourceLayouts = [bloomSampleLayout, ssaoParamsLayout],
            }
        );
        ssaoParamBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = SsaoUniformBytes,
                Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
            }
        );
        ssaoParamSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = ssaoParamsLayout,
                Bindings = [ResourceBinding.FromBuffer(ssaoParamBuffer)],
            }
        );

        // ---- SSR 管线与参数 ----
        var ssrHintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Depth",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "Color",
                        Kind = ResourceKind.TextureSampler,
                        Stages = ShaderStage.Fragment,
                    },
                    new()
                    {
                        Name = "SsaoParams",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Fragment,
                        SizeInBytes = SsaoUniformBytes,
                    },
                ],
            }
        );
        ssrFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(SsrFragmentCode),
                EntryPoint = "main",
                ResourceLayout = ssrHintLayout,
            }
        );
        ssrPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = unpremultiplyRasterizer,
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [fullscreenLayout],
                        Shaders = [fullscreenVertexShader, ssrFragmentShader],
                    },
                    Outputs = SingleColorOutput,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = DepthStencilStateDescription.Disabled,
                },
                ResourceLayouts = [ssrSampleLayout, ssaoParamsLayout],
            }
        );
        ssrParamBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = SsaoUniformBytes,
                Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
            }
        );
        ssrParamSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = ssaoParamsLayout,
                Bindings = [ResourceBinding.FromBuffer(ssrParamBuffer)],
            }
        );

        // 全屏四边形：顶点固定，只上传一次
        fullscreenQuadBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = FullscreenVertex.SizeInBytes * 6,
                Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
            }
        );

        Span<FullscreenVertex> quad = stackalloc FullscreenVertex[6];
        FillFullscreenQuad(quad);
        fullscreenQuadBuffer.Update(0, MemoryMarshal.AsBytes(quad));
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FullscreenVertex
    {
        public const int SizeInBytes = 16;

        [FieldOffset(0)]
        public Vector2 Position;

        [FieldOffset(8)]
        public Vector2 UV;
    }

    private static void FillFullscreenQuad(Span<FullscreenVertex> quad)
    {
        quad[0] = new() { Position = new(-1f, 1f), UV = new(0f, 0f) };
        quad[1] = new() { Position = new(1f, 1f), UV = new(1f, 0f) };
        quad[2] = new() { Position = new(-1f, -1f), UV = new(0f, 1f) };
        quad[3] = new() { Position = new(1f, 1f), UV = new(1f, 0f) };
        quad[4] = new() { Position = new(1f, -1f), UV = new(1f, 1f) };
        quad[5] = new() { Position = new(-1f, -1f), UV = new(0f, 1f) };
    }

    private void EnsureVertexBuffer(Slot slot, uint required)
    {
        if (slot.VertexBuffer != null && slot.VertexBuffer.SizeInBytes >= required)
            return;

        Release(slot.VertexBuffer);
        slot.VertexBuffer = device.ResourceFactory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = required,
                Usage = BufferUsage.Vertex | BufferUsage.Dynamic,
            }
        );
    }

    private void UpdateFrameUniform(Slot slot, Scope scope, ScopeCamera camera, float viewW, float viewH)
    {
        // 顶点已是相机相对坐标（渲染器在 CPU 侧减去了相机位置），所以矩阵不含相机平移
        Matrix4x4 vp = camera.GetCameraRelativeViewProjection(new Vector2(viewW, viewH), effectiveFar);

        // 布局（float 下标）：
        //   0..15  mat4 ViewProj
        //   16..19 vec4 AmbientInfo  x=环境光强度 y=光源数
        //   20..51 vec4 LightPos[8]   xyz=相机相对位置(点光)/指向光源方向(方向光) w=类型(0 方向 1 点)
        //   52..83 vec4 LightColor[8] rgb=颜色×强度 w=Range(点光)
        Span<float> data = stackalloc float[FrameUniformBytes / 4];
        data.Clear();
        var vpFloats = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateSpan(ref vp, 1));
        vpFloats.CopyTo(data[..16]);

        float ambient = Math.Clamp(scope.AmbientLight, 0f, 1f);
        IReadOnlyList<ScopeResolvedLight> lights = composer.LightsRaw;
        int count = Math.Min(lights.Count, FrameMaxLights);

        if (count == 0)
        {
            // 兼容旧行为：没有显式光源时用 LightDirection 合成一盏方向光，
            // 强度取 1 - 环境光，效果与旧的 Lambert + 环境光一致。
            Vector3 d = scope.LightDirection;
            Vector3d dir = new Vector3d(d.X, d.Y, d.Z).Normalized();
            if (dir.LengthSquared() < 1e-12)
                dir = new Vector3d(0f, -1f, 0f);
            WriteLight(data, 0, dir, isPoint: false, new Vector3(1f, 1f, 1f) * (1f - ambient), 0f);
            count = 1;
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                ScopeResolvedLight light = lights[i];
                WriteLight(
                    data,
                    i,
                    light.PositionOrDirection,
                    light.IsPoint,
                    light.Color,
                    light.Range
                );
            }
        }

        data[16] = ambient;
        data[17] = count;
        data[18] = 0f;
        data[19] = 0f;

        // 阴影：矩阵 84..99，参数 100..103（x=启用, y=深度偏移, z=光源下标, w=贴图 texel 大小）
        if (composer.HasShadowMap)
        {
            Matrix4x4 sm = composer.ShadowMatrix;
            var smFloats = MemoryMarshal.Cast<Matrix4x4, float>(
                MemoryMarshal.CreateSpan(ref sm, 1)
            );
            smFloats.CopyTo(data[84..100]);
            data[100] = 1f;
            data[101] = composer.ShadowBias;
            data[102] = composer.ShadowLightIndex;
            data[103] = 1f / ShadowMapSize;
        }

        // 深度附件用的远裁剪面（线性深度归一化除数）；DepthInfo.y = 阴影法线偏移（世界单位）
        float farClip = MathF.Max(effectiveFar, 1e-3f);
        data[104] = farClip;
        data[105] = ShadowNormalBias;
        data[106] = 0f;
        data[107] = 0f;

        // 延迟光照用：InvViewProj（108..123）、ProjInfo(M33,M43,far,0)（124..127）、
        // ScreenInfo(w,h,1/w,1/h)（128..131）
        Matrix4x4.Invert(vp, out Matrix4x4 invVp);
        var invFloats = MemoryMarshal.Cast<Matrix4x4, float>(
            MemoryMarshal.CreateSpan(ref invVp, 1)
        );
        invFloats.CopyTo(data[108..124]);
        Matrix4x4d proj = camera.GetProjectionD(new Vector2(viewW, viewH), effectiveFar);
        data[124] = (float)proj.M33;
        data[125] = (float)proj.M43;
        data[126] = farClip;
        data[127] = 0f;
        data[128] = viewW;
        data[129] = viewH;
        data[130] = 1f / MathF.Max(viewW, 1f);
        data[131] = 1f / MathF.Max(viewH, 1f);

        // 渲染视距：RenderInfo x=视距 y=淡出距离；CameraFwd = 相机朝向（ScopeCamera.Forward 已归一化）。
        // 所有着色器（G-Buffer / 延迟光照 / 阴影 / 透明 forward）共用这一个 Frame UBO 与 frameLayout，
        // 末尾追加字段时必须同步它们的 std140 布局（总大小 FrameUniformBytes = 560）。
        Debug.Assert(data.Length == FrameUniformBytes / sizeof(float));
        data[FrameRenderInfoOffset] = currentRenderDistance;
        data[FrameRenderInfoOffset + 1] = currentRenderDistanceFade;
        data[FrameRenderInfoOffset + 2] = 0f;
        data[FrameRenderInfoOffset + 3] = 0f;
        Vector3d fwd = camera.Forward;
        data[FrameCameraFwdOffset] = (float)fwd.X;
        data[FrameCameraFwdOffset + 1] = (float)fwd.Y;
        data[FrameCameraFwdOffset + 2] = (float)fwd.Z;
        data[FrameCameraFwdOffset + 3] = 0f;

        slot.FrameBuffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    #endregion

    #region Bloom

    /// <summary>确保 Bloom 的 1/4 分辨率目标（A/B 乒乓）与采样集就绪。</summary>
    private void EnsureBloomTargets(uint srcW, uint srcH)
    {
        uint w = Math.Max(1u, srcW / 4u);
        uint h = Math.Max(1u, srcH / 4u);
        if (bloomTargetA != null && bloomW == w && bloomH == h)
            return;

        Release(bloomSampleA);
        Release(bloomSampleB);
        Release(bloomTargetA);
        Release(bloomTargetB);
        bloomSampleA = null;
        bloomSampleB = null;
        bloomTargetA = null;
        bloomTargetB = null;

        bloomW = w;
        bloomH = h;

        var factory = device.ResourceFactory;
        bloomTargetA = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        bloomTargetB = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        bloomSampleA = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(bloomTargetA.ColorTextures[0]),
                ],
            }
        );
        bloomSampleB = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(bloomTargetB.ColorTextures[0]),
                ],
            }
        );
    }

    /// <summary>还原 pass 的 (场景, Bloom) 采样集（Bloom 关闭/目标重建时跟着换）。</summary>
    private IResourceSet GetResolveSceneSet(bool bloomOn, bool ssaoOn, bool ssrOn, bool flareOn)
    {
        ITexture bloomTex = bloomOn ? bloomTargetA.ColorTextures[0] : whiteTexture;
        ITexture aoTex = ssaoOn ? aoTargetA.ColorTextures[0] : whiteTexture;
        ITexture ssrTex = ssrOn ? ssrTarget.ColorTextures[0] : whiteTexture;
        ITexture flareTex = flareOn ? flareTarget.ColorTextures[0] : whiteTexture;
        ITexture depthTex = gbufTarget.ColorTextures[2];
        if (
            resolveSceneSet != null
            && ReferenceEquals(resolveSceneBloomTex, bloomTex)
            && ReferenceEquals(resolveSceneAoTex, aoTex)
            && ReferenceEquals(resolveSceneSsrTex, ssrTex)
            && ReferenceEquals(resolveSceneFlareTex, flareTex)
            && ReferenceEquals(resolveSceneDepthTex, depthTex)
        )
            return resolveSceneSet;

        Release(resolveSceneSet);
        resolveSceneSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = resolveSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(litTarget.ColorTextures[0]),
                    ResourceBinding.FromTextureSampler(bloomTex),
                    ResourceBinding.FromTextureSampler(aoTex),
                    ResourceBinding.FromTextureSampler(ssrTex),
                    ResourceBinding.FromTextureSampler(flareTex),
                    ResourceBinding.FromTextureSampler(depthTex, shadowSampler),
                ],
            }
        );
        resolveSceneBloomTex = bloomTex;
        resolveSceneAoTex = aoTex;
        resolveSceneSsrTex = ssrTex;
        resolveSceneFlareTex = flareTex;
        resolveSceneDepthTex = depthTex;
        return resolveSceneSet;
    }

    /// <summary>把 Bloom 参数写进对应 pass 的 UBO（mode 0=提取，1=横模糊，2=纵模糊）。</summary>
    private static void UpdateBloomUniform(
        IDeviceBuffer buffer,
        float mode,
        float threshold,
        float texelX,
        float texelY
    )
    {
        Span<float> data = stackalloc float[BloomUniformBytes / 4];
        data[0] = mode;
        data[1] = threshold;
        data[2] = texelX;
        data[3] = texelY;
        buffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    private void DrawFullscreenBlit(
        IRenderTarget target,
        uint w,
        uint h,
        IResourceSet textureSet,
        IResourceSet paramSet
    )
    {
        commandList.SetRenderTarget(target);
        commandList.SetPipeline(bloomPipeline);
        commandList.SetViewport(0f, 0f, w, h);
        commandList.SetGraphicsResourceSet(0, textureSet);
        commandList.SetGraphicsResourceSet(1, paramSet);
        commandList.SetVertexBuffer(0, fullscreenQuadBuffer);
        commandList.Draw(6, 1, 0, 0);
    }

    /// <summary>录制 Bloom 的三个全屏 pass：提取高亮 → 横模糊 → 纵模糊（最终结果在 bloomTargetA）。</summary>
    private void RecordBloomPasses(uint sceneW, uint sceneH)
    {
        EnsureBloomTargets(sceneW, sceneH);

        UpdateBloomUniform(bloomExtractBuffer, 0f, BloomThreshold, 1f / sceneW, 1f / sceneH);
        DrawFullscreenBlit(bloomTargetA, bloomW, bloomH, sceneBloomSampleSet, bloomExtractSet);

        UpdateBloomUniform(bloomBlurHBuffer, 1f, 0f, 1f / bloomW, 0f);
        DrawFullscreenBlit(bloomTargetB, bloomW, bloomH, bloomSampleA, bloomBlurHSet);

        UpdateBloomUniform(bloomBlurVBuffer, 2f, 0f, 0f, 1f / bloomH);
        DrawFullscreenBlit(bloomTargetA, bloomW, bloomH, bloomSampleB, bloomBlurVSet);
    }

    #endregion

    #region 光晕（Lens Flare）

    /// <summary>确保光晕的高亮源目标（1/4 场景分辨率）就绪。</summary>
    private void EnsureFlareTarget(uint srcW, uint srcH)
    {
        uint w = Math.Max(1u, srcW / 4u);
        uint h = Math.Max(1u, srcH / 4u);
        if (flareTarget != null && flareW == w && flareH == h)
            return;

        Release(flareTarget);
        flareTarget = null;
        flareW = w;
        flareH = h;
        flareTarget = device.ResourceFactory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
    }

    /// <summary>录制光晕源：1/4 分辨率提取超阈值高亮（复用 Bloom 的提取管线与参数缓冲）。</summary>
    private void RecordFlarePass(uint sceneW, uint sceneH)
    {
        EnsureFlareTarget(sceneW, sceneH);
        // mode 3 = 按亮度提取（饱和色面不会被当成光源 → 不会叠出整面虚影）
        UpdateBloomUniform(bloomExtractBuffer, 3f, FlareThreshold, 1f / sceneW, 1f / sceneH);
        DrawFullscreenBlit(flareTarget, flareW, flareH, sceneBloomSampleSet, bloomExtractSet);
    }

    #endregion

    #region SSR

    /// <summary>确保 SSR 的半分辨率反射目标就绪。</summary>
    private void EnsureSsrTarget(uint srcW, uint srcH)
    {
        uint w = Math.Max(1u, srcW / 2u);
        uint h = Math.Max(1u, srcH / 2u);
        if (ssrTarget != null && ssrW == w && ssrH == h)
            return;

        Release(flareTarget);
        flareTarget = null;
        flareW = 0;
        flareH = 0;

        Release(ssrTarget);
        Release(ssrTargetB);
        Release(ssrBlurA);
        Release(ssrBlurB);
        ssrTarget = null;
        ssrTargetB = null;
        ssrBlurA = null;
        ssrBlurB = null;
        ssrW = w;
        ssrH = h;
        var factory = device.ResourceFactory;
        ssrTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        ssrTargetB = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        ssrBlurA = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings = [ResourceBinding.FromTextureSampler(ssrTarget.ColorTextures[0])],
            }
        );
        ssrBlurB = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings = [ResourceBinding.FromTextureSampler(ssrTargetB.ColorTextures[0])],
            }
        );
    }

    /// <summary>SSR 采样集：场景线性深度附件（最近邻）+ 场景颜色（线性采样）。</summary>
    private IResourceSet GetSsrSampleSet()
    {
        ITexture depthTex = gbufTarget.ColorTextures[2];
        if (ssrSampleSet != null && ReferenceEquals(ssrSampleDepthTex, depthTex))
            return ssrSampleSet;

        Release(ssrSampleSet);
        ssrSampleSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = ssrSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(depthTex, shadowSampler),
                    ResourceBinding.FromTextureSampler(litTarget.ColorTextures[0]),
                ],
            }
        );
        ssrSampleDepthTex = depthTex;
        return ssrSampleSet;
    }

    /// <summary>录制 SSR：半分辨率屏幕空间反射（复用 SSAO 的参数布局）。</summary>
    private void RecordSsrPasses(ScopeCamera camera, Vector2 renderSize, uint sceneW, uint sceneH)
    {
        EnsureSsrTarget(sceneW, sceneH);

        Matrix4x4 vp = camera.GetCameraRelativeViewProjection(renderSize, effectiveFar);
        Matrix4x4.Invert(vp, out Matrix4x4 invVp);

        Span<float> data = stackalloc float[SsaoUniformBytes / 4];
        data.Clear();
        var vpFloats = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateSpan(ref vp, 1));
        vpFloats.CopyTo(data[..16]);
        var invFloats = MemoryMarshal.Cast<Matrix4x4, float>(
            MemoryMarshal.CreateSpan(ref invVp, 1)
        );
        invFloats.CopyTo(data[16..32]);
        // x = 最大追踪距离，y = 厚度阈值，z = 强度
        data[32] = SsrMaxDistance;
        data[33] = SsrThickness;
        data[34] = SsrIntensity;
        data[35] = 0f;
        data[36] = sceneW;
        data[37] = sceneH;
        data[38] = 1f / sceneW;
        data[39] = 1f / sceneH;
        Matrix4x4d proj = camera.GetProjectionD(renderSize, effectiveFar);
        data[40] = (float)proj.M33;
        data[41] = (float)proj.M43;
        data[42] = MathF.Max(effectiveFar, 1e-3f);
        data[43] = 0f;
        Vector3d camFwd = camera.Forward;
        data[44] = (float)camFwd.X;
        data[45] = (float)camFwd.Y;
        data[46] = (float)camFwd.Z;
        data[47] = 0f;
        ssrParamBuffer.Update(0, MemoryMarshal.AsBytes(data));

        commandList.SetRenderTarget(ssrTarget);
        commandList.SetPipeline(ssrPipeline);
        commandList.SetViewport(0f, 0f, ssrW, ssrH);
        commandList.SetGraphicsResourceSet(0, GetSsrSampleSet());
        commandList.SetGraphicsResourceSet(1, ssrParamSet);
        commandList.SetVertexBuffer(0, fullscreenQuadBuffer);
        commandList.Draw(6, 1, 0, 0);

        // 可分离模糊：消除离散步进造成的条纹/锯齿（同时近似粗糙度模糊）
        UpdateBloomUniform(bloomBlurHBuffer, 1f, 0f, 1f / ssrW, 0f);
        DrawFullscreenBlit(ssrTargetB, ssrW, ssrH, ssrBlurA, bloomBlurHSet);
        UpdateBloomUniform(bloomBlurVBuffer, 2f, 0f, 0f, 1f / ssrH);
        DrawFullscreenBlit(ssrTarget, ssrW, ssrH, ssrBlurB, bloomBlurVSet);
    }

    #endregion

    #region SSAO

    /// <summary>确保 SSAO 的半分辨率 AO 目标与采样集就绪。</summary>
    private void EnsureSsaoTargets(uint srcW, uint srcH)
    {
        uint w = Math.Max(1u, srcW / 2u);
        uint h = Math.Max(1u, srcH / 2u);
        if (aoTargetA != null && aoW == w && aoH == h)
            return;

        Release(aoSampleA);
        Release(aoSampleB);
        Release(aoTargetA);
        Release(aoTargetB);
        aoSampleA = null;
        aoSampleB = null;
        aoTargetA = null;
        aoTargetB = null;

        aoW = w;
        aoH = h;

        var factory = device.ResourceFactory;
        aoTargetA = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        aoTargetB = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = w,
                Height = h,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
            }
        );
        aoSampleA = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings = [ResourceBinding.FromTextureSampler(aoTargetA.ColorTextures[0])],
            }
        );
        aoSampleB = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings = [ResourceBinding.FromTextureSampler(aoTargetB.ColorTextures[0])],
            }
        );
    }

    /// <summary>SSAO 采样集：场景的线性深度附件（最近邻采样，打包字节不能插值）。</summary>
    private IResourceSet GetSsaoDepthSet()
    {
        ITexture depthTex = gbufTarget.ColorTextures[2];
        if (ssaoDepthSet != null && ReferenceEquals(ssaoDepthTex, depthTex))
            return ssaoDepthSet;

        Release(ssaoDepthSet);
        ssaoDepthSet = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = bloomSampleLayout,
                Bindings =
                [
                    ResourceBinding.FromTextureSampler(depthTex, shadowSampler),
                ],
            }
        );
        ssaoDepthTex = depthTex;
        return ssaoDepthSet;
    }

    /// <summary>录制 SSAO：算 AO（半分辨率）→ 横模糊 → 纵模糊，最终 AO 在 aoTargetA。</summary>
    private void RecordSsaoPasses(ScopeCamera camera, Vector2 renderSize, uint sceneW, uint sceneH)
    {
        EnsureSsaoTargets(sceneW, sceneH);

        // VP（相机相对）与逆矩阵：用于重建位置 / 把采样点投回屏幕
        Matrix4x4 vp = camera.GetCameraRelativeViewProjection(renderSize, effectiveFar);
        Matrix4x4.Invert(vp, out Matrix4x4 invVp);

        Span<float> data = stackalloc float[SsaoUniformBytes / 4];
        data.Clear();
        var vpFloats = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateSpan(ref vp, 1));
        vpFloats.CopyTo(data[..16]);
        var invFloats = MemoryMarshal.Cast<Matrix4x4, float>(
            MemoryMarshal.CreateSpan(ref invVp, 1)
        );
        invFloats.CopyTo(data[16..32]);
        data[32] = SsaoRadius;
        data[33] = SsaoBias;
        data[34] = SsaoStrength;
        data[35] = SsaoPower;
        data[36] = sceneW;
        data[37] = sceneH;
        data[38] = 1f / sceneW;
        data[39] = 1f / sceneH;
        // 从线性 z 反推 NDC z：ndcZ = M33 + M43 / z —— 必须用「投影矩阵」的值，
        // 不能用 VP 的（相机旋转时 VP 的 M33/M43 混进了旋转，重建位置就全错）
        Matrix4x4d proj = camera.GetProjectionD(renderSize, effectiveFar);
        data[40] = (float)proj.M33;
        data[41] = (float)proj.M43;
        data[42] = MathF.Max(effectiveFar, 1e-3f);
        data[43] = 0f;
        Vector3d camFwd = camera.Forward;
        data[44] = (float)camFwd.X;
        data[45] = (float)camFwd.Y;
        data[46] = (float)camFwd.Z;
        data[47] = 0f;
        ssaoParamBuffer.Update(0, MemoryMarshal.AsBytes(data));

        // 1) 算 AO（半分辨率）→ aoTargetA
        commandList.SetRenderTarget(aoTargetA);
        commandList.SetPipeline(ssaoPipeline);
        commandList.SetViewport(0f, 0f, aoW, aoH);
        commandList.SetGraphicsResourceSet(0, GetSsaoDepthSet());
        commandList.SetGraphicsResourceSet(1, ssaoParamSet);
        commandList.SetVertexBuffer(0, fullscreenQuadBuffer);
        commandList.Draw(6, 1, 0, 0);

        // 2) 横模糊 → aoTargetB（复用 Bloom 的模糊管线与参数集）
        UpdateBloomUniform(bloomBlurHBuffer, 1f, 0f, 1f / aoW, 0f);
        DrawFullscreenBlit(aoTargetB, aoW, aoH, aoSampleA, bloomBlurHSet);

        // 3) 纵模糊 → aoTargetA
        UpdateBloomUniform(bloomBlurVBuffer, 2f, 0f, 0f, 1f / aoH);
        DrawFullscreenBlit(aoTargetA, aoW, aoH, aoSampleB, bloomBlurVSet);
    }

    #endregion

    #region 阴影贴图

    /// <summary>首次需要阴影时创建：阴影目标（RGBA8 打包深度）、管线、UBO、资源集。</summary>
    private void EnsureShadowResources()
    {
        if (shadowPipeline != null)
            return;

        var factory = device.ResourceFactory;

        // 阴影 pass 需要硬件深度测试来决定「谁离光更近」——否则后画的远物体会盖掉
        // 先画的近物体深度（阴影就丢了）。真正给主 pass 用的深度仍打包在颜色里。
        PixelFormat shadowDepthFormat = device.Capabilities.IsTextureFormatSupported(
            PixelFormat.D24UNormS8UInt,
            TextureUsage.DepthStencilTarget
        )
            ? PixelFormat.D24UNormS8UInt
            : PixelFormat.D32FloatS8UInt;
        shadowTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = ShadowMapSize,
                Height = ShadowMapSize,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
                DepthFormat = shadowDepthFormat,
            }
        );
        shadowFrameBuffer = factory.CreateBuffer(
            new BufferCreateInfo
            {
                SizeInBytes = FrameUniformBytes,
                Usage = BufferUsage.Uniform | BufferUsage.Dynamic,
            }
        );
        shadowFrameSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo
            {
                Layout = frameLayout,
                Bindings = [ResourceBinding.FromBuffer(shadowFrameBuffer)],
            }
        );

        var hintLayout = factory.CreateResourceLayout(
            new ResourceLayoutCreateInfo
            {
                Elements =
                [
                    new()
                    {
                        Name = "Frame",
                        Kind = ResourceKind.UniformBuffer,
                        Stages = ShaderStage.Vertex,
                        SizeInBytes = FrameUniformBytes,
                    },
                ],
            }
        );
        shadowVertexShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Vertex,
                Bytes = Encoding.UTF8.GetBytes(ShadowVertexCode),
                EntryPoint = "main",
                ResourceLayout = hintLayout,
            }
        );
        shadowFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(ShadowFragmentCode),
                EntryPoint = "main",
            }
        );

        shadowPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = new GraphicsDescription
                {
                    RasterizerState = new RasterizerStateDescription
                    {
                        CullMode = FaceCullMode.Back,
                        FillMode = PolygonFillMode.Solid,
                        FrontFace = FrontFace.CounterClockwise,
                        DepthClipEnabled = false,
                        ScissorTestEnabled = true,
                    },
                    PrimitiveTopology = PrimitiveTopology.TriangleList,
                    ShaderSet = new()
                    {
                        VertexLayouts = [meshVertexLayout],
                        Shaders = [shadowVertexShader, shadowFragmentShader],
                    },
                    Outputs = shadowTarget.OutputFormat,
                    BlendState = BlendStateDescription.SingleDisabled,
                    DepthStencilState = new DepthStencilStateDescription
                    {
                        DepthTestEnabled = true,
                        DepthWriteEnabled = true,
                        DepthComparison = CompareFunction.LessOrEqual,
                    },
                },
                ResourceLayouts = [frameLayout],
            }
        );
    }

    /// <summary>把阴影矩阵写进阴影 pass 的帧 UBO（ViewProj 槽位 = 相机相对 → 阴影裁剪）。</summary>
    private void UpdateShadowFrameUniform()
    {
        Span<float> data = stackalloc float[FrameUniformBytes / 4];
        data.Clear();
        Matrix4x4 sm = composer.ShadowMatrix;
        var smFloats = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateSpan(ref sm, 1));
        smFloats.CopyTo(data[..16]);
        shadowFrameBuffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    /// <summary>录制阴影 pass：清成白色（解码深度 = 1 = 最远），画不透明批次的顶点。</summary>
    private void RecordShadowPass(Slot slot)
    {
        UpdateShadowFrameUniform();

        commandList.SetRenderTarget(shadowTarget);
        commandList.ClearColorTarget(0, new RgbaFloat(1f, 1f, 1f, 1f));
        commandList.ClearDepthTarget(1f);
        commandList.SetPipeline(shadowPipeline);
        commandList.SetViewport(0f, 0f, ShadowMapSize, ShadowMapSize);
        commandList.SetGraphicsResourceSet(0, shadowFrameSet);
        commandList.SetVertexBuffer(0, slot.VertexBuffer);

        var batches = composer.OpaqueBatchesRaw;
        for (int i = 0; i < batches.Count; i++)
        {
            var b = batches[i];
            int count = b.Count - b.Count % 3;
            if (count <= 0)
                continue;
            commandList.Draw((uint)count, 1, (uint)b.Start, 0);
        }
        // 视距淡出带里的不透明材质也在透明列表里：它们同样要投影
        var transparentBatches = composer.TransparentBatchesRaw;
        for (int i = 0; i < transparentBatches.Count; i++)
        {
            var b = transparentBatches[i];
            if (!b.ShadowCaster)
                continue;
            int count = b.Count - b.Count % 3;
            if (count <= 0)
                continue;
            commandList.Draw((uint)count, 1, (uint)b.Start, 0);
        }
    }

    /// <summary>把一盏光源写进帧 UBO 的对应槽位。</summary>
    private static void WriteLight(
        Span<float> data,
        int index,
        Vector3d dirOrPos,
        bool isPoint,
        Vector3 color,
        float range
    )
    {
        int posBase = 20 + index * 4;
        data[posBase + 0] = (float)dirOrPos.X;
        data[posBase + 1] = (float)dirOrPos.Y;
        data[posBase + 2] = (float)dirOrPos.Z;
        data[posBase + 3] = isPoint ? 1f : 0f;

        int colBase = 52 + index * 4;
        data[colBase + 0] = color.X;
        data[colBase + 1] = color.Y;
        data[colBase + 2] = color.Z;
        data[colBase + 3] = isPoint ? range : 0f;
    }


    private void ReleaseSlots()
    {
        // sceneFence 与某个 slot.Fence 是同一个对象：清掉引用，由下面统一 Wait + Dispose
        sceneFence = null;

        foreach (var slot in slots)
        {
            if (slot == null)
                continue;

            if (slot.Fence != null)
            {
                try
                {
                    slot.Fence.Wait();
                    slot.Fence.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warning($"[DepthScope] fence release failed: {ex.Message}");
                }
                slot.Fence = null;
            }

            Release(slot.FrameSet);
            Release(slot.FrameBuffer);
            Release(slot.ResolveSet);
            Release(slot.ResolveBuffer);
            Release(slot.StraightSampleSet);
            Release(slot.StraightTarget);
            Release(slot.VertexBuffer);
        }

        // 先释放所有引用这些目标的资源集，再释放目标本身（否则驱动里会出现
        // 「资源集还引用着已销毁纹理」→ 改分辨率时 SIGSEGV）
        Release(sceneBloomSampleSet);
        Release(resolveSceneSet);
        Release(lightingSet);
        Release(ssaoDepthSet);
        Release(ssrSampleSet);
        foreach (var set in gbufTextureSets.Values)
            Release(set);
        gbufTextureSets.Clear();
        foreach (var set in textureSets.Values)
            Release(set);
        textureSets.Clear();
        sceneBloomSampleSet = null;
        resolveSceneSet = null;
        resolveSceneBloomTex = null;
        resolveSceneDepthTex = null;
        lightingSet = null;
        lightingShadowTex = null;
        lightingAlbedoTex = null;
        lightingNormalTex = null;
        lightingDepthTex = null;
        ssaoDepthSet = null;
        ssaoDepthTex = null;
        ssrSampleSet = null;
        ssrSampleDepthTex = null;
        // Release(gbufTarget);
        // Release(litTarget);
        gbufTarget = null;
        litTarget = null;
        sceneWidth = 0;
        sceneHeight = 0;

        slots = [];
        writeIndex = 0;
        pendingIndex = -1;
        presentedIndex = -1;
    }

    /// <summary>释放 GPU 资源（延迟到设备空闲，避免还在被在途命令引用）。</summary>
    private void Release(IDisposable resource)
    {
        if (resource is null)
            return;

        try
        {
            device.DisposeWhenIdle(resource);
        }
        catch (Exception ex)
        {
            Log.Warning(
                $"[DepthScope] deferred dispose failed, falling back to immediate: {ex.Message}"
            );
            resource.Dispose();
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (FrameworkSync.Gate)
            DisposeCore();
    }

    private void DisposeCore()
    {
        foreach (var set in textureSets.Values)
            Release(set);
        textureSets.Clear();
        Release(ssrTarget);
        Release(ssrTargetB);
        Release(ssrBlurA);
        Release(ssrBlurB);
        Release(ssrSampleSet);
        Release(ssrParamSet);
        Release(ssrParamBuffer);
        Release(ssrPipeline);
        Release(ssrFragmentShader);
        ssrTarget = null;
        ssrTargetB = null;
        ssrBlurA = null;
        ssrBlurB = null;
        ssrSampleSet = null;
        ssrSampleDepthTex = null;
        ssrParamSet = null;
        ssrParamBuffer = null;
        ssrPipeline = null;
        ssrFragmentShader = null;
        ssrW = 0;
        ssrH = 0;

        Release(aoSampleA);
        Release(aoSampleB);
        Release(aoTargetA);
        Release(aoTargetB);
        Release(ssaoDepthSet);
        Release(ssaoParamSet);
        Release(ssaoParamBuffer);
        Release(ssaoPipeline);
        Release(ssaoFragmentShader);
        aoSampleA = null;
        aoSampleB = null;
        aoTargetA = null;
        aoTargetB = null;
        ssaoDepthSet = null;
        ssaoDepthTex = null;
        ssaoParamSet = null;
        ssaoParamBuffer = null;
        ssaoPipeline = null;
        ssaoFragmentShader = null;
        aoW = 0;
        aoH = 0;

        Release(bloomSampleA);
        Release(bloomSampleB);
        Release(bloomTargetA);
        Release(bloomTargetB);
        Release(bloomExtractSet);
        Release(bloomBlurHSet);
        Release(bloomBlurVSet);
        Release(bloomExtractBuffer);
        Release(bloomBlurHBuffer);
        Release(bloomBlurVBuffer);
        Release(bloomPipeline);
        Release(bloomFragmentShader);
        bloomSampleA = null;
        bloomSampleB = null;
        bloomTargetA = null;
        bloomTargetB = null;
        bloomExtractSet = null;
        bloomBlurHSet = null;
        bloomBlurVSet = null;
        bloomExtractBuffer = null;
        bloomBlurHBuffer = null;
        bloomBlurVBuffer = null;
        bloomPipeline = null;
        bloomFragmentShader = null;
        bloomW = 0;
        bloomH = 0;

        Release(shadowFrameSet);
        Release(shadowFrameBuffer);
        Release(shadowTarget);
        Release(shadowPipeline);
        Release(shadowVertexShader);
        Release(shadowFragmentShader);
        shadowFrameSet = null;
        shadowFrameBuffer = null;
        shadowTarget = null;
        shadowPipeline = null;
        shadowVertexShader = null;
        shadowFragmentShader = null;

        Release(whiteTextureSet);
        Release(whiteTexture);
        Release(flatNormalTexture);
        whiteTextureSet = null;
        whiteTexture = null;
        flatNormalTexture = null;
        Release(meshShaderHintLayout);
        meshShaderHintLayout = null;

        ReleaseSlots();
        Release(fullscreenQuadBuffer);
        Release(commandList);
        Release(unpremultiplyPipeline);
        Release(transparentPipeline);
        Release(lightingPipeline);
        Release(gbufferPipeline);
        Release(fullscreenFragmentShader);
        Release(fullscreenVertexShader);
        Release(forwardFragmentShader);
        Release(gbufferFragmentShader);
        Release(deferredLightFragmentShader);
        Release(meshVertexShader);
        Release(sampleLayout);
        Release(gbufSampleLayout);
        Release(lightSampleLayout);
        Release(resolveSampleLayout);
        Release(shadowSampler);
        Release(bloomParamsLayout);
        Release(bloomSampleLayout);
        Release(ssaoParamsLayout);
        Release(ssrSampleLayout);
        Release(resolveLayout);
        Release(resolveShaderHintLayout);
        Release(frameLayout);

        fullscreenQuadBuffer = null;
        commandList = null;
        unpremultiplyPipeline = null;
        transparentPipeline = null;
        lightingPipeline = null;
        gbufferPipeline = null;
        fullscreenFragmentShader = null;
        fullscreenVertexShader = null;
        forwardFragmentShader = null;
        gbufferFragmentShader = null;
        deferredLightFragmentShader = null;
        meshVertexShader = null;
    }

    #endregion

    #region 着色器

    private const string GbufferFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec3 fsin_Normal;
layout(location = 2) in vec2 fsin_UV;
layout(location = 3) in vec3 fsin_Pos;
layout(location = 4) in vec3 fsin_Material;

layout(location = 0) out vec4 fsout_Albedo;   // rgb = 反照率, a = 金属度
layout(location = 1) out vec4 fsout_Normal;   // rgb = 世界法线(0..1 编码), a = 粗糙度(0 = Unlit)
layout(location = 2) out vec4 fsout_Depth;    // rgb = 打包线性深度, a = 反射率

layout(set = 0, binding = 0) uniform sampler2D _texture;
layout(set = 0, binding = 1) uniform sampler2D _normalTexture;

layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 AmbientInfo;
    vec4 LightPos[8];
    vec4 LightColor[8];
    mat4 ShadowMatrix;
    vec4 ShadowParams;
    vec4 DepthInfo;
    mat4 InvViewProj;
    vec4 ProjInfo;
    vec4 ScreenInfo;
    vec4 RenderInfo;
    vec4 CameraFwd;  // xyz = 相机朝向：视线深度 = dot(相机相对位置, 朝向)
};

vec3 PackDepth01(float d)
{
    float v = floor(clamp(d, 0.0, 1.0) * 16777215.0 + 0.5);
    float r = floor(v / 65536.0);
    v -= r * 65536.0;
    float g = floor(v / 256.0);
    float b = v - g * 256.0;
    return vec3(r / 255.0, g / 255.0, b / 255.0);
}

void main()
{
    vec4 tex = texture(_texture, fsin_UV);
    vec3 base = fsin_Color.rgb * tex.rgb;
    float nLen = length(fsin_Normal);

    // Unlit（法线长度为 0）：粗糙度通道写 0 当哨兵
    if (nLen <= 1e-4)
    {
        fsout_Albedo = vec4(base, 0.0);
        fsout_Normal = vec4(0.5, 0.5, 1.0, 0.0);
        fsout_Depth = vec4(PackDepth01(dot(fsin_Pos, CameraFwd.xyz) / max(DepthInfo.x, 1e-3)), 0.0);
        return;
    }

    vec3 N = fsin_Normal / nLen;
    float metallic = clamp(fsin_Material.x, 0.0, 1.0);
    float roughness = clamp(fsin_Material.y, 0.04, 1.0);
    float normalStrength = fsin_Material.z;

    // 法线贴图：切线基用屏幕导数算（不需要顶点切线）
    vec3 nm = texture(_normalTexture, fsin_UV).xyz * 2.0 - 1.0;
    nm.xy *= normalStrength;
    vec3 dp1 = dFdx(fsin_Pos);
    vec3 dp2 = dFdy(fsin_Pos);
    vec2 duv1 = dFdx(fsin_UV);
    vec2 duv2 = dFdy(fsin_UV);
    vec3 dp2perp = cross(dp2, N);
    vec3 dp1perp = cross(N, dp1);
    vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float tb = max(dot(T, T), dot(B, B));
    if (tb > 1e-12)
    {
        float invmax = inversesqrt(tb);
        mat3 TBN = mat3(T * invmax, B * invmax, N);
        N = normalize(TBN * vec3(nm.xy, max(nm.z, 0.0)));
    }

    fsout_Albedo = vec4(base, metallic);
    fsout_Normal = vec4(N * 0.5 + 0.5, roughness);
    float reflectivity = clamp((1.0 - roughness) * mix(0.45, 1.0, metallic), 0.0, 1.0);
    // 存「沿相机朝向的视线深度」（不是世界 z）：延迟光照 / SSAO / SSR 的重建公式
    // 都假设线性深度是视图空间 z；相机一转世界 z 就不等于视线深度了
    fsout_Depth = vec4(PackDepth01(dot(fsin_Pos, CameraFwd.xyz) / max(DepthInfo.x, 1e-3)), reflectivity);
}";

    private const string DeferredLightFragmentCode =
        @"
#version 450
layout(location = 0) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _albedo;
layout(set = 0, binding = 1) uniform sampler2D _normal;
layout(set = 0, binding = 2) uniform sampler2D _depth;
layout(set = 0, binding = 3) uniform sampler2D _shadowMap;

layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 AmbientInfo;
    vec4 LightPos[8];
    vec4 LightColor[8];
    mat4 ShadowMatrix;
    vec4 ShadowParams;
    vec4 DepthInfo;
    mat4 InvViewProj;
    vec4 ProjInfo;   // x = M33, y = M43, z = 远平面
    vec4 ScreenInfo;
    vec4 RenderInfo; // x = 渲染视距, y = 淡出距离
    vec4 CameraFwd;  // xyz = 相机朝向（相机相对空间的视线深度 = dot(pos, xyz)）
};

float DecodeDepth(vec3 c)
{
    vec3 b = floor(c * 255.0 + 0.5);
    return (b.r * 65536.0 + b.g * 256.0 + b.b) / 16777215.0;
}

float SampleShadow(vec3 shadowPos)
{
    vec2 uv = vec2(shadowPos.x * 0.5 + 0.5, 0.5 - shadowPos.y * 0.5);
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        return 1.0;
    float cur = shadowPos.z - ShadowParams.y;
    float texel = ShadowParams.w;
    float sum = 0.0;
    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            float stored = DecodeDepth(
                texture(_shadowMap, uv + vec2(float(dx), float(dy)) * texel).rgb
            );
            sum += cur <= stored ? 1.0 : 0.0;
        }
    }
    return sum / 9.0;
}

const float PI = 3.14159265359;

void main()
{
    float d = DecodeDepth(texture(_depth, fsin_UV).rgb);
    if (d >= 0.9995)
    {
        // 背景：透明黑
        fsout_Color = vec4(0.0, 0.0, 0.0, 0.0);
        return;
    }

    float z = d * ProjInfo.z;
    float ndcZ = ProjInfo.x + ProjInfo.y / max(z, 1e-4);
    vec4 clip = vec4(fsin_UV.x * 2.0 - 1.0, 1.0 - fsin_UV.y * 2.0, ndcZ, 1.0);
    vec4 pp = InvViewProj * clip;
    vec3 pos = pp.xyz / max(pp.w, 1e-6);

    vec4 alb = texture(_albedo, fsin_UV);
    vec3 base = alb.rgb;
    float metallic = clamp(alb.a, 0.0, 1.0);

    vec4 nr = texture(_normal, fsin_UV);
    float roughness = nr.a;
    if (roughness < 0.02)
    {
        // Unlit（粗糙度哨兵 0）：原色输出
        fsout_Color = vec4(clamp(base, 0.0, 1.0), 1.0);
        return;
    }
    roughness = clamp(roughness, 0.04, 1.0);
    vec3 N = normalize(nr.rgb * 2.0 - 1.0);

    vec3 V = normalize(-pos);
    float ndv = max(dot(N, V), 1e-4);
    vec3 F0 = mix(vec3(0.04), base, metallic);
    float alpha = roughness * roughness;
    float a2 = alpha * alpha;
    float k = (roughness + 1.0);
    k = k * k / 8.0;

    vec3 color = AmbientInfo.x * base * (1.0 - 0.5 * metallic);

    int count = int(AmbientInfo.y + 0.5);
    for (int i = 0; i < count; i++)
    {
        vec4 lp = LightPos[i];
        vec4 lc = LightColor[i];
        vec3 L;
        float att = 1.0;
        if (lp.w < 0.5)
        {
            L = normalize(lp.xyz);
        }
        else
        {
            vec3 dlt = lp.xyz - pos;
            float dist = length(dlt);
            L = dlt / max(dist, 1e-4);
            float r = max(lc.w, 1e-3);
            float ratio = dist / r;
            float t = clamp(1.0 - pow(ratio, 4.0), 0.0, 1.0);
            att = t * t / (1.0 + 16.0 * ratio * ratio);
        }

        float ndl = max(dot(N, L), 0.0);
        if (ndl <= 0.0 || att <= 0.0)
            continue;

        vec3 H = normalize(V + L);
        float ndh = max(dot(N, H), 0.0);
        float vdh = max(dot(V, H), 0.0);

        float dd = ndh * ndh * (a2 - 1.0) + 1.0;
        float D = a2 / (PI * dd * dd);
        float G = (ndl / (ndl * (1.0 - k) + k)) * (ndv / (ndv * (1.0 - k) + k));
        vec3 F = F0 + (1.0 - F0) * pow(1.0 - vdh, 5.0);

        vec3 spec = D * G * F / (4.0 * ndl * ndv + 1e-4);
        vec3 diff = (1.0 - F) * (1.0 - metallic) * base / PI;

        float shadow = 1.0;
        if (ShadowParams.x > 0.5 && i == int(ShadowParams.z + 0.5))
        {
            vec3 spPos = pos + N * DepthInfo.y;
            vec4 sp = ShadowMatrix * vec4(spPos, 1.0);
            shadow = SampleShadow(sp.xyz);
        }

        color += (diff + spec) * lc.rgb * att * ndl * PI * shadow;
    }

    // 渲染视距淡出：沿视线深度超过视距时按淡出距离线性降 alpha（输出预乘 alpha，
    // 与不透明部分同一条延迟光照路径 → 视距内外衔接无接缝）
    float fadeAlpha = 1.0;
    if (RenderInfo.x > 0.0 && RenderInfo.y > 0.0)
    {
        float viewDepth = dot(pos, CameraFwd.xyz);
        if (viewDepth > RenderInfo.x)
            fadeAlpha = clamp((RenderInfo.x + RenderInfo.y - viewDepth) / RenderInfo.y, 0.0, 1.0);
    }
    fsout_Color = vec4(clamp(color, 0.0, 1.0) * fadeAlpha, fadeAlpha);
}";

    private const string MeshVertexCode =
        @"
#version 450
layout(location = 0) in vec3 Position;
layout(location = 1) in vec3 Normal;
layout(location = 2) in vec4 Color;
layout(location = 3) in vec2 UV;
layout(location = 4) in vec3 Material;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec3 fsin_Normal;
layout(location = 2) out vec2 fsin_UV;
layout(location = 3) out vec3 fsin_Pos;
layout(location = 4) out vec3 fsin_Material;

// set 是 ResourceLayouts 的下标：第 1 个布局 = 帧参数 UBO
//（第 0 个布局是贴图采样器；SDL3 把 layout 槽位直接当采样器槽位，采样器必须排在最前）。
layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 AmbientInfo;      // x = 环境光强度, y = 光源数
    vec4 LightPos[8];      // xyz = 相机相对位置(点光)/指向光源方向(方向光), w = 类型(0 方向, 1 点)
    vec4 LightColor[8];    // rgb = 颜色×强度, w = Range(点光)
    mat4 ShadowMatrix;     // 相机相对位置 → 阴影正交裁剪空间
    vec4 ShadowParams;     // x = 启用, y = 深度偏移, z = 投射阴影的光源下标, w = 贴图 texel 大小
    vec4 DepthInfo;        // x = 相机远裁剪面（线性深度归一化除数）
};

void main()
{
    gl_Position = ViewProj * vec4(Position, 1.0);
    fsin_Color = Color;
    fsin_Normal = Normal;
    fsin_UV = UV;
    fsin_Pos = Position;
    fsin_Material = Material;
}";

    private const string ForwardFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec3 fsin_Normal;
layout(location = 2) in vec2 fsin_UV;
layout(location = 3) in vec3 fsin_Pos;
layout(location = 4) in vec3 fsin_Material;

layout(location = 0) out vec4 fsout_Color;

// set = 0：贴图 + 法线贴图 + 阴影贴图 + G-Buffer 深度（透明 forward 手动遮挡用）
layout(set = 0, binding = 0) uniform sampler2D _texture;
layout(set = 0, binding = 1) uniform sampler2D _normalTexture;
layout(set = 0, binding = 2) uniform sampler2D _shadowMap;
layout(set = 0, binding = 3) uniform sampler2D _gbufDepth;

layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 AmbientInfo;
    vec4 LightPos[8];
    vec4 LightColor[8];
    mat4 ShadowMatrix;
    vec4 ShadowParams;
    vec4 DepthInfo;
    mat4 InvViewProj;
    vec4 ProjInfo;
    vec4 ScreenInfo;       // xy = 渲染尺寸, zw = 1/尺寸（gl_FragCoord → uv 用）
    vec4 RenderInfo;
    vec4 CameraFwd;        // xyz = 相机朝向：视线深度 = dot(相机相对位置, xyz)
};

// 阴影贴图里存的是打包的 24 位深度（R 高 8 位、G 中 8 位、B 低 8 位）
float DecodeShadowDepth(vec3 c)
{
    vec3 b = floor(c * 255.0 + 0.5);
    return (b.r * 65536.0 + b.g * 256.0 + b.b) / 16777215.0;
}

float SampleShadow(vec3 shadowPos)
{
    // SDL3 的 NDC 是 y 向上（对应纹理 v=0 在上）：v = 0.5 - y/2
    vec2 uv = vec2(shadowPos.x * 0.5 + 0.5, 0.5 - shadowPos.y * 0.5);
    if (uv.x < 0.0 || uv.x > 1.0 || uv.y < 0.0 || uv.y > 1.0)
        return 1.0;

    // 3x3 PCF：柔化阴影边缘，消除低分辨率阴影贴图在大面/斜坡上的阶梯锯齿
    float cur = shadowPos.z - ShadowParams.y;
    float texel = ShadowParams.w;
    float sum = 0.0;
    for (int dy = -1; dy <= 1; dy++)
    {
        for (int dx = -1; dx <= 1; dx++)
        {
            float stored = DecodeShadowDepth(
                texture(_shadowMap, uv + vec2(float(dx), float(dy)) * texel).rgb
            );
            sum += cur <= stored ? 1.0 : 0.0;
        }
    }
    return sum / 9.0;
}

const float PI = 3.14159265359;

// 把 0..1 的线性深度打包进 RGB（24 位，SSAO 采样用）
vec3 PackDepth01(float d)
{
    float v = floor(clamp(d, 0.0, 1.0) * 16777215.0 + 0.5);
    float r = floor(v / 65536.0);
    v -= r * 65536.0;
    float g = floor(v / 256.0);
    float b = v - g * 256.0;
    return vec3(r / 255.0, g / 255.0, b / 255.0);
}

void main()
{
    // 透明 forward 没有深度附件：手动对比 G-Buffer 的不透明线性深度做遮挡（挡在后面就丢弃）。
    // 必须与 G-Buffer 写入时用同一度量：沿相机朝向的线性视深 dot(P, CameraFwd) / far，
    // 不能用相机相对位置的 z 分量（相机俯视/斜视时两者差很多，会导致遮挡判断反掉）。
    vec2 screenUv = gl_FragCoord.xy * ScreenInfo.zw;
    float opaqueD = DecodeShadowDepth(texture(_gbufDepth, screenUv).rgb);
    // CameraFwd 由 CPU 侧 UpdateFrameUniforms 写入同一份帧 UBO 的 data[136..139]
    // （FrameUniformBytes = 560 = 140 floats；RenderInfo 在 data[132..135]，本着色器的
    // Frame UBO 字段顺序与其他程序完全一致、共用 frameLayout 与 slot.FrameBuffer）。
    // fsin_Pos 是相机相对位置，CameraFwd 是相机朝向单位向量（ScopeCamera.Forward 已归一化），
    // 因此 dot(fsin_Pos, CameraFwd) 就是沿视线的线性深度。这里不做 +Z 之类的方向兜底：
    // 兜底方向只有在相机恰好朝世界 +Z 时才等于视深，其他朝向下会给出错误遮挡，
    // 反而会掩盖 UBO 布局/绑定错误（宁可直接失败暴露问题）。
    float viewDepth = dot(fsin_Pos, CameraFwd.xyz);
    if (opaqueD < 0.9995 && viewDepth > opaqueD * DepthInfo.x + 1.0)
        discard;

    float nLen = length(fsin_Normal);
    vec4 tex = texture(_texture, fsin_UV);
    vec3 base = fsin_Color.rgb * tex.rgb;
    float a = clamp(fsin_Color.a * tex.a, 0.0, 1.0);
    // 法线长度为 0（CPU 端按材质 Unlit 清零）= 不受光照，原色输出
    if (nLen <= 1e-4)
    {
        fsout_Color = vec4(base * a, a);
        return;
    }

    vec3 N = fsin_Normal / nLen;
    float metallic = clamp(fsin_Material.x, 0.0, 1.0);
    float roughness = clamp(fsin_Material.y, 0.04, 1.0);
    float normalStrength = fsin_Material.z;

    // 法线贴图：切线基用屏幕导数算（不需要顶点切线）
    vec3 nm = texture(_normalTexture, fsin_UV).xyz * 2.0 - 1.0;
    nm.xy *= normalStrength;
    vec3 dp1 = dFdx(fsin_Pos);
    vec3 dp2 = dFdy(fsin_Pos);
    vec2 duv1 = dFdx(fsin_UV);
    vec2 duv2 = dFdy(fsin_UV);
    vec3 dp2perp = cross(dp2, N);
    vec3 dp1perp = cross(N, dp1);
    vec3 T = dp2perp * duv1.x + dp1perp * duv2.x;
    vec3 B = dp2perp * duv1.y + dp1perp * duv2.y;
    float tb = max(dot(T, T), dot(B, B));
    if (tb > 1e-12)
    {
        float invmax = inversesqrt(tb);
        mat3 TBN = mat3(T * invmax, B * invmax, N);
        N = normalize(TBN * vec3(nm.xy, max(nm.z, 0.0)));
    }

    // 相机相对空间里相机在原点，视线方向 = -位置
    vec3 V = normalize(-fsin_Pos);
    float ndv = max(dot(N, V), 1e-4);
    vec3 F0 = mix(vec3(0.04), base, metallic);
    float alpha = roughness * roughness;
    float a2 = alpha * alpha;
    float k = (roughness + 1.0);
    k = k * k / 8.0;

    // 环境光（简化：只做漫反射衰减）
    vec3 color = AmbientInfo.x * base * (1.0 - 0.5 * metallic);

    int count = int(AmbientInfo.y + 0.5);
    for (int i = 0; i < count; i++)
    {
        vec4 lp = LightPos[i];
        vec4 lc = LightColor[i];
        vec3 L;
        float att = 1.0;
        if (lp.w < 0.5)
        {
            L = normalize(lp.xyz);
        }
        else
        {
            vec3 d = lp.xyz - fsin_Pos;
            float dist = length(d);
            L = d / max(dist, 1e-4);
            float r = max(lc.w, 1e-3);
            float ratio = dist / r;
            float t = clamp(1.0 - pow(ratio, 4.0), 0.0, 1.0);
            // 半径处平滑归零 + 简化的平方反比（dist = Range/4 时约 0.5，强度手感 ≈ 1..5）
            att = t * t / (1.0 + 16.0 * ratio * ratio);
        }

        float ndl = max(dot(N, L), 0.0);
        if (ndl <= 0.0 || att <= 0.0)
            continue;

        vec3 H = normalize(V + L);
        float ndh = max(dot(N, H), 0.0);
        float vdh = max(dot(V, H), 0.0);

        // GGX 法线分布
        float dd = ndh * ndh * (a2 - 1.0) + 1.0;
        float D = a2 / (PI * dd * dd);
        // Smith 几何项（Schlick-GGX）
        float G = (ndl / (ndl * (1.0 - k) + k)) * (ndv / (ndv * (1.0 - k) + k));
        // Schlick 菲涅尔
        vec3 F = F0 + (1.0 - F0) * pow(1.0 - vdh, 5.0);

        vec3 spec = D * G * F / (4.0 * ndl * ndv + 1e-4);
        vec3 diff = (1.0 - F) * (1.0 - metallic) * base / PI;

        float shadow = 1.0;
        if (ShadowParams.x > 0.5 && i == int(ShadowParams.z + 0.5))
        {
            // 沿几何法线外推一点再比深度：消除斜面对光时的自阴影粉刺
            vec3 geomN = fsin_Normal / nLen;
            vec3 spPos = fsin_Pos + geomN * DepthInfo.y;
            vec4 sp = ShadowMatrix * vec4(spPos, 1.0);
            shadow = SampleShadow(sp.xyz);
        }

        // ×PI 让「强度 1 的白色方向光」在正照时亮度 ≈ 反照率（和旧公式手感一致）
        color += (diff + spec) * lc.rgb * att * ndl * PI * shadow;
    }

    fsout_Color = vec4(clamp(color, 0.0, 1.0) * a, a);
}";

    private const string FullscreenVertexCode =
        @"
#version 450
layout(location = 0) in vec2 Position;
layout(location = 1) in vec2 UV;

layout(location = 0) out vec2 fsin_UV;

void main()
{
    gl_Position = vec4(Position, 0.0, 1.0);
    fsin_UV = UV;
}";

    private const string FullscreenFragmentCode =
        @"
#version 450
layout(location = 0) in vec2 fsin_UV;

layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;
layout(set = 0, binding = 1) uniform sampler2D _bloom;
layout(set = 0, binding = 2) uniform sampler2D _ssao;
layout(set = 0, binding = 3) uniform sampler2D _ssr;
layout(set = 0, binding = 4) uniform sampler2D _flare;
layout(set = 0, binding = 5) uniform sampler2D _depth;

layout(set = 1, binding = 0, std140) uniform Resolve
{
    vec4 UvScaleAndStep; // xy = 输出 uv → 场景纹理 uv 的缩放，zw = 一个输出像素在场景纹理 uv 里的步长
    vec4 Params;         // x = 模式（0 = 单点，1 = RGSS 4 点）
    vec4 Bloom;          // x = 强度，y = 是否启用 Bloom，z = 是否启用 SSR
    vec4 Flare;          // x = 强度，y = 是否启用光晕
    vec4 Tone;           // x = 曝光，y = 是否启用色调映射（ACES）
    vec4 Fog;            // x = 起始深度, y = 结束深度, z = far, w = 是否启用
    vec4 FogColor;       // rgb = 雾颜色
    vec4 Vignette;       // x = 强度, y = 内径, z = 外径, w = 是否启用
};

float DecodeSceneDepth(vec3 c)
{
    vec3 b = floor(c * 255.0 + 0.5);
    return (b.r * 65536.0 + b.g * 256.0 + b.b) / 16777215.0;
}

// ACES 电影级色调映射（Narkowicz 拟合）
vec3 ToneMapACES(vec3 x)
{
    return clamp((x * (2.51 * x + 0.03)) / (x * (2.43 * x + 0.59) + 0.14), 0.0, 1.0);
}

// 预乘 → 直通：UI 主 pass 是 SrcAlpha 直通混合，拿到预乘纹理会被乘两次而发暗。
vec4 Unpremultiply(vec4 s)
{
    float a = s.a;
    vec3 rgb = a > 0.0001 ? s.rgb / a : vec3(0.0);
    return vec4(rgb, a);
}

void main()
{
    vec2 uv = fsin_UV * UvScaleAndStep.xy;

    vec4 c;
    if (Params.x < 0.5)
    {
        c = Unpremultiply(texture(_texture, uv));
    }
    else
    {
        // RGSS：旋转网格 4 样本。偏移以「输出像素」为单位，乘步长换算到场景纹理 uv。
        // 先在预乘空间求平均（alpha 加权正确），最后再还原成直通 alpha。
        vec2 step = UvScaleAndStep.zw;
        vec4 sum = texture(_texture, uv + vec2( 0.375,  0.125) * step);
        sum += texture(_texture, uv + vec2(-0.125,  0.375) * step);
        sum += texture(_texture, uv + vec2(-0.375, -0.125) * step);
        sum += texture(_texture, uv + vec2( 0.125, -0.375) * step);
        c = Unpremultiply(sum * 0.25);
    }

    // SSAO：环境光遮蔽乘到颜色上（关闭时绑白纹理，乘 1 无影响）
    c.rgb *= texture(_ssao, fsin_UV).r;

    // SSR：叠加上屏幕空间反射颜色（SSR 着色器里已乘过权重/衰减）
    if (Bloom.z > 0.5)
        c.rgb += texture(_ssr, fsin_UV).rgb;

    // Bloom：直通颜色空间里加回溢光（超出 1 的截到 1，保持 LDR 直通输出）
    if (Bloom.y > 0.5)
        c.rgb += texture(_bloom, fsin_UV).rgb * Bloom.x;

    // 光晕（lens flare）：按高亮像素相对屏幕中心的镜像位置采样出彩色鬼影 + 柔光环
    if (Flare.y > 0.5)
    {
        vec2 center = vec2(0.5, 0.5);
        vec2 d = fsin_UV - center;
        vec3 fl = vec3(0.0);
        fl += texture(_flare, center + d * -0.35).rgb * vec3(0.9, 0.6, 0.4) * 0.55;
        fl += texture(_flare, center + d * 0.25).rgb * vec3(0.4, 0.7, 0.9) * 0.45;
        fl += texture(_flare, center + d * -0.65).rgb * vec3(0.6, 0.9, 0.5) * 0.40;
        fl += texture(_flare, center + d * 0.85).rgb * vec3(0.9, 0.5, 0.8) * 0.35;
        // 柔光环：镜像点周围一圈采样近似圆盘
        vec2 gv = center + d * -0.18;
        float r = 0.02;
        fl += (
            texture(_flare, gv + vec2(r, 0.0)).rgb +
            texture(_flare, gv + vec2(-r, 0.0)).rgb +
            texture(_flare, gv + vec2(0.0, r)).rgb +
            texture(_flare, gv + vec2(0.0, -r)).rgb
        ) * vec3(1.0, 0.85, 0.6) * 0.16;
        c.rgb += fl * Flare.x;
    }

    // 距离雾：按场景深度从 FogStart 到 FogEnd 混向雾色（背景不混）
    if (Fog.w > 0.5)
    {
        float dRaw = DecodeSceneDepth(texture(_depth, fsin_UV).rgb);
        if (dRaw < 0.9995)
        {
            float z = dRaw * Fog.z;
            float fogT = clamp((z - Fog.x) / max(Fog.y - Fog.x, 1e-3), 0.0, 1.0);
            c.rgb = mix(c.rgb, FogColor.rgb, fogT);
        }
    }

    // 色调映射（ACES）：曝光 → 映射
    if (Tone.y > 0.5)
        c.rgb = ToneMapACES(c.rgb * Tone.x);

    // 暗角：按到屏幕中心的距离平滑压暗边缘
    if (Vignette.w > 0.5)
    {
        float dist = distance(fsin_UV, vec2(0.5)) * 1.41421356;
        float v = 1.0 - Vignette.x * smoothstep(Vignette.y, Vignette.z, dist);
        c.rgb *= v;
    }

    fsout_Color = vec4(min(c.rgb, vec3(1.0)), c.a);
}";

    private const string BloomFragmentCode =
        @"
#version 450
layout(location = 0) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _texture;

layout(set = 1, binding = 0, std140) uniform BloomParams
{
    vec4 Params; // x = 模式（0 = 提取高亮，1 = 横向模糊，2 = 纵向模糊）, y = 阈值, z/w = 采样步长(texel)
    vec4 Params2;
};

void main()
{
    vec2 uv = fsin_UV;
    if (Params.x < 0.5 || Params.x > 2.5)
    {
        // 提取高亮（软膝）：
        //   mode 0 = 按最大通道（Bloom，饱和色也算亮）
        //   mode 3 = 按 Rec.709 亮度（光晕：只认真正亮/白的光源，纯饱和色面不算）
        vec3 c = texture(_texture, uv).rgb;
        float lum = Params.x < 0.5
            ? max(c.r, max(c.g, c.b))
            : dot(c, vec3(0.2126, 0.7152, 0.0722));
        float k = max(lum - Params.y, 0.0) / max(lum, 1e-4);
        fsout_Color = vec4(c * k, 1.0);
        return;
    }

    // 可分离 9 抽头高斯（线性采样合并权重 → 5 次采样）
    vec2 dir = vec2(Params.z, Params.w);
    vec3 sum = texture(_texture, uv).rgb * 0.227027;
    sum += (texture(_texture, uv + dir * 1.3846).rgb + texture(_texture, uv - dir * 1.3846).rgb) * 0.316216;
    sum += (texture(_texture, uv + dir * 3.2308).rgb + texture(_texture, uv - dir * 3.2308).rgb) * 0.070270;
    fsout_Color = vec4(sum, 1.0);
}";

    private const string SsrFragmentCode =
        @"
#version 450
layout(location = 0) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _depth;
layout(set = 0, binding = 1) uniform sampler2D _color;

layout(set = 1, binding = 0, std140) uniform SsaoParams
{
    mat4 VP;
    mat4 InvVP;
    vec4 Params;   // x = 最大距离, y = 厚度阈值, z = 强度
    vec4 Screen;   // x = 场景宽, y = 场景高, z = 1/宽, w = 1/高
    vec4 Proj;     // x = M33, y = M43, z = 远平面
    vec4 CameraFwd; // xyz = 相机朝向（视线深度 = dot(相机相对位置, xyz)）
};

float DecodeDepth(vec3 c)
{
    vec3 b = floor(c * 255.0 + 0.5);
    return (b.r * 65536.0 + b.g * 256.0 + b.b) / 16777215.0;
}

float SampleLinearZ(vec2 uv)
{
    return DecodeDepth(texture(_depth, uv).rgb) * Proj.z;
}

vec3 ReconstructPos(vec2 uv, float z)
{
    float ndcZ = Proj.x + Proj.y / max(z, 1e-4);
    vec4 clip = vec4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, ndcZ, 1.0);
    vec4 p = InvVP * clip;
    return p.xyz / max(p.w, 1e-6);
}

void main()
{
    vec2 uv = fsin_UV;
    vec4 dcol = texture(_depth, uv);
    float d = DecodeDepth(dcol.rgb);
    float reflectivity = dcol.a;
    if (d >= 0.9995 || reflectivity <= 0.01)
    {
        fsout_Color = vec4(0.0);
        return;
    }

    float z = d * Proj.z;
    vec3 p = ReconstructPos(uv, z);

    // 法线（与 SSAO 同法，且左右/上下取深度更近的一侧避免轮廓处跨到背景）
    float zL = SampleLinearZ(uv - vec2(Screen.z, 0.0));
    float zR = SampleLinearZ(uv + vec2(Screen.z, 0.0));
    float zU = SampleLinearZ(uv - vec2(0.0, Screen.w));
    float zD = SampleLinearZ(uv + vec2(0.0, Screen.w));
    vec2 uvX = abs(zR - z) < abs(zL - z) ? uv + vec2(Screen.z, 0.0) : uv - vec2(Screen.z, 0.0);
    vec2 uvY = abs(zD - z) < abs(zU - z) ? uv + vec2(0.0, Screen.w) : uv - vec2(0.0, Screen.w);
    float zX = abs(zR - z) < abs(zL - z) ? zR : zL;
    float zY = abs(zD - z) < abs(zU - z) ? zD : zU;
    vec3 pR = ReconstructPos(uvX, zX);
    vec3 pD = ReconstructPos(uvY, zY);
    vec3 N = normalize(cross(pR - p, pD - p));
    if (dot(N, -normalize(p)) < 0.0)
        N = -N;

    vec3 V = normalize(p);     // 相机 → 表面
    vec3 R = reflect(V, N);    // 反射方向（离开表面）
    vec3 start = p + N * (Params.y * 0.5);

    const int STEPS = 48;
    float stepScale = Params.x / float(STEPS) * 0.2;
    float t = 0.0;
    float prevT = 0.0;
    float hit = 0.0;
    float hitFade = 0.0;
    vec2 hitUv = vec2(0.0);
    vec3 hitColor = vec3(0.0);
    float prevDiff = -1.0;

    for (int i = 0; i < STEPS; i++)
    {
        // 递增步长：近处细、远处粗
        prevT = t;
        t += stepScale * (1.0 + float(i) * 0.22);
        vec3 ray = start + R * t;
        float rayViewZ = dot(ray, CameraFwd.xyz);
        if (rayViewZ >= Proj.z)
            break;

        vec4 clip = VP * vec4(ray, 1.0);
        if (clip.w <= 0.0)
            break;
        vec2 suv = vec2(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5);
        if (suv.x <= 0.0 || suv.x >= 1.0 || suv.y <= 0.0 || suv.y >= 1.0)
            break;

        float sz = SampleLinearZ(suv);
        // 射线点的视线深度（深度附件存的是视图空间 z）
        float diff = rayViewZ - sz;
        // 命中判定：
        //   1) 穿越：上一步在表面前（diff <= 0）这一步到表后（diff > 0）—— 大步进也不漏
        //   2) 薄层容差：diff 落在 (0, thickness) 内（起点本就在薄层里）
        bool crossed = diff > 0.0 && prevDiff <= 0.0;
        bool inThickness = diff > 0.0 && diff < Params.y;
        if (crossed || inThickness)
        {
            hit = 1.0;
            hitFade = 1.0 - (float(i) + 1.0) / float(STEPS);
            hitUv = suv;
            // 二分细化：在上一步与这一步之间逼近交点
            float lo = prevT;
            float hi = t;
            for (int k = 0; k < 4; k++)
            {
                float mid = (lo + hi) * 0.5;
                vec3 mray = start + R * mid;
                vec4 mclip = VP * vec4(mray, 1.0);
                if (mclip.w <= 0.0)
                    break;
                vec2 muv = vec2(mclip.x / mclip.w * 0.5 + 0.5, 0.5 - mclip.y / mclip.w * 0.5);
                if (muv.x <= 0.0 || muv.x >= 1.0 || muv.y <= 0.0 || muv.y >= 1.0)
                    break;
                float msz = SampleLinearZ(muv);
                if (dot(mray, CameraFwd.xyz) - msz > 0.0)
                {
                    hi = mid;
                    hitUv = muv;
                }
                else
                {
                    lo = mid;
                }
            }
            break;
        }
        prevDiff = diff;
    }
    if (hit > 0.5)
        hitColor = texture(_color, hitUv).rgb;

    // 菲涅尔（Schlick）：视角越斜反射越强
    float ndv = max(dot(-V, N), 0.0);
    float fres = pow(1.0 - ndv, 3.0);
    float weight = reflectivity * mix(0.35, 1.0, fres) * hit * Params.z * (0.35 + 0.65 * hitFade);
    fsout_Color = vec4(hitColor * weight, 1.0);
}";

    private const string SsaoFragmentCode =
        @"
#version 450
layout(location = 0) in vec2 fsin_UV;
layout(location = 0) out vec4 fsout_Color;

layout(set = 0, binding = 0) uniform sampler2D _depth;

layout(set = 1, binding = 0, std140) uniform SsaoParams
{
    mat4 VP;
    mat4 InvVP;
    vec4 Params;   // x = 半径(世界单位), y = 深度偏移, z = 强度, w = 对比度(pow)
    vec4 Screen;   // x = 场景宽, y = 场景高, z = 1/宽, w = 1/高
    vec4 Proj;     // x = M33, y = M43, z = 远平面
    vec4 CameraFwd; // xyz = 相机朝向（视线深度 = dot(相机相对位置, xyz)）
};

float DecodeDepth(vec3 c)
{
    vec3 b = floor(c * 255.0 + 0.5);
    return (b.r * 65536.0 + b.g * 256.0 + b.b) / 16777215.0;
}

float SampleLinearZ(vec2 uv)
{
    float d = DecodeDepth(texture(_depth, uv).rgb);
    return d * Proj.z;
}

vec3 ReconstructPos(vec2 uv, float z)
{
    // 线性 z → NDC z：ndcZ = M33 + M43 / z
    float ndcZ = Proj.x + Proj.y / max(z, 1e-4);
    // SDL3 NDC：y 向上（uv 的 v=0 在上 → ndcY = 1 - 2v）
    vec4 clip = vec4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, ndcZ, 1.0);
    vec4 p = InvVP * clip;
    return p.xyz / max(p.w, 1e-6);
}

void main()
{
    vec2 uv = fsin_UV;
    float d = DecodeDepth(texture(_depth, uv).rgb);
    if (d >= 0.9995)
    {
        // 背景（远平面）：不遮蔽
        fsout_Color = vec4(1.0);
        return;
    }

    float z = d * Proj.z;
    vec3 p = ReconstructPos(uv, z);

    // 法线：相邻像素重建位置叉积。左右/上下各取深度更接近中心的一侧，
    // 避免轮廓处跨到背景（或别的物体）上导致法线乱掉 → 边角出现黑影
    float zL = SampleLinearZ(uv - vec2(Screen.z, 0.0));
    float zR = SampleLinearZ(uv + vec2(Screen.z, 0.0));
    float zU = SampleLinearZ(uv - vec2(0.0, Screen.w));
    float zD = SampleLinearZ(uv + vec2(0.0, Screen.w));
    vec2 uvX = abs(zR - z) < abs(zL - z) ? uv + vec2(Screen.z, 0.0) : uv - vec2(Screen.z, 0.0);
    vec2 uvY = abs(zD - z) < abs(zU - z) ? uv + vec2(0.0, Screen.w) : uv - vec2(0.0, Screen.w);
    float zX = abs(zR - z) < abs(zL - z) ? zR : zL;
    float zY = abs(zD - z) < abs(zU - z) ? zD : zU;
    vec3 pR = ReconstructPos(uvX, zX);
    vec3 pD = ReconstructPos(uvY, zY);
    vec3 N = normalize(cross(pR - p, pD - p));
    if (dot(N, -normalize(p)) < 0.0)
        N = -N;

    // 逐像素旋转（哈希角度）
    float rnd = fract(sin(dot(gl_FragCoord.xy, vec2(12.9898, 78.233))) * 43758.5453);
    float ang = rnd * 6.2831853;
    vec3 rv = vec3(cos(ang), sin(ang), 0.0);
    vec3 T = normalize(rv - N * dot(rv, N));
    vec3 B = cross(N, T);
    mat3 TBN = mat3(T, B, N);

    const int SAMPLES = 16;
    float occ = 0.0;
    float radius = Params.x;
    // 掠射角下同一平面上的半球采样会沿屏幕深度梯度「自遮挡」成条带：
    // 深度偏移随 (1 - N·V) 增大来压掉这种伪遮蔽
    float facingNow = clamp(dot(N, -normalize(p)), 0.0, 1.0);
    float depthBias = max(Params.y, radius * (1.0 - facingNow) * 0.6);
    for (int i = 0; i < SAMPLES; i++)
    {
        float fi = (float(i) + 0.5) / float(SAMPLES);
        // 黄金角螺旋在半球内分布采样方向
        float zdir = mix(0.12, 1.0, fi);
        float rr = sqrt(max(0.0, 1.0 - zdir * zdir));
        float th = ang + float(i) * 2.39996323;
        vec3 s = vec3(cos(th) * rr, sin(th) * rr, zdir);
        vec3 sp = p + TBN * s * radius * mix(0.15, 1.0, fi * fi);

        vec4 clip = VP * vec4(sp, 1.0);
        if (clip.w <= 0.0)
            continue;
        vec2 suv = vec2(clip.x / clip.w * 0.5 + 0.5, 0.5 - clip.y / clip.w * 0.5);
        if (suv.x <= 0.0 || suv.x >= 1.0 || suv.y <= 0.0 || suv.y >= 1.0)
            continue;

        float sz = SampleLinearZ(suv);
        // 比较统一用视线深度（存的是视图空间 z；相机旋转后世界 z 不等于视线深度）
        float spZ = dot(sp, CameraFwd.xyz);
        // 遮挡体（场景表面）比采样点更靠近相机 → 计入遮蔽；
        // 但要按「深度差 vs 半径」做范围衰减，否则远处物体的深度差会制造大块光晕
        float diff = spZ - sz;
        if (diff > depthBias)
        {
            float rc = clamp(radius / max(abs(diff), 1e-3), 0.0, 1.0);
            occ += rc * rc;
        }
    }

    float ao = 1.0 - occ / float(SAMPLES);
    ao = pow(clamp(ao, 0.0, 1.0), Params.w);
    // 掠射角抑制：表面越接近与视线平行，半球采样越容易自遮挡成条纹 → 按 N·V 淡出 AO
    float strength = Params.z * smoothstep(0.08, 0.45, facingNow);
    ao = mix(1.0, ao, strength);
    fsout_Color = vec4(vec3(ao), 1.0);
}";

    private const string ShadowVertexCode =
        @"
#version 450
layout(location = 0) in vec3 Position;

layout(location = 0) out float fsin_Depth;

layout(set = 0, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
};

void main()
{
    vec4 clip = ViewProj * vec4(Position, 1.0);
    gl_Position = clip;
    // 正交投影 w = 1，clip.z 已经是 0..1 的深度；用 varying 传（没有深度附件时
    // gl_FragCoord.z 不可靠）
    fsin_Depth = clip.z;
}";

    private const string ShadowFragmentCode =
        @"
#version 450
layout(location = 0) in float fsin_Depth;
layout(location = 0) out vec4 fsout_Color;

// 深度打包进颜色（24 位）：R 高 8 位、G 中 8 位、B 低 8 位
void main()
{
    float d = clamp(fsin_Depth, 0.0, 1.0);
    float v = floor(d * 16777215.0 + 0.5);
    float r = floor(v / 65536.0);
    v -= r * 65536.0;
    float g = floor(v / 256.0);
    float b = v - g * 256.0;
    fsout_Color = vec4(r / 255.0, g / 255.0, b / 255.0, 1.0);
}";

    #endregion
}
