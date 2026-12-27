# UI Screen

`ScopeScreen` renders a `UIRootContainer` subtree into an offscreen texture and
places it in the 3D scene as an unlit, double-sided-by-default quad. It is how
regular UI widgets (buttons, text inputs, images) live inside the 3D world.

## Quick start

```csharp
// Create on the render thread.
var screen = new ScopeScreen(gpuModule.Device, rendererModule, new Vector2(240f, 150f))
{
    Name = "Screen",
    Position = new Vector3d(0f, -195f, 40f),
    Rotation = new Vector3d(0f, 0f, 0f),
};

screen.Root.AddChild(new UIBox
{
    color = new RgbaFloat(0.10f, 0.14f, 0.24f, 1f),
    Position = new Coord2(Vector2.Zero, Vector2.Zero),
    Size = new Coord2(Vector2.Zero, Vector2.One),
    TouchMode = TouchMode.None,
});

var button = new UIButton
{
    color = new RgbaFloat(0.25f, 0.4f, 0.7f, 1f),
    Position = new Coord2(new Vector2(152f, 102f), Vector2.Zero),
    Size = new Coord2(new Vector2(78f, 34f), Vector2.Zero),
};
button.WhenClick += (_, _) => { /* clicked in 3D */ };
screen.Root.AddChild(button);

// Forward 3D pointer/keyboard hits into the internal UI tree.
screen.EnableInput(inputModule.Legacy);
scope.AddChild(screen);

// Every frame, before the main UI composes (render thread):
screen.Render();
```

## How it resolves

- **Placement**: the screen is a quad on its local XY plane, facing `-Z` (the
  default camera side). `Size` is both the world size and the UI layout size.
- **Resolution**: the offscreen resolution follows the rendering `ScopeView`'s
  actual pixel size: the view's longer axis is used for the screen's longer axis,
  the other edge follows the screen's world aspect ratio (rounded up).
  `Root.Scale` is set to `resolution / worldSize`, so the UI re-rasterizes text at
  the right density. `ScopeBuildContext` passes the view scale and pixel size,
  and `ScopeScreen` declares `DependsOnBuildContext => true`.
- **Context**: `Render()` uses `Scope.BoundContext` if present, otherwise the
  rendering view's UI context (`ScopeBuildContext.ViewContext`). If neither exists
  (for example before the first view compose), it skips rendering and logs once.
- **Rendering**: `Render()` is **render-thread only**. It builds the UI tree,
  renders it with `UIRendererModule.Render(root, target)` into an offscreen target
  whose colour format matches the UI renderer's swapchain format, and assigns the
  target texture to the screen material.
- **Invalidation**: updating the UI texture does not itself bump `Scope.Version`;
  call `scope.Invalidate()` after `Render()` (or let any scene animation bump the
  version, as the example's rotating screen does) so the `ScopeView` re-renders.
- **Double-sided**: `DoubleSided` defaults to `true` (front and back quads, both
  clickable). With `false`, only the front (`-Z` side) is drawn and pickable.

## Pointer and input forwarding

`EnableInput(IInputRoot inputRoot = null)` registers three handlers:

- `ScopeScreenMouseHandler`: 3D hit → `UV × LastResolution` → internal UI pixel
  coordinates; dispatches mouse motion/button/wheel events. On click it calls
  `RequestFocus(point)` on the internal UI root.
- `ScopeScreenTouchHandler`: touch down/move/up → internal UI touch events.
- `ScopeScreenKeyboardHandler`: keyboard and text events, gated by Scope focus,
  forwarded as `KeyboardEvent` / `TextInputEvent` to the internal UI manager.

Pass `InputModule.Legacy` as `inputRoot` so inner controls can read modifier keys
(Ctrl/Shift) and clipboard. Passing `null` still delivers pointer and text input,
but key chords / Home/End selection behaviour will not work.

`ScopeScreenInputRoot` wraps the input root and maps `CursorPosition` into the
screen's offscreen pixel space, so widgets that test "is the cursor over me" (such
as wheel scrolling in `UIInput`) work inside the 3D screen.

The root `ScopeInputManager` must already be connected to an input source via
`ScopeView.ConnectScopeInput(...)`.

## Pointer state and hit testing

```csharp
screen.SetPointer(inside, uv);   // called by handlers / custom pointer logic
screen.PointerUV;                // last hit UV (top-left origin, 0..1)
screen.PointerInside;            // is the pointer currently over the screen
screen.LastResolution;           // last offscreen resolution in pixels
screen.HitTest(uiPoint);         // thread-safe, reads the render-thread snapshot
screen.HitTestUV(uv);
```

- `HitTest` (used by `ScopeObject.HitTest` through `HitTestUV`) checks the render
  thread's immutable hit snapshot, so input threads never touch the UI tree.
- The snapshot is generated in `Render()` by sampling the internal UI hit test on
  a grid (or set to "whole screen" when the root's `TouchMode == TouchMode.All`).
- `WhenFocusLost` clears the internal UI focus on the render thread (at the start
  of the next `Render()`), so text inputs stop capturing the keyboard/IME.

## Next

- [Input](Input) — the 3D input tree and picking.
- [Rendering](Rendering) — the host `ScopeView`.
