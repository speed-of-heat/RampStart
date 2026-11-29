using System.Text.Json;
using System.Text.Json.Serialization;
using RampStart.Core.Actions;
using RampStart.Core.Conditions;

namespace RampStart.Core.Config;

public sealed class ConfigException(string message, Exception? inner = null) : Exception(message, inner);

public static class ConfigLoader
{
    public static JsonSerializerOptions CreateOptions() => new()
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        // Typos in a hand-edited file should be errors, not silently ignored.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase),
            new PolymorphicConverter<ActionBase>(() => TypeRegistry.Actions, "action"),
            new PolymorphicConverter<Condition>(() => TypeRegistry.Conditions, "condition"),
        },
    };

    public static RampConfig Load(string path)
    {
        if (!File.Exists(path)) throw new ConfigException($"Config file not found: {path}");

        // Plugins must be registered before parsing so their "type" names resolve.
        // Peek the plugins folder from the raw JSON without full deserialisation.
        TypeRegistry.LoadPlugins(Environment.ExpandEnvironmentVariables(PeekPluginsFolder(path)));

        RampConfig? cfg;
        try
        {
            using var stream = File.OpenRead(path);
            cfg = JsonSerializer.Deserialize<RampConfig>(stream, CreateOptions());
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } ln ? $" (line {ln + 1}, path {ex.Path})" : "";
            throw new ConfigException($"Config error{where}: {ex.Message}", ex);
        }
        if (cfg is null) throw new ConfigException("Config file is empty.");
        cfg.SourcePath = path;

        var errors = Validate(cfg).ToList();
        if (errors.Count > 0)
            throw new ConfigException("Config problems:\n  • " + string.Join("\n  • ", errors));
        return cfg;
    }

    private static string PeekPluginsFolder(string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            foreach (var top in doc.RootElement.EnumerateObject())
            {
                if (!top.NameEquals("general")) continue;
                foreach (var p in top.Value.EnumerateObject())
                    if (string.Equals(p.Name, "pluginsFolder", StringComparison.OrdinalIgnoreCase))
                        return p.Value.GetString() ?? "";
            }
        }
        catch { /* the real parse will report the error */ }
        return new GeneralSettings().PluginsFolder;
    }

    public static IEnumerable<string> Validate(RampConfig cfg)
    {
        if (cfg.Profiles.Count == 0) yield return "At least one profile is required.";

        foreach (var dup in cfg.Profiles.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            yield return $"Duplicate profile name \"{dup.Key}\".";

        foreach (var (name, list) in cfg.Groups)
            foreach (var e in ValidateList(cfg, list, $"group \"{name}\"")) yield return e;

        foreach (var p in cfg.Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) yield return "A profile is missing \"name\".";
            if (p.When != null)
                foreach (var e in p.When.Validate()) yield return $"profile \"{p.Name}\" when: {e}";
            foreach (var e in ValidateList(cfg, p.PreFlight, $"profile \"{p.Name}\" preFlight")) yield return e;
            foreach (var e in ValidateList(cfg, p.InFlight, $"profile \"{p.Name}\" inFlight")) yield return e;
            foreach (var e in ValidateList(cfg, p.PostFlight, $"profile \"{p.Name}\" postFlight")) yield return e;
        }
    }

    private static IEnumerable<string> ValidateList(RampConfig cfg, List<ActionBase> list, string where)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var label = $"{where}[{i}] ({a.Type}{(a.Name is null ? "" : $" \"{a.Name}\"")})";
            foreach (var e in a.Validate(cfg)) yield return $"{label}: {e}";
            if (a.When != null)
                foreach (var e in a.When.Validate()) yield return $"{label} when: {e}";
        }
    }
}
