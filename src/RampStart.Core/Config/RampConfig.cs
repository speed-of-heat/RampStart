using System.Text.Json.Serialization;
using RampStart.Core.Actions;
using RampStart.Core.Conditions;

namespace RampStart.Core.Config;

public sealed class RampConfig
{
    [JsonPropertyName("$schema")]
    public string? Schema { get; set; }

    public DcsSettings Dcs { get; set; } = new();
    public GeneralSettings General { get; set; } = new();

    /// <summary>Named, reusable action lists. Use an action of type "group" to include one.</summary>
    public Dictionary<string, List<ActionBase>> Groups { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Profiles are tried in order; the first whose "when" is true (or absent) is used for "Fly".</summary>
    public List<Profile> Profiles { get; set; } = new();

    [JsonIgnore] public string? SourcePath { get; set; }
}

public sealed class DcsSettings
{
    public string InstallPath { get; set; } = @"C:\Program Files\Eagle Dynamics\DCS World";
    /// <summary>
    /// Relative to InstallPath unless rooted. If it doesn't exist, the bin\ ↔ bin-mt\ equivalent
    /// is tried, so the config survives ED retiring bin-mt.
    /// </summary>
    public string Executable { get; set; } = @"bin\DCS.exe";
    public string Arguments { get; set; } = "";
    public string SavedGames { get; set; } = @"%USERPROFILE%\Saved Games\DCS";
    public string ProcessName { get; set; } = "DCS";
    /// <summary>How long to wait for the DCS process to appear after launch.</summary>
    public int StartTimeoutSeconds { get; set; } = 120;
    /// <summary>DCS must be gone for this long before the flight counts as over (covers self-restarts).</summary>
    public int ExitGraceSeconds { get; set; } = 10;
}

public sealed class GeneralSettings
{
    /// <summary>Tray balloon notifications for phase changes.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>Folder scanned for extra action/condition types (*.dll). Supports %VARS%.</summary>
    public string PluginsFolder { get; set; } = @"%APPDATA%\RampStart\plugins";
}

public sealed class Profile
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public Condition? When { get; set; }

    /// <summary>Appended to dcs.arguments for this profile (e.g. "--force_enable_VR --force_OpenXR").</summary>
    public string? DcsArguments { get; set; }

    /// <summary>Before DCS is launched: stop things that hurt performance, start companions.</summary>
    public List<ActionBase> PreFlight { get; set; } = new();
    /// <summary>Once the DCS process is detected: things that need DCS up (VoiceAttack), window tidying.</summary>
    public List<ActionBase> InFlight { get; set; } = new();
    /// <summary>After DCS exits, before automatic restore.</summary>
    public List<ActionBase> PostFlight { get; set; } = new();

    /// <summary>Relaunch / restart anything stopped with "restore": true, and close companions marked closeOnExit.</summary>
    public bool AutoRestore { get; set; } = true;
}
