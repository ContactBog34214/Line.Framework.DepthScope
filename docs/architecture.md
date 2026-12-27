# 架构说明

状态：**已落地**（2026-12-27，PR #14 之后）。
本文档说明 DepthScope 的分层、场景树、两条管线（布局 / 顶点）与输入链，对应代码在
`Line.Framework.DepthScope`（Core）与 `Line.Framework.DepthScope.Default`（默认实现）。

## 1. 分层（对齐 Line.Framework）

| 程序集 | 职责 | 不包含 |
|---|---|---|
| `Line.Framework.DepthScope`（Core） | 场景模型、材质、顶点流契约、裁剪/拾取算法、输入管理器 | GPU 资源、具体几何体、默认处理器 |
| `Line.Framework.DepthScope.Default` | `ScopeRenderer` / `ScopeView` / 几何体 / 屏幕 / 输入处理器 | — |

坐标约定：`+X 右、+Y 下、+Z 朝屏幕里`（右手系，相机沿 +Z 看）；根空间 1 单位 = 1 UI offset；
三向旋转 `X → Y → Z`（先俯仰后转向，无滚侧）；局部变换 `M = S × Rz × Ry × Rx × T`；
Scope 内部坐标全部用 `double`（`Vector3d` / `Matrix4x4d`），到 GPU 边界才转 float，并做
**相机相对渲染**（先减相机位置再转 float）避免大坐标抖动。

## 2. 场景树

```
ScopeObject（抽象：Position/Rotation/Scale/Visible/Opacity/Material …）
 ├─ ScopeContainer（唯一能挂 Children：Children、ClipChildren/ClipSize/ClipBackFaces、UpdateLayout 递归）
 │   └─ Scope（根：Camera、LightDirection/AmbientLight、Focus 焦点链、HitTestFilter、Layout/PickFrom）
 ├─ ScopeLight（光源节点：Directional/Point、Color/Intensity/Range/Direction、CastShadows/ShadowBias）
 ├─ ScopeCamera（Position/Rotation/FOV/Near/Far、投影与反投影）
 └─ Default 的几何体：ScopeBox / ScopeBall / ScopeGrid / ScopeOBJ / ScopeMeshPart / ScopeScreen
```

- 叶子的 `BuildContent(IScopeVertexWriter, ScopeBuildContext)` 只产出**本地空间**顶点，按内容版本号缓存。
- `ScopeGeometryComposer`（Core）是**顶点管线**：合并遍历时收集光源、做世界变换与裁剪。
- `ScopeRenderer`（Default）是 GPU 侧：消费合并结果、建目标/管线、提交。

## 3. 布局管线与顶点管线

**布局管线** `Scope.Layout()` → 递归 `UpdateLayout(parentWorld)`，把每个节点的 `WorldMatrix`
（双精度）刷新一遍并缓存。顶点管线、阴影拟合、拾取只读这份缓存。

**顶点管线** `ScopeGeometryComposer.Compose(scope, camera, context, renderDistance, fade)`：

1. `scope.Layout()`
2. 沿树：
   - `ScopeLight` → 收进光源表（点光位置 = 世界矩阵平移 − 相机位置；方向光 = 方向经法线变换）；
   - 几何：本地顶点 → 双精度世界变换 → 相机相对 float；
   - 容器 3D Clip（`ClipChildren`/`ClipSize`，平面交集）逐三角面删/截（`ScopeVertexClipper`）；
   - 渲染视距：沿相机朝向的深度超过 `RenderDistance` 的三角面按「视距 + 淡出距离」平面截断，
     淡出由延迟光照按重建深度输出 alpha（见 rendering.md）；
   - 材质色 / 不透明度烘进顶点色，记录材质参数（金属度/粗糙度/法线强度）；
   - 按（材质/贴图）分不透明 / 透明批次；透明段按到相机距离从远到近排序；
3. 产出 `Arena`（顶点流）+ `OpaqueBatches` / `TransparentBatches` + 阴影矩阵（场景包围盒拟合正交投影）。
4. 可见性 `Visible=false` 跳过整棵子树；每批带 `ShadowCaster` 标记（透明材质不投影）。

## 4. 裁剪（3D Clip）

- `ScopeContainer.ClipChildren = true` + `ClipSize`（本地轴对齐盒，原点居中）：子树裁到盒内（剔除/截断）；
- `ClipBackFaces`：被剪开后露出的内壁以反向绕序 + 反向法线再写一份；
- 多层容器嵌套 → 平面交集；拾取同样遵守裁剪（`clip.Contains(worldPoint)`）；
- 实现：`ScopeClipVolume`（凸体，平面交集）+ `ScopeVertexClipper`（三角形 Sutherland–Hodgman，属性插值）。

## 5. 拾取与输入

- `Scope.TryPick(ray)` = `PickFrom(this, ray, +∞)`；`ScopeContainer.GetObjectAt(origin, direction, distance, out hit)`
  是 3D 版 `GetWidgetAt`（子树递归、最大距离、遵守裁剪/对象 `HitTest`/`Scope.HitTestFilter`）。
- `ScopeObject.HitTest(in ScopeHit)` 虚方法：候选命中补充判定（`ScopeScreen` 用来排除「点上没 UI 控件」）。
- 输入链与 UI 同构：`ScopeInputManager` ↔ `UIInputManager`；`ScopeMouseHandler`/`ScopeTouchHandler`/
  `ScopeKeyboardHandler` 继承框架设备处理器；焦点链（`Scope.Focus`，并集差异派发）门控键盘；
  指针射线由 `ScopeView.TryGetRay` 提供（UI 指针 → 世界射线）。
- `ScopeScreen`：命中 UV × 屏幕分辨率 → 内部 UI 像素坐标；`ScopeScreenMouseHandler/TouchHandler/KeyboardHandler`
  转发进内部 `UIRootContainer`；滚轮用 `ScopeScreenInputRoot` 把 `CursorPosition` 映射到屏内像素空间。

## 6. 线程与焦点

- 场景 / UI 受管状态由框架共享门（`FrameworkSync.Gate`）保护：树增删、属性读写、内容缓存、
  `Layout`、`TryPick`、`ScopeGeometryComposer.Compose`、`ScopeInputManager.Dispatch`、
  `ScopeView.Compose`、`ScopeScreen.Render`、`ScopeRenderer.Submit`/`Dispose` 可跨线程调用并在门上串行；
  集合读取返回快照，内容缓存以不可变快照发布。
- GPU 资源仍归设备/渲染线程：`ScopeView.Compose`/`ScopeRenderer.Submit` 发 GPU 命令，
  `ScopeScreen.Render` 创建离屏目标，这些入口仍需在渲染线程调用（详见 wiki Thread Safety）。
- `ScopeScreen.HitTest` 读渲染线程在 `Render()` 末尾生成的不可变命中快照；
- 点击聚焦用 `UIRootContainer.RequestFocus`（线程安全队列），失焦清内部 UI 焦点延迟到 `Render()` 开头。
- 焦点丢失（`WhenFocusLost`）清空 `ScopeScreen` 内部 UI 位置焦点 → `UIInput.FocusedInput` 清空 →
  `UIModule` 下帧关掉窗口文本输入（输入法）。
