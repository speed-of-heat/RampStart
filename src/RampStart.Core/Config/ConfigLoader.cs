using System.Text.Json;
using System.Text.Json.Serialization;
using RampStart.Core.Actions;
using RampStart.Core.Conditions;

namespace RampStart.Core.Config;

/// <summary>One config problem: the message, the item it's in (null = the file as a whole) and the key it's about.</summary>
/// <param name="Detail">The message without its location prefix, e.g. needs "path".</param>
public sealed record ConfigProblem(string Message, JPath? Path = null, string? Key = null, string? Detail = null)
{
    public override string ToString() => Message;
}

public sealed class ConfigException(string message, Exception? inner = null, IReadOnlyList<ConfigProblem>? problems = null)
    : Exception(message, inner)
{
    /// <summary>The individual problems, with locations where known (the editor uses these to jump to them).</summary>
    public IReadOnlyList<ConfigProblem> Problems { get; } = problems ?? new[] { new ConfigProblem(message) };
}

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
        var cfg = LoadText(File.ReadAllText(path));
        cfg.SourcePath = path;
        return cfg;
    }

    /// <summary>Parse and validate config text (used by the editor before anything is saved).</summary>
    public static RampConfig LoadText(string text)
    {
        RampConfig? cfg;
        try
        {
            cfg = JsonSerializer.Deserialize<RampConfig>(text, CreateOptions());
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } ln ? $" (line {ln + 1}, path {ex.Path})" : "";
            var message = $"Config error{where}: {ex.Message}";
            var (path, key) = SplitJsonPath(ex.Path);
            throw new ConfigException(message, ex, new[] { new ConfigProblem(message, path, key) });
        }
        if (cfg is null) throw new ConfigException("Config file is empty.");

        var problems = ValidateProblems(cfg).ToList();
        if (problems.Count > 0)
            throw new ConfigException("Config problems:\n  • " + string.Join("\n  • ", problems.Select(p => p.Message)), null, problems);
        return cfg;
    }

    public static IEnumerable<string> Validate(RampConfig cfg) => ValidateProblems(cfg).Select(p => p.Message);

    public static IEnumerable<ConfigProblem> ValidateProblems(RampConfig cfg)
    {
        if (cfg.Profiles.Count == 0) yield return new("At least one profile is required.");

        foreach (var dup in cfg.Profiles.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            yield return new($"Duplicate profile name \"{dup.Key}\".", new JPath("profiles", cfg.Profiles.IndexOf(dup.Last())), "name");

        foreach (var (name, list) in cfg.Groups)
            foreach (var e in ValidateList(cfg, list, $"group \"{name}\"", new JPath("groups", name))) yield return e;

        for (var i = 0; i < cfg.Profiles.Count; i++)
        {
            var p = cfg.Profiles[i];
            var at = new JPath("profiles", i);
            if (string.IsNullOrWhiteSpace(p.Name)) yield return new("A profile is missing \"name\".", at, "name", "needs \"name\"");
            if (p.AudioVolume is < 0 or > 100) yield return new($"profile \"{p.Name}\": audioVolume must be 0–100", at, "audioVolume", "audioVolume must be 0–100");
            if (p.When != null)
                foreach (var e in p.When.Validate()) yield return new($"profile \"{p.Name}\" when: {e}", at, "when", $"when: {e}");
            foreach (var e in ValidateList(cfg, p.PreFlight, $"profile \"{p.Name}\" preFlight", at.Append("preFlight"))) yield return e;
            foreach (var e in ValidateList(cfg, p.InFlight, $"profile \"{p.Name}\" inFlight", at.Append("inFlight"))) yield return e;
            foreach (var e in ValidateList(cfg, p.PostFlight, $"profile \"{p.Name}\" postFlight", at.Append("postFlight"))) yield return e;
        }
    }

    /// <summary>The key a validation message is about: needs "path" → path; "volume must…" → volume.</summary>
    private static string? KeyOf(string message)
    {
        var m = System.Text.RegularExpressions.Regex.Match(message, "^needs \"(\\w+)\"");
        if (m.Success) return m.Groups[1].Value;
        m = System.Text.RegularExpressions.Regex.Match(message, "^(\\w+) must ");
        return m.Success ? m.Groups[1].Value : null;
    }

    /// <summary>"$.profiles[0].recordingDevice" → (profiles[0], "recordingDevice"); "$.profiles[0]" → (profiles[0], null).</summary>
    private static (JPath? Path, string? Key) SplitJsonPath(string? jsonPath)
    {
        if (string.IsNullOrEmpty(jsonPath) || jsonPath[0] != '$') return (null, null);
        var segments = new List<object>();
        var rx = new System.Text.RegularExpressions.Regex(@"\.(?<name>[^.\[]+)|\['(?<qname>(?:[^']|'')*)'\]|\[(?<index>\d+)\]");
        foreach (System.Text.RegularExpressions.Match m in rx.Matches(jsonPath))
        {
            if (m.Groups["index"].Success) segments.Add(int.Parse(m.Groups["index"].Value, System.Globalization.CultureInfo.InvariantCulture));
            else if (m.Groups["qname"].Success) segments.Add(m.Groups["qname"].Value.Replace("''", "'"));
            else segments.Add(m.Groups["name"].Value);
        }
        if (segments.Count == 0) return (null, null);
        return segments[^1] is string key
            ? (new JPath(segments.Take(segments.Count - 1).ToArray()), key)
            : (new JPath(segments.ToArray()), null);
    }

    private static IEnumerable<ConfigProblem> ValidateList(RampConfig cfg, List<ActionBase> list, string where, JPath arrayPath)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            var label = $"{where}[{i}] ({a.Type}{(a.Name is null ? "" : $" \"{a.Name}\"")})";
            var at = arrayPath.Append(i);
            foreach (var e in a.Validate(cfg)) yield return new($"{label}: {e}", at, KeyOf(e), e);
            if (a.When != null)
                foreach (var e in a.When.Validate()) yield return new($"{label} when: {e}", at, "when", $"when: {e}");
        }
    }
}
