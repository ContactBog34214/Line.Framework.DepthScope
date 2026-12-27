# Architecture

This page describes how DepthScope is put together: project layering, the scene
model, the two pipelines (layout and vertex), the renderer internals and the
threading model.

## Project layering

| Assembly | Responsibilities | Does not contain |
| --- | --- | --- |
| `Line.Framework.DepthScope` (Core) | Scene model (`Scope`, `ScopeContainer`, `ScopeObject`, `ScopeCamera`, `ScopeLight`), `ScopeMaterial`, vertex stream contracts (`IScopeVertexWriter`, `ScopeVertex`, `ScopeVertexSink`), clipping and picking algorithms (`ScopeClipVolume`, `ScopeVertexClipper`), geometry composition (`ScopeGeometryComposer`), input manager (`ScopeInputManager`, `ScopeInputContext`) | GPU resources, concrete geometry, default handlers |
| `Line.Framework.DepthScope.Default` | `ScopeRenderer`, `ScopeView`, geometric objects (`ScopeBox`, `ScopeBall`, `ScopeGrid`, `ScopeOBJ`, `ScopeMeshPart`, `ScopeScreen`), input handlers | — |

The split mirrors `Line.Framework` / `Line.Framework.Default`: the core is plain
data and contracts; the default project supplies the GPU implementation and
widgets.

## Coordinate system

- `+X` right, `+Y` down, `+Z` into the screen (right-handed, camera looks along `+Z`).
- One root-space unit equals one UI offset.
- Local transform: `M = S × Rz × Ry × Rx × T` (row vectors); Euler rotation order
  `X → Y → Z`.
- All internal math is `double` (`Vector3d`, `Matrix4x4d`).
- Conversion to float happens at the GPU boundary with **camera-relative rendering**:
  the composer subtracts the camera position in double precision before casting to
  `float`, avoiding precision jitter at large world coordinates.

## Scene tree

```
ScopeObject (abstract: Position / Rotation / Scale / Visible / Opacity / Material)
 ├─ ScopeContainer (only node with children; ClipChildren / ClipSize / ClipBackFaces;
 │   │               UpdateLayout recursion)
 │   └─ Scope (root: Camera, LightDirection / AmbientLight, Focus chain,
 │             HitTestFilter, Layout(), PickFrom())
 ├─ ScopeLight (Directional / Point; Color / Intensity / Range / Direction,
 │              CastShadows / ShadowBias)
 ├─ ScopeCamera (Position / Rotation / FOV / Near / Far; project / unproject)
 └─ Default geometry: ScopeBox / ScopeBall / ScopeGrid / ScopeOBJ / ScopeMeshPart / ScopeScreen
```

- Leaves produce **local-space** vertices through
  `BuildContent(IScopeVertexWriter, ScopeBuildContext)`, cached by content version.
- `ScopeGeometryComposer` (Core) is the vertex pipeline: it merges traversal,
  collects lights and performs world transforms and clipping.
- `ScopeRenderer` (Default) is the GPU side: it consumes the merged result, builds
  targets/pipelines and submits work.

## Layout and vertex pipelines

**Layout pipeline**: `Scope.Layout()` → recursive `UpdateLayout(parentWorld)` refreshes
every node's `WorldMatrix` (double precision) and caches it. The vertex pipeline,
shadow fitting and picking only read this cache.

**Vertex pipeline**: `ScopeGeometryComposer.Compose(scope, camera, context, renderDistance, fade)`:

1. `scope.Layout()`
2. Walk the tree:
   - `ScopeLight` → collected into the light table (point position = world matrix
     translation minus camera position; directional direction transformed by the
     normal matrix);
   - geometry: local vertices → double-precision world transform → camera-relative
     float;
   - container 3D clip (`ClipChildren` / `ClipSize`, plane intersection) removes or
     clips per triangle (`ScopeVertexClipper`);
   - render distance: triangles beyond the view-forward depth plane
     (`RenderDistance + RenderDistanceFade`) are clipped; the fade band's alpha is
     computed in deferred lighting from reconstructed depth (see [Rendering](Rendering));
   - material colour / opacity baked into vertex colour; material parameters
     (metallic / roughness / normal strength) recorded;
   - split into opaque / transparent batches by material/texture; transparent batches
     sorted far-to-near by distance to the camera;
3. Outputs an `Arena` vertex stream + `OpaqueBatches` / `TransparentBatches` +
   `ShadowMatrix` (orthographic projection fitted to the scene bounds);
4. `Visible = false` skips the whole subtree; each batch carries `ShadowCaster`
   (transparent materials do not cast shadows).

## Clipping

- `ScopeContainer.ClipChildren = true` + `ClipSize` (local axis-aligned box centred
  on the origin) clips the subtree.
- `ClipBackFaces` emits inner walls (reverse winding + reversed normals) after a
  clip cut.
- Nested containers intersect plane sets.
- Picking obeys the same clip volumes.
- Implementation: `ScopeClipVolume` (convex plane intersection) +
  `ScopeVertexClipper` (per-triangle Sutherland–Hodgman with attribute interpolation).

## Picking and input chain

- `Scope.TryPick(ray)` = `PickFrom(this, ray, +∞)`;
  `ScopeContainer.GetObjectAt(origin, direction, distance, out hit)` is the 3D
  `GetWidgetAt` (subtree recursion, max distance, clip/`HitTest`/`HitTestFilter`).
- `ScopeObject.HitTest(in ScopeHit)` is a virtual extra check for candidates
  (`ScopeScreen` rejects points with no UI widget).
- Input mirrors the UI chain: `ScopeInputManager` ↔ `UIInputManager`;
  `ScopeMouseHandler` / `ScopeTouchHandler` / `ScopeKeyboardHandler` derive from the
  framework device handlers; the focus chain (`Scope.Focus`, union diff dispatch)
  gates keyboard input; pointer rays come from `ScopeView.TryGetRay`.
- `ScopeScreen` maps hit UV × screen resolution → inner UI pixels;
  `ScopeScreenMouseHandler` / `TouchHandler` / `KeyboardHandler` forward events to
  the inner `UIRootContainer`; wheel input uses `ScopeScreenInputRoot` to map
  `CursorPosition` into screen pixel space.

## Renderer internals

Pass order (`ScopeRenderer.Submit`):

```
0)   Shadow pass      directional depth → 3072² target (24-bit packed depth in RGBA8,
                      D24 depth for occlusion ordering)
1)   G-Buffer pass    opaque geometry → gbufTarget ([0] albedo+metallic,
                      [1] normal+roughness, [2] view depth+reflectivity) + hardware depth
1.1) Deferred light   fullscreen G-Buffer + frame UBO → litTarget (PBR + lights
                      + 3×3 PCF + render-distance fade alpha, premultiplied)
1.2) Transparent      transparent materials forward-blended into litTarget;
                      no depth attachment, manual G-Buffer depth sampling for discard
1.5) Bloom            1/4 resolution bright extract + H/V Gaussian blur
1.6) SSAO             half resolution: normal/position reconstructed from depth,
                      hemisphere sampling, range falloff, grazing fade, blur
1.7) SSR              half resolution: reflectivity from G-Buffer alpha, 28+ screen
                      space ray steps with traversal/bisection refinement, blur
1.8) Lens flare       1/4 resolution luminance extract (Rec.709), mirrored ghosts +
                      soft halo
2)   Resolve pass     downsample / RGSS, unpremultiply, SSAO multiply, SSR add,
                      bloom/flare, fog, ACES tone mapping, vignette → straight alpha
                      target (sampled by the UI quad)
```

Frame UBO size is 560 bytes: `mat4 ViewProj`, `AmbientInfo`, `LightPos[8]`,
`LightColor[8]`, `mat4 ShadowMatrix`, `ShadowParams`, `DepthInfo`, `mat4 InvViewProj`,
`ProjInfo`, `ScreenInfo`, `RenderInfo` (render distance + fade), `CameraFwd`.
Linear depth stored in the G-Buffer is **view-space depth**
(`dot(cameraRelativePosition, cameraForward) / far`), which fixes shadows/SSAO/SSR
after camera rotation.

G-Buffer encoding:

- `[0]` rgb = albedo, a = metallic;
- `[1]` rgb = encoded normal (`0..1`), a = roughness (`0` is the `Unlit` sentinel);
- `[2]` rgb = 24-bit packed view depth, a = reflectivity
  `(1 - roughness) × mix(0.45, 1, metallic)`.

Lighting: GGX normal distribution + Smith geometry + Schlick Fresnel; point lights
attenuate with radius; normal map tangent basis from screen derivatives in the
G-Buffer pass; `Unlit` outputs raw colour; up to 8 lights; fallback to the legacy
`Scope.LightDirection` when no `ScopeLight` exists.

Shadow matrix: `ScopeGeometryComposer.ResolveShadowMatrix` fits an orthographic
projection along the light direction to the geometry world bounds and outputs a
camera-relative matrix. Sampling uses `ShadowNormalBias` along the geometric normal.

## Threading and focus

- Scene/UI managed state is protected by the framework shared gate
  (`FrameworkSync.Gate`): tree mutations, property setters/getters, content
  caches, `Layout`, `TryPick`, `ScopeGeometryComposer.Compose`,
  `ScopeInputManager.Dispatch`, `ScopeView.Compose`, `ScopeScreen.Render` and
  `ScopeRenderer.Submit`/`Dispose` can be called from any thread and serialize on
  the gate. See [Thread Safety](Thread-Safety).
- Public collection getters (`Children`, `Focus`, `Lights`, batches, vertex
  spans) return point-in-time snapshots; scene content is published as immutable
  snapshots, so readers never see a half-rebuilt mesh.
- GPU resources still belong to the device/render thread: `ScopeView.Compose` /
  `ScopeRenderer.Submit` issue GPU commands and `ScopeScreen.Render` creates
  offscreen targets, so those entry points should stay on the render thread.
- `ScopeScreen.HitTest` reads the immutable hit snapshot built at the end of
  `Render()` (the access itself is also synchronized).
- Click focus uses the `UIRootContainer.RequestFocus` queue; inner UI focus
  clearing after focus loss is deferred to the start of `Render()`.
- `WhenFocusLost` clears the `ScopeScreen` inner UI position focus →
  `UIInput.FocusedInput` is cleared → the `UIModule` turns off window text
  input/IME on the next frame.

## Memory and slots

- `Slots[]`: each slot has a straight-alpha target, UBO, vertex buffer and fence.
- Scene targets (`gbufTarget` + `litTarget`) are shared across slots; reuse is
  gated by the previous submission's `sceneFence` (async skip / sync wait).
- 1× without RGSS uses one slot to save an extra output-sized straight texture.
- `MemoryBudgetBytes` estimates shared scene targets + per-slot straight target;
  over budget, slot count is reduced.
- Offscreen target sizes are quantised to 64-pixel steps; the resolve stage uses
  the quantised render size so all fullscreen pass UVs match.
- Texture/resource-set caches: on resolution change, resource sets referencing old
  targets are released before the targets; `gbufFallbackSet` is persistent.
- Projection parameters for SSAO/SSR come from `GetProjectionD` (M33/M43), not from
  the view-projection matrix.

## Source map

| Area | Files |
| --- | --- |
| Scene | `Line.Framework.DepthScope/Scene/*.cs` |
| Materials | `Line.Framework.DepthScope/Materials/ScopeMaterial.cs` |
| Vertex contracts / clipping | `Line.Framework.DepthScope/Graphics/*.cs` |
| Input manager | `Line.Framework.DepthScope/Input/*.cs` |
| Renderer | `Line.Framework.DepthScope.Default/Rendering/ScopeRenderer.cs` |
| View widget | `Line.Framework.DepthScope.Default/UIWidgets/ScopeView.cs` |
| Objects | `Line.Framework.DepthScope.Default/Objects/*.cs` |
| Input handlers | `Line.Framework.DepthScope.Default/Input/*.cs` |

## Next

- [Known Limitations](Known-Limitations)
