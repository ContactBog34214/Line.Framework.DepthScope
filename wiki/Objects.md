# Objects

## Quick start

```csharp
var box = new ScopeBox
{
    Name = "Box",
    Size = new Vector3(140f, 140f, 140f),
    Material = new ScopeMaterial { Color = new RgbaFloat(0.45f, 0.55f, 1f, 1f) },
};
scope.AddChild(box);

var ball = new ScopeBall
{
    Radius = 70f,
    Position = new Vector3d(-210f, 20f, -40f),
    Material = new ScopeMaterial { Metallic = 0.35f, Roughness = 0.4f },
};
scope.AddChild(ball);

var grid = new ScopeGrid
{
    CellSize = 80f,
    HalfCells = 12,
    LineWidth = 1.5f,
    Position = new Vector3d(0f, 230f, 0f),
};
scope.AddChild(grid);
```

All built-in objects write **local-space** vertices and live under
`Line.Framework.DepthScope.Objects` in the Default project.

## ScopeBox

- `Size` (`DynamicValue<Vector3>`): width (X), height (Y), depth (Z); centred on the origin.
- `FaceMaterials` / `SetFaceMaterial(face, material)`: per-face material override.
  Face indices: `0 = +X`, `1 = -X`, `2 = +Y` (down), `3 = -Y` (up), `4 = +Z`, `5 = -Z`.
  `null` clears the override and falls back to the object / inherited material.

## ScopeBall

- `Radius` (`DynamicValue<float>`).
- `Segments` (longitude, minimum 3), `Rings` (latitude, minimum 2).
- Normals are the normalized position direction; UVs are a standard sphere unwrap.

## ScopeGrid

- Drawn on the local **XZ plane** (`y = 0`); each line is a thin quad facing `-Y`.
- `CellSize`, `HalfCells` (total extent `±HalfCells × CellSize`), `LineWidth`.
- `Color`, `AxisXColor`, `AxisZColor`, `ShowAxes`.

## ScopeOBJ and ScopeMeshPart

`ScopeOBJ` parses an OBJ file or text into `ScopeMeshPart` children, one per `g`
group / submesh.

```csharp
ScopeOBJ pyramid = ScopeOBJ.Parse(objText);   // yUp: true by default
pyramid.Position = new Vector3d(0f, 150f, 40f);
pyramid.Material = new ScopeMaterial { Color = new RgbaFloat(0.6f, 0.9f, 0.5f, 1f) };
pyramid.SetMaterial("base", baseMaterial);    // by group name / usemtl name
scope.AddChild(pyramid);
```

- `Load(path, yUp = true)` / `Parse(text, yUp = true)`.
- OBJ convention is Y-up right-handed; `yUp: true` converts to this framework's
  Y-down / +Z-into-screen world (`(x, y, z) → (x, -y, -z)`).
- Faces without normals get a flat face normal; polygons are fan-triangulated;
  indices are expanded to triangle lists.
- `Parts` lists the generated `ScopeMeshPart`s in first-seen order.
- `SetMaterial(name, material)` / `SetMaterial(index, material)` / `GetMaterial(name)`.
  Per-submesh materials are just `ScopeMeshPart.Material` on the child object.
- `ScopeMeshPart` wraps a pre-built list of local-space `ScopeVertex` values
  (`VertexCount`, `Vertices`) and submits them as-is.

## Writing a custom object

Subclass `ScopeObject` and override `BuildContent`:

```csharp
public sealed class ScopeTriangle : ScopeObject
{
    protected override void BuildContent(IScopeVertexWriter writer, ScopeBuildContext context)
    {
        var white = new RgbaFloat(1f, 1f, 1f, 1f);
        var n = new Vector3(0f, 0f, -1f);   // facing the default camera (-Z side)
        writer.Triangle(
            new ScopeVertex(new Vector3(0f, -50f, 0f), n, white, new Vector2(0.5f, 0f)),
            new ScopeVertex(new Vector3(-50f, 50f, 0f), n, white, new Vector2(0f, 1f)),
            new ScopeVertex(new Vector3(50f, 50f, 0f), n, white, new Vector2(1f, 1f)));
    }
}
```

- `IScopeVertexWriter` only accepts `Triangle` and `Quad`; `Quad(tl, tr, bl, br)`
  emits two triangles with consistent winding (required for back-face culling).
- `ScopeVertex` is a 60-byte plain struct: `Position`, `Normal`, `Color`, `UV`,
  `Material` (x = metallic, y = roughness, z = normal strength; filled by the
  composer from the material).
- Coordinates are local space and must be double-precision-friendly; the composer
  transforms them with `WorldMatrix`.
- Local bounds are derived automatically from the produced `LocalVertices`.
- Call `InvalidateContent()` when an input to your geometry changes.
- Override `DependsOnBuildContext => true` if geometry depends on `ScopeBuildContext`
  (View scale / pixel size), as `ScopeScreen` does.
- Override `GetVertexMaterial(vertexIndex)` to give different vertices/parts
  different materials.
- Default picking uses the local AABB derived from the content; override `TryPick`
  for exact shapes (see `ScopeScreen`) and `HitTest` for extra candidate checks.

## ScopeScreen

A `ScopeScreen` hosts a `UIRootContainer` inside the 3D scene. See [UI Screen](UI-Screen).

## Next

- [Materials](Materials)
- [Clipping](Clipping)
- [Input](Input)
