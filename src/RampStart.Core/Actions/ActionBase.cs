using System.Text.Json.Serialization;
using RampStart.Core.Conditions;
using RampStart.Core.Config;
using RampStart.Core.Engine;

namespace RampStart.Core.Actions;

/// <summary>
/// graceful: ask each window to close. kill: end it at once. scheduledTask: run a task (admin apps).
/// sessionEnd: ask it to close as Windows does at sign-out, so it saves its whole state (e.g. every
/// browser window and tab) through its own shutdown.
/// </summary>
public enum CloseMethod { Graceful, Kill, ScheduledTask, SessionEnd }
public enum CloseOnExit { Never, IfStarted, Always }
public enum LaunchVia { Direct, ScheduledTask, Shell }
public enum StartWindow { Normal, Minimized, Hidden }

/// <summary>
/// Base for every config action. To add a new kind of action: subclass this, give it
/// [RampType("yourName")] and add it to RampStart.Core (RampStart loads no external DLLs).
/// Public settable properties become config keys (camelCase).
/// </summary>
public abstract class ActionBase
{
    /// <summary>Discriminator from config ("launch", "stop", ...).</summary>
    public string? Type { get; set; }
    /// <summary>Optional label for logs and the UI.</summary>
    public string? Name { get; set; }
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>Only run when this condition is true.</summary>
    public Condition? When { get; set; }
    /// <summary>Pause before running.</summary>
    public double DelaySeconds { get; set; }
    /// <summary>If false, a failure aborts the rest of the phase (and the session, before DCS launches).</summary>
    public bool ContinueOnError { get; set; } = true;

    [JsonIgnore] public string DisplayName => Name ?? Summary;
    [JsonIgnore] protected abstract string Summary { get; }
    /// <summary>Line shown in the progress window.</summary>
    [JsonIgnore] public virtual string ProgressText => Name ?? Engine.ProgressTracker.Capitalise(Summary);

    public abstract Task ExecuteAsync(ActionContext ctx);

    public virtual IEnumerable<string> Validate(RampConfig cfg) { yield break; }

    protected static Task StopProcessAsync(ActionContext ctx, string processName, CloseMethod method,
        string? taskName, TimeSpan timeout, bool force)
        => StopProcessAsync(processName, method, taskName, timeout, force, ctx.Token);

    public static async Task StopProcessAsync(string processName, CloseMethod method,
        string? taskName, TimeSpan timeout, bool force, CancellationToken ct)
    {
        switch (method)
        {
            case CloseMethod.ScheduledTask:
                await Win32.AppTasks.VerifyIfOursAsync(taskName, null, ct);
                await Win32.ProcessHelper.RunScheduledTaskAsync(taskName!, ct);
                if (!await Win32.ProcessHelper.WaitForExitAsync(processName, timeout, ct))
                    Log.Warn($"    {processName} still running {timeout.TotalSeconds:0}s after task \"{taskName}\"");
                break;
            case CloseMethod.Kill:
                await Win32.ProcessHelper.KillAsync(processName, timeout, ct);
                break;
            case CloseMethod.SessionEnd:
            {
                var asked = await Task.Run(() => Win32.RestartManager.RequestSessionEndClose(processName), ct);
                if (asked == 0)
                {
                    // No windows to ask (e.g. running in the background only): fall back to a normal close.
                    Log.Debug($"    {processName}: no windows for a session-end close; closing normally");
                    await Win32.ProcessHelper.CloseAsync(processName, timeout, force, ct);
                    break;
                }
                if (await Win32.ProcessHelper.WaitForExitAsync(processName, timeout, ct)) break;
                if (force)
                {
                    Log.Warn($"{processName} still running {timeout.TotalSeconds:0}s after the session-end request; killing it.");
                    await Win32.ProcessHelper.KillAsync(processName, TimeSpan.FromSeconds(5), ct);
                }
                else Log.Warn($"{processName} still running {timeout.TotalSeconds:0}s after the session-end request; leaving it running.");
                break;
            }
            default:
                await Win32.ProcessHelper.CloseAsync(processName, timeout, force, ct);
                break;
        }
    }
}
