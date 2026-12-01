using System.ComponentModel;
using System.Diagnostics;
using System.Management;

namespace RampStart.Core.Win32;

public sealed record ProcessLaunchInfo(string ExecutablePath, string Arguments);

public static class ProcessHelper
{
    /// <summary>This Windows session. Another account signed in at the same time runs in a session of its own.</summary>
    public static int CurrentSession { get; } = GetCurrentSession();

    private static int GetCurrentSession()
    {
        using var me = Process.GetCurrentProcess();
        return me.SessionId;
    }

    /// <summary>Normalise "Foo.exe" / "foo" to "foo" for Process.GetProcessesByName (case-insensitive on Windows).</summary>
    public static string NormaliseName(string name)
    {
        name = name.Trim();
        return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>
    /// Running copies of a program in this session only. Everything that waits on, closes or restarts a
    /// program goes through here, so another account's copy is never ours to touch. Elevated copies of
    /// your own programs are still in your session, so they're still found.
    /// </summary>
    public static Process[] Find(string name)
    {
        var all = Process.GetProcessesByName(NormaliseName(name));
        var ours = new List<Process>(all.Length);
        foreach (var p in all)
        {
            bool mine;
            try { mine = p.SessionId == CurrentSession; }
            catch { mine = false; } // gone already, or unreadable: not ours
            if (mine) ours.Add(p);
            else p.Dispose();
        }
        return ours.ToArray();
    }

    /// <summary>Quote a value for a WQL string literal, which escapes with backslashes (not doubled quotes).</summary>
    private static string WqlString(string value) => "'" + value.Replace(@"\", @"\\").Replace("'", @"\'") + "'";

    public static bool IsRunning(string name)
    {
        var procs = Find(name);
        foreach (var p in procs) p.Dispose();
        return procs.Length > 0;
    }

    public static async Task<bool> WaitForStartAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (IsRunning(name)) return true;
            await Task.Delay(500, ct);
        }
        return IsRunning(name);
    }

    public static async Task<bool> WaitForExitAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (!IsRunning(name)) return true;
            await Task.Delay(500, ct);
        }
        return !IsRunning(name);
    }

    /// <summary>
    /// Waits until this session's copies of a program have written less than
    /// <paramref name="quietBytesPerSecond"/> for <paramref name="quiet"/>, for at most <paramref name="max"/>.
    /// A trickle such as its own log lines counts as quiet; copying files doesn't. True once it's quiet or no
    /// longer running; false if it was still busy at the deadline.
    /// </summary>
    public static async Task<bool> WaitForWritesToSettleAsync(string name, TimeSpan quiet, TimeSpan max,
        long quietBytesPerSecond, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + max;
        var allowance = (ulong)(quietBytesPerSecond * quiet.TotalSeconds);
        var windowStart = DateTime.UtcNow;
        var windowBase = BytesWritten(name);
        while (windowBase is { } baseline)
        {
            if (DateTime.UtcNow - windowStart >= quiet) return true;
            if (DateTime.UtcNow >= deadline) return false;
            await Task.Delay(500, ct);
            if (BytesWritten(name) is not { } now) return true; // gone
            if (now < baseline || now - baseline > allowance)
            {
                // Busy, or a copy started or exited: start the quiet window again.
                windowStart = DateTime.UtcNow;
                windowBase = now;
            }
        }
        return true; // not running
    }

    /// <summary>
    /// Total bytes written so far by this session's copies of a program, or null if none is running. Counts
    /// every write the process issues (files, and for most programs network sends too).
    /// </summary>
    private static ulong? BytesWritten(string name)
    {
        var procs = Find(name);
        if (procs.Length == 0) return null;
        ulong total = 0;
        foreach (var p in procs)
        {
            using (p)
            {
                var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)p.Id);
                if (h == IntPtr.Zero) continue;
                try
                {
                    if (NativeMethods.GetProcessIoCounters(h, out var io)) total += io.WriteTransferCount;
                }
                finally { NativeMethods.CloseHandle(h); }
            }
        }
        return total;
    }

    /// <summary>
    /// Capture how each running instance was started, so it can be relaunched after the flight.
    /// Uses WMI because Process.MainModule throws for elevated processes. This session only, so another
    /// account's copy is never relaunched as you.
    /// </summary>
    public static List<ProcessLaunchInfo> CaptureLaunchInfo(string name)
    {
        var result = new List<ProcessLaunchInfo>();
        var exe = NormaliseName(name) + ".exe";
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT ExecutablePath, CommandLine FROM Win32_Process " +
                $"WHERE Name = {WqlString(exe)} AND SessionId = {CurrentSession}");
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo)
                {
                    var path = mo["ExecutablePath"] as string;
                    var cmd = mo["CommandLine"] as string;
                    if (string.IsNullOrEmpty(path)) continue;
                    result.Add(new ProcessLaunchInfo(path, StripExecutable(cmd)));
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"WMI query for {exe} failed: {ex.Message}");
        }
        // De-duplicate multi-process apps (browsers, Electron) – relaunching the first is enough.
        return result.DistinctBy(r => r.ExecutablePath, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Remove the leading executable token from a command line, leaving the arguments.</summary>
    public static string StripExecutable(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return "";
        var s = commandLine.TrimStart();
        int end;
        if (s.StartsWith('"'))
        {
            end = s.IndexOf('"', 1);
            end = end < 0 ? s.Length : end + 1;
        }
        else
        {
            end = s.IndexOf(' ');
            if (end < 0) end = s.Length;
        }
        return s[end..].Trim();
    }

    /// <summary>
    /// True if the process runs elevated (or its token can't be read, which from an unelevated
    /// caller means it's at a higher integrity level). Such processes ignore WM_CLOSE from us
    /// (UIPI) and refuse Kill – they need a scheduled task.
    /// </summary>
    public static bool IsElevated(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero) return true;
        try
        {
            if (!NativeMethods.OpenProcessToken(h, NativeMethods.TOKEN_QUERY, out var tok)) return true;
            try
            {
                return NativeMethods.GetTokenInformation(tok, NativeMethods.TokenElevation, out var elevated, sizeof(int), out _)
                       && elevated != 0;
            }
            finally { NativeMethods.CloseHandle(tok); }
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    /// <summary>
    /// Full exe path via QueryFullProcessImageName. Works for the user's own processes, elevated or not;
    /// returns null for protected/system processes (csrss, dwm, ...) that can't even be queried.
    /// </summary>
    public static string? GetImagePath(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new System.Text.StringBuilder(1024);
            var size = sb.Capacity;
            return NativeMethods.QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        finally { NativeMethods.CloseHandle(h); }
    }

    /// <summary>Warn once per call if we're unelevated and the target is elevated.</summary>
    private static void WarnIfElevated(string name, Process[] procs, string what)
    {
        if (Environment.IsPrivilegedProcess) return;
        if (procs.Any(p => { try { return IsElevated(p.Id); } catch { return false; } }))
            Log.Warn($"    {name} runs elevated, so Windows blocks {what} from RampStart. " +
                     "Use method/closeMethod \"scheduledTask\" with an elevated kill task (see scripts\\New-RampStartKillTask.ps1).");
    }

    /// <summary>
    /// Ask politely (WM_CLOSE to all its windows), wait, then optionally force.
    /// Returns true if no instance remains.
    /// </summary>
    public static async Task<bool> CloseAsync(string name, TimeSpan timeout, bool forceAfterTimeout, CancellationToken ct)
    {
        var procs = Find(name);
        if (procs.Length == 0) return true;
        WarnIfElevated(name, procs, "the close request");
        foreach (var p in procs)
        {
            try
            {
                var posted = WindowHelper.PostCloseToProcess(p);
                if (posted == 0) p.CloseMainWindow();
            }
            catch (Exception ex) { Log.Debug($"Close request to {name} ({p.Id}) failed: {ex.Message}"); }
            finally { p.Dispose(); }
        }

        if (await WaitForExitAsync(name, timeout, ct)) return true;
        if (!forceAfterTimeout)
        {
            Log.Warn($"{name} did not close within {timeout.TotalSeconds:0}s; leaving it running.");
            return false;
        }
        Log.Warn($"{name} did not close within {timeout.TotalSeconds:0}s; killing it.");
        return await KillAsync(name, TimeSpan.FromSeconds(5), ct);
    }

    public static async Task<bool> KillAsync(string name, TimeSpan timeout, CancellationToken ct)
    {
        var procs = Find(name);
        WarnIfElevated(name, procs, "killing it");
        foreach (var p in procs)
        {
            try { p.Kill(entireProcessTree: false); }
            catch (Win32Exception ex) { Log.Warn($"    kill {name} ({p.Id}) denied: {ex.Message}"); }
            catch (InvalidOperationException) { /* already exited */ }
            finally { p.Dispose(); }
        }
        return await WaitForExitAsync(name, timeout, ct);
    }

    public static Process? Start(string path, string? arguments, string? workingDirectory, ProcessWindowStyle style)
    {
        var psi = new ProcessStartInfo
        {
            FileName = path,
            Arguments = arguments ?? "",
            UseShellExecute = true,
            WindowStyle = style,
        };
        var wd = workingDirectory;
        if (string.IsNullOrWhiteSpace(wd))
        {
            try { wd = Path.GetDirectoryName(path); } catch { wd = null; }
        }
        if (!string.IsNullOrWhiteSpace(wd) && Directory.Exists(wd)) psi.WorkingDirectory = wd;
        return Process.Start(psi);
    }

    /// <summary>Run a Task Scheduler task by name – the usual way to start/stop elevated things without UAC prompts.</summary>
    public static async Task RunScheduledTaskAsync(string taskName, CancellationToken ct)
    {
        var (code, output) = await RunHiddenAsync(SystemPrograms.Schtasks, $"/run /tn \"{taskName}\"", TimeSpan.FromSeconds(30), ct);
        if (code != 0)
            throw new InvalidOperationException($"schtasks /run \"{taskName}\" failed (exit {code}): {output.Trim()}");
    }

    public static async Task<(int ExitCode, string Output)> RunHiddenAsync(
        string file, string args, TimeSpan timeout, CancellationToken ct, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo(file, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory)) psi.WorkingDirectory = workingDirectory;
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Could not start {file}");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { p.Kill(true); } catch { }
            throw new TimeoutException($"{Path.GetFileName(file)} {args} timed out after {timeout.TotalSeconds:0}s");
        }
        return (p.ExitCode, (await stdout) + (await stderr));
    }
}
