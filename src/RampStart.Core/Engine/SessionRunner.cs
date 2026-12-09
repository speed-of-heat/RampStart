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
    private ActionContext? _ctx;

    public SessionState State { get; private set; } = SessionState.Idle;
    public string? ActiveProfile { get; private set; }
    public bool IsBusy => State != SessionState.Idle;
    /// <summary>Hold mode: DCS closing doesn't end the session; only End session does.</summary>
    public bool Holding { get; private set; }
    /// <summary>Waiting for DCS, so "Start DCS" makes sense.</summary>
    public bool CanStartDcs => State == SessionState.WaitingForDcs && _ctx != null;

    public event Action<SessionState>? StateChanged;
    /// <summary>(title, message, isError)</summary>
    public event Action<string, string, bool>? Notify;
    /// <summary>Step-by-step progress for pre-flight and post-flight/restore (raised on a worker thread).</summary>
    public event Action<ProgressUpdate>? Progress;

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
    /// <param name="hold">
    /// true: when DCS closes, keep everything pre-flight did and wait for DCS to start again
    /// (in-flight steps run again each time); post-flight and restore only run on End session.
    /// For back-to-back runs, e.g. performance testing on a fresh DCS each time.
    /// </param>
    public async Task FlyAsync(RampConfig cfg, string? profileName, bool launchDcs = true, bool hold = false)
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
        _ctx = ctx;
        Holding = hold;
        var dcsName = cfg.Dcs.ProcessName;
        Log.Info($"=== Session start: profile \"{profile.Name}\"{(hold ? " (hold: repeat flights until End session)" : "")} ===");

        var progress = new ProgressTracker(RaiseProgress);
        var preFlightOpen = true; // until DCS is up (or we're waiting for it), the window reports pre-flight
        try
        {
            SetState(SessionState.PreFlight);
            ctx.Phase = FlightPhase.PreFlight;
            var dcsRunning = ProcessHelper.IsRunning(dcsName);
            var audioSteps = ProfileAudioSteps(profile);
            progress.BeginPhase($"Pre-flight · {profile.Name}",
                ActionContext.CountSteps(cfg, profile.PreFlight) + audioSteps.Count + (launchDcs && !dcsRunning ? 1 : 0));
            ctx.Progress = progress;
            await ctx.RunAsync(profile.PreFlight);
            await ctx.RunAsync(audioSteps); // last, so headset software started above has had time to bring its audio up
            ctx.Progress = null;

            if (ProcessHelper.IsRunning(dcsName))
            {
                Log.Info("DCS already running – attaching.");
                progress.Finish("DCS is already running");
            }
            else if (launchDcs)
            {
                SetState(SessionState.LaunchingDcs);
                progress.BeginStep("Starting DCS");
                LaunchDcs(ctx);
                if (!await ProcessHelper.WaitForStartAsync(dcsName, TimeSpan.FromSeconds(cfg.Dcs.StartTimeoutSeconds), ctx.Token))
                    throw new System.TimeoutException($"DCS did not start within {cfg.Dcs.StartTimeoutSeconds}s.");
                progress.EndStep();
                progress.Finish("DCS is starting – have a good flight");
            }
            else
            {
                SetState(SessionState.WaitingForDcs);
                Log.Info("Ready – waiting for DCS to be started.");
                progress.Finish("Ready – start DCS when you're ready");
                RaiseNotify("Ready for DCS", "Pre-flight done. Start DCS when you're ready.", false);
                while (!ProcessHelper.IsRunning(dcsName)) await Task.Delay(1000, ctx.Token);
            }
            preFlightOpen = false;

            for (var flight = 1; ; flight++)
            {
                SetState(SessionState.InFlight);
                ctx.Phase = FlightPhase.InFlight;
                Log.Info(hold ? $"DCS is running (flight {flight})." : "DCS is running.");
                try { await ctx.RunAsync(profile.InFlight); }
                catch (ActionFailedException ex) { Log.Error(ex.Message); } // DCS is up; still wait for it to close.

                await WaitForDcsExitAsync(cfg, ctx.Token);
                Log.Info("DCS has exited.");
                if (!hold) break;

                // Hold: leave pre-flight in place and wait for the next run.
                ctx.Phase = FlightPhase.PreFlight;
                SetState(SessionState.WaitingForDcs);
                Log.Info("Holding – pre-flight left in place. Waiting for DCS to start again (or End session).");
                RaiseNotify("DCS closed – holding", "Pre-flight is still in place. Start DCS again, or End session to put things back.", false);
                while (!ProcessHelper.IsRunning(dcsName)) await Task.Delay(1000, ctx.Token);
            }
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
            ctx.Progress = null;
            if (preFlightOpen && State is SessionState.PreFlight or SessionState.LaunchingDcs)
                progress.Finish("Stopped – putting things back");
            await TeardownAsync(cfg, profile, journal, progress);
            progress.Dispose();
            _ctx = null;
            Holding = false;
            _cts = null;
            cts.Dispose();
            ActiveProfile = null;
            SetState(SessionState.Idle);
            Log.Info("=== Session end ===");
        }
    }

    /// <summary>The profile's playbackDevice / microphoneDevice settings as audio steps.</summary>
    internal static List<ActionBase> ProfileAudioSteps(Profile p)
    {
        var steps = new List<ActionBase>();
        void Add(string? device, AudioFlow flow, string label)
        {
            if (string.IsNullOrWhiteSpace(device)) return;
            steps.Add(new AudioAction
            {
                Type = "audio", Name = $"{label}: {device}", Device = device, Flow = flow,
                Volume = p.AudioVolume, Restore = p.RestoreAudio, WaitSeconds = 30,
            });
        }
        Add(p.PlaybackDevice, AudioFlow.Playback, "Playback");
        Add(p.MicrophoneDevice, AudioFlow.Microphone, "Microphone");
        return steps;
    }

    /// <summary>Stop waiting and go straight to post-flight + restore.</summary>
    public void EndSession() => _cts?.Cancel();

    /// <summary>Launch DCS now, while the session is waiting for it (Prepare &amp; wait, or holding between runs).</summary>
    public void StartDcs()
    {
        var ctx = _ctx;
        if (State != SessionState.WaitingForDcs || ctx is null) return;
        if (ProcessHelper.IsRunning(ctx.Config.Dcs.ProcessName)) { Log.Info("DCS is already running."); return; }
        try { LaunchDcs(ctx); }
        catch (Exception ex)
        {
            Log.Error("Could not start DCS", ex);
            RaiseNotify("Could not start DCS", ex.Message, true);
        }
    }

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

    private async Task TeardownAsync(RampConfig cfg, Profile profile, SessionJournal journal, ProgressTracker progress)
    {
        // Teardown is never cancelled – it's what puts the PC back.
        var ctx = new ActionContext(cfg, profile, journal, CancellationToken.None)
            { Phase = FlightPhase.PostFlight, Progress = progress };
        SetState(SessionState.PostFlight);
        var postSteps = ActionContext.CountSteps(cfg, profile.PostFlight);
        progress.BeginPhase($"Post-flight · {profile.Name}", postSteps);
        try { await ctx.RunAsync(profile.PostFlight); }
        catch (Exception ex) { Log.Error("Post-flight failed", ex); }
        ctx.Progress = null;

        if (profile.AutoRestore)
        {
            SetState(SessionState.Restoring);
            await RestoreAsync(journal, progress); // adds a step per item to the total
            progress.Finish(progress.HasProblems ? "Done, with warnings – see the log" : "All done – everything is back");
        }
        else if (!journal.IsEmpty)
        {
            Log.Info($"autoRestore is off; {journal.Items.Count} item(s) left for \"Restore previous session\".");
            progress.Finish($"{journal.Items.Count} item(s) left for \"Restore previous session\"");
        }
        else progress.Finish(progress.HasProblems ? "Done, with warnings – see the log" : "All done");
    }

    /// <summary>Undo everything in the journal, newest first (so companions close before background apps return).</summary>
    /// <param name="progress">Optional: reports a step per item (and raises its total to match).</param>
    public static async Task RestoreAsync(SessionJournal journal, ProgressTracker? progress = null)
    {
        if (journal.IsEmpty) { if (!journal.InMemory) SessionJournal.Delete(); return; }
        Log.Info($"Restoring {journal.Items.Count} item(s)");
        var items = journal.Items.AsEnumerable().Reverse().ToList();
        progress?.AddToTotal(items.Count);
        foreach (var item in items)
        {
            Log.Info($"  ◂ {item.Label}");
            progress?.BeginStep(ProgressTracker.Capitalise(item.Label));
            try
            {
                await RestoreItemAsync(item);
                progress?.EndStep();
            }
            catch (Exception ex)
            {
                Log.Error($"    {item.Label} failed", ex);
                progress?.EndStep(failed: true, note: ex.Message);
            }
            journal.Remove(item);
        }
        if (!journal.InMemory) SessionJournal.Delete();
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

            case RestoreKind.AudioDefault:
                await Task.Run(() =>
                {
                    foreach (var (roleName, id) in item.AudioDefaults ?? new())
                    {
                        if (!Enum.TryParse<AudioRole>(roleName, out var role)) continue;
                        // The old device may have gone (headset unplugged); Windows then picks one itself.
                        try { AudioDevices.SetDefault(id, role); }
                        catch (Exception ex) { Log.Warn($"    couldn't restore the {roleName.ToLowerInvariant()} default: {ex.Message}"); }
                    }
                });
                break;

            case RestoreKind.AudioVolume:
                if (item.AudioDeviceId != null)
                    await Task.Run(() => AudioDevices.SetVolume(item.AudioDeviceId, item.AudioVolume, item.AudioMute));
                break;

            case RestoreKind.Service:
            {
                var name = item.ServiceName!;
                if (item.ServiceStartType != null)
                    await ServiceTasks.ApplyAsync(name, ServiceTasks.Op.Reset, item.ServiceStartType, CancellationToken.None);
                using var sc = new ServiceController(name);
                var running = sc.Status == ServiceControllerStatus.Running;
                if (item.ServiceWasRunning != running)
                {
                    var want = item.ServiceWasRunning ? ServiceControllerStatus.Running : ServiceControllerStatus.Stopped;
                    await ServiceTasks.ApplyAsync(name, item.ServiceWasRunning ? ServiceTasks.Op.Start : ServiceTasks.Op.Stop, null, CancellationToken.None);
                    await Task.Run(() => sc.WaitForStatus(want, TimeSpan.FromSeconds(item.TimeoutSeconds)));
                }
                break;
            }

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

    private void RaiseProgress(ProgressUpdate u)
    {
        try { Progress?.Invoke(u); } catch (Exception ex) { Log.Debug($"Progress handler: {ex.Message}"); }
    }

    private void RaiseNotify(string title, string msg, bool error)
    {
        try { Notify?.Invoke(title, msg, error); } catch { }
    }
}
