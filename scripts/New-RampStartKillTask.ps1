#Requires -RunAsAdministrator
<#
.SYNOPSIS
    Creates an elevated scheduled task that force-closes your copies of a process, for RampStart's
    "method"/"closeMethod": "scheduledTask" on apps that run as admin.
.DESCRIPTION
    Run it from an admin PowerShell window as the account that flies. Re-running it with the same
    task name replaces the task.
.EXAMPLE
    .\New-RampStartKillTask.ps1 -TaskName KillMozaCockpit -ProcessName "MOZA Cockpit.exe"
.EXAMPLE
    .\New-RampStartKillTask.ps1 -TaskName KillVarjoBase -ProcessName VarjoBase.exe
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [string] $TaskName,
    [Parameter(Mandatory)] [string] $ProcessName,
    [string] $TaskPath = '\'
)

if ($ProcessName -notmatch '\.exe$') { $ProcessName += '.exe' }
$me = "$env:USERDOMAIN\$env:USERNAME"

# Full path: a bare name makes Windows search for taskkill, and the task runs as admin.
$taskkill  = Join-Path $env:SystemRoot 'System32\taskkill.exe'
# USERNAME filter: running as admin, a plain /IM would also close other accounts' copies.
$arguments = "/IM `"$ProcessName`" /FI `"USERNAME eq $me`" /F"
$action    = New-ScheduledTaskAction -Execute $taskkill -Argument $arguments
# S4U = "run whether user is logged on or not" without a stored password: the task runs in a
# background session, so no console window flashes up. Fine for taskkill; don't use it for
# tasks that start GUI apps (they'd be invisible).
$principal = New-ScheduledTaskPrincipal -UserId $me -LogonType S4U -RunLevel Highest
$settings  = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 1)

if ($PSCmdlet.ShouldProcess($TaskName, "Register task killing $ProcessName")) {
    Register-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath -Action $action `
        -Principal $principal -Settings $settings -Force | Out-Null
    Write-Host "Created '$TaskName' -> taskkill $arguments (highest privileges, no window)"
}
