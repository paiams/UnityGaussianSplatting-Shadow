## How does Gaussian Splatting integrate with the rest of rendering?

### Which Unity render pipelines are supported?

"All of them" is a simple answer. URP and HDRP require Unity 6 or later. More details:
- BiRP (Built-in Render Pipeline): no extra renderer setup is required; just add `GaussianSplatRenderer` components (and optionally a `GaussianSplatShadowRenderer` for point-light shadows).
- URP (URP 17 on Unity 6): add `GaussianSplatURPFeature` to the URP renderer settings.
  - Render Graph "Compatibility Mode" in URP settings must be turned off!
  - For XR, use OpenXR's **Multi-Pass** render mode (single-pass instanced depth sampling is also handled in the shadow pass).
- HDRP (HDRP 14 / 17): add a Custom Pass Volume object and a `GaussianSplatHDRPPass` entry to it.
  - When using point-light shadows (`GaussianSplatShadowRenderer`), set the Injection Point to **BeforeTransparent**. Without shadows, `AfterPostProcess` can also be used to avoid HDRP auto-exposure interaction.

Note that the project requires DX12 or Vulkan on Windows, i.e. **DX11 will not work**. Go to player settings graphics APIs
section and change Windows to use DX12.

### How do gaussians interact with regular rendering?

GaussianSplatRenderer objects are rendered after all opaque objects and skybox is rendered, and are tested against Z buffer.
This means you _can_ have opaque objects inside the "gaussian scene", and the splats will be occluded properly.

However gaussians will not interact quite properly with regular semitransparent 3D objects in the scene.

### Are gaussians affected by lighting and shadows?

- **Point-light shadows (this fork):** Yes. Adding a `GaussianSplatShadowRenderer` linked to a Unity Point Light enables deterministic Compute Tile QTSM volumetric shadows (or the `StochasticDepth` fallback) across **BiRP, URP 17, and HDRP 14/17**, including bidirectional Unity mesh shadows (meshes casting shadows onto splats, and splats casting shadows onto meshes via `enableMeshShadowReceiving`).
- **Other Unity lighting:** Reflection probes, lightmaps, directional/spot light shading, and skybox lighting are still not applied directly to splats.

### Known issues and caveats

- **MSAA:** The shadow pipeline supports closest-sample MSAA depth resolve in URP/HDRP and MSAA soft-depth in BiRP, though upstream splat rendering itself is primarily tested without MSAA.
- **Graphics APIs:** Direct3D 11 and OpenGL Core do not render splats because upstream v2.0.0 splat sorting/rendering requires Shader Model 6.0 wave operations (`Direct3D 12`, `Vulkan`, or `Metal` is required).
