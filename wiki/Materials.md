# Materials

## Quick start

```csharp
var material = new ScopeMaterial
{
    Color = new RgbaFloat(1f, 0.55f, 0.35f, 1f),
    Texture = albedoTex,             // optional, TextureUsage.Sampled
    Metallic = 0.35f,
    Roughness = 0.4f,
    NormalTexture = normalTex,       // optional, tangent space
    NormalStrength = 0.6f,
};

var ball = new ScopeBall { Radius = 70f, Material = material };
scope.AddChild(ball);
```

A material can be shared by any number of objects. Changing a material property
notifies all owning objects and marks the scene dirty; local vertex caches stay
valid because material parameters are applied during composition.

## Parameters

| Property | Default | Meaning |
| --- | --- | --- |
| `Color` | white | `DynamicValue<RgbaFloat>`; multiplied with vertex colour and texture |
| `Texture` | `null` | Albedo texture sampled with vertex UV (`null` = white) |
| `Unlit` | `false` | Skip lighting and output the raw colour |
| `Transparent` | `false` | Put geometry in the transparent batch (no depth write, sorted far-to-near) |
| `Metallic` | `0` | PBR metallic factor (0 = dielectric, 1 = metal) |
| `Roughness` | `0.8` | PBR roughness (0 = mirror-like, 1 = rough) |
| `NormalTexture` | `null` | Tangent-space normal map (`null` = flat normal) |
| `NormalStrength` | `1` | Normal-map strength (0 = ignore the normal map) |

- Final colour is `vertex colour × material colour × texture sample × lighting`.
- `Unlit` clears the vertex normals during composition; the shader treats a zero
  normal as "no lighting".
- Normal maps compute their tangent basis from screen-space derivatives in the
  fragment shader, so no vertex tangents are needed.
- Textures must be created with `TextureUsage.Sampled`; sampling uses the device's
  default sampler.

## Inheritance and per-part materials

- `ScopeObject.Material = null` inherits the parent container's material, finally
  falling back to opaque white.
- A child with its own `Material` does not inherit the parent's material.
- `ScopeBox.SetFaceMaterial(face, material)` assigns a material to one face;
  `GetVertexMaterial(vertexIndex)` does the same at vertex granularity for custom objects.
- `ScopeOBJ.SetMaterial(nameOrIndex, material)` assigns a material to a submesh.

## Opaque and transparent batches

- Opaque materials go to the G-Buffer pass and cast shadows when a shadow-casting
  light is present.
- `Transparent = true` objects go through the forward transparent pass: no depth
  write, alpha blending, sampled G-Buffer depth for occlusion, sorted back-to-front
  by batch distance to the camera.
- `Opacity` on the object tree is multiplied into vertex alpha and works for both
  opaque and transparent materials.

## Lighting model

The renderer uses a Cook-Torrance GGX PBR model: GGX normal distribution, Smith
geometry term and Schlick Fresnel. Point lights attenuate with `Range`; directional
lights do not attenuate. `Unlit` bypasses this path. See [Lights](Lights).

## Next

- [Lights](Lights)
- [Rendering](Rendering)
