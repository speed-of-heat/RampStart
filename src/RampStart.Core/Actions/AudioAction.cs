using RampStart.Core.Config;
using RampStart.Core.Engine;
using RampStart.Core.Win32;

namespace RampStart.Core.Actions;

/// <summary>
/// Make an audio device the Windows default and/or set its volume – what nircmd's
/// setdefaultsounddevice and setsysvolume did, without nircmd.
/// </summary>
[RampType("audio")]
public sealed class AudioAction : ActionBase
{
    /// <summary>Device name as shown in Sound settings ("Speakers"), or "Speakers (Varjo Headset)", or "Varjo Headset Speakers". * and ? wildcards.</summary>
    public string Device { get; set; } = "";
    /// <summary>playback or microphone. Only needed if the name matches a device of each kind.</summary>
    public AudioFlow? Flow { get; set; }
    /// <summary>Make it the default device for the roles in "roles".</summary>
    public bool SetDefault { get; set; } = true;
    /// <summary>Which defaults to change. All three by default, like nircmd 0, 1 and 2.</summary>
    public List<AudioRole> Roles { get; set; } = new() { AudioRole.Console, AudioRole.Multimedia, AudioRole.Communications };
    /// <summary>Volume 0–100. Leave unset to keep the current volume.</summary>
    public int? Volume { get; set; }
    /// <summary>true mutes, false unmutes. Leave unset to keep it as it is.</summary>
    public bool? Mute { get; set; }
    /// <summary>After the flight, put back the previous default devices and volume.</summary>
    public bool Restore { get; set; }
    /// <summary>Wait up to this long for the device to appear (a headset still powering up).</summary>
    public double WaitSeconds { get; set; }

    protected override string Summary => $"audio {Device}";

    public override Task ExecuteAsync(ActionContext ctx) => Task.Run(() =>
    {
        AudioDevice dev;
        var deadline = DateTime.UtcNow.AddSeconds(Math.Max(0, WaitSeconds));
        var waiting = false;
        while (true)
        {
            try { dev = AudioDevices.Find(Device, Flow); break; }
            catch (InvalidOperationException) when (DateTime.UtcNow < deadline)
            {
                if (!waiting) Log.Info($"    waiting up to {WaitSeconds:0}s for \"{Device}\"");
                waiting = true;
                ctx.Token.WaitHandle.WaitOne(1000);
                ctx.Token.ThrowIfCancellationRequested();
            }
        }
        var flow = dev.Flow.ToString().ToLowerInvariant();

        if (SetDefault && Roles.Count > 0)
        {
            var previous = new Dictionary<string, string>();
            var changed = new List<AudioRole>();
            foreach (var role in Roles.Distinct())
            {
                var before = AudioDevices.GetDefaultId(dev.Flow, role);
                if (before == dev.Id) continue;
                AudioDevices.SetDefault(dev.Id, role);
                changed.Add(role);
                ctx.AudioChangedUtc = DateTime.UtcNow;
                if (before != null) previous[role.ToString()] = before;
            }
            Log.Info(changed.Count == 0
                ? $"    {dev.FriendlyName} is already the default {flow} device"
                : $"    default {flow} device ({string.Join(", ", changed.Select(r => r.ToString().ToLowerInvariant()))}): {dev.FriendlyName}");
            if (Restore && previous.Count > 0)
                ctx.Journal.Add(new RestoreItem
                {
                    Kind = RestoreKind.AudioDefault,
                    Label = $"restore default {flow} device",
                    AudioDefaults = previous,
                });
        }

        if (Volume != null || Mute != null)
        {
            var (oldVolume, oldMuted) = AudioDevices.GetVolume(dev.Id);
            AudioDevices.SetVolume(dev.Id, Volume / 100f, Mute);
            Log.Info($"    {dev.FriendlyName}: " +
                     string.Join(", ", new[]
                     {
                         Volume is { } v ? $"volume {v}% (was {Math.Round(oldVolume * 100)}%)" : null,
                         Mute is { } m ? (m ? "muted" : "unmuted") : null,
                     }.Where(s => s != null)));
            if (Restore)
                ctx.Journal.Add(new RestoreItem
                {
                    Kind = RestoreKind.AudioVolume,
                    Label = $"restore volume of {dev.FriendlyName}",
                    AudioDeviceId = dev.Id,
                    AudioVolume = Volume != null ? oldVolume : null,
                    AudioMute = Mute != null ? oldMuted : null,
                });
        }
    }, ctx.Token);

    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Device)) yield return "needs \"device\"";
        if (Volume is < 0 or > 100) yield return "volume must be 0–100";
        if (!SetDefault && Volume == null && Mute == null) yield return "nothing to do: set setDefault, volume or mute";
    }
}
