# Line.Framework.DepthScope

3D layer for [Line.Framework](https://github.com/ContactBog34214/-Line-Framework).

## Structure

| Project | Description |
|---|---|
| `Line.Framework.DepthScope` | Core: `Scope`, `ScopeContainer`, `ScopeObject`, `ScopeMeshObject`, `ScopeOBJ`, `ScopeMaterial`, camera, vertex writers, `ScopeView`, `ScopeRenderer` |
| `Line.Framework.DepthScope.Default` | Default implementations that depend on `Line.Framework.Default`: `ScreenScopeObject` |

## Dependencies

The framework NuGet packages are used by default. For local development, place this
repository next to the main framework repository; when `../Line.Framework/Line.Framework.csproj`
exists it is referenced as a project instead of a package.

## Build

```bash
dotnet build Line.Framework.DepthScope.sln
```
