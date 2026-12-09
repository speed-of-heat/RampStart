namespace RampStart.App;

/// <summary>Display label, tooltip help and "always show" flag for one config key.</summary>
internal sealed record FieldMeta(string Label, string Help, bool Key = false);

/// <summary>
/// Labels and help for the config editor. Looked up as "type.key" (e.g. "stop.process"), then "key".
/// Keys not listed still appear, with a label made from the key name.
/// </summary>
internal static class FieldCatalog
{
    private static readonly Dictionary<string, FieldMeta> Fields = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---- every step
        ["name"] = new("Name", "Label for this step in the tree, the log and the progress window.", Key: true),
        ["description"] = new("Description", "A note for yourself. RampStart doesn't use it."),
        ["enabled"] = new("Enabled", "Off skips the step without deleting it. Also on the right-click menu (Disable)."),
        ["when"] = new("Only when", "Run the step only if this condition is true, e.g.\n{ \"type\": \"process\", \"name\": \"VarjoBase\" }\n" +
                                    "Types: device (instanceId), process (name), fileExists (path), not (condition), all / any (conditions: [])."),
        ["delaySeconds"] = new("Delay (seconds)", "Pause before running the step."),
        ["continueOnError"] = new("Continue on error", "If false, a failure ends the phase. In pre-flight that ends the session (teardown still runs)."),

        // ---- launch
        ["launch.path"] = new("Program", "The program to start. With \"Start via\" = shell, a shell target such as shell:appsFolder\\App!Id.", Key: true),
        ["launch.arguments"] = new("Arguments", "Command-line arguments."),
        ["launch.workingDirectory"] = new("Working folder", "Folder to start it in. Defaults to the program's own folder."),
        ["launch.processName"] = new("Process name", "Used to tell whether it's already running and to close it later. Defaults to the exe name."),
        ["launch.via"] = new("Start via", "direct: start the exe. scheduledTask: run a Task Scheduler task (for apps that need admin). shell: a shell: target."),
        ["launch.taskName"] = new("Scheduled task", "Task to run when \"Start via\" is scheduledTask."),
        ["launch.window"] = new("Window", "How it starts: normal, minimized or hidden."),
        ["launch.skipIfRunning"] = new("Skip if running", "Don't start a second copy if it's already running."),
        ["launch.restartIfRunning"] = new("Restart if running", "Close and start it again if it's already running (e.g. VoiceAttack once DCS is up)."),
        ["launch.restartIfAudioChanged"] = new("Restart if sound changed", "Restart it only if it has been running since before this session switched a default sound device " +
                                                                    "(VoiceAttack picks its microphone and speakers when it starts)."),
        ["launch.waitForStartSeconds"] = new("Wait for start (seconds)", "Wait up to this long for its process to appear."),
        ["launch.waitAfterSeconds"] = new("Wait after (seconds)", "Fixed pause after starting, for apps that need time to settle."),
        ["launch.closeOnExit"] = new("Close after flight", "never, ifStarted (only if RampStart started it) or always."),
        ["launch.closeMethod"] = new("Close method", "graceful (ask its windows to close), kill, scheduledTask (run \"Close task\"), " +
                                                "or sessionEnd (close it as Windows does at sign-out, so it saves its state)."),
        ["launch.closeTaskName"] = new("Close task", "Task to run when the close method is scheduledTask."),
        ["launch.closeTimeoutSeconds"] = new("Close timeout (seconds)", "How long to wait for it to close."),
        ["launch.forceClose"] = new("Force close", "Kill it if a graceful close times out."),

        // ---- stop
        ["stop.process"] = new("Process", "Process name to stop, e.g. msedge (no .exe needed).", Key: true),
        ["stop.processes"] = new("Processes", "Several process names at once, as a JSON list: [\"a\", \"b\"]."),
        ["stop.method"] = new("Method", "graceful (ask its windows to close), kill, scheduledTask (for apps running as admin), or " +
                                         "sessionEnd: close it the way Windows does at sign-out, so it saves its whole state – " +
                                         "for browsers, every window and tab (pair with Restore arguments --restore-last-session)."),
        ["stop.taskName"] = new("Scheduled task", "Task to run when the method is scheduledTask."),
        ["stop.timeoutSeconds"] = new("Timeout (seconds)", "How long to wait for it to close."),
        ["stop.force"] = new("Force", "Kill it if a graceful close times out. Off by default: it may be holding unsaved work."),
        ["stop.waitForIdleSeconds"] = new("Wait for idle (seconds)", "First wait up to this long for it to stop writing to disk (e.g. a sync finishing). If still busy, it's left running."),
        ["stop.restore"] = new("Restore after flight", "Start it again after the flight, with the path and command line captured before stopping it."),
        ["stop.restorePath"] = new("Restore program", "Program to start after the flight, if the captured one isn't right."),
        ["stop.restoreArguments"] = new("Restore arguments", "Arguments for the restore, if the captured ones aren't right."),
        ["stop.restoreTaskName"] = new("Restore task", "Restore by running this scheduled task instead."),
        ["stop.restoreWindow"] = new("Restore window", "minimized (default), hidden (tray apps such as Command Palette) or normal."),

        // ---- run
        ["run.command"] = new("Command", "Program or script to run, e.g. nircmd.exe or powershell.", Key: true),
        ["run.arguments"] = new("Arguments", "Command-line arguments.", Key: true),
        ["run.workingDirectory"] = new("Working folder", "Folder to run it in."),
        ["run.wait"] = new("Wait to finish", "Wait for the command to finish before the next step."),
        ["run.hidden"] = new("Hidden", "Run without a visible window."),
        ["run.timeoutSeconds"] = new("Timeout (seconds)", "How long to wait when \"Wait to finish\" is on."),
        ["run.expectedExitCode"] = new("Expected exit code", "If set, any other exit code counts as a failure."),
        ["run.undoCommand"] = new("Undo command", "Run after the flight to reverse this step (also after a crash, via Restore). Defaults to the same command."),
        ["run.undoArguments"] = new("Undo arguments", "Arguments for the undo, e.g. /background after OneDrive /shutdown."),

        // ---- schtask
        ["schtask.taskName"] = new("Scheduled task", "Task Scheduler task to run.", Key: true),
        ["schtask.undoTaskName"] = new("Undo task", "Task to run after the flight to reverse this one (also after a crash, via Restore)."),

        // ---- service
        ["service.serviceName"] = new("Service", "The service's short name, e.g. WSearch for Windows Search or wuauserv for Windows Update " +
                                              "(services.msc › the service › \"Service name\").", Key: true),
        ["service.state"] = new("State", "stopped or running.", Key: true),
        ["service.disable"] = new("Disable during flight", "While it's stopped, also set it to Disabled so nothing can start it again " +
                                                       "(Windows Update gets started on demand by other parts of Windows). Put back afterwards.", Key: true),
        ["service.restore"] = new("Restore after flight", "Put the service back how it was afterwards."),
        ["service.timeoutSeconds"] = new("Timeout (seconds)", "How long to wait for the service to change state."),

        // ---- window
        ["window.title"] = new("Window title", "Text to match against window titles.", Key: true),
        ["window.match"] = new("Match", "contains, exact, startsWith or regex."),
        ["window.process"] = new("Process", "Only windows of this process.", Key: true),
        ["window.operation"] = new("Do", "minimize, close, focus, restore or hide.", Key: true),
        ["window.waitSeconds"] = new("Wait (seconds)", "Keep looking for up to this long if no matching window exists yet."),

        // ---- wait
        ["wait.seconds"] = new("Seconds", "Pause for this long.", Key: true),
        ["wait.untilProcess"] = new("Until process", "Or wait until this process is running."),
        ["wait.untilWindow"] = new("Until window", "Or wait until a window with this title appears."),
        ["wait.timeoutSeconds"] = new("Timeout (seconds)", "Give up waiting for the process or window after this long."),

        // ---- optionsPreset
        ["optionsPreset.preset"] = new("Preset", "Folder name under Saved Games\\…\\Config\\Presets, e.g. preset-vr.", Key: true),
        ["optionsPreset.presetFile"] = new("Preset file", "Full path to the preset's Options.lua, if it isn't in that folder."),
        ["optionsPreset.operation"] = new("Operation", "sync: newer wins (use in pre- and post-flight). apply: preset → live. save: live → preset.", Key: true),

        // ---- dcsUpdateCheck
        ["dcsUpdateCheck.onUpdate"] = new("If an update is out", "ask: Fly anyway / Update DCS now / Cancel flight. notify: just a notification.", Key: true),
        ["dcsUpdateCheck.url"] = new("Page", "Where the latest version is read from. Must be https."),

        // ---- audio
        ["audio.device"] = new("Device", "Pick from the devices connected now, or type a name: as shown in Sound settings (\"Speakers\"), the full name (\"Speakers (Varjo Headset)\") " +
                                         "or hardware + name (\"Varjo Headset Speakers\"). * and ? wildcards. If nothing matches, the log lists your devices.", Key: true),
        ["audio.setDefault"] = new("Make default", "Make it the Windows default device for the roles below.", Key: true),
        ["audio.volume"] = new("Volume (%)", "0–100. Leave empty to keep the current volume.", Key: true),
        ["audio.flow"] = new("Kind", "playback or microphone. Only needed if the name matches one of each."),
        ["audio.roles"] = new("Roles", "Which defaults to change, as a JSON list: [\"console\", \"multimedia\", \"communications\"] (all three by default)."),
        ["audio.mute"] = new("Mute", "true mutes, false unmutes; default leaves it alone."),
        ["audio.restore"] = new("Restore after flight", "Put the previous default devices and volume back afterwards (also after a crash, via Restore)."),

        // ---- group
        ["group.ref"] = new("Group", "Name of the group to run here.", Key: true),

        // ---- profile
        ["profile.name"] = new("Name", "Shown in the tray's Fly with profile menu.", Key: true),
        ["profile.description"] = new("Description", "A note for yourself."),
        ["profile.when"] = new("Use when", "Fly picks the first profile whose condition is true (or that has none). " +
                                            "Use the list underneath to pick your headset from the USB devices plugged in now.", Key: true),
        ["profile.dcsArguments"] = new("DCS arguments", "Added to the DCS arguments for this profile, e.g. --force_enable_VR --force_OpenXR.", Key: true),
        ["profile.playbackDevice"] = new("Playback device", "Made the Windows default at the end of pre-flight (waits up to 30 s for it to appear). " +
                                                            "Pick from the devices connected now, or type a name.", Key: true),
        ["profile.microphoneDevice"] = new("Microphone", "Made the default microphone at the end of pre-flight. Pick from the list or type a name.", Key: true),
        ["profile.audioVolume"] = new("Volume (%)", "0–100 for the playback device and microphone above. Leave empty to keep the current volume.", Key: true),
        ["profile.restoreAudio"] = new("Restore audio after flight", "Put the previous default devices and volume back afterwards."),
        ["profile.autoRestore"] = new("Restore after flight", "Put everything back automatically when DCS exits. Off: use the tray's Restore previous session."),

        // ---- settings
        ["dcs.installPath"] = new("Install folder", "Where DCS is installed.", Key: true),
        ["dcs.executable"] = new("Executable", "Relative to the install folder. If missing, bin\\ ↔ bin-mt\\ is tried.", Key: true),
        ["dcs.arguments"] = new("Arguments", "Passed to DCS on every launch, e.g. -w DCS.openbeta.", Key: true),
        ["dcs.savedGames"] = new("Saved Games folder", "DCS's folder under Saved Games.", Key: true),
        ["dcs.processName"] = new("Process name", "DCS's process name.", Key: true),
        ["dcs.startTimeoutSeconds"] = new("Start timeout (seconds)", "How long to wait for DCS to appear after launching it.", Key: true),
        ["dcs.exitGraceSeconds"] = new("Exit grace (seconds)", "DCS must be gone this long before the flight counts as over (covers its own restarts).", Key: true),
        ["general.notifications"] = new("Notifications", "Tray balloons for phase changes. Warnings always show.", Key: true),
        ["general.progressWindow"] = new("Progress window", "Small window listing pre- and post-flight steps as they run.", Key: true),
    };

    public static FieldMeta Get(string scope, string key) =>
        Fields.TryGetValue($"{scope}.{key}", out var m) ? m
        : Fields.TryGetValue(key, out m) ? m
        : new FieldMeta(LabelFromKey(key), "");

    /// <summary>"timeoutSeconds" → "Timeout (seconds)", "skipIfRunning" → "Skip if running".</summary>
    public static string LabelFromKey(string key)
    {
        var words = new List<string>();
        var start = 0;
        for (var i = 1; i <= key.Length; i++)
            if (i == key.Length || char.IsUpper(key[i]))
            {
                words.Add(key[start..i].ToLowerInvariant());
                start = i;
            }
        var unit = words.Count > 1 && words[^1] == "seconds" ? " (seconds)" : "";
        if (unit.Length > 0) words.RemoveAt(words.Count - 1);
        var s = string.Join(' ', words);
        return s.Length == 0 ? key : char.ToUpperInvariant(s[0]) + s[1..] + unit;
    }
}
