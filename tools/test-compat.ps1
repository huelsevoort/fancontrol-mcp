<#
.SYNOPSIS
    Builds the plugin and SmokeTest against FanControl V257 and runs them unchanged on another FanControl version.

.DESCRIPTION
    Release DLLs are built against the oldest supported FanControl (see README, Compatibility). This script does the same:
    it builds once against V257, puts the official .NET 10 ZIP of the target version over the test output, as FanControl's
    own assemblies win inside FanControl, and runs the SmokeTest without a running FanControl. CI runs it for every pull request.

.PARAMETER FanControl
    Target FanControl version number (e.g. 289), or "latest" for the newest FanControl release.

.PARAMETER WorkDir
    Folder for downloads and build output. Default: .compat under the repository root (ignored by git).

.EXAMPLE
    ./tools/test-compat.ps1 -FanControl 289
#>
param(
    [Parameter(Mandatory)][string]$FanControl,
    [string]$WorkDir
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$BuildVersion = '257'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $WorkDir) { $WorkDir = Join-Path $repo '.compat' }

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

if ($FanControl -eq 'latest') {
    $headers = @{}
    if ($env:GITHUB_TOKEN) { $headers.Authorization = "Bearer $env:GITHUB_TOKEN" }
    $tag = (Invoke-RestMethod 'https://api.github.com/repos/Rem0o/FanControl.Releases/releases/latest' -Headers $headers).tag_name
    $FanControl = $tag.TrimStart('V')
    Write-Host "Latest FanControl: V$FanControl"
}
if ($FanControl -notmatch '^\d+$') { throw "FanControl must be a version number such as 289, or 'latest'." }

New-Item -ItemType Directory -Force $WorkDir | Out-Null
$WorkDir = (Resolve-Path $WorkDir).Path
$buildFc = Get-FanControl $BuildVersion
$targetFc = Get-FanControl $FanControl

$build = Join-Path $WorkDir 'build'
$run = Join-Path $WorkDir "run-$FanControl"
Remove-Item $build, $run -Recurse -Force -ErrorAction SilentlyContinue

dotnet build (Join-Path $repo 'tests\SmokeTest') -c Release "-p:FanControlDir=$buildFc" -o $build
if ($LASTEXITCODE) { throw "Build against FanControl V$BuildVersion failed." }

Copy-Item $build $run -Recurse
Copy-Item (Join-Path $targetFc '*.dll') $run -Force

$env:FANCONTROL_DIR = $targetFc
dotnet (Join-Path $run 'SmokeTest.dll')
if ($LASTEXITCODE) { throw "SmokeTest failed on FanControl V$FanControl." }
Write-Host "SmokeTest passed: plugin built against V$BuildVersion, run on V$FanControl. Plugin DLL: $build\FanControl.MCP.dll"
