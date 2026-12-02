using RampStart.Core.Config;
using RampStart.Core.Dcs;
using RampStart.Core.Engine;

namespace RampStart.Core.Actions;

public enum UpdatePrompt { Ask, Notify }

/// <summary>
/// Before launch, compare the installed DCS version with the latest stable release.
/// Never updates on its own: "ask" offers Fly anyway / Update DCS now / Cancel flight;
/// "notify" just shows a notification and carries on. A network failure is logged and ignored.
/// </summary>
[RampType("dcsUpdateCheck")]
public sealed class DcsUpdateCheckAction : ActionBase
{
    public string Url { get; set; } = DcsVersionChecker.DefaultUrl;
    public UpdatePrompt OnUpdate { get; set; } = UpdatePrompt.Ask;

    protected override string Summary => "check for DCS update";

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        // {placeholders} and %VARS% are expanded at run time; check what we can now.
        if (!Url.Contains('{') && !Url.Contains('%') && DcsVersionChecker.CheckUrl(Url) is { } bad)
            yield return $"url: {bad}";
    }

    public override async Task ExecuteAsync(ActionContext ctx)
    {
        DcsVersionInfo info;
        try
        {
            info = await DcsVersionChecker.CheckAsync(ctx.DcsInstallPath, ctx.Expand(Url), ctx.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ctx.Token.IsCancellationRequested)
        {
            Log.Warn($"    update check skipped: {ex.Message}");
            return;
        }

        if (info.Note != null) { Log.Warn($"    {info.Note}"); return; }
        Log.Info($"    installed {info.InstalledVersion} ({info.Branch}), latest {info.LatestVersion}");
        if (!info.UpdateAvailable) return;

        var msg = $"DCS {info.LatestVersion} is available. You have {info.InstalledVersion}.";
        if (OnUpdate == UpdatePrompt.Notify)
        {
            UserPrompt.Notify("DCS update available", msg);
            return;
        }

        var choice = await UserPrompt.AskAsync("DCS update available",
            msg + "\n\nRemove your mods before updating. The DCS updater will still ask you to confirm.",
            "Fly anyway", "Update DCS now (ends this session)", "Cancel flight");
        switch (choice)
        {
            case 1:
                DcsVersionChecker.LaunchUpdater(ctx.DcsInstallPath);
                throw new AbortSessionException("Session ended to update DCS.");
            case 2:
                throw new AbortSessionException("Flight cancelled from the update prompt.");
            default:
                Log.Info("    flying without updating");
                return;
        }
    }
}
