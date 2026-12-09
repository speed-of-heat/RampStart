using System.Diagnostics;
using RampStart.Core.Config;
using RampStart.Core.Engine;
using RampStart.Core.Win32;

namespace RampStart.Core.Actions;

/// <summary>Start a companion program (if it isn't already running).</summary>
[RampType("launch")]
public sealed class LaunchAction : ActionBase
{
    /// <summary>Executable path, or for via=shell a shell target such as "shell:appsFolder\App!Id".</summary>
    public string? Path { get; set; }
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    /// <summary>Process name used to detect "already running" and to close it later. Defaults to the exe name.</summary>
    public string? ProcessName { get; set; }
    public LaunchVia Via { get; set; } = LaunchVia.Direct;
    /// <summary>Task Scheduler task to run when via=scheduledTask (use this for elevated apps).</summary>
    public string? TaskName { get; set; }
    public StartWindow Window { get; set; } = StartWindow.Normal;

    public bool SkipIfRunning { get; set; } = true;
    /// <summary>Close and relaunch if already running (e.g. VoiceAttack after DCS starts).</summary>
    public bool RestartIfRunning { get; set; }
    /// <summary>
    /// Close and relaunch only if it has been running since before this session changed a default
    /// sound device (apps like VoiceAttack pick their audio devices when they start).
    /// </summary>
    public bool RestartIfAudioChanged { get; set; }
    /// <summary>Wait up to this long for the process to appear.</summary>
    public double WaitForStartSeconds { get; set; }
    /// <summary>Fixed pause after starting (some apps need settling time).</summary>
    public double WaitAfterSeconds { get; set; }

    /// <summary>Close it after the flight: never, only if RampStart started it, or always.</summary>
    public CloseOnExit CloseOnExit { get; set; } = CloseOnExit.Never;
    public CloseMethod CloseMethod { get; set; } = CloseMethod.Graceful;
    public string? CloseTaskName { get; set; }
    public int CloseTimeoutSeconds { get; set; } = 10;
    public bool ForceClose { get; set; }

    protected override string Summary => $"launch {ResolvedProcessName ?? TaskName ?? Path}";
    public override string ProgressText => Name != null ? $"Starting {Name}" : base.ProgressText;

    /// <summary>The process this launch tracks (explicit processName, or the exe name for direct launches).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? TrackedProcessName => ResolvedProcessName;

    /// <summary>True if any running copy started before this session's last default-device change.</summary>
    private static bool StartedBeforeAudioChange(ActionContext ctx, string proc)
    {
        if (ctx.AudioChangedUtc is not { } changed) return false;
        var procs = ProcessHelper.Find(proc);
        try
        {
            foreach (var p in procs)
            {
                try { if (p.StartTime.ToUniversalTime() < changed) return true; }
                catch { return true; } // can't tell: restart to be safe
            }
            return false;
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }

    private string? ResolvedProcessName =>
        !string.IsNullOrWhiteSpace(ProcessName) ? ProcessName
        : Via == LaunchVia.Direct && !string.IsNullOrWhiteSpace(Path)
            ? System.IO.Path.GetFileNameWithoutExtension(ActionContext.Unquote(Environment.ExpandEnvironmentVariables(Path)))
            : null;

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        var proc = ResolvedProcessName;
        var running = proc != null && ProcessHelper.IsRunning(proc);

        var restart = running && (RestartIfRunning || (RestartIfAudioChanged && StartedBeforeAudioChange(ctx, proc!)));
        if (running && !restart && RestartIfAudioChanged)
            Log.Info($"    {proc} running and the sound devices haven't changed since it started – leaving it");
        if (restart)
        {
            Log.Info(RestartIfRunning ? $"    {proc} running – restarting it"
                                      : $"    {proc} has been running since before the sound devices changed – restarting it");
            await StopProcessAsync(ctx, proc!, CloseMethod, CloseTaskName,
                TimeSpan.FromSeconds(CloseTimeoutSeconds), ForceClose);
            running = ProcessHelper.IsRunning(proc!);
        }

        if (running && SkipIfRunning)
        {
            Log.Info($"    {proc} already running");
            if (CloseOnExit == CloseOnExit.Always) QueueClose(ctx, proc!);
            return;
        }

        switch (Via)
        {
            case LaunchVia.ScheduledTask:
                // RampStart's own admin tasks are checked against this step's Program before they're run.
                await AppTasks.VerifyIfOursAsync(TaskName, string.IsNullOrWhiteSpace(Path) ? null : ctx.ExpandPath(Path), ctx.Token);
                await ProcessHelper.RunScheduledTaskAsync(TaskName!, ctx.Token);
                break;
            case LaunchVia.Shell:
                var target = ctx.ExpandPath(Path);
                if (target.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                    Process.Start(new ProcessStartInfo(SystemPrograms.Explorer, target) { UseShellExecute = true })?.Dispose();
                else
                    Process.Start(new ProcessStartInfo(target, ctx.Expand(Arguments)) { UseShellExecute = true })?.Dispose();
                break;
            default:
                var exe = ctx.ExpandPath(Path);
                if (!File.Exists(exe)) throw new FileNotFoundException($"Not found: {exe}");
                var style = Window switch
                {
                    StartWindow.Minimized => ProcessWindowStyle.Minimized,
                    StartWindow.Hidden => ProcessWindowStyle.Hidden,
                    _ => ProcessWindowStyle.Normal,
                };
                ProcessHelper.Start(exe, ctx.Expand(Arguments), ctx.ExpandPath(WorkingDirectory), style)?.Dispose();
                break;
        }

        if (proc != null && WaitForStartSeconds > 0)
        {
            if (!await ProcessHelper.WaitForStartAsync(proc, TimeSpan.FromSeconds(WaitForStartSeconds), ctx.Token))
                Log.Warn($"    {proc} did not appear within {WaitForStartSeconds:0}s");
        }

        if (proc != null && CloseOnExit != CloseOnExit.Never) QueueClose(ctx, proc);

        if (WaitAfterSeconds > 0) await Task.Delay(TimeSpan.FromSeconds(WaitAfterSeconds), ctx.Token);
    }

    private void QueueClose(ActionContext ctx, string proc) => ctx.Journal.Add(new RestoreItem
    {
        Kind = RestoreKind.CloseCompanion,
        Label = $"close {proc}",
        ProcessName = proc,
        CloseMethod = CloseMethod,
        TaskName = CloseTaskName,
        TimeoutSeconds = CloseTimeoutSeconds,
        Force = ForceClose,
    });

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (Via == LaunchVia.ScheduledTask && string.IsNullOrWhiteSpace(TaskName))
            yield return "via \"scheduledTask\" needs \"taskName\"";
        if (Via != LaunchVia.ScheduledTask && string.IsNullOrWhiteSpace(Path))
            yield return "needs \"path\"";
        if (CloseMethod == CloseMethod.ScheduledTask && string.IsNullOrWhiteSpace(CloseTaskName))
            yield return "closeMethod \"scheduledTask\" needs \"closeTaskName\"";
        if ((CloseOnExit != CloseOnExit.Never || RestartIfRunning || RestartIfAudioChanged) && ResolvedProcessName is null)
            yield return "closeOnExit/restartIfRunning need \"processName\" (it can't be inferred for this launch method)";
    }
}

/// <summary>
/// Stop programs that hurt performance (or must not be running at launch), optionally
/// bringing them back after the flight.
/// </summary>
[RampType("stop")]
public sealed class StopAction : ActionBase
{
    public string? Process { get; set; }
    public List<string> Processes { get; set; } = new();
    public CloseMethod Method { get; set; } = CloseMethod.Graceful;
    public string? TaskName { get; set; }
    public int TimeoutSeconds { get; set; } = 10;
    /// <summary>Kill it if a graceful close times out. Default off: it may be holding unsaved work.</summary>
    public bool Force { get; set; }
    /// <summary>
    /// Wait up to this long for it to stop writing before stopping it, for example a sync engine finishing
    /// an upload. If it's still busy at the end it's left running. 0 = don't wait.
    /// </summary>
    public int WaitForIdleSeconds { get; set; }

    /// <summary>Writes must stay below this rate for this long to count as idle.</summary>
    private static readonly TimeSpan IdleQuiet = TimeSpan.FromSeconds(3);
    private const long IdleBytesPerSecond = 64 * 1024;

    /// <summary>Relaunch after the flight using the captured path and command line.</summary>
    public bool Restore { get; set; }
    public string? RestorePath { get; set; }
    public string? RestoreArguments { get; set; }
    /// <summary>Restore by running this scheduled task instead of relaunching the exe.</summary>
    public string? RestoreTaskName { get; set; }
    /// <summary>
    /// How the relaunched app comes back: minimized (default), hidden (tray apps such as Command Palette)
    /// or normal. Enforced on the app's window too, since some apps ignore the start-up window style.
    /// </summary>
    public StartWindow RestoreWindow { get; set; } = StartWindow.Minimized;

    [System.Text.Json.Serialization.JsonIgnore]
    public IEnumerable<string> ProcessNames => AllNames;

    private IEnumerable<string> AllNames =>
        (Process is null ? Processes : Processes.Prepend(Process)).Where(n => !string.IsNullOrWhiteSpace(n));

    protected override string Summary => $"stop {string.Join(", ", AllNames)}";
    public override string ProgressText => Name != null ? $"Stopping {Name}" : base.ProgressText;

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        foreach (var name in AllNames)
        {
            if (!ProcessHelper.IsRunning(name))
            {
                Log.Debug($"    {name} not running");
                continue;
            }

            if (WaitForIdleSeconds > 0)
            {
                var started = DateTime.UtcNow;
                if (!await ProcessHelper.WaitForWritesToSettleAsync(name, IdleQuiet,
                        TimeSpan.FromSeconds(WaitForIdleSeconds), IdleBytesPerSecond, ctx.Token))
                {
                    Log.Warn($"    {name} still busy after {WaitForIdleSeconds}s; leaving it running");
                    continue;
                }
                var waited = (DateTime.UtcNow - started).TotalSeconds;
                if (waited > IdleQuiet.TotalSeconds + 1) Log.Info($"    {name} finished writing after {waited:0}s");
                else Log.Debug($"    {name} idle");
            }

            var captured = Restore && RestoreTaskName is null
                ? ProcessHelper.CaptureLaunchInfo(name)
                : new List<ProcessLaunchInfo>();

            await StopProcessAsync(ctx, name, Method, TaskName, TimeSpan.FromSeconds(TimeoutSeconds), Force);

            if (ProcessHelper.IsRunning(name))
            {
                Log.Warn($"    {name} is still running (refused to close)");
                continue;
            }
            Log.Info($"    stopped {name}");

            if (!Restore) continue;

            if (RestoreTaskName != null)
            {
                ctx.Journal.Add(new RestoreItem
                {
                    Kind = RestoreKind.RunScheduledTask, Label = $"restore {name}",
                    ProcessName = name, TaskName = RestoreTaskName,
                });
                continue;
            }

            var path = RestorePath != null ? ctx.Expand(RestorePath) : captured.FirstOrDefault()?.ExecutablePath;
            if (path is null)
            {
                Log.Warn($"    can't restore {name}: path unknown – set \"restorePath\"");
                continue;
            }
            ctx.Journal.Add(new RestoreItem
            {
                Kind = RestoreKind.Relaunch, Label = $"relaunch {name}",
                ProcessName = name, Path = path,
                Arguments = RestoreArguments != null ? ctx.Expand(RestoreArguments) : captured.FirstOrDefault()?.Arguments,
                Window = RestoreWindow,
            });
        }
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (!AllNames.Any()) yield return "needs \"process\" or \"processes\"";
        if (Method == CloseMethod.ScheduledTask && string.IsNullOrWhiteSpace(TaskName))
            yield return "method \"scheduledTask\" needs \"taskName\"";
        if (WaitForIdleSeconds is < 0 or > 600) yield return "\"waitForIdleSeconds\" must be between 0 and 600";
    }
}

/// <summary>Run a command (nircmd, a PowerShell script, ...).</summary>
[RampType("run")]
public sealed class RunAction : ActionBase
{
    public string Command { get; set; } = "";
    public string? Arguments { get; set; }
    public string? WorkingDirectory { get; set; }
    public bool Wait { get; set; } = true;
    public bool Hidden { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 60;
    /// <summary>If set, any other exit code is treated as a failure.</summary>
    public int? ExpectedExitCode { get; set; }

    /// <summary>
    /// Command to run after the flight to undo this one (e.g. OneDrive /background after /shutdown).
    /// Recorded in the session journal, so it also runs on "Restore previous session" after a crash.
    /// Defaults to <see cref="Command"/> if only undoArguments is given.
    /// </summary>
    public string? UndoCommand { get; set; }
    public string? UndoArguments { get; set; }

    protected override string Summary => $"run {Command} {Arguments}".TrimEnd();

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        var cmd = ctx.Expand(Command);
        var args = ctx.Expand(Arguments);
        var wd = ctx.ExpandPath(WorkingDirectory);

        // Queue the undo before running, so a crash part-way through still restores it.
        if (UndoCommand != null || UndoArguments != null)
            ctx.Journal.Add(new RestoreItem
            {
                Kind = RestoreKind.RunCommand,
                Label = $"undo {DisplayName}",
                Path = ctx.Expand(UndoCommand ?? Command),
                Arguments = ctx.Expand(UndoArguments),
            });

        if (Hidden && Wait)
        {
            var (code, output) = await ProcessHelper.RunHiddenAsync(cmd, args, TimeSpan.FromSeconds(TimeoutSeconds), ctx.Token, wd);
            if (!string.IsNullOrWhiteSpace(output)) Log.Debug($"    output: {output.Trim()}");
            if (ExpectedExitCode is { } want && code != want)
                throw new InvalidOperationException($"exit code {code}, expected {want}");
            return;
        }

        var psi = new ProcessStartInfo(cmd, args)
        {
            UseShellExecute = true,
            WindowStyle = Hidden ? ProcessWindowStyle.Hidden : ProcessWindowStyle.Normal,
        };
        if (!string.IsNullOrEmpty(wd)) psi.WorkingDirectory = wd;
        using var p = System.Diagnostics.Process.Start(psi);
        if (Wait && p != null)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));
            await p.WaitForExitAsync(cts.Token);
        }
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Command)) yield return "needs \"command\"";
    }
}

/// <summary>Run a Task Scheduler task by name.</summary>
[RampType("schtask")]
public sealed class ScheduledTaskAction : ActionBase
{
    public string TaskName { get; set; } = "";
    /// <summary>
    /// Task to run after the flight to reverse this one (e.g. StopTobiiServices after StartTobiiServices).
    /// Recorded in the session journal, so it also runs on "Restore previous session" after a crash.
    /// </summary>
    public string? UndoTaskName { get; set; }

    protected override string Summary => $"scheduled task \"{TaskName}\"";

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        if (!string.IsNullOrWhiteSpace(UndoTaskName))
            ctx.Journal.Add(new RestoreItem
            {
                Kind = RestoreKind.RunScheduledTask,
                Label = $"scheduled task \"{UndoTaskName}\"",
                TaskName = UndoTaskName,
            });
        await ProcessHelper.RunScheduledTaskAsync(TaskName, ctx.Token);
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(TaskName)) yield return "needs \"taskName\"";
    }
}
