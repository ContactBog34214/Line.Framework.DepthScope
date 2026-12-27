# Rendering

## Quick start

`ScopeView` is a `UIContainer` that renders a `Scope` from a camera into an
offscreen texture and composites the result into the UI as a quad.

```csharp
var view = new ScopeView(
    device: gpuModule.Device,
    quadLayout: rendererModule.ResourceLayout,
    scope: scope,
    camera: null,              // null = scope.Camera
    bufferCount: 2,            // offscreen slots, minimum 1
    immediateMode: false       // true = present in the same frame
)
{
    Name = "ScopeView",
    Position = new Coord2(Vector2.Zero, Vector2.Zero),
    Size = new Coord2(Vector2.Zero, Vector2.One),   // fill the UI root
    TouchMode = TouchMode.All,
    ResolutionScale = 1f,
    RGSS = false,
    RenderDistance = 0f,        // 0 = unlimited
    RenderDistanceFade = 0f,    // 0 = hard clip
    AsyncRender = true,
    Continuous = false,
};
root.AddChild(view);
```

- The output background is transparent (cleared to transparent black). Add a
  `UIBox` or other UI behind the view for a solid background.
- The viewport renders according to its final pixel size: scaling the UI re-renders
  the scene at the new resolution rather than stretching a low-resolution image.
- Target dimensions are quantised in 64-pixel steps so scale animations do not
  recreate textures every frame.
- The `Scope` is data only; the same `Scope` can be rendered by several
  `ScopeView`s (each with its own camera and targets), as the axis gizmo in the
  example does.

## Re-render triggers

`ScopeView` re-renders when any of these changes:

- `scope.Version` (any object/material/camera property change, `Scope.Invalidate()`),
- `camera.Version`,
- view pixel size, `ResolutionScale`, `RenderDistance`, `RenderDistanceFade`,
- the view's UI `Context`.

Set `Continuous = true` to re-render every frame (useful when animation is driven
from outside the scene). `AsyncRender = true` (default) does not block if the
previous submission has not completed; the last completed texture stays presented
until a slot is free.

## Useful properties

| Property | Meaning |
| --- | --- |
| `Scope` / `Camera` | Scene and camera to render (`Camera = null` uses `scope.Camera`) |
| `RenderDistance` | View-distance limit in world units (`<= 0` = unlimited), clipped per triangle by a plane perpendicular to the camera forward direction |
| `RenderDistanceFade` | Extra band beyond `RenderDistance` whose alpha fades from 1 to 0 |
| `ResolutionScale` | Supersampling factor `0.05..8` (long edge × factor, other edge keeps aspect) |
| `RGSS` | Rotated-grid 4-sample downsample; combines with any `ResolutionScale` |
| `AsyncRender` | Do not block for the previous submission (see `ScopeRenderer.Async`) |
| `Continuous` | Re-render every frame |
| `CursorPosition` | `DynamicValue<Coord2>` virtual cursor in locked-mouse mode; `null` = off |
| `ConnectScopeInput(...)` | Wire an `InputManager` to the scope input tree |
| `TryGetRay(uiPoint, out ray)` | Convert a UI point into a world ray through this view |
| `LastFrameRendered` / `LastVertexCount` | Diagnostics |

`ScopeView` connects to the input source with:

```csharp
view.ConnectScopeInput(
    inputModule.Input,
    ui.Scale,
    () => inputModule.Legacy.CursorPosition   // optional virtual pointer provider
);
```

See [Input](Input) for the handler side.

## Renderer settings

`ScopeView` constructs and owns a `ScopeRenderer`. Renderer-level settings live on
`ScopeRenderer` (defaults shown):

| Area | Settings and defaults |
| --- | --- |
| Tone mapping | `ToneMappingEnabled = true`, `Exposure = 1.0` (ACES, Narkowicz fit) |
| Fog | `FogEnabled = true`, `FogStart = 1200`, `FogEnd = 4000`, `FogColor = (0.06, 0.07, 0.10)` |
| Vignette | `VignetteEnabled = true`, `VignetteStrength = 0.35`, `VignetteInner = 0.55`, `VignetteOuter = 1.1` |
| Bloom | `BloomEnabled = true`, `BloomThreshold = 0.75`, `BloomIntensity = 0.6` |
| Lens flare | `FlareEnabled = true`, `FlareThreshold = 0.9`, `FlareIntensity = 1.0` |
| SSAO | `SsaoEnabled = true`, `SsaoRadius = 32`, `SsaoBias = 4`, `SsaoStrength = 0.7`, `SsaoPower = 1.5` |
| SSR | `SsrEnabled = true`, `SsrMaxDistance = 600`, `SsrThickness = 25`, `SsrIntensity = 0.8` |
| Camera | `AutoFar = true` |
| Shadows | `ShadowNormalBias = 2.0` |
| Memory | `MemoryBudgetBytes = 384 MiB`, `SlotCount` |

## Pass overview (`ScopeRenderer.Submit`)

```
0)   Shadow pass      directional light depth → 3072² shadow target
1)   G-Buffer pass    opaque geometry → albedo+metallic, normal+roughness, view depth+reflectivity
1.1) Deferred light   fullscreen G-Buffer lighting → PBR + 8 lights + 3×3 PCF shadows
                      + render-distance fade alpha (premultiplied)
1.2) Transparent      transparent materials forward-blended into the lit target
1.5) Bloom            1/4 resolution bright extract + separable blur
1.6) SSAO             half resolution, depth-reconstructed position/normal
1.7) SSR              half resolution, G-Buffer reflectivity, screen-space ray steps
1.8) Lens flare       1/4 resolution bright extract + mirrored ghosts/halo
2)   Resolve pass     downsample / RGSS, unpremultiply, SSAO ×, SSR +, Bloom / Flare,
                      fog, ACES tone map, vignette → straight alpha target for the UI quad
```

All fullscreen passes share the same quantised `renderSize` (`sceneW × sceneH`,
64-pixel steps); UV `0..1` covers the full texture.

## Render distance

`RenderDistance` clips triangles against a plane at `RenderDistance` along the
camera forward direction (view-space depth, the same metric as the far plane):

- triangles fully beyond the plane are dropped;
- triangles crossing it are cut with attribute interpolation;
- with `RenderDistanceFade > 0`, an additional band up to
  `RenderDistance + RenderDistanceFade` is kept and faded out by alpha in the
  deferred lighting pass, using the same render path so there is no seam.

## Memory and slots

- Each slot owns a straight-alpha target (`StraightTarget`), a UBO, vertex buffer
  and fence. The scene targets (`gbufTarget`, `litTarget`) are **shared** across
  slots and guarded by the previous submission's fence.
- `1×` rendering without `RGSS` uses a single slot to save one output-sized texture.
- `MemoryBudgetBytes` estimates shared scene targets plus one straight target per
  slot; over budget, slots are reduced (minimum 1).
- `SlotCountLimit` is 2.

## Diagnostics

```csharp
Log.Info($"rendered={view.LastFrameRendered} vertices={view.LastVertexCount}");
```

## Next

- [Clipping](Clipping) — container clip boxes.
- [UI Screen](UI-Screen) — 2D UI rendered inside the scene.
- [Architecture](Architecture) — how the passes fit together internally.
