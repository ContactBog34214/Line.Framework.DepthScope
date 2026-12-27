# Input

3D input mirrors the framework UI input tree:

```
InputManager (e.g. InputModule.Input)
  └── ScopeInputManager (root, on Scope)        ScopeView.TryGetRay → world ray
        └── ScopeObject.Input managers (per object, parented by the scene tree)
              └── ScopeMouseHandler / ScopeTouchHandler / ScopeKeyboardHandler
```

Picking decides which object an event targets; focus decides which object receives
keyboard events.

## Quick start

Wire the view to an input source once, then register handlers on objects:

```csharp
view.ConnectScopeInput(inputModule.Input, ui.Scale,
    () => inputModule.Legacy.CursorPosition);

var box = new ScopeBox { Size = new Vector3(140f, 140f, 140f), Material = boxMaterial };
scope.AddChild(box);

var mouse = new ScopeMouseHandler(box.Input);
mouse.HitDown += (_, hit, button) =>
{
    // hit.WorldPoint / hit.LocalPoint / hit.Distance / hit.UV
    boxMaterial.Color = new RgbaFloat(0.9f, 0.3f, 0.8f, 1f);
};
box.Input.Manager.RegisterHandler(mouse);

var keys = new ScopeKeyboardHandler(box.Input);
keys.KeyDown += key => { if (key == KeyCode.R) ResetColor(); };
box.Input.Manager.RegisterHandler(keys);
```

- `box.Input` lazily creates a `ScopeInputManager` whose parent is the parent
  object's manager; adding/removing objects re-parents the input managers.
- `ScopeView.TryGetRay(uiPoint, out ray)` transforms the UI point through the
  view's inverse matrix, then unprojects it with the active camera.
- `ScopeInputManager.ConnectTo` scales incoming event coordinates by
  `IngressScale` (pass the same `ui.Scale` as the UI root).

## Picking

```csharp
if (view.TryGetRay(pointerUiPoint, out ScopeRay ray)
    && scope.TryPick(ray, out ScopeHit hit))
{
    // hit.Target, hit.Distance, hit.WorldPoint, hit.LocalPoint, hit.UV
}

// Subtree-only pick (3D equivalent of UIContainer.GetWidgetAt):
ScopeObject picked = container.GetObjectAt(origin, direction, maxDistance, out ScopeHit hit2);
```

- `Scope.TryPick` walks the visible tree, respects 3D clip volumes, object
  `TryPick`, `ScopeObject.HitTest` and `Scope.HitTestFilter`, and returns the nearest
  valid hit along the ray.
- The default `ScopeObject.TryPick` intersects the local AABB derived from the
  cached vertices (exact for `ScopeBox`); `ScopeScreen` overrides it with an exact
  rectangle and UV.
- `ScopeObject.HitTest(in ScopeHit hit)` rejects candidates whose extra conditions
  fail (for example a click on a `ScopeScreen` that is not over a UI widget); the
  ray continues to farther candidates instead of returning nothing.
- `Scope.HitTestFilter` is an event of `Func<ScopeRay, ScopeHit, bool>`: add with
  `+=`, remove with `-=`. All filters must return `true`.
- Distances are world-space distances even when the object is scaled.

## Focus

Focus is a union of two sets maintained by the root `Scope`:

- **persistent focus** — objects kept focused explicitly;
- **position focus** — the object under the current pointer ray.

```csharp
scope.Focus;                                   // current union
scope.FocusAt(worldRay);                       // update position focus by picking
scope.SetFocusPosition(target, hit);           // set position focus directly
scope.ClearFocusPosition();
scope.AddPersistentFocus(obj);
scope.RemovePersistentFocus(obj);
scope.SetPersistentFocus(new[] { a, b });
```

- A mouse-button press on the root input manager automatically calls `FocusAt`
  (or clears the position focus on a miss), so clicking an object focuses it.
- `ScopeObject.WhenFocus(ScopeHit)` / `WhenFocus()` / `WhenFocusLost()` are called
  on union changes, matching the UI focus semantics.
- `ScopeKeyboardHandler` only accepts keyboard/text events when its owner (or a
  descendant) is in the focus chain.
- `ScopeScreen.WhenFocusLost` clears its internal UI position focus so an inner
  text input does not keep window text input / IME active.
- Note: automatic click-to-focus is hooked to mouse-button down; for touch/pen
  clients, call `FocusAt` / `SetFocusPosition` explicitly if you need keyboard focus.

## Handlers

### ScopeMouseHandler

Extends the framework `MouseHandler`. Accepts events when a button press is
captured or the pointer ray hits its owner (the nearest hit). Pressing captures the
button so releasing outside the object still delivers `HitUp`.

Events: `HitDown(handler, hit, button)`, `HitUp(...)`, `HitMove(handler, hit)`,
`HitLeave(handler, hit)`, `HitWheel(handler, hit)`. Properties: `Hovered`,
`LastHit`, `Context`, plus the base handler events.

### ScopeTouchHandler

Extends `TouchHandler`. Tracks per-finger presses. Events:
`HitDown(handler, finger, hit)`, `HitMove(...)`, `HitUp(...)`. Dragging outside keeps
receiving moves/up for fingers that pressed on the object.

### ScopeKeyboardHandler

Extends `KeyboardHandler`; gated by focus (`Context.IsOwnerFocused`). Exposes the
base `KeyDown`, `KeyUp` and `TextInput` events.

### ScopeInputContext

Shared helper available as `handler.Context`:

| Member | Meaning |
| --- | --- |
| `Manager` | Owning `ScopeInputManager` |
| `Owner` | Owning `ScopeObject` |
| `TryGetPointerRay(out ScopeRay)` | Current pointer as a world ray |
| `TryHitOwner(out ScopeHit)` | Whether the pointer ray's nearest hit is the owner |
| `IsOwnerFocused` | Whether the owner or a descendant is in `Scope.Focus` |

## Manager options

- `ScopeInputManager.Manager`: the local framework `InputManager`; register handlers
  with `RegisterHandler`.
- `OnlyHandledEvents`: only forward events the local manager declares it handles.
- `AcceptEvent`: per-node predicate `(manager, event) => bool`; returning `false`
  stops this node and its subtree.
- `PointerPoint` / `HasPointer`: current pointer coordinate and availability.
- `Dispatch(evt)` / `InterestedIn(evt)`: manual dispatch / interest checks.

## Locked mouse and cursor control

`ScopeView.CursorPosition` (a `DynamicValue<Coord2>`) drives the virtual cursor in
window relative-mouse mode. In the example, a `UIMouseHandler` on the view sets
`LockCursor` when the view is focused, so mouse motion drives camera look and
keyboard movement works while the cursor is locked. Releasing focus (for example
Esc/Tab clearing the UI focus) unlocks the cursor.

## Next

- [UI Screen](UI-Screen) — forwarding 3D hits into 2D UI inside the scene.
- [Scene Graph](Scene-Graph) — object tree and layout.
