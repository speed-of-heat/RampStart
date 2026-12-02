<#
.SYNOPSIS
    Snapshot of where Windows is sending mouse clicks, for when clicks stop reaching the desktop and
    taskbar after a flight.
.DESCRIPTION
    Run it while the problem is happening. With only the keyboard: press Win, type powershell, press
    Enter, then run this script.

    Reports:
      - the window that would receive a click under the cursor, mid-screen and on the taskbar
      - visible windows covering a whole monitor
      - any window holding the mouse (capture) or stuck in a move, size or menu loop
      - mouse buttons and modifier keys Windows thinks are held down
      - whether the cursor is confined to part of the screen
      - whether Explorer's taskbar and desktop answer messages
      - programs started in the last 15 minutes

    Read-only: it changes nothing. A copy is saved in RampStart's log folder.
#>
[CmdletBinding()]
param()

Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

namespace RampStartDiag
{
    [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    public delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

    public static class U
    {
        [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
        [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] public static extern IntPtr WindowFromPoint(POINT p);
        [DllImport("user32.dll")] public static extern IntPtr GetAncestor(IntPtr h, uint flags);
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] public static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
        [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsIconic(IntPtr h);
        [DllImport("user32.dll")] public static extern bool IsWindowEnabled(IntPtr h);
        [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
        [DllImport("user32.dll")] public static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO info);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern short GetAsyncKeyState(int vk);
        [DllImport("user32.dll")] public static extern bool GetClipCursor(out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll")] public static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
        [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
    }
}
'@

# Real pixel coordinates on every monitor (-4 = per-monitor aware v2); ignore failure if already set.
[void][RampStartDiag.U]::SetProcessDpiAwarenessContext([IntPtr](-4))

$out = New-Object System.Collections.Generic.List[string]
function Say([string] $text) { $out.Add($text) }

function Describe([IntPtr] $h) {
    if ($h -eq [IntPtr]::Zero) { return '(none)' }
    $title = New-Object System.Text.StringBuilder 256
    [void][RampStartDiag.U]::GetWindowText($h, $title, 256)
    $class = New-Object System.Text.StringBuilder 256
    [void][RampStartDiag.U]::GetClassName($h, $class, 256)
    $procId = [uint32]0
    [void][RampStartDiag.U]::GetWindowThreadProcessId($h, [ref]$procId)
    $name = (Get-Process -Id $procId -ErrorAction SilentlyContinue).ProcessName
    $ex = [RampStartDiag.U]::GetWindowLongPtr($h, -20).ToInt64()
    $flags = @()
    if ($ex -band 0x8)        { $flags += 'always-on-top' }
    if ($ex -band 0x80000)    { $flags += 'layered' }
    if ($ex -band 0x20)       { $flags += 'click-through' }
    if ($ex -band 0x8000000)  { $flags += 'no-activate' }
    if (-not [RampStartDiag.U]::IsWindowEnabled($h)) { $flags += 'disabled' }
    $r = New-Object RampStartDiag.RECT
    [void][RampStartDiag.U]::GetWindowRect($h, [ref]$r)
    '{0} (pid {1}) "{2}" class {3}, {4}x{5} at {6},{7}{8}' -f $name, $procId, $title, $class,
        ($r.Right - $r.Left), ($r.Bottom - $r.Top), $r.Left, $r.Top,
        $(if ($flags) { ' [' + ($flags -join ', ') + ']' } else { '' })
}

function WindowAt([int] $x, [int] $y) {
    $p = New-Object RampStartDiag.POINT
    $p.X = $x; $p.Y = $y
    Describe ([RampStartDiag.U]::GetAncestor([RampStartDiag.U]::WindowFromPoint($p), 2))  # 2 = GA_ROOT
}

Say ("Input state at {0:yyyy-MM-dd HH:mm:ss}" -f (Get-Date))
Say ''

# --- Where a click would go -------------------------------------------------
Say 'A click would go to:'
$cursor = New-Object RampStartDiag.POINT
[void][RampStartDiag.U]::GetCursorPos([ref]$cursor)
Say ("  under the cursor ({0},{1}): {2}" -f $cursor.X, $cursor.Y, (WindowAt $cursor.X $cursor.Y))
foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
    $b = $s.Bounds
    $cx = $b.Left + [int]($b.Width / 2); $cy = $b.Top + [int]($b.Height / 2)
    Say ("  middle of {0} ({1},{2}): {3}" -f $s.DeviceName, $cx, $cy, (WindowAt $cx $cy))
    Say ("  near top-left of {0} ({1},{2}): {3}" -f $s.DeviceName, ($b.Left + 60), ($b.Top + 60), (WindowAt ($b.Left + 60) ($b.Top + 60)))
}
# [NullString]::Value, not $null: PowerShell passes $null to a string parameter as "", which
# FindWindow takes as "title must be empty" (true of the taskbar, not of the desktop).
$tray = [RampStartDiag.U]::FindWindow('Shell_TrayWnd', [NullString]::Value)
if ($tray -ne [IntPtr]::Zero) {
    $tr = New-Object RampStartDiag.RECT
    [void][RampStartDiag.U]::GetWindowRect($tray, [ref]$tr)
    $tx = $tr.Left + [int](($tr.Right - $tr.Left) / 2); $ty = $tr.Top + [int](($tr.Bottom - $tr.Top) / 2)
    Say ("  middle of the taskbar ({0},{1}): {2}" -f $tx, $ty, (WindowAt $tx $ty))
}
Say '  (Normal: the desktop is explorer "Progman" or "WorkerW", the taskbar is explorer "Shell_TrayWnd".)'
Say ''

# --- Windows covering a whole monitor ---------------------------------------
$windows = New-Object System.Collections.Generic.List[IntPtr]
$callback = [RampStartDiag.EnumProc] { param([IntPtr] $h, [IntPtr] $l) $windows.Add($h); $true }
[void][RampStartDiag.U]::EnumWindows($callback, [IntPtr]::Zero)

Say 'Visible windows covering 90% or more of a monitor (top of the stack first):'
$found = 0
foreach ($h in $windows) {
    if (-not [RampStartDiag.U]::IsWindowVisible($h) -or [RampStartDiag.U]::IsIconic($h)) { continue }
    $cloaked = 0
    [void][RampStartDiag.U]::DwmGetWindowAttribute($h, 14, [ref]$cloaked, 4)   # 14 = DWMWA_CLOAKED
    if ($cloaked -ne 0) { continue }
    $r = New-Object RampStartDiag.RECT
    [void][RampStartDiag.U]::GetWindowRect($h, [ref]$r)
    foreach ($s in [System.Windows.Forms.Screen]::AllScreens) {
        $b = $s.Bounds
        $w = [Math]::Min($r.Right, $b.Right) - [Math]::Max($r.Left, $b.Left)
        $hgt = [Math]::Min($r.Bottom, $b.Bottom) - [Math]::Max($r.Top, $b.Top)
        if ($w -gt 0 -and $hgt -gt 0 -and ($w * $hgt) -ge 0.9 * $b.Width * $b.Height) {
            Say ("  {0}: {1}" -f $s.DeviceName, (Describe $h))
            $found++
            break
        }
    }
}
if ($found -eq 0) { Say '  (none)' }
Say ''

# --- Mouse capture and stuck loops ---------------------------------------------------
Say 'Windows holding the mouse or stuck in a move, size or menu loop:'
$threads = @{}
foreach ($h in $windows) {
    if (-not [RampStartDiag.U]::IsWindowVisible($h)) { continue }
    $procId = [uint32]0
    $tid = [RampStartDiag.U]::GetWindowThreadProcessId($h, [ref]$procId)
    $threads[$tid] = $true
}
$stuck = 0
foreach ($tid in $threads.Keys) {
    $info = New-Object RampStartDiag.GUITHREADINFO
    $info.cbSize = [System.Runtime.InteropServices.Marshal]::SizeOf([type][RampStartDiag.GUITHREADINFO])
    if (-not [RampStartDiag.U]::GetGUIThreadInfo([uint32]$tid, [ref]$info)) { continue }
    $loops = @()
    if ($info.flags -band 0x2)  { $loops += 'move/size' }
    if ($info.flags -band 0x4)  { $loops += 'menu' }
    if ($info.flags -band 0x8)  { $loops += 'system menu' }
    if ($info.flags -band 0x10) { $loops += 'pop-up menu' }
    if ($info.hwndCapture -ne [IntPtr]::Zero) { Say ("  capture: {0}" -f (Describe $info.hwndCapture)); $stuck++ }
    if ($loops) {
        $owner = if ($info.hwndMoveSize -ne [IntPtr]::Zero) { $info.hwndMoveSize } elseif ($info.hwndMenuOwner -ne [IntPtr]::Zero) { $info.hwndMenuOwner } else { $info.hwndActive }
        Say ("  {0} loop: {1}" -f ($loops -join ', '), (Describe $owner))
        $stuck++
    }
}
if ($stuck -eq 0) { Say '  (none)' }
Say ("  foreground window: {0}" -f (Describe ([RampStartDiag.U]::GetForegroundWindow())))
Say ''

# --- Buttons and keys held down -------------------------------------------------
$keys = [ordered]@{ 'left button' = 0x01; 'right button' = 0x02; 'middle button' = 0x04; 'Shift' = 0x10; 'Ctrl' = 0x11; 'Alt' = 0x12; 'left Win' = 0x5B; 'right Win' = 0x5C }
$down = @($keys.Keys | Where-Object { [RampStartDiag.U]::GetAsyncKeyState($keys[$_]) -band 0x8000 })
Say ('Held down according to Windows: {0}' -f $(if ($down) { $down -join ', ' } else { '(nothing)' }))

# --- Cursor confinement --------------------------------------------------------
$clip = New-Object RampStartDiag.RECT
[void][RampStartDiag.U]::GetClipCursor([ref]$clip)
$vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
$confined = $clip.Left -gt $vs.Left -or $clip.Top -gt $vs.Top -or $clip.Right -lt $vs.Right -or $clip.Bottom -lt $vs.Bottom
Say ('Cursor confined: {0} (allowed {1},{2} to {3},{4}; screens {5},{6} to {7},{8})' -f $(if ($confined) { 'YES' } else { 'no' }),
    $clip.Left, $clip.Top, $clip.Right, $clip.Bottom, $vs.Left, $vs.Top, $vs.Right, $vs.Bottom)

# --- Is Explorer answering? -----------------------------------------------------
foreach ($cls in 'Shell_TrayWnd', 'Progman') {
    $h = [RampStartDiag.U]::FindWindow($cls, [NullString]::Value)
    if ($h -eq [IntPtr]::Zero) { Say ("Explorer {0}: not found" -f $cls); continue }
    $res = [IntPtr]::Zero
    $ok = [RampStartDiag.U]::SendMessageTimeout($h, 0, [IntPtr]::Zero, [IntPtr]::Zero, 0x2, 2000, [ref]$res)  # WM_NULL, SMTO_ABORTIFHUNG, 2 s
    Say ("Explorer {0}: {1}" -f $cls, $(if ($ok -ne [IntPtr]::Zero) { 'responding' } else { 'NOT responding' }))
}
Say ''

# --- Recently started programs ------------------------------------------------
Say 'Programs started in the last 15 minutes:'
$since = (Get-Date).AddMinutes(-15)
$recent = Get-Process | ForEach-Object {
    $start = $null
    try { $start = $_.StartTime } catch { }
    if ($start -and $start -gt $since) { [pscustomobject]@{ Start = $start; Name = $_.ProcessName; Id = $_.Id } }
} | Sort-Object Start
if ($recent) { foreach ($p in $recent) { Say ('  {0:HH:mm:ss}  {1} (pid {2})' -f $p.Start, $p.Name, $p.Id) } } else { Say '  (none)' }

$out | ForEach-Object { Write-Output $_ }

$logDir = Join-Path $env:LOCALAPPDATA 'RampStart\logs'
if (Test-Path -LiteralPath $logDir) {
    $file = Join-Path $logDir ('input-state-{0:yyyyMMdd-HHmmss}.txt' -f (Get-Date))
    $out | Set-Content -LiteralPath $file -Encoding UTF8
    Write-Output ''
    Write-Output "Saved to $file"
}
