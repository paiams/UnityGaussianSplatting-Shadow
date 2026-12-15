# Tech Debt Ledger (`tech_debt_ledger/v1`)

- **Audit date:** 2026-12-15 (first audit: `f97db4f`; reconciliation after `feature/quality-gates`)
- **Audited tree:** `feature/quality-gates` based on `origin/develop` @ `9812dbd`

## Reconciliation

### RESOLVED

| id | resolution | evidence |
| --- | --- | --- |
| `error.config.missing-resource-diagnostics` | `GaussianSplatRenderingOptions.EnsureResources` now logs one error naming each missing resource and its `Resources/<asset>` path. | commit `3361769` |
| `perf.runtime.mesh-caster-scan-every-frame` | Scene renderer list, per-caster material hashes and skinned pose hashes are cached per rendered frame and reused across multi-light slots and legacy calls; scene lookup happens once per frame via `GetSceneMeshRenderers()`. | commit `8fcae10` |
| `consistency.pipeline.shadow-bind-glue-duplicated` | All three pipelines call `GaussianSplatShadowRenderer.BakeBindAndApplyShadowMap`; HDRP's `normalizePhysicalIntensity` flag is an explicit parameter. | commits `8fcae10`, `aae90aa` |
| `consistency.runtime.qtsm-raw-property-strings` | 19 QTSM compute/texture property names promoted to `static readonly int` IDs. | commit `8fcae10` |
| `error.runtime.shadow-caster-disables-component` | `EnsureShadowCasterMaterial` returns failure and logs once; it no longer sets `enabled = false` from the render path. | commit `8fcae10` |
| `consistency.runtime.korean-only-package-strings` | All 58 Korean Inspector tooltips/headers and runtime log strings translated to English. | commit `8fcae10` |
| `deps.package.unity-version-metadata` | Compatibility matrix documented in `docs/render-pipeline-integration.md`, `readme.md`, `readme.ko.md`; `package.json` keeps upstream `2022.3` floor intentionally. | docs commit |

### CARRIED

| id | dimension | file:line | severity | effort | recommendation |
| --- | --- | --- | --- | --- | --- |
| `arch.runtime.shadow-renderer-god-class` | Architectural decay | `package/Runtime/GaussianSplatShadowRenderer.cs:1` (1,652 lines; partial files `MultiLight` 757, `Qtsm` 293, `MeshCasters` 262) | medium | L | The 2,836-line single file is split into four partial files by responsibility (partial split done). Remaining deepening: extract mesh-caster tracking and QTSM resource lifecycle into independent collaborators with explicit contracts; schedule via `omh-refactor-plan` before changing behavior. |
| `test.repo.no-ci-or-automated-tests` | Test debt | `.github/workflows/shader-compile.yml` (new) | medium | M | Shader compile gate is now in CI (`tools/compile-qtsm-kernels.ps1`, 8 kernels × FXC/DXC). Still manual: Unity batchmode compile (local helper `tools/verify-unity-compile.ps1` added) and render smoke tests; add a headless render hash test and a licensed/self-hosted Unity compile job. |
| `contract.runtime.temporal-hash-manual-list` | Type & contract gaps | `package/Runtime/GaussianSplatShadowRenderer.cs` `GetTemporalShadowHash` | low | S | Hash fields are still listed manually (now split across legacy/multi-light sections); derive the hash from a shared parameter block or add a guard test. |

### NEW

- None.

## Looks Bad But Is Actually Fine

- Tracked demo assets `docs/splats/2023_statue_embryo.spz` and `docs/RefImages/*.png` are referenced by the validator and example scenes.
- `GaussianQuantileShadow.compute` wave-free SM 5.0 constraint is deliberate and enforced by the new CI shader gate.
- `GaussianSplatRenderingOptions.instance` hidden default GameObject follows the upstream resource-broker pattern.
- Local `projects/*/Packages/*.json` and `ProjectSettings/*` modifications are editor-only workspace files per `AGENTS.md` and stay uncommitted.
