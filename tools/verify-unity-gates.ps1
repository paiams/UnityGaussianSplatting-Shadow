# SPDX-License-Identifier: MIT
# Run from a trusted Windows checkout. See docs/unity-gates.md for the evidence contract.
#requires -Version 5.1
[CmdletBinding()]
param(
    [string]$UnityPath = $env:UNITY_EDITOR,
    [string]$ScratchRoot = [IO.Path]::GetTempPath(),
    [ValidateRange(1, 7200)][int]$TimeoutSeconds = 1800
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 3.0

function Invoke-GateProcess([string]$File, [string[]]$Arguments, [string]$Directory,
                            [string]$TempFolder, [int]$Limit, [switch]$Capture) {
    # ProcessStartInfo.ArgumentList is not available on Windows PowerShell 5.1.
    # Only fixed switches, simple values and file paths (no final separator) are passed.
    if ($Arguments -match '["\r\n]|\\$') { throw 'Invalid process argument' }
    $info = [Diagnostics.ProcessStartInfo]::new($File, ('"' + ($Arguments -join '" "') + '"'))
    $info.UseShellExecute = $false
    $info.WorkingDirectory = $Directory
    $info.EnvironmentVariables['TEMP'] = $TempFolder
    $info.EnvironmentVariables['TMP'] = $TempFolder
    $info.RedirectStandardOutput = $Capture.IsPresent
    try { $process = [Diagnostics.Process]::Start($info) }
    catch { throw "Could not start '$File' in '$Directory': $_" }
    try {
        if ($Capture) { $output = $process.StandardOutput.ReadToEndAsync() }
        if (-not $process.WaitForExit($Limit * 1000)) {
            # A wrapper may still own a GPU editor. Kill its tree, not all Unity processes.
            try {
                $kill = [Diagnostics.Process]::Start("$env:SystemRoot\System32\taskkill.exe", "/PID $($process.Id) /T /F")
                try { if (-not $kill.WaitForExit(10000)) { $kill.Kill() } } finally { $kill.Dispose() }
            } finally {
                if (-not $process.HasExited) { $process.Kill() }
            }
            throw "$File timed out after $Limit seconds"
        }
        if ($Capture) {
            if (-not $output.Wait(5000)) { throw "$File output timed out" }
            Write-Host $output.Result
        }
        if ($process.ExitCode -ne 0) { throw "$File failed (exit $($process.ExitCode))" }
        if ($Capture) { return $output.Result }
    } finally { $process.Dispose() }
}

function Assert-GatePath([string]$Work) {
    # Unity 6000.0.81f1 can exit 0 after a failed Shader Graph import at 260 characters.
    # The pinned HDRP WaterSurfaceGradients.shadersubgraph adds 181 characters.
    if ($Work.Length -gt 78) { throw 'Use a shorter -ScratchRoot (at most 60 characters) for Unity package imports.' }
}

function New-GateWorkspace([string]$Repo, [string]$Work, [int]$Limit) {
    # Use committed fixtures, not dirty project settings, ignored models or warm Libraries.
    [void](New-Item -ItemType Directory -Path $Work)
    $archive = Join-Path $Work 'fixtures.zip'
    $git = (Get-Command git.exe -CommandType Application | Select-Object -First 1).Source
    $head = (Invoke-GateProcess $git @('rev-parse', '--verify', 'HEAD') $Repo $Work $Limit -Capture).Trim()
    $fixtures = @('docs/splats/2023_statue_embryo.spz', 'docs/RefImages/shadow-regression')
    Invoke-GateProcess $git (@('archive', '--format=zip', "--output=$archive", $head, '--') + $fixtures) $Repo $Work $Limit
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $Work)
    Remove-Item -LiteralPath $archive
    # Extract directly into short names. Renaming freshly extracted directories can
    # fail on Windows while a file is open. Preserve the depth of relative paths.
    $projects = [ordered]@{ BiRP = 'GaussianExample'; URP = 'GaussianExample-URP'; HDRP = 'GaussianExample-HDRP' }
    foreach ($project in $projects.Keys) {
        $tree = "${head}:projects/$($projects[$project])"
        Invoke-GateProcess $git @('archive', '--format=zip', "--output=$archive", $tree) $Repo $Work $Limit
        [IO.Compression.ZipFile]::ExtractToDirectory($archive, "$Work/projects/$project")
        Remove-Item -LiteralPath $archive
    }
    # Test the current package (including new files), not a second copy of HEAD.
    Copy-Item -LiteralPath (Join-Path $Repo 'package') -Destination $Work -Recurse -Force
    [void](New-Item -ItemType Directory -Path "$Work/tools")
    foreach ($tool in @('compile-qtsm-kernels', 'verify-unity-compile', 'verify-format-readers',
                         'verify-shadow-characterization', 'verify-shadow-regression')) {
        Copy-Item -LiteralPath "$Repo/tools/$tool.ps1" -Destination "$Work/tools"
    }

    $version = 'ProjectSettings/ProjectVersion.txt'
    foreach ($project in $projects.Keys) {
        $base = Join-Path $Work "projects/$project"
        $pin = [IO.File]::ReadAllLines("$base/$version")[0]
        if ($project -ceq 'BiRP' -and $pin -ceq 'm_EditorVersion: 2022.3.62f3') {
            Copy-Item -LiteralPath "$Work/projects/URP/$version" -Destination "$base/$version" -Force
            $pin = [IO.File]::ReadAllLines("$base/$version")[0]
        }
        if ($pin -cne 'm_EditorVersion: 6000.0.81f1') { throw "Unexpected $project version: $pin" }
        if (Test-Path -LiteralPath "$base/Library") { throw "Unexpected Library in $project" }
        $manifest = [IO.File]::ReadAllText("$base/Packages/manifest.json") | ConvertFrom-Json
        if ($manifest.dependencies.'org.nesnausk.gaussian-splatting' -cne 'file:../../../package') {
            throw "Unexpected package reference in $project"
        }
    }
    foreach ($asset in @('docs/splats/2023_statue_embryo.spz', 'projects/URP/Assets/GSTestScene.unity',
                          'docs/RefImages/shadow-regression/shadow-on.png', 'docs/RefImages/shadow-regression/shadow-off.png')) {
        if ((Get-Item -LiteralPath "$Work/$asset").Length -eq 0) { throw "Empty fixture: $asset" }
    }
}

function Read-GateFile([string]$Folder, [string]$Filter, [datetime]$Since) {
    $files = @(Get-ChildItem -LiteralPath $Folder -Filter $Filter -File)
    if ($files.Count -ne 1) { throw "Expected one $Filter in $Folder, got $($files.Count)" }
    $file = $files[0]
    if ($file.LastWriteTimeUtc -lt $Since) { throw "Stale evidence: $file" }
    $text = [IO.File]::ReadAllText($file.FullName)
    if ([string]::IsNullOrWhiteSpace($text)) { throw "Empty evidence: $file" }
    return $text
}

function Assert-UnityLog([string]$Text, [string]$Marker) {
    if ($Text -cnotmatch '(?m)^Initialize engine version: 6000\.0\.81f1 \(6238fec1e98f\)\s*$') {
        throw 'Missing or incorrect Unity engine version'
    }
    # Same two optional entitlement lookups as verify-shadow-characterization.ps1.
    # Do not mask other licensing errors or override any wrapper's failure.
    $optional = '^\[Licensing::(?:Module\] Error: Access token is unavailable; failed to update|Client\] Error: Code 404 while processing request \(status: Found 0 entitlement groups and 0 free entitlements matching requested entitlement ids\))$'
    $issue = '\b(error|warning)\s+(CS|BC|IL|BURST)\d+|Scripts have compiler errors|Shader (error|warning)|failed to compile|compilation failed|' +
             '^\s*(Error\b|Fatal error|Aborting batchmode|SKIP(PED)?\b)|\bERROR:|\b[\w.]*Exception:|Asset import failed|' +
             '\[(\w+Tests|SharedSort|ShadowChar|ShadowRegression)\].*\b(FAIL(ED)?|SKIP(PED)?)\b'
    foreach ($line in ($Text -split '\r?\n')) {
        if ($line -match $issue -and $line.Trim() -cnotmatch $optional) { throw "Unity diagnostic: $line" }
    }
    if ($Marker) {
        if ($Text -notmatch '(?m)^[ \t]*Renderer:[ \t]*\S' -or
            $Text -match '(?m)^[ \t]*(Renderer:\s*(Null|Microsoft Basic Render|WARP)|-(nographics|quit)\s*$)') {
            throw 'Missing hardware graphics device or invalid batch flags'
        }
        $completion = '(?m)^[ \t]*' + [regex]::Escape($Marker) + '[ \t]*\r?$'
    } else {
        $completion = '(?m)^(Exiting batchmode successfully now!|Batchmode quit successfully invoked - shutting down!)\s*$'
    }
    if ($Text -cnotmatch $completion) { throw "Missing Unity completion: $Marker" }
    if ($Marker -ceq '[StreamingTests] PASS' -and
        $Text -cnotmatch '(?m)^\[SharedSort\] PASS: 2 chunks, 1024 -> 512 -> 1024 splats\r?$') {
        throw 'Missing SharedSort result for the streaming fixture'
    }
}

function Assert-Comparison($Report, [string]$References) {
    if ($Report.mode -cne 'compare baselines' -or $Report.scene -cne 'Assets/GSTestScene.unity' -or
        $Report.thresholdPsnr -ne 40 -or -not [object]::Equals($Report.passed, $true) -or
        -not [object]::Equals($Report.smokePassed, $true) -or $Report.cases.Count -ne 2) {
        throw 'Missing successful pinned comparison'
    }
    foreach ($name in @('shadow-on', 'shadow-off')) {
        $items = @($Report.cases | Where-Object { $_.caseName -ceq $name })
        if ($items.Count -ne 1 -or -not [object]::Equals($items[0].compared, $true) -or
            -not [object]::Equals($items[0].passed, $true) -or
            $items[0].referencePath -ne (Join-Path $References "$name.png")) {
            throw "Missing comparison against pinned $name"
        }
    }
}

function Invoke-UnityGates {
    if (-not $UnityPath) { $UnityPath = 'C:/Program Files/Unity/Hub/Editor/6000.0.81f1/Editor/Unity.exe' }
    $editor = (Get-Item -LiteralPath $UnityPath).FullName
    if ($editor -notmatch '\\6000\.0\.81f1\\Editor\\Unity\.exe$') { throw 'Expected the pinned Unity 6000.0.81f1 Hub editor' }
    $repo = Split-Path -Parent $PSScriptRoot
    $root = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($ScratchRoot)
    $run = Join-Path $root ('gs-' + [guid]::NewGuid().ToString('N').Substring(0, 12))
    if ($run.StartsWith("$repo\", [StringComparison]::OrdinalIgnoreCase)) { throw 'Scratch must be outside the repository' }
    $work = Join-Path $run 'w'
    Assert-GatePath $work
    [void](New-Item -ItemType Directory -Path $run)
    $logs = Join-Path $run 'logs'
    [void](New-Item -ItemType Directory -Path $logs)
    Write-Host "Unity gate evidence: $run"
    $urp = 'URP'
    $ps = Join-Path $env:SystemRoot 'System32/WindowsPowerShell/v1.0/powershell.exe'
    function Invoke-Wrapper([string]$Tool, [string[]]$Options, [switch]$Capture) {
        $params = @('-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass', '-File', "$work/tools/$Tool.ps1")
        Invoke-GateProcess $ps ($params + $Options) $work $logs $TimeoutSeconds -Capture:$Capture
    }
    try {
        New-GateWorkspace $repo $work $TimeoutSeconds
        $result = Invoke-Wrapper 'compile-qtsm-kernels' @() -Capture
        if ($result -cnotmatch '(?m)^RESULT: 16/16 kernel compiles passed \(0 errors, 0 warnings\)\s*$') { throw 'Incomplete QTSM gate' }
        $shader = [IO.File]::ReadAllText("$work/package/Shaders/Resources/GaussianQuantileShadow.compute")
        $kernels = [regex]::Matches($shader, '(?m)^\s*#pragma kernel (\w+)')
        if ($kernels.Count -ne 8) { throw 'Review expected QTSM kernel set' }
        foreach ($kernel in $kernels) {
            foreach ($profile in @('fxc  cs_5_0', 'dxc  cs_6_0')) {
                $ok = "OK   $profile  $($kernel.Groups[1].Value)"
                if (($result -split '\r?\n') -cnotcontains $ok) { throw "Missing shader result: $ok" }
            }
        }
        foreach ($name in @('BiRP', $urp, 'HDRP')) {
            Write-Host "Compiling $name"
            $since = [datetime]::UtcNow
            Invoke-Wrapper 'verify-unity-compile' @('-UnityPath', $editor, '-Projects', $name, '-KeepLogs')
            Assert-UnityLog (Read-GateFile $logs "gs-unity-compile-$name.log" $since) ''
            foreach ($assembly in @('GaussianSplatting.dll', 'GaussianSplattingEditor.dll')) {
                $dll = Get-Item -LiteralPath "$work/projects/$name/Library/ScriptAssemblies/$assembly"
                if ($dll.Length -eq 0 -or $dll.LastWriteTimeUtc -lt $since) { throw "Missing fresh $name $assembly" }
            }
        }

        $options = @('-UnityPath', $editor, '-Project', $urp)
        $since = [datetime]::UtcNow
        Invoke-Wrapper 'verify-format-readers' $options
        Assert-UnityLog (Read-GateFile $logs 'gs-formats-*.log' $since) '[FormatTests] PASS'
        $since = [datetime]::UtcNow
        Invoke-Wrapper 'verify-shadow-characterization' $options
        Assert-UnityLog (Read-GateFile $logs 'gs-shadowchar-*.log' $since) '[ShadowChar] PASS'

        $refs = Join-Path $work 'docs/RefImages/shadow-regression'
        $out = Join-Path $run 'comparison'
        $since = [datetime]::UtcNow
        Invoke-Wrapper 'verify-shadow-regression' ($options + @('-Scene', 'Assets/GSTestScene.unity',
            '-ReferenceDir', $refs, '-OutputDir', $out, '-ThresholdPsnr', '40'))
        $reportPath = Join-Path $out 'report.json'
        Assert-UnityLog (Read-GateFile $logs 'gs-shadow-*.log' $since) "[ShadowRegression] PASS (compare baselines): $reportPath"
        Assert-Comparison ((Read-GateFile $out 'report.json' $since) | ConvertFrom-Json) $refs

        # Play-mode and graphics tests own editor exit. Never add -quit or -nographics.
        foreach ($suite in @('StreamingTests', 'WizardTests', 'CollisionTests')) {
            Write-Host "Running $urp $suite"
            $log = Join-Path $logs "$suite.log"
            $method = "GaussianSplatting.Editor.GaussianSplat$suite.RunBatch"
            $since = [datetime]::UtcNow
            Invoke-GateProcess $editor @('-batchmode', '-projectPath', "$work/projects/$urp", '-logFile', $log,
                '-executeMethod', $method) $work $logs $TimeoutSeconds
            Assert-UnityLog (Read-GateFile $logs "$suite.log" $since) "[$suite] PASS"
            Write-Host "[$suite] PASS"
        }
    } finally {
        if (Test-Path -LiteralPath $work) { Remove-Item -LiteralPath $work -Recurse -Force }
    }
    Write-Host 'RESULT: all licensed Unity gates passed'
}

# Dot-sourcing exposes the validators to the non-Unity contract tests only.
if ($MyInvocation.InvocationName -ne '.') { Invoke-UnityGates }
