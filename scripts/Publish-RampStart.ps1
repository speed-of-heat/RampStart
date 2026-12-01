<#
.SYNOPSIS
    Builds RampStart and installs (or updates) it in one fixed place, then starts it.
.DESCRIPTION
    Publishes a framework-dependent single-file RampStart.exe to -Destination
    (default %LOCALAPPDATA%\Programs\RampStart - per-user, no admin needed).
    A running RampStart is asked to exit first; that is refused while a session is
    running, so an update can never interrupt a flight.
    If "Start with Windows" is on, its registry entry is pointed at the new exe.
    Config (%APPDATA%\RampStart) and logs/journal (%LOCALAPPDATA%\RampStart) are untouched.

    Run it from a normal (non-admin) PowerShell window. It refuses to run as administrator:
    nothing in it needs admin, and an elevated build would run the repo's and NuGet packages'
    build steps - and the RampStart it starts - with admin rights.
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

# 0. Never as admin. (IsInRole is only true for an elevated token, not for an admin account's normal one.)
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (([Security.Principal.WindowsPrincipal]$identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw ('This PowerShell window is running as administrator. Open a normal (non-admin) PowerShell window ' +
           'and run the script again: publishing needs no admin rights, and building as admin would run the ' +
           "build steps and RampStart itself with admin rights.")
}

$repo = Split-Path $PSScriptRoot -Parent
$exe  = Join-Path $Destination 'RampStart.exe'

# 1. Ask a running RampStart to exit. Use the installed exe at its known path, which hands "--exit" to the
#    running copy over RampStart's pipe - never the path of whatever process happens to be called RampStart.
if (Get-Process RampStart -ErrorAction SilentlyContinue) {
    if (-not (Test-Path -LiteralPath $exe)) {
        throw 'RampStart is running but is not installed here yet. Exit it from the tray menu and run the script again.'
    }
    Write-Host 'RampStart is running - asking it to exit...'
    & $exe --exit
    $deadline = (Get-Date).AddSeconds(10)
    while ((Get-Process RampStart -ErrorAction SilentlyContinue) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 300
    }
    if (Get-Process RampStart -ErrorAction SilentlyContinue) {
        throw 'RampStart did not exit. If a session is running, end it first; otherwise exit it from the tray menu and run the script again.'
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

if (-not $NoStart) { Start-Process $exe }
