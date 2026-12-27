# Thread Safety

DepthScope shares the framework synchronization gate (`FrameworkSync.Gate`) with
`Line.Framework`, so scene and UI state can be read or mutated from any thread
without corrupting collections or seeing torn values. Operations on shared state
are serialized by that reentrant gate.

## What is protected

- **Scene graph** — `Scope`, `ScopeContainer`, `ScopeObject`, `ScopeContext`,
  `ScopeCamera`, `ScopeMaterial` and `ScopeLight`.
- **Geometry pipeline** — `ScopeGeometryComposer`, `ScopeVertexSink`, object
  content caches and `ScopeObject.LocalVertices`.
- **Input** — `ScopeInputManager` (dispatch, tree parenting, pointer/ray state)
  and the default mouse/touch/keyboard handler state.
- **Default layer** — `ScopeRenderer`, `ScopeView`, `ScopeScreen`, `ScopeBox`,
  `ScopeBall`, `ScopeGrid`, `ScopeOBJ` and `ScopeMeshPart`.

## Guarantees and semantics

- **Snapshots** — `ScopeContainer.Children`, `Scope.Focus`,
  `ScopeGeometryComposer.Lights` / `OpaqueBatches` / `TransparentBatches` and
  `ScopeVertexSink.Span` return point-in-time snapshots. Iterating them while
  another thread mutates the scene is safe.
- **Immutable content** — `ScopeObject.EnsureContent` publishes a new content
  snapshot (vertices + local bounds); readers of `LocalVertices`, `LocalCenter`
  and bounds never observe a half-rebuilt mesh.
- **Serialized traversals** — `Scope.Layout()`, `Scope.TryPick` / `PickFrom`,
  `ScopeContainer.GetObjectAt`, `ScopeGeometryComposer.Compose`,
  `ScopeInputManager.Dispatch`, `ScopeView.Compose`, `ScopeScreen.Render` and
  `ScopeRenderer.Submit` / `Dispose` are serialized on the shared gate. Concurrent
  calls are safe and deterministic, but they do not run in parallel.
- **Per-call atomicity only** — a multi-call sequence (for example *pick then
  mutate the hit*) is not a transaction; take your own lock if the whole sequence
  must be all-or-nothing.
- **Callbacks** — focus callbacks (`WhenFocus`, `WhenFocusLost`), material
  `Changed`, input handlers and `DynamicValue.OnChange` run on the calling
  thread while the shared gate is held. Do not block inside them waiting for
  another thread that needs scene/UI state; post work to the render/application
  thread instead.

## Thread affinity and rendering

Managed scene/UI state is safe from any thread, but GPU/native work still has
ownership rules:

- `ScopeScreen.Render()` creates/releases offscreen render targets and calls
  `UIRendererModule.Render`; call it on the device/render thread.
- `ScopeView.Compose` / `ScopeRenderer.Submit` issue GPU commands and therefore
  belong on the render thread even though their state transitions are
  synchronized.
- `ScopeScreen.HitTest` remains a lock-protected read of the immutable hit
  snapshot built by `Render()`.
- Click focus still uses `UIRootContainer.RequestFocus`; consuming it at the start
  of the next `Render()` keeps focus dispatch deterministic.

## Next

- [Architecture](Architecture) — threading and pipeline overview.
- [Known Limitations](Known-Limitations) — full list of trade-offs and gaps.
