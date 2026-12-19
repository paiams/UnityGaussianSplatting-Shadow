# Usage: .\tools\verify-format-readers.ps1 [-Project GaussianExample-URP] [-UnityPath C:\Unity\Editor\Unity.exe]
# Keep graphics enabled for PNG encoding/decoding. RunBatch controls editor exit.
param(
  [string]$UnityPath = $env:UNITY_EDITOR,
  [string]$Project = 'GaussianExample-URP'
)

$ErrorActionPreference = 'Stop'
$projectPath = Join-Path (Split-Path -Parent $PSScriptRoot) "projects/$Project"
if (-not $UnityPath) { $UnityPath = 'C:/Program Files/Unity/Hub/Editor/6000.0.81f1/Editor/Unity.exe' }
if (-not (Test-Path -LiteralPath $UnityPath -PathType Leaf)) { throw "FAIL: Unity editor not found: $UnityPath (pass -UnityPath or set UNITY_EDITOR)" }
if (-not (Test-Path -LiteralPath $projectPath -PathType Container)) { throw "FAIL: project not found: $projectPath" }

$logPath = Join-Path ([IO.Path]::GetTempPath()) ("gs-formats-" + [guid]::NewGuid().ToString('N') + '.log')
$unityArgs = @(
  '-batchmode', '-projectPath', $projectPath, '-logFile', $logPath,
  '-executeMethod', 'GaussianSplatting.Editor.GaussianSplatFormatTests.RunBatch'
)
Write-Host "Unity log: $logPath"
try {
  # Pipe native output to wait for the GUI process on Windows.
  $ErrorActionPreference = 'Continue'
  & $UnityPath @unityArgs 2>&1 | Out-Null
  $exitCode = $LASTEXITCODE
} finally {
  $ErrorActionPreference = 'Stop'
}

if (-not (Test-Path -LiteralPath $logPath -PathType Leaf)) { throw "FAIL: Unity produced no log at $logPath (exit=$exitCode)" }
$errorPattern = 'error CS\d+|Scripts have compiler errors|Shader error|^\s*(Error\b|Fatal error|[\w.]*Exception:|Aborting batchmode)|\bERROR:|\[FormatTests\].*\bFAIL\b'
# Match only the two optional lookups allowed by verify-shadow-characterization.ps1.
$optionalLicensing = '^\[Licensing::(?:Module\] Error: Access token is unavailable; failed to update|Client\] Error: Code 404 while processing request \(status: Found 0 entitlement groups and 0 free entitlements matching requested entitlement ids\))$'
$issues = @(Select-String -LiteralPath $logPath -Pattern $errorPattern | ForEach-Object { $_.Line.Trim() } |
    Where-Object { $_ -cnotmatch $optionalLicensing } | Select-Object -Unique)
$completed = Select-String -LiteralPath $logPath -Pattern '^\s*\[FormatTests\] PASS\s*$' -CaseSensitive -Quiet
if ($exitCode -ne 0 -or $issues.Count -gt 0 -or -not $completed) {
  Write-Host "FAIL $Project format readers (exit=$exitCode, completed=$completed) - log: $logPath"
  $issues | Select-Object -First 40 | ForEach-Object { Write-Host "  $_" }
  exit 1
}
Write-Host "PASS $Project format readers - log: $logPath"
exit 0
