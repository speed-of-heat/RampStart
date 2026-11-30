using System.Diagnostics;
using System.Management;
using System.Text.RegularExpressions;
using RampStart.Core.Actions;
using RampStart.Core.Config;
using RampStart.Core.Win32;

namespace RampStart.Core.Scan;

/// <summary>One app (all processes with the same name) in the current session.</summary>
public sealed record ScanEntry(
    string Name, string? Description, string? Path, int Instances,
    long VramBytes, long RamBytes, double? CpuPercent, bool Elevated, bool InConfig);

/// <summary>
/// Snapshot of what's running in the user's session and what it costs: dedicated VRAM (from the
/// "GPU Process Memory" performance counters, the same source as Task Manager), working-set RAM and CPU
/// over a one-second sample. Windows components (anything under %WINDIR%) are left out.
/// </summary>
public static class ProcessScanner
{
    /// <summary>
    /// Never offered, wherever they live: closing these breaks the desktop, input, audio or the GPU driver.
    /// (Most are also caught by the %WINDIR% / unreadable-path rules; this is the safety net.)
    /// </summary>
    private static readonly HashSet<string> NeverClose = new(StringComparer.OrdinalIgnoreCase)
    {
        // kernel / session
        "Idle", "System", "Registry", "Memory Compression", "Secure System", "smss", "csrss", "wininit",
        "winlogon", "services", "lsass", "LsaIso", "fontdrvhost", "dwm",
        // shell and its helpers
        "explorer", "sihost", "ctfmon", "taskhostw", "RuntimeBroker", "ShellExperienceHost", "ShellHost",
        "StartMenuExperienceHost", "SearchHost", "SearchApp", "TextInputHost", "ApplicationFrameHost",
        "LockApp", "SystemSettings", "Widgets", "WidgetService", "dllhost", "conhost", "OpenConsole",
        "audiodg", "SecurityHealthSystray", "smartscreen", "UserOOBEBroker", "CrossDeviceResume",
        "TabTip", "WindowsPackageManagerServer",
        // shared runtimes and helpers other apps depend on
        "msedgewebview2", "identity_helper", "crashpad_handler",
        // security
        "MicrosoftSecurityApp", "DefenderSessionHelper", "SecurityHealthService", "MsMpEng", "NisSrv",
        // GPU / audio driver user-mode parts
        "NVDisplay.Container", "nvcontainer", "NVIDIA Web Helper", "nvsphelper64", "RtkAudUService64",
        "RAVBg64", "AMDRSServ", "atieclxx", "amdfendrsr",
        // ourselves
        "RampStart",
    };

    public static async Task<List<ScanEntry>> ScanAsync(RampConfig? config, CancellationToken ct = default)
    {
        var inConfig = config is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ReferencedProcessNames(config);
        var session = Process.GetCurrentProcess().SessionId;
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var paths = ReadExecutablePaths();

        var procs = Process.GetProcesses();
        var cpuStart = new Dictionary<int, TimeSpan>();
        var candidates = new List<Process>();
        foreach (var p in procs)
        {
            try
            {
                if (p.SessionId != session || NeverClose.Contains(p.ProcessName)) { p.Dispose(); continue; }
                var path = ProcessHelper.GetImagePath(p.Id) ?? paths.GetValueOrDefault(p.Id);
                // No readable path = protected/system process (or another account's): never ours to close.
                if (path is null || path.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) { p.Dispose(); continue; }
                paths[p.Id] = path;
                candidates.Add(p);
                try { cpuStart[p.Id] = p.TotalProcessorTime; } catch { /* elevated: no CPU figure */ }
            }
            catch { p.Dispose(); }
        }

        var sw = Stopwatch.StartNew();
        await Task.Delay(1000, ct);
        var vram = ReadDedicatedVram();
        var elapsedMs = sw.Elapsed.TotalMilliseconds;

        var groups = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in candidates)
        {
            try
            {
                if (!groups.TryGetValue(p.ProcessName, out var a))
                    groups[p.ProcessName] = a = new Acc { FirstPid = p.Id, Path = paths.GetValueOrDefault(p.Id) };
                a.Instances++;
                a.Ram += p.WorkingSet64;
                a.Vram += vram.GetValueOrDefault(p.Id);
                if (cpuStart.TryGetValue(p.Id, out var start))
                {
                    try
                    {
                        var used = (p.TotalProcessorTime - start).TotalMilliseconds;
                        a.Cpu = (a.Cpu ?? 0) + used / elapsedMs / Environment.ProcessorCount * 100;
                    }
                    catch { }
                }
            }
            catch { /* exited during the sample */ }
            finally { p.Dispose(); }
        }

        var result = groups.Select(kv =>
        {
            var a = kv.Value;
            string? desc = null;
            try { if (a.Path != null) desc = FileVersionInfo.GetVersionInfo(a.Path).FileDescription; } catch { }
            bool elevated;
            try { elevated = !Environment.IsPrivilegedProcess && ProcessHelper.IsElevated(a.FirstPid); } catch { elevated = false; }
            return new ScanEntry(kv.Key, string.IsNullOrWhiteSpace(desc) ? null : desc.Trim(), a.Path, a.Instances,
                a.Vram, a.Ram, a.Cpu, elevated, inConfig.Contains(kv.Key));
        })
        .OrderByDescending(e => e.VramBytes).ThenByDescending(e => e.RamBytes)
        .ToList();

        // Helpers installed alongside an app the config manages (Stream Deck's QtWebEngineProcess,
        // OneDrive.Sync.Service, OpenTabletDriver.Daemon, ...) count as handled too.
        var managedDirs = result.Where(e => e.InConfig && e.Path != null)
            .Select(e => System.IO.Path.GetDirectoryName(e.Path)!.TrimEnd('\\') + "\\")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        result = result.Select(e => !e.InConfig && e.Path != null &&
                                    managedDirs.Any(d => e.Path.StartsWith(d, StringComparison.OrdinalIgnoreCase))
                ? e with { InConfig = true }
                : e).ToList();

        Log.Info($"Scan: {result.Count} apps");
        foreach (var e in result)
            Log.Info($"  {e.Name,-32} vram {e.VramBytes / (1 << 20),6} MB  ram {e.RamBytes / (1 << 20),6} MB  " +
                     $"cpu {(e.CpuPercent is { } c ? $"{c,5:0.0}%" : "    ?")}  x{e.Instances}{(e.Elevated ? "  admin" : "")}{(e.InConfig ? "  in-config" : "")}  {e.Path}");
        return result;
    }

    /// <summary>Every process name the config already starts, stops or watches.</summary>
    public static HashSet<string> ReferencedProcessNames(RampConfig cfg)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ProcessHelper.NormaliseName(cfg.Dcs.ProcessName) };
        var all = cfg.Groups.Values.SelectMany(g => g)
            .Concat(cfg.Profiles.SelectMany(p => p.PreFlight.Concat(p.InFlight).Concat(p.PostFlight)));
        foreach (var a in all.Where(a => a.Enabled))
        {
            switch (a)
            {
                case LaunchAction l when l.TrackedProcessName is { } n:
                    set.Add(ProcessHelper.NormaliseName(n));
                    break;
                case StopAction s:
                    foreach (var n in s.ProcessNames) set.Add(ProcessHelper.NormaliseName(n));
                    break;
                case RunAction r when r.When is Conditions.ProcessRunningCondition pc:
                    set.Add(ProcessHelper.NormaliseName(pc.Name)); // e.g. the OneDrive shutdown step
                    break;
            }
        }
        return set;
    }

    private sealed class Acc
    {
        public int FirstPid;
        public string? Path;
        public int Instances;
        public long Ram, Vram;
        public double? Cpu;
    }

    private static Dictionary<int, string?> ReadExecutablePaths()
    {
        var d = new Dictionary<int, string?>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, ExecutablePath FROM Win32_Process");
            foreach (ManagementObject mo in s.Get())
                using (mo) d[(int)(uint)mo["ProcessId"]] = mo["ExecutablePath"] as string;
        }
        catch (Exception ex) { Log.Warn($"Scan: WMI process query failed: {ex.Message}"); }
        return d;
    }

    /// <summary>Dedicated GPU memory per PID, summed across adapters. Empty if the counters aren't available.</summary>
    private static Dictionary<int, long> ReadDedicatedVram()
    {
        var d = new Dictionary<int, long>();
        try
        {
            var data = new PerformanceCounterCategory("GPU Process Memory").ReadCategory();
            var col = data["Dedicated Usage"];
            if (col is null) return d;
            foreach (InstanceData inst in col.Values)
            {
                var m = Regex.Match(inst.InstanceName, @"^pid_(\d+)_");
                if (!m.Success) continue;
                var pid = int.Parse(m.Groups[1].Value);
                d[pid] = d.GetValueOrDefault(pid) + inst.RawValue;
            }
        }
        catch (Exception ex) { Log.Warn($"Scan: GPU memory counters unavailable: {ex.Message}"); }
        return d;
    }
}
