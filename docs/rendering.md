# 渲染管线

状态：**已落地**（2026-12-27，PR #14 之后）。对应代码 `Line.Framework.DepthScope.Default/Rendering/ScopeRenderer.cs`
与 `Line.Framework.DepthScope/Graphics/ScopeGeometryComposer.cs`。

## 1. 总流程（`ScopeRenderer.Submit`）

```
0) 阴影 pass      方向光深度 → shadowTarget（3072²，24 位打包深度进颜色，附 D24 深度做遮挡排序）
1) GBuffer pass   不透明几何 → gbufTarget（[0] albedo+metallic, [1] normal+roughness, [2] 视线深度+反射率）
                  + 硬件深度；view-depth 存 dot(相机相对位置, 相机朝向) / far
1.1) 延迟光照     全屏读 3 张 G-Buffer + 帧 UBO → 写 litTarget（PBR + 多光源 + 3×3 PCF 阴影 +
                  渲染视距淡出 alpha，预乘输出）
1.2) 透明 forward 透明材质（+ 原透明批次）用 forward 着色器混合进 litTarget；
                  无深度附件，手动采样 G-Buffer 深度做遮挡 discard
1.5) Bloom        1/4 分辨率：高亮提取（max 通道）→ 横/纵高斯模糊
1.6) SSAO         半分辨率：法线/位置由深度重建（深度感知邻居），半球采样 + 范围衰减 + 掠射淡出 → 模糊
1.7) SSR          半分辨率：反射率来自 G-Buffer alpha，28+ 步屏幕空间射线 + 穿越检测/二分细化 → 模糊
1.8) 光晕         1/4 分辨率亮度提取（Rec.709 luminance），还原 pass 采镜像鬼影 + 柔光环
2) 还原 pass      还原/降采样（RGSS 可选）→ unpremultiply → SSAO 乘 → SSR 加 → Bloom/光晕 → 雾 →
                  ACES 色调映射 → 暗角 → 直通 alpha 输出到 StraightTarget（主 UI 采样）
```

所有全屏 pass 共享 `renderSize = 量化后的 sceneW × sceneH`（64px 档），uv 0..1 覆盖整张纹理。

## 2. 帧 UBO（`FrameUniformBytes = 560`）

| 偏移(float) | 内容 |
|---|---|
| 0..15 | `mat4 ViewProj`（相机相对 view × proj，不含平移） |
| 16..19 | `AmbientInfo`：x 环境光强度，y 光源数 |
| 20..51 | `LightPos[8]`：xyz 相机相对位置(点光)/指向光源方向(方向光)，w 类型 0 方向 1 点 |
| 52..83 | `LightColor[8]`：rgb 颜色×强度，w Range（点光） |
| 84..99 | `mat4 ShadowMatrix`（相机相对位置 → 阴影正交裁剪） |
| 100..103 | `ShadowParams`：x 启用，y 深度偏移，z 投射阴影的光源下标，w 贴图 texel |
| 104..107 | `DepthInfo`：x 远裁剪面（线性深度归一化），y 阴影法线偏移（世界单位） |
| 108..123 | `mat4 InvViewProj`（重建位置用） |
| 124..127 | `ProjInfo`：x=M33，y=M43，z=far（线性 z → NDC z） |
| 128..131 | `ScreenInfo`：宽、高、1/宽、1/高 |
| 132..135 | `RenderInfo`：x 渲染视距，y 淡出距离 |
| 136..139 | `CameraFwd`：相机朝向（视线深度 = dot(pos, fwd)，淡出/SSAO/SSR 比较用） |

## 3. 光照与材质

- `ScopeMaterial`：Color / Texture / Unlit / Transparent / **Metallic / Roughness / NormalTexture / NormalStrength**。
- GBuffer 编码：`[0]` rgb = albedo，a = metallic；`[1]` rgb = 法线 0..1 编码，a = roughness（**0 = Unlit 哨兵**）；
  `[2]` rgb = 24 位打包视线深度，a = 反射率 `(1-roughness)×mix(0.45,1,metallic)`。
- 着色：GGX 法线分布 + Smith 几何项 + Schlick 菲涅尔，点光带半径衰减；法线贴图切线基用屏幕导数
  （G-Buffer pass 里做），不需要顶点切线；`Unlit`（法线为零）直接输出原色。
- 多光源：`Scope.Lights` 不存在 —— 光源是树里的 `ScopeLight` 节点；合并遍历收集前 8 盏
  （`Scope.MaxLights`）；无形光源时退回旧的 `LightDirection` 单方向光（强度 = 1 − 环境光）。

## 4. 阴影

- `ScopeLight.CastShadows` / `ShadowBias`：取第一个开阴影的方向光（点光阴影未做）。
- 阴影矩阵由 `ScopeGeometryComposer.ResolveShadowMatrix` 拟合：遍历时累积几何世界包围盒，
  沿光方向构光照基 + 正交投影（z→[0,1]），输出相机相对矩阵。
- 阴影 pass：3072² RGBA8，FS 输出 24 位打包深度（`ShadowVertexCode` 用 varying 传 clip.z，
  不依赖深度附件）；附 D24S8 深度做遮挡排序（否则后画的远物体覆盖先画的近物体）。
- 主 pass 采样：`SampleShadow` 3×3 PCF；采样前沿几何法线外推 `DepthInfo.y`（`ShadowNormalBias`）。
- `ScopeBatch.ShadowCaster`：不透明材质为 true（含视距淡出带），真透明材质为 false。

## 5. 3D Clip 与渲染视距

- 3D Clip：`ScopeContainer.ClipChildren/ClipSize/ClipBackFaces`，逐三角面按盒（6 平面）裁剪。
- 渲染视距：`ScopeView.RenderDistance` / `RenderDistanceFade`：顶点管线按「相机朝向深度」平面
  （视距 + 淡出距离）逐三角面截断；淡出由延迟光照按重建位置的视线深度输出
  `alpha = clamp((视距+淡出-深度)/淡出, 0, 1)` 的预乘颜色（与视距内同一条渲染路径，无接缝）。
- 相机自适应 far：`ScopeRenderer.AutoFar`（默认 true）每帧按「相机到几何包围盒最远角 × 1.15 + 10，
  下限 100」决定投影 far（不改用户相机属性）；开启渲染视距时再取 `min(far, 视距+淡出)`。

## 6. 后处理（全部在还原 pass）

- `ToneMappingEnabled`（默认 true）/ `Exposure`：ACES（Narkowicz 拟合）。
- `FogEnabled` / `FogStart` / `FogEnd` / `FogColor`：按场景深度线性混向雾色，背景不混。
- `VignetteEnabled` / `VignetteStrength` / `VignetteInner` / `VignetteOuter`：按屏幕中心距 smoothstep 压暗。
- `BloomEnabled` / `BloomThreshold` / `BloomIntensity`；`FlareEnabled` / `FlareThreshold` / `FlareIntensity`；
  `SsaoEnabled` / `SsaoRadius` / `SsaoBias` / `SsaoStrength` / `SsaoPower`；
  `SsrEnabled` / `SsrMaxDistance` / `SsrThickness` / `SsrIntensity`。

## 7. 显存与槽位

- 槽位 `Slots[]`：每槽只有直通 alpha 目标（`StraightTarget`）与 UBO/顶点缓冲/fence；**场景目标共享一份**
  （`gbufTarget` + `litTarget`），复用前由上一次提交的 `sceneFence` 门控（异步跳过 / 同步等待）。
- 1× 且无 RGSS → 单槽（省一份输出尺寸直通纹理）。
- `MemoryBudgetBytes`（默认 384 MiB）：按「共享场景目标 + 每槽直通目标」估算，超预算自动减槽位。
- 离屏目标尺寸按 64px 档量化；`renderSize` 取量化尺寸，保证各全屏 pass uv 一致。

## 8. 线程安全与修复要点

- UI 树与场景树由框架共享门保护（跨线程可安全读写 / 遍历 / 提交）；GPU 资源仍由设备所属线程操作；
  `ScopeScreen.HitTest` 只读不可变命中快照；
- 纹理/资源集缓存：分辨率变化时先释放引用旧目标的资源集再释放目标；`gbufFallbackSet` 常驻不重建；
- 深度/位置重建统一用**视线深度**（相机相对位置点乘相机朝向）：修复相机旋转后阴影/SSAO/SSR 失效；
- SSAO 深度偏移随 `(1 - N·V)` 增大压掠射自遮挡；SSAO/SSR 的投影参数来自 `GetProjectionD`
  而不是 VP 的 M33/M43。
