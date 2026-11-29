using RampStart.Core.Config;
using RampStart.Core.Win32;

namespace RampStart.Core.Conditions;

public abstract class Condition
{
    /// <summary>Discriminator from config; set automatically.</summary>
    public string? Type { get; set; }

    public abstract bool Evaluate();
    public abstract string Describe();
    public virtual IEnumerable<string> Validate() => [];
}

/// <summary>True when a present PnP device's instance ID matches the wildcard pattern.</summary>
[RampType("device")]
public sealed class DevicePresentCondition : Condition
{
    /// <summary>Wildcard (* and ?) against the device instance ID, e.g. "*VID_2F9A&amp;PID_0200*".</summary>
    public string InstanceId { get; set; } = "";

    public override bool Evaluate()
    {
        var ids = DeviceHelper.GetPresentDeviceIds();
        var hit = ids.Any(id => Wildcard.IsMatch(id, InstanceId));
        Log.Debug($"Device {InstanceId}: {(hit ? "present" : "absent")} ({ids.Count} devices scanned)");
        return hit;
    }

    public override string Describe() => $"device {InstanceId} present";

    public override IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(InstanceId)) yield return "device condition needs \"instanceId\"";
    }
}

[RampType("process")]
public sealed class ProcessRunningCondition : Condition
{
    public string Name { get; set; } = "";
    public override bool Evaluate() => ProcessHelper.IsRunning(Name);
    public override string Describe() => $"{Name} running";
    public override IEnumerable<string> Validate()
    {
        if (string.IsNullOrWhiteSpace(Name)) yield return "process condition needs \"name\"";
    }
}

[RampType("fileExists")]
public sealed class FileExistsCondition : Condition
{
    public string Path { get; set; } = "";
    public override bool Evaluate()
    {
        var p = Environment.ExpandEnvironmentVariables(Path);
        return File.Exists(p) || Directory.Exists(p);
    }
    public override string Describe() => $"{Path} exists";
}

[RampType("not")]
public sealed class NotCondition : Condition
{
    public Condition? Condition { get; set; }
    public override bool Evaluate() => !(Condition?.Evaluate() ?? false);
    public override string Describe() => $"not ({Condition?.Describe()})";
    public override IEnumerable<string> Validate()
    {
        if (Condition is null) return new[] { "not condition needs \"condition\"" };
        return Condition.Validate();
    }
}

[RampType("all")]
public sealed class AllCondition : Condition
{
    public List<Condition> Conditions { get; set; } = new();
    public override bool Evaluate() => Conditions.All(c => c.Evaluate());
    public override string Describe() => string.Join(" and ", Conditions.Select(c => c.Describe()));
    public override IEnumerable<string> Validate() => Conditions.SelectMany(c => c.Validate());
}

[RampType("any")]
public sealed class AnyCondition : Condition
{
    public List<Condition> Conditions { get; set; } = new();
    public override bool Evaluate() => Conditions.Any(c => c.Evaluate());
    public override string Describe() => string.Join(" or ", Conditions.Select(c => c.Describe()));
    public override IEnumerable<string> Validate() => Conditions.SelectMany(c => c.Validate());
}

public static class Wildcard
{
    public static bool IsMatch(string input, string pattern)
    {
        var rx = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace(@"\*", ".*").Replace(@"\?", ".") + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(input, rx,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    }
}
