## How does Gaussian Splatting integrate with the rest of rendering?

### Which Unity render pipelines are supported?

"All of them" is a simple answer. More details:
- BiRP (Built-in Render Pipeline): no extra renderer setup is required; just add `GaussianSplatRenderer` components (and optionally a `GaussianSplatShadowRenderer` for shadows).
- URP (URP 17 on Unity 6): add `GaussianSplatURPFeature` to the URP renderer settings.
  - Render Graph "Compatibility Mode" in URP settings must be turned off!
  - For XR, use OpenXR's **Multi-Pass** render mode (single-pass instanced depth sampling is also handled in the shadow pass).
- HDRP (HDRP 14 / 17): add a Custom Pass Volume object and a `GaussianSplatHDRPPass` entry to it.
  - When using shadows (`GaussianSplatShadowRenderer`), set the Injection Point to **BeforeTransparent**. Without shadows, `AfterPostProcess` can also be used to avoid HDRP auto-exposure interaction.

Note that the project requires DX12 or Vulkan on Windows, i.e. **DX11 will not work**. Go to player settings graphics APIs
section and change Windows to use DX12.

### Package compatibility metadata

`package/package.json` keeps the upstream `2022.3` minimum (`unityRelease` 7f1) and upstream dependency floors. URP 17 and HDRP 14/17 require Unity 6; this fork is verified on Unity `6000.0.81f1` (BiRP, URP 17, HDRP 17) with D3D12 and Vulkan. Treat Unity `2022.3` as the upstream baseline, not a tested configuration for the fork's shadow pipeline.

### How do gaussians interact with regular rendering?

GaussianSplatRenderer objects are rendered after all opaque objects and skybox is rendered, and are tested against Z buffer.
This means you _can_ have opaque objects inside the "gaussian scene", and the splats will be occluded properly.

However gaussians will not interact quite properly with regular semitransparent 3D objects in the scene.

### Are gaussians affected by lighting and shadows?

Multi-light QTSM works across BiRP, URP 17, and HDRP 14/17.

With the default QTSM backend, one renderer supports up to **2 Point Lights** (6 faces each), **1 Directional Light** (2 camera-fitted cascades), and **4 Spot Lights** (1 slice each). In `LightDiscoveryMode.Manual` (default), add lights to `shadowLights` in priority order. An empty list uses the legacy single-point setup. Select `AutoSceneLights` to discover active, enabled lights with shadows enabled and positive intensity. Directional lights take priority, then local lights nearest the camera.

Choose `ShadowLightRole.DynamicLit` to light the splats or `ShadowCatcher` to darken their captured appearance where shadows fall. New manual entries use `DynamicLit`, strength 1. Auto-discovered lights default to `ShadowCatcher`, strength 0.85.

Both use `ShadowLightBakeMode.FullBidirectionalQtsm` by default. The renderer caches splat transmittance and updates mesh depth independently when casters move. `maxDirtySlicesPerFrame` defaults to 6 for splat rebakes. For a light that only casts mesh shadows onto splats, choose `MeshToSplatOnly` and enable `enableMeshShadowCasting`. This skips that light’s splat bake and splat-cast shadows.

Enable `enableMeshShadowReceiving` for meshes to receive splat shadows. The built-in multi-light receiver pass aggregates splat transmittance with `GS_EvaluateMultiLightMeshReceive` (and custom shaders can sample individual lights via `SampleGaussianSplatOnlyLightShadow`). Reflection probes, lightmaps and skybox lighting do not directly shade splats.

### GS Light & Probe Auto-Extractor

Open **Tools → Gaussian Splats → Light & Probe Auto-Extractor** or use **Extract Lights & Probes...** on `GaussianSplatRenderer`. Standalone 360° splat cubemap capture and clustering of GPU-collected bright splats work across BiRP, URP, and HDRP with standard `.ply` and `.spz` data and no retraining.

After reviewing the analysis, Apply creates realtime Unity lights and registers them with `GaussianSplatShadowRenderer` in Manual QTSM mode. The default `ShadowCatcher` role preserves the captured splat lighting while adding shadows. Custom `ReflectionProbe` cubemaps are saved as assets for mesh reflections. Ambient lighting (HDRI Sky in HDRP) and Unity's native `LightProbeGroup` bake are opt-in. Each Apply groups scene changes into a single Undo/Redo step and retains imported assets for Redo.

### Known issues and caveats

- **MSAA:** The shadow pipeline supports closest-sample MSAA depth resolve in URP/HDRP and MSAA soft-depth in BiRP, though upstream splat rendering itself is primarily tested without MSAA.
- **Graphics APIs:** Direct3D 11 and OpenGL Core do not render splats because upstream v2.0.0 splat sorting/rendering requires Shader Model 6.0 wave operations (`Direct3D 12`, `Vulkan`, or `Metal` is required).
- **Unity version:** `package/package.json` declares Unity `2022.3` as its minimum (inherited from upstream). The fork's shadow pipeline is verified on Unity `6000.0.81f1`, and URP 17 / HDRP 14+ require Unity 6.
- **Local verification:** `tools/compile-qtsm-kernels.ps1` compiles the 8 QTSM compute kernels with FXC and DXC; `tools/verify-unity-compile.ps1` runs Unity batchmode compilation for the example projects.
