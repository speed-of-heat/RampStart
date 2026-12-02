using RampStart.Core.Config;
using RampStart.Core.Engine;

namespace RampStart.Core.Actions;

public enum PresetOperation { Sync, Apply, Save }

/// <summary>
/// Keeps an options preset and the live Saved Games\...\Config\Options.lua in step, independently of
/// DCS Updater.
///   sync  (default): if the live file came from this preset, whichever is newer wins, so changes made in
///                    game or by editing the preset carry through. If it came from a different preset
///                    (another profile) or its source is unknown, the preset is applied, so settings
///                    never bleed between presets.
///                    Use it in preFlight and postFlight.
///   apply: preset → live, always.
///   save:  live → preset, always.
/// Whatever is overwritten is backed up to %LOCALAPPDATA%\RampStart\backups first.
/// </summary>
[RampType("optionsPreset")]
public sealed class OptionsPresetAction : ActionBase
{
    /// <summary>Preset folder name under Config\Presets, e.g. "Preset05".</summary>
    public string? Preset { get; set; }
    /// <summary>Full path to the preset Options.lua, if it isn't under Config\Presets\&lt;preset&gt;.</summary>
    public string? PresetFile { get; set; }
    public PresetOperation Operation { get; set; } = PresetOperation.Sync;

    protected override string Summary => $"{Operation.ToString().ToLowerInvariant()} options preset {Preset ?? PresetFile}";

    public override Task ExecuteAsync(ActionContext ctx)
    {
        var live = Path.Combine(ctx.SavedGamesPath, "Config", "options.lua");
        var preset = PresetFile != null
            ? ctx.Expand(PresetFile)
            : Path.Combine(ctx.SavedGamesPath, "Config", "Presets", Preset!, "Options.lua");

        var liveExists = File.Exists(live);
        var presetExists = File.Exists(preset);
        if (!liveExists && !presetExists)
            throw new FileNotFoundException($"Neither {live} nor {preset} exists");

        var owner = LiveOwner.Get(live);
        var key = Path.GetFullPath(preset);

        if (liveExists && presetExists && FilesEqual(live, preset))
        {
            Log.Info("    preset and live options already in sync");
            LiveOwner.Set(live, key);
            return Task.CompletedTask;
        }

        string src, dst;
        switch (Operation)
        {
            case PresetOperation.Apply:
                if (!presetExists) throw new FileNotFoundException($"Not found: {preset}");
                (src, dst) = (preset, live);
                break;
            case PresetOperation.Save:
                if (!liveExists) throw new FileNotFoundException($"Not found: {live}");
                (src, dst) = (live, preset);
                break;
            default: // Sync
                if (!presetExists) (src, dst) = (live, preset);
                else if (!liveExists) (src, dst) = (preset, live);
                else if (owner is null)
                {
                    Log.Info("    live options' source preset unknown → applying this preset");
                    (src, dst) = (preset, live);
                }
                else if (!string.Equals(owner, key, StringComparison.OrdinalIgnoreCase))
                {
                    Log.Info($"    live options belong to {owner} → applying this preset");
                    (src, dst) = (preset, live);
                }
                else
                {
                    var liveTime = File.GetLastWriteTimeUtc(live);
                    var presetTime = File.GetLastWriteTimeUtc(preset);
                    (src, dst) = liveTime >= presetTime ? (live, preset) : (preset, live);
                    Log.Info($"    live {liveTime.ToLocalTime():g}, preset {presetTime.ToLocalTime():g} → newer is {(src == live ? "live" : "preset")}");
                }
                break;
        }

        if (File.Exists(dst))
        {
            Directory.CreateDirectory(AppPaths.BackupDirectory);
            var tag = dst == live ? "live" : (Preset ?? "preset");
            var backup = Path.Combine(AppPaths.BackupDirectory, $"Options-{tag}-{DateTime.Now:yyyyMMdd-HHmmss}.lua");
            File.Copy(dst, backup, overwrite: true);
            Log.Debug($"    backed up {dst} → {backup}");
            AppPaths.PruneBackups();
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst, overwrite: true);
        Log.Info($"    {src} → {dst}");
        LiveOwner.Set(live, key);
        return Task.CompletedTask;
    }

    private static bool FilesEqual(string a, string b)
    {
        if (new FileInfo(a).Length != new FileInfo(b).Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Preset) && string.IsNullOrWhiteSpace(PresetFile))
            yield return "needs \"preset\" or \"presetFile\"";
    }
}

/// <summary>
/// Remembers which preset file the live Options.lua was last synced with, per live file.
/// Stored in %LOCALAPPDATA%\RampStart\options-owner.json.
/// </summary>
internal static class LiveOwner
{
    private static string StateFile => Path.Combine(AppPaths.DataDirectory, "options-owner.json");

    private static Dictionary<string, string> Load()
    {
        try
        {
            if (File.Exists(StateFile))
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(StateFile))
                       is { } d ? new Dictionary<string, string>(d, StringComparer.OrdinalIgnoreCase) : new(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { Log.Warn($"    could not read {StateFile}: {ex.Message}"); }
        return new(StringComparer.OrdinalIgnoreCase);
    }

    public static string? Get(string live) =>
        Load().TryGetValue(Path.GetFullPath(live), out var v) ? v : null;

    public static void Set(string live, string preset)
    {
        var d = Load();
        d[Path.GetFullPath(live)] = preset;
        Directory.CreateDirectory(AppPaths.DataDirectory);
        File.WriteAllText(StateFile, System.Text.Json.JsonSerializer.Serialize(d));
    }
}
