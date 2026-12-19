<div align="center">

# Unity Gaussian Splatting — Multi-Light Shadows

**English** · [한국어](./readme.ko.md)

![Unity 6](https://img.shields.io/badge/Unity-6000.0.81f1-black?logo=unity)
![Render Pipelines](https://img.shields.io/badge/Pipelines-URP%2017%20%7C%20HDRP%2014%20%26%2017%20%7C%20BiRP-blue)
![Graphics APIs](https://img.shields.io/badge/APIs-D3D12%20%7C%20Vulkan-orange)
![License](https://img.shields.io/badge/License-MIT-green)

Deterministic volumetric multi-light shadows and bidirectional Unity mesh shadows built on top of [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0.

![Bidirectional QTSM point-light shadows in Unity 6 URP](./docs/Images/qtsm_hero.jpg)
*Three 3DGS statues (447,294 splats) interacting bidirectionally with Unity meshes under a single Compute Tile QTSM point-light shadow bake in Unity 6 URP.*

</div>

---

## Visual Comparison

### Final Render (Sorted Blended)

| Shadow Off | Legacy Stochastic Depth | Compute Tile QTSM (Default) |
| :---: | :---: | :---: |
| ![Shadow Off](./docs/Images/compare_shadow_off.jpg) | ![Legacy Stochastic Depth](./docs/Images/compare_stochastic.jpg) | ![Compute Tile QTSM](./docs/Images/qtsm_hero.jpg) |

### Shadow Mask (Volumetric Transmittance)

| Legacy Stochastic Depth Mask (Binary 0/1) | Compute Tile QTSM Mask (4-Quantile Volumetric) |
| :---: | :---: |
| ![Legacy Stochastic Depth Mask](./docs/Images/mask_stochastic.jpg) | ![Compute Tile QTSM Mask](./docs/Images/mask_qtsm.jpg) |

---

## Key Features

- **Compute Tile QTSM (Default Backend):** `ShadowBackendMode.QuantileTransmittance` uses [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) to bin splats into 8×8 tiles on Shader Model 5.0 GPUs without wave operations. Each pixel accumulates order-independent Q16.16 Beer–Lambert optical depth across 16 adaptive depth bins, stores four quantile depths (τ = 0.02, 0.10, 0.35, 1.40) in an `RGBAHalf` `Texture2DArray` (`RGBAFloat` fallback), and bilinearly blends transmittance over 2×2 texels. Adaptive tile caps (1,024 / 512 / 256) and a 512×512 face cap above 2.5M splats prevent GPU TDR on multi-million-splat scenes. `StochasticDepth` remains selectable as a fallback.
- **Sorted Blended & Stochastic + Temporal:** **Sorted Blended** uses 3×3 bilateral receiver depth smoothing, 3×3 weighted plane-fit splat normals, low-alpha halo masking, and light-direction variance bias for clean edges without temporal filtering. **Stochastic + Temporal** shades in linear space before temporal reprojection with a private `D32_SFloat` depth target when needed.
- **Bidirectional Unity Mesh Shadows:** The renderer records a linear mesh depth array (`R32_SFloat`) via passes 4–7 of [ShadowCasterMesh.shader](./package/Shaders/Resources/ShadowCasterMesh.shader) (Opaque, Cutout, Two-Sided, SkinnedMesh, and HDRP Lit alpha cutoff/remapping). Enabling `enableMeshShadowReceiving` lets Unity meshes receive splat shadows via [`GS_EvaluateMultiLightMeshReceive`](./package/Shaders/Resources/GaussianShadowCommon.hlsl) (with [`SampleGaussianSplatOnlyLightShadow`](./package/Shaders/Resources/GaussianShadowCommon.hlsl) exposed as a per-light shader helper) without mesh self-shadowing, with closest-sample MSAA depth resolve and single-pass/multipass XR support.
- **Deferred Resolve, Denoiser & Debug Views:** Receiver-plane bias, IGN-rotated Poisson PCF, optional `1 − T` weighted PCSS, à-trous bilateral denoising, half-resolution bilateral upsampling, shadow tint/baked-shadow preservation/far fade in [GaussianDeferredShadow.shader](./package/Shaders/Resources/GaussianDeferredShadow.shader), plus `Depth`, `Normal`, `DepthVariance`, `RawShadow`, and `DenoisedShadow` debug views.

---

## Performance & Platform Support

Measured in **Unity `6000.0.81f1` URP** (`1920×1080`, NVIDIA GeForce RTX 3080, 447,294 splats across 3 statues + Plane + Capsule, GPU-synced median frame time):

| Configuration | D3D12 | Vulkan | Shadow RT VRAM |
| --- | ---: | ---: | ---: |
| Sorted Blended / QTSM 1024 (Static cache) | `12.22 ms` (`81.8 FPS`) | `12.22 ms` (`81.8 FPS`) | `149.5 MB` |
| Sorted Blended / QTSM 1024 (Dynamic every-frame bake) | `17.40 ms` (`57.5 FPS`) | `15.36 ms` (`65.1 FPS`) | `151.4 MB` |
| Sorted Blended / QTSM 512 (Dynamic every-frame bake) | `14.28 ms` (`70.0 FPS`) | `13.99 ms` (`71.5 FPS`) | `52.4 MB` |
| Stochastic + Temporal / QTSM 1024 (Static cache) | — | `4.22 ms` (`237.0 FPS`) | `149.5 MB` |
| Stochastic + Temporal / QTSM 1024 (Dynamic every-frame bake) | `11.44 ms` (`87.4 FPS`) | `8.90 ms` (`112.4 FPS`) | `151.4 MB` |
| Stochastic + Temporal / QTSM 512 (Dynamic every-frame bake) | `7.78 ms` (`128.6 FPS`) | `7.37 ms` (`135.6 FPS`) | `52.4 MB` |

### Render Pipeline Comparison (D3D12, QTSM 1024)

Same scene (`1920×1080`, RTX 3080, D3D12, 447,294 splats, bidirectional mesh shadows & denoiser enabled):

| Render Pipeline | Sorted Blended (Static) | Sorted Blended (Dynamic) | Stochastic + Temporal (Dynamic) |
| --- | ---: | ---: | ---: |
| **BiRP** | `11.24 ms` (`89.0 FPS`) | `17.57 ms` (`56.9 FPS`) | `10.54 ms` (`94.9 FPS`) |
| **URP 17** | `12.79 ms` (`78.2 FPS`) | `18.16 ms` (`55.1 FPS`) | `11.81 ms` (`84.7 FPS`) |
| **HDRP 17** | `17.97 ms` (`55.7 FPS`) | `26.42 ms` (`37.8 FPS`) | `25.24 ms` (`39.6 FPS`) |

- **Render Pipelines:** Compute Tile QTSM multi-light shadows, including bidirectional mesh shadows, are supported in **URP 17**, **HDRP 17**, and the **Built-in Render Pipeline (BiRP)** on Unity `6000.0.81f1`. BiRP was verified on Direct3D 12. **HDRP 14** is also supported.
- **Unity version:** `package/package.json` keeps the upstream `2022.3` minimum; the fork's shadow pipeline is verified on Unity `6000.0.81f1` (URP 17 / HDRP 14+ require Unity 6).
- **Graphics APIs:** Verified end-to-end on **Direct3D 12** and **Vulkan** with identical visual output and zero tile overflow. Although [GaussianQuantileShadow.compute](./package/Shaders/Resources/GaussianQuantileShadow.compute) is wave-free Shader Model 5.0, upstream v2.0.0 splat rendering (`GaussianSplatUtilities.compute` / `DeviceRadixSort.hlsl`) requires SM 6.0 wave operations (`wavebasic` / `waveballot`), so full splat rendering requires **D3D12, Vulkan, or Metal** (Direct3D 11 and OpenGL Core do not render splats).

### Shadow Resource Budget

[Shadow Resource Budget & Benchmark Methodology](./docs/shadow-resource-budget.md) gives GPU memory estimates calculated from the source code, not measured. It also lists source references and the protocol for future multi-light benchmarks.

- **Buffers (estimated):** Sorted rendering uses about `116 B` per splat. An active QTSM bake adds about `100 B` per shadow caster plus about `8 MiB` of fixed tile buffers. At 447,294 splats, that is about `49.6 MiB` without QTSM and `100.5 MiB` with QTSM. At 16M splats, it is about `1,774 MiB` and `3,308 MiB`. Textures are not included.
- **QTSM textures (estimated):** The single point-light setup at 1024 uses about `120–128 MiB`. Up to 6 published slices use 1024, and more than 6 use 512 (`RGBAHalf`) or 256 (`RGBAFloat`). With the full multi-light set, QTSM textures use about `114–116 MiB` at 512 and `52.5–53 MiB` at 256. QTSM shadows support at most 16,776,960 splats in total.
- **Multi-light:** Multi-light performance has **not been measured yet**. The tables above use a single point light. The measured `149.5 MB` Shadow RT figure has no published breakdown.

---

## Quick Start

### Installation (UPM)

In Unity Package Manager, choose **+ → Install package from git URL...**. For the stable release, use

```text
https://github.com/paiams/UnityGaussianSplatting-Shadow.git?path=/package#v2.0.0-shadow.2
```

For **Indoor Walk Tools**, contact shadows and the latest light extractor, install the development branch instead. Its contents can change between updates.

```text
https://github.com/paiams/UnityGaussianSplatting-Shadow.git?path=/package#develop
```

### Scene Setup

1. Place a binary 3DGS `.ply`, `.spz`, `.gltf`, `.glb`, or bundled `.sog` file in `Assets/StreamingAssets`. Add a `GaussianSplatRenderer` component and drag the file into its **PLY / SPZ / glTF / GLB / SOG** field.
2. *(Optional)* Add `GaussianSplatRenderingOptions` to choose **Sorted Blended** or **Stochastic + Temporal** transparency.
3. Add one `GaussianSplatShadowRenderer` to the scene. For a single point light, assign it to `pointLight`. All active splat renderers are collected automatically.
4. **URP:** Add `GaussianSplatURPFeature` to your URP Renderer. **HDRP:** Add `GaussianSplatHDRPPass` to a Custom Pass Volume with Injection Point set to **BeforeTransparent**. In **BiRP**, the camera runs the splat passes automatically.

**Source formats:** `.ply` (binary 3DGS), `.spz` versions 1–4, `.gltf`/`.glb` with `KHR_gaussian_splatting` (baseline uncompressed extension, POINTS primitives, scene transforms, SH degree 0–3), and bundled `.sog` (v1–v3; unpacked SOG is available through `GaussianSplatSogReader`). SPZ v4 extension records are parsed; non-RUB coordinate-system extensions and compressed/unsupported glTF extensions are rejected with a clear error. SOG WebP textures require the optional MIT `com.netpyoung.webp` 0.3.22 Unity package; PNG/JPEG SOG textures work without it, or convert SOG to SPZ/PLY with PlayCanvas SplatTransform.

[Optional WebP installation and player checks](./docs/sog-webp.md) · [Local and opt-in CI checks for licensed Unity editors](./docs/unity-gates.md)

### Streaming & LOD

Choose **Tools → Gaussian Splats → Create Streaming Demo** in Edit Mode and press Play. The generated globe and knot need no external scan. Set **Splat Budget** to `256` for lower detail or `0` to unload both. For your own Gaussian PLY, use the [offline splitter](./docs/streaming-lod.md#split-a-gaussian-ply-offline) to generate a manifest and chunk files.

For multi-room scans, add `GaussianSplatStreamingVolume` and point **Manifest Path** at a JSON manifest of chunk bounds and LOD sources. In Play mode the volume prioritizes visible chunks, keeps shadow-relevant off-screen chunks near active lights, and selects LODs within a splat budget. **Sorted Blended** sorts all loaded chunks together and reuses the shared GPU buffers across small evictions. See [Streaming & LOD](./docs/streaming-lod.md).

### Scene Setup Wizard

Open **Tools → Gaussian Splats → Scene Setup Wizard** to validate the scene, create or assign a splat renderer, ensure a shadow renderer, configure automatic light discovery, and launch the Light & Probe Auto-Extractor. It does not replace your camera or lights.

### GS Light & Probe Auto-Extractor

Open **Tools → Gaussian Splats → Light & Probe Auto-Extractor** or click **Extract Lights & Probes...** on a loaded `GaussianSplatRenderer`. Standard `.ply` and `.spz` scenes need no retraining. The tool captures standalone 360° splat cubemaps in BiRP, URP, or HDRP and clusters bright splat samples collected on the GPU.

Set the playable bounds, click **Analyze Scene**, and review the inferred lights before applying. **Apply to Scene** creates realtime Unity lights, adds them to `GaussianSplatShadowRenderer` as `ShadowCatcher` by default, and writes persistent Custom `ReflectionProbe` cubemaps. Applying again updates the generated rig and preserves hand-authored shadow entries. Ambient lighting (HDRI Sky in HDRP) and native `LightProbeGroup` baking are opt-in. Each Apply is a single scene Undo/Redo step. Imported cubemaps stay in the output folder so Redo can restore their references.

**Apply to Scene** now weights each new `ShadowCatcher` shadow by the light reaching the surface relative to the captured ambient light. Dimming a light weakens its shadow. **Shadow Strength** sets the maximum. Weighting works even if you leave ambient lighting disabled. Existing entries, manually added lights and `AutoSceneLights` keep independent shadows. Set **Catcher Ambient Luminance** to 0 on an entry to restore that behavior.

Use **Custom Sample Positions** when a regular grid would land inside furniture or skip a room. Enter two to four world positions. In **Analyze Scene**, match the numbered lights in Scene view to the fixtures, then edit **World Position** and **Range** or deselect a candidate. The bounds notice is advisory. A window light may legitimately be outside.

### Collision proxy

In Edit Mode select one loaded PLY or SPZ renderer and choose **Tools → Gaussian Splats → Create Collision Proxy**. This creates a static `MeshCollider` and a separate mesh asset. Check floors and doorways, set the collision layer and save the scene. The proxy does not follow later scan edits. Undo removes the object but keeps the asset for Redo.

### Indoor Humanoid Walk

Import **Samples → Indoor Humanoid Walk** from this checkout. Place your own Humanoid on a collision floor, select its Animator root, and choose **Tools → Gaussian Splats → Indoor Walk → Prepare Selected Humanoid**. Assign looping idle and walk clips, the floor and camera obstacle layers, and a main camera. Use WASD or arrows to walk, Q/E or right-drag to turn, and R to reset. The sample supports the Input System and legacy input.

For an aligned, nearly level indoor scan, keep your floor or select **Indoor Walker** and use [Fit Walkable Floor](./package/Samples~/IndoorWalk/README.md#fit-a-walkable-floor). For a local Gaussian PLY, [generate editable obstacle boxes](./package/Samples~/IndoorWalk/README.md#obstacle-boxes-from-a-ply) with PlayCanvas SplatTransform. Inspect exits and furniture, then save. The follow camera adjusts its near clip plane in corners. The player has no extra dependencies. [Two additional indoor playtests and limitations (Korean)](./docs/indoor-transfer.md)

The walker sets up heel and forefoot markers for skinned shoes. **Contact Shadow Soles** and **Contact Shadow Casters** share four slots, with rigid meshes first. Scans, characters and animations stay outside the package. [Setup and calibration](./package/Samples~/IndoorWalk/README.md) · [Windows playtest and limitations (Korean)](./docs/indoor-walk.md)

### Hybrid Reference Demo

In Package Manager, import **Samples → Hybrid Reference Demo**, then choose **Tools → Gaussian Splats → Hybrid Demo → Build Rig**. Walk a mesh character through a 3DGS backdrop and compare **Unshadowed**, **Proxy-Only**, and **Multi-Light QTSM**. The demo menu also validates pipeline setup, opens the Light & Probe Auto-Extractor for the backdrop, and captures both poses as a 2×3 comparison with a contact sheet and manifest. [Sample setup and controls](./package/Samples~/HybridReferenceDemo/README.md)

New rigs keep the supporting foot in place while the other leg swings or turns. Align **Collision Floor** with the scan. Existing rigs without foot and floor references keep their previous animation. [Café experiment and limitations (Korean)](./docs/cafe-grounding.md)

### Multi-light setup

With the default QTSM backend, one renderer supports up to **2 Point Lights** (6 faces each), **1 Directional Light** (2 camera-fitted cascades), and **4 Spot Lights** (1 slice each). In `LightDiscoveryMode.Manual` (default), add lights to `shadowLights` in priority order. An empty list uses the legacy single-point setup. Select `AutoSceneLights` to discover active, enabled lights with shadows enabled and positive intensity. Directional lights take priority, then local lights nearest the camera.

Choose `ShadowLightRole.DynamicLit` to light the splats or `ShadowCatcher` to darken their captured appearance where shadows fall. New manual entries use `DynamicLit`, strength 1. Auto-discovered lights default to `ShadowCatcher`, strength 0.85.

Both use `ShadowLightBakeMode.FullBidirectionalQtsm` by default. The renderer caches splat transmittance and updates mesh depth independently when casters move. `maxDirtySlicesPerFrame` defaults to 6 for splat rebakes. For a light that only casts mesh shadows onto splats, choose `MeshToSplatOnly` and enable `enableMeshShadowCasting`. This skips that light’s splat bake and splat-cast shadows.

**Optional contact shadows.** With a QTSM `ShadowCatcher` and mesh casting enabled, assign rigid `MeshRenderer` components to `contactShadowCasters` or foot-bone markers to `contactShadowSoles`. Place each marker on the underside of a shoe and scale its X and Z axes to match the contact width and length. Up to four contacts share the shadow mask across all lights. Rigid meshes take priority. Use `contactShadowLayers` to select a non-trigger floor collider and exclude the character and props. The shadow fades as the object lifts. Leave both lists empty or set `contactShadowStrength` to zero to disable it. Requires Unity 3D physics.

<details>
<summary><strong>Inspector Defaults (<code>GaussianSplatShadowRenderer</code>)</strong></summary>

Defaults for a new [GaussianSplatShadowRenderer](./package/Runtime/GaussianSplatShadowRenderer.cs) component:

| Setting | Default |
| --- | --- |
| `shadowBackendMode` | `QuantileTransmittance` |
| `shadowCubemapResolution` | `1024` |
| `lightNearPlane` / `lightFarPlane` | `0.5` / `100.0` |
| `shadowBias` / `shadowNormalBias` / `shadowVarianceBias` | `0.01` / `1.25` / `2.0` |
| `shadowSoftnessQuality` / `pcfFilterRadius` | `Medium` / `1.5` |
| `receiverDepthAlphaCutoff` / `receiverDepthAlphaPower` | `0.0` / `1.0` |
| `enablePCSS` / `lightRadius` | `false` / `0.15` |
| `enableDenoiser` / `denoiserNormalPower` | `true` / `6.0` |
| `halfResShadow` | `false` |
| `enableMeshShadowCasting` / `enableMeshShadowReceiving` | `true` / `false` |
| `meshShadowStrength` | `0.75` |
| `contactShadowCasters` / `contactShadowSoles` | Both empty (off) |
| `contactShadowLayers` / `contactShadowStrength` | Everything / `0.95` |
| `debugViewMode` | `None` |

</details>

---

## Credits & License

- Built on [aras-p/UnityGaussianSplatting](https://github.com/aras-p/UnityGaussianSplatting) v2.0.0 (MIT License).
- All shadow pipeline additions in this fork are released under the **MIT License**. Note that the original [3D Gaussian Splatting](https://github.com/graphdeco-inria/gaussian-splatting) training codebase has its own license terms regarding how `.ply` assets are generated.
