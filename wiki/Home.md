# Line.Framework.DepthScope Wiki

A 3D layer for [Line.Framework](https://github.com/ContactBog34214/-Line-Framework):
a scene tree, a deferred PBR renderer, 3D picking and input, and 2D UI rendered
inside the 3D scene.

The wiki is organised from the outside in:

1. **Getting started** — mount a `ScopeView` in your UI, build a scene, run the example.
2. **Scene** — the scene tree, transforms, contexts, objects, materials, lights and camera.
3. **Rendering** — `ScopeView`, the deferred pipeline, post-processing, clipping, UI screens.
4. **Input** — picking, focus and 3D object handlers.
5. **Internals** — project layering, geometry pipeline, thread safety and known limitations.

## Start here

- [Your First Project](Your-First-Project)
- [Scene Graph](Scene-Graph)
- [Rendering](Rendering)
- [Thread Safety](Thread-Safety)

## Repository layout

| Project | Contents |
| --- | --- |
| `Line.Framework.DepthScope` (Core) | Scene model (`Scene/`), materials (`Materials/`), vertex contracts and clipping (`Graphics/`), input manager (`Input/`) |
| `Line.Framework.DepthScope.Default` | `ScopeRenderer`, `ScopeView`, primitive objects (`ScopeBox`, `ScopeBall`, `ScopeGrid`, `ScopeOBJ`), `ScopeScreen`, mouse / touch / keyboard handlers |
| `Example` | Demo application (box, ball, glass, OBJ pyramid, container clip, 3D UI screen, axis gizmo, free camera) |

The core library holds the scene model and its contracts only; GPU resources,
default geometry and default handlers live in the Default project.

## Status

- Scene tree, layout pipeline, contexts and content caching: done
- Primitives (`ScopeBox`, `ScopeBall`, `ScopeGrid`, `ScopeOBJ`, `ScopeMeshPart`): done
- Deferred PBR renderer (G-Buffer, multi-light, directional shadows, transparent forward): done
- Post-processing (Bloom, SSAO, SSR, lens flare, ACES tone mapping, fog, vignette): done
- 3D clipping (`ClipChildren`, `ClipBackFaces`) and render distance with fade: done
- 3D picking, focus chain, 3D mouse / touch / keyboard handlers: done
- `ScopeScreen` (2D UI inside 3D, with input forwarding): done
- Shared scene/UI state synchronized for cross-thread use (see [Thread Safety](Thread-Safety))
- Point-light shadows: not implemented

See [Known Limitations](Known-Limitations) for the full list.
