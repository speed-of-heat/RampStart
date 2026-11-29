using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RampStart.Core;
using RampStart.Core.Config;
using RampStart.Core.Engine;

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

    public TrayContext(StartupOptions opts)
    {
        _menu = new ContextMenuStrip(); // creating a Control installs the WinForms SynchronizationContext
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        _menu.Opening += (_, _) => RebuildMenu();

        foreach (var s in Enum.GetValues<SessionState>()) _icons[s] = MakeIcon(ColourFor(s));

        _tray = new NotifyIcon
        {
            Icon = _icons[SessionState.Idle],
            Text = "RampStart – idle",
            ContextMenuStrip = _menu,
            Visible = true,
        };
        _tray.DoubleClick += (_, _) => StartSession(null, launchDcs: true);

        _runner.StateChanged += s => _ui.Post(_ => OnStateChanged(s), null);
        _runner.Notify += (t, m, err) => _ui.Post(_ => Balloon(t, m, err), null);

        _configPath = AppPaths.ResolveConfigPath(opts.ConfigPath);
        LoadConfig(showSuccess: false);

        _ = Task.Run(() => PipeServerLoop(_shutdown.Token));

        if (Environment.IsPrivilegedProcess)
        {
            Log.Warn("Running as administrator: every app RampStart launches will be elevated too " +
                     "(OpenKneeboard and OpenTabletDriver refuse to run that way). Restart RampStart normally.");
            Balloon("Running as administrator",
                "Apps RampStart starts will be elevated too, which OpenKneeboard and OpenTabletDriver don't support. Exit and start RampStart normally.", true);
        }

        if (SessionJournal.LoadPending() is { } pending)
            Balloon("Unfinished session",
                $"{pending.Items.Count} item(s) from the last session weren't restored. Right-click → Restore previous session.", true);

        if (opts.Command != null) HandleCommand(opts.Command, opts.Profile);
    }

    // ---------- commands ----------

    private void HandleCommand(string command, string? profile)
    {
        switch (command)
        {
            case "fly": StartSession(profile, launchDcs: true); break;
            case "wait": StartSession(profile, launchDcs: false); break;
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

    private void StartSession(string? profile, bool launchDcs)
    {
        if (_runner.IsBusy) { Balloon("Session running", $"Already in a session ({_runner.ActiveProfile}).", false); return; }
        if (_config is null && !LoadConfig(showSuccess: false)) return;
        var cfg = _config!;
        _ = Task.Run(async () =>
        {
            try { await _runner.FlyAsync(cfg, profile, launchDcs); }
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
            await SessionRunner.RestoreAsync(pending);
            _ui.Post(_ => Balloon("Restored", "Previous session restored.", false), null);
        });
    }

    private bool LoadConfig(bool showSuccess)
    {
        try
        {
            if (!File.Exists(_configPath)) CreateConfigFromSample();
            _config = ConfigLoader.Load(_configPath);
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

    // ---------- menu ----------

    private void RebuildMenu()
    {
        _menu.Items.Clear();
        var busy = _runner.IsBusy;

        if (busy)
        {
            _menu.Items.Add(new ToolStripLabel($"{Describe(_runner.State)} – {_runner.ActiveProfile}") { Font = new Font(_menu.Font, FontStyle.Bold) });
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
            foreach (var p in _config.Profiles)
            {
                var name = p.Name;
                withProfile.DropDownItems.Add(name, null, (_, _) => StartSession(name, true)).ToolTipText = p.Description;
                prepOnly.DropDownItems.Add(name, null, (_, _) => StartSession(name, false)).ToolTipText = p.Description;
            }
            _menu.Items.Add(withProfile);
            _menu.Items.Add(prepOnly);
        }
        else
        {
            _menu.Items.Add(new ToolStripLabel("Config has errors") { ForeColor = Color.Firebrick });
        }

        var pending = busy ? null : SessionJournal.LoadPending();
        if (pending != null)
            _menu.Items.Add($"Restore previous session ({pending.Items.Count})", null, (_, _) => RestorePrevious());

        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.Add("Edit config", null, (_, _) => OpenFile(_configPath));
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
        _tray.Icon = _icons[s];
        var text = s == SessionState.Idle ? "RampStart – idle" : $"RampStart – {Describe(s)} ({_runner.ActiveProfile})";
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
        _shutdown.Cancel();
        _tray.Visible = false;
        _tray.Dispose();
        ExitThread();
    }

    // ---------- IPC (lets a Stream Deck button / shortcut run "RampStart.exe --fly") ----------

    private async Task PipeServerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var server = new NamedPipeServerStream(Program.PipeName, PipeDirection.In, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct);
                using var r = new StreamReader(server);
                var line = await r.ReadLineAsync(ct);
                if (string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('|', 2);
                var profile = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
                Log.Info($"Command received: {line}");
                _ui.Post(_ => HandleCommand(parts[0], profile), null);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Log.Error("Pipe server", ex);
                await Task.Delay(1000, CancellationToken.None);
            }
        }
    }

    // ---------- helpers ----------

    private static void OpenFile(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { Process.Start("notepad.exe", $"\"{path}\""); }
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

    private static Color ColourFor(SessionState s) => s switch
    {
        SessionState.Idle => Color.FromArgb(96, 104, 112),
        SessionState.PreFlight or SessionState.LaunchingDcs or SessionState.WaitingForDcs => Color.FromArgb(214, 140, 20),
        SessionState.InFlight => Color.FromArgb(40, 160, 70),
        _ => Color.FromArgb(40, 110, 200),
    };

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    private static Icon MakeIcon(Color colour)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);
            using var b = new SolidBrush(colour);
            g.FillEllipse(b, 1, 1, 30, 30);
            using var f = new Font("Segoe UI", 18, FontStyle.Bold, GraphicsUnit.Pixel);
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("R", f, Brushes.White, new RectangleF(0, 0, 32, 32), sf);
        }
        var h = bmp.GetHicon();
        try { return (Icon)Icon.FromHandle(h).Clone(); }
        finally { DestroyIcon(h); }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _tray.Dispose();
            _menu.Dispose();
            foreach (var i in _icons.Values) i.Dispose();
            _shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
