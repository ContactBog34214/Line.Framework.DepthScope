# Clipping

## Quick start

Clipping is a property of `ScopeContainer`: the container clips its whole subtree
to a local axis-aligned box centred on the container origin.

```csharp
var cluster = new ScopeContainer
{
    Name = "Cluster",
    Position = new Vector3d(-150f, 105f, 125f),
    ClipChildren = new(true, false),
    ClipSize = new Vector3d(110f, 100f, 60f),   // ±55 × ±50 × ±30 around the origin
    ClipBackFaces = new(true, false),           // also draw the inner walls
    Children =
    [
        new ScopeBox { Size = new Vector3(46f, 46f, 46f), Position = new Vector3d(-45f, 0f, 0f) },
        new ScopeBox { Size = new Vector3(30f, 30f, 30f), Position = new Vector3d(45f, -10f, 20f) },
    ],
};
scope.AddChild(cluster);
```

- `ClipChildren`: enable clipping for the subtree. The default is `false`.
- `ClipSize`: local box extents (full size, not half extents). Any non-positive axis
  makes the clip region empty, so nothing in the subtree is drawn.
- `ClipBackFaces`: when enabled, clipped triangles are also emitted with reversed
  winding and reversed normals, so cut-open closed meshes show inner walls instead
  of holes. It only matters when `ClipChildren` is on and the region is non-empty.

## Semantics

- The clip box is local to the container and transforms with it; rotating the
  container rotates the clip box with it.
- Nested containers intersect their clip volumes: a child can only be more tightly
  clipped, never escape an ancestor clip.
- Clipping happens per triangle in the vertex pipeline: triangles fully outside are
  discarded, triangles crossing a plane are cut (Sutherland–Hodgman) with normals,
  vertex colours and UVs interpolated.
- Picking obeys clipping too: a hit point must lie inside the inherited clip volumes,
  so clipped-away pixels cannot be clicked.
- `ScopeContainer.LocalClipVolume` exposes the local clip volume; `ScopeClipVolume`
  can also be constructed from arbitrary planes:

```csharp
ScopeClipVolume box = ScopeClipVolume.FromBox(center, halfExtents);
ScopeClipVolume plane = ScopeClipVolume.FromPlane(new ScopeClipPlane(normal, offset));
ScopeClipVolume both = box.Intersect(plane);       // plane intersection
bool inside = both.Contains(worldPoint);           // default = no clipping
```

`default(ScopeClipVolume)` means "no clipping"; `ScopeClipVolume.Empty` means
"everything clipped" — the two are distinct.

## Render distance

`ScopeView.RenderDistance` clips geometry with a view-facing depth plane rather than
a box; `RenderDistanceFade` adds a fading band beyond the distance. See
[Rendering](Rendering).

## Cost

Clipping is CPU vertex work and only runs when a container actually has an active
clip volume. There is no stencil/scissor path in this layer.

## Next

- [Rendering](Rendering)
- [Input](Input)
