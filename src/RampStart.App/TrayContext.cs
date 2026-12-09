using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using RampStart.Core;
using RampStart.Core.Config;
using RampStart.Core.Dcs;
using RampStart.Core.Engine;
using RampStart.Core.Win32;

namespace RampStart.App;

internal sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private readonly NotifyIcon _tray;
    private readonly ContextMenuStrip _menu;
    private readonly SynchronizationContext _ui;
    private readonly SessionRunner _runner = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly Dictionary<SessionState, Icon> _icons = new();
    private readonly string _configPath;
    private RampConfig? _config;
    private ScanForm? _scanForm;
    private ConfigForm? _configForm;
    private ProgressForm? _progress;
    private FileSystemWatcher? _configWatcher;
    private System.Windows.Forms.Timer? _reloadDebounce;
    private bool _reloadPending;

    public TrayContext(StartupOptions opts)
    {
        _menu = new ContextMenuStrip(); // creating a Control installs the WinForms SynchronizationContext
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        Theme.Initialize(); // menus and windows follow the theme set in the config (or Windows)
        _menu.Opening += (_, _) => RebuildMenu();

        foreach (var s in Enum.GetValues<SessionState>())
        {
            var icon = LoadStateIcon(s);
            if (Environment.IsPrivilegedProcess)
            {
                // Running as admin (the user chose "Continue as administrator"): badge every state's icon.
                _icons[s] = WithAdminBadge(icon);
                icon.Dispose();
            }
            else _icons[s] = icon;
        }

        _tray = new NotifyIcon
        {
            Icon = _icons[SessionState.Idle],
            Text = AdminTag + "RampStart – idle",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => StartSession(null, launchDcs: true);

        _runner.StateChanged += s => _ui.Post(_ => OnStateChanged(s), null);
        UserPrompt.NotifyHandler = (t, m) => _ui.Post(_ => Balloon(t, m, true), null);
        UserPrompt.AskHandler = (heading, text, buttons) =>
        {
            var tcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui.Post(_ =>
            {
                try { tcs.TrySetResult(ShowChoice(heading, text, buttons)); }
                catch (Exception ex) { Log.Error("Prompt failed", ex); tcs.TrySetResult(-1); }
            }, null);
            return tcs.Task;
        };
        _runner.Notify += (t, m, err) => _ui.Post(_ => Balloon(t, m, err), null);
        _runner.Progress += u => _ui.Post(_ => ShowProgress(u), null);

        _configPath = AppPaths.ResolveConfigPath(opts.ConfigPath);
        LoadConfig(showSuccess: false);
        WatchConfig();

        _ = Task.Run(() => PipeServerLoop(_shutdown.Token));

        // Running as admin was the user's explicit choice in the startup dialog (Program.UserWantsNormalRestart);
        // keep it visible in the tooltip and at the top of the menu for as long as this copy runs.

        if (SessionJournal.LoadPending() is { } pending)
            Balloon("Unfinished session",
                $"{pending.Items.Count} item(s) from the last session weren't restored. Right-click → Restore previous session.", true);
        else if (ServiceTasks.DisabledMarker.Names().Count > 0)
            // No session to restore, yet a service RampStart disabled is still marked: a restore failed. Put it back.
            _ = Task.Run(() => ServiceTasks.HealLeftDisabledAsync(_shutdown.Token));

        if (opts.Command != null) HandleCommand(opts.Command, opts.Profile);
    }

    // ---------- commands ----------

    private void HandleCommand(string command, string? profile)
    {
        switch (command)
        {
            case "fly": StartSession(profile, launchDcs: true); break;
            case "wait": StartSession(profile, launchDcs: false); break;
            case "hold": StartSession(profile, launchDcs: true, hold: true); break;
            case "startdcs": _runner.StartDcs(); break;
            case "end": _runner.EndSession(); break;
            case "restore": RestorePrevious(); break;
            case "exit":
                if (_runner.IsBusy)
                {
                    Log.Warn("--exit refused: a session is running");
                    Balloon("Exit refused", "A session is running. End it first.", true);
                }
                else ExitApp();
                break;
        }
    }

    private void StartSession(string? profile, bool launchDcs, bool hold = false)
    {
        if (_runner.IsBusy) { Balloon("Session running", $"Already in a session ({_runner.ActiveProfile}).", false); return; }
        if (_config is null && !LoadConfig(showSuccess: false)) return;
        var cfg = _config!;
        _ = Task.Run(async () =>
        {
            try { await _runner.FlyAsync(cfg, profile, launchDcs, hold); }
            catch (Exception ex)
            {
                Log.Error("Could not start session", ex);
                _ui.Post(_ => Balloon("Could not start", ex.Message, true), null);
            }
        });
    }

    private void RestorePrevious()
    {
        if (_runner.IsBusy) return;
        var pending = SessionJournal.LoadPending();
        if (pending is null) { Balloon("Nothing to restore", "No unfinished session found.", false); return; }
        _ = Task.Run(async () =>
        {
            using var progress = new ProgressTracker(u => _ui.Post(_ => ShowProgress(u), null));
            progress.BeginPhase("Restoring previous session", 0);
            try { await SessionRunner.RestoreAsync(pending, progress); }
            catch (Exception ex) { Log.Error("Restore failed", ex); }
            progress.Finish(progress.HasProblems ? "Done, with warnings – see the log" : "Previous session restored");
            _ui.Post(_ => Balloon("Restored", "Previous session restored.", false), null);
        });
    }

    /// <summary>Progress window (UI thread). Off when general.progressWindow is false.</summary>
    private void ShowProgress(ProgressUpdate u)
    {
        if (_config?.General.ProgressWindow == false)
        {
            _progress?.Hide();
            return;
        }
        try
        {
            if (_progress is null || _progress.IsDisposed) _progress = new ProgressForm();
            _progress.Apply(u);
        }
        catch (Exception ex) { Log.Debug($"Progress window: {ex.Message}"); }
    }

    /// <summary>
    /// Reload automatically when the config file changes (editor save, Scan, or edits from elsewhere).
    /// Deferred until the current session ends; errors go to a balloon rather than a blocking dialog.
    /// </summary>
    private void WatchConfig()
    {
        var dir = Path.GetDirectoryName(_configPath);
        if (dir is null || !Directory.Exists(dir)) return;
        _reloadDebounce = new System.Windows.Forms.Timer { Interval = 750 };
        _reloadDebounce.Tick += (_, _) =>
        {
            _reloadDebounce.Stop();
            if (_runner.IsBusy) { _reloadPending = true; Log.Info("Config changed; will reload after this session."); return; }
            AutoReload();
        };
        _configWatcher = new FileSystemWatcher(dir, Path.GetFileName(_configPath))
        {
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        FileSystemEventHandler changed = (_, _) => _ui.Post(_ => { _reloadDebounce.Stop(); _reloadDebounce.Start(); }, null);
        _configWatcher.Changed += changed;
        _configWatcher.Created += changed;
        _configWatcher.Renamed += (_, _) => _ui.Post(_ => { _reloadDebounce.Stop(); _reloadDebounce.Start(); }, null);
    }

    private void AutoReload()
    {
        _reloadPending = false;
        try
        {
            _config = ConfigLoader.Load(_configPath);
            Theme.SetMode(_config.General.Theme);
            Log.Info($"Config changed on disk; reloaded ({_config.Profiles.Count} profiles)");
            Balloon("Config reloaded", "Picked up changes to rampstart.jsonc.", false);
        }
        catch (Exception ex)
        {
            // Keep the last good config so a half-saved or broken edit doesn't stop you flying.
            Log.Error("Config changed on disk but didn't load; keeping the previous version", ex);
            Balloon("Config not reloaded", ex.Message.Length > 200 ? ex.Message[..200] + "…" : ex.Message, true);
        }
    }

    private bool LoadConfig(bool showSuccess)
    {
        try
        {
            if (!File.Exists(_configPath)) CreateConfigFromSample();
            _config = ConfigLoader.Load(_configPath);
            Theme.SetMode(_config.General.Theme);
            Log.Info($"Loaded config {_configPath} ({_config.Profiles.Count} profiles)");
            if (showSuccess) Balloon("Config reloaded", string.Join(", ", _config.Profiles.Select(p => p.Name)), false);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error("Config load failed", ex);
            _config = null;
            MessageBox.Show($"{_configPath}\n\n{ex.Message}", "RampStart – config error",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
    }

    private void CreateConfigFromSample()
    {
        var sample = Path.Combine(AppContext.BaseDirectory, "rampstart.sample.jsonc");
        Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
        if (File.Exists(sample)) File.Copy(sample, _configPath);
        else throw new ConfigException("No config found and the sample config is missing.");
        Balloon("Config created", $"Edit {_configPath} for your setup, then Reload config.", false);
    }

    private void ShowConfigEditor()
    {
        if (_configForm is { IsDisposed: false })
        {
            if (_configForm.WindowState == FormWindowState.Minimized) _configForm.WindowState = FormWindowState.Normal;
            _configForm.Activate();
            return;
        }
        try
        {
            _configForm = new ConfigForm(_configPath, () => LoadConfig(showSuccess: false), OpenFile, () => _runner.IsBusy);
        }
        catch (Exception ex)
        {
            // The file doesn't parse (or is missing): the structured editor needs valid JSONC to start from.
            if (MessageBox.Show($"The config editor can't open {_configPath}:\n\n{ex.Message}\n\nOpen it as text instead?",
                    "RampStart config", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes)
                OpenFile(_configPath);
            return;
        }
        _configForm.FormClosed += (_, _) =>
        {
            _configForm = null;
            // The editor previews a theme as you pick it; closing without saving puts the saved one back.
            Theme.SetMode(_config?.General.Theme ?? ThemeMode.System);
        };
        _configForm.Show();
        _configForm.Activate();
    }

    private void ShowScan()
    {
        if (_scanForm is { IsDisposed: false })
        {
            _scanForm.Activate();
            return;
        }
        _scanForm = new ScanForm(() => _config, _configPath, () => LoadConfig(showSuccess: false));
        _scanForm.FormClosed += (_, _) => _scanForm = null;
        _scanForm.Show();
        _scanForm.Activate();
    }

    private void CheckForDcsUpdate()
    {
        var install = Environment.ExpandEnvironmentVariables(_config!.Dcs.InstallPath);
        _ = Task.Run(async () =>
        {
            DcsVersionInfo info;
            try { info = await DcsVersionChecker.CheckAsync(install, DcsVersionChecker.DefaultUrl, CancellationToken.None); }
            catch (Exception ex)
            {
                Log.Error("DCS update check failed", ex);
                _ui.Post(_ => Balloon("Update check failed", ex.Message, true), null);
                return;
            }
            Log.Info($"DCS update check: installed {info.InstalledVersion} ({info.Branch}), latest {info.LatestVersion}{(info.Note is null ? "" : " – " + info.Note)}");
            _ui.Post(_ =>
            {
                if (info.Note != null) { ShowChoice("Couldn't check for a DCS update", info.Note, "OK"); return; }
                if (!info.UpdateAvailable)
                {
                    ShowChoice("DCS is up to date", $"Installed: {info.InstalledVersion}\nLatest stable: {info.LatestVersion}", "OK");
                    return;
                }
                var choice = ShowChoice("DCS update available",
                    $"DCS {info.LatestVersion} is available. You have {info.InstalledVersion}.\n\n" +
                    "Remove your mods before updating. The DCS updater will still ask you to confirm.",
                    "Later", "Update DCS now");
                if (choice == 1)
                {
                    try { DcsVersionChecker.LaunchUpdater(install); }
                    catch (Exception ex) { Log.Error("Couldn't start the DCS updater", ex); Balloon("Couldn't start the updater", ex.Message, true); }
                }
            }, null);
        });
    }

    /// <summary>Modal choice on top of everything (the tray app has no window of its own). Returns the button index.</summary>
    internal static int ShowChoice(string heading, string text, params string[] buttons) =>
        ShowChoice(TaskDialogIcon.Information, heading, text, buttons);

    internal static int ShowChoice(TaskDialogIcon icon, string heading, string text, params string[] buttons)
    {
        using var owner = new Form
        {
            TopMost = true, ShowInTaskbar = false, FormBorderStyle = FormBorderStyle.None,
            StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(1, 1),
        };
        owner.Show();
        owner.Activate();
        var btns = buttons.Select(b => new TaskDialogButton(b)).ToList();
        var page = new TaskDialogPage
        {
            Caption = "RampStart",
            Heading = heading,
            Text = text,
            Icon = icon,
            AllowCancel = false,
            DefaultButton = btns[0],
        };
        foreach (var b in btns) page.Buttons.Add(b);
        var result = TaskDialog.ShowDialog(owner, page, TaskDialogStartupLocation.CenterScreen);
        return btns.IndexOf(result);
    }

    // ---------- menu ----------

    /// <summary>Prefix for the tray tooltip while running as administrator.</summary>
    private static readonly string AdminTag = Environment.IsPrivilegedProcess ? "[ADMIN] " : "";

    private void RebuildMenu()
    {
        _menu.Items.Clear();
        var busy = _runner.IsBusy;

        if (Environment.IsPrivilegedProcess)
        {
            _menu.Items.Add(new ToolStripLabel("⚠ Running as administrator")
            {
                ForeColor = Theme.Danger,
                Font = new Font(_menu.Font, FontStyle.Bold),
                ToolTipText = "Everything RampStart starts runs as administrator. Exit and start RampStart normally.",
            });
            _menu.Items.Add(new ToolStripSeparator());
        }

        if (busy)
        {
            var holdTag = _runner.Holding ? "holding · " : "";
            _menu.Items.Add(new ToolStripLabel($"{holdTag}{Describe(_runner.State)} – {_runner.ActiveProfile}") { Font = new Font(_menu.Font, FontStyle.Bold) });
            if (_runner.CanStartDcs)
                _menu.Items.Add(new ToolStripMenuItem("Start DCS", null, (_, _) => _runner.StartDcs()) { Font = new Font(_menu.Font, FontStyle.Bold) });
            _menu.Items.Add("End session now (post-flight && restore)", null, (_, _) => _runner.EndSession());
        }
        else if (_config != null)
        {
            string auto;
            try { auto = SessionRunner.SelectProfile(_config, null, quiet: true).Name; }
            catch { auto = "no match"; }

            var fly = new ToolStripMenuItem($"Fly  ({auto})", null, (_, _) => StartSession(null, true))
            { Font = new Font(_menu.Font, FontStyle.Bold) };
            _menu.Items.Add(fly);

            var withProfile = new ToolStripMenuItem("Fly with profile");
            var prepOnly = new ToolStripMenuItem("Prepare && wait for DCS");
            var hold = new ToolStripMenuItem("Fly && hold (repeat flights)")
            {
                ToolTipText = "Like Fly, but closing DCS doesn't end the session: pre-flight stays in place and you can\n" +
                              "start DCS again from this menu. Post-flight and restore run when you End session.",
            };
            foreach (var p in _config.Profiles)
            {
                var name = p.Name;
                withProfile.DropDownItems.Add(name, null, (_, _) => StartSession(name, true)).ToolTipText = p.Description;
                prepOnly.DropDownItems.Add(name, null, (_, _) => StartSession(name, false)).ToolTipText = p.Description;
                hold.DropDownItems.Add(name, null, (_, _) => StartSession(name, true, hold: true)).ToolTipText = p.Description;
            }
            _menu.Items.Add(withProfile);
            _menu.Items.Add(prepOnly);
            _menu.Items.Add(hold);
        }
        else
        {
            _menu.Items.Add(new ToolStripLabel("Config has errors") { ForeColor = Theme.Danger });
        }

        var pending = busy ? null : SessionJournal.LoadPending();
        if (pending != null)
            _menu.Items.Add($"Restore previous session ({pending.Items.Count})", null, (_, _) => RestorePrevious());

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Scan running apps…", null, (_, _) => ShowScan()).Enabled = !busy;
        _menu.Items.Add("Check for DCS update", null, (_, _) => CheckForDcsUpdate()).Enabled = !busy && _config != null;
        _menu.Items.Add("Edit config…", null, (_, _) => ShowConfigEditor());
        _menu.Items.Add("Edit config as text", null, (_, _) => OpenFile(_configPath));
        _menu.Items.Add("Reload config", null, (_, _) => LoadConfig(showSuccess: true)).Enabled = !busy;
        _menu.Items.Add("Open log", null, (_, _) => { if (Log.CurrentFile != null) OpenFile(Log.CurrentFile); });
        var autostart = new ToolStripMenuItem("Start with Windows") { Checked = IsAutostart() };
        autostart.Click += (_, _) => SetAutostart(!autostart.Checked);
        _menu.Items.Add(autostart);
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Exit", null, (_, _) => ExitApp());
    }

    private void OnStateChanged(SessionState s)
    {
        if (s == SessionState.Idle && _reloadPending) AutoReload();
        _tray.Icon = _icons[s];
        var text = AdminTag + (s == SessionState.Idle ? "RampStart – idle" : $"RampStart – {Describe(s)} ({_runner.ActiveProfile})");
        _tray.Text = text.Length > 63 ? text[..63] : text;

        if (_config?.General.Notifications == true && s is SessionState.InFlight or SessionState.Idle)
        {
            // Only two balloons per flight: DCS is up, and the PC is back to normal.
            if (s == SessionState.InFlight) Balloon("DCS running", "In-flight actions done. Have a good flight.", false);
            else Balloon("Session complete", "Post-flight and restore finished.", false);
        }
    }

    private static string Describe(SessionState s) => s switch
    {
        SessionState.PreFlight => "pre-flight",
        SessionState.LaunchingDcs => "launching DCS",
        SessionState.WaitingForDcs => "waiting for DCS",
        SessionState.InFlight => "in flight",
        SessionState.PostFlight => "post-flight",
        SessionState.Restoring => "restoring",
        _ => "idle",
    };

    private void Balloon(string title, string text, bool warning)
    {
        if (_config?.General.Notifications == false && !warning) return;
        _tray.ShowBalloonTip(5000, title, text, warning ? ToolTipIcon.Warning : ToolTipIcon.Info);
    }

    private void ExitApp()
    {
        if (_runner.IsBusy &&
            MessageBox.Show("A session is running. Exit anyway? Anything stopped won't be restored until you run RampStart again.",
                "RampStart", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes)
            return;
        if (_configForm is { IsDisposed: false })
        {
            _configForm.Close(); // asks about unsaved changes; Cancel keeps RampStart running
            if (_configForm is { IsDisposed: false }) return;
        }
        _shutdown.Cancel();
        _progress?.Dispose();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    // ---------- IPC (lets a Stream Deck button / shortcut run "RampStart.exe --fly") ----------

    private const int MaxCommandBytes = 512; // "fly|<profile name>" is a few dozen
    private static readonly TimeSpan CommandReadTimeout = TimeSpan.FromSeconds(5);
    private static readonly HashSet<string> PipeCommands =
        new(StringComparer.Ordinal) { "show", "fly", "wait", "hold", "startdcs", "end", "restore", "exit" };
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private async Task PipeServerLoop(CancellationToken ct)
    {
        var failures = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                // CurrentUserOnly: only this Windows account can connect. FirstPipeInstance: never join a pipe
                // something else created under our name first, whose permissions would then apply, not ours.
                // (.NET already adds it when max instances is 1; it's explicit so it survives a change to that.)
                await using var server = new NamedPipeServerStream(Program.PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly | PipeOptions.FirstPipeInstance);
                failures = 0;
                await server.WaitForConnectionAsync(ct);
                var message = await ReadCommandAsync(server, ct);
                if (message is null) continue;
                var (command, profile) = message.Value;
                Log.Info(profile is null
                    ? $"Command received: {command}"
                    : $"Command received: {command} (profile \"{profile}\")");
                _ui.Post(_ => HandleCommand(command, profile), null);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                // For example another program already holds the pipe name. Back off 1, 2, 4 … 30 s rather than spin.
                Log.Error("Pipe server", ex);
                var delay = TimeSpan.FromSeconds(Math.Min(30, 1 << Math.Min(failures++, 5)));
                try { await Task.Delay(delay, ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>
    /// Reads one "command|profile" message. Anything too long, too slow, not text, containing control
    /// characters or not a known command is dropped and logged without its content.
    /// </summary>
    private static async Task<(string Command, string? Profile)?> ReadCommandAsync(PipeStream pipe, CancellationToken ct)
    {
        var buffer = new byte[MaxCommandBytes];
        var scratch = new byte[256];
        var length = 0;
        var tooLong = false;
        using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeout.CancelAfter(CommandReadTimeout);
            try
            {
                // Read until the sender closes its end (ours sends one line and closes), so the pipe is free
                // again before the next listener starts. Anything past the cap is read and thrown away, so an
                // oversized sender sees a normal close rather than a broken pipe.
                int read;
                while ((read = await pipe.ReadAsync(length < buffer.Length ? buffer.AsMemory(length) : scratch.AsMemory(), timeout.Token)) > 0)
                {
                    if (length < buffer.Length) length += read;
                    else tooLong = true;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Log.Warn($"Ignored a command: the sender took longer than {CommandReadTimeout.TotalSeconds:0} s");
                return null;
            }
        }
        if (tooLong)
        {
            Log.Warn($"Ignored a command longer than {MaxCommandBytes} bytes");
            return null;
        }

        string text;
        try { text = StrictUtf8.GetString(buffer, 0, length).TrimStart('\uFEFF').TrimEnd('\r', '\n'); }
        catch (DecoderFallbackException)
        {
            Log.Warn("Ignored a command that isn't valid text");
            return null;
        }
        if (text.Length == 0) return null;
        if (text.Any(char.IsControl)) // nothing legitimate needs them, and they could forge lines in the log
        {
            Log.Warn("Ignored a command containing control characters");
            return null;
        }
        var parts = text.Split('|', 2);
        if (!PipeCommands.Contains(parts[0]))
        {
            Log.Warn("Ignored an unknown command");
            return null;
        }
        return (parts[0], parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null);
    }

    // ---------- helpers ----------

    private static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Process.Start(SystemPrograms.Notepad, $"\"{path}\""); }
    }

    private static bool IsAutostart()
    {
        using var k = Registry.CurrentUser.OpenSubKey(RunKey);
        return k?.GetValue("RampStart") is string;
    }

    private static void SetAutostart(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) k.SetValue("RampStart", $"\"{Environment.ProcessPath}\"");
        else k.DeleteValue("RampStart", throwOnMissingValue: false);
    }

    /// <summary>Huffer icon tinted by state: grey idle, amber pre-flight, green in flight, blue restoring.</summary>
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    /// <summary>
    /// The state icon with a yellow warning triangle in the bottom-right corner. The dark outline keeps it
    /// distinct on every tile colour (including amber) and on light or dark taskbars.
    /// </summary>
    private static Icon WithAdminBadge(Icon baseIcon)
    {
        var size = SystemInformation.SmallIconSize;
        using var bmp = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.DrawIcon(baseIcon, new Rectangle(0, 0, size.Width, size.Height));

            float w = size.Width * 0.62f, h = w * 0.9f;
            float x = size.Width - w, y = size.Height - h;
            var triangle = new[] { new PointF(x + w / 2, y), new PointF(x + w, y + h), new PointF(x, y + h) };
            using (var fill = new SolidBrush(Color.FromArgb(255, 200, 61)))
                g.FillPolygon(fill, triangle);
            using (var outline = new Pen(Color.FromArgb(40, 30, 0), Math.Max(1f, size.Width / 16f)) { LineJoin = LineJoin.Round })
                g.DrawPolygon(outline, triangle);

            // "!" – a bar and a dot
            var cx = x + w / 2;
            var bar = Math.Max(1.5f, w * 0.14f);
            g.FillRectangle(Brushes.Black, cx - bar / 2, y + h * 0.32f, bar, h * 0.36f);
            g.FillEllipse(Brushes.Black, cx - bar / 2, y + h * 0.74f, bar, bar);
        }
        var handle = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    private static Icon LoadStateIcon(SessionState s)
    {
        var name = s switch
        {
            SessionState.Idle => "idle",
            SessionState.PreFlight or SessionState.LaunchingDcs or SessionState.WaitingForDcs => "preflight",
            SessionState.InFlight => "inflight",
            _ => "restore",
        };
        using var stream = typeof(TrayContext).Assembly.GetManifestResourceStream($"RampStart.Icons.huffer-{name}.ico")
                           ?? throw new InvalidOperationException($"Missing icon resource huffer-{name}.ico");
        return new Icon(stream, SystemInformation.SmallIconSize);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _configWatcher?.Dispose();
            _reloadDebounce?.Dispose();
            _tray.Dispose();
            _menu.Dispose();
            foreach (var i in _icons.Values) i.Dispose();
            _shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
