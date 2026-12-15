# Compiles all 8 QTSM compute kernels of GaussianQuantileShadow.compute with FXC (cs_5_0) and DXC (cs_6_0).
# Fails (exit nonzero) on any compile error OR warning. Env overrides: FXC, DXC (full paths to compilers).
#
# Unity-specific 'pragma kernel' lines produce benign FXC warnings (X3568) that would trip /WX,
# so they are stripped into a temp copy of the shader before compiling (Unity does the same).
$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$shader = Join-Path $repoRoot 'package/Shaders/Resources/GaussianQuantileShadow.compute'
$includeDir = Join-Path $repoRoot 'package/Shaders/Resources'

if (-not (Test-Path $shader)) { Write-Error "Shader not found: $shader"; exit 1 }

$kernels = @(
  'CSQtsmCalcSharedLightData',
  'CSQtsmClearFace',
  'CSQtsmProjectAndCount',
  'CSQtsmPrefixSumBlocks',
  'CSQtsmPrefixSumBlockTotals',
  'CSQtsmAddBlockOffsets',
  'CSQtsmScatterTiles',
  'CSQtsmEvaluateFace'
)

function Find-Compiler([string]$envVar, [string]$exe) {
  $p = [Environment]::GetEnvironmentVariable($envVar)
  if ($p) {
    if (Test-Path $p) { return (Resolve-Path $p).Path }
    Write-Error "Env var $envVar points to missing file: $p"; exit 1
  }
  $kitBin = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10/bin'
  if (Test-Path $kitBin) {
    $versions = Get-ChildItem $kitBin -Directory |
      Where-Object { $_.Name -match '^\d+(\.\d+){3}$' } |
      Sort-Object { [version]$_.Name } -Descending
    foreach ($v in $versions) {
      $cand = Join-Path $v.FullName "x64/$exe"
      if (Test-Path $cand) { return $cand }
    }
  }
  return $null
}

$fxc = Find-Compiler 'FXC' 'fxc.exe'
$dxc = Find-Compiler 'DXC' 'dxc.exe'

if (-not $fxc) { Write-Error 'fxc.exe not found in Windows Kits (set FXC env var to override)'; exit 1 }
if (-not $dxc) { Write-Error 'dxc.exe not found in Windows Kits (set DXC env var to override)'; exit 1 }

# Preprocess: strip Unity-only '#pragma kernel' lines into a BOM-less UTF-8 temp file in the system
# temp directory; includes resolve through the /I (fxc) and -I (dxc) shader directory arguments.
$srcDir = Split-Path -Parent $shader
$srcName = Split-Path -Leaf $shader
try {
  $ppPath = Join-Path ([IO.Path]::GetTempPath()) 'qtsm_kernel_gate_tmp.hlsl'
  $lines = Get-Content $shader
  $kept = $lines | Where-Object { $_ -notmatch '^\s*#pragma\s+kernel\b' }
  [IO.File]::WriteAllLines($ppPath, [string[]]$kept, (New-Object System.Text.UTF8Encoding($false)))
} catch { Write-Error "Failed to preprocess shader: $_"; exit 1 }

$script:failed = $false
$script:passed = 0

function Invoke-Compile([string]$compilerPath, [string[]]$argList, [string]$label) {
  # Run with EAP Continue so native compiler stderr is captured, not thrown.
  $prev = $ErrorActionPreference
  $ErrorActionPreference = 'Continue'
  try {
    $out = & $compilerPath @argList 2>&1
    $text = ($out | Out-String)
    $exit = $LASTEXITCODE
  } finally { $ErrorActionPreference = $prev }
  # /WX/-WX make the compiler exit nonzero on warnings; also match any warning/error line defensively.
  $hasIssue = ($exit -ne 0) -or ($text -match '(?im)^\s*(.*:)?\s*(warning|error)\s+[A-Z]?\d')
  if ($hasIssue) {
    Write-Host ("FAIL {0} (exit={1})" -f $label, $exit)
    Write-Host $text
    $script:failed = $true
  } else {
    Write-Host ("OK   {0}" -f $label)
    $script:passed++
  }
}

Write-Host "Shader : $shader"
Write-Host "FXC    : $fxc"
Write-Host "DXC    : $dxc"
Write-Host ""

try {
  foreach ($k in $kernels) {
    Invoke-Compile $fxc @('/T','cs_5_0','/E',$k,'/WX','/nologo','/I',$includeDir,$ppPath) ("fxc  cs_5_0  $k")
    Invoke-Compile $dxc @('-T','cs_6_0','-E',$k,'-WX','-I',$includeDir,$ppPath) ("dxc  cs_6_0  $k")
  }
} finally {
  Remove-Item $ppPath -ErrorAction SilentlyContinue
}

Write-Host ""
if ($failed) { Write-Host 'RESULT: FAILED — see compiler output above'; exit 1 }
Write-Host ("RESULT: {0}/16 kernel compiles passed (0 errors, 0 warnings)" -f $script:passed); exit 0
