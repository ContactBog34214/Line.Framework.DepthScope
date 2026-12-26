using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using Line.Framework.Graphics;
using Line.Framework.Types;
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
    /// <summary>UBO 大小：mat4 ViewProj(64) + vec4 光照方向(12)+环境光(4)。</summary>
    private const int FrameUniformBytes = 80;

    private const int SlotCountLimit = 2;

    /// <summary>降采样 / 还原 pass 的 UBO：vec4 UvScaleAndStep + vec4 Params。</summary>
    private const int ResolveUniformBytes = 32;

    private readonly IGraphicsDevice device;
    private readonly IResourceLayout quadLayout;
    private readonly IResourceLayout frameLayout;
    private readonly IResourceLayout sampleLayout;
    private readonly IResourceLayout resolveLayout;
    private IResourceLayout resolveShaderHintLayout;
    private readonly int bufferCount;
    private readonly bool immediateMode;

    private readonly ScopeVertexSink opaqueVertices = new();
    private readonly ScopeVertexSink transparentVertices = new();
    private readonly List<Batch> opaqueBatches = [];
    private readonly List<Batch> transparentBatches = [];
    private readonly ScopeVertexSink arena = new();
    private readonly Dictionary<ITexture, IResourceSet> textureSets = [];
    private int batchOrder;
    private ITexture whiteTexture;
    private IResourceSet whiteTextureSet;
    private IResourceLayout meshShaderHintLayout;

    // ---- 共享 GPU 资源（首次 Submit 时创建） ----
    private IShader meshVertexShader;
    private IShader meshFragmentShader;
    private IShader fullscreenVertexShader;
    private IShader fullscreenFragmentShader;
    private IPipeline opaquePipeline;
    private IPipeline transparentPipeline;
    private IPipeline unpremultiplyPipeline;
    private IDeviceBuffer fullscreenQuadBuffer;
    private ICommandList commandList;

    // ---- 槽位 ----
    private sealed class Slot
    {
        public uint SceneWidth;
        public uint SceneHeight;
        public uint StraightWidth;
        public uint StraightHeight;
        public IRenderTarget SceneTarget; // 颜色 + 深度（渲染分辨率）
        public IRenderTarget StraightTarget; // 直通 alpha 结果（1× 像素尺寸）
        public IResourceSet SceneSampleSet; // 还原 / 降采样 pass 采样场景纹理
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
    private int pendingIndex = -1;
    private int presentedIndex = -1;

    /// <summary>一次绘制：arena 里的一段顶点 + 它用的贴图（null = 默认白纹理）。</summary>
    private struct Batch
    {
        public int Start;
        public int Count;
        public ITexture Texture;
        public double DepthSquared;
        public int Order;
    }

    private static readonly RgbaFloat White = new(1f, 1f, 1f, 1f);

    /// <summary>兜底材质：白色不透明。</summary>
    private static readonly ScopeMaterial FallbackMaterial = new();

    /// <summary>本次提交实际写入的顶点数（诊断用）。</summary>
    public int LastVertexCount { get; private set; }

    /// <summary>本次提交是否真的绘制了内容（诊断用）。</summary>
    public bool LastFrameRendered { get; private set; }

    /// <summary>
    /// 异步渲染（默认开启）：要写入的槽位上一次提交还没完成时不等待 ——
    /// 这一次 <see cref="Submit"/> 直接放弃、继续呈现上一张已完成的纹理，下一帧再试。
    /// 关闭时改为同步等待该槽位完成后再渲染。
    /// </summary>
    public bool Async { get; set; } = true;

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
    public IResourceSet PresentedTextureSet =>
        presentedIndex >= 0 && slots.Length > 0 ? slots[presentedIndex].StraightSampleSet : null;

    /// <summary>呈现纹理里实际有效的 UV 区域（量化后目标尺寸可能大于内容区域）。</summary>
    public Vector2 PresentedUvMax =>
        presentedIndex >= 0 && slots.Length > 0 ? slots[presentedIndex].UvMax : Vector2.One;

    /// <summary>
    /// 把上一帧已提交的结果提升为呈现目标。每次 Compose 都要调用：
    /// 内容不再变化时不会再走 <see cref="Submit"/>，但「新结果晚一帧上屏」仍要完成。
    /// </summary>
    public void PromotePresentation()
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
    /// <returns>true = 本帧真的提交了一次渲染；false = 异步模式下因槽位未完成而跳过。</returns>
    public bool Submit(
        Scope scope,
        ScopeCamera camera,
        Vector2 pixelSize,
        float resolution,
        bool rgss = false,
        float viewScale = 1f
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
        EnsureSlots(sceneW, sceneH, straightW, straightH);

        var slot = slots[writeIndex];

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

        // ---- CPU 侧合并（本地顶点 → 世界空间，材质色/不透明度烘进顶点色） ----
        // 传给对象的呈现上下文：View 的缩放 + View 实际渲染像素尺寸
        Compose(scope, camera, new ScopeBuildContext(viewScale, renderSize));
        LastVertexCount = arena.Count;

        // ---- 上传顶点 ----
        bool hasGeometry = arena.Count > 0;
        if (hasGeometry)
        {
            EnsureVertexBuffer(slot, (uint)(arena.Count * ScopeVertex.SizeInBytes));
            slot.VertexBuffer.Update(0, MemoryMarshal.AsBytes(arena.Span));
        }

        // ---- 更新 UBO ----
        UpdateFrameUniform(slot, scope, camera, renderSize.X, renderSize.Y);
        UpdateResolveUniform(slot, renderSize, new Vector2(outW, outH), rgssMode);

        // ---- 录制 ----
        commandList ??= device.ResourceFactory.CreateCommandList("ScopeRenderer");

        using (commandList.Record())
        {
            // 1) 3D pass → 场景目标（颜色 + 深度），视口 = 渲染分辨率（可能是 2× / N×）
            commandList.SetRenderTarget(slot.SceneTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));
            commandList.ClearDepthTarget(1f);

            // 按批次画：同材质/同贴图的连续顶点合在一次 Draw，贴图用 set = 1 绑定
            DrawBatches(slot, opaquePipeline, opaqueBatches, renderSize);
            DrawBatches(slot, transparentPipeline, transparentBatches, renderSize);

            // 2) 还原 / 降采样 pass → 1× 的直通 alpha 目标
            //    （RGSS 时同一遍里做旋转网格 4 点降采样）
            commandList.SetRenderTarget(slot.StraightTarget);
            commandList.ClearColorTarget(0, new RgbaFloat(0f, 0f, 0f, 0f));
            commandList.SetPipeline(unpremultiplyPipeline);
            commandList.SetViewport(0f, 0f, outW, outH);
            commandList.SetGraphicsResourceSet(0, slot.SceneSampleSet);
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
    private void UpdateResolveUniform(Slot slot, Vector2 renderSize, Vector2 outSize, bool rgss)
    {
        float uvScaleX = renderSize.X / slot.SceneWidth;
        float uvScaleY = renderSize.Y / slot.SceneHeight;
        // 一个输出像素在场景纹理 uv 里的步长（RGSS 的偏移以“输出像素”为单位）
        float stepX = renderSize.X / outSize.X / slot.SceneWidth;
        float stepY = renderSize.Y / outSize.Y / slot.SceneHeight;

        Span<float> data = stackalloc float[ResolveUniformBytes / 4];
        data[0] = uvScaleX;
        data[1] = uvScaleY;
        data[2] = stepX;
        data[3] = stepY;
        data[4] = rgss ? 1f : 0f;

        slot.ResolveBuffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    #endregion

    #region 合并（CPU）

    /// <summary>
    /// 把 Scene 的顶点合并成一段世界空间流：前段不透明、后段透明（远→近），
    /// 并生成按（材质/贴图）分好的绘制批次。
    /// </summary>
    private void Compose(Scope scope, ScopeCamera camera, ScopeBuildContext context)
    {
        opaqueVertices.Clear();
        transparentVertices.Clear();
        opaqueBatches.Clear();
        transparentBatches.Clear();
        arena.Clear();
        batchOrder = 0;

        Vector3d cameraPos = camera.Position;
        Matrix4x4d scopeWorld = scope.GetLocalMatrix();
        Walk(scope, scopeWorld, FallbackMaterial, 1f, cameraPos, context);

        // 不透明段：直接就是 arena 的前半段（批次里的 Start 已经是最终下标）
        arena.AddRange(opaqueVertices.Span);

        // 透明段：按到相机的距离从远到近（同深度保持原顺序），并重排到 arena 后半段
        transparentBatches.Sort(static (a, b) =>
        {
            int c = b.DepthSquared.CompareTo(a.DepthSquared);
            return c != 0 ? c : a.Order.CompareTo(b.Order);
        });
        var src = transparentVertices.Span;
        for (int b = 0; b < transparentBatches.Count; b++)
        {
            var batch = transparentBatches[b];
            int newStart = arena.Count;
            for (int i = 0; i < batch.Count; i++)
                arena.Add(src[batch.Start + i]);
            batch.Start = newStart;
            transparentBatches[b] = batch;
        }

        // 顶点数对齐到 3 的倍数（不足时丢弃尾部，与 UI 的约定一致）
        while (arena.Count % 3 != 0)
            arena.RemoveLast();
    }

    private void Walk(
        ScopeObject obj,
        in Matrix4x4d parentWorld,
        ScopeMaterial inheritedMaterial,
        float inheritedOpacity,
        Vector3d cameraPos,
        ScopeBuildContext context
    )
    {
        if (!obj.Visible)
            return;

        Matrix4x4d world = obj.GetLocalMatrix() * parentWorld;
        ScopeMaterial material = obj.Material ?? inheritedMaterial;
        float opacity = inheritedOpacity * Math.Clamp(obj.Opacity, 0f, 1f);

        obj.EnsureContent(context);
        var verts = obj.LocalVertices;
        if (verts.Length > 0)
            EmitBlock(obj, verts, world, material, opacity, cameraPos, obj.LocalCenter);

        if (obj is ScopeContainer container)
        {
            var children = container.Children;
            for (int i = 0; i < children.Count; i++)
                Walk(children[i], world, material, opacity, cameraPos, context);
        }
    }

    private void EmitBlock(
        ScopeObject owner,
        ReadOnlySpan<ScopeVertex> verts,
        in Matrix4x4d world,
        ScopeMaterial material,
        float opacity,
        Vector3d cameraPos,
        Vector3d localCenter
    )
    {
        // 法线矩阵 = 世界矩阵的逆转置（非均匀缩放时方向才正确）
        Matrix4x4d normalMatrix;
        if (!Matrix4x4d.Invert(world, out var inv))
            normalMatrix = world;
        else
            normalMatrix = Matrix4x4d.Transpose(inv);

        Vector3d worldCenter = Vector3d.Transform(localCenter, world);
        double depthSquared = (worldCenter - cameraPos).LengthSquared();

        ScopeMaterial current = null;
        Batch batch = default;
        List<Batch> batchList = null;
        ScopeVertexSink vertexList = null;
        bool hasBatch = false;

        void Flush()
        {
            if (hasBatch && batch.Count > 0)
                batchList.Add(batch);
            hasBatch = false;
        }

        for (int i = 0; i < verts.Length; i++)
        {
            // 每个顶点可以用自己的材质（例如 ScopeBox 的六个面）；null 回退到对象材质
            ScopeMaterial m = owner.GetVertexMaterial(i) ?? material;
            if (!hasBatch || !ReferenceEquals(m, current))
            {
                Flush();
                current = m;
                batchList = m.Transparent ? transparentBatches : opaqueBatches;
                vertexList = m.Transparent ? transparentVertices : opaqueVertices;
                batch = new Batch
                {
                    Start = vertexList.Count,
                    Count = 0,
                    Texture = m.Texture,
                    DepthSquared = depthSquared,
                    Order = batchOrder++,
                };
                hasBatch = true;
            }

            ref readonly var v = ref verts[i];

            // 双精度世界变换 → 先减去相机位置（相机相对渲染）再转 float：
            // 世界坐标再大（几百万单位）顶点在 GPU 侧也保持小数值、不抖。
            Vector3d worldPos = Vector3d.Transform(v.Position, world);
            Vector3 p = (Vector3)(worldPos - cameraPos);
            Vector3d nd = Vector3d.TransformNormal(v.Normal, normalMatrix);
            double nl = nd.Length();
            if (nl > 1e-12)
                nd = nd / nl;
            Vector3 n = (Vector3)nd;
            // 无光照材质：法线清零 → 着色器约定「法线长度为 0 = 原色输出」
            if (m.Unlit)
                n = Vector3.Zero;

            RgbaFloat mc = m.Color;
            var color = new RgbaFloat(
                v.Color.R * mc.R,
                v.Color.G * mc.G,
                v.Color.B * mc.B,
                v.Color.A * mc.A * opacity
            );

            vertexList.Add(new ScopeVertex(p, n, color, v.UV));
            batch.Count++;
        }

        Flush();
    }

    /// <summary>按批次绘制一段顶点：每批换一次贴图（set = 1），同贴图连续批次复用绑定。</summary>
    private void DrawBatches(Slot slot, IPipeline pipeline, List<Batch> batches, Vector2 renderSize)
    {
        if (batches.Count == 0)
            return;

        commandList.SetPipeline(pipeline);
        commandList.SetViewport(0f, 0f, renderSize.X, renderSize.Y);
        // set 1 = 帧 UBO；set 0 = 贴图（采样器布局必须是第 0 个 —— SDL3 把 slot 直接当采样器槽位）
        commandList.SetGraphicsResourceSet(1, slot.FrameSet);
        commandList.SetVertexBuffer(0, slot.VertexBuffer);

        IResourceSet current = null;
        for (int i = 0; i < batches.Count; i++)
        {
            var b = batches[i];
            int count = b.Count - b.Count % 3;
            if (count <= 0)
                continue;

            var set = GetTextureSet(b.Texture);
            if (!ReferenceEquals(set, current))
            {
                commandList.SetGraphicsResourceSet(0, set);
                current = set;
            }

            commandList.Draw((uint)count, 1, (uint)b.Start, 0);
        }
    }

    /// <summary>按贴图取（并缓存）资源集；null 用 1x1 白纹理兜底。</summary>
    private IResourceSet GetTextureSet(ITexture texture)
    {
        if (texture == null)
            return whiteTextureSet;

        if (textureSets.TryGetValue(texture, out var set))
            return set;

        set = device.ResourceFactory.CreateResourceSet(
            new ResourceSetCreateInfo { Layout = sampleLayout, Texture = texture }
        );
        textureSets[texture] = set;
        return set;
    }

    #endregion

    #region 槽位与 GPU 资源

    private static uint Quantize(float value) =>
        (uint)(MathF.Max(1f, MathF.Ceiling(value / 64f)) * 64f);

    private int EffectiveSlotCount => immediateMode ? 1 : bufferCount;

    private void EnsureSlots(uint sceneW, uint sceneH, uint straightW, uint straightH)
    {
        if (
            slots.Length > 0
            && slots[0].SceneWidth == sceneW
            && slots[0].SceneHeight == sceneH
            && slots[0].StraightWidth == straightW
            && slots[0].StraightHeight == straightH
        )
            return;

        ReleaseSlots();

        int count = EffectiveSlotCount;
        slots = new Slot[count];
        for (int i = 0; i < count; i++)
            slots[i] = CreateSlot(sceneW, sceneH, straightW, straightH);

        EnsurePipelines(slots[0]);

        writeIndex = 0;
        pendingIndex = -1;
        presentedIndex = -1;
    }

    private Slot CreateSlot(uint sceneW, uint sceneH, uint straightW, uint straightH)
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

        var sceneTarget = factory.CreateRenderTarget(
            new RenderTargetCreateInfo
            {
                Width = sceneW,
                Height = sceneH,
                ColorFormats = [PixelFormat.R8G8B8A8UNorm],
                DepthFormat = depthFormat,
            }
        );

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
            SceneWidth = sceneW,
            SceneHeight = sceneH,
            StraightWidth = straightW,
            StraightHeight = straightH,
            SceneTarget = sceneTarget,
            StraightTarget = straightTarget,
            SceneSampleSet = factory.CreateResourceSet(
                new ResourceSetCreateInfo
                {
                    Layout = sampleLayout,
                    Texture = sceneTarget.ColorTextures[0],
                }
            ),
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
        if (opaquePipeline != null)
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
        meshFragmentShader = factory.CreateShader(
            new ShaderCreateInfo
            {
                Stage = ShaderStage.Fragment,
                Bytes = Encoding.UTF8.GetBytes(MeshFragmentCode),
                EntryPoint = "main",
                ResourceLayout = meshShaderHintLayout,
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

        var meshLayout = new VertexLayoutDescription
        {
            Attributes =
            [
                new() { Format = VertexFormat.Float3, Offset = 0 }, // Position
                new() { Format = VertexFormat.Float3, Offset = 12 }, // Normal
                new() { Format = VertexFormat.Float4, Offset = 24 }, // Color
                new() { Format = VertexFormat.Float2, Offset = 40 }, // UV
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

        GraphicsDescription MeshDescription(BlendStateDescription blend, DepthStencilStateDescription depth) =>
            new()
            {
                RasterizerState = rasterizer,
                PrimitiveTopology = PrimitiveTopology.TriangleList,
                ShaderSet = new()
                {
                    VertexLayouts = [meshLayout],
                    Shaders = [meshVertexShader, meshFragmentShader],
                },
                Outputs = template.SceneTarget.OutputFormat,
                BlendState = blend,
                DepthStencilState = depth,
            };

        opaquePipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = MeshDescription(BlendStateDescription.SingleDisabled, depthOpaque),
                ResourceLayouts = [sampleLayout, frameLayout],
            }
        );

        transparentPipeline = factory.CreatePipeline(
            new PipelineCreateInfo
            {
                Mode = MeshDescription(premultipliedBlend, depthTransparent),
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
        whiteTextureSet = factory.CreateResourceSet(
            new ResourceSetCreateInfo { Layout = sampleLayout, Texture = whiteTexture }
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
                ResourceLayouts = [sampleLayout, resolveLayout],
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
        Matrix4x4 vp = camera.GetCameraRelativeViewProjection(new Vector2(viewW, viewH));

        Span<float> data = stackalloc float[FrameUniformBytes / 4];
        var vpFloats = MemoryMarshal.Cast<Matrix4x4, float>(MemoryMarshal.CreateSpan(ref vp, 1));
        vpFloats.CopyTo(data[..16]);

        Vector3 light = scope.LightDirection;
        float len = light.Length();
        light = len > 1e-8f ? light / len : new Vector3(0f, -1f, 0f);
        data[16] = light.X;
        data[17] = light.Y;
        data[18] = light.Z;
        data[19] = scope.AmbientLight;

        slot.FrameBuffer.Update(0, MemoryMarshal.AsBytes(data));
    }

    private void ReleaseSlots()
    {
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
            Release(slot.SceneSampleSet);
            Release(slot.StraightSampleSet);
            Release(slot.SceneTarget);
            Release(slot.StraightTarget);
            Release(slot.VertexBuffer);
        }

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
        foreach (var set in textureSets.Values)
            Release(set);
        textureSets.Clear();
        Release(whiteTextureSet);
        Release(whiteTexture);
        whiteTextureSet = null;
        whiteTexture = null;
        Release(meshShaderHintLayout);
        meshShaderHintLayout = null;

        ReleaseSlots();
        Release(fullscreenQuadBuffer);
        Release(commandList);
        Release(unpremultiplyPipeline);
        Release(transparentPipeline);
        Release(opaquePipeline);
        Release(fullscreenFragmentShader);
        Release(fullscreenVertexShader);
        Release(meshFragmentShader);
        Release(meshVertexShader);
        Release(sampleLayout);
        Release(resolveLayout);
        Release(resolveShaderHintLayout);
        Release(frameLayout);

        fullscreenQuadBuffer = null;
        commandList = null;
        unpremultiplyPipeline = null;
        transparentPipeline = null;
        opaquePipeline = null;
        fullscreenFragmentShader = null;
        fullscreenVertexShader = null;
        meshFragmentShader = null;
        meshVertexShader = null;
    }

    #endregion

    #region 着色器

    private const string MeshVertexCode =
        @"
#version 450
layout(location = 0) in vec3 Position;
layout(location = 1) in vec3 Normal;
layout(location = 2) in vec4 Color;
layout(location = 3) in vec2 UV;

layout(location = 0) out vec4 fsin_Color;
layout(location = 1) out vec3 fsin_Normal;
layout(location = 2) out vec2 fsin_UV;

// set 是 ResourceLayouts 的下标：第 1 个布局 = 帧参数 UBO
//（第 0 个布局是贴图采样器；SDL3 把 layout 槽位直接当采样器槽位，采样器必须排在最前）。
layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 Light; // xyz = 指向光源的方向，w = 环境光强度
};

void main()
{
    gl_Position = ViewProj * vec4(Position, 1.0);
    fsin_Color = Color;
    fsin_Normal = Normal;
    fsin_UV = UV;
}";

    private const string MeshFragmentCode =
        @"
#version 450
layout(location = 0) in vec4 fsin_Color;
layout(location = 1) in vec3 fsin_Normal;
layout(location = 2) in vec2 fsin_UV;

layout(location = 0) out vec4 fsout_Color;

// set = 0：贴图（没贴图的材质绑 1x1 白纹理，乘法是恒等）
layout(set = 0, binding = 0) uniform sampler2D _texture;

layout(set = 1, binding = 0, std140) uniform Frame
{
    mat4 ViewProj;
    vec4 Light;
};

void main()
{
    float nLen = length(fsin_Normal);
    vec3 n = nLen > 1e-4 ? fsin_Normal / nLen : vec3(0.0);
    float ndl = max(dot(n, Light.xyz), 0.0);
    float ambient = clamp(Light.w, 0.0, 1.0);
    // 法线长度为 0（CPU 端按材质 Unlit 清零）= 不受光照，原色输出
    float light = nLen > 1e-4 ? (ambient + (1.0 - ambient) * ndl) : 1.0;

    vec4 tex = texture(_texture, fsin_UV);
    vec3 base = fsin_Color.rgb * tex.rgb;
    float a = clamp(fsin_Color.a * tex.a, 0.0, 1.0);

    vec3 lit = base * light;
    // 预乘 alpha 输出：场景目标里存的就是预乘结果，由还原 pass 转回直通。
    fsout_Color = vec4(lit * a, a);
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

layout(set = 1, binding = 0, std140) uniform Resolve
{
    vec4 UvScaleAndStep; // xy = 输出 uv → 场景纹理 uv 的缩放，zw = 一个输出像素在场景纹理 uv 里的步长
    vec4 Params;         // x = 模式（0 = 单点，1 = RGSS 4 点）
};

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

    if (Params.x < 0.5)
    {
        fsout_Color = Unpremultiply(texture(_texture, uv));
        return;
    }

    // RGSS：旋转网格 4 样本。偏移以「输出像素」为单位，乘步长换算到场景纹理 uv。
    // 先在预乘空间求平均（alpha 加权正确），最后再还原成直通 alpha。
    vec2 step = UvScaleAndStep.zw;
    vec4 sum = texture(_texture, uv + vec2( 0.375,  0.125) * step);
    sum += texture(_texture, uv + vec2(-0.125,  0.375) * step);
    sum += texture(_texture, uv + vec2(-0.375, -0.125) * step);
    sum += texture(_texture, uv + vec2( 0.125, -0.375) * step);
    fsout_Color = Unpremultiply(sum * 0.25);
}";

    #endregion
}
