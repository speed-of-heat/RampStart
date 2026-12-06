using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RampStart.Core.Config;

/// <summary>
/// Small, targeted edits to the config *text*, so comments, ordering and layout are kept.
/// Every edit is validated by loading the result before the file is replaced, and the
/// original is backed up to %LOCALAPPDATA%\RampStart\backups first.
/// </summary>
public static class ConfigEditor
{
    public sealed record StopEntry(string Process, string? Name);

    // A one-line stop rule, as AddStopEntries writes them: { "type": "stop", ..., "process": "X", ... },
    private static readonly Regex OneLineStop = new(
        @"^[ \t]*\{[^{}\r\n]*""type""\s*:\s*""stop""[^{}\r\n]*\}[ \t]*,?[ \t]*(//[^\r\n]*)?\r?$",
        RegexOptions.Multiline | RegexOptions.IgnoreCase);
    private static readonly Regex ProcessValue = new(@"""process""\s*:\s*""(?<p>[^""]+)""", RegexOptions.IgnoreCase);

    /// <summary>Process names that have a removable one-line stop rule in the group.</summary>
    public static HashSet<string> RemovableStopProcesses(string configPath, string group)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var text = File.ReadAllText(configPath);
        if (FindArray(text, group) is not { } span) return set;
        var (start, end) = span;
        foreach (Match line in OneLineStop.Matches(text[start..end]))
            if (ProcessValue.Match(line.Value) is { Success: true } pm)
                set.Add(Win32.ProcessHelper.NormaliseName(pm.Groups["p"].Value));
        return set;
    }

    /// <summary>Remove one-line stop rules for these processes from the group. Returns how many lines went.</summary>
    public static int RemoveStopEntries(string configPath, string group, IReadOnlyCollection<string> processes)
    {
        var wanted = new HashSet<string>(processes.Select(Win32.ProcessHelper.NormaliseName), StringComparer.OrdinalIgnoreCase);
        var text = File.ReadAllText(configPath);
        if (FindArray(text, group) is not { } span)
            throw new ConfigException($"There's no \"{group}\" group in {configPath}.");
        var (start, end) = span;

        var body = text[start..end];
        var removed = 0;
        var newBody = OneLineStop.Replace(body, m =>
        {
            var pm = ProcessValue.Match(m.Value);
            if (!pm.Success || !wanted.Contains(Win32.ProcessHelper.NormaliseName(pm.Groups["p"].Value))) return m.Value;
            removed++;
            return "\u0000"; // marker: drop this whole line below
        });
        if (removed == 0) return 0;

        // Drop the marked lines, then any "added from Scan" comment left with nothing under it.
        var lines = newBody.Split('\n').Where(l => l.Trim() != "\u0000").ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            if (!lines[i].TrimStart().StartsWith("// added from Scan", StringComparison.Ordinal)) continue;
            var next = lines.Skip(i + 1).FirstOrDefault(l => l.Trim().Length > 0)?.Trim() ?? "";
            if (!OneLineStop.IsMatch(next)) lines.RemoveAt(i);
        }
        var newText = text[..start] + string.Join('\n', lines) + text[end..];
        ValidateAndWrite(configPath, newText);
        Log.Info($"Removed {removed} stop rule(s) from \"{group}\" ({string.Join(", ", wanted)})");
        return removed;
    }

    /// <summary>Span of the text between a group's '[' and its matching ']' (strings and comments skipped).</summary>
    private static (int Start, int End)? FindArray(string text, string group)
    {
        var m = Regex.Match(text, "\"" + Regex.Escape(group) + "\"\\s*:\\s*\\[");
        if (!m.Success) return null;
        var start = m.Index + m.Length;
        var depth = 1;
        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '"')
            {
                for (i++; i < text.Length && text[i] != '"'; i++) if (text[i] == '\\') i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n') i++;
            }
            else if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var close = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                i = close < 0 ? text.Length : close + 1;
            }
            else if (c == '[') depth++;
            else if (c == ']' && --depth == 0) return (start, i);
        }
        return null;
    }

    /// <summary>Validate the text, back up the current file, then replace it.</summary>
    public static void SaveText(string configPath, string newText) => ValidateAndWrite(configPath, newText);

    private static void ValidateAndWrite(string configPath, string newText)
    {
        ConfigLoader.LoadText(newText); // throws ConfigException if it wouldn't load
        Directory.CreateDirectory(AppPaths.BackupDirectory);
        var backup = Path.Combine(AppPaths.BackupDirectory, $"rampstart-{DateTime.Now:yyyyMMdd-HHmmss}.jsonc");
        File.Copy(configPath, backup, overwrite: true);
        File.WriteAllText(configPath, newText);
        Log.Debug($"Config backed up to {backup}");
        AppPaths.PruneBackups();
    }

    /// <summary>
    /// Append steps (JSON objects, one line each) to a group or a profile phase, creating the phase if it's
    /// missing. Each gets the trailing comment, if any. Returns how many were added.
    /// </summary>
    public static int AddSteps(string configPath, JPath arrayPath, IReadOnlyList<string> steps, string? comment)
    {
        if (steps.Count == 0) return 0;
        var doc = new JsoncDocument(File.ReadAllText(configPath));
        if (doc.Find(arrayPath) is null)
        {
            if (arrayPath.Count == 3 && arrayPath.Segments[0] is "profiles" && doc.Find(arrayPath.Parent) is JObject)
                doc.Ensure(arrayPath.Parent, (string)arrayPath.Last, array: true);
            else throw new ConfigException($"There's nothing at {arrayPath} in {configPath}.");
        }
        foreach (var step in steps)
        {
            var count = (doc.Find(arrayPath) as JArray)?.Items.Count
                        ?? throw new ConfigException($"{arrayPath} in {configPath} isn't a list.");
            doc.InsertItem(arrayPath, count, step, comment);
        }
        ValidateAndWrite(configPath, doc.Text);
        Log.Info($"Added {steps.Count} step(s) to {arrayPath}");
        return steps.Count;
    }

    /// <summary>Insert "stop" actions (with restore) at the top of a named group.</summary>
    public static void AddStopEntries(string configPath, string group, IReadOnlyCollection<StopEntry> entries)
    {
        if (entries.Count == 0) return;
        var text = File.ReadAllText(configPath);

        var m = Regex.Match(text, "\"" + Regex.Escape(group) + "\"\\s*:\\s*\\[");
        if (!m.Success)
            throw new ConfigException($"There's no \"{group}\" group in {configPath}. Add one under \"groups\" first.");

        var nl = text.Contains("\r\n") ? "\r\n" : "\n";
        var lineStart = text.LastIndexOf('\n', m.Index) + 1;
        var indent = new string(' ', text.Skip(lineStart).TakeWhile(c => c == ' ').Count() + 2);

        var sb = new StringBuilder();
        sb.Append(nl).Append(indent).Append($"// added from Scan, {DateTime.Now:yyyy-MM-dd}");
        foreach (var e in entries)
        {
            sb.Append(nl).Append(indent)
              .Append("{ \"type\": \"stop\", ")
              .Append(e.Name is null ? "" : $"\"name\": {JsonSerializer.Serialize(e.Name)}, ")
              .Append($"\"process\": {JsonSerializer.Serialize(e.Process)}, \"restore\": true }},");
        }
        var newText = text.Insert(m.Index + m.Length, sb.ToString());
        ValidateAndWrite(configPath, newText);
        Log.Info($"Added {entries.Count} stop rule(s) to \"{group}\" ({string.Join(", ", entries.Select(e => e.Process))})");
    }
}
