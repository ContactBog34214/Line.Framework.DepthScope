# Camera

## Quick start

Every `Scope` owns a default `ScopeCamera`; a `ScopeView` may use it or an explicit
camera of its own.

```csharp
var scope = new Scope();
scope.Camera.Position = new Vector3d(0f, 0f, -520f);
scope.Camera.FieldOfView = 55f;

// A per-view camera:
var camera = new ScopeCamera
{
    Position = new Vector3d(200f, 0f, -300f),
    Rotation = new Vector3d(-10f, 25f, 0f),   // pitch, yaw, roll in degrees
};
var view = new ScopeView(device, rendererModule.ResourceLayout, scope, camera);
```

## Properties

| Property | Default | Meaning |
| --- | --- | --- |
| `Position` | `(0, 0, 0)` | World-space position (`DynamicValue<Vector3d>`) |
| `Rotation` | `(0, 0, 0)` | Euler degrees, applied X → Y → Z |
| `FieldOfView` | `60` | Vertical FOV in degrees, clamped to `1..179` |
| `Near` | `1` | Near plane, at least `0.001` |
| `Far` | `10000` | Far plane, kept greater than `Near` |
| `Forward` | `+Z` | World-space unit forward vector |
| `Version` | — | Incremented on every parameter change |

- Zero rotation looks along `+Z` (into the screen); `+X` is right and `+Y` is down.
- Rotation order matches `ScopeObject`: `(pitch, yaw, roll)` with yaw around Y
  and no unintended roll when yawing.
- The projection maps depth to `[0, 1]` and flips the world Y axis so NDC Y points
  up (framework UI convention).
- Aspect ratio comes from the viewport size passed to the projection helpers.

## Projection helpers

```csharp
// World → viewport pixels (top-left origin, y down); false if behind the camera.
if (camera.TryProject(viewportSize, worldPoint, out Vector2 pixel)) { ... }

// Viewport pixels → world-space ray (used by ScopeView.TryGetRay for picking).
if (camera.TryUnproject(pointer, viewportSize, out ScopeRay ray)) { ... }

Matrix4x4d vp = camera.GetViewProjectionD(viewportSize);
Matrix4x4d proj = camera.GetProjectionD(viewportSize);
Matrix4x4 projFloat = camera.GetCameraRelativeViewProjection(viewportSize);
```

`GetCameraRelativeViewProjection` omits camera translation: the vertex pipeline
subtracts the camera position in double precision before converting to float, which
keeps vertices stable at large world coordinates. See [Architecture](Architecture).

## Auto far plane

`ScopeRenderer.AutoFar` (default `true`) expands the projection far plane each frame
to fit the scene bounds: farthest corner from the camera × 1.15 + 10, minimum 100.
The user camera's `Far` property is not modified. When render distance is enabled,
the effective far plane is also clamped to `RenderDistance + RenderDistanceFade`.

## Next

- [Lights](Lights)
- [Rendering](Rendering)
