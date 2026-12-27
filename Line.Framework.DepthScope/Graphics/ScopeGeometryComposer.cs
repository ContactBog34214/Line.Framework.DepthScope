using System.Numerics;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Scene;
using Line.Framework.Graphics;
using Line.Framework.Types;

namespace Line.Framework.DepthScope.Graphics;

/// <summary>一次绘制：arena 里的一段顶点 + 它用的贴图（null = 默认白纹理）。</summary>
public struct ScopeBatch
{
    /// <summary>起点（arena 顶点下标）。</summary>
    public int Start;

    /// <summary>顶点数。</summary>
    public int Count;

    /// <summary>材质贴图（null = 不采样）。</summary>
    public ITexture Texture;

    /// <summary>法线贴图（null = 平坦法线）。</summary>
    public ITexture NormalTexture;

    /// <summary>
    /// 是否作为阴影投射者（不透明材质为 true；真透明材质为 false；
    /// 视距淡出带里的不透明材质仍为 true —— 它们只是渲染时走透明混合，同样要投影）。
    /// </summary>
    public bool ShadowCaster;

    /// <summary>所在块到相机距离的平方（透明批次从远到近排序用）。</summary>
    public double DepthSquared;

    /// <summary>提交顺序（同深度保持稳定排序）。</summary>
    public int Order;
}

/// <summary>
/// 遍历对象树时收集到的光源（已完成世界变换的相机相对数据，供渲染器写进帧 UBO）。
/// </summary>
public struct ScopeResolvedLight
{
    /// <summary>true = 点光（<see cref="PositionOrDirection"/> 是相机相对位置）；false = 方向光（指向光源的方向）。</summary>
    public bool IsPoint;

    /// <summary>点光：相机相对位置；方向光：指向光源的世界方向（已归一化）。</summary>
    public Vector3d PositionOrDirection;

    /// <summary>颜色 × 强度。</summary>
    public Vector3 Color;

    /// <summary>点光的照射半径。</summary>
    public float Range;

    /// <summary>是否投射阴影（仅方向光有效）。</summary>
    public bool CastShadows;

    /// <summary>阴影深度偏移。</summary>
    public float ShadowBias;
}

/// <summary>
/// 顶点管线：把 <see cref="Scope"/> 的对象树合并成一段可上 GPU 的顶点流。
/// <para>
/// 流程（对应 UI 的容器合成：布局 → 顶点 → 裁剪）：
/// </para>
/// <list type="number">
///   <item><b>布局</b>：<see cref="Scope.Layout"/> 刷新整棵树的 <see cref="ScopeObject.WorldMatrix"/>。</item>
///   <item><b>顶点</b>：沿树取各对象的本地顶点（<see cref="ScopeObject.EnsureContent"/>），
///         用世界矩阵变换到相机相对空间（double 算完再减相机位置、转 float），
///         材质色 / 不透明度烘进顶点色，按材质分不透明 / 透明批次。</item>
///   <item><b>3D Clip</b>：带 <see cref="ScopeContainer.ClipChildren"/> 的容器把它的裁剪盒
///         （本地轴对齐盒）变换进顶点所在空间并与祖先裁剪区求交，
///         由 <see cref="ScopeVertexClipper"/> 把超出盒子的三角形剔除 / 截断
///         （逐层嵌套即平面并集，越往下裁剪区越紧）。</item>
///   <item>透明段按到相机距离从远到近重排到 arena 后半段。</item>
/// </list>
/// </summary>
public sealed class ScopeGeometryComposer
{
    private readonly ScopeVertexSink opaqueVertices = new();
    private readonly ScopeVertexSink transparentVertices = new();
    private readonly List<ScopeBatch> opaqueBatches = [];
    private readonly List<ScopeBatch> transparentBatches = [];
    private readonly ScopeVertexSink arena = new();
    private readonly List<ScopeResolvedLight> lights = [];
    private int batchOrder;

    /// <summary>
    /// 本次合并遍历收集到的光源（最多 <see cref="Scope.MaxLights"/> 盏，世界变换已应用、点光位置已是相机相对）。
    /// <para>光源是树里的 <see cref="ScopeLight"/> 节点：和顶点一样吃布局管线的世界变换。</para>
    /// </summary>
    public IReadOnlyList<ScopeResolvedLight> Lights => lights;

    /// <summary>本帧是否启用阴影贴图（有方向光开了 CastShadows 且有几何）。</summary>
    public bool HasShadowMap { get; private set; }

    /// <summary>
    /// 相机相对位置 → 阴影正交裁剪空间的矩阵（double 算完转 float），
    /// 把 <c>fsin_Pos</c>（已是相机相对）直接乘它就得到阴影坐标。
    /// </summary>
    public Matrix4x4 ShadowMatrix { get; private set; } = Matrix4x4.Identity;

    /// <summary>阴影深度偏移（来自投射阴影的那盏灯）。</summary>
    public float ShadowBias { get; private set; }

    /// <summary>投射阴影的光源在 <see cref="Lights"/> 里的下标（-1 = 没有）。</summary>
    public int ShadowLightIndex { get; private set; } = -1;

    // 本帧几何的世界包围盒（double）—— 给阴影正交矩阵拟合、相机自适应 far 用
    private Vector3d worldMin;
    private Vector3d worldMax;
    private bool hasWorldBounds;
    private double renderDistance;
    private double renderDistanceFade;
    private Vector3d viewForward;
    private ScopeClipVolume distanceClipVolume;

    /// <summary>本帧是否有几何包围盒（<see cref="WorldMin"/> / <see cref="WorldMax"/> 有效）。</summary>
    public bool HasWorldBounds => hasWorldBounds;

    /// <summary>本帧几何的世界包围盒最小角。</summary>
    public Vector3d WorldMin => worldMin;

    /// <summary>本帧几何的世界包围盒最大角。</summary>
    public Vector3d WorldMax => worldMax;

    /// <summary>兜底材质：不透明白色。</summary>
    private static readonly ScopeMaterial FallbackMaterial = new();

    /// <summary>合并结果：不透明段在前、透明段在后（已排序）。</summary>
    public ScopeVertexSink Arena => arena;

    /// <summary>不透明批次（按材质 / 贴图与出现顺序）。</summary>
    public IReadOnlyList<ScopeBatch> OpaqueBatches => opaqueBatches;

    /// <summary>透明批次（按到相机距离从远到近）。</summary>
    public IReadOnlyList<ScopeBatch> TransparentBatches => transparentBatches;

    /// <summary>
    /// 顶点管线入口：布局 → 遍历 → 变换 → 裁剪 → 分批 / 排序。
    /// </summary>
    /// <param name="scope">场景根</param>
    /// <param name="camera">相机（决定相机相对原点与透明批次排序）</param>
    /// <param name="context">对象的呈现上下文（View 缩放 / 渲染像素尺寸）</param>
    /// <param name="renderDistance">
    /// 渲染视距（世界单位；&lt;= 0 表示不限制）：按三角面裁剪到相机为中心的球内
    /// （超出视距的部分被裁掉，边缘的三角形被截断）。
    /// </param>
    /// <param name="renderDistanceFade">
    /// 视距淡出距离（世界单位；默认 0 = 硬裁）：大于 0 时，视距之外再多允许渲染这么远，
    /// 透明度从视距处的 1 线性淡出到边界处的 0（这部分走透明混合）。
    /// </param>
    public void Compose(
        Scope scope,
        ScopeCamera camera,
        ScopeBuildContext context,
        double renderDistance = 0d,
        double renderDistanceFade = 0d
    )
    {
        this.renderDistance = renderDistance;
        this.renderDistanceFade = Math.Max(renderDistanceFade, 0d);
        // 渲染视距按「沿相机视线方向的深度」裁（与远裁剪面同一度量）：
        // 相机相对顶点位置在世界轴向里，所以裁剪平面法线 = 相机朝向
        viewForward = camera.Forward;
        if (viewForward.LengthSquared() < 1e-12)
            viewForward = Vector3d.UnitZ;
        distanceClipVolume =
            renderDistance > 0d
                ? ScopeClipVolume.FromPlane(
                    new ScopeClipPlane(viewForward, renderDistance + this.renderDistanceFade)
                )
                : default;
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(camera);

        opaqueVertices.Clear();
        transparentVertices.Clear();
        opaqueBatches.Clear();
        transparentBatches.Clear();
        arena.Clear();
        lights.Clear();
        hasWorldBounds = false;
        HasShadowMap = false;
        ShadowLightIndex = -1;
        batchOrder = 0;

        scope.Layout();

        Vector3d cameraPos = camera.Position;
        Walk(scope, FallbackMaterial, 1f, cameraPos, default, false, context);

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

        ResolveShadowMatrix(cameraPos);
    }

    /// <summary>
    /// 找第一盏开了 CastShadows 的方向光，把场景世界包围盒拟合成沿光方向的正交投影，
    /// 出「相机相对位置 → 阴影裁剪空间」的矩阵。
    /// </summary>
    private void ResolveShadowMatrix(Vector3d cameraPos)
    {
        if (!hasWorldBounds)
            return;

        for (int i = 0; i < lights.Count; i++)
        {
            ScopeResolvedLight light = lights[i];
            if (light.IsPoint || !light.CastShadows)
                continue;

            Vector3d toLight = light.PositionOrDirection; // 指向光源（已归一化）
            Vector3d viewDir = -toLight; // 光「看」的方向
            Vector3d up =
                Math.Abs(viewDir.Y) > 0.99d ? Vector3d.UnitZ : Vector3d.UnitY;
            Vector3d xAxis = Vector3d.Cross(up, viewDir).Normalized();
            Vector3d yAxis = Vector3d.Cross(viewDir, xAxis).Normalized();
            if (xAxis.LengthSquared() < 1e-12 || yAxis.LengthSquared() < 1e-12)
                continue;

            Vector3d center = (worldMin + worldMax) * 0.5d;

            // 8 个角在光空间里的范围
            double minX = double.MaxValue,
                maxX = double.MinValue;
            double minY = double.MaxValue,
                maxY = double.MinValue;
            double minZ = double.MaxValue,
                maxZ = double.MinValue;
            for (int c = 0; c < 8; c++)
            {
                var corner = new Vector3d(
                    (c & 1) == 0 ? worldMin.X : worldMax.X,
                    (c & 2) == 0 ? worldMin.Y : worldMax.Y,
                    (c & 4) == 0 ? worldMin.Z : worldMax.Z
                );
                Vector3d rel = corner - center;
                double lx = Vector3d.Dot(rel, xAxis);
                double ly = Vector3d.Dot(rel, yAxis);
                double lz = Vector3d.Dot(rel, viewDir);
                minX = Math.Min(minX, lx);
                maxX = Math.Max(maxX, lx);
                minY = Math.Min(minY, ly);
                maxY = Math.Max(maxY, ly);
                minZ = Math.Min(minZ, lz);
                maxZ = Math.Max(maxZ, lz);
            }

            // 防止退化（薄片 / 单点）
            const double MinSpan = 1e-3;
            if (maxX - minX < MinSpan) { minX -= MinSpan; maxX += MinSpan; }
            if (maxY - minY < MinSpan) { minY -= MinSpan; maxY += MinSpan; }
            if (maxZ - minZ < MinSpan) { minZ -= MinSpan; maxZ += MinSpan; }

            // 世界 → 光空间（平移到包围盒中心、投影到光基）
            Matrix4x4d view = new()
            {
                M11 = xAxis.X,
                M21 = xAxis.Y,
                M31 = xAxis.Z,
                M41 = -Vector3d.Dot(center, xAxis),
                M12 = yAxis.X,
                M22 = yAxis.Y,
                M32 = yAxis.Z,
                M42 = -Vector3d.Dot(center, yAxis),
                M13 = viewDir.X,
                M23 = viewDir.Y,
                M33 = viewDir.Z,
                M43 = -Vector3d.Dot(center, viewDir),
                M44 = 1d,
            };

            // 正交投影：x,y → [-1,1]，z → [0,1]（深度存 0..1，近=0 远=1）
            double sx = 2d / (maxX - minX);
            double sy = 2d / (maxY - minY);
            double sz = 1d / (maxZ - minZ);
            Matrix4x4d proj = new()
            {
                M11 = sx,
                M41 = -(maxX + minX) * sx * 0.5d,
                M22 = sy,
                M42 = -(maxY + minY) * sy * 0.5d,
                M33 = sz,
                M43 = -minZ * sz,
                M44 = 1d,
            };

            // 顶点流里存的是相机相对位置：先加回相机位置再进光空间 = T(camPos) * (view * proj)
            Matrix4x4d camRel = Matrix4x4d.CreateTranslation(cameraPos) * (view * proj);
            ShadowMatrix = camRel.ToFloat();
            ShadowBias = light.ShadowBias;
            ShadowLightIndex = i;
            HasShadowMap = true;
            return;
        }
    }

    private void Walk(
        ScopeObject obj,
        ScopeMaterial inheritedMaterial,
        float inheritedOpacity,
        Vector3d cameraPos,
        ScopeClipVolume inheritedClip,
        bool inheritedBackFaces,
        ScopeBuildContext context
    )
    {
        if (!obj.Visible)
            return;

        Matrix4x4d world = obj.WorldMatrix;

        // 光源节点：不产出几何，只把世界变换后的位置/方向收进光源表（和顶点同一条遍历）
        if (obj is ScopeLight scopeLight)
        {
            CollectLight(scopeLight, world, cameraPos);
            return;
        }

        // 3D Clip：容器的裁剪盒在容器本地空间，变换到顶点输出空间（相机相对世界）后与祖先求交
        ScopeClipVolume clip = inheritedClip;
        bool backFaces = inheritedBackFaces;
        if (obj is ScopeContainer container && container.ClipChildren.Value)
        {
            Matrix4x4d worldRel = world * Matrix4x4d.CreateTranslation(-cameraPos);
            clip = clip.Intersect(container.LocalClipVolume.Transformed(worldRel));
            // 裁剪后把原本被挡住的面（内壁）也画出来（子级继承）
            backFaces |= container.ClipBackFaces.Value;
        }

        ScopeMaterial material = obj.Material ?? inheritedMaterial;
        float opacity = inheritedOpacity * Math.Clamp(obj.Opacity, 0f, 1f);

        obj.EnsureContent(context);
        var verts = obj.LocalVertices;
        if (verts.Length > 0)
            EmitBlock(obj, verts, world, material, opacity, cameraPos, obj.LocalCenter, clip, backFaces);

        if (obj is ScopeContainer childrenOwner)
        {
            var children = childrenOwner.Children;
            for (int i = 0; i < children.Count; i++)
                Walk(children[i], material, opacity, cameraPos, clip, backFaces, context);
        }
    }

    private void EmitBlock(
        ScopeObject owner,
        ReadOnlySpan<ScopeVertex> verts,
        in Matrix4x4d world,
        ScopeMaterial material,
        float opacity,
        Vector3d cameraPos,
        Vector3d localCenter,
        ScopeClipVolume clip,
        bool backFaces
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
        // 渲染视距按三角面裁剪（下面逐面处理），这里不再做整块剔除
        double distLimit = renderDistance;
        double distFade = renderDistanceFade;
        Vector3d fwd = viewForward;

        ScopeMaterial current = null;
        ScopeBatch batch = default;
        List<ScopeBatch> batchList = null;
        ScopeVertexSink vertexList = null;
        bool hasBatch = false;

        void Flush()
        {
            if (hasBatch && batch.Count > 0)
                batchList.Add(batch);
            hasBatch = false;
        }

        void EnsureBatch(ScopeMaterial m, bool forceTransparent)
        {
            bool trans = m.Transparent || forceTransparent;
            var list = trans ? transparentBatches : opaqueBatches;
            var vertexSink = trans ? transparentVertices : opaqueVertices;
            if (
                hasBatch
                && ReferenceEquals(m, current)
                && ReferenceEquals(list, batchList)
            )
                return;
            Flush();
            current = m;
            batchList = list;
            vertexList = vertexSink;
            batch = new ScopeBatch
            {
                Start = vertexList.Count,
                Count = 0,
                Texture = m.Texture,
                NormalTexture = m.NormalTexture,
                ShadowCaster = !m.Transparent,
                DepthSquared = depthSquared,
                Order = batchOrder++,
            };
            hasBatch = true;
        }

        for (int i = 0; i + 2 < verts.Length; i += 3)
        {
            if (clip.IsEmpty)
                continue; // 裁剪区为空：整块剔除

            // 每个三角形可以用自己的材质（例如 ScopeBox 的六个面）；null 回退到对象材质
            ScopeMaterial m = owner.GetVertexMaterial(i) ?? material;

            ref readonly var v0 = ref verts[i];
            ref readonly var v1 = ref verts[i + 1];
            ref readonly var v2 = ref verts[i + 2];

            // 双精度世界变换 → 先减去相机位置（相机相对渲染）再转 float：
            // 世界坐标再大（几百万单位）顶点在 GPU 侧也保持小数值、不抖。
            ScopeVertex w0 = TransformVertex(v0, world, normalMatrix, cameraPos, m, opacity, out var wp0);
            ScopeVertex w1 = TransformVertex(v1, world, normalMatrix, cameraPos, m, opacity, out var wp1);
            ScopeVertex w2 = TransformVertex(v2, world, normalMatrix, cameraPos, m, opacity, out var wp2);
            ExpandWorldBounds(wp0);
            ExpandWorldBounds(wp1);
            ExpandWorldBounds(wp2);

            // 渲染视距：三个顶点沿视线深度都在视距内 → 走原路径（不裁剪、不淡出）
            bool inRange = true;
            if (distLimit > 0d)
            {
                inRange =
                    Vector3d.Dot(wp0 - cameraPos, fwd) <= distLimit
                    && Vector3d.Dot(wp1 - cameraPos, fwd) <= distLimit
                    && Vector3d.Dot(wp2 - cameraPos, fwd) <= distLimit;
            }

            if (inRange)
            {
                EnsureBatch(m, false);
                int before = vertexList.Count;
                EmitContainerClipped(w0, w1, w2, clip, backFaces, vertexList);
                batch.Count += vertexList.Count - before;
                continue;
            }

            // 有顶点超出视距：先过容器裁剪，再按「视距 + 淡出距离」的深度平面截断三角面
            distanceClippedTris.Clear();
            EmitContainerClipped(w0, w1, w2, clip, backFaces, distanceClippedTris);
            var clippedSpan = distanceClippedTris.Span;
            for (int t = 0; t + 2 < clippedSpan.Length; t += 3)
            {
                distanceClippedTris2.Clear();
                ScopeVertexClipper.ClipTriangle(
                    clippedSpan[t],
                    clippedSpan[t + 1],
                    clippedSpan[t + 2],
                    distanceClipVolume,
                    distanceClippedTris2
                );
                var cutSpan = distanceClippedTris2.Span;
                for (int k = 0; k + 2 < cutSpan.Length; k += 3)
                {
                    ScopeVertex p0 = cutSpan[k];
                    ScopeVertex p1 = cutSpan[k + 1];
                    ScopeVertex p2 = cutSpan[k + 2];

                    // 淡出：沿视线深度超过视距的顶点按淡出距离线性降 alpha
                    bool anyFade = false;
                    if (distFade > 0d)
                    {
                        FadeVertex(ref p0, fwd, distLimit, distFade, ref anyFade);
                        FadeVertex(ref p1, fwd, distLimit, distFade, ref anyFade);
                        FadeVertex(ref p2, fwd, distLimit, distFade, ref anyFade);
                    }

                    EnsureBatch(m, anyFade);
                    int before = vertexList.Count;
                    vertexList.Add(p0);
                    vertexList.Add(p1);
                    vertexList.Add(p2);
                    batch.Count += vertexList.Count - before;
                }
            }
        }

        Flush();
    }

    /// <summary>把一盏光源节点按世界矩阵换算成着色用数据（点光位置转成相机相对）。</summary>
    private void CollectLight(ScopeLight light, in Matrix4x4d world, Vector3d cameraPos)
    {
        if (lights.Count >= Scope.MaxLights)
            return;

        RgbaFloat c = light.Color;
        float intensity = MathF.Max(0f, light.Intensity);
        var color = new Vector3(c.R, c.G, c.B) * intensity;

        if (light.Type == ScopeLightType.Point)
        {
            // 点光位置 = 节点原点经世界变换（含所有父级变换）
            var worldPos = new Vector3d(world.M41, world.M42, world.M43);
            lights.Add(
                new ScopeResolvedLight
                {
                    IsPoint = true,
                    PositionOrDirection = worldPos - cameraPos,
                    Color = color,
                    Range = MathF.Max(light.Range, 1e-3f),
                    CastShadows = false,
                    ShadowBias = light.ShadowBias,
                }
            );
        }
        else
        {
            // 方向光方向 = 本地方向经世界矩阵的法线变换并归一化
            Vector3d dir = Vector3d.TransformNormal(light.Direction.Value, world).Normalized();
            if (dir.LengthSquared() < 1e-12)
                dir = new Vector3d(0f, -1f, 0f);
            lights.Add(
                new ScopeResolvedLight
                {
                    IsPoint = false,
                    PositionOrDirection = dir,
                    Color = color,
                    Range = 0f,
                    CastShadows = light.CastShadows.Value,
                    ShadowBias = light.ShadowBias,
                }
            );
        }
    }

    /// <summary>翻转一条边的朝向：法线取反（位置 / 颜色 / UV 不动）。</summary>
    private readonly ScopeVertexSink distanceClippedTris = new();
    private readonly ScopeVertexSink distanceClippedTris2 = new();

    /// <summary>按沿视线深度做视距淡出：超过视距的顶点 alpha 乘 (边界-深度)/淡出距离。</summary>
    private static void FadeVertex(
        ref ScopeVertex v,
        Vector3d forward,
        double distLimit,
        double distFade,
        ref bool anyFade
    )
    {
        double depth =
            v.Position.X * forward.X + v.Position.Y * forward.Y + v.Position.Z * forward.Z;
        if (depth <= distLimit)
            return;
        float f = (float)Math.Clamp((distLimit + distFade - depth) / distFade, 0d, 1d);
        if (f < 0.999f)
            anyFade = true;
        v.Color.A *= f;
    }

    /// <summary>先过容器 3D Clip（可选背面副本），结果写进 sink。</summary>
    private static void EmitContainerClipped(
        in ScopeVertex w0,
        in ScopeVertex w1,
        in ScopeVertex w2,
        in ScopeClipVolume clip,
        bool backFaces,
        ScopeVertexSink sink
    )
    {
        if (!clip.HasClip)
        {
            sink.Add(w0);
            sink.Add(w1);
            sink.Add(w2);
        }
        else
        {
            // 3D Clip：完全在外 → 剔除，被平面穿过 → 截断（交点插值）
            ScopeVertexClipper.ClipTriangle(w0, w1, w2, clip, sink);

            // 裁剪后把原本被挡住的面也画出来：同一三角形反向绕序 + 反向法线再写一份（内壁）
            if (backFaces)
            {
                ScopeVertex r0 = Flip(w0);
                ScopeVertex r1 = Flip(w1);
                ScopeVertex r2 = Flip(w2);
                ScopeVertexClipper.ClipTriangle(r0, r2, r1, clip, sink);
            }
        }
    }

    private static ScopeVertex Flip(in ScopeVertex v) =>
        new(v.Position, -v.Normal, v.Color, v.UV);

    /// <summary>本地顶点 → 相机相对空间顶点（位置 / 法线 / 顶点色 × 材质色 × 不透明度）。</summary>
    private void ExpandWorldBounds(in Vector3d p)
    {
        if (!hasWorldBounds)
        {
            worldMin = p;
            worldMax = p;
            hasWorldBounds = true;
            return;
        }
        worldMin = new Vector3d(
            Math.Min(worldMin.X, p.X),
            Math.Min(worldMin.Y, p.Y),
            Math.Min(worldMin.Z, p.Z)
        );
        worldMax = new Vector3d(
            Math.Max(worldMax.X, p.X),
            Math.Max(worldMax.Y, p.Y),
            Math.Max(worldMax.Z, p.Z)
        );
    }

    private static ScopeVertex TransformVertex(
        in ScopeVertex v,
        in Matrix4x4d world,
        in Matrix4x4d normalMatrix,
        Vector3d cameraPos,
        ScopeMaterial m,
        float opacity,
        out Vector3d worldPos
    )
    {
        worldPos = Vector3d.Transform(v.Position, world);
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

        var material = new Vector3(
            m.Metallic.Value,
            m.Roughness.Value,
            m.NormalStrength.Value
        );
        return new ScopeVertex(p, n, color, v.UV, material);
    }
}
