# Shadow Resource Budget & Benchmark Methodology

This document estimates GPU memory for splat rendering and Compute Tile QTSM shadows, lists the hard limits, and defines how multi-light shadows should be benchmarked. Every number below is labelled **measured** or **derived**:

- **Measured** values come from the benchmark tables in [readme.md](../readme.md#performance--platform-support).
- **Derived** values are computed from buffer strides, texture formats, and caps in the source code. They are not profiler readings.

Source references are relative to `package/Runtime/`. `MultiLight.cs`, `QtsmResources.cs`, and `MeshCasterTracker.cs` mean `GaussianSplatShadowRenderer.MultiLight.cs`, `GaussianSplatShadowQtsmResources.cs`, and `GaussianSplatShadowMeshCasterTracker.cs`. References to members use the defining file, not the caller.

---

## 1. Scope & Assumptions

In scope: GPU buffers that scale with splat count, and QTSM shadow textures (`Texture2DArray` crossings/meta, mesh depth, staging).

Not included in the derived figures:

- Screen-sized targets (deferred shadow mask, denoiser, temporal history, MSAA resolve).
- Stochastic-depth cubemaps. QTSM binds dummy cubes instead.
- CPU memory, including peaks during file loading and conversion.
- Driver or allocator padding, alignment, and residency overhead.

Assumptions for the derived tables:

1. Source data uses spherical-harmonics degree 3, which is the largest supported degree.
2. Rendering mode is **Sorted Blended**, so sort buffers are allocated.
3. Every visible splat is also a shadow caster, and all renderers share one QTSM bake working set.
4. The QTSM face resolution is 1024 up to 2.5M casters and 512 above that, matching the large-scene cap.
5. MiB = 2²⁰ bytes. The README reports **MB**. 1 MiB = 1.048576 MB.

---

## 2. Per-Splat GPU Buffer Budget (derived)

| Component | Bytes | Source |
| --- | ---: | --- |
| Source data: position 12 + rotation/scale/opacity 12 + color 4 | 28 / splat | `GaussianSplatData.cs:28–31`, `GaussianSplatRenderer.cs:CreateResources` |
| Packed SH, degree 3 (15 coefficients) | 32 / splat | `GaussianUtils.cs:58` |
| Shared view data | 40 / splat | `GaussianSplatRenderer.cs:kGpuViewDataSize` |
| Sort keys + distances | 8 / splat | `GaussianSplatRenderer.cs:EnsureSplatBuffers` |
| Radix-sort alternate key + payload | 8 / splat | `GpuSorting.cs:58–59` |
| Radix histograms `H` | 1,024 × (⌈N / 3,840⌉ + 4) | `GpuSorting.cs:51–61` |
| QTSM shared light data | 44 / caster | `GaussianSplatShadowRenderer.cs:kSharedLightDataStride` |
| QTSM projected splats | 56 / caster | `QtsmResources.cs:ProjectedSplatStride` |
| QTSM fixed tile buffers `T(R)` | see below | `QtsmResources.cs:PrepareDispatch` |

Formulas for a fresh allocation, with `N` as the total active splat count:

```text
Sorted rendering           = 60N + 40N + 8N + 8N + H = 116N + H
Sorted rendering + QTSM    = 116N + H + 100N + T(R) = 216N + H + T(R)
T(R) = 4 × [3 × (R/8)² + 256 + 2,097,152 + 256 + 4] bytes
     ≈ 8.189 / 8.049 / 8.014 MiB at R = 1024 / 512 / 256
```

`T(R)` covers the per-tile counts, offsets, and cursors, the 256 block sums, 2,097,152 tile references, 256 wide-splat IDs, and 4 counters. The non-QTSM stochastic-depth path allocates a 52-byte light view buffer instead of the 56-byte projected buffer (`GaussianSplatShadowRenderer.cs:kLightViewDataStride`).

| Splats | Sorted rendering (MiB) | Sorted + active QTSM bake (MiB) |
| ---: | ---: | ---: |
| 447,294 | 49.6 | 100.5 |
| 1,000,000 | 110.9 | 214.4 |
| 2,500,000 | 277.2 | 523.8 |
| 5,000,000 | 554.4 | 1,039.3 |
| 10,000,000 | 1,108.8 | 2,070.5 |
| 16,000,000 | 1,774.1 | 3,308.0 |

After an eviction, Sorted Blended can retain a shared capacity `C` up to `N + min(N, 262144)` to avoid reallocating for small LOD changes. In that case the rendering subtotal is `60N + 56C + H(C)`. The sorter and draw still use `N`, and the last renderer releases these buffers.

All figures are **derived**. Textures are excluded. Upstream estimates about 104 B/splat for degree-3 sorted rendering. The fork's 116 B/splat includes the alternate radix-sort buffers.

The QTSM column is the peak while bake buffers are alive. When `releaseTransientBuffersWhenStatic` is enabled (default `false`), the bake buffers can be released after a static bake settles. The column is therefore not a steady-state residency claim for a static cache (`GaussianSplatShadowRenderer.cs:TickStaticBufferRelease`).

---

## 3. QTSM Texture Budget (derived)

### Light admission and slices

Multi-light admission accepts at most **2 point lights** (6 slices each), **1 directional light** (2 cascades; requires a reference camera), and **4 spot lights** (1 slice each) (`MultiLight.cs:AdmitLight`). All QTSM lights share one `Texture2DArray` pair: crossings and meta. The pair holds the published slices plus **staging slices** sized to the largest admitted QTSM light, which is 6 when any point light is admitted (`MultiLight.cs:EnsureAndBakeMultiLight`, `QtsmResources.cs:EnsureMultiTargets`).

### Resolution caps

| Condition | Max face resolution | Source |
| --- | ---: | --- |
| Multi-light, published QTSM slices ≤ 6 | 1024 (RGBA16F or RGBA32F) | `QtsmResources.cs:MultiLightResolution` |
| Multi-light, published QTSM slices > 6, RGBA16F | 512 | `QtsmResources.cs:MultiLightResolution` |
| Multi-light, published QTSM slices > 6, RGBA32F fallback | 256 | `QtsmResources.cs:MultiLightResolution` |
| Any QTSM path, > 2.5M casters | 512 | `QtsmResources.cs:LargeSceneSplatCount`, `EffectiveResolution`, `MultiLightResolution` |
| Legacy single-point QTSM, RGBA32F fallback | 512 | `QtsmResources.cs:EffectiveResolution` |

RGBA16F (`R16G16B16A16_SFloat`) is preferred. RGBA32F is the fallback when the device cannot load/store RGBA16F (`QtsmResources.cs:TrySelectFormat`). Resolution is rounded up to a multiple of the 8-pixel tile.

### Formula and table

```text
MiB = R² × [2 × bytesPerTexel × (published + staging) + 4 × meshSlices] / 2²⁰
```

The first term covers the crossings and meta arrays. The second covers the `R32_SFloat` mesh depth array, assuming mesh shadow casting is on for every light. The "with scratch" column adds one `R32_SFloat` mesh depth face and an assumed 4-byte depth/stencil buffer on the copy-capable path. Without `CopyTextureSupport.Basic | DifferentTypes`, the depth/stencil buffer is attached to the whole mesh depth array instead (`QtsmResources.cs:EnsureMeshDepthTextures`).

| Configuration | Crossings + meta | Mesh depth | Base total (MiB) | With scratch (MiB) |
| --- | ---: | ---: | ---: | ---: |
| Legacy single point, 6 @ 1024 RGBA16F | 96 | 24 | 120 | 128 |
| Multi-light, 1 point, 6 + 6 staging @ 1024 RGBA16F | 192 | 24 | 216 | 224 |
| 2 point + 1 directional + 4 spot, 18 + 6 staging @ 512 RGBA16F | 96 | 18 | 114 | 116 |
| Same lights, 18 + 6 staging @ 256 RGBA32F | 48 | 4.5 | 52.5 | 53 |

All figures are **derived** and assume every listed light uses `FullBidirectionalQtsm`. Lights set to `MeshToSplatOnly` add mesh depth slices but no QTSM slices. With the full light set, the slice-count cap uses less texture memory than a single point light at 1024, because it lowers the face resolution to 512 or 256.

Stochastic-depth cubemaps are a different backend. Each `D32` cube costs 6 × 4 × R² bytes, or 24 MiB at 1024. They are not part of the QTSM budget.

---

## 4. Known Limits

| Limit | Value | Behaviour | Source |
| --- | ---: | --- | --- |
| Splats per file | 1 – 16,000,000 | Load fails and sets `loadError` | `GaussianSplatData.cs:19–20` |
| SH degree | 0 – 3 | Load fails | `GaussianSplatData.cs:21–22` |
| Splats per object (view dispatch) | 65,535 × 1,024 = 67,107,840 | Camera splat pass skipped, error logged once | `GaussianSplatRenderer.cs:GatherSplatsForCamera` |
| Shared view buffer | 40N ≤ `maxGraphicsBufferSize` | Same as above | `GaussianSplatRenderer.cs:GatherSplatsForCamera` |
| Global sorted splats | 65,535 × 3,840 = 251,654,400 | Same as above | `GaussianSplatRenderer.cs:GatherSplatsForCamera` |
| QTSM total casters | 65,535 × 256 = **16,776,960** | Shadow bake aborted, error logged | `GaussianSplatShadowRenderer.cs:CanAllocateShadowBuffers` |
| QTSM projected buffer | 56N ≤ `maxGraphicsBufferSize` | Shadow bake aborted | `GaussianSplatShadowRenderer.cs:CanAllocateShadowBuffers` |
| Stochastic-depth light view buffer | 52N ≤ `maxGraphicsBufferSize` | Shadow bake aborted | `GaussianSplatShadowRenderer.cs:CanAllocateShadowBuffers` |
| QTSM per-tile splat cap | 1,024 (≤ 1M) / 512 (≤ 2.5M) / 256 | Overflow warning | `QtsmResources.cs:MaxSplatsPerTile` |
| QTSM tile references per face | 2,097,152 | Overflow warning | `QtsmResources.cs:MaxFaceRefs` |
| QTSM wide splats per face | 256 | Overflow warning | `QtsmResources.cs:MaxWideSplats` |

Shadows therefore cap the total scene at about 16.8M casters, well below the 251M limit for sorted rendering. QTSM overflow does not abort the bake. It logs a warning, and shadows may be incomplete in dense areas.

---

## 5. Measured vs Derived

The README tables (Unity `6000.0.81f1`, RTX 3080, `1920×1080`, 447,294 splats, GPU-synced median) are the only **measured** figures in this repository. They include a **Shadow RT VRAM** column: `149.5 MB` static / `151.4 MB` dynamic at QTSM 1024, and `52.4 MB` at QTSM 512.

The measured `149.5 MB` does **not** match the derived legacy texture total above. The 128 MiB subtotal is about 134.2 MB. The README does not say which textures or buffers that column counts. It is therefore recorded as a **measured README figure without a published breakdown**. This document does not invent one, and stochastic-depth cubes are not added to make the numbers match. A future benchmark should record a per-resource breakdown (see §6).

---

## 6. Multi-Light Benchmark Protocol

> **Status: multi-light timings and memory have not been measured yet.** No multi-light benchmark table is published. All multi-light figures in this document are derived.

A multi-light benchmark should follow this protocol so its results can be compared with the existing README tables:

1. **Scene:** Use the README scene: three statues (447,294 splats), Plane, and Capsule, at the same camera pose. Add lights only.
2. **Environment:** Unity `6000.0.81f1`, `1920×1080`. Record the GPU model, driver, render pipeline (BiRP / URP 17 / HDRP 14 or 17), and graphics API (D3D12 / Vulkan).
3. **Light configurations:** Record each light's type, role, and bake mode, the published and staging slice counts, the requested and effective face resolution, and the QTSM texture format (RGBA16F or RGBA32F). At minimum, measure:
   - 1 point (comparable to the existing single-point rows)
   - 2 point
   - 1 directional + 4 spot
   - 2 point + 1 directional + 4 spot, the full admission cap, where the 512 or 256 resolution cap applies
4. **Modes:** Measure static cache and dynamic every-frame bake for Sorted Blended and Stochastic + Temporal. Also record `maxDirtySlicesPerFrame`.
5. **Timing:** Report the GPU-synced median frame time after warm-up, with sample count and FPS, using the same method as the README.
6. **Memory:** Record actual Shadow RT VRAM from a GPU memory profiler or the Unity Memory Profiler. List each resource separately (crossings, meta, mesh depth, scratch face, depth/stencil, and transient buffers) so the totals can be checked against §2–§3.
7. **Correctness:** Record the QTSM overflow warnings and flags (per-tile, face reference, wide splat, projected count). For a valid row, overflow should be 0.
8. **Reporting:** Label every number as measured, state the commit hash, and update `readme.md` and `readme.ko.md` together.

---

## 7. Source References

| Topic | Location |
| --- | --- |
| Shadow buffer limit checks | `package/Runtime/GaussianSplatShadowRenderer.cs:CanAllocateShadowBuffers` |
| Shadow compute buffer allocation (52 / 44 B strides) | `package/Runtime/GaussianSplatShadowRenderer.cs:EnsureGpuResourcesForCompute` |
| Light admission, slice counts, resolution caps, staging | `package/Runtime/GaussianSplatShadowRenderer.MultiLight.cs:AdmitLight`, `EnsureAndBakeMultiLight` |
| Multi-light crossings/meta allocation | `package/Runtime/GaussianSplatShadowQtsmResources.cs:EnsureMultiTargets` |
| QTSM constants (56 B stride, 2.5M threshold, caps) | `package/Runtime/GaussianSplatShadowQtsmResources.cs:24–30` |
| QTSM format selection | `package/Runtime/GaussianSplatShadowQtsmResources.cs:TrySelectFormat` |
| Per-tile cap and legacy resolution cap | `package/Runtime/GaussianSplatShadowQtsmResources.cs:MaxSplatsPerTile`, `EffectiveResolution` |
| Legacy bake textures and mesh depth textures | `package/Runtime/GaussianSplatShadowQtsmResources.cs:EnsureSingleTargets`, `EnsureMeshDepthTextures` |
| QTSM tile buffers `T(R)` | `package/Runtime/GaussianSplatShadowQtsmResources.cs:PrepareDispatch` |
| Overflow readback | `package/Runtime/GaussianSplatShadowQtsmResources.cs:PollOverflow` |
| View data stride (40 B) | `package/Runtime/GaussianSplatRenderer.cs:kGpuViewDataSize` |
| View and sort buffer allocation | `package/Runtime/GaussianSplatRenderer.cs:EnsureSplatBuffers` |
| Camera gather limits | `package/Runtime/GaussianSplatRenderer.cs:GatherSplatsForCamera` |
| Source buffer upload | `package/Runtime/GaussianSplatRenderer.cs:CreateResources` |
| Source data layout and count/SH limits | `package/Runtime/GaussianSplatData.cs:17–31` |
| Radix sort support buffers | `package/Runtime/GpuSorting.cs:48–61` |
| Measured benchmarks | `readme.md`, section *Performance & Platform Support* |
