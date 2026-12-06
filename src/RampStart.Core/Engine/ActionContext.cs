using RampStart.Core.Actions;
using RampStart.Core.Config;

namespace RampStart.Core.Engine;

public enum FlightPhase { PreFlight, InFlight, PostFlight, Restore }

public sealed class ActionContext(RampConfig config, Profile profile, SessionJournal journal, CancellationToken token)
{
    public RampConfig Config { get; } = config;
    public Profile Profile { get; } = profile;
    public SessionJournal Journal { get; } = journal;
    public CancellationToken Token { get; } = token;
    public FlightPhase Phase { get; set; }
    internal int Depth { get; set; }
    /// <summary>When an audio step last changed a default sound device in this session.</summary>
    public DateTime? AudioChangedUtc { get; set; }
    /// <summary>Receives a step per action when set (pre- and post-flight only).</summary>
    public ProgressTracker? Progress { get; set; }

    public string DcsInstallPath => Environment.ExpandEnvironmentVariables(Config.Dcs.InstallPath);
    public string SavedGamesPath => Environment.ExpandEnvironmentVariables(Config.Dcs.SavedGames);

    /// <summary>Expands {dcsInstall}, {savedGames} and %ENVIRONMENT% variables.</summary>
    /// <summary>
    /// Expand a file or folder path, dropping quotes around the whole of it ("Copy as path" in Explorer
    /// adds them; they're not part of the path).
    /// </summary>
    public string ExpandPath(string? value) => Unquote(Expand(value));

    /// <summary>"C:\Program Files\x.exe" (with the quotes) → C:\Program Files\x.exe</summary>
    public static string Unquote(string? value)
    {
        var s = (value ?? "").Trim();
        return s.Length >= 2 && s[0] == '"' && s[^1] == '"' && s.IndexOf('"', 1) == s.Length - 1 ? s[1..^1] : s;
    }

    public string Expand(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var s = value
            .Replace("{dcsInstall}", DcsInstallPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{savedGames}", SavedGamesPath, StringComparison.OrdinalIgnoreCase);
        return Environment.ExpandEnvironmentVariables(s);
    }

    /// <summary>
    /// How many progress steps a list of actions will report: enabled actions, with groups expanded
    /// into their children. Conditions aren't evaluated here; a skipped action still counts as a step.
    /// </summary>
    public static int CountSteps(RampConfig cfg, IEnumerable<ActionBase> actions, int depth = 0)
    {
        if (depth > 9) return 0;
        var n = 0;
        foreach (var a in actions)
        {
            if (!a.Enabled) continue;
            if (a is GroupAction g)
                n += cfg.Groups.TryGetValue(g.Ref, out var list) ? CountSteps(cfg, list, depth + 1) : 0;
            else n++;
        }
        return n;
    }

    /// <summary>Run a list of actions in order, honouring enabled / when / delaySeconds / continueOnError.</summary>
    public async Task RunAsync(IEnumerable<ActionBase> actions)
    {
        foreach (var action in actions)
        {
            Token.ThrowIfCancellationRequested();
            if (!action.Enabled) continue;

            var label = action.DisplayName;
            if (action.When != null && !action.When.Evaluate())
            {
                Log.Info($"  – skip {label} (condition false: {action.When.Describe()})");
                Progress?.Skip(action.ProgressText, "not needed now", CountSteps(Config, [action]));
                continue;
            }
            if (action.DelaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(action.DelaySeconds), Token);

            Log.Info($"  ▸ {label}");
            // Groups aren't steps of their own; their children report individually.
            var step = action is GroupAction ? null : Progress;
            step?.BeginStep(action.ProgressText);
            try
            {
                await action.ExecuteAsync(this);
                step?.EndStep();
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
                step?.EndStep(failed: true, note: "cancelled");
                throw;
            }
            catch (AbortSessionException)
            {
                step?.EndStep();
                throw;
            }
            catch (Exception ex)
            {
                Log.Error($"    {label} failed", ex);
                step?.EndStep(failed: true, note: ex.Message);
                if (!action.ContinueOnError)
                    throw new ActionFailedException(label, ex);
            }
        }
    }
}

public sealed class ActionFailedException(string action, Exception inner)
    : Exception($"Action \"{action}\" failed and has continueOnError=false: {inner.Message}", inner);
