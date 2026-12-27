# Lights

## Quick start

Lights are ordinary `ScopeObject` nodes: add them to the scene tree like geometry.
They inherit world transforms from their container.

```csharp
var sun = new ScopeLight
{
    Type = ScopeLightType.Directional,
    Direction = new Vector3d(0.3d, -0.7d, -0.5d),   // direction *towards* the light
    Color = new RgbaFloat(1f, 0.96f, 0.9f, 1f),
    Intensity = 0.7f,
    CastShadows = new(true, false),
    ShadowBias = new(0.002f),
};
scope.AddChild(sun);

var lamp = new ScopeLight
{
    Type = ScopeLightType.Point,
    Position = new Vector3d(-180d, 40d, -140d),
    Color = new RgbaFloat(1f, 0.55f, 0.25f, 1f),
    Intensity = 4f,
    Range = 420f,
};
scope.AddChild(lamp);
```

## ScopeLight

| Property | Meaning |
| --- | --- |
| `Type` | `Directional` or `Point` |
| `Color` | `DynamicValue<RgbaFloat>`, multiplied by `Intensity` |
| `Intensity` | Light strength |
| `Direction` | Directional only, local space, **towards the light**; transformed by the node's world matrix and normalized |
| `Range` | Point only; attenuation reaches zero at this distance |
| `CastShadows` | Directional only; enables the shadow map for the first shadow-casting directional light |
| `ShadowBias` | Orthographic depth bias in `0..1` space (default `0.003`) |

- Multiple lights: the composer collects up to `Scope.MaxLights` (`8`) lights in
  traversal order; invisible lights are skipped.
- A point light's position is the node's world-space origin.
- When the tree contains no `ScopeLight`, rendering falls back to the scene-wide
  `Scope.LightDirection` and `Scope.AmbientLight` (single directional light;
  intensity is `1 - AmbientLight`).
- `Scope.AmbientLight` (`0..1`, default `0.35`) is always applied as ambient term.

## Shadows

- Only **one directional light** casts shadows: the first visible directional
  `ScopeLight` with `CastShadows = true`. Point-light shadows are not implemented.
- The shadow map is 3072×3072; depth is packed into 24 bits in an RGBA8 colour
  target with a D24 depth attachment for occlusion ordering.
- The shadow orthographic projection is fitted to the scene's world bounds along
  the light direction each frame.
- Sampling uses 3×3 PCF; the renderer adds a normal-based bias with
  `ScopeRenderer.ShadowNormalBias` (default `2.0` world units), plus the light's
  `ShadowBias`.
- Transparent materials do not cast shadows; opaque materials inside the render
  distance fade band still do.

## Ambient / legacy fallback

```csharp
var scope = new Scope
{
    AmbientLight = 0.35f,
    LightDirection = new Vector3(0.3f, -0.7f, -0.5f),
};
```

`LightDirection` is the world-space direction towards the light and is normalized
during composition. It is only used when no `ScopeLight` node is present.

## Next

- [Materials](Materials)
- [Rendering](Rendering)
- [Camera](Camera)
