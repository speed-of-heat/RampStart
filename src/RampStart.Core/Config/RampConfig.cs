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

/// <summary>Light or dark windows, or follow the Windows setting.</summary>
public enum ThemeMode { System, Light, Dark }

public sealed class GeneralSettings
{
    /// <summary>Tray balloon notifications for phase changes.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>Show a small always-on-top window listing pre-flight and post-flight steps as they run.</summary>
    public bool ProgressWindow { get; set; } = true;
    /// <summary>RampStart's windows: follow Windows' app mode, or always light or dark.</summary>
    public ThemeMode Theme { get; set; } = ThemeMode.System;
}

public sealed class Profile
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public Condition? When { get; set; }

    /// <summary>Appended to dcs.arguments for this profile (e.g. "--force_enable_VR --force_OpenXR").</summary>
    public string? DcsArguments { get; set; }

    /// <summary>Default playback device for this profile, set at the end of pre-flight (see AudioDevices.Find for names).</summary>
    public string? PlaybackDevice { get; set; }
    /// <summary>Default microphone for this profile.</summary>
    public string? MicrophoneDevice { get; set; }
    /// <summary>Volume 0–100 for those devices; unset keeps the current volume.</summary>
    public int? AudioVolume { get; set; }
    /// <summary>Put the previous default devices and volume back after the flight.</summary>
    public bool RestoreAudio { get; set; } = true;

    /// <summary>Before DCS is launched: stop things that hurt performance, start companions.</summary>
    public List<ActionBase> PreFlight { get; set; } = new();
    /// <summary>Once the DCS process is detected: things that need DCS up (VoiceAttack), window tidying.</summary>
    public List<ActionBase> InFlight { get; set; } = new();
    /// <summary>After DCS exits, before automatic restore.</summary>
    public List<ActionBase> PostFlight { get; set; } = new();

    /// <summary>Relaunch / restart anything stopped with "restore": true, and close companions marked closeOnExit.</summary>
    public bool AutoRestore { get; set; } = true;
}
