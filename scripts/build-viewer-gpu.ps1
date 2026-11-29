#Requires -Version 5.1
param(
    [Parameter(Mandatory)][string]$SourcePath,
    [Parameter(Mandatory)][string]$OutputDirectory,
    [ValidateSet("D3D9", "D3D11", "D3D12", "OpenGL")][string]$Backend = "D3D9",
    [switch]$RequireToolchain
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$source = Get-Item -LiteralPath $SourcePath
$output = [IO.Path]::GetFullPath($OutputDirectory)
$module = if ($Backend -eq 'D3D9') { 'MillBeam.ViewerGpu' } else { 'MillBeam.Viewer' + $Backend }
$dll = Join-Path $output ($module + '.dll')
$stamp = Join-Path $output ($module + '.inputs')
$libraries = switch ($Backend) {
    'D3D9' { 'd3d9.lib'; 'd3dcompiler.lib' }
    'D3D11' { 'd3d11.lib'; 'dxgi.lib'; 'd3dcompiler.lib' }
    'D3D12' { 'd3d12.lib'; 'dxgi.lib'; 'd3dcompiler.lib' }
    'OpenGL' { 'opengl32.lib'; 'gdi32.lib' }
}

function Unavailable([string]$Reason) {
    # A missing toolchain must never make an obsolete binary look like this build's output.
    foreach ($path in @($dll, $stamp)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    if ($RequireToolchain) { throw "MillBeam GPU viewer: $Reason" }
    Write-Warning "MillBeam GPU viewer: $Reason The CPU renderer remains available. Install the Visual Studio C++ x64 build tools and Windows SDK to enable GPU rendering."
    exit 0
}

$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
if (-not (Test-Path -LiteralPath $vswhere)) {
    $command = Get-Command vswhere.exe -ErrorAction SilentlyContinue
    if ($null -ne $command) { $vswhere = $command.Source }
}
if (-not (Test-Path -LiteralPath $vswhere)) { Unavailable 'Visual Studio discovery tool vswhere.exe was not found.' }
$installation = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if ($LASTEXITCODE -ne 0) { throw "Visual Studio discovery failed with exit code $LASTEXITCODE." }
if ([string]::IsNullOrWhiteSpace($installation)) { Unavailable 'No Visual Studio installation with the C++ x64 tools was found.' }
$toolsets = @(Get-ChildItem -LiteralPath (Join-Path $installation 'VC/Tools/MSVC') -Directory -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -match '^\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending)
$toolset = $toolsets | Where-Object {
    (Test-Path -LiteralPath (Join-Path $_.FullName 'bin/Hostx64/x64/cl.exe')) -and
    (Test-Path -LiteralPath (Join-Path $_.FullName 'lib/x64/libcmt.lib'))
} | Select-Object -First 1
if ($null -eq $toolset) { Unavailable 'The selected Visual Studio installation has no complete x64 compiler and static CRT.' }
$compilerDirectory = Join-Path $toolset.FullName 'bin/Hostx64/x64'
$compiler = Join-Path $compilerDirectory 'cl.exe'

$sdkRoots = @()
foreach ($registry in @('HKLM:/SOFTWARE/Microsoft/Windows Kits/Installed Roots',
    'HKLM:/SOFTWARE/WOW6432Node/Microsoft/Windows Kits/Installed Roots')) {
    $registered = Get-ItemProperty -LiteralPath $registry -Name KitsRoot10 -ErrorAction SilentlyContinue
    if ($null -ne $registered) { $sdkRoots += $registered.KitsRoot10 }
}
$sdkRoots += Join-Path ${env:ProgramFiles(x86)} 'Windows Kits/10'
$sdk = $null
foreach ($root in @($sdkRoots | Select-Object -Unique)) {
    $versions = @(Get-ChildItem -LiteralPath (Join-Path $root 'Include') -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^\d+\.\d+\.\d+\.\d+$' } | Sort-Object { [version]$_.Name } -Descending)
    foreach ($version in $versions) {
        $include = $version.FullName
        $lib = Join-Path $root ('Lib/' + $version.Name)
        $requiredFiles = @((Join-Path $include 'shared/d3d9.h'), (Join-Path $include 'um/d3dcompiler.h'),
            (Join-Path $include 'shared/d3d9types.h'), (Join-Path $include 'ucrt/stdlib.h'),
            (Join-Path $include 'winrt/wrl/client.h'), (Join-Path $lib 'um/x64/d3d9.lib'),
            (Join-Path $lib 'um/x64/d3dcompiler.lib'), (Join-Path $lib 'um/x64/user32.lib'),
            (Join-Path $lib 'ucrt/x64/ucrt.lib'))
        $requiredFiles += @($libraries | ForEach-Object { Join-Path $lib ('um/x64/' + $_) })
        if (@($requiredFiles | Where-Object { -not (Test-Path -LiteralPath $_) }).Count -eq 0) {
            $sdk = @{ Include = $include; Lib = $lib; Version = $version.Name }
            break
        }
    }
    if ($null -ne $sdk) { break }
}
if ($null -eq $sdk) { Unavailable 'A complete Windows SDK with Direct3D 9 and shader compiler headers/libraries was not found.' }

# The script contains all compiler flags, so changing it also invalidates the native output.
# Record the selected toolchain as well: switching SDK/compiler must not reuse the old DLL.
$inputs = @($source.FullName, $source.LastWriteTimeUtc.Ticks, $source.Length,
    $PSCommandPath, (Get-Item -LiteralPath $PSCommandPath).LastWriteTimeUtc.Ticks,
    $compiler, (Get-Item -LiteralPath $compiler).LastWriteTimeUtc.Ticks, $sdk.Include, $sdk.Lib) -join "`n"
if ($Backend -ne 'D3D9') {
    # These backends share projection code and shader source.
    $dependencies = Get-ChildItem -LiteralPath $source.DirectoryName -File |
        Where-Object { $_.Extension -in '.h', '.inl' } | Sort-Object Name
    foreach ($file in $dependencies) {
        $inputs += "`n" + $file.Name + "`n" + $file.LastWriteTimeUtc.Ticks + "`n" + $file.Length
    }
}
if ((Test-Path -LiteralPath $dll) -and (Test-Path -LiteralPath $stamp) -and
    [IO.File]::ReadAllText($stamp) -ceq $inputs) {
    Write-Host "$Backend viewer is up to date."
    exit 0
}
New-Item -ItemType Directory -Path $output -Force | Out-Null
foreach ($path in @($dll, $stamp)) {
    if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
}
$arguments = @('/nologo', '/LD', '/O2', '/MT', '/EHsc', '/std:c++17', '/W4', '/DUNICODE', '/D_UNICODE',
    ('/I' + (Join-Path $toolset.FullName 'include')),
    ('/I' + (Join-Path $sdk.Include 'ucrt')), ('/I' + (Join-Path $sdk.Include 'shared')),
    ('/I' + (Join-Path $sdk.Include 'um')), ('/I' + (Join-Path $sdk.Include 'winrt')),
    ('/Fo' + (Join-Path $output ($source.BaseName + '.obj'))), ('/Fe' + $dll), $source.FullName,
    '/link', '/INCREMENTAL:NO', '/MACHINE:X64',
    ('/LIBPATH:' + (Join-Path $toolset.FullName 'lib/x64')),
    ('/LIBPATH:' + (Join-Path $sdk.Lib 'um/x64')), ('/LIBPATH:' + (Join-Path $sdk.Lib 'ucrt/x64')),
    ('/IMPLIB:' + (Join-Path $output ($module + '.lib'))), 'user32.lib') + $libraries
$originalPath = $env:PATH
try {
    # cl locates its matching linker through PATH; no developer shell or global changes are needed.
    $env:PATH = $compilerDirectory + ';' + $originalPath
    Write-Host "Building MillBeam GPU viewer with MSVC $($toolset.Name), Windows SDK $($sdk.Version)."
    & $compiler @arguments
    if ($LASTEXITCODE -ne 0) { throw "Native GPU compilation failed with exit code $LASTEXITCODE." }
    if (-not (Test-Path -LiteralPath $dll)) { throw 'Native GPU compilation did not produce its DLL.' }
    [IO.File]::WriteAllText($stamp, $inputs)
} catch {
    foreach ($path in @($dll, $stamp)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Force }
    }
    throw
} finally {
    $env:PATH = $originalPath
}
