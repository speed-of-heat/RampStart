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

    public string DcsInstallPath => Environment.ExpandEnvironmentVariables(Config.Dcs.InstallPath);
    public string SavedGamesPath => Environment.ExpandEnvironmentVariables(Config.Dcs.SavedGames);

    /// <summary>Expands {dcsInstall}, {savedGames} and %ENVIRONMENT% variables.</summary>
    public string Expand(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var s = value
            .Replace("{dcsInstall}", DcsInstallPath, StringComparison.OrdinalIgnoreCase)
            .Replace("{savedGames}", SavedGamesPath, StringComparison.OrdinalIgnoreCase);
        return Environment.ExpandEnvironmentVariables(s);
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
                continue;
            }
            if (action.DelaySeconds > 0)
                await Task.Delay(TimeSpan.FromSeconds(action.DelaySeconds), Token);

            Log.Info($"  ▸ {label}");
            try
            {
                await action.ExecuteAsync(this);
            }
            catch (OperationCanceledException) when (Token.IsCancellationRequested)
            {
                throw;
            }
            catch (AbortSessionException)
            {
                throw;
            }
            catch (Exception ex)
            {
                Log.Error($"    {label} failed", ex);
                if (!action.ContinueOnError)
                    throw new ActionFailedException(label, ex);
            }
        }
    }
}

public sealed class ActionFailedException(string action, Exception inner)
    : Exception($"Action \"{action}\" failed and has continueOnError=false: {inner.Message}", inner);
