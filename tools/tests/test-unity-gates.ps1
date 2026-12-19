# SPDX-License-Identifier: MIT
# Offline contract tests. Never start the Unity editor or dispatch a workflow.
param([string]$ScratchRoot = [IO.Path]::GetTempPath())
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)

function Assert-Check([bool]$Ok, [string]$Description) {
    if (-not $Ok) { throw $Description }
}

function Assert-Rejected([scriptblock]$Action, [string]$Reason) {
    try { & $Action } catch {
        if ($_.Exception.Message -notmatch $Reason) { throw }
        return
    }
    throw "Expected rejection: $Reason"
}

$workflow = Join-Path $repo '.github/workflows/unity-gates.yml'
$policy = if (Test-Path -LiteralPath $workflow) { [IO.File]::ReadAllText($workflow).Replace("`r", '') } else { '' }
Assert-Check ($policy -cmatch '(?m)^on:\n  workflow_dispatch:\n\npermissions: \{\}$') 'Missing manual-only, default-deny licensed workflow'
Assert-Check ($policy -cnotmatch 'pull_request|push:|workflow_call|secrets\.|continue-on-error|always\(|: write') 'Unsafe workflow trigger, permission, or failure bypass'
Assert-Check ($policy -cmatch '(?m)^  verify:\n    needs: authorize\n    if: >-\n') 'Missing pre-runner authorization dependency'
$expected = @"
github.event_name == 'workflow_dispatch' &&
github.repository == 'paiams/UnityGaussianSplatting-Shadow' &&
github.ref_protected == true &&
(github.ref == 'refs/heads/main' || github.ref == 'refs/heads/develop') &&
vars.ENABLE_UNITY_GATES == 'true'
"@
$guard = [regex]::Match($policy, '(?m)^    if: >-\n((?:      .+\n)+)').Groups[1].Value
Assert-Check (($guard.Trim() -replace '\s+', ' ') -ceq ($expected -replace '\s+', ' ')) 'Unsafe protected-ref allowlist or missing opt-in'
Assert-Check ($policy -cmatch 'uses: actions/checkout@[a-f0-9]{40}\b' -and $policy.Contains('ref: ${{ github.sha }}') -and $policy.Contains('persist-credentials: false')) 'Unsafe checkout'
Assert-Check ($policy.Contains('contents: read') -and $policy.Contains('concurrency:') -and $policy.Contains('timeout-minutes: 180') -and $policy.Contains('tools/verify-unity-gates.ps1')) 'Missing job controls or gate invocation'
Assert-Check ($policy.Contains('group: unity-trusted') -and $policy.Contains('labels: [self-hosted, Windows, X64, unity-gpu]')) 'Licensed runner is not isolated'
Assert-Check ($policy.Contains('ENABLE_UNITY_GATES: ${{ vars.ENABLE_UNITY_GATES }}') -and $policy.Contains('runs-on: ubuntu-latest')) 'Authorization must run away from the licensed runner'

# Bind the tested guard to the hosted preflight without executing arbitrary YAML as code.
$body = [regex]::Match($policy, '(?m)^        run: \|\n((?:          .+\n)+)').Groups[1].Value
$authorize = {
    if ($request.GITHUB_EVENT_NAME -cne 'workflow_dispatch' -or
        $request.GITHUB_REPOSITORY -cne 'paiams/UnityGaussianSplatting-Shadow' -or
        $request.GITHUB_REF_PROTECTED -ne 'true' -or
        $request.GITHUB_REF -cnotin @('refs/heads/main', 'refs/heads/develop') -or
        $request.ENABLE_UNITY_GATES -cne 'true') {
        throw 'Licensed Unity gates disabled or untrusted dispatch.'
    }
}
$actual = $body.Replace('$env:', '$request.').Trim() -replace '\s+', ' '
Assert-Check ($actual -ceq ($authorize.ToString().Trim() -replace '\s+', ' ')) 'Hosted authorization changed'
$request = @{ GITHUB_EVENT_NAME = 'workflow_dispatch'; GITHUB_REPOSITORY = 'paiams/UnityGaussianSplatting-Shadow';
    GITHUB_REF_PROTECTED = 'true'; GITHUB_REF = 'refs/heads/main'; ENABLE_UNITY_GATES = 'true' }
& $authorize
$request.GITHUB_REF = 'refs/heads/develop'
& $authorize
foreach ($bad in @(
    @{ GITHUB_EVENT_NAME = 'pull_request' }, @{ GITHUB_EVENT_NAME = 'pull_request_target' },
    @{ GITHUB_REPOSITORY = 'fork/UnityGaussianSplatting-Shadow' }, @{ GITHUB_REF_PROTECTED = 'false' },
    @{ GITHUB_REF = 'refs/tags/main' }, @{ GITHUB_REF = 'refs/heads/Main' }, @{ GITHUB_REF = 'refs/heads/develop/evil' },
    @{ GITHUB_REF = 'refs/pull/1/merge' }, @{ ENABLE_UNITY_GATES = '' }, @{ ENABLE_UNITY_GATES = 'false' }
)) {
    $field = @($bad.Keys)[0]
    $old = $request[$field]
    $request[$field] = $bad[$field]
    Assert-Rejected { & $authorize } 'disabled or untrusted'
    $request[$field] = $old
}

$gate = Join-Path $repo 'tools/verify-unity-gates.ps1'
$source = if (Test-Path -LiteralPath $gate) { [IO.File]::ReadAllText($gate) } else { '' }
Assert-Check ($source.Contains('Assert-UnityLog') -and $source -cnotmatch '-UpdateBaselines|-shadowRegressionUpdateBaselines') 'Missing fail-closed, compare-only Unity log validation'
. $gate -ScratchRoot $ScratchRoot

$engine = 'Initialize engine version: 6000.0.81f1 (6238fec1e98f)'
$gpu = "$engine`n    Renderer: NVIDIA GPU"
$marker = '[StreamingTests] PASS'
$sort = '[SharedSort] PASS: 2 chunks, 1024 -> 512 -> 1024 splats'
$good = "$gpu`n$sort`n$marker"
Assert-UnityLog $good $marker
Assert-Rejected { Assert-UnityLog "$engine`nStart importing (ScriptedImporter)DirectoryNotFoundException: missing`nExiting batchmode successfully now!" '' } 'diagnostic'
Assert-Rejected { Assert-UnityLog "$engine`nAsset import failed, missing graph`nExiting batchmode successfully now!" '' } 'diagnostic'
Assert-Rejected { Assert-UnityLog "$gpu`n$marker" $marker } 'SharedSort'
Assert-Rejected { Assert-UnityLog "$good`n[SharedSort] SKIP" $marker } 'diagnostic'
Assert-UnityLog "$good`n[Licensing::Module] Error: Access token is unavailable; failed to update" $marker
Assert-Rejected { Assert-UnityLog "$good`n[Licensing::Module] Error: activation failed" $marker } 'diagnostic'
Assert-Rejected { Assert-UnityLog "$good`n[Licensing::Module] Error: Access token is unavailable; failed to update (fatal)" $marker } 'diagnostic'
Assert-UnityLog "$engine`nExiting batchmode successfully now!" ''
foreach ($line in @('', '[WizardTests] PASS', '[StreamingTests] pass', '[StreamingTests] PASS extra', 'prefix [StreamingTests] PASS')) {
    Assert-Rejected { Assert-UnityLog "$gpu`n$line" $marker } 'completion'
}
foreach ($line in @('error CS0101', 'warning CS0649', 'Scripts have compiler errors', 'Shader warning', 'Shader error',
        'Compilation failed', 'Error: bad run', 'InvalidOperationException: bad run', '[StreamingTests] SKIP', '[StreamingTests] case: FAIL')) {
    Assert-Rejected { Assert-UnityLog "$good`n$line" $marker } 'diagnostic'
}
Assert-Rejected { Assert-UnityLog $engine '' } 'completion'
Assert-Rejected { Assert-UnityLog $good.Replace('81f1','82f1') $marker } 'version'
Assert-Rejected { Assert-UnityLog $good.Replace('NVIDIA GPU','Null Device') $marker } 'graphics'
Assert-Rejected { Assert-UnityLog "$engine`n$marker" $marker } 'graphics'

$startDir = (Get-Location).Path
$temp = Join-Path $ScratchRoot ('test gates ' + [guid]::NewGuid().ToString('N').Substring(0, 10))
[void](New-Item -ItemType Directory -Path $temp)
try {
    $ps = Join-Path $PSHOME 'powershell.exe'
    $captured = Invoke-GateProcess $ps @('-NoProfile', '-Command', 'Write-Output 123') $temp $temp 15 -Capture
    Assert-Check ($captured.Trim() -ceq '123') 'Lost child process output'
    Assert-Rejected { Invoke-GateProcess $ps @('-NoProfile', '-Command', 'exit 7') $temp $temp 15 } 'exit 7'
    Assert-Rejected { Invoke-GateProcess $ps @('-NoProfile', '-Command', 'Start-Sleep 30') $temp $temp 1 } 'timed out'
    $since = [datetime]::UtcNow
    Assert-Rejected { Read-GateFile $temp 'check*.log' $since } 'expected one'
    $file = Join-Path $temp 'check.log'
    [IO.File]::WriteAllText($file, '')
    Assert-Rejected { Read-GateFile $temp 'check*.log' $since } 'empty'
    [IO.File]::WriteAllText($file, $good)
    Assert-Check ((Read-GateFile $temp 'check*.log' $since) -ceq $good) 'Fresh log rejected'
    [IO.File]::SetLastWriteTimeUtc($file, $since.AddHours(-1))
    Assert-Rejected { Read-GateFile $temp 'check*.log' $since } 'stale'
    [IO.File]::WriteAllText((Join-Path $temp 'check2.log'), $good)
    Assert-Rejected { Read-GateFile $temp 'check*.log' $since } 'expected one'

    # Real local export, no Unity, no project caches or local settings imported.
    $work = Join-Path $temp 'w'
    New-GateWorkspace $repo $work 60
    $refs = Join-Path $work 'docs/RefImages/shadow-regression'
    $cases = foreach ($name in @('shadow-on', 'shadow-off')) {
        $ref = Join-Path $refs "$name.png"
        Assert-Check (Test-Path -LiteralPath $ref -PathType Leaf) 'Missing reference'
        @{ caseName = $name; compared = $true; passed = $true; referencePath = $ref }
    }
    $report = @{ mode = 'compare baselines'; scene = 'Assets/GSTestScene.unity'; cases = $cases;
        thresholdPsnr = 40; smokePassed = $true; passed = $true }
    Assert-Comparison $report $refs
    $report.mode = 'capture only (no reference compared)'
    Assert-Rejected { Assert-Comparison $report $refs } 'pinned comparison'
    $report.mode = 'compare baselines'
    $report.cases[1].compared = $false
    Assert-Rejected { Assert-Comparison $report $refs } 'pinned shadow-off'
    $report.cases[1].compared = 'true'
    Assert-Rejected { Assert-Comparison $report $refs } 'pinned shadow-off'
    foreach ($name in @('BiRP', 'URP', 'HDRP')) {
        $project = Join-Path $work "projects/$name"
        Assert-Check (-not (Test-Path -LiteralPath "$project/Library")) 'Imported stale assemblies'
        Assert-Check ([IO.File]::ReadAllText("$project/ProjectSettings/ProjectVersion.txt").StartsWith('m_EditorVersion: 6000.0.81f1')) 'Wrong project pin'
        Assert-Check (Test-Path -LiteralPath "$project/Packages/../../../package/package.json" -PathType Leaf) 'Broken package path'
        Assert-Check (Test-Path -LiteralPath "$project/../../docs/splats/2023_statue_embryo.spz" -PathType Leaf) 'Broken scene source path'
    }
    $copy = [IO.File]::ReadAllText("$work/tools/verify-unity-compile.ps1")
    Assert-Check ($copy -ceq [IO.File]::ReadAllText("$repo/tools/verify-unity-compile.ps1")) 'Compile wrapper was rewritten'
    Assert-Check ($source.Contains("'-KeepLogs'")) 'Successful compile logs would be deleted'
    Assert-Rejected { Assert-GatePath ('C:\' + ('x' * 85)) } 'shorter -ScratchRoot'
    Assert-GatePath ('C:\' + ('x' * 68))
    Assert-Check ((Get-Location).Path -ceq $startDir) 'Changed working directory'
} finally {
    Remove-Item -LiteralPath $temp -Recurse -Force
}
Write-Host 'PASS: trusted dispatch, failure handling and isolated Unity gate contracts (no Unity launched).'
