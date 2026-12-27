# Line.Framework.DepthScope

3D layer for [Line.Framework](https://github.com/ContactBog34214/-Line-Framework).

## Structure

| Project | Namespace | Folder | Contents |
|---|---|---|---|
| `Line.Framework.DepthScope` (Core) | `Line.Framework.DepthScope.Scene` | `Scene/` | `Scope`, `ScopeContainer`, `ScopeObject`, `ScopeCamera` |
| | `Line.Framework.DepthScope.Materials` | `Materials/` | `ScopeMaterial` |
| | `Line.Framework.DepthScope.Graphics` | `Graphics/` | `ScopeVertex`, `IScopeVertexWriter`, `ScopeVertexSink` |
| `Line.Framework.DepthScope.Default` | `Line.Framework.DepthScope.Objects` | `Objects/` | `ScopeBox`, `ScopeBall`, `ScopeGrid`, `ScopeOBJ`, `ScopeMeshPart` |
| | `Line.Framework.DepthScope.Rendering` | `Rendering/` | `ScopeRenderer` |
| | `Line.Framework.DepthScope.UIWidgets` | `UIWidgets/` | `ScopeView` |
| | `Line.Framework.DepthScope.Input` | `Input/` | `ScopeMouseHandler`, `ScopeTouchHandler`, `ScopeKeyboardHandler`, `ScopeScreen*` 转发处理器 |
| `Line.Framework.DepthScope` (Core) | `Line.Framework.DepthScope.Input` | `Input/` | `ScopeInputManager`, `ScopeInputContext` |
| | `Line.Framework.DepthScope.Materials` | `Materials/` | `ScopeMaterial` |

The core library only contains the scene model and its contracts; default implementations
(renderer, view, primitive objects) live in the Default project.

## Docs

- [Wiki](wiki/Home.md) — 英文 Wiki（与 framework Wiki 同风格，可直接作为 GitHub Wiki 页面源）
- [docs/architecture.md](docs/architecture.md) — 架构：分层、场景树、布局/顶点管线、3D Clip、拾取与输入
- [docs/rendering.md](docs/rendering.md) — 渲染管线：延迟渲染、光照、阴影、后处理、渲染视距、显存

## Dependencies

The framework NuGet packages are used by default. For local development, place this
repository next to the main framework repository; when `../Line.Framework/Line.Framework.csproj`
exists it is referenced as a project instead of a package.

## Build

```bash
dotnet build Line.Framework.DepthScope.sln
```
