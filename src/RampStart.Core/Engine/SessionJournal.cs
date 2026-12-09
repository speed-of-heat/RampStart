using System.Text.Json;
using System.Text.Json.Serialization;
using RampStart.Core.Actions;

namespace RampStart.Core.Engine;

public enum RestoreKind { Relaunch, RunScheduledTask, StartService, StopService, CloseCompanion, RunCommand, AudioDefault, AudioVolume, Service }

/// <summary>One thing to undo after the flight.</summary>
public sealed class RestoreItem
{
    public RestoreKind Kind { get; set; }
    public string Label { get; set; } = "";
    public string? ProcessName { get; set; }
    public string? Path { get; set; }
    public string? Arguments { get; set; }
    public string? TaskName { get; set; }
    public string? ServiceName { get; set; }
    /// <summary>Service: whether it was running before the flight, and the start type to put back (if it was disabled).</summary>
    public bool ServiceWasRunning { get; set; }
    public string? ServiceStartType { get; set; }
    public CloseMethod CloseMethod { get; set; } = CloseMethod.Graceful;
    public int TimeoutSeconds { get; set; } = 10;
    public bool Force { get; set; }
    /// <summary>How a relaunched app should come back.</summary>
    public StartWindow Window { get; set; } = StartWindow.Minimized;
    /// <summary>AudioDefault: previous default device id per role name.</summary>
    public Dictionary<string, string>? AudioDefaults { get; set; }
    /// <summary>AudioVolume: the device, and the volume (0–1) / mute state to put back.</summary>
    public string? AudioDeviceId { get; set; }
    public float? AudioVolume { get; set; }
    public bool? AudioMute { get; set; }
}

/// <summary>
/// Persisted list of things to undo. Written to disk on every change so a crash, reboot or
/// killed tray app can still put the machine back ("Restore previous session").
/// </summary>
public sealed class SessionJournal
{
    private static readonly object Gate = new();
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public string? Profile { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public List<RestoreItem> Items { get; set; } = new();

    [JsonIgnore] public bool IsEmpty => Items.Count == 0;

    /// <summary>A journal that's never written to disk (testing a single step from the editor).</summary>
    [JsonIgnore] public bool InMemory { get; init; }

    public void Add(RestoreItem item)
    {
        lock (Gate)
        {
            // Don't queue the same undo twice (e.g. a group included in two places).
            if (Items.Any(i => i.Kind == item.Kind
                               && string.Equals(i.ProcessName, item.ProcessName, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(i.ServiceName, item.ServiceName, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(i.TaskName, item.TaskName, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(i.Path, item.Path, StringComparison.OrdinalIgnoreCase)
                               && string.Equals(i.Arguments, item.Arguments, StringComparison.Ordinal)))
                return;
            Items.Add(item);
            Save();
        }
    }

    public void Remove(RestoreItem item)
    {
        lock (Gate)
        {
            Items.Remove(item);
            Save();
        }
    }

    public void Save()
    {
        if (InMemory) return;
        lock (Gate)
        {
            Directory.CreateDirectory(AppPaths.DataDirectory);
            var tmp = AppPaths.JournalFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
            File.Move(tmp, AppPaths.JournalFile, overwrite: true);
        }
    }

    public static SessionJournal? LoadPending()
    {
        try
        {
            if (!File.Exists(AppPaths.JournalFile)) return null;
            var j = JsonSerializer.Deserialize<SessionJournal>(File.ReadAllText(AppPaths.JournalFile), Json);
            return j is { IsEmpty: false } ? j : null;
        }
        catch (Exception ex)
        {
            Log.Error("Could not read session journal", ex);
            return null;
        }
    }

    public static void Delete()
    {
        lock (Gate)
        {
            try { File.Delete(AppPaths.JournalFile); } catch { }
        }
    }
}
