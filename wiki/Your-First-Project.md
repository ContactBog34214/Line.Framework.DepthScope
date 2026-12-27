# Your First Project

## Requirements

- .NET 10 SDK
- `Line.Framework` and `Line.Framework.Default`
- SDL3 native libraries (the `SDL3-CS.Linux` package carries them on Linux)

Reference `Line.Framework.DepthScope` (Core) and `Line.Framework.DepthScope.Default`
by project or NuGet package. For local development, place the DepthScope repository
next to the framework repository; the project reference is used when
`../Line.Framework/Line.Framework.csproj` exists.

## Scene units and coordinates

`Scope` coordinates use the same convention as the framework UI:

- `+X` right, `+Y` down, `+Z` into the screen (right-handed; the default camera looks along `+Z`).
- One root-space unit equals one UI offset.

## A minimal setup

Everything GPU-related — the UI tree, the `Scope` scene and the `ScopeView` — is
created on the render thread (`gpuModule.OnGpuThread` / `ui.OnRender`). `Scope`
and the UI tree are internally synchronized, so scene/UI state can be mutated or
queried from any thread; keep GPU-touching work (composition, `ScopeView`,
`ScopeScreen.Render`) on the render thread. See [Thread Safety](Thread-Safety).

```csharp
using System.Numerics;
using Line.Framework;
using Line.Framework.Default.App;
using Line.Framework.Default.App.Modules.Graphics;
using Line.Framework.Default.App.Modules.IO;
using Line.Framework.Default.App.Modules.Resource;
using Line.Framework.Default.App.Modules.UI;
using Line.Framework.Default.UIWidgets;
using Line.Framework.DepthScope.Materials;
using Line.Framework.DepthScope.Objects;
using Line.Framework.DepthScope.Scene;
using Line.Framework.DepthScope.UIWidgets;
using Line.Framework.Types;
using Line.Framework.UI;

var app = new Application { Name = "DepthScope Demo", AppModules = [] };

var windowModule = new SDL3WindowModule(new WindowCreateInfo
{
    Title = "DepthScope Demo",
    Width = 1280,
    Height = 720,
    Flags = WindowFlags.Resizable | WindowFlags.MouseFocus | WindowFlags.InputFocus,
});
var gpuModule = new SDL3GPUModule { Backend = GraphicBackend.Vulkan };
var inputModule = new InputModule { AutoMountDefaultHandlers = true };
var ui = new UIModule();
var rendererModule = new UIRendererModule { FramePerSecond = 240 };
var resourceModule = new ResourceModule();

app.AddModule(windowModule);
app.AddModule(gpuModule);
app.AddModule(inputModule);
app.AddModule(ui);
app.AddModule(rendererModule);
app.AddModule(resourceModule);

gpuModule.OnGpuThread(() =>
{
    var root = ui.Root;

    // ScopeView is transparent; put a solid background underneath it.
    root.AddChild(new UIBox
    {
        color = new RgbaFloat(0.07f, 0.07f, 0.10f, 1f),
        Position = new Coord2(Vector2.Zero, Vector2.Zero),
        Size = new Coord2(Vector2.Zero, Vector2.One),
        TouchMode = TouchMode.None,
    });

    var scope = new Scope();
    scope.Camera.Position = new Vector3d(0f, 0f, -520f);
    scope.Camera.FieldOfView = 55f;

    var box = new ScopeBox
    {
        Name = "Box",
        Size = new Vector3(140f, 140f, 140f),
        Material = new ScopeMaterial
        {
            Color = new RgbaFloat(0.45f, 0.55f, 1f, 1f),
            Roughness = 0.55f,
        },
    };
    scope.AddChild(box);

    var view = new ScopeView(gpuModule.Device, rendererModule.ResourceLayout, scope)
    {
        Name = "ScopeView",
        Position = new Coord2(Vector2.Zero, Vector2.Zero),
        Size = new Coord2(Vector2.Zero, Vector2.One),
        TouchMode = TouchMode.All,
    };
    root.AddChild(view);

    // Feed the framework input source into the Scope input tree.
    view.ConnectScopeInput(inputModule.Input, ui.Scale);

    ui.OnRender += dt =>
    {
        // Scene mutations happen on the render thread, before the UI composes.
        box.Rotation = new Vector3d(0d, box.Rotation.Value.Y + dt * 0.03, 0d);
    };
}, "build UI");

// Keep the application alive until the window closes, then dispose.
```

## Running the sample

```bash
dotnet run --project Example
```

Common flags:

| Flag | Purpose |
| --- | --- |
| `--veldrid` | Use the Veldrid backend instead of SDL3 GPU |
| `--vgpu` | Wrap the device in a virtual GPU device (`VGraphicsGPUModule`) |
| `--vgpu-switch` | Switch the virtual device backend to Veldrid after 3 seconds |
| `--virtualGpu` | Framework sample flag (see the framework wiki) |

The example also demonstrates a free camera (WASD / Space / Shift + locked mouse look,
Esc / Tab releases the cursor), face materials, a normal-mapped ball, a transparent box,
an OBJ pyramid, a clipped container group, a `ScopeScreen` with clickable widgets,
and an axis gizmo rendered by a second `ScopeView`.

## Next

- [Scene Graph](Scene-Graph) — the object tree and transforms.
- [Rendering](Rendering) — `ScopeView` options and the renderer.
- [Input](Input) — picking and 3D handlers.
