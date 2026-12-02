namespace RampStart.Core;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>Very small file + event logger. Thread-safe.</summary>
public static class Log
{
    private static readonly object Gate = new();
    private static string? _file;

    public static event Action<LogLevel, string>? Written;

    public static string LogDirectory => Path.Combine(AppPaths.DataDirectory, "logs");

    public static string? CurrentFile => _file;

    public static void Initialise()
    {
        Directory.CreateDirectory(LogDirectory);
        _file = Path.Combine(LogDirectory, $"rampstart-{DateTime.Now:yyyyMMdd}.log");
        PruneOldLogs(keep: 14);
    }

    public static void Debug(string msg) => Write(LogLevel.Debug, msg);
    public static void Info(string msg) => Write(LogLevel.Info, msg);
    public static void Warn(string msg) => Write(LogLevel.Warn, msg);
    public static void Error(string msg) => Write(LogLevel.Error, msg);
    public static void Error(string msg, Exception ex) => Write(LogLevel.Error, $"{msg}: {ex.GetType().Name}: {ex.Message}");

    public static void Write(LogLevel level, string msg)
    {
        var line = $"{DateTime.Now:HH:mm:ss.fff} [{level.ToString().ToUpperInvariant(),-5}] {msg}";
        lock (Gate)
        {
            if (_file != null)
            {
                try { File.AppendAllText(_file, line + Environment.NewLine); }
                catch { /* logging must never throw */ }
            }
        }
        try { Written?.Invoke(level, line); } catch { }
    }

    private static void PruneOldLogs(int keep)
    {
        try
        {
            foreach (var f in new DirectoryInfo(LogDirectory).GetFiles("rampstart-*.log")
                         .OrderByDescending(f => f.Name).Skip(keep))
                f.Delete();
        }
        catch { }
    }
}

public static class AppPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RampStart");

    public static string JournalFile => Path.Combine(DataDirectory, "session-journal.json");
    public static string BackupDirectory => Path.Combine(DataDirectory, "backups");

    /// <summary>Backups are kept this long (the same as logs)…</summary>
    public const int BackupRetentionDays = 14;
    /// <summary>…except the newest few of each kind, which are kept however old they are.</summary>
    public const int BackupsAlwaysKept = 3;

    private static readonly System.Text.RegularExpressions.Regex BackupName =
        new(@"^(?<kind>.+)-(?<stamp>\d{8}-\d{6})\.[^.]+$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Delete backups older than <see cref="BackupRetentionDays"/> days, keeping the newest
    /// <see cref="BackupsAlwaysKept"/> of each kind (e.g. "Options-live", "rampstart") so a long break
    /// from flying never leaves you with none. Age comes from the timestamp in the file name, because
    /// File.Copy keeps the original's modified time. Files RampStart didn't name are left alone.
    /// </summary>
    public static void PruneBackups()
    {
        try
        {
            var dir = new DirectoryInfo(BackupDirectory);
            if (!dir.Exists) return;
            var cutoff = DateTime.Now.AddDays(-BackupRetentionDays);
            var named = dir.GetFiles()
                .Select(f => (File: f, Match: BackupName.Match(f.Name)))
                .Where(x => x.Match.Success)
                .Select(x => (x.File, Kind: x.Match.Groups["kind"].Value,
                    Stamp: DateTime.TryParseExact(x.Match.Groups["stamp"].Value, "yyyyMMdd-HHmmss",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeLocal, out var t) ? t : (DateTime?)null))
                .Where(x => x.Stamp != null);

            var deleted = 0;
            foreach (var kind in named.GroupBy(x => x.Kind, StringComparer.OrdinalIgnoreCase))
            {
                foreach (var old in kind.OrderByDescending(x => x.Stamp).Skip(BackupsAlwaysKept).Where(x => x.Stamp < cutoff))
                {
                    try { old.File.Delete(); deleted++; }
                    catch (Exception ex) { Log.Debug($"Couldn't delete old backup {old.File.Name}: {ex.Message}"); }
                }
            }
            if (deleted > 0) Log.Debug($"Deleted {deleted} backup(s) older than {BackupRetentionDays} days");
        }
        catch (Exception ex) { Log.Debug($"Backup clean-up skipped: {ex.Message}"); }
    }

    /// <summary>
    /// Config lookup: next to the exe first (portable), then %APPDATA%\RampStart.
    /// </summary>
    public static string ResolveConfigPath(string? explicitPath = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath)) return Path.GetFullPath(explicitPath);
        var portable = Path.Combine(AppContext.BaseDirectory, "rampstart.jsonc");
        if (File.Exists(portable)) return portable;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RampStart", "rampstart.jsonc");
    }
}
