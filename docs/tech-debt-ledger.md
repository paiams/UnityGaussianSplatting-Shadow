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
| `arch.runtime.shadow-renderer-god-class` | `ShadowMeshCasterTracker` owns caster tracking and slice drawing; `ShadowQtsmResources` owns QTSM allocation, dispatch, retirement and release. The renderer orchestrates both. | `package/Runtime/GaussianSplatShadowMeshCasterTracker.cs`, `package/Runtime/GaussianSplatShadowQtsmResources.cs` |
| `contract.runtime.temporal-hash-manual-list` | Guard tests mutate inputs to `GetTemporalShadowHash` across legacy, point-light and multi-light paths and check stability for unchanged inputs. | `package/Editor/GaussianSplatShadowCharacterizationTests.cs` (`TestTemporalHash*`, `CheckSharedTail`) |

### CARRIED

| id | dimension | file:line | severity | effort | recommendation |
| --- | --- | --- | --- | --- | --- |
| `test.repo.no-ci-or-automated-tests` | Test debt | [Licensed Unity gates](./unity-gates.md) | medium | M | `tools/verify-unity-gates.ps1` passed locally on Unity 6000.0.81f1: three cold pipeline compiles plus URP format, shadow characterization, pinned image comparison, streaming, wizard and collision tests. Hosted shader CI is separate. Keep this item open until the opt-in workflow succeeds on a trusted, isolated GPU runner for a reviewed revision. |

### NEW

- None.

## Looks Bad But Is Actually Fine

- Tracked demo assets `docs/splats/2023_statue_embryo.spz` and `docs/RefImages/*.png` are referenced by the validator and example scenes.
- `GaussianQuantileShadow.compute` wave-free SM 5.0 constraint is deliberate and enforced by the new CI shader gate.
- `GaussianSplatRenderingOptions.instance` hidden default GameObject follows the upstream resource-broker pattern.
- Local `projects/*/Packages/*.json` and `ProjectSettings/*` modifications are editor-only workspace files per `AGENTS.md` and stay uncommitted.
