# Runs Unity batchmode script compilation for the example projects and fails on compiler errors or warnings.
# Usage: powershell.exe -NoProfile -ExecutionPolicy Bypass -File tools/verify-unity-compile.ps1 [-UnityPath <Unity.exe>] [-Projects GaussianExample,GaussianExample-URP]
# Defaults: UNITY_EDITOR env var, else Unity 6000.0.81f1 from Unity Hub, all three example projects.
param(
  [string]$UnityPath = "",
  [string[]]$Projects = @("GaussianExample", "GaussianExample-URP", "GaussianExample-HDRP"),
  [switch]$KeepLogs
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
# powershell -File passes "-Projects A,B" as a single string; normalize comma-separated input.
$Projects = @($Projects | ForEach-Object { $_ -split "," } | ForEach-Object { $_.Trim() } | Where-Object { $_ })

if (-not $UnityPath) { $UnityPath = $env:UNITY_EDITOR }
if (-not $UnityPath) { $UnityPath = "C:/Program Files/Unity/Hub/Editor/6000.0.81f1/Editor/Unity.exe" }
if (-not (Test-Path $UnityPath)) { Write-Error "Unity editor not found: $UnityPath (pass -UnityPath or set UNITY_EDITOR)"; exit 1 }

$failed = $false
foreach ($name in $Projects) {
  $projectPath = Join-Path $repoRoot "projects/$name"
  if (-not (Test-Path $projectPath)) { Write-Host "FAIL $name : project not found at $projectPath"; $failed = $true; continue }

  $logPath = Join-Path ([IO.Path]::GetTempPath()) ("gs-unity-compile-" + $name + ".log")
  if (Test-Path $logPath) { Remove-Item $logPath -Force }

  $prevEap = $ErrorActionPreference
  $ErrorActionPreference = "Continue"
  try {
    # Pipe to Out-Null so PowerShell waits for the GUI executable and captures nothing on the console.
    $unityArgs = @("-batchmode", "-nographics", "-quit", "-projectPath", $projectPath, "-logFile", $logPath)
    & $UnityPath @unityArgs 2>&1 | Out-Null
    $exitCode = $LASTEXITCODE
  } finally {
    $ErrorActionPreference = $prevEap
  }

  if (-not (Test-Path -LiteralPath $logPath -PathType Leaf)) { throw "Missing Unity compile log: $logPath (exit=$exitCode)" }
  $issues = @(Select-String -LiteralPath $logPath -Pattern 'error CS\d+|warning CS\d+|Scripts have compiler errors|Asset import failed|\b[\w.]*Exception:|Shader (error|warning)' |
    ForEach-Object { $_.Line.Trim() } | Select-Object -Unique)
  if ($exitCode -ne 0 -or $issues.Count -gt 0) {
    Write-Host ("FAIL {0} (exit={1})" -f $name, $exitCode)
    $issues | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }
    if (Test-Path $logPath) { Write-Host "  log: $logPath" }
    $failed = $true
  } else {
    Write-Host ("OK   {0}" -f $name)
    if (-not $KeepLogs) { Remove-Item -LiteralPath $logPath -Force }
  }
}

if ($failed) { Write-Host "RESULT: FAILED"; exit 1 }
Write-Host "RESULT: all Unity batchmode compiles passed (0 errors, 0 warnings)"
exit 0
