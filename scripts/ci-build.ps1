#Requires -Version 7.0
param([string]$Dotnet = 'dotnet', [switch]$BuildOnly)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path $PSScriptRoot -Parent
Set-Location -LiteralPath $root
$project = Join-Path $root 'GenmitsuControl.Desktop/GenmitsuControl.Desktop.csproj'
$baseVersion = [string]([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup.Version
if ($baseVersion -notmatch '^\d+\.\d+\.\d+$') { throw 'The desktop project needs a three-part base version.' }
if ($env:GITHUB_REF -like 'refs/tags/*') {
    if ($env:GITHUB_REF -cne "refs/tags/v$baseVersion") { throw 'A stable release tag must exactly match the desktop project version.' }
    $version = $baseVersion
} else {
    if ($env:GITHUB_REF -ceq 'refs/heads/dev') {
        git show-ref --verify --quiet "refs/tags/v$baseVersion"
        if ($LASTEXITCODE -eq 0) { throw "Stable v$baseVersion already exists. Bump the desktop Version before publishing another development build." }
        if ($LASTEXITCODE -ne 1) { throw 'Could not verify the release tags.' }
    }
    if ($env:GITHUB_RUN_NUMBER -notmatch '^[1-9]\d*$' -or $env:GITHUB_RUN_ATTEMPT -notmatch '^[1-9]\d*$') {
        throw 'CI requires a GitHub run number and attempt to create a unique dev version.'
    }
    $version = "$baseVersion-dev.$($env:GITHUB_RUN_NUMBER).$($env:GITHUB_RUN_ATTEMPT)"
}
if ($env:GITHUB_SHA -notmatch '^[0-9a-f]{40}$') { throw 'CI requires the complete source commit SHA.' }
if ($env:GITHUB_OUTPUT) { "version=$version" | Add-Content -LiteralPath $env:GITHUB_OUTPUT -Encoding utf8 }
Write-Host "Building MillBeam $version from $($env:GITHUB_SHA)"

$release = Join-Path $root 'release'
$results = Join-Path $release 'test-results'
$publish = Join-Path $release 'win-x64'
$portable = Join-Path $release 'portable'
$dist = Join-Path $release 'distributables'
foreach ($directory in @($results, $publish, $portable, $dist)) {
    New-Item -ItemType Directory -Path $directory -Force | Out-Null
}

foreach ($testProject in @('GenmitsuControl.Tests', 'GenmitsuControl.UpdateTests')) {
    & $Dotnet run --project "$testProject/$testProject.csproj" -c Release 2>&1 |
        Tee-Object -FilePath (Join-Path $results "$testProject.txt")
    if ($LASTEXITCODE -ne 0) { throw "$testProject failed with exit code $LASTEXITCODE." }
}

& $Dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true -p:DebugType=None -p:DebugSymbols=false `
    "-p:InformationalVersion=$version" -p:IncludeSourceRevisionInInformationalVersion=false `
    -o $publish 2>&1 | Tee-Object -FilePath (Join-Path $results 'publish.txt')
if ($LASTEXITCODE -ne 0) { throw "Publishing failed with exit code $LASTEXITCODE." }
$exe = Join-Path $publish 'MillBeam.exe'
$builtVersion = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
if ($builtVersion -cne $version) { throw "Executable version '$builtVersion' does not match '$version'." }

if (!$BuildOnly) { & (Join-Path $PSScriptRoot 'ci-package.ps1') -Version $version -Dotnet $Dotnet }
