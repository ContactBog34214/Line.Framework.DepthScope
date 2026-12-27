# Scene Graph

## Quick start

A `Scope` is the root of a tree of `ScopeObject`s. `ScopeContainer` is the only
node that can own children; `Scope` itself is a `ScopeContainer` fixed at the world
origin.

```csharp
var scope = new Scope();

var group = new ScopeContainer
{
    Name = "Cluster",
    Position = new Vector3d(-150f, 105f, 125f),
    Material = new ScopeMaterial { Color = new RgbaFloat(0.35f, 0.85f, 0.95f, 1f) },
    Children =
    [
        new ScopeBox
        {
            Name = "A",
            Size = new Vector3(46f, 46f, 46f),
            Position = new Vector3d(-45f, 0f, 0f),
        },
        new ScopeBall
        {
            Name = "B",
            Radius = 22f,
            Position = new Vector3d(0f, -46f, 0f),
            Material = new ScopeMaterial { Color = new RgbaFloat(1f, 0.8f, 0.3f, 1f) },
        },
    ],
};
scope.AddChild(group);
```

## ScopeObject

| Property | Meaning |
| --- | --- |
| `Name` | Debug / lookup name |
| `Parent` | Owning container (`null` when not attached) |
| `RootScope` | Nearest `Scope` ancestor |
| `Position` | Local position relative to the parent origin |
| `Rotation` | Euler degrees, applied X → Y → Z |
| `Scale` | Local scale, applies to geometry and child positions |
| `Visible` | Invisible subtrees are skipped (rendering and picking) |
| `Opacity` | Multiplied down the parent chain and baked into vertex alpha |
| `Material` | `null` means inherit from the parent, finally opaque white |
| `Input` | Lazily-created `ScopeInputManager` (see [Input](Input)) |
| `WorldMatrix` | Cached world matrix refreshed by layout |

- `Position`, `Rotation`, `Scale`, `Visible`, `Opacity` and material values are
  `DynamicValue<T>`: assign a value (`obj.Position = ...`), call `SetValue`, or bind
  a lambda (`obj.Position = new DynamicValue<Vector3d>(() => ...)`).
- Rotation order is fixed `X → Y → Z`: `(pitch, yaw, 0)` behaves like a first-person
  camera (yaw does not introduce roll).
- Local matrix is `M = S × Rz × Ry × Rx × T` (row-vector convention).
- Opacity is multiplied along the parent chain at compose time.

## Layout pipeline

`Scope.Layout()` walks the tree and refreshes every `WorldMatrix` (double precision).
The vertex pipeline and picking both call it before reading cached matrices.

```csharp
scope.Layout();
Matrix4x4d world = box.WorldMatrix;
```

## Content caching and change notification

Leaf objects produce **local-space** vertices in `BuildContent(IScopeVertexWriter, ScopeBuildContext)`.
The result is cached and rebuilt only when:

- `ContentVersion` changes (`InvalidateContent()`), or
- `BuildContext` changes and the object overrides `DependsOnBuildContext => true`.

Any change to a property or to a referenced `ScopeMaterial` calls `NotifyChanged()`,
bubbles to the root `Scope` and increments `Scope.Version`; `ScopeView` re-renders
when the version changes. Call `scope.Invalidate()` when external data changed and
the scene must re-render without touching a property.

Material and opacity changes do not invalidate local vertex content; they are applied
during composition, so fades and colour animations are cheap.

## Context

Every `ScopeContainer` owns a `ScopeContext`: a type-keyed value store inherited by
its subtree.

```csharp
container.Context.Set<IResourceProvider>(resourceManager);
IResourceProvider provider = container.Context.Get<IResourceProvider>();
container.Context.Remove<IResourceProvider>();
```

Capability lookup (`ScopeObject.TryGetCapability<T>`) checks in order:

1. the container `ScopeContext` chain, walking up to the root `Scope`;
2. `Scope.BoundContext` (an explicitly bound UI context, see below);
3. the rendering View's UI context (`ScopeBuildContext.ViewContext`) — only when
   the Scope has no bound context.

`Scope` is data and can be rendered by multiple `ScopeView`s with different contexts.
Bind one explicitly when the scene must always use a fixed context:

```csharp
scope.BindContext(ui.Root.Context);   // binding has priority over the View context
scope.UnbindContext();                // fall back to the View context
```

When no context provides a capability, `TryGetCapability` warns once per capability
type and returns `false`; the object decides whether to skip rendering.

## Visibility and picking

- An object with `Visible = false` is skipped for both rendering and picking.
- `Scope.TryPick(ray, out hit)` casts a world-space ray against the whole visible tree.
- `ScopeContainer.GetObjectAt(origin, direction, distance, out hit)` is the 3D
  counterpart of `UIContainer.GetWidgetAt` and restricts picking to one subtree.
- `HitTestFilter` (on `Scope`) and `ScopeObject.HitTest` add candidate rejection rules.
  See [Input](Input).

## Threading

Scene object properties, contexts, tree mutation, layout and picking are
synchronized by the framework shared gate, and collection/content reads return
snapshots — see [Thread Safety](Thread-Safety). GPU presentation still belongs on
the render thread.

## Next

- [Objects](Objects) — built-in geometry and custom objects.
- [Materials](Materials) — PBR material parameters.
- [Clipping](Clipping) — 3D clip boxes.
