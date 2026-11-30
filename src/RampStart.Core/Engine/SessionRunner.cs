using System.Diagnostics;
using System.ServiceProcess;
using RampStart.Core.Actions;
using RampStart.Core.Config;
using RampStart.Core.Win32;

namespace RampStart.Core.Engine;

public enum SessionState { Idle, PreFlight, LaunchingDcs, WaitingForDcs, InFlight, PostFlight, Restoring }

/// <summary>
/// One flight: pre-flight → launch DCS → in-flight → wait for exit → post-flight → restore.
/// Teardown always runs, whether DCS exited normally, something failed, or the user ended the session.
/// </summary>
public sealed class SessionRunner
{
    private CancellationTokenSource? _cts;

    public SessionState State { get; private set; } = SessionState.Idle;
    public string? ActiveProfile { get; private set; }
    public bool IsBusy => State != SessionState.Idle;

    public event Action<SessionState>? StateChanged;
    /// <summary>(title, message, isError)</summary>
    public event Action<string, string, bool>? Notify;

    public static Profile SelectProfile(RampConfig cfg, string? name, bool quiet = false)
    {
        if (!string.IsNullOrWhiteSpace(name))
            return cfg.Profiles.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                   ?? throw new ConfigException($"No profile named \"{name}\".");

        foreach (var p in cfg.Profiles)
        {
            if (p.When is null) return p;
            if (p.When.Evaluate())
            {
                if (!quiet) Log.Info($"Profile \"{p.Name}\" selected ({p.When.Describe()})");
                return p;
            }
        }
        throw new ConfigException("No profile matched. Add a final profile with no \"when\" as a fallback.");
    }

    /// <param name="launchDcs">
    /// true: RampStart launches DCS. false: prepare, then wait (indefinitely) for DCS to be started
    /// some other way – handy while migrating off DCS Updater.
    /// </param>
    public async Task FlyAsync(RampConfig cfg, string? profileName, bool launchDcs = true)
    {
        if (IsBusy) throw new InvalidOperationException("A session is already running.");

        var profile = SelectProfile(cfg, profileName);
        ActiveProfile = profile.Name;

        // Carry over anything a crashed earlier session never restored.
        var journal = SessionJournal.LoadPending() ?? new SessionJournal();
        journal.Profile = profile.Name;
        journal.StartedUtc = DateTime.UtcNow;
        journal.Save();

        var cts = new CancellationTokenSource();
        _cts = cts;
        var ctx = new ActionContext(cfg, profile, journal, cts.Token);
        var dcsName = cfg.Dcs.ProcessName;
        Log.Info($"=== Session start: profile \"{profile.Name}\" ===");

        try
        {
            SetState(SessionState.PreFlight);
            ctx.Phase = FlightPhase.PreFlight;
            await ctx.RunAsync(profile.PreFlight);

            if (ProcessHelper.IsRunning(dcsName))
            {
                Log.Info("DCS already running – attaching.");
            }
            else if (launchDcs)
            {
                SetState(SessionState.LaunchingDcs);
                LaunchDcs(ctx);
                if (!await ProcessHelper.WaitForStartAsync(dcsName, TimeSpan.FromSeconds(cfg.Dcs.StartTimeoutSeconds), ctx.Token))
                    throw new System.TimeoutException($"DCS did not start within {cfg.Dcs.StartTimeoutSeconds}s.");
            }
            else
            {
                SetState(SessionState.WaitingForDcs);
                Log.Info("Ready – waiting for DCS to be started.");
                RaiseNotify("Ready for DCS", "Pre-flight done. Start DCS when you're ready.", false);
                while (!ProcessHelper.IsRunning(dcsName)) await Task.Delay(1000, ctx.Token);
            }

            SetState(SessionState.InFlight);
            ctx.Phase = FlightPhase.InFlight;
            Log.Info("DCS is running.");
            try { await ctx.RunAsync(profile.InFlight); }
            catch (ActionFailedException ex) { Log.Error(ex.Message); } // DCS is up; still wait for it to close.

            await WaitForDcsExitAsync(cfg, ctx.Token);
            Log.Info("DCS has exited.");
        }
        catch (OperationCanceledException)
        {
            Log.Info("Session ended by user.");
        }
        catch (AbortSessionException ex)
        {
            Log.Info(ex.Message);
        }
        catch (Exception ex)
        {
            Log.Error("Session aborted", ex);
            RaiseNotify("Session aborted", ex.Message, true);
        }
        finally
        {
            await TeardownAsync(cfg, profile, journal);
            _cts = null;
            cts.Dispose();
            ActiveProfile = null;
            SetState(SessionState.Idle);
            Log.Info("=== Session end ===");
        }
    }

    /// <summary>Stop waiting and go straight to post-flight + restore.</summary>
    public void EndSession() => _cts?.Cancel();

    private static void LaunchDcs(ActionContext ctx)
    {
        var d = ctx.Config.Dcs;
        var exe = ResolveDcsExecutable(ctx);
        var args = $"{ctx.Expand(d.Arguments)} {ctx.Expand(ctx.Profile.DcsArguments)}".Trim();
        Log.Info($"Launching DCS: \"{exe}\" {args}");
        ProcessHelper.Start(exe, args, Path.GetDirectoryName(exe), ProcessWindowStyle.Normal)?.Dispose();
    }

    /// <summary>Configured exe, else its bin\ ↔ bin-mt\ sibling.</summary>
    public static string ResolveDcsExecutable(ActionContext ctx)
    {
        var d = ctx.Config.Dcs;
        var exe = ctx.Expand(Path.IsPathRooted(d.Executable) ? d.Executable : Path.Combine(d.InstallPath, d.Executable));
        if (File.Exists(exe)) return exe;

        var dir = Path.GetDirectoryName(exe)!;
        var folder = Path.GetFileName(dir);
        string? alt = folder.Equals("bin", StringComparison.OrdinalIgnoreCase) ? "bin-mt"
            : folder.Equals("bin-mt", StringComparison.OrdinalIgnoreCase) ? "bin" : null;
        if (alt != null)
        {
            var altExe = Path.Combine(Path.GetDirectoryName(dir)!, alt, Path.GetFileName(exe));
            if (File.Exists(altExe))
            {
                Log.Warn($"{exe} not found; using {altExe}. Update dcs.executable to silence this.");
                return altExe;
            }
        }
        throw new FileNotFoundException($"DCS executable not found: {exe}");
    }

    private static async Task WaitForDcsExitAsync(RampConfig cfg, CancellationToken ct)
    {
        var grace = TimeSpan.FromSeconds(Math.Max(1, cfg.Dcs.ExitGraceSeconds));
        DateTime? goneSince = null;
        while (true)
        {
            await Task.Delay(2000, ct);
            if (ProcessHelper.IsRunning(cfg.Dcs.ProcessName)) { goneSince = null; continue; }
            goneSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - goneSince >= grace) return;
        }
    }

    private async Task TeardownAsync(RampConfig cfg, Profile profile, SessionJournal journal)
    {
        // Teardown is never cancelled – it's what puts the PC back.
        var ctx = new ActionContext(cfg, profile, journal, CancellationToken.None) { Phase = FlightPhase.PostFlight };
        SetState(SessionState.PostFlight);
        try { await ctx.RunAsync(profile.PostFlight); }
        catch (Exception ex) { Log.Error("Post-flight failed", ex); }

        if (profile.AutoRestore)
        {
            SetState(SessionState.Restoring);
            await RestoreAsync(journal);
        }
        else if (!journal.IsEmpty)
        {
            Log.Info($"autoRestore is off; {journal.Items.Count} item(s) left for \"Restore previous session\".");
        }
    }

    /// <summary>Undo everything in the journal, newest first (so companions close before background apps return).</summary>
    public static async Task RestoreAsync(SessionJournal journal)
    {
        if (journal.IsEmpty) { SessionJournal.Delete(); return; }
        Log.Info($"Restoring {journal.Items.Count} item(s)");
        foreach (var item in journal.Items.AsEnumerable().Reverse().ToList())
        {
            Log.Info($"  ◂ {item.Label}");
            try { await RestoreItemAsync(item); }
            catch (Exception ex) { Log.Error($"    {item.Label} failed", ex); }
            journal.Remove(item);
        }
        SessionJournal.Delete();
    }

    private static async Task RestoreItemAsync(RestoreItem item)
    {
        var ct = CancellationToken.None;
        switch (item.Kind)
        {
            case RestoreKind.CloseCompanion:
                if (item.ProcessName != null && ProcessHelper.IsRunning(item.ProcessName))
                    await ActionBase.StopProcessAsync(item.ProcessName, item.CloseMethod, item.TaskName,
                        TimeSpan.FromSeconds(item.TimeoutSeconds), item.Force, ct);
                break;

            case RestoreKind.Relaunch:
                if (item.ProcessName != null && ProcessHelper.IsRunning(item.ProcessName)) break;
                Log.Info($"    \"{item.Path}\" {item.Arguments} (window: {item.Window.ToString().ToLowerInvariant()})");
                var style = item.Window switch
                {
                    StartWindow.Hidden => ProcessWindowStyle.Hidden,
                    StartWindow.Minimized => ProcessWindowStyle.Minimized,
                    _ => ProcessWindowStyle.Normal,
                };
                ProcessHelper.Start(item.Path!, item.Arguments, null, style)?.Dispose();
                if (item.Window != StartWindow.Normal && item.ProcessName != null)
                    _ = EnforceWindowStateAsync(item.ProcessName, item.Window); // don't hold up the rest of the restore
                break;

            case RestoreKind.RunScheduledTask:
                if (item.ProcessName != null && ProcessHelper.IsRunning(item.ProcessName)) break;
                await ProcessHelper.RunScheduledTaskAsync(item.TaskName!, ct);
                break;

            case RestoreKind.RunCommand:
                ProcessHelper.Start(item.Path!, item.Arguments, null, ProcessWindowStyle.Hidden)?.Dispose();
                break;

            case RestoreKind.StartService:
            case RestoreKind.StopService:
                await Task.Run(() =>
                {
                    using var sc = new ServiceController(item.ServiceName!);
                    var want = item.Kind == RestoreKind.StartService
                        ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
                    if (sc.Status == want) return;
                    if (want == ServiceControllerStatus.Running) sc.Start(); else sc.Stop();
                    sc.WaitForStatus(want, TimeSpan.FromSeconds(item.TimeoutSeconds));
                });
                break;
        }
    }

    /// <summary>
    /// Some apps (WinUI 3, Electron) ignore the start-up window style, so watch for the app's window
    /// for a while and minimise/hide it directly. Apps that start in the tray never show one: nothing to do.
    /// </summary>
    private static async Task EnforceWindowStateAsync(string processName, StartWindow state)
    {
        try
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            var handled = new HashSet<IntPtr>();
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500);
                foreach (var w in WindowHelper.Find(null, TitleMatch.Contains, processName))
                {
                    if (!handled.Add(w.Handle)) continue;
                    if (state == StartWindow.Hidden) WindowHelper.Hide(w.Handle); else WindowHelper.Minimise(w.Handle);
                    Log.Debug($"    {(state == StartWindow.Hidden ? "hid" : "minimised")} \"{w.Title}\" ({processName})");
                }
            }
        }
        catch (Exception ex) { Log.Debug($"    window enforcement for {processName}: {ex.Message}"); }
    }

    private void SetState(SessionState s)
    {
        State = s;
        try { StateChanged?.Invoke(s); } catch (Exception ex) { Log.Error("StateChanged handler", ex); }
    }

    private void RaiseNotify(string title, string msg, bool error)
    {
        try { Notify?.Invoke(title, msg, error); } catch { }
    }
}
