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

    /// <summary>Insert "stop" actions (with restore) at the top of a named group.</summary>
    public static void AddStopEntries(string configPath, string group, IReadOnlyCollection<StopEntry> entries)
    {
        if (entries.Count == 0) return;
        var text = File.ReadAllText(configPath);

        var m = Regex.Match(text, "\"" + Regex.Escape(group) + "\"\\s*:\\s*\\[");
        if (!m.Success)
            throw new ConfigException($"There's no \"{group}\" group in {configPath}. Add one under \"groups\" first.");

        var lineStart = text.LastIndexOf('\n', m.Index) + 1;
        var indent = new string(' ', text.Skip(lineStart).TakeWhile(c => c == ' ').Count() + 2);

        var sb = new StringBuilder();
        sb.Append('\n').Append(indent).Append($"// added from Scan, {DateTime.Now:yyyy-MM-dd}");
        foreach (var e in entries)
        {
            sb.Append('\n').Append(indent)
              .Append("{ \"type\": \"stop\", ")
              .Append(e.Name is null ? "" : $"\"name\": {JsonSerializer.Serialize(e.Name)}, ")
              .Append($"\"process\": {JsonSerializer.Serialize(e.Process)}, \"restore\": true }},");
        }
        var newText = text.Insert(m.Index + m.Length, sb.ToString());

        // Validate the edited file exactly as it would be loaded.
        var tmp = Path.Combine(Path.GetTempPath(), $"rampstart-validate-{Guid.NewGuid():N}.jsonc");
        try
        {
            File.WriteAllText(tmp, newText);
            ConfigLoader.Load(tmp);
        }
        finally
        {
            try { File.Delete(tmp); } catch { }
        }

        Directory.CreateDirectory(AppPaths.BackupDirectory);
        var backup = Path.Combine(AppPaths.BackupDirectory, $"rampstart-{DateTime.Now:yyyyMMdd-HHmmss}.jsonc");
        File.Copy(configPath, backup, overwrite: true);
        File.WriteAllText(configPath, newText);
        Log.Info($"Added {entries.Count} stop rule(s) to \"{group}\" ({string.Join(", ", entries.Select(e => e.Process))}); backup {backup}");
    }
}
