using System.Security;
using System.Security.Principal;
using System.ServiceProcess;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace RampStart.Core.Win32;

/// <summary>
/// Lets RampStart change Windows services without running as administrator.
///
/// One UAC prompt (RampStart.exe --setup-service-tasks NAME, run elevated by the editor) creates four
/// scheduled tasks for a service in Task Scheduler's RampStart folder. They run as the signed-in user
/// with highest privileges ("S4U": no stored password, no window) and each does exactly one fixed thing
/// with System32\sc.exe:
///   svc-NAME-stop     sc stop NAME
///   svc-NAME-start    sc start NAME
///   svc-NAME-disable  sc config NAME start= disabled
///   svc-NAME-reset    sc config NAME start= (the start type it had when the tasks were made)
/// RampStart (not elevated) can run them but not change them. Nothing in them comes from a file the user
/// can write to, so they can't be used to run anything else as administrator.
/// </summary>
public static class ServiceTasks
{
    public const string Folder = "RampStart";

    public enum Op { Stop, Start, Disable, Reset }

    // Letters, digits, _ . - and spaces inside the name (some services have them, e.g. "Tobii Service").
    private static readonly Regex ValidName = new(@"^[A-Za-z0-9_.\-](?:[A-Za-z0-9_. \-]{0,78}[A-Za-z0-9_.\-])?$", RegexOptions.CultureInvariant);

    public static bool IsValidName(string? name) => name != null && ValidName.IsMatch(name);

    public static string TaskName(string service, Op op) => $"svc-{service}-{op.ToString().ToLowerInvariant()}";
    public static string TaskPath(string service, Op op) => $"\\{Folder}\\{TaskName(service, op)}";

    private static string Sc => Path.Combine(Environment.SystemDirectory, "sc.exe");

    /// <summary>The sc.exe arguments for one operation.</summary>
    public static string ScArguments(string service, Op op, string? resetTo = null) => op switch
    {
        Op.Stop => $"stop \"{service}\"",
        Op.Start => $"start \"{service}\"",
        Op.Disable => $"config \"{service}\" start= disabled",
        _ => $"config \"{service}\" start= {resetTo ?? throw new ArgumentNullException(nameof(resetTo))}",
    };

    /// <summary>
    /// The service's start type as sc.exe spells it: auto, delayed-auto, demand or disabled
    /// (boot/system for drivers, which RampStart won't touch). Null if the service doesn't exist.
    /// </summary>
    public static string? StartTypeOf(string service)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{service}");
        if (key?.GetValue("Start") is not int start) return null;
        var delayed = key.GetValue("DelayedAutostart") is int d && d != 0;
        return start switch
        {
            0 => "boot",
            1 => "system",
            2 => delayed ? "delayed-auto" : "auto",
            3 => "demand",
            4 => "disabled",
            _ => null,
        };
    }

    public static bool ServiceExists(string service) =>
        ServiceController.GetServices().Any(s => string.Equals(s.ServiceName, service, StringComparison.OrdinalIgnoreCase));

    /// <summary>True if all four tasks exist and this account can see them.</summary>
    public static bool Exist(string service)
    {
        if (!IsValidName(service)) return false;
        // Plain synchronous calls: this is used from the UI thread, where blocking on async work could deadlock.
        foreach (var op in Enum.GetValues<Op>())
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                SystemPrograms.Schtasks, $"/query /tn \"{TaskPath(service, op)}\"")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            });
            if (p is null) return false;
            p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            if (!p.WaitForExit(10_000) || p.ExitCode != 0) return false;
        }
        return true;
    }

    /// <summary>
    /// Do one operation on a service: directly if RampStart is elevated, otherwise through its task.
    /// resetTo is the start type to put back (only used directly; the reset task has its own).
    /// </summary>
    public static async Task ApplyAsync(string service, Op op, string? resetTo, CancellationToken ct)
    {
        if (!IsValidName(service)) throw new ArgumentException($"\"{service}\" isn't a valid service name");
        if (Environment.IsPrivilegedProcess)
        {
            var (code, output) = await ProcessHelper.RunHiddenAsync(Sc, ScArguments(service, op, resetTo), TimeSpan.FromSeconds(30), ct);
            // 1062 = not started (stop when already stopped), 1056 = already running: both fine.
            if (code != 0 && code != 1062 && code != 1056)
                throw new InvalidOperationException($"sc {ScArguments(service, op, resetTo)} failed ({code}): {output.Trim()}");
        }
        else
        {
            await VerifyAsync(service, op, ct);
            await ProcessHelper.RunScheduledTaskAsync(TaskPath(service, op), ct);
            // schtasks /run returns as soon as the task starts: confirm a start-type change actually happened.
            if (op is Op.Disable or Op.Reset)
            {
                var deadline = DateTime.UtcNow.AddSeconds(10);
                bool Done() => op == Op.Disable ? StartTypeOf(service) == "disabled" : StartTypeOf(service) != "disabled";
                while (!Done() && DateTime.UtcNow < deadline) await Task.Delay(250, ct);
                if (!Done()) throw new InvalidOperationException($"{TaskPath(service, op)} ran but {service}'s start type didn't change");
            }
        }
        if (op == Op.Disable) DisabledMarker.Add(service);
        if (op == Op.Reset) DisabledMarker.Remove(service);
    }

    /// <summary>
    /// Refuse to run a task that isn't exactly what RampStart created: one action, System32\sc.exe, the
    /// expected arguments. (Changing a highest-privilege task needs admin rights anyway; this makes sure.)
    /// </summary>
    public static async Task VerifyAsync(string service, Op op, CancellationToken ct)
    {
        // Read the definition through the Task Scheduler API (schtasks /xml output is UTF-16 and awkward to capture).
        var xml = await Task.Run(() =>
        {
            try
            {
                dynamic svc = Connect();
                dynamic task = svc.GetFolder($"\\{Folder}").GetTask(TaskName(service, op));
                return (string?)task.Xml;
            }
            catch { return null; }
        }, ct);
        if (string.IsNullOrEmpty(xml))
            throw new InvalidOperationException($"the admin task {TaskPath(service, op)} is missing; set it up again in Edit config");
        string? problem;
        try { problem = CheckDefinition(XDocument.Parse(xml.Trim()), service, op); }
        catch (System.Xml.XmlException ex) { problem = $"its definition couldn't be read ({ex.Message})"; }
        if (problem != null)
            throw new InvalidOperationException($"refusing to run {TaskPath(service, op)}: {problem}. Remove and set up the admin tasks again.");
    }

    private static readonly HashSet<string> ResetTypes = new(StringComparer.OrdinalIgnoreCase) { "auto", "delayed-auto", "demand" };

    private static string? CheckDefinition(XDocument doc, string service, Op op)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var actions = doc.Root?.Element(ns + "Actions")?.Elements().ToList() ?? new List<XElement>();
        if (actions.Count != 1 || actions[0].Name != ns + "Exec") return "it doesn't have exactly one command";
        var command = actions[0].Element(ns + "Command")?.Value.Trim().Trim('"') ?? "";
        var args = actions[0].Element(ns + "Arguments")?.Value.Trim() ?? "";
        if (!string.Equals(Path.GetFullPath(Environment.ExpandEnvironmentVariables(command)), Sc, StringComparison.OrdinalIgnoreCase))
            return $"it runs {command}, not {Sc}";
        if (op == Op.Reset)
        {
            var prefix = $"config \"{service}\" start= ";
            if (!args.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || !ResetTypes.Contains(args[prefix.Length..]))
                return $"its arguments are \"{args}\"";
        }
        else if (!string.Equals(args, ScArguments(service, op), StringComparison.OrdinalIgnoreCase))
            return $"its arguments are \"{args}\"";
        if (doc.Root?.Element(ns + "Triggers")?.HasElements == true) return "it has triggers (it should only run when RampStart asks)";
        return null;
    }

    /// <summary>
    /// Services RampStart has set to Disabled and not yet put back. If a restore fails (or never happens),
    /// RampStart puts them back the next time it starts with no session to restore.
    /// </summary>
    public static class DisabledMarker
    {
        private static readonly object Gate = new();
        private static string FilePath => Path.Combine(AppPaths.DataDirectory, "disabled-services.txt");

        public static IReadOnlyList<string> Names()
        {
            lock (Gate)
            {
                try { return File.Exists(FilePath) ? File.ReadAllLines(FilePath).Where(IsValidName).Distinct(StringComparer.OrdinalIgnoreCase).ToList() : new List<string>(); }
                catch { return new List<string>(); }
            }
        }

        public static void Add(string service) => Update(names => { if (!names.Contains(service, StringComparer.OrdinalIgnoreCase)) names.Add(service); });
        public static void Remove(string service) => Update(names => names.RemoveAll(n => string.Equals(n, service, StringComparison.OrdinalIgnoreCase)));

        private static void Update(Action<List<string>> change)
        {
            lock (Gate)
            {
                try
                {
                    var names = Names().ToList();
                    change(names);
                    Directory.CreateDirectory(AppPaths.DataDirectory);
                    if (names.Count == 0) File.Delete(FilePath);
                    else File.WriteAllLines(FilePath, names);
                }
                catch (Exception ex) { Log.Debug($"disabled-services marker: {ex.Message}"); }
            }
        }
    }

    /// <summary>
    /// Put back any service RampStart left Disabled (a failed or missed restore). Call only when no session
    /// is running and there's no unfinished session waiting to be restored.
    /// </summary>
    public static async Task HealLeftDisabledAsync(CancellationToken ct)
    {
        foreach (var name in DisabledMarker.Names())
        {
            if (StartTypeOf(name) != "disabled") { DisabledMarker.Remove(name); continue; } // already put back
            try
            {
                Log.Warn($"Service {name} is still disabled from an earlier flight; putting its start type back.");
                if (Exist(name))
                {
                    // The reset task knows the start type it had; use it even when elevated.
                    await VerifyAsync(name, Op.Reset, ct);
                    await ProcessHelper.RunScheduledTaskAsync(TaskPath(name, Op.Reset), ct);
                    await Task.Delay(2000, ct);
                    if (StartTypeOf(name) != "disabled") DisabledMarker.Remove(name);
                }
                else if (Environment.IsPrivilegedProcess)
                {
                    Log.Warn($"    no admin tasks for {name}, so its original start type isn't known; setting it to manual (demand).");
                    await ApplyAsync(name, Op.Reset, "demand", ct);
                }
                else Log.Warn($"    no admin tasks for {name}: set it back in services.msc, or set up its admin tasks in Edit config.");
            }
            catch (Exception ex) { Log.Error($"Couldn't put back service {name}", ex); }
        }
    }

    // ------------------------------------------------------------ setup (elevated)

    /// <summary>Create (or replace) the four tasks. Must run elevated.</summary>
    public static void Create(string service)
    {
        if (!IsValidName(service)) throw new ArgumentException($"\"{service}\" isn't a valid service name");
        var startType = StartTypeOf(service) ?? throw new InvalidOperationException($"There's no service called \"{service}\"");
        if (startType is "boot" or "system") throw new InvalidOperationException($"\"{service}\" is a driver; RampStart won't change it");
        // If it's disabled now there's nothing sensible to reset it to later.
        var resetTo = startType == "disabled" ? "demand" : startType;

        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var folder = GetOrCreateFolder();
        foreach (var op in Enum.GetValues<Op>())
        {
            var args = ScArguments(service, op, resetTo);
            var xml = TaskXml(user, $"RampStart: sc {args}", Sc, args);
            folder.RegisterTask(TaskName(service, op), xml, TASK_CREATE_OR_UPDATE, null, null, TASK_LOGON_S4U, TaskSddl());
        }
        Log.Info($"Created admin tasks for service {service} (reset start type: {resetTo}) in Task Scheduler\\{Folder}");
    }

    /// <summary>Remove the four tasks (missing ones are ignored). Must run elevated.</summary>
    public static void Remove(string service)
    {
        if (!IsValidName(service)) throw new ArgumentException($"\"{service}\" isn't a valid service name");
        dynamic svc = Connect();
        dynamic folder;
        try { folder = svc.GetFolder($"\\{Folder}"); }
        catch { return; }
        foreach (var op in Enum.GetValues<Op>())
        {
            try { folder.DeleteTask(TaskName(service, op), 0); }
            catch { /* not there */ }
        }
        Log.Info($"Removed admin tasks for service {service}");
    }

    /// <summary>
    /// The tasks' own permissions, set explicitly: Administrators and SYSTEM full control, this account
    /// read and run only, nobody else anything. So RampStart can run them but never change them.
    /// </summary>
    internal static string TaskSddl()
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("Can't read this account's SID");
        return $"D:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;{sid})";
    }

    internal const int TASK_CREATE_OR_UPDATE = 6;
    internal const int TASK_LOGON_S4U = 2;
    internal const int TASK_LOGON_INTERACTIVE_TOKEN = 3;

    internal static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't available");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }

    internal static dynamic GetOrCreateFolder()
    {
        dynamic svc = Connect();
        try { return svc.GetFolder($"\\{Folder}"); }
        catch { return svc.GetFolder("\\").CreateFolder(Folder, Type.Missing); }
    }

    /// <summary>Task definition: run one fixed command as the user, highest privileges, no trigger, 2-minute limit.</summary>
    private static string TaskXml(string user, string description, string command, string arguments) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo>
            <Author>RampStart</Author>
            <Description>{SecurityElement.Escape(description)}</Description>
          </RegistrationInfo>
          <Principals>
            <Principal id="Author">
              <UserId>{SecurityElement.Escape(user)}</UserId>
              <LogonType>S4U</LogonType>
              <RunLevel>HighestAvailable</RunLevel>
            </Principal>
          </Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
            <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <AllowStartOnDemand>true</AllowStartOnDemand>
            <Enabled>true</Enabled>
            <ExecutionTimeLimit>PT2M</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author">
            <Exec>
              <Command>{SecurityElement.Escape(command)}</Command>
              <Arguments>{SecurityElement.Escape(arguments)}</Arguments>
            </Exec>
          </Actions>
        </Task>
        """;
}
