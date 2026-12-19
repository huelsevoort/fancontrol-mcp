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

.PARAMETER StartFanControl
    Then also start the real FanControl of the target version with the plugin in its Plugins folder, as a user installs it:
    first the desktop app, then (from V268 on) the Windows service. The SmokeTest runs against each one's MCP endpoint and
    checks that the plugin found FanControl's engine in that mode. Needs Windows and admin rights: FanControl loads its
    hardware driver, the service is registered with sc.exe, and the PawnIO driver FanControl ships is installed if it is missing
    (from V261 on, FanControl otherwise waits for a click on its install dialog before it loads plugins). Stops every FanControl it started.
    No fans are needed.

.PARAMETER NoBuild
    Reuse the build in <WorkDir>\build instead of building (CI builds once and tests that output on every version).

.PARAMETER WorkDir
    Folder for downloads and build output. Default: .compat under the repository root (ignored by git).

.EXAMPLE
    ./tools/test-compat.ps1 -FanControl 289
.EXAMPLE
    ./tools/test-compat.ps1 -FanControl latest -BuildAgainst latest
.EXAMPLE
    ./tools/test-compat.ps1 -FanControl 289 -StartFanControl
#>
param(
    [Parameter(Mandatory)][string]$FanControl,
    [string]$BuildAgainst = '257',
    [switch]$NoBuild,
    [switch]$StartFanControl,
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

if (-not $StartFanControl) { return }

# ---------------------------------------------------------------- start test: the real FanControl loads the plugin
$port = 48620
$endpoint = "http://127.0.0.1:$port/mcp"
$serviceName = 'FanControl.Service'

function Get-PluginStatus {
    $body = '{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"get_status","arguments":{}}}'
    try {
        $res = Invoke-RestMethod $endpoint -Method Post -Body $body -ContentType 'application/json' -TimeoutSec 5 `
            -Headers @{ Accept = 'application/json, text/event-stream'; 'MCP-Protocol-Version' = '2025-06-18' }
        return $res.result.structuredContent
    } catch { return $null }
}

function Wait-Engine([string]$mode, [int]$seconds = 180) {
    $deadline = (Get-Date).AddSeconds($seconds)
    $last = $null
    while ((Get-Date) -lt $deadline) {
        $last = Get-PluginStatus
        if ($last -and $last.engineAttached) { Write-Host "Plugin answers in $($last.mode) mode, engine attached."; return $true }
        Start-Sleep -Seconds 2
    }
    if ($last) { Write-Host "Plugin answers, but the engine is not attached: $($last.engineError)" }
    else { Write-Host "No answer from $endpoint within $seconds s ($mode)." }
    return $false
}

function Show-Diagnostics([string]$app, [string]$what) {
    Write-Host "::group::FanControl files after the $what run"
    Get-ChildItem $app -Recurse -Include *.txt, *.log, *.json -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\runtimes\\' -and $_.Name -notmatch '\.(deps|runtimeconfig)\.json$' } |
        ForEach-Object { Write-Host "----- $($_.FullName)"; Get-Content $_.FullName -Tail 80 -ErrorAction SilentlyContinue }
    Get-Process FanControl, FanControl.Service -ErrorAction SilentlyContinue |
        ForEach-Object { Write-Host "Running: $($_.ProcessName) (pid $($_.Id)), window '$($_.MainWindowTitle)'" }
    foreach ($dir in "$env:LOCALAPPDATA\FanControl", "$env:APPDATA\FanControl", "$env:ProgramData\FanControl") {
        if (Test-Path $dir) { Get-ChildItem $dir -Recurse | ForEach-Object { Write-Host "Found: $($_.FullName)" } }
    }
    Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Level = 1, 2; StartTime = (Get-Date).AddMinutes(-10) } -ErrorAction SilentlyContinue |
        Select-Object -First 5 | ForEach-Object { Write-Host "Event $($_.ProviderName): $($_.Message)" }
    Write-Host '::endgroup::'
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bmp = [System.Drawing.Bitmap]::new($bounds.Width, $bounds.Height)
        [System.Drawing.Graphics]::FromImage($bmp).CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $png = Join-Path $WorkDir "screen-$FanControl-$what.png"
        $bmp.Save($png)
        Write-Host "Screenshot: $png"
    } catch { Write-Host "No screenshot: $($_.Exception.Message)" }
}

# A fresh copy of the test: its save_config tests above can leave the run folder without SmokeTest's own .json files (seen on V261).
$startRun = Join-Path $WorkDir "start-run-$FanControl"
Remove-Item $startRun -Recurse -Force -ErrorAction SilentlyContinue
Copy-Item $build $startRun -Recurse
Copy-Item (Join-Path $targetFc '*.dll') $startRun -Force

function Invoke-StartedSmokeTest([string]$mode) {
    dotnet (Join-Path $startRun 'SmokeTest.dll') $endpoint --expect-mode $mode --no-hardware --timeout 60 | Out-Host
    return -not $LASTEXITCODE
}

# Every supported version ships the PawnIO hardware driver and asks to install it on start (since V238, per its release
# notes). From V261 on, that dialog comes before the plugins load and waits for a click. A user has the driver after the
# first start; install it here the same way, from the setup this FanControl version ships, so no dialog waits.
function Install-PawnIo {
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO') { return }
    $library = [System.Reflection.Assembly]::LoadFile((Join-Path $targetFc 'FanControl.Library.dll'))
    $resource = $library.GetManifestResourceNames() | Where-Object { $_ -like '*PawnIO_setup.exe' } | Select-Object -First 1
    if (-not $resource) { Write-Host "FanControl V$FanControl ships no PawnIO setup"; return }
    $setup = Join-Path $WorkDir 'PawnIO_setup.exe'
    $stream = $library.GetManifestResourceStream($resource)
    $file = [System.IO.File]::Create($setup)
    try { $stream.CopyTo($file) } finally { $file.Dispose(); $stream.Dispose() }
    Write-Host "Installing the PawnIO driver from FanControl V$FanControl, as FanControl's own dialog does"
    $p = Start-Process $setup -ArgumentList '-install', '-silent' -Wait -PassThru
    if ($p.ExitCode) { throw "PawnIO setup failed with exit code $($p.ExitCode)." }
}
Install-PawnIo

# Each mode starts from a fresh copy as a user unpacks it, with only the plugin DLL in Plugins (its FanControl references
# come from FanControl).
function New-FanControlCopy([string]$mode) {
    $app = Join-Path $WorkDir "app-$FanControl-$mode"
    Remove-Item $app -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item $targetFc $app -Recurse
    New-Item -ItemType Directory -Force (Join-Path $app 'Plugins') | Out-Null
    Copy-Item (Join-Path $build 'FanControl.MCP.dll') (Join-Path $app 'Plugins')
    Set-Content (Join-Path $app 'Plugins\FanControl.MCP.json') "{ `"port`": $port, `"checkForUpdates`": false }"
    return $app
}
$failed = @()
if (Get-Service $serviceName -ErrorAction SilentlyContinue) { throw "A service '$serviceName' exists already (FanControl runs as a service here): remove it before the start test." }
if (Get-Process FanControl, FanControl.Service -ErrorAction SilentlyContinue) { throw "FanControl is running: close it before the start test (FanControl allows one instance, and --exit would reach yours)." }
if (Get-NetTCPConnection -LocalPort $port -State Listen -ErrorAction SilentlyContinue) { throw "Port $port is in use (a running FanControl with the plugin?): stop it before the start test." }

# Desktop app
$app = New-FanControlCopy 'desktop'
$shipped = Get-ChildItem $app -Filter *.json -File | ForEach-Object Name
Write-Host "Starting FanControl V$FanControl (desktop app)"
$proc = Start-Process (Join-Path $app 'FanControl.exe') -ArgumentList '--minimized' -PassThru
$ok = (Wait-Engine 'desktop') -and (Invoke-StartedSmokeTest 'desktop')
if (-not $ok) { Show-Diagnostics $app 'desktop'; $failed += 'desktop app' }
Start-Process (Join-Path $app 'FanControl.exe') -ArgumentList '--exit' -Wait -ErrorAction SilentlyContinue
if (-not $proc.WaitForExit(30000)) { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue }
Get-Process FanControl -ErrorAction SilentlyContinue | Where-Object Path -like "$app\*" | Stop-Process -Force
$moved = $shipped | Where-Object { -not (Test-Path (Join-Path $app $_)) }
if ($moved) { Write-Host "Note: FanControl V$FanControl's desktop app removed these files from its folder: $($moved -join ', ')" }

# Windows service, registered the way FanControl's own "run as a service" does it
if (-not (Test-Path (Join-Path $targetFc 'FanControl.Service.exe'))) {
    Write-Host "SKIP  Windows service: FanControl V$FanControl has none (before V268)"
} else {
    $app = New-FanControlCopy 'service'
    $serviceExe = Join-Path $app 'FanControl.Service.exe'
    Write-Host "Starting FanControl V$FanControl (Windows service)"
    sc.exe create $serviceName binPath= "`"$serviceExe`"" start= demand obj= LocalSystem | Out-Host
    sc.exe start $serviceName | Out-Host
    $ok = (Wait-Engine 'service') -and (Invoke-StartedSmokeTest 'service')
    if (-not $ok) { sc.exe query $serviceName | Out-Host; Show-Diagnostics $app 'service'; $failed += 'Windows service' }
    sc.exe stop $serviceName | Out-Host
    Start-Sleep -Seconds 5
    Get-Process FanControl.Service -ErrorAction SilentlyContinue | Where-Object Path -like "$app\*" | Stop-Process -Force
    sc.exe delete $serviceName | Out-Host
}

if ($failed) { throw "Start test failed on FanControl V${FanControl}: $($failed -join ', ')." }
Write-Host "Start test passed: the real FanControl V$FanControl loaded the plugin and it found the engine."
