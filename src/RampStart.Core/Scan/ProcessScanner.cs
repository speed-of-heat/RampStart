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
    long VramBytes, long RamBytes, double? CpuPercent, bool Elevated, bool InConfig)
{
    /// <summary>Helper apps that belong to this one (only on top-level rows).</summary>
    public IReadOnlyList<ScanEntry> Helpers { get; init; } = Array.Empty<ScanEntry>();
    /// <summary>False for embedded runtimes (WebView2, Qt WebEngine, ...) that only go away with their host app.</summary>
    public bool Closable { get; init; } = true;

    /// <summary>
    /// What to call it: the file description, as Task Manager does ("Outlook Background" for olkBg), unless
    /// there isn't one or it's just a file name ("SnippingTool.exe"), in which case the process name.
    /// </summary>
    public string DisplayName => Description is { Length: > 0 } d && !LooksLikeFileName(d) ? d : Name;

    private static bool LooksLikeFileName(string s) =>
        s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    public long TotalVram => VramBytes + Helpers.Sum(h => h.VramBytes);
    public long TotalRam => RamBytes + Helpers.Sum(h => h.RamBytes);
    public int TotalInstances => Instances + Helpers.Sum(h => h.Instances);
    public double? TotalCpu => CpuPercent is null && Helpers.All(h => h.CpuPercent is null)
        ? null
        : (CpuPercent ?? 0) + Helpers.Sum(h => h.CpuPercent ?? 0);
}

/// <summary>
/// Snapshot of what's running in the user's session and what it costs: dedicated VRAM (from the
/// "GPU Process Memory" performance counters, the same source as Task Manager), working-set RAM and CPU
/// over a one-second sample. Windows components (anything under %WINDIR%) are left out. Helper apps are
/// filed under the app they belong to (see <see cref="FindOwners"/>).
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
        // security
        "MicrosoftSecurityApp", "DefenderSessionHelper", "SecurityHealthService", "MsMpEng", "NisSrv",
        // GPU / audio driver user-mode parts
        "NVDisplay.Container", "nvcontainer", "NVIDIA Web Helper", "nvsphelper64", "RtkAudUService64",
        "RAVBg64", "AMDRSServ", "atieclxx", "amdfendrsr",
        // ourselves
        "RampStart",
    };

    /// <summary>
    /// Runtimes embedded in other apps. Filed under whichever app started them (wherever they're installed),
    /// and never closable on their own: closing the host app is what frees them.
    /// </summary>
    private static readonly HashSet<string> Embedded = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2", "QtWebEngineProcess", "CefSharp.BrowserSubprocess", "crashpad_handler", "identity_helper",
    };

    public static async Task<List<ScanEntry>> ScanAsync(RampConfig? config, CancellationToken ct = default)
    {
        var inConfig = config is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ReferencedProcessNames(config);
        var configDirs = config is null ? new List<string>() : ReferencedDirectories(config);
        var session = ProcessHelper.CurrentSession;
        var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        var (paths, parents) = ReadProcessTable();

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

        // Processes are grouped by name, except embedded runtimes: WebView2 and friends are shared by many
        // apps, so each host gets its own group rather than one "msedgewebview2" for the whole PC.
        var nameOf = new Dictionary<int, string>();
        foreach (var p in candidates)
            try { nameOf[p.Id] = p.ProcessName; } catch { /* exited */ }

        var groups = new Dictionary<string, Acc>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in candidates)
        {
            try
            {
                var procName = p.ProcessName;
                var host = Embedded.Contains(procName) ? HostOf(p.Id, parents, nameOf) : null;
                var key = host is null ? procName : procName + HostSeparator + host;
                if (!groups.TryGetValue(key, out var a))
                    groups[key] = a = new Acc { Name = procName, Host = host, Path = paths.GetValueOrDefault(p.Id) };
                a.Pids.Add(p.Id);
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

        var owners = FindOwners(groups, parents);

        // One row from one or more groups with the same process name (an app whose modules each host their
        // own WebView2 shows a single "msedgewebview2" helper row).
        ScanEntry Make(IReadOnlyList<string> keys, bool topLevel)
        {
            var parts = keys.Select(k => groups[k]).ToList();
            var a = parts[0];
            var pids = parts.SelectMany(x => x.Pids).ToList();
            var ram = parts.Sum(x => x.Ram);
            var vramBytes = parts.Sum(x => x.Vram);
            double? cpu = parts.All(x => x.Cpu is null) ? null : parts.Sum(x => x.Cpu ?? 0);
            string? desc = null;
            try { if (a.Path != null) desc = FileVersionInfo.GetVersionInfo(a.Path).FileDescription; } catch { }
            var elevated = false;
            if (topLevel)
                try { elevated = !Environment.IsPrivilegedProcess && ProcessHelper.IsElevated(pids[0]); } catch { }
            var managed = inConfig.Contains(a.Name) ||
                          (a.Path != null && configDirs.Any(d => a.Path.StartsWith(d, StringComparison.OrdinalIgnoreCase)));
            return new ScanEntry(a.Name, string.IsNullOrWhiteSpace(desc) ? null : desc.Trim(), a.Path, pids.Count,
                vramBytes, ram, cpu, elevated, managed) { Closable = !Embedded.Contains(a.Name) };
        }

        var result = groups.Keys.Where(n => !owners.ContainsKey(n))
            .Select(root => Make(new[] { root }, topLevel: true) with
            {
                Helpers = owners.Where(kv => kv.Value.Equals(root, StringComparison.OrdinalIgnoreCase))
                    .GroupBy(kv => groups[kv.Key].Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => Make(g.Select(kv => kv.Key).ToList(), topLevel: false))
                    .OrderByDescending(h => h.VramBytes).ThenByDescending(h => h.RamBytes)
                    .ToList(),
            })
            .OrderByDescending(e => e.TotalVram).ThenByDescending(e => e.TotalRam)
            .ToList();

        Log.Info($"Scan: {result.Count} apps ({groups.Count} including helpers)");
        foreach (var e in result)
        {
            Log.Info($"  {e.Name,-34} vram {e.TotalVram / (1 << 20),6} MB  ram {e.TotalRam / (1 << 20),6} MB  " +
                     $"cpu {(e.TotalCpu is { } c ? $"{c,5:0.0}%" : "    ?")}  x{e.TotalInstances}" +
                     $"{(e.Elevated ? "  admin" : "")}{(e.InConfig ? "  in-config" : "")}{(e.Closable ? "" : "  not-closable")}  {e.Path}");
            foreach (var h in e.Helpers)
                Log.Info($"    └ {h.Name,-30} vram {h.VramBytes / (1 << 20),6} MB  ram {h.RamBytes / (1 << 20),6} MB  x{h.Instances}  {h.Path}");
        }
        return result;
    }

    /// <summary>
    /// helper group → top-level app group. A helper belongs to an app when
    ///  (a) it's an embedded runtime grouped under the app that hosts it (see <see cref="HostOf"/>); or
    ///  (b) the app started it (walking up through same-name parents) and it's installed in the app's folder,
    ///      or it's an embedded runtime whose host wasn't found; or
    ///  (c) it's installed in a subfolder of the app's folder (PowerToys\WinUI3Apps, OneDrive\&lt;version&gt;).
    /// Folders that are just install roots (Program Files, AppData, a drive root, ...) never count, so apps
    /// launched *from* Stream Deck or a terminal aren't filed under them.
    /// </summary>
    private static Dictionary<string, string> FindOwners(Dictionary<string, Acc> groups, Dictionary<int, int> parents)
    {
        var pidToGroup = new Dictionary<int, string>();
        foreach (var (name, a) in groups)
            foreach (var pid in a.Pids) pidToGroup[pid] = name;

        string? DirOf(string name) =>
            groups[name].Path is { } p && System.IO.Path.GetDirectoryName(p) is { } d ? d.TrimEnd('\\') + "\\" : null;

        bool IsUnder(string child, string owner)
        {
            var cd = DirOf(child);
            var od = DirOf(owner);
            return cd != null && od != null && !IsInstallRoot(od) && cd.StartsWith(od, StringComparison.OrdinalIgnoreCase);
        }

        string? StartedBy(string name)
        {
            var votes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var pid in groups[name].Pids)
            {
                var cur = pid;
                for (var guard = 0; guard < 16; guard++)
                {
                    if (!parents.TryGetValue(cur, out var pp) || pp == cur || !pidToGroup.TryGetValue(pp, out var pg)) break;
                    if (!pg.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        votes[pg] = votes.GetValueOrDefault(pg) + 1;
                        break;
                    }
                    cur = pp; // same app's own parent process: keep walking up
                }
            }
            return votes.OrderByDescending(v => v.Value).Select(v => v.Key).FirstOrDefault();
        }

        var direct = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in groups.Keys)
        {
            if (groups[name].Host is { } host && groups.ContainsKey(host))
            {
                direct[name] = host;
                continue;
            }
            var parent = StartedBy(name);
            if (parent != null && (Embedded.Contains(groups[name].Name) || IsUnder(name, parent)))
            {
                direct[name] = parent;
                continue;
            }
            var cd = DirOf(name);
            if (cd is null) continue;
            var folderOwner = groups.Keys
                .Where(o => !o.Equals(name, StringComparison.OrdinalIgnoreCase) && DirOf(o) is { } od &&
                            od.Length < cd.Length && IsUnder(name, o))
                .OrderByDescending(o => DirOf(o)!.Length)
                .FirstOrDefault();
            if (folderOwner != null) direct[name] = folderOwner;
        }

        // Collapse chains (CmdPal extension → CmdPal → ...) to the top-level app; drop cycles.
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in direct.Keys)
        {
            var root = name;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            while (direct.TryGetValue(root, out var up) && seen.Add(up)) root = up;
            if (direct.ContainsKey(root)) continue; // cycle: leave it top-level
            if (!root.Equals(name, StringComparison.OrdinalIgnoreCase)) result[name] = root;
        }
        return result;
    }

    private static readonly Lazy<HashSet<string>> InstallRoots = new(() =>
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? d) { if (!string.IsNullOrEmpty(d)) set.Add(d.TrimEnd('\\') + "\\"); }
        foreach (var f in new[]
                 {
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonProgramFilesX86,
                     Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ApplicationData,
                     Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.CommonApplicationData,
                 })
            Add(Environment.GetFolderPath(f));
        Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"));
        Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps"));
        foreach (var drive in DriveInfo.GetDrives()) Add(drive.RootDirectory.FullName);
        return set;
    });

    private static bool IsInstallRoot(string dir) => InstallRoots.Value.Contains(dir) || dir.TrimEnd('\\').Count(c => c == '\\') < 1;

    /// <summary>
    /// Install folders of exes the config launches or runs (launch paths, run commands, restore paths), so
    /// their helpers count as managed even when the main app isn't running.
    /// </summary>
    public static List<string> ReferencedDirectories(RampConfig cfg)
    {
        string Expand(string v) => Environment.ExpandEnvironmentVariables(
            v.Replace("{dcsInstall}", cfg.Dcs.InstallPath, StringComparison.OrdinalIgnoreCase)
             .Replace("{savedGames}", cfg.Dcs.SavedGames, StringComparison.OrdinalIgnoreCase));
        var all = cfg.Groups.Values.SelectMany(g => g)
            .Concat(cfg.Profiles.SelectMany(p => p.PreFlight.Concat(p.InFlight).Concat(p.PostFlight)))
            .Where(a => a.Enabled);
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in all)
        {
            var exe = a switch
            {
                LaunchAction { Via: LaunchVia.Direct, Path: { } p } => p,
                RunAction { Command: { } c } when c.Contains('\\') => c,
                StopAction { RestorePath: { } r } => r,
                _ => null,
            };
            if (exe is null) continue;
            try
            {
                var dir = System.IO.Path.GetDirectoryName(Expand(exe));
                if (dir != null) dirs.Add(dir.TrimEnd('\\') + "\\");
            }
            catch { }
        }
        return dirs.Where(d => !IsInstallRoot(d)).ToList();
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
        public readonly List<int> Pids = new();
        /// <summary>Process name. The group's key is the same, except for an embedded runtime split by host.</summary>
        public string Name = "";
        /// <summary>For an embedded runtime: the app hosting this group of its processes.</summary>
        public string? Host;
        public string? Path;
        public long Ram, Vram;
        public double? Cpu;
    }

    /// <summary>Joins an embedded runtime's name and its host in a group key; can't occur in a process name.</summary>
    private const string HostSeparator = "\u001F";

    /// <summary>
    /// The app an embedded runtime process belongs to: its nearest ancestor that isn't itself a runtime
    /// (WebView2 renderer → WebView2 manager → olkBg). Null when that ancestor isn't one of the scanned
    /// processes, for example a Windows component.
    /// </summary>
    private static string? HostOf(int pid, Dictionary<int, int> parents, Dictionary<int, string> nameOf)
    {
        var cur = pid;
        for (var guard = 0; guard < 16; guard++)
        {
            if (!parents.TryGetValue(cur, out var pp) || pp == cur || !nameOf.TryGetValue(pp, out var parentName))
                return null;
            if (!Embedded.Contains(parentName)) return parentName;
            cur = pp;
        }
        return null;
    }

    /// <summary>Exe path (when WMI can see it) and parent PID for every process.</summary>
    private static (Dictionary<int, string?> Paths, Dictionary<int, int> Parents) ReadProcessTable()
    {
        var paths = new Dictionary<int, string?>();
        var parents = new Dictionary<int, int>();
        try
        {
            using var s = new ManagementObjectSearcher("SELECT ProcessId, ParentProcessId, ExecutablePath FROM Win32_Process");
            foreach (ManagementObject mo in s.Get())
            {
                using (mo)
                {
                    var pid = (int)(uint)mo["ProcessId"];
                    paths[pid] = mo["ExecutablePath"] as string;
                    parents[pid] = (int)(uint)mo["ParentProcessId"];
                }
            }
        }
        catch (Exception ex) { Log.Warn($"Scan: WMI process query failed: {ex.Message}"); }
        return (paths, parents);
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
