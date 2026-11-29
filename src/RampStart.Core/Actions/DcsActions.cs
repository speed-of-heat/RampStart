using RampStart.Core.Config;
using RampStart.Core.Engine;

namespace RampStart.Core.Actions;

public enum PresetOperation { Apply, Save }

/// <summary>
/// Replaces DCS Updater's options-preset swapping.
/// apply: copy the preset's Options.lua over Saved Games\...\Config\Options.lua (before launch).
/// save:  copy the live Config\Options.lua back into the preset (after the flight), so in-game
///        changes aren't lost or silently overwritten next time.
/// Every overwrite is backed up to %LOCALAPPDATA%\RampStart\backups first.
/// </summary>
[RampType("optionsPreset")]
public sealed class OptionsPresetAction : ActionBase
{
    /// <summary>Preset folder name under Config\Presets, e.g. "Preset05".</summary>
    public string? Preset { get; set; }
    /// <summary>Full path to the preset Options.lua, if it isn't under Config\Presets\&lt;preset&gt;.</summary>
    public string? PresetFile { get; set; }
    public PresetOperation Operation { get; set; } = PresetOperation.Apply;

    protected override string Summary => $"{Operation.ToString().ToLowerInvariant()} options preset {Preset ?? PresetFile}";

    public override Task ExecuteAsync(ActionContext ctx)
    {
        var live = Path.Combine(ctx.SavedGamesPath, "Config", "options.lua");
        var preset = PresetFile != null
            ? ctx.Expand(PresetFile)
            : Path.Combine(ctx.SavedGamesPath, "Config", "Presets", Preset!, "Options.lua");

        var (src, dst) = Operation == PresetOperation.Apply ? (preset, live) : (live, preset);
        if (!File.Exists(src)) throw new FileNotFoundException($"Not found: {src}");

        if (File.Exists(dst) && FilesEqual(src, dst))
        {
            Log.Info("    already in sync");
            return Task.CompletedTask;
        }

        if (File.Exists(dst))
        {
            Directory.CreateDirectory(AppPaths.BackupDirectory);
            var tag = Operation == PresetOperation.Apply ? "live" : (Preset ?? "preset");
            var backup = Path.Combine(AppPaths.BackupDirectory, $"Options-{tag}-{DateTime.Now:yyyyMMdd-HHmmss}.lua");
            File.Copy(dst, backup, overwrite: true);
            Log.Debug($"    backed up {dst} → {backup}");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Copy(src, dst, overwrite: true);
        Log.Info($"    {src} → {dst}");
        return Task.CompletedTask;
    }

    private static bool FilesEqual(string a, string b)
    {
        var fa = new FileInfo(a);
        var fb = new FileInfo(b);
        if (fa.Length != fb.Length) return false;
        return File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Preset) && string.IsNullOrWhiteSpace(PresetFile))
            yield return "needs \"preset\" or \"presetFile\"";
    }
}
