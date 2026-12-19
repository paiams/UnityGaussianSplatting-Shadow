# Requires a graphics device and a shadow demo scene with loaded splats, a light and a camera.
# Example: .\tools\verify-shadow-regression.ps1 -Scene Assets/GSTestScene.unity -ReferenceDir .\refs\urp -UpdateBaselines
# Review shadow-on.png and shadow-off.png, then omit -UpdateBaselines to compare against both required baselines.
# Omit -ReferenceDir for capture + smoke only. Use a separate baseline directory per scene, camera and pipeline.
param(
  [string]$UnityPath = "",
  [string]$Project = "GaussianExample-URP",
  [string]$Scene = "",
  [string]$ReferenceDir = "",
  [string]$OutputDir = "",
  [float]$ThresholdPsnr = 40,
  [switch]$UpdateBaselines,
  [string[]]$ExtraArgs = @()
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$projectPath = Join-Path $repoRoot "projects/$Project"
if (-not $UnityPath) { $UnityPath = $env:UNITY_EDITOR }
if (-not $UnityPath) { $UnityPath = "C:/Program Files/Unity/Hub/Editor/6000.0.81f1/Editor/Unity.exe" }
if (-not (Test-Path -LiteralPath $UnityPath -PathType Leaf)) { throw "FAIL: Unity editor not found: $UnityPath (pass -UnityPath or set UNITY_EDITOR)" }
if (-not (Test-Path -LiteralPath $projectPath -PathType Container)) { throw "FAIL: project not found: $projectPath" }
if ($ExtraArgs -contains "-quit" -or $ExtraArgs -contains "-nographics") { throw "FAIL: the asynchronous runner requires graphics and controls editor exit." }

$runPath = Join-Path ([IO.Path]::GetTempPath()) ("gs-shadow-" + [guid]::NewGuid().ToString("N"))
$logPath = "$runPath.log"
if (-not $OutputDir) { $OutputDir = $runPath }
# Resolve relative paths before Unity switches its working directory to the project.
$OutputDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDir)
$unityArgs = @(
  "-batchmode", "-projectPath", $projectPath, "-logFile", $logPath,
  "-executeMethod", "GaussianSplatting.Editor.GaussianSplatShadowRegression.RunBatch",
  "-shadowRegressionOutput", $OutputDir,
  "-shadowRegressionThresholdPsnr", $ThresholdPsnr.ToString([Globalization.CultureInfo]::InvariantCulture)
)
if ($Scene) { $unityArgs += @("-shadowRegressionScene", $Scene) }
if ($ReferenceDir) {
  $ReferenceDir = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ReferenceDir)
  $unityArgs += @("-shadowRegressionReference", $ReferenceDir)
}
if ($UpdateBaselines) { $unityArgs += "-shadowRegressionUpdateBaselines" }
$unityArgs += $ExtraArgs

Write-Host "Unity log: $logPath"
Write-Host "Output: $OutputDir"
$prevEap = $ErrorActionPreference
try {
  # Wait for the GUI process; the update callback exits Unity after the report is written.
  $ErrorActionPreference = "Continue"
  & $UnityPath @unityArgs 2>&1 | Out-Null
  $exitCode = $LASTEXITCODE
} finally {
  $ErrorActionPreference = $prevEap
}

if (-not (Test-Path -LiteralPath $logPath -PathType Leaf)) { throw "FAIL: Unity produced no log at $logPath (exit=$exitCode)" }
$errorPattern = 'error CS\d+|Scripts have compiler errors|Shader error|^\s*(Error\b|Fatal error|\w+(\.\w+)*Exception:|Exception:|Aborting batchmode)|\bERROR:|\[ShadowRegression\] FAIL'
# Match only the two optional lookups allowed by verify-shadow-characterization.ps1.
$optionalLicensing = '^\[Licensing::(?:Module\] Error: Access token is unavailable; failed to update|Client\] Error: Code 404 while processing request \(status: Found 0 entitlement groups and 0 free entitlements matching requested entitlement ids\))$'
$issues = @(Select-String -LiteralPath $logPath -Pattern $errorPattern | ForEach-Object { $_.Line.Trim() } |
    Where-Object { $_ -cnotmatch $optionalLicensing } | Select-Object -Unique)
# A zero exit without the completion marker (e.g. early editor shutdown) is not a pass.
$completed = Select-String -LiteralPath $logPath -SimpleMatch '[ShadowRegression] PASS' -Quiet
$reportPath = Join-Path $OutputDir 'report.json'
if ($exitCode -ne 0 -or $issues.Count -gt 0 -or -not $completed -or -not (Test-Path -LiteralPath $reportPath -PathType Leaf)) {
  Write-Host "FAIL $Project shadow regression (exit=$exitCode, completed=$completed) - log: $logPath"
  $issues | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }
  exit 1
}
$report = Get-Content -LiteralPath $reportPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($report.passed -ne $true) { throw "FAIL: $reportPath did not report success. Log: $logPath" }
Write-Host "PASS $Project shadow regression ($($report.mode)) - report: $reportPath - log: $logPath"
exit 0
