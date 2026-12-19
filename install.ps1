<#
.SYNOPSIS
  Builds the FanControl MCP plugin and installs it into FanControl's Plugins folder.

.DESCRIPTION
  - builds src/FanControl.MCP in Release
  - copies FanControl.MCP.dll into <FanControlDir>\Plugins (asks for elevation if needed)
  - restarts FanControl (desktop app or Windows service, whichever was running) unless -NoRestart

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File .\install.ps1
#>
param(
    [string]$FanControlDir = "C:\Program Files (x86)\FanControl",
    [switch]$NoRestart,
    [switch]$Uninstall
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$plugins = Join-Path $FanControlDir "Plugins"
$target = Join-Path $plugins "FanControl.MCP.dll"

function Test-Admin {
    $id = [Security.Principal.WindowsIdentity]::GetCurrent()
    (New-Object Security.Principal.WindowsPrincipal($id)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

if (-not (Test-Path (Join-Path $FanControlDir "FanControl.exe"))) {
    throw "FanControl not found in '$FanControlDir'. Pass -FanControlDir <path>."
}

# FanControl ships a .NET Framework 4.8 edition and .NET (Core) editions. This plugin targets .NET 10: an
# edition on an older runtime cannot load it, and the resulting ReflectionTypeLoadException aborts
# FanControl's whole sensor initialization (no fans, no temperatures, service crash loop).
# The target framework is read from FanControl.Library.dll's TargetFrameworkAttribute, which the compiler
# stores as plain text in the assembly (e.g. ".NETCoreApp,Version=v10.0" or ".NETFramework,Version=v4.8").
function Get-FanControlEdition([string]$dir) {
    $lib = Join-Path $dir "FanControl.Library.dll"
    if (-not (Test-Path $lib)) { return $null }
    $text = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($lib))
    $m = [regex]::Match($text, '\.NET(Framework|CoreApp),Version=v(\d+)\.(\d+)')
    if (-not $m.Success) { return $null }
    [pscustomobject]@{ Name = $m.Value; Framework = $m.Groups[1].Value; Major = [int]$m.Groups[2].Value }
}

if (-not $Uninstall) {
    $edition = Get-FanControlEdition $FanControlDir
    if ($edition -and ($edition.Framework -eq "Framework" -or $edition.Major -lt 10)) {
        throw @"
This FanControl installation targets $($edition.Name).
FanControl.MCP targets .NET 10 and would break FanControl's sensor initialization if installed here.
Install the .NET 10 build of FanControl from https://getfancontrol.com (keep a copy of
Configurations\userConfig.json), then run this script again.
"@
    }
    if ($edition) { Write-Host "FanControl edition: $($edition.Name)" }
    else { Write-Warning "Could not determine FanControl's target framework; continuing." }
}

$dll = Join-Path $root "src\FanControl.MCP\bin\Release\net10.0-windows10.0.22621.0\FanControl.MCP.dll"
if (-not $Uninstall) {
    Write-Host "Building plugin..."
    & dotnet build (Join-Path $root "src\FanControl.MCP") -c Release -nologo -v q "-p:FanControlDir=$FanControlDir"
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}

if (-not (Test-Admin)) {
    Write-Host "Administrator rights are required to write to '$plugins'. Re-launching elevated..."
    $argList = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$PSCommandPath`"", "-FanControlDir", "`"$FanControlDir`"")
    if ($NoRestart) { $argList += "-NoRestart" }
    if ($Uninstall) { $argList += "-Uninstall" }
    # Not -Wait: it also waits for every process the elevated script starts, so with the FanControl
    # desktop app running the script would only return once FanControl is closed again.
    $p = Start-Process powershell -Verb RunAs -ArgumentList $argList -PassThru
    $null = $p.Handle   # keep the handle so ExitCode is available after the process has exited
    $p.WaitForExit()
    exit $p.ExitCode
}

# --- elevated from here on ---------------------------------------------------
$service = Get-Service "FanControl.Service" -ErrorAction SilentlyContinue
$serviceWasRunning = $service -and $service.Status -eq "Running"
$app = Get-Process FanControl -ErrorAction SilentlyContinue | Select-Object -First 1
$appPath = if ($app) { $app.Path } else { Join-Path $FanControlDir "FanControl.exe" }

if (-not $NoRestart) {
    if ($app) { Write-Host "Stopping FanControl..."; $app | Stop-Process -Force; $app.WaitForExit(10000) | Out-Null }
    if ($serviceWasRunning) { Write-Host "Stopping FanControl.Service..."; Stop-Service "FanControl.Service" -Force }
}

New-Item -ItemType Directory -Force $plugins | Out-Null
if ($Uninstall) {
    Remove-Item $target -ErrorAction SilentlyContinue
    Write-Host "Removed $target (settings file FanControl.MCP.json was kept)."
} else {
    Copy-Item $dll $target -Force
    Write-Host "Installed $target"
}

if (-not $NoRestart) {
    if ($serviceWasRunning) { Write-Host "Starting FanControl.Service..."; Start-Service "FanControl.Service" }
    if ($app -or -not $serviceWasRunning) { Write-Host "Starting FanControl..."; Start-Process $appPath }
}

if (-not $Uninstall) {
    Write-Host ""
    Write-Host "MCP endpoint (after FanControl has started): http://127.0.0.1:48620/mcp"
    Write-Host "Settings: $(Join-Path $plugins 'FanControl.MCP.json')"
}
