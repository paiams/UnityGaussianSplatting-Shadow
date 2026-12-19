# Licensed Unity gates

Run this only on code you trust. Unity imports the package and executes its Editor code; a disposable project copy protects your files, not your machine.

## Local run

From the repository root in Windows PowerShell 5.1:

```powershell
powershell.exe -NoProfile -File tools/verify-unity-gates.ps1
```

Use a Windows x64 desktop session with a hardware GPU and drivers that support the project's compute shaders. Install Git for Windows, the Windows SDK with x64 `fxc.exe` and `dxc.exe` (or set `FXC` and `DXC` to absolute paths), and an **already licensed** Unity Hub editor at `C:\Program Files\Unity\Hub\Editor\6000.0.81f1\Editor\Unity.exe`. For another Hub root use `-UnityPath` or `UNITY_EDITOR`, retaining the `6000.0.81f1\Editor\Unity.exe` suffix. Each log must identify that engine build. No login, activation, license export, or license return is performed by these scripts.

Allow space for three cold imports and access to the required Unity packages. Use a private local `-ScratchRoot` outside the checkout (resolved path at most 60 characters). The gate shortens the exported project names to `BiRP`, `URP` and `HDRP` and rejects longer roots before launching Unity. Otherwise package imports can fail at 260 characters even when the editor exits successfully.

Run one gate at a time. Each child process has a timeout (`-TimeoutSeconds`, default 1800); on timeout the gate attempts to stop its process tree and fails. After an interruption, check for surviving editor processes before deleting that run's scratch folder.

### Inputs and pass conditions

- The gate exports the three example projects, `docs/splats/2023_statue_embryo.spz` and `docs/RefImages/shadow-regression` from **Git HEAD**. It copies the **working tree** package and verification wrappers, so local package changes are tested but local project, model and baseline edits are not. The layout preserves `file:../../../package` from `Packages/` and `../../docs/splats/` from each project. Only in the disposable copy, BiRP's tracked `2022.3.62f3` version file is replaced by the pinned URP version file. This does not test Unity 2022.
- `compile-qtsm-kernels.ps1` must report all eight kernels with both FXC `cs_5_0` and DXC `cs_6_0`. `verify-unity-compile.ps1` runs separately for BiRP, URP and HDRP. The disposable wrapper retains its successful logs instead of deleting them. Each compile needs a fresh, clean log with a successful shutdown and fresh `GaussianSplatting.dll` and `GaussianSplattingEditor.dll` files.
- On URP, `verify-format-readers.ps1` and `verify-shadow-characterization.ps1` must finish with `[FormatTests] PASS` and `[ShadowChar] PASS`. `verify-shadow-regression.ps1` must compare `Assets/GSTestScene.unity` against **both** pinned PNGs at 40 dB PSNR. The report must confirm smoke success and both comparisons. Capture-only and baseline updates are not accepted. Investigate GPU, resolution and asset differences rather than refreshing references to make a failure pass.
- The remaining URP calls use `-batchmode -executeMethod` with graphics, **without** `-quit` or `-nographics`. The runners own editor shutdown:

  | Method | Required whole log line |
  | --- | --- |
  | `GaussianSplatting.Editor.GaussianSplatStreamingTests.RunBatch` | `[SharedSort] PASS: 2 chunks, 1024 -> 512 -> 1024 splats` and `[StreamingTests] PASS` |
  | `GaussianSplatting.Editor.GaussianSplatWizardTests.RunBatch` | `[WizardTests] PASS` |
  | `GaussianSplatting.Editor.GaussianSplatCollisionTests.RunBatch` | `[CollisionTests] PASS` |

A nonzero exit, missing or stale log, missing completion, compiler diagnostic or tagged failure/skip fails the gate. A wrapper failure is never overridden. The outer log scan recognizes the same two optional licensing lookups as the characterization wrapper. The gate prints its evidence directory and removes the disposable workspace on normal completion or failure. Review `logs/` and, when produced, `comparison/report.json` and the captures locally. Logs can contain machine and licensing details; do not publish them unredacted.

## Optional GitHub Actions run

**Leave disabled unless all isolation controls are available.** `.github/workflows/unity-gates.yml` is manual only. It provisions nothing. The normal hosted shader workflow remains separate.

1. Protect `main` and `develop` in `paiams/UnityGaussianSplatting-Shadow`. Require trusted review of all code that can run, including workflow, wrapper, package and project changes. Restrict dispatch and bypass rights. A protected-ref flag alone does not establish trust.
2. Restrict runner group `unity-trusted` **outside the workflow** to this repository and only `.github/workflows/unity-gates.yml` at `refs/heads/main` and `refs/heads/develop`. Never allow PRs, forks, arbitrary workflows, tags or other branches to target this runner. Labels and YAML conditions are not access controls for other workflows. If group/workflow restrictions are unavailable, use the local command instead.
3. Provide a clean, isolated, **ephemeral single-job** Windows GPU runner with labels `self-hosted`, `Windows`, `X64`, `unity-gpu` and the prerequisites above. Use a non-admin account, no shared writable caches, no access to developer machines, internal networks or unrelated credentials. Arrange licensing outside Actions. Do not supply credentials, serials or license files through the workflow. Destroy the instance and its disks after every job, including cancellation and timeout.
4. Only then set the repository Actions variable `ENABLE_UNITY_GATES` to exactly `true`. Do not inherit an organization-wide opt-in. Select **Actions → Licensed Unity gates → Run workflow** on a reviewed protected `main` or `develop` revision. Remove the variable or set it to `false` to disable. Do not dispatch unreviewed revisions.

The GitHub-hosted authorization job has no checkout or token permissions. It rejects denied requests before licensed scheduling, including case variants of branch names. The licensed job rechecks the conditions, checks out the dispatch SHA with read-only contents permission and no persisted checkout credentials, and serializes runs with a 180-minute job timeout. No artifacts are uploaded. A skipped, queued, cancelled or missing job is **not** verification; require a successful `verify` job for the intended SHA and the final `RESULT: all licensed Unity gates passed` line.

## Offline contract check

```powershell
powershell.exe -NoProfile -File tools/tests/test-unity-gates.ps1
```

This checks workflow policy, log/report rejection, child exits and timeout handling, and a real disposable export without starting Unity. It cannot establish runner policy, license availability, compilation, rendering or a successful Actions run. Even the licensed gate covers URP graphics only, not visual parity on BiRP/HDRP, Vulkan import, XR, optional WebP installation, a real collision scan, or performance.
