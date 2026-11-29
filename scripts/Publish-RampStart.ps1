<#
.SYNOPSIS
    Builds RampStart and installs (or updates) it in one fixed place, then starts it.
.DESCRIPTION
    Publishes a framework-dependent single-file RampStart.exe to -Destination
    (default %LOCALAPPDATA%\Programs\RampStart – per-user, no admin needed).
    A running RampStart is asked to exit first; that is refused while a session is
    running, so an update can never interrupt a flight.
    If "Start with Windows" is on, its registry entry is pointed at the new exe.
    Config (%APPDATA%\RampStart) and logs/journal (%LOCALAPPDATA%\RampStart) are untouched.
.EXAMPLE
    .\scripts\Publish-RampStart.ps1
.EXAMPLE
    .\scripts\Publish-RampStart.ps1 -NoStart
#>
[CmdletBinding()]
param(
    [string] $Destination = (Join-Path $env:LOCALAPPDATA 'Programs\RampStart'),
    [switch] $NoStart
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
$exe  = Join-Path $Destination 'RampStart.exe'

# 1. Ask any running copy (installed or a dev build) to exit.
$running = Get-Process RampStart -ErrorAction SilentlyContinue
if ($running) {
    Write-Host 'RampStart is running – asking it to exit...'
    & ($running | Select-Object -First 1).Path --exit
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Process RampStart -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
    }
    if (Get-Process RampStart -ErrorAction SilentlyContinue) {
        throw 'RampStart did not exit. If a session is running, end it first; an older build may not support --exit, so exit it from the tray menu and re-run.'
    }
}

# 2. Publish straight into the install folder.
Write-Host "Publishing to $Destination ..."
dotnet publish (Join-Path $repo 'src\RampStart.App') -c Release -r win-x64 --self-contained false `
    -p:PublishSingleFile=true -p:DebugType=none -o $Destination --nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)" }

# 3. Keep "Start with Windows" pointing at the installed exe.
$runKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
if (Get-ItemProperty $runKey -Name RampStart -ErrorAction SilentlyContinue) {
    Set-ItemProperty $runKey -Name RampStart -Value "`"$exe`""
    Write-Host 'Updated Start with Windows entry.'
}

$ver = (Get-Item $exe).VersionInfo.ProductVersion
Write-Host "Installed RampStart $ver"

if (-not $NoStart) {
    $elevated = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($elevated) {
        # Started from an admin shell: launch via Explorer so RampStart (and everything it starts)
        # runs unelevated. OpenKneeboard and OpenTabletDriver refuse to run elevated.
        Start-Process explorer.exe -ArgumentList "`"$exe`""
    } else {
        Start-Process $exe
    }
}
