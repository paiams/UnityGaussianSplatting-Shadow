_Read this in other languages: [Korean](./readme.ko.md)_
***
# Unity Gaussian Splatting Shadow Rendering

This document describes a rendering system that implements dynamic point light shadows for a Gaussian Splatting model in the Unity 6 Universal Render Pipeline (URP) environment.

## TL;DR

Dynamic point light shadows for Gaussian Splatting in Unity 6 URP render depth from the light's position into a single `D32_SFloat` cube `RenderTexture` (six faces) using GPU wave-compacted frustum culling and `DrawProceduralIndirect`, and then evaluate **1/9/17-tap PCF soft shadows**, **linear-space lighting**, and **Unity Point Light color/attenuation** directly inside the `CSCalcViewData` compute shader before main splat rasterization.

### Core Pipeline:

1. **CSCalcSharedLightData (Compute Shader)**: Executed only when splat geometry/editing state changes (`m_SharedDataDirty` — skipped completely when only the light moves). Loads position, rotation, scale, and opacity without SH (`LoadSplatDataForShadows`), culls deleted/cutout splats, and stores compact 40-byte `SharedLightData` (local pos, 3D covariance, `float opacity`).
2. **Per-Face Shadow Loop ×6 (`CSResetLightIndirectArgs` → `CSCalcLightViewData` → `ShadowCasterSplat.shader`)**:
   - `CSResetLightIndirectArgs`: Resets the 5-uint `DrawProceduralIndirect` argument buffer (`[6, 0, 0, 0, 0]`).
   - `CSCalcLightViewData`: Uses CPU pre-multiplied `_LightMVPMatrix` and `_LightModelViewMatrix`, performs alpha-cutoff, near/far plane, conservative 3D covariance pre-cull, and exact 2D NDC frustum culling, then wave-compacts visible splats (`WavePrefixCountBits` / `WaveActiveCountBits`) into `LightViewData` (36 bytes) and increments `_LightIndirectArgs[1]`.
   - `ShadowCasterSplat.shader`: Drawn via `DrawProceduralIndirect` with a cached `MaterialPropertyBlock` and mathematically tight per-splat quad radius ($r = \min(2, \sqrt{\ln(\text{opacity}/\text{cutoff})} + 0.01)$) into the bound `FilterMode.Point` cubemap face.
3. **CSCalcViewData + RenderGaussianSplats.shader (Main Pass)**:
   - `CSCalcViewData` samples `_ShadowCubemap` once per visible splat via `SampleLevel(sampler_point_clamp, ...)` (zero fragment-stage cubemap lookups), applies 1/9/17-tap tangent-plane PCF + distance-scaled bias + Unity `Light` color/CCT/intensity/range/smooth inverse-square attenuation in linear color space, and packs the shaded color into compact 40-byte `SplatViewData`.
   - `RenderGaussianSplats.shader` renders the sorted splats with zero shadow texture sampling and zero SRP Core shader dependency (compatible with URP, BiRP, and HDRP).

```mermaid
---
title: Gaussian Splatting Shadow Pipeline
---
%%{
  init: {
    'theme': 'base',
    'themeVariables': {
      'primaryColor': '#ffffff',
      'primaryTextColor': '#000',
      'primaryBorderColor': '#7C839D',
      'lineColor': '#5C6178',
      'secondaryColor': '#F4F6FB',
      'tertiaryColor': '#E9ECF5'
    }
  }
}%%

graph TD
    accTitle: Gaussian Splatting Shadow Pipeline
    accDescr: Two-stage GPU pipeline generating a point-light shadow cubemap with wave-compacted indirect draws and evaluating PCF shadows and lighting in CSCalcViewData.

    subgraph "Stage 1: Shadow Cubemap Generation"
        direction TB
        S1_Control["C#: GaussianSplatURPFeature & GaussianSplatShadowRenderer"]
        S1_CS1("Compute: CSCalcSharedLightData (only when m_SharedDataDirty)")
        S1_Data1[("SharedLightData Buffer (40B/splat)")]
        S1_Result[/"Shadow Cubemap (D32_SFloat, Point)"/]

        S1_Control -- "Dispatch (if dirty)" --> S1_CS1
        S1_CS1 -- "writes" --> S1_Data1

        subgraph "Loop x6: Per Cubemap Face"
            direction TB
            S1_Reset("Compute: CSResetLightIndirectArgs")
            S1_CS2("Compute: CSCalcLightViewData (Frustum Cull + Wave Compact)")
            S1_Data2[("LightViewData (36B) & IndirectArgs")]
            S1_HLSL("HLSL: ShadowCasterSplat.shader (DrawProceduralIndirect)")

            S1_Reset --> S1_CS2
            S1_CS2 -- "writes" --> S1_Data2
            S1_Data2 -- "reads" --> S1_HLSL
        end

        S1_Data1 -- "reads" --> S1_CS2
        S1_HLSL -- "writes depth to face[i]" --> S1_Result
    end

    subgraph "Stage 2: Main Rendering & Compute Shadow Lighting"
        direction TB
        S2_Control["C#: GaussianSplatRenderSystem"]
        S2_CS("Compute: CSCalcViewData (PCF + Linear Lighting + Attenuation)")
        S2_Data1[("SplatViewData Buffer (40B/splat)")]
        S2_HLSL("HLSL: RenderGaussianSplats.shader")
        S2_Compose("HLSL: GaussianComposite.shader")
        S2_Result[/"Final FrameBuffer"/]

        S2_Control -- "Dispatch" --> S2_CS
        S2_CS -- "writes shaded color" --> S2_Data1
        S2_Data1 -- "reads" --> S2_HLSL
        S2_HLSL --> S2_Compose
        S2_Compose -- "writes" --> S2_Result
    end

    S1_Result -- "SampleLevel (sampler_point_clamp)" --> S2_CS
```

## 1. Overview

This system renders dynamic point-light shadows for 3D Gaussian Splatting in Unity 6 URP while maintaining C# and shader compilation compatibility with Built-in RP (BiRP) and HDRP.

**Key Components:**

- **`GaussianSplatRenderer.cs` & `GaussianSplatRenderSystem`**: Manages splat GPU resources, GPU radix sorting, central registration of active `GaussianSplatShadowRenderer` instances (no per-frame `FindObjectsByType`), a 1×1 dummy cubemap fallback when shadows are inactive, and Fast Enter Play Mode static state reset (`ResetStaticState`).
- **`GaussianSplatShadowRenderer.cs`**: Attached to a `GaussianSplatRenderer` to manage the reusable `D32_SFloat` shadow cubemap, split dirty tracking (`m_SharedDataDirty` vs `m_LightDirty`), optional Unity `Light` (`LightType.Point`) synchronization with `pointLightTransform` fallback, PCF softness controls, linear lighting, distance attenuation, and optional static transient buffer release.
- **`GaussianSplatURPFeature.cs`**: URP `ScriptableRendererFeature` that schedules the shadow cubemap update pass and main splat rendering pass in Unity 6 Render Graph using `CommandBuffer`-scoped global state.
- **`SplatUtilities.compute`**:
  - `CSCalcSharedLightData`: Prepares light-independent splat data (local position, 3D covariance, opacity) with deleted/cutout culling and SH-free loading.
  - `CSResetLightIndirectArgs`: Resets indexed indirect draw arguments per cubemap face.
  - `CSCalcLightViewData`: Projects, frustum-culls, and wave-compacts visible splats per cubemap face.
  - `CSCalcViewData`: Evaluates per-splat PCF soft shadows (`SamplePointShadowCompute`), smooth inverse-square distance attenuation, and IEC sRGB↔Linear lighting before packing `SplatViewData`.
- **`ShadowCasterSplat.shader`**: Renders compacted visible splats via `DrawProceduralIndirect` with tight alpha-cutoff quad bounds into each cubemap depth face.
- **`RenderGaussianSplats.shader`**: Lightweight main splat pass reading pre-shaded `SplatViewData` with zero fragment shadow texture lookups.
- **`GaussianSplatting.hlsl`**: Shared structs (`SplatViewData` 40B, `SharedLightData` 40B, `LightViewData` 36B) and `LoadSplatDataForShadows`.

---

## 2. Shadow Map Generation Phase

### 2.1. `GaussianSplatShadowRenderer.cs`

- **Light Source & Settings**:
  - `pointLight` (`LightType.Point`, optional) with `syncUnityLightSettings` automatically syncs position, sRGB color, linear correlated color temperature (CCT), intensity, and `range`.
  - Falls back seamlessly to `pointLightTransform` when `pointLight` is unassigned.
- **Split Dirty Tracking**:
  - `m_SharedDataDirty`: Tracks asset hash, `splatCount`, `m_SplatScale`, `m_OpacityScale`, edit state (`editDeletedSplats`, `editCutSplats`, `editModified`, `editSelectedBounds`), and `GaussianCutout` hashes.
  - `m_LightDirty`: Tracks light position, object `localToWorldMatrix`, cubemap resolution, effective near/far planes (including synced `pointLight.range`), and `shadowAlphaCutoff`.
  - Tweaking PCF quality, filter radius, light color, intensity, or brightness updates uniforms without rebaking the cubemap.
- **Cubemap Face Matrices**:
  - `GetLightViewMatrixForFace()` constructs proper right-handed view matrices ($\det = +1$) matching D3D12/Vulkan/OpenGL hardware cubemap UV conventions across all six faces (`+X, -X, +Y, -Y, +Z, -Z`), paired with `GL.GetGPUProjectionMatrix(Matrix4x4.Perspective(90f, 1.0f, near, far), true)`.
- **Indirect Rendering & Memory Hygiene**:
  - Pre-computes `_LightMVPMatrix` and `_LightObjectMaxScale` on CPU per face.
  - Reuses a single cached `MaterialPropertyBlock` (zero per-frame GC allocations).
  - Optional `releaseTransientBuffersWhenStatic` disposes transient compute buffers after 4 distinct idle rendered frames to reclaim VRAM on static scenes safely.

### 2.2. `SplatUtilities.compute` (Shadow Kernels)

- **`CSCalcSharedLightData`**: Early-outs on deleted (`_SplatDeletedBits`) and cutout (`IsSplatCut`) splats, loads geometry via `LoadSplatDataForShadows`, computes 3D covariance, and writes 40-byte `SharedLightData`.
- **`CSResetLightIndirectArgs`**: Initializes `_LightIndirectArgs` to `[6, 0, 0, 0, 0]`.
- **`CSCalcLightViewData`**:
  1. Culls splats below `cutoff = max(_ShadowAlphaCutoff, 1/255)` or outside `[near, far]`.
  2. Applies a conservative 3D covariance trace pre-cull (`5.0 * _LightObjectMaxScale * sqrt(traceV)`) before `CalcCovariance2D` / `DecomposeCovariance`.
  3. Checks exact 2D NDC quad overlap using the tight `quadRadius`.
  4. Compacts visible splats in uniform wave control flow (`WavePrefixCountBits` / `WaveActiveCountBits` / `WaveIsFirstLane` / `WaveReadLaneFirst`) with a single atomic add per wave.

### 2.3. `ShadowCasterSplat.shader`

- Reads compacted `_LightSplatViewDataOutput[instID]` via `DrawProceduralIndirect`.
- Shrinks each splat quad from fixed `[-2, 2]` to the exact surviving Gaussian radius $r = \min(2.0, \sqrt{\max(0, \ln(\text{opacity} / \text{cutoff}))} + 0.01)$, cutting shadow rasterization area by up to ~65% with no visual loss.
- Writes depth (`ZWrite On`, `ColorMask 0`) to the `D32_SFloat` `FilterMode.Point` cubemap face.

---

## 3. Main Rendering & Compute Shadow Lighting Phase

### 3.1. `CSCalcViewData` (`SplatUtilities.compute`)

- Bound with `_ShadowCubemap` (or a 1×1 dummy cubemap when inactive) and scalar `uint _ShadowEnabled` (0/1) — avoids compute shader variant explosion and unbound SRV errors.
- **`SamplePointShadowCompute(float3 worldPos)`**:
  - Returns `1.0` outside `[_LightNearPlaneGS, _LightFarPlaneGS]` or on unoccluded far-plane texels (no cubic dark box cutoff).
  - Computes texel world size `2.0 * currentLinearDepth / resolution` and distance-scaled bias `_ShadowBias + distanceBiasScale * texelWorldSize`.
  - Supports three PCF presets via orthonormal tangent-plane sampling: **Hard (1-tap)**, **Medium (9-tap symmetric disk)**, and **High (17-tap symmetric disk)**. Each tap uses `max(abs(sampleVec))` for seam-free depth comparisons across cubemap face edges.
- **Color Space & Attenuation**:
  - Optional URP-style smooth windowed inverse-square attenuation (`windowAtten / (distSq + softeningSq)`).
  - When `useLinearLighting` is enabled, converts sRGB SH color via IEC `FastSRGBToLinear`, applies linear light/shadow factors, re-encodes via `FastLinearToSRGB`, and clamps `col.rgb` to `65000.0h` before FP16 packing to prevent `+Inf`/`NaN` artifacts.

### 3.2. `RenderGaussianSplats.shader` & `GaussianComposite.shader`

- `RenderGaussianSplats.shader` reads 40-byte `SplatViewData` (`centerClipPos`, `axis1`, `axis2`, pre-shaded `color`) and rasterizes splats with zero fragment shadow texture lookups and no SRP Core shader dependency.
- `GaussianComposite.shader` composites `_GaussianSplatRT` into the camera target with `GammaToLinearSpace`.

---

## 4. Implemented Features & Optimizations

- **Correctness & Stability**:
  - Fixed `+Y` cubemap face basis (`right = Vector3.right`, $\det = +1$ on all 6 faces).
  - Eliminated `NullReferenceException` paths, non-Point `Light` misconfiguration, and BiRP/HDRP compilation breakage.
  - Added deleted/cutout splat culling and full dirty tracking (Transform, opacity, cutouts, edits, synced `Light.range`).
  - Enforced `FilterMode.Point` on depth cubemap and 32-bit `float opacity` alignment across structured buffers.
- **GPU / CPU / VRAM Performance**:
  - Moved shadow sampling from fragment stage to `CSCalcViewData` (eliminates redundant per-fragment cubemap fetches and shrinks `SplatViewData` from 52B → 40B).
  - Shrunk `SharedLightData` from 52B → 40B and skipped `CSCalcSharedLightData` when moving lights.
  - Added wave-compacted frustum/alpha culling + `DrawProceduralIndirect` + exact tight quad bounds.
  - Replaced per-frame `FindObjectsByType` with central `GaussianSplatRenderSystem` registration, cached `MaterialPropertyBlock`, and added optional deferred static buffer release.
- **Lighting & Shadow Quality**:
  - 1/9/17-tap tangent-plane PCF soft shadows with distance-scaled bias.
  - IEC sRGB↔Linear lighting correction with FP16 overflow clamping.
  - Unity `Light` (`LightType.Point`) color, CCT, intensity, range, and smooth inverse-square attenuation integration.
- **Editor Tooling**:
  - Scene View Gizmos (`showShadowGizmos`) visualizing light origin, `+X/+Y/+Z` cubemap axes, Near/Far cubemap bounds, and spherical distance attenuation range.
  - Automatic `ShadowCasterSplat.shader` assignment via `defaultReferences` in `GaussianSplatShadowRenderer.cs.meta`.

### Potential Future Improvements:

- **Multi-Object & Render Graph Integration**:
  - Render multiple active `GaussianSplatRenderer` instances into a shared shadow cubemap and import the cubemap via `renderGraph.ImportTexture(RTHandle)`.
- **Bidirectional Mesh ↔ 3DGS Shadows**:
  - Include opaque Unity meshes in the shadow cubemap (Mesh → 3DGS) and expose `_ShadowCubemap` sampling for URP Lit / ShaderGraph materials (3DGS → Mesh).
- **Additional Light Types & Volumetric Shadows**:
  - Support Directional (CSM), Spot, and multiple point lights.
  - Explore stochastic alpha + PCF or transmittance/optical-depth shadow maps for semi-transparent 3DGS regions.
- **Additional Editor Tooling**:
  - Add a dedicated `CustomEditor` and a live 6-face cubemap preview inspector.
