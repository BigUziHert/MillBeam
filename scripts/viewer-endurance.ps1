#Requires -Version 7.0
<#
Runs the offline viewer against synthetic G-code representing at least 24 hours of
machining. WallSeconds is actual test time, unrelated to the machining estimate.
Each pass covers a dense raster, a weave with many rapids, and expanded G2/G3 helices.
Additional files must also have an estimated machining duration of at least 24 hours.

Example:
  ./scripts/viewer-endurance.ps1 -Executable ./GenmitsuControl.Desktop/bin/Release/net8.0-windows/MillBeam.exe `
      -ResultsDirectory ./ui-test-results/extreme-viewer -WallSeconds 300 -CaseSeconds 36

The app never creates a controller. Close its test window or create stop.txt in the
results directory to stop early; a stopped run is not recorded as a passing run.
JSONL checkpoints and an atomically replaced summary preserve partial results.
WaitForReady shows the empty viewer and waits for ready.txt before measured work.
ReferenceRapids selects serial legacy rapid rasterization for same-binary A/B runs.
ForceCpu exercises the software fallback. LogicalProcessors limits this child process
and the .NET worker budget; it does not emulate a laptop's CPU, GPU or memory speed.
FullResolutionRapids disables the low-CPU interactive bitmap cap for controlled A/B tests.
CpuRapids disables optional GPU interactive rapids, retaining the exact CPU raster path
and its existing low-CPU interactive bitmap policy for same-binary control runs.
The external TimeoutSeconds watchdog includes time spent waiting for readiness.
#>
param(
    [Parameter(Mandatory)][string]$Executable,
    [Parameter(Mandatory)][string]$ResultsDirectory,
    [ValidateRange(1, 259200)][double]$WallSeconds = 300,
    [ValidateRange(10000, 2000000)][int]$Moves = 2000000,
    [ValidateRange(10, 3600)][double]$CaseSeconds = 36,
    [ValidateRange(1, 600)][double]$SampleSeconds = 15,
    [ValidateRange(30, 240)][int]$InputHz = 60,
    [ValidateRange(30, 300000)][int]$TimeoutSeconds = 900,
    [int]$Seed = 27182,
    [switch]$WaitForReady,
    [switch]$ReferenceRapids,
    [switch]$ForceCpu,
    [switch]$FullResolutionRapids,
    [switch]$CpuRapids,
    [ValidateRange(1, 64)][int]$LogicalProcessors,
    [string[]]$Files = @()
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$exe = (Resolve-Path -LiteralPath $Executable).Path
$results = [IO.Path]::GetFullPath($ResultsDirectory)
if ($TimeoutSeconds -le $WallSeconds) { throw 'TimeoutSeconds must exceed WallSeconds to allow fixture setup and completion of the final case.' }
New-Item -ItemType Directory -Path $results -Force | Out-Null
if (Test-Path -LiteralPath (Join-Path $results 'endurance-summary.json')) { throw 'Choose a new results directory to preserve earlier measurements.' }
$invariant = [Globalization.CultureInfo]::InvariantCulture
$startInfo = [Diagnostics.ProcessStartInfo]::new($exe)
$startInfo.WorkingDirectory = Split-Path $exe -Parent
$startInfo.UseShellExecute = $false
$startInfo.CreateNoWindow = $true
if ($LogicalProcessors) {
    if (-not $WaitForReady) { throw 'LogicalProcessors requires WaitForReady so affinity is set before measured work.' }
    $startInfo.Environment['DOTNET_PROCESSOR_COUNT'] = $LogicalProcessors.ToString($invariant)
}
foreach ($argument in @('--endurance-test', $results,
    '--wall-seconds', $WallSeconds.ToString($invariant), '--moves', $Moves.ToString($invariant),
    '--case-seconds', $CaseSeconds.ToString($invariant), '--sample-seconds', $SampleSeconds.ToString($invariant),
    '--seed', $Seed.ToString($invariant), '--input-hz', $InputHz.ToString($invariant))) { $startInfo.ArgumentList.Add($argument) }
if ($WaitForReady) { $startInfo.ArgumentList.Add('--wait-for-ready') }
if ($ReferenceRapids) { $startInfo.ArgumentList.Add('--reference-rapids') }
if ($ForceCpu) { $startInfo.ArgumentList.Add('--force-cpu') }
if ($FullResolutionRapids) { $startInfo.ArgumentList.Add('--full-resolution-rapids') }
if ($CpuRapids) { $startInfo.ArgumentList.Add('--cpu-rapids') }
foreach ($file in $Files) {
    $startInfo.ArgumentList.Add('--file')
    $startInfo.ArgumentList.Add((Resolve-Path -LiteralPath $file).Path)
}
$manifestPath = Join-Path $results 'run-manifest.json'
if (Test-Path -LiteralPath $manifestPath) { throw 'Choose a new results directory to preserve executable provenance.' }
[ordered]@{ executablePath = $exe; executableSha256 = (Get-FileHash -LiteralPath $exe).Hash;
    launchedUtc = [DateTimeOffset]::UtcNow; waitForReady = [bool]$WaitForReady;
    forceCpu = [bool]$ForceCpu; fullResolutionRapids = [bool]$FullResolutionRapids;
    cpuRapids = [bool]$CpuRapids; referenceRapids = [bool]$ReferenceRapids;
    logicalProcessors = $LogicalProcessors; requestedInputHz = $InputHz;
    caseSeconds = $CaseSeconds; wallSeconds = $WallSeconds; moves = $Moves; seed = $Seed } |
    ConvertTo-Json | Set-Content -LiteralPath $manifestPath
$process = [Diagnostics.Process]::Start($startInfo)
try {
    if ($LogicalProcessors) {
        # Select only CPUs already allowed for this owned child, preserving host restrictions.
        [long]$allowed = $process.ProcessorAffinity.ToInt64()
        [long]$selected = 0
        $chosen = 0
        for ($bit = 0; $bit -lt 64 -and $chosen -lt $LogicalProcessors; $bit++) {
            [long]$mask = [long]1 -shl $bit
            if (($allowed -band $mask) -ne 0) { $selected = $selected -bor $mask; $chosen++ }
        }
        if ($chosen -ne $LogicalProcessors) { throw 'Requested more logical processors than this child can use.' }
        $process.ProcessorAffinity = [IntPtr]::new($selected)
        [ordered]@{ processId = $process.Id; logicalProcessors = $LogicalProcessors;
            affinityMask = $selected.ToString('X'); dotnetProcessorCount = $LogicalProcessors;
            limitation = 'CPU budget constraint on this desktop; not laptop hardware emulation.' } |
            ConvertTo-Json | Set-Content -LiteralPath (Join-Path $results 'resource-constraint.json')
    }
    Write-Host "Offline viewer PID $($process.Id); reports: $results"
    if (-not $process.WaitForExit($TimeoutSeconds * 1000)) {
        # This handle belongs only to the offline child started above.
        $process.Kill($true)
        $process.WaitForExit()
        throw "Offline viewer exceeded the $TimeoutSeconds second watchdog. Partial JSON reports remain available."
    }
    $process.Refresh()
    $errorReport = Join-Path $results 'endurance-error.txt'
    if (Test-Path -LiteralPath $errorReport) {
        Get-Content -LiteralPath $errorReport | Write-Host
        throw 'The offline viewer wrote an error report.'
    }
    if ($process.ExitCode -ne 0) { throw "Offline viewer exited with code $($process.ExitCode)." }
    $summary = Get-Content -Raw -LiteralPath (Join-Path $results 'endurance-summary.json') | ConvertFrom-Json
    if ($summary.status -ne 'passed') { throw "Endurance status was $($summary.status), not passed." }
    Get-Content -LiteralPath (Join-Path $results 'endurance-results.txt') | Write-Host
    Write-Host ('Synchronous input-handler duration p95 {0:N2} ms; observed published-frame interval p95 {1:N2} ms; sampled peak private memory {2:N0} MiB.' -f `
        $summary.inputMilliseconds.p95, $summary.observedFrameIntervalMilliseconds.p95, ($summary.peakPrivateBytes / 1MB))
} finally {
    # Setup errors must not leave a gated test process orphaned.
    if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() }
    $process.Dispose()
}
