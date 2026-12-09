# AGENTS.md

Repository-specific guidelines for coding agents working in `paiams/UnityGaussianSplatting-Shadow`.

## Repository, Branches & PRs
- **Target fork only:** Always target `paiams/UnityGaussianSplatting-Shadow`. Never open PRs against upstream `aras-p/UnityGaussianSplatting`. When using `gh`, always pass `-R paiams/UnityGaussianSplatting-Shadow`.
- **Branch flow:** `feature/*` → `develop` → `main`.
- **PR style:** Write PR titles and descriptions in clear English. Omit internal planning labels (e.g., `P0`, `P1`, `P2`, phase/ticket codes).
- **Clean up after merge:** Remove merged/closed feature branches and temporary worktrees; keep `main`, `develop`, and `archive/*` branches intact.

## Versioning & Releases
- **Version format:** `<upstream-version>-shadow.<N>` (e.g., `2.0.0-shadow.1`, tag `v2.0.0-shadow.1`) so upstream releases never collide with fork tags.
- **Release cadence:** Only bump `package/package.json` `"version"`, push a Git tag, and publish a GitHub Release when promoting `develop` → `main`.
- **Package identity:** Keep `"name": "org.nesnausk.gaussian-splatting"` in `package/package.json` for Unity scene/asset compatibility, and keep `"repository": "github:paiams/UnityGaussianSplatting-Shadow"`.

## Local Workspace Hygiene
- Do **not** commit, revert, or overwrite local editor-only files (`models/`, `projects/*/Packages/manifest.json`, `projects/*/Packages/packages-lock.json`, `projects/*/ProjectSettings/`).
- Do **not** leave temporary Unity test projects or benchmark scripts inside the repository; use `%TEMP%` and clean them up after verification.

## Shader, Pipeline & Verification Rules
- **QTSM SM 5.0 constraint:** Keep `package/Shaders/Resources/GaussianQuantileShadow.compute` wave-free (no `Wave*` intrinsics) and free of global CAS spin-loops so all 8 kernels compile cleanly on both FXC (`cs_5_0`) and DXC (`cs_6_0`).
- **Render pipeline parity:** Shadow pipeline changes must stay compatible across **BiRP** (`CommandBuffer` in `GaussianSplatRenderSystem.OnPreCullCamera`), **URP 17**, and **HDRP 14/17** (including bidirectional mesh shadows, MSAA, and XR paths).
- **Required checks before finishing shader/runtime changes:**
  - Compile QTSM compute kernels with FXC (`cs_5_0`) and DXC (`cs_6_0`) — 0 errors, 0 warnings.
  - Verify Unity `6000.0.81f1` batchmode compile (0 errors, 0 warnings) for affected pipelines (BiRP / URP / HDRP).
  - When modifying compute shaders, verify Vulkan (`-force-vulkan`) shader import has 0 warnings.
- **Documentation:** Keep `readme.md` and `readme.ko.md` synchronized when user-facing features, defaults, or benchmarks change.
