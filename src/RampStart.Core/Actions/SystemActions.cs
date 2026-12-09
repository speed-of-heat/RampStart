using System.ComponentModel;
using System.ServiceProcess;
using RampStart.Core.Config;
using RampStart.Core.Engine;
using RampStart.Core.Win32;

namespace RampStart.Core.Actions;

public enum ServiceState { Stopped, Running }

/// <summary>
/// Stop or start a Windows service. Needs RampStart to run elevated; otherwise wrap the
/// change in a scheduled task and use "schtask" instead.
/// </summary>
[RampType("service")]
public sealed class ServiceAction : ActionBase
{
    public string ServiceName { get; set; } = "";
    public ServiceState State { get; set; } = ServiceState.Stopped;
    /// <summary>
    /// While it's stopped for the flight, also set it to Disabled, so nothing can start it again
    /// (Windows Update is started on demand by other parts of Windows). Put back afterwards.
    /// </summary>
    public bool Disable { get; set; }
    /// <summary>Put it back to how it was after the flight.</summary>
    public bool Restore { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;

    protected override string Summary => $"service {ServiceName} → {State.ToString().ToLowerInvariant()}";

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        using var sc = new ServiceController(ServiceName);
        ServiceControllerStatus status;
        try { status = sc.Status; }
        catch (InvalidOperationException) { Log.Warn($"    service {ServiceName} not found"); return; }

        var want = State == ServiceState.Running ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
        var startType = ServiceTasks.StartTypeOf(ServiceName);
        var disable = Disable && want == ServiceControllerStatus.Stopped && startType is not (null or "disabled");
        if (status == want && !disable) { Log.Debug($"    {ServiceName} already {want.ToString().ToLowerInvariant()}"); return; }

        // Services need admin rights: RampStart uses its admin tasks for this service unless it's elevated.
        if (!Environment.IsPrivilegedProcess && !ServiceTasks.Exist(ServiceName))
            throw new InvalidOperationException(
                $"changing the {ServiceName} service needs admin rights. In Edit config, select this step and " +
                "click \"Set up admin tasks\" (one UAC prompt); RampStart then uses those.");

        if (disable)
        {
            await ServiceTasks.ApplyAsync(ServiceName, ServiceTasks.Op.Disable, null, ctx.Token);
            Log.Info($"    {ServiceName} set to disabled (was {startType})");
        }
        if (status != want)
        {
            await ServiceTasks.ApplyAsync(ServiceName,
                want == ServiceControllerStatus.Stopped ? ServiceTasks.Op.Stop : ServiceTasks.Op.Start, null, ctx.Token);
            await Task.Run(() => sc.WaitForStatus(want, TimeSpan.FromSeconds(TimeoutSeconds)), ctx.Token);
            sc.Refresh();
            if (sc.Status != want)
                Log.Warn($"    {ServiceName} is {sc.Status.ToString().ToLowerInvariant()} after {TimeoutSeconds}s");
            else Log.Info($"    {ServiceName} {want.ToString().ToLowerInvariant()}");
        }

        if (Restore)
            ctx.Journal.Add(new RestoreItem
            {
                Kind = RestoreKind.Service,
                Label = $"restore service {ServiceName}",
                ServiceName = ServiceName,
                ServiceWasRunning = status == ServiceControllerStatus.Running,
                ServiceStartType = disable ? startType : null,
                TimeoutSeconds = TimeoutSeconds,
            });
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(ServiceName)) yield return "needs \"serviceName\"";
        else if (!ServiceTasks.IsValidName(ServiceName)) yield return "serviceName must be the service's short name (letters, digits, spaces, . _ -)";
        if (Disable && State == ServiceState.Running) yield return "disable only applies when stopping a service";
    }
}

public enum WindowOperation { Minimize, Close, Focus, Restore, Hide }

/// <summary>Minimise / close / focus windows by title and/or owning process (replaces nircmd win ...).</summary>
[RampType("window")]
public sealed class WindowAction : ActionBase
{
    public string? Title { get; set; }
    public TitleMatch Match { get; set; } = TitleMatch.Contains;
    public string? Process { get; set; }
    public WindowOperation Operation { get; set; } = WindowOperation.Minimize;
    /// <summary>Keep looking for up to this long if no matching window exists yet.</summary>
    public double WaitSeconds { get; set; }

    protected override string Summary =>
        $"{Operation.ToString().ToLowerInvariant()} window {(Title is null ? "" : $"\"{Title}\" ")}{(Process is null ? "" : $"[{Process}]")}".TrimEnd();

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(WaitSeconds);
        List<WindowInfo> hits;
        while ((hits = WindowHelper.Find(Title, Match, Process)).Count == 0 && DateTime.UtcNow < deadline)
            await Task.Delay(500, ctx.Token);

        if (hits.Count == 0) { Log.Debug("    no matching window"); return; }

        if (Operation == WindowOperation.Focus)
        {
            if (!WindowHelper.Focus(hits[0].Handle)) Log.Warn($"    could not focus \"{hits[0].Title}\"");
            return;
        }
        foreach (var w in hits)
        {
            switch (Operation)
            {
                case WindowOperation.Close: WindowHelper.Close(w.Handle); break;
                case WindowOperation.Restore: WindowHelper.Restore(w.Handle); break;
                case WindowOperation.Hide: WindowHelper.Hide(w.Handle); break;
                default: WindowHelper.Minimise(w.Handle); break;
            }
        }
        Log.Debug($"    {hits.Count} window(s)");
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Title) && string.IsNullOrWhiteSpace(Process))
            yield return "needs \"title\" and/or \"process\"";
        if (Match == TitleMatch.Regex && Title != null)
        {
            string? err = null;
            try { _ = new System.Text.RegularExpressions.Regex(Title); }
            catch (ArgumentException ex) { err = ex.Message; }
            if (err != null) yield return $"invalid regex: {err}";
        }
    }
}

/// <summary>Pause, optionally until a process or window appears.</summary>
[RampType("wait")]
public sealed class WaitAction : ActionBase
{
    public double Seconds { get; set; }
    public string? UntilProcess { get; set; }
    public string? UntilWindow { get; set; }
    public double TimeoutSeconds { get; set; } = 60;

    protected override string Summary =>
        UntilProcess != null ? $"wait for {UntilProcess}"
        : UntilWindow != null ? $"wait for window \"{UntilWindow}\""
        : $"wait {Seconds:0.#}s";

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        if (UntilProcess != null)
        {
            if (!await ProcessHelper.WaitForStartAsync(UntilProcess, TimeSpan.FromSeconds(TimeoutSeconds), ctx.Token))
                Log.Warn($"    timed out waiting for {UntilProcess}");
        }
        else if (UntilWindow != null)
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(TimeoutSeconds);
            while (WindowHelper.Find(UntilWindow, TitleMatch.Contains, null).Count == 0)
            {
                if (DateTime.UtcNow >= deadline) { Log.Warn($"    timed out waiting for window \"{UntilWindow}\""); break; }
                await Task.Delay(500, ctx.Token);
            }
        }
        if (Seconds > 0) await Task.Delay(TimeSpan.FromSeconds(Seconds), ctx.Token);
    }
}

/// <summary>Include a named group from "groups".</summary>
[RampType("group")]
public sealed class GroupAction : ActionBase
{
    public string Ref { get; set; } = "";
    protected override string Summary => $"group {Ref}";

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        if (!ctx.Config.Groups.TryGetValue(Ref, out var list))
            throw new KeyNotFoundException($"No group named \"{Ref}\"");
        if (ctx.Depth > 8) throw new InvalidOperationException("Groups nested too deeply (circular reference?)");
        ctx.Depth++;
        try { await ctx.RunAsync(list); }
        finally { ctx.Depth--; }
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Ref)) yield return "needs \"ref\"";
        else if (!cfg.Groups.ContainsKey(Ref)) yield return $"group \"{Ref}\" is not defined";
    }
}
