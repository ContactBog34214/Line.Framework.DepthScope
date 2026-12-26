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

The core library only contains the scene model and its contracts; default implementations
(renderer, view, primitive objects) live in the Default project.

## Dependencies

The framework NuGet packages are used by default. For local development, place this
repository next to the main framework repository; when `../Line.Framework/Line.Framework.csproj`
exists it is referenced as a project instead of a package.

## Build

```bash
dotnet build Line.Framework.DepthScope.sln
```
