using System.Security;
using System.ServiceProcess;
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

    private static readonly Regex ValidName = new(@"^[A-Za-z0-9_.\-]{1,80}$", RegexOptions.CultureInvariant);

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
            await ProcessHelper.RunScheduledTaskAsync(TaskPath(service, op), ct);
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
            folder.RegisterTask(TaskName(service, op), xml, TASK_CREATE_OR_UPDATE, null, null, TASK_LOGON_S4U, null);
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

    private const int TASK_CREATE_OR_UPDATE = 6;
    private const int TASK_LOGON_S4U = 2;

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't available");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        return svc;
    }

    private static dynamic GetOrCreateFolder()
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
