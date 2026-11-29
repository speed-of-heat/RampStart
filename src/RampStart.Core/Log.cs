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
