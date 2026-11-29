#Requires -Version 7.0
param([Parameter(Mandatory)][string]$Version, [string]$Dotnet = 'dotnet')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
$release = Join-Path $root 'release'
$results = Join-Path $release 'test-results'
$portable = Join-Path $release 'portable'
$dist = Join-Path $release 'distributables'
$exe = Join-Path $release 'win-x64/MillBeam.exe'
if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne $Version) { throw 'The built executable version changed before packaging.' }

Copy-Item -LiteralPath $exe -Destination $portable
# Test with the same files that a standalone EXE download receives. A sidecar
# DLL in the publish output would otherwise mask a missing bundled renderer.
if (Get-ChildItem -LiteralPath $portable -Filter 'MillBeam.Viewer*.dll' -File) { throw 'The single-file smoke folder contains a loose GPU library.' }
& (Join-Path $PSScriptRoot 'ci-smoke.ps1') -Executable (Join-Path $portable 'MillBeam.exe') -ResultsDirectory $results
foreach ($name in @('README.md', 'VALIDATION.txt')) {
    Copy-Item -LiteralPath (Join-Path $root $name) -Destination $portable
}
$dotnetRoot = Split-Path (Get-Command $Dotnet -ErrorAction Stop).Source -Parent
foreach ($notice in @(@('LICENSE.txt', 'DOTNET-LICENSE.txt'), @('ThirdPartyNotices.txt', 'DOTNET-NOTICES.txt'))) {
    Copy-Item -LiteralPath (Join-Path $dotnetRoot $notice[0]) -Destination (Join-Path $portable $notice[1])
}
Copy-Item -LiteralPath (Join-Path $results 'ui/ui-smoke-results.txt') -Destination (Join-Path $portable 'UI-TEST-RESULTS.txt')
Copy-Item -LiteralPath (Join-Path $results 'job-ui/job-ui-smoke-results.txt') -Destination (Join-Path $portable 'JOB-UI-TEST-RESULTS.txt')
Copy-Item -LiteralPath (Join-Path $results 'shutdown/shutdown-smoke-results.txt') -Destination (Join-Path $portable 'SHUTDOWN-TEST-RESULTS.txt')
Copy-Item -LiteralPath (Join-Path $results 'update-ui/update-ui-smoke-results.txt') -Destination (Join-Path $portable 'UPDATE-UI-TEST-RESULTS.txt')
Copy-Item -LiteralPath (Join-Path $results 'GenmitsuControl.UpdateTests.txt') -Destination (Join-Path $portable 'UPDATE-TEST-RESULTS.txt')
Copy-Item -LiteralPath $exe -Destination $dist
$zip = Join-Path $dist 'MillBeam-Windows-x64.zip'
if (Test-Path -LiteralPath $zip) { throw 'The distributable ZIP already exists; use a fresh CI checkout.' }
[IO.Compression.ZipFile]::CreateFromDirectory($portable, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
$assetNames = @('MillBeam.exe', 'MillBeam-Windows-x64.zip')
$hashes = foreach ($name in $assetNames) {
    $hash = (Get-FileHash -LiteralPath (Join-Path $dist $name) -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $name"
}
[IO.File]::WriteAllLines((Join-Path $dist 'SHA256SUMS.txt'), $hashes, [Text.UTF8Encoding]::new($false))
$metadata = [ordered]@{ version = $version; commit = $env:GITHUB_SHA; sourceRef = $env:GITHUB_REF }
$metadata | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $dist 'release-manifest.json') -Encoding utf8
Write-Host "Tested distributables ready: $dist"
