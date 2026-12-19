# Refactor Plan: Shadow Renderer Collaborators

- **Status:** Implemented on `feature/shadow-collaborators` (commits `a2a57ed` extraction/routing, `28cbb87` cleanup, `aca06e6` review test fixes). This document preserves the approved plan and recon; `docs/tech-debt-ledger.md` carries the resolved evidence.
- **Base revision:** `main` @ `2cb91ca` (`v2.0.0-shadow.2`; observed `2026-12-18`).
- **Decided target from ledger:** `docs/tech-debt-ledger.md` `arch.runtime.shadow-renderer-god-class` and `contract.runtime.temporal-hash-manual-list`.
- **Target shape:** behavior-preserving extraction of mesh-caster tracking/drawing and QTSM resource lifecycle into internal collaborators with explicit contracts; keep all public/serialized fields, pipeline entry points, and shader contracts unchanged.

## 1. Reconnaissance (observed repo evidence)

### 1.1 Affected files and ownership today

| File | Lines | Current ownership |
|---|---:|---|
| `package/Runtime/GaussianSplatShadowRenderer.cs` | 1653 | Serialized inspector fields; enums/structs; lifecycle (`OnEnable`/`OnDisable`, lines 452–465); orchestration (`IsRenderNeeded`, `EnsureAndBakeShadowMap`, `RenderShadowFaces`, `BindShadowMaps`); shared scratch state; `GetTemporalShadowHash` (1204–1271); `CleanupResources` (1464–1493) |
| `package/Runtime/GaussianSplatShadowRenderer.MeshCasters.cs` | 273 | Mesh-caster material, scene-renderer query cache, caster/pose/material hashes, skinned-bone rebind tracking, cutout resolution, cubemap mesh-face drawing (lines 16–78, 159–271) |
| `package/Runtime/GaussianSplatShadowRenderer.Qtsm.cs` | 341 | QTSM constants, compute shader/kernel resolution, texture format selection, render textures/buffers, overflow readback, single-light face targets/dispatch, mesh-depth textures (lines 16–339) |
| `package/Runtime/GaussianSplatShadowRenderer.MultiLight.cs` | 757 | Multi-light admission/fitting/slice layout; directly allocates/copies/retires QTSM textures (lines 260–300, 430–475, 550–586); draws multi-light mesh depth (627–640) |

External consumers observed with `grep` over `package/**/*.cs`:

- `package/Runtime/GaussianSplatURPFeature.cs` — `GetActiveShadowRenderer`, `BakeBindAndApplyShadowMap`, `enableMeshShadowCasting`, static helpers.
- `package/Runtime/GaussianSplatHDRPPass.cs` — same bake entry plus `HasValidDeferredShadowSetup`, `ShadowMaskFormat`, `enableMeshShadowReceiving`.
- `package/Runtime/GaussianSplatRenderer.cs` — `GaussianSplatRenderSystem` registration, `MarkShadowsDirty`, `GetActiveShadowRenderer`, `SetActiveShadowCubemap`.
- `package/Editor/GaussianSplatShadowRegression.cs` — reads public/serialized fields and runs capture/compare.
- `package/Editor/GaussianSplatSceneSetupWizard.cs` — reads/writes `lightDiscoveryMode` and backend enum.
- `package/Editor/GaussianSplatShadowRendererEditor.cs` — inspector fields (serialized property access; no code changes expected).

### 1.2 Hidden coupling to unwind

1. **Partial-class field sharing:** `.Qtsm.cs` fields (`m_QtsmCrossingsRT`, `m_QtsmMetaRT`, `m_QtsmMeshDepthRT`, `m_QtsmMeshDepthFaceRT`, `m_QtsmFormat`, `m_QtsmHasMeshDepth`, kernels, buffers, overflow flags) are read directly by `.MultiLight.cs`, `.MeshCasters.cs` (`DrawMeshSlice`, lines 43–77), and `GaussianSplatShadowRenderer.cs` (`BindShadowMaps`, `HasValidShadowMap`, `IsRenderNeeded`). `ReleaseTexture` is defined in `.Qtsm.cs` and called from the main file.
2. **Multi-light owns QTSM retirement/selection:** `.MultiLight.cs` owns `m_RetiredQtsmTextures` (line 121), calls `ReleaseRetiredQtsmTextures` from QTSM cleanup, allocates QTSM crossings/meta in `AllocateMultiQtsmTextures` (550–567), assigns `m_QtsmCrossingsRT`/`m_QtsmMetaRT` (564–565), and uses `m_QtsmFormat` for resolution/texture descriptors (260, 552). QTSM `m_QtsmProjectGroupSize` lives in `.MultiLight.cs` (133) but is populated in `.Qtsm.cs` (263).
3. **Mesh-caster state split across partials:** field declarations are in `GaussianSplatShadowRenderer.cs` (218–234); behavior is in `.MeshCasters.cs`; `m_MeshShadowCasterMaterial` is also checked in `.MultiLight.cs` (298–299) and destroyed in main `CleanupResources` (1467–1468); `m_HasUntrackedDynamicMeshCasters` is read by `IsRenderNeeded` (538) and multi-light bake (465); `m_SceneMeshRenderers` is declared/owned in `.MultiLight.cs` (127–128) but queried/drawn from the mesh-caster path.
4. **Shared shader IDs and helpers:** static `s_*` IDs in `.MultiLight.cs` are used by QTSM/mesh paths; `DestroyResource`, `TryFindSupportedKernel`, `MarkShadowsDirty`, `m_BakeVersion`, and `m_PreviousMeshCasterHash` are shared mutable state across the partials.
5. **Temporal hash is manually enumerated:** `GetTemporalShadowHash` (1204–1271) adds `m_BakeVersion`, multi-light published/state fields, light fields, and a hand-written tail of shadow settings. Adding a new shadow input without editing this method silently leaves temporal accumulation stale.
6. **No C# boundary tests:** verification currently relies on compile + shader gate + scene capture/compare; there is no focused unit/characterization test for mesh-caster hashing, QTSM lifecycle idempotence, or hash coverage.

### 1.3 Blast radius

- **Public/serialized surface:** `GaussianSplatShadowRenderer` fields/enums/structs, scene YAML serialized names, `ShadowLightEntry`, inspector behavior. Must remain byte-for-byte compatible in scenes.
- **Assembly API:** `internal` methods used by URP/HDRP features and `GaussianSplatRenderSystem`; no signature change expected.
- **Render behavior:** QTSM transmittance targets, mesh depth slices, cubemap/stochastic path, overflow warnings, temporal hash, BiRP/URP/HDRP output.
- **No persisted or wire shape changes:** rollback is code revert for every phase; no data migration/restore required.
- **Shader constraint:** no compute shader changes planned; FXC `cs_5_0` / DXC `cs_6_0` gate must stay green.

### 1.4 Regression gates that exist today

- QTSM shader compile gate: `.github/workflows/shader-compile.yml` → `tools/compile-qtsm-kernels.ps1` (8 kernels × FXC `cs_5_0` + DXC `cs_6_0`, `/WX`/`-WX`).
- Unity compile helper: `tools/verify-unity-compile.ps1` (Unity `6000.0.81f1`, BiRP/URP/HDRP; local licensed editor).
- Format/reader tests: `tools/verify-format-readers.ps1` (`GaussianSplatting.Editor.GaussianSplatFormatTests.RunBatch`).
- Shadow runtime capture/compare: `tools/verify-shadow-regression.ps1` → `GaussianSplatting.Editor.GaussianSplatShadowRegression.RunBatch`; observed baseline in local scratch `shadow-regression-baselines/shadow-on.png`, `shadow-off.png` (URP `Assets/GSTestScene.unity`, 640×480, threshold PSNR 40).
- No C# unit test framework is configured in the package; the repository pattern is unattended Editor `-executeMethod` smoke runners (as in `GaussianSplatFormatTests`).

## 2. Interface shaping

Constraints the target interfaces must satisfy:

- Keep serialized/public surface unchanged; collaborators are `internal` plain classes owned by `GaussianSplatShadowRenderer`, not new MonoBehaviours.
- Preserve per-frame hot path: no per-call managed allocations in steady state; reuse lists/dictionaries; Unity fake-null checks for `UnityEngine.Object` references.
- Preserve `CommandBuffer` ordering and all resource lifetimes: RTs/buffers disposed on release; generation-guarded AsyncGPUReadback callback; retired multi-light textures released on frame boundary.
- Preserve no-GPU/no-compute fallback (`EffectiveShadowBackendMode` falls back to Stochastic Depth) and error modes.
- Caller sketch (today): `RenderShadowFaces` collects mesh casters for one light, bakes cubemap or QTSM faces, then calls `DrawMeshFaces`; `EnsureAndBakeMultiLight` stages QTSM slices, copies slices into multi-light textures, collects casters per admitted light, and calls `DrawMultiLightMeshDepth`.

### Designs compared

1. **Smallest surface**
   - Two façades: `ShadowMeshCasterTracker` with `Collect/EnsureMaterial/Draw/Reset`; `ShadowQtsmResources` with `Ensure/Allocate/Bake/Release` plus minimum handles.
   - Strength: highest depth per entry point; callers become small.
   - Weakness: multi-light slice staging/retirement and mesh drawing need several target handles/options; a too-small surface either leaks raw RT fields or becomes a god-parameter method.
2. **Common caller first**
   - Request/result structs shaped to the two main bake paths (`MeshCasterBakeRequest`, `QtsmBakeRequest`) so `RenderShadowFaces`/`EnsureAndBakeMultiLight` stay thin.
   - Strength: minimal caller churn and obvious single call for the main path.
   - Weakness: data-bag requests re-expose renderer state and keep `MultiLight` coupling alive; less local ownership.
3. **Ports at the seams**
   - `ISceneMeshCasterSource` and `IQtsmResourceFactory` injected into collaborators; Unity adapters for production and deterministic fakes for tests.
   - Strength: best testability/flexibility; test adapter is a real second implementation.
   - Weakness: GPU resource factory seam is mostly hypothetical (one production adapter) and adds ceremony around Unity object lifetime/command buffers.

### Recommendation (named hybrid)

Use **ports only at the scene-query seam** + **smallest-surface state-owning collaborators**:

- `ShadowMeshCasterTracker` (new `package/Runtime/GaussianSplatShadowMeshCasterTracker.cs`):
  - Constructor takes `Func<Renderer[]>` scene query port (production adapter: `Objects.FindObjectsByType<Renderer>` with per-frame cache; second adapter: deterministic test source).
  - Owns mesh caster material, caster/pose/material caches, skinned-bone rebind tracking, caster collection/state hash, cutout input resolution, and mesh-face drawing.
  - Exposes narrow calls: `MarkDirty()`, `EnsureMaterial(Shader shader)`, `Collect(Bounds lightBounds, LayerMask layers, out int stateHash)`, `Casters`/`HasUntrackedDynamic`, and draw methods taking an explicit `ShadowMeshCasterTarget` value (render target / slice / face / resolution / copy-face settings). It never reads QTSM fields directly.
- `ShadowQtsmResources` (new `package/Runtime/GaussianSplatShadowQtsmResources.cs`):
  - Owns compute shader/kernels/format support, crossings/meta/mesh-depth textures, graphics buffers, overflow readback/generation state, retired texture list, and single/multi-light QTSM target allocation/copy/release.
  - Exposes `IsSupported`, `Shader`, `Format`, `Crossings`/`Meta`/`MeshDepth`, `HasMeshDepth`, `MaxSplatsPerTile(total)`, `EffectiveResolution(requested, total)`, `EnsureCompute(ComputeShader)`, `EnsureSingleTargets(...)`, `EnsureMultiTargets(...)`, `PrepareDispatch(...)`, `DispatchSlice(...)`, `RetireTargets(...)`, `ReleaseRetired()`, `PollOverflow(...)`, `Release()`.
  - Multi-light keeps light admission/fitting/slice assignment, but calls resources for allocation/copy/retirement instead of touching fields.
- `GaussianSplatShadowRenderer` keeps serialized fields, lifecycle, bake ordering, light fitting, global binding, and temporal hash. Mesh draw calls pass a `ShadowMeshCasterTarget`; QTSM binding reads resources' read-only views.
- Temporal hash debt is closed by a guard test (Phase 4) that enumerates the hash-input fields and verifies mutations change `GetTemporalShadowHash`; no third collaborator is added.

## 3. Phase plan (contracts → implementations → callers → tests → cleanup)

### Phase 0 — Baseline + characterization gate

- **Work:** Record `main @ 2cb91ca` and pin the observed URP shadow-regression baseline images into a repo-local baseline directory for reproducible comparison. Add `package/Editor/GaussianSplatShadowCharacterizationTests.cs` (+ `.meta`) and `tools/verify-shadow-characterization.ps1`: unattended Editor `-executeMethod` runner covering (a) `GetTemporalShadowHash` equality and sensitivity for every field currently hashed, and (b) a deterministic mesh-caster tracking snapshot through the current implementation via a stable entry point or test seam. Capture baseline results in the handoff.
- **Verification:** `.\tools\verify-shadow-characterization.ps1` (`[ShadowChar] PASS`), `.\tools\compile-qtsm-kernels.ps1` (16/16), `.\tools\verify-unity-compile.ps1 -Projects GaussianExample-URP,GaussianExample,GaussianExample-HDRP` (0 errors/warnings), `.\tools\verify-shadow-regression.ps1 -Project GaussianExample-URP -Scene Assets/GSTestScene.unity -ReferenceDir docs/RefImages/shadow-regression` (PASS).
- **Rollback:** remove the new test/wrapper/baseline files (no production code touched).
- **Shippable commit:** `test(editor): add shadow refactor characterization gate`.

### Phase 1 — Types and interfaces (beside old paths)

- **Work:** Create contract skeletons `GaussianSplatShadowMeshCasterTracker.cs` and `GaussianSplatShadowQtsmResources.cs` with the internal types/structs/signatures from §2; no call site or existing partial code changes. Add `.meta` files with unique GUIDs.
- **Verification:** compile gate for BiRP/URP/HDRP + existing characterization/format/shadow tests stay green (new contracts compile, old behavior unchanged).
- **Rollback:** delete the two new files and their `.meta` files.
- **Shippable commit:** `refactor(runtime): introduce shadow caster and QTSM resource contracts`.

### Phase 2 — Implementations (new contracts filled; old paths live)

- **Work:** Fill the new collaborator implementations from the observed existing logic (`MeshCasters.cs` → tracker; `Qtsm.cs` + multi-light QTSM allocation/copy/retirement → resources). Old partial paths remain live and unchanged; add new-path unit tests to the characterization runner (tracker collection/hash/rebind/material/cutout behavior; QTSM config/resolution/format fallback and idempotent release).
- **Verification:** characterization runner PASS; compile all three pipelines; format tests PASS; shadow regression compare PASS (old path unchanged).
- **Rollback:** revert Phase 2 commit; Phase 1 contracts and old paths remain.
- **Shippable commit:** `refactor(runtime): implement shadow caster tracker and QTSM resources`.

### Phase 3 — Callers (reviewable groups, both paths green until the last group)

- **Group 3a (mesh-caster callers):** Switch `GaussianSplatShadowRenderer.cs` (lifecycle cleanup, `IsRenderNeeded`, `RenderShadowFaces`, `BindShadowMaps`-adjacent caster state), `.MeshCasters.cs` draw paths, and `.MultiLight.cs` caster collection/draw paths to `ShadowMeshCasterTracker`. Verification: full gate incl. shadow regression compare; rollback this group commit only.
- **Group 3b (QTSM callers):** Switch `.Qtsm.cs`, `.MultiLight.cs`, `GaussianSplatShadowRenderer.cs`, and mesh-depth drawing to `ShadowQtsmResources`; remove direct field access in callers while keeping old definitions until cleanup. Verification: full gate; rollback this group commit only.
- **Shippable commits:** `refactor(runtime): route mesh shadow caster paths through tracker`, then `refactor(runtime): route QTSM lifecycle through resources`.

### Phase 4 — Tests and boundary locks

- **Work:** Extend `GaussianSplatShadowCharacterizationTests.cs` with boundary locks for the new seams: order-independent caster state hash, skinned-bone rebind detection, untracked-dynamic flag, cutout/material-hash sensitivity, QTSM resolution/format fallbacks, release/retired-texture idempotence, and complete temporal hash field coverage (every field in the hash input list must change the hash when mutated). No production code deletion in this phase.
- **Verification:** characterization runner, format runner, shader gate, compile gate, shadow regression compare; record commands and outputs.
- **Rollback:** revert Phase 4 commit; phase 3 callers remain tested by existing gates.
- **Shippable commit:** `test(editor): lock shadow collaborator boundaries`.

### Phase 5 — Cleanup

- **Work:** Delete moved legacy code from `GaussianSplatShadowRenderer.cs`, remove obsolete partial files `GaussianSplatShadowRenderer.MeshCasters.cs` and `GaussianSplatShadowRenderer.Qtsm.cs` plus their `.meta` files, delete dead helpers/fields (e.g. old `ReleaseTexture`/field duplicates after checking references), update `docs/tech-debt-ledger.md` resolution/evidence, cut tag `v2.0.0-shadow.2-pre-shadow-collab-cleanup` before deletion as the rollback point. No production code deletion before this phase.
- **Verification:** full gate (characterization, format, shadow regression, shader gate, Unity compile for BiRP/URP/HDRP) + dead-code sweep (`grep` for removed symbols across `package/` must return zero source references); rollback restores deleted/legacy files from the pre-cleanup tag.
- **Shippable commit:** `refactor(runtime): remove legacy shadow renderer partials`.

### Approval gate

This plan stops here. Implementation of any phase requires the user's explicit go — whole plan or a named phase/group. If whole-plan execution is approved, phases 1–5 can be run through `dag-ulw`/`omh_dag` with phase dependencies as `depends_on` and each phase's verification command as its verify node's command; note `dag-ulw` does not commit or roll back automatically, so per-phase commits/rollback tags are cut after the run (or run phase by phase if per-phase approval is preferred).

## 4. Files table

| Path | Action | Phase | Blocks / blocked-by |
|---|---|---|---|
| `docs/refactor-plan-shadow-collaborators.md` | create | plan | — |
| `docs/RefImages/shadow-regression/shadow-on.png` | create | 0 | — |
| `docs/RefImages/shadow-regression/shadow-off.png` | create | 0 | — |
| `package/Editor/GaussianSplatShadowCharacterizationTests.cs` | create; modify 2, 4 | 0 | blocked by 0; blocks 1–5 verification |
| `package/Editor/GaussianSplatShadowCharacterizationTests.cs.meta` | create | 0 | same as above |
| `tools/verify-shadow-characterization.ps1` | create | 0 | same as above |
| `package/Runtime/GaussianSplatShadowMeshCasterTracker.cs` | create | 1 (contract), 2 (impl) | blocked by 0; blocks 3a, 4 |
| `package/Runtime/GaussianSplatShadowMeshCasterTracker.cs.meta` | create | 1 | same |
| `package/Runtime/GaussianSplatShadowQtsmResources.cs` | create | 1 (contract), 2 (impl) | blocked by 0; blocks 3b, 4 |
| `package/Runtime/GaussianSplatShadowQtsmResources.cs.meta` | create | 1 | same |
| `package/Runtime/GaussianSplatShadowRenderer.cs` | modify | 2, 3a, 3b, 5 | blocked by 1; depends on group order 3a→3b |
| `package/Runtime/GaussianSplatShadowRenderer.MeshCasters.cs` | modify; delete | 3a; 5 | blocked by 2; delete blocked by 3a/4 |
| `package/Runtime/GaussianSplatShadowRenderer.MeshCasters.cs.meta` | delete | 5 | blocked by 3a/4 |
| `package/Runtime/GaussianSplatShadowRenderer.Qtsm.cs` | modify; delete | 3b; 5 | blocked by 2; delete blocked by 3b/4 |
| `package/Runtime/GaussianSplatShadowRenderer.Qtsm.cs.meta` | delete | 5 | blocked by 3b/4 |
| `package/Runtime/GaussianSplatShadowRenderer.MultiLight.cs` | modify | 3a, 3b, 5 | blocked by 2; 3b after 3a if shared file order |
| `docs/tech-debt-ledger.md` | modify | 5 | blocked by 3b/4 |

## 5. Explicit non-goals

- No public/serialized field, component, pipeline entry-point, or scene YAML change.
- No compute/texture shader behavior change; no alteration to QTSM sampling or shadow output.
- No streaming/LOD or format-reader changes in this refactor.
- No deletion of production code before Phase 5; no commit is made by this planning turn.
