using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Principal;
using RampStart.Core;
using RampStart.Core.Config;
using RampStart.Core.Win32;

namespace RampStart.App;

internal sealed record StartupOptions(string? Command, string? Profile, string? ConfigPath, bool Validate)
{
    /// <summary>
    /// RampStart.exe                 start the tray app
    /// RampStart.exe --fly [profile] run a session (launches DCS)
    /// RampStart.exe --wait [profile] pre-flight, then wait for DCS to be started elsewhere
    /// RampStart.exe --hold [profile] like --fly, but DCS closing doesn't end the session (repeat flights)
    /// RampStart.exe --start-dcs      start DCS while a session is waiting for it
    /// RampStart.exe --end           end the current session (post-flight + restore now)
    /// RampStart.exe --restore       restore a previous unfinished session
    /// RampStart.exe --exit          close the tray app (refused while a session is running)
    /// RampStart.exe --validate      check the config and report
    /// RampStart.exe --config path   use a specific config file
    /// </summary>
    public static StartupOptions Parse(string[] args)
    {
        string? cmd = null, profile = null, config = null;
        var validate = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i].ToLowerInvariant();
            string? Next() => i + 1 < args.Length && !args[i + 1].StartsWith("--") ? args[++i] : null;
            switch (a)
            {
                case "--fly": cmd = "fly"; profile = Next(); break;
                case "--wait": cmd = "wait"; profile = Next(); break;
                case "--hold": cmd = "hold"; profile = Next(); break;
                case "--start-dcs": cmd = "startdcs"; break;
                case "--end": cmd = "end"; break;
                case "--restore": cmd = "restore"; break;
                case "--exit": cmd = "exit"; break;
                case "--validate": validate = true; break;
                case "--config": config = Next(); break;
            }
        }
        return new StartupOptions(cmd, profile, config, validate);
    }

    public string ToPipeMessage() => Command is null ? "show" : $"{Command}|{Profile}";
}

internal static class Program
{
    private const string MutexName = @"Local\RampStart.SingleInstance";
    public static string PipeName => $"RampStart-{Environment.UserName}";

    [STAThread]
    private static int Main(string[] args)
    {
        // One-shot admin helper, started by the config editor through a UAC prompt. It only creates or
        // removes RampStart's four fixed tasks for one service, then exits: no tray, no pipe, no session.
        if (args.Length == 2 && args[0] is "--setup-service-tasks" or "--remove-service-tasks")
            return ServiceTaskHelper(args[0] == "--setup-service-tasks", args[1]);
        if (args.Length == 2 && args[0] is "--setup-app-tasks" or "--remove-app-tasks")
            return AppTaskHelper(args[0] == "--setup-app-tasks", args[1]);

        var opts = StartupOptions.Parse(args);
        ApplicationConfiguration.Initialize();

        if (opts.Validate)
        {
            Log.Initialise();
            var path = AppPaths.ResolveConfigPath(opts.ConfigPath);
            try
            {
                var cfg = ConfigLoader.Load(path);
                MessageBox.Show($"{path}\n\nOK – {cfg.Profiles.Count} profile(s): {string.Join(", ", cfg.Profiles.Select(p => p.Name))}",
                    "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"{path}\n\n{ex.Message}", "RampStart config", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }

        using var mutex = new Mutex(true, MutexName, out var isFirst);
        if (!isFirst)
            return SendToRunningInstance(opts.ToPipeMessage()) ? 0 : 1; // just passes a command on; runs nothing itself
        if (opts.Command == "exit") return 0; // nothing running to exit

        Log.Initialise();
        Log.Info($"RampStart {Application.ProductVersion} starting{(Environment.IsPrivilegedProcess ? " (ELEVATED)" : "")}");
        AppPaths.PruneBackups();

        if (Environment.IsPrivilegedProcess && UserWantsNormalRestart(opts))
        {
            // Let go of the single-instance lock first, or the new copy would hand over to us and quit.
            mutex.ReleaseMutex();
            mutex.Dispose();
            RestartAsNormalUser();
            return 0;
        }

        Application.Run(new TrayContext(opts));
        return 0;
    }

    /// <summary>
    /// --setup-app-tasks "C:\…\App.exe" / --remove-app-tasks App.
    /// Exit codes: 0 done, 2 not elevated, 3 bad program or name, 4 failed (see the log).
    /// </summary>
    private static int AppTaskHelper(bool create, string arg)
    {
        Log.Initialise();
        if (!Environment.IsPrivilegedProcess)
        {
            Log.Warn($"App task setup for {arg}: not running as administrator");
            return 2;
        }
        var problem = create ? AppTasks.CheckExe(arg) : AppTasks.IsValidName(arg) ? null : "not a valid name";
        if (problem != null)
        {
            Log.Warn($"App task setup: {arg}: {problem}");
            return 3;
        }
        try
        {
            if (create) AppTasks.Create(arg); else AppTasks.Remove(arg);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error($"App task setup for {arg} failed", ex);
            return 4;
        }
    }

    /// <summary>Exit codes: 0 done, 2 not elevated, 3 not a service on this PC, 4 failed (see the log).</summary>
    private static int ServiceTaskHelper(bool create, string service)
    {
        Log.Initialise();
        if (!Environment.IsPrivilegedProcess)
        {
            Log.Warn($"Service task setup for {service}: not running as administrator");
            return 2;
        }
        if (!ServiceTasks.IsValidName(service) || !ServiceTasks.ServiceExists(service))
        {
            Log.Warn($"Service task setup: \"{service}\" isn't a service on this PC");
            return 3;
        }
        try
        {
            if (create) ServiceTasks.Create(service); else ServiceTasks.Remove(service);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error($"Service task setup for {service} failed", ex);
            return 4;
        }
    }

    /// <summary>
    /// RampStart never needs admin rights, and everything it starts inherits them. When it has been started
    /// as admin, say so plainly and let the user choose. Returns true for "restart as a normal user".
    /// </summary>
    private static bool UserWantsNormalRestart(StartupOptions opts)
    {
        var request = opts.Command is { } c ? $"\n\nIf you restart, repeat your \"{c}\" request once RampStart is back." : "";
        var choice = TrayContext.ShowChoice(
            TaskDialogIcon.ShieldWarningYellowBar, // Windows' own "security warning" style: yellow bar and shield
            "RampStart is running as administrator",
            "Everything it starts will run as administrator too: DCS, VoiceAttack, OpenKneeboard and the rest. " +
            "OpenKneeboard and OpenTabletDriver refuse to run that way, and anything able to change RampStart's " +
            "config or session files could then run programs as administrator.\n\n" +
            "This usually means it was started from an admin PowerShell window, or by a program running as " +
            "administrator (Stream Deck, for example)." + request,
            "Restart as normal user (recommended)", "Continue as administrator");
        Log.Warn(choice == 0
            ? "Running as administrator: restarting as a normal user."
            : "Running as administrator: user chose to continue.");
        return choice == 0;
    }

    /// <summary>Explorer starts programs as the signed-in user without admin rights, whoever asks it to.</summary>
    private static void RestartAsNormalUser()
        => Process.Start(SystemPrograms.Explorer, $"\"{Environment.ProcessPath}\"")?.Dispose();

    /// <summary>
    /// Passes a command to the copy that's already running. Another account could create a pipe with our name
    /// before RampStart does, so: only send to a pipe this account created, and only let the other end
    /// identify us, never act as us.
    /// </summary>
    private static bool SendToRunningInstance(string message)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out,
                PipeOptions.None, TokenImpersonationLevel.Identification);
            client.Connect(3000);
            if (!CreatedByThisAccount(client)) return false;
            using var w = new StreamWriter(client) { AutoFlush = true };
            w.WriteLine(message);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// RampStart's pipe is owned by this account, or by Administrators when RampStart runs as admin (Windows
    /// makes Administrators the owner of what an elevated process creates). Only an admin can create a pipe
    /// owned by another account or by Administrators. .NET's own CurrentUserOnly check on the client also
    /// insists both ends have the same elevation, which would stop an admin window passing a command to a
    /// normal RampStart; this one doesn't.
    /// </summary>
    private static bool CreatedByThisAccount(PipeStream pipe)
    {
        var owner = pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
        using var me = WindowsIdentity.GetCurrent();
        return owner is not null && (owner == me.User || owner == me.Owner);
    }
}
