using System.Security;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RampStart.Core.Win32;

/// <summary>
/// Lets RampStart start and stop an app that has to run as administrator (VoiceAttack, for example)
/// without RampStart itself running as administrator.
///
/// One UAC prompt (RampStart.exe --setup-app-tasks NAME "EXE", run elevated by the editor) creates two
/// tasks in Task Scheduler's RampStart folder:
///   app-NAME-start  runs EXE as the signed-in user with highest privileges, on the desktop
///                   ("run only when user is logged on", so its window is visible)
///   app-NAME-stop   System32\taskkill /IM NAME.exe /FI "USERNAME eq DOMAIN\user" /F, highest privileges,
///                   no window (S4U)
/// Same permissions as the service tasks: Administrators and SYSTEM full control, this account read and
/// run only. Before running one, RampStart checks it is still exactly what it created.
///
/// Unlike the service tasks, the start task runs a program that may sit in a folder you can write to.
/// Then anything running as you could replace it and get admin rights through the task; the editor
/// warns about that before creating it. (The same is true of a start task made by hand.)
/// </summary>
public static class AppTasks
{
    public enum Op { Start, Stop }

    private static readonly Regex ValidName = new(@"^[A-Za-z0-9_.\- ]{1,80}$", RegexOptions.CultureInvariant);

    public static bool IsValidName(string? name) => name != null && ValidName.IsMatch(name) && name.Trim() == name;

    public static string TaskName(string processName, Op op) => $"app-{processName}-{op.ToString().ToLowerInvariant()}";
    public static string TaskPath(string processName, Op op) => $"\\{ServiceTasks.Folder}\\{TaskName(processName, op)}";

    private static string Taskkill => Path.Combine(Environment.SystemDirectory, "taskkill.exe");

    private static string User => $"{Environment.UserDomainName}\\{Environment.UserName}";

    private static string KillArguments(string processName) =>
        $"/IM \"{processName}.exe\" /FI \"USERNAME eq {User}\" /F";

    /// <summary>The process name RampStart uses for an exe: its file name without .exe.</summary>
    public static string ProcessNameOf(string exePath) => Path.GetFileNameWithoutExtension(exePath);

    /// <summary>Why an exe can't have tasks made for it, or null if it can.</summary>
    public static string? CheckExe(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return "fill in Program (the app's .exe)";
        if (!Path.IsPathFullyQualified(exePath)) return "Program must be a full path, e.g. C:\\…\\App.exe";
        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "Program must be an .exe";
        if (!File.Exists(exePath)) return $"{exePath} doesn't exist";
        if (!IsValidName(ProcessNameOf(exePath))) return "the .exe name has characters RampStart won't put in a task name";
        return null;
    }

    /// <summary>
    /// True if this account can create files in the exe's folder, i.e. could replace the program the start
    /// task runs as administrator. Tested by creating (and at once deleting) a temporary file.
    /// </summary>
    public static bool FolderIsWritable(string exePath)
    {
        var dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir)) return false;
        try
        {
            var probe = Path.Combine(dir, $".rampstart-write-test-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
            return true;
        }
        catch (UnauthorizedAccessException) { return false; }
        catch (IOException) { return false; }
    }

    /// <summary>True if both tasks exist and this account can see them.</summary>
    public static bool Exist(string processName) =>
        IsValidName(processName) && ReadXml(TaskName(processName, Op.Start)) != null && ReadXml(TaskName(processName, Op.Stop)) != null;

    /// <summary>"\RampStart\app-NAME-start" → (NAME, Start); null for any other task name.</summary>
    public static (string ProcessName, Op Op)? Parse(string? taskName)
    {
        var m = Regex.Match(taskName ?? "", @"^\\?RampStart\\app-(?<name>.+)-(?<op>start|stop)$", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        return (m.Groups["name"].Value, m.Groups["op"].Value.Equals("start", StringComparison.OrdinalIgnoreCase) ? Op.Start : Op.Stop);
    }

    /// <summary>
    /// If taskName is one of RampStart's app tasks, refuse to go on unless it's still exactly what RampStart
    /// created (for a start task: running expectedExe, when given). Any other task name passes untouched.
    /// </summary>
    public static async Task VerifyIfOursAsync(string? taskName, string? expectedExe, CancellationToken ct)
    {
        if (Parse(taskName) is not { } t) return;
        var xml = await Task.Run(() => ReadXml(TaskName(t.ProcessName, t.Op)), ct);
        if (xml is null) throw new InvalidOperationException($"the admin task {taskName} is missing; set it up again in Edit config");
        string? problem;
        try { problem = CheckDefinition(XDocument.Parse(xml), t.ProcessName, t.Op, expectedExe); }
        catch (System.Xml.XmlException ex) { problem = $"its definition couldn't be read ({ex.Message})"; }
        if (problem != null)
            throw new InvalidOperationException($"refusing to run {taskName}: {problem}. Remove and set up the admin tasks again.");
    }

    private static string? CheckDefinition(XDocument doc, string processName, Op op, string? expectedExe)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var actions = doc.Root?.Element(ns + "Actions")?.Elements().ToList() ?? new List<XElement>();
        if (actions.Count != 1 || actions[0].Name != ns + "Exec") return "it doesn't have exactly one command";
        if (doc.Root?.Element(ns + "Triggers")?.HasElements == true) return "it has triggers (it should only run when RampStart asks)";
        var command = Path.GetFullPath(Environment.ExpandEnvironmentVariables(actions[0].Element(ns + "Command")?.Value.Trim().Trim('"') ?? ""));
        var args = actions[0].Element(ns + "Arguments")?.Value.Trim() ?? "";
        if (op == Op.Stop)
        {
            if (!command.Equals(Taskkill, StringComparison.OrdinalIgnoreCase)) return $"it runs {command}, not {Taskkill}";
            if (!args.Equals(KillArguments(processName), StringComparison.OrdinalIgnoreCase)) return $"its arguments are \"{args}\"";
            return null;
        }
        if (!ProcessNameOf(command).Equals(processName, StringComparison.OrdinalIgnoreCase)) return $"it runs {command}";
        if (expectedExe != null && !command.Equals(Path.GetFullPath(expectedExe), StringComparison.OrdinalIgnoreCase))
            return $"it runs {command}, but the step's Program is {expectedExe}";
        if (args.Length > 0) return "it passes arguments";
        return null;
    }

    private static string? ReadXml(string taskName)
    {
        try
        {
            dynamic svc = ServiceTasks.Connect();
            dynamic task = svc.GetFolder($"\\{ServiceTasks.Folder}").GetTask(taskName);
            return (string?)task.Xml;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------ setup (elevated)

    /// <summary>Create (or replace) the start and stop tasks for an exe. Must run elevated.</summary>
    public static void Create(string exePath)
    {
        if (CheckExe(exePath) is { } problem) throw new ArgumentException(problem);
        var name = ProcessNameOf(exePath);
        var folder = ServiceTasks.GetOrCreateFolder();

        var start = TaskXml("InteractiveToken", $"RampStart: start {name} as administrator", exePath, "",
            Path.GetDirectoryName(exePath), timeLimit: "PT0S"); // the task lasts as long as the app: no time limit
        folder.RegisterTask(TaskName(name, Op.Start), start, ServiceTasks.TASK_CREATE_OR_UPDATE, null, null,
            ServiceTasks.TASK_LOGON_INTERACTIVE_TOKEN, ServiceTasks.TaskSddl());

        var stop = TaskXml("S4U", $"RampStart: close {name}", Taskkill, KillArguments(name), null, timeLimit: "PT2M");
        folder.RegisterTask(TaskName(name, Op.Stop), stop, ServiceTasks.TASK_CREATE_OR_UPDATE, null, null,
            ServiceTasks.TASK_LOGON_S4U, ServiceTasks.TaskSddl());

        Log.Info($"Created admin tasks for {name} ({exePath}) in Task Scheduler\\{ServiceTasks.Folder}");
    }

    /// <summary>Remove both tasks (missing ones are ignored). Must run elevated.</summary>
    public static void Remove(string processName)
    {
        if (!IsValidName(processName)) throw new ArgumentException($"\"{processName}\" isn't a valid name");
        dynamic svc = ServiceTasks.Connect();
        dynamic folder;
        try { folder = svc.GetFolder($"\\{ServiceTasks.Folder}"); }
        catch { return; }
        foreach (var op in Enum.GetValues<Op>())
        {
            try { folder.DeleteTask(TaskName(processName, op), 0); }
            catch { /* not there */ }
        }
        Log.Info($"Removed admin tasks for {processName}");
    }

    private static string TaskXml(string logonType, string description, string command, string arguments, string? workingDirectory, string timeLimit)
    {
        var args = arguments.Length > 0 ? $"<Arguments>{SecurityElement.Escape(arguments)}</Arguments>" : "";
        var wd = workingDirectory != null ? $"<WorkingDirectory>{SecurityElement.Escape(workingDirectory)}</WorkingDirectory>" : "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Author>RampStart</Author>
                <Description>{SecurityElement.Escape(description)}</Description>
              </RegistrationInfo>
              <Principals>
                <Principal id="Author">
                  <UserId>{SecurityElement.Escape(User)}</UserId>
                  <LogonType>{logonType}</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <ExecutionTimeLimit>{timeLimit}</ExecutionTimeLimit>
                <Priority>5</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{SecurityElement.Escape(command)}</Command>
                  {args}{wd}
                </Exec>
              </Actions>
            </Task>
            """;
    }
}
