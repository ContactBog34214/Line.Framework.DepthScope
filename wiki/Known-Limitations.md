# Known Limitations

## Scene and objects

- Scene mutations are guarded by the framework synchronization gate: per-object
  getters return snapshots and traversals (`Layout`, `TryPick`, `Compose`,
  `ScopeRenderer.Submit`) are serialized, so they can be called from any thread.
  This trades some parallelism for deterministic correctness.
- Transform supports translation, Euler rotation and scale only (no shear); Euler
  order is fixed to `X → Y → Z`.
- Default picking uses the local AABB derived from cached vertices. That is exact
  for `ScopeBox`, but approximate for spheres, OBJ meshes and other shapes unless
  `TryPick` is overridden (`ScopeScreen` overrides it).
- `Scope.LightDirection` is only a fallback when the scene has no `ScopeLight`
  nodes.

## Lighting and shadows

- `Scope.MaxLights = 8`; lights beyond the first 8 in traversal order are ignored.
- Only one directional light casts shadows (the first visible `CastShadows`
  directional light). Point-light shadows are not implemented.
- Shadow depth is 24-bit packed in an RGBA8 target at 3072×3072; shadow caster
  selection and fitting are recomputed from scene bounds every submission.
- Normal mapping uses screen derivatives for the tangent basis; there are no
  vertex tangents.

## Rendering

- Post-processing switches and parameters (`BloomEnabled`, `Exposure`, `Fog*`,
  `Vignette*`, `Ssao*`, `Ssr*`, `Flare*`, `ShadowNormalBias`, `AutoFar`,
  `MemoryBudgetBytes`) live on `ScopeRenderer`. `ScopeView` owns its renderer
  internally and does not currently expose forwarding properties for them.
- `SlotCountLimit` is 2; scene targets are shared between slots, so submissions are
  serialized on the shared scene fence (async mode skips a submission while the
  previous one is still in flight and keeps presenting the last completed texture).
- When `MemoryBudgetBytes` is exceeded, slot count is reduced automatically
  (minimum 1).
- Offscreen target sizes are quantised in 64-pixel steps; very small views are
  clamped to at least 1 pixel.
- Transparent sorting is per batch/object distance (back-to-front), not per pixel;
  overlapping transparent geometry inside one batch can sort incorrectly.
- Render distance clips against a plane perpendicular to the camera forward
  direction (not a sphere). The fade band is rendered with the opaque path and
  alpha, not a separate transparency pass.
- Node-based clipping is an axis-aligned box in container local space; there is no
  public API to assign arbitrary clip planes to a `ScopeContainer` (the internal
  `ScopeClipVolume` supports planes).
- Clipping is CPU vertex clipping (Sutherland–Hodgman); there is no scissor or
  stencil path.

## Input

- Automatic click-to-focus is triggered by mouse-button down on the root
  `ScopeInputManager`; touch/pen clients should call `Scope.FocusAt` /
  `Scope.SetFocusPosition` to move keyboard focus.
- Position focus holds at most one `ScopeObject` at a time (plus the persistent
  focus set). There is no hover-only focus event beyond mouse/touch handlers.
- Locked-mouse look relies on the framework's relative-mouse mode and
  `ScopeView.CursorPosition`; synthetic tests may need `--noRelativeMouse` in the
  framework sample.
- Multi-finger gestures and pinch zoom are not implemented at the Scope layer;
  per-finger touch handlers exist.

## UI screens

- `ScopeScreen.Render()` must be called on the render thread before the main UI
  composes; updating the inner UI does not bump `Scope.Version` by itself, so the
  host must invalidate the scope or animate some scene property.
- If neither `Scope.BoundContext` nor a rendering view's UI context is available,
  `Render()` skips rendering until a context appears.
- Inner UI hit testing uses a grid-sampled snapshot generated during `Render()`;
  it is an approximation of the inner widget hit test and may be stale until the
  next render.
- `EnableInput(null)` still forwards pointer and text input, but modifier keys,
  clipboard access and some key chords inside `UIInput` are unavailable; pass the
  framework input root (`InputModule.Legacy`) to enable them.
- `ScopeScreen` resolution is derived from the host view's pixel size and the
  screen's world aspect ratio; there is no independent per-screen resolution
  setting.

## Platform and verification

- Rendering depends on the framework graphics backends (SDL3 GPU / Veldrid /
  virtual GPU); DepthScope has no backend of its own.
- No automated test suite is present; verification is done through the `Example`
  application (`dotnet run --project Example`).
