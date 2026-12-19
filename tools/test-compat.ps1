<#
.SYNOPSIS
    Builds the plugin and SmokeTest against one FanControl version and runs them unchanged on another.

.DESCRIPTION
    Release DLLs are built against the oldest supported FanControl, V257 (see README, Compatibility). By default this script
    does the same: it builds against V257, puts the official .NET 10 ZIP of the target version over the test output, as
    FanControl's own assemblies win inside FanControl, and runs the SmokeTest without a running FanControl. Compiler warnings
    fail the build.

.PARAMETER FanControl
    Version to test on: a number such as 289, or "latest" for the newest FanControl release.

.PARAMETER BuildAgainst
    Version to compile against. Default 257, as releases. "latest" shows whether the source still compiles on the newest one.

.PARAMETER NoBuild
    Reuse the build in <WorkDir>\build instead of building (CI builds once and tests that output on every version).

.PARAMETER WorkDir
    Folder for downloads and build output. Default: .compat under the repository root (ignored by git).

.EXAMPLE
    ./tools/test-compat.ps1 -FanControl 289
.EXAMPLE
    ./tools/test-compat.ps1 -FanControl latest -BuildAgainst latest
#>
param(
    [Parameter(Mandatory)][string]$FanControl,
    [string]$BuildAgainst = '257',
    [switch]$NoBuild,
    [string]$WorkDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $WorkDir) { $WorkDir = Join-Path $repo '.compat' }

function Resolve-Version([string]$version) {
    if ($version -eq 'latest') {
        $headers = @{}
        if ($env:GITHUB_TOKEN) { $headers.Authorization = "Bearer $env:GITHUB_TOKEN" }
        $version = (Invoke-RestMethod 'https://api.github.com/repos/Rem0o/FanControl.Releases/releases/latest' -Headers $headers).tag_name.TrimStart('V')
        Write-Host "Latest FanControl: V$version"
    }
    if ($version -notmatch '^\d+$') { throw "A FanControl version is a number such as 289, or 'latest'; got '$version'." }
    return $version
}

function Get-FanControl([string]$version) {
    $dir = Join-Path $WorkDir "fancontrol-$version"
    if (Test-Path (Join-Path $dir 'FanControl.Library.dll')) { return $dir }
    $zip = Join-Path $WorkDir "FanControl_${version}_net_10_0.zip"
    $url = "https://github.com/Rem0o/FanControl.Releases/releases/download/V$version/FanControl_${version}_net_10_0.zip"
    Write-Host "Downloading $url"
    Invoke-WebRequest $url -OutFile $zip
    Expand-Archive $zip $dir -Force
    Remove-Item $zip
    return $dir
}

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path
$FanControl = Resolve-Version $FanControl
$build = Join-Path $WorkDir 'build'

if ($NoBuild) {
    if (-not (Test-Path (Join-Path $build 'SmokeTest.dll'))) { throw "-NoBuild: no build in $build." }
    $built = 'an earlier build'
} else {
    $BuildAgainst = Resolve-Version $BuildAgainst
    $buildFc = Get-FanControl $BuildAgainst
    Remove-Item $build -Recurse -Force -ErrorAction SilentlyContinue
    # Compiler warnings fail the build here (and so in CI); a plain dotnet build, as install.ps1 does on a user's PC, only warns.
    dotnet build (Join-Path $repo 'tests\SmokeTest') -c Release "-p:FanControlDir=$buildFc" -p:TreatWarningsAsErrors=true -o $build
    if ($LASTEXITCODE) { throw "Build against FanControl V$BuildAgainst failed." }
    $built = "V$BuildAgainst"
}

$targetFc = Get-FanControl $FanControl
$run = Join-Path $WorkDir "run-$FanControl"
Remove-Item $run -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item $build $run -Recurse
Copy-Item (Join-Path $targetFc '*.dll') $run -Force

$env:FANCONTROL_DIR = $targetFc
dotnet (Join-Path $run 'SmokeTest.dll')
if ($LASTEXITCODE) { throw "SmokeTest failed on FanControl V$FanControl." }
Write-Host "SmokeTest passed: plugin built against $built, run on V$FanControl. Plugin DLL: $build\FanControl.MCP.dll"
