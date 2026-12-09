namespace RampStart.App;

/// <summary>Display label, tooltip help and "always show" flag for one config key.</summary>
internal sealed record FieldMeta(string Label, string Help, bool Key = false);

/// <summary>How one value of a radio-button setting is shown: its label, and an optional grey hint after it.</summary>
internal sealed record OptionText(string Label, string? Hint = null);

/// <summary>One option of a <see cref="Choice"/>: what it writes to each key (null removes the key, i.e. its default).</summary>
internal sealed record ChoiceOption(string Label, string? Hint, bool IsDefault, IReadOnlyDictionary<string, string?> Writes);

/// <summary>
/// Several keys shown as one radio-button choice, e.g. three "if it's running" checkboxes that are really one decision.
/// <see cref="Current"/> works out which option the values in effect amount to (it's given a key → value-in-effect lookup).
/// </summary>
internal sealed record Choice(string Label, string Help, IReadOnlyList<string> Keys, IReadOnlyList<ChoiceOption> Options,
                              Func<Func<string, string?>, int> Current, bool Key = false);

/// <summary>A titled card of settings on an editor page.</summary>
internal sealed record Section(string Title, string[] Keys);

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
        ["launch.path"] = new("Program", "The program to start, or for a Store app a shell target such as shell:appsFolder\\App!Id " +
                                           "(with Start it set to Shell or Store app target).", Key: true),
        ["launch.arguments"] = new("Arguments", "Command-line arguments."),
        ["launch.workingDirectory"] = new("Working folder", "Folder to start it in. Defaults to the program's own folder."),
        ["launch.processName"] = new("Process name", "Used to tell whether it's already running and to close it later. Defaults to the exe name."),
        ["launch.via"] = new("Start it", "How RampStart starts it. A scheduled task is for apps that must run as administrator: " +
                                         "the admin tasks button below sets one up."),
        ["launch.taskName"] = new("Scheduled task", "Task to run to start it.", Key: true),
        ["launch.window"] = new("Window", "How its window starts."),
        ["launch.skipIfRunning"] = new("Skip if running", "Don't start a second copy if it's already running."),
        ["launch.restartIfRunning"] = new("Restart if running", "Close and start it again if it's already running (e.g. VoiceAttack once DCS is up)."),
        ["launch.restartIfAudioChanged"] = new("Restart if sound changed", "Restart it only if it has been running since before this session switched a default sound device " +
                                                                    "(VoiceAttack picks its microphone and speakers when it starts)."),
        ["launch.waitForStartSeconds"] = new("Wait for start (seconds)", "Wait up to this long for its process to appear."),
        ["launch.waitAfterSeconds"] = new("Wait after (seconds)", "Fixed pause after starting, for apps that need time to settle."),
        ["launch.closeOnExit"] = new("After the flight", "Whether to close it when the flight ends.", Key: true),
        ["launch.closeMethod"] = new("How to close it", "Used after the flight, and to restart it.", Key: true),
        ["launch.closeTaskName"] = new("Close task", "Task to run to close it.", Key: true),
        ["launch.closeTimeoutSeconds"] = new("Close timeout (seconds)", "How long to wait for it to close."),
        ["launch.forceClose"] = new("Force close", "Kill it if a graceful close times out."),

        // ---- stop
        ["stop.process"] = new("Process", "Process name to stop, e.g. msedge (no .exe needed).", Key: true),
        ["stop.processes"] = new("Processes", "Several process names at once, as a JSON list: [\"a\", \"b\"]."),
        ["stop.method"] = new("How to close it", "For browsers, \"As Windows does at sign-out\" keeps every window and tab: " +
                                                  "pair it with Restore arguments --restore-last-session.", Key: true),
        ["stop.taskName"] = new("Scheduled task", "Task to run to close it.", Key: true),
        ["stop.timeoutSeconds"] = new("Timeout (seconds)", "How long to wait for it to close."),
        ["stop.force"] = new("Force", "Kill it if a graceful close times out. Off by default: it may be holding unsaved work."),
        ["stop.waitForIdleSeconds"] = new("Wait for idle (seconds)", "First wait up to this long for it to stop writing to disk (e.g. a sync finishing). If still busy, it's left running."),
        ["stop.restore"] = new("Restore after flight", "Start it again after the flight, with the path and command line captured before stopping it.", Key: true),
        ["stop.restorePath"] = new("Restore program", "Program to start after the flight, if the captured one isn't right."),
        ["stop.restoreArguments"] = new("Restore arguments", "Arguments for the restore, if the captured ones aren't right."),
        ["stop.restoreTaskName"] = new("Restore task", "Restore by running this scheduled task instead."),
        ["stop.restoreWindow"] = new("Restore window", "How it starts again after the flight. Hidden suits tray apps such as Command Palette."),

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
        ["service.state"] = new("Make it", "Stopped or running during the flight.", Key: true),
        ["service.disable"] = new("Disable during flight", "While it's stopped, also set it to Disabled so nothing can start it again " +
                                                       "(Windows Update gets started on demand by other parts of Windows). Put back afterwards.", Key: true),
        ["service.restore"] = new("Restore after flight", "Put the service back how it was afterwards."),
        ["service.timeoutSeconds"] = new("Timeout (seconds)", "How long to wait for the service to change state."),

        // ---- window
        ["window.title"] = new("Window title", "Text to match against window titles.", Key: true),
        ["window.match"] = new("Match", "How the title text is compared with window titles."),
        ["window.process"] = new("Process", "Only windows of this process.", Key: true),
        ["window.operation"] = new("Do", "What to do with the matching windows.", Key: true),
        ["window.waitSeconds"] = new("Wait (seconds)", "Keep looking for up to this long if no matching window exists yet."),

        // ---- wait
        ["wait.seconds"] = new("Seconds", "Pause for this long.", Key: true),
        ["wait.untilProcess"] = new("Until process", "Or wait until this process is running."),
        ["wait.untilWindow"] = new("Until window", "Or wait until a window with this title appears."),
        ["wait.timeoutSeconds"] = new("Timeout (seconds)", "Give up waiting for the process or window after this long."),

        // ---- optionsPreset
        ["optionsPreset.preset"] = new("Preset", "Folder name under Saved Games\\…\\Config\\Presets, e.g. preset-vr.", Key: true),
        ["optionsPreset.presetFile"] = new("Preset file", "Full path to the preset's Options.lua, if it isn't in that folder."),
        ["optionsPreset.operation"] = new("Operation", "Sync in both pre- and post-flight keeps the preset and the live options in step.", Key: true),

        // ---- dcsUpdateCheck
        ["dcsUpdateCheck.onUpdate"] = new("If an update is out", "What happens when ED has released a newer DCS than yours.", Key: true),
        ["dcsUpdateCheck.url"] = new("Page", "Where the latest version is read from. Must be https."),

        // ---- audio
        ["audio.device"] = new("Device", "Pick from the devices connected now, or type a name: as shown in Sound settings (\"Speakers\"), the full name (\"Speakers (Varjo Headset)\") " +
                                         "or hardware + name (\"Varjo Headset Speakers\"). * and ? wildcards. If nothing matches, the log lists your devices.", Key: true),
        ["audio.setDefault"] = new("Make default", "Make it the Windows default device for the roles below.", Key: true),
        ["audio.volume"] = new("Volume (%)", "0–100. Leave empty to keep the current volume.", Key: true),
        ["audio.flow"] = new("Kind", "Only needed if the name matches both a playback device and a microphone."),
        ["audio.roles"] = new("Default for", "Which Windows defaults to change. Games and most apps use \"Default device\"."),
        ["audio.mute"] = new("Mute", "Mute or unmute it, or leave it as it is."),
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
        ["general.theme"] = new("Theme", "Light or dark windows, or follow Windows' app mode (Settings › Personalisation › Colours). " +
                                         "You see it as you pick; Save keeps it.", Key: true),
    };

    // ---- radio-button settings: how each value reads. Values are camelCase; "" is "not set" for optional ones.
    // (Declared before Options: static fields initialise in order.)

    private static readonly Dictionary<string, OptionText> CloseMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        ["graceful"] = new("Ask it to close", "as if you closed its windows"),
        ["kill"] = new("End it immediately", "unsaved work is lost"),
        ["scheduledTask"] = new("Run a close task", "for apps running as administrator"),
        ["sessionEnd"] = new("As Windows does at sign-out", "it saves its session, e.g. every browser window and tab"),
    };

    private static readonly Dictionary<string, OptionText> WindowStates = new(StringComparer.OrdinalIgnoreCase)
    {
        ["normal"] = new("Normal"),
        ["minimized"] = new("Minimized"),
        ["hidden"] = new("Hidden"),
    };

    private static readonly Dictionary<string, Dictionary<string, OptionText>> Options = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launch.via"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["direct"] = new("Normally"),
            ["scheduledTask"] = new("Through a scheduled task", "for apps that must run as administrator"),
            ["shell"] = new("Shell or Store app target", "e.g. shell:appsFolder\\…"),
        },
        ["launch.window"] = WindowStates,
        ["launch.closeOnExit"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["never"] = new("Leave it running"),
            ["ifStarted"] = new("Close it, if RampStart started it"),
            ["always"] = new("Always close it"),
        },
        ["launch.closeMethod"] = CloseMethods,
        ["stop.method"] = CloseMethods,
        ["stop.restoreWindow"] = WindowStates,
        ["service.state"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["stopped"] = new("Stopped"),
            ["running"] = new("Running"),
        },
        ["window.match"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["contains"] = new("Contains"),
            ["exact"] = new("Is exactly"),
            ["startsWith"] = new("Starts with"),
            ["regex"] = new("Regular expression"),
        },
        ["window.operation"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["minimize"] = new("Minimize"),
            ["close"] = new("Close"),
            ["focus"] = new("Bring to front"),
            ["restore"] = new("Restore"),
            ["hide"] = new("Hide"),
        },
        ["optionsPreset.operation"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["sync"] = new("Sync", "the newer copy wins"),
            ["apply"] = new("Apply", "preset → live options"),
            ["save"] = new("Save", "live options → preset"),
        },
        ["dcsUpdateCheck.onUpdate"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["ask"] = new("Ask me", "fly anyway, update DCS now, or cancel the flight"),
            ["notify"] = new("Just tell me", "a notification, then fly"),
        },
        ["audio.flow"] = new(StringComparer.OrdinalIgnoreCase)
        {
            [""] = new("Either", "whichever the name matches"),
            ["playback"] = new("Playback"),
            ["microphone"] = new("Microphone"),
        },
        ["audio.mute"] = new(StringComparer.OrdinalIgnoreCase)
        {
            [""] = new("Leave it as it is"),
            ["true"] = new("Mute"),
            ["false"] = new("Unmute"),
        },
        ["general.theme"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["system"] = new("Follow Windows"),
            ["light"] = new("Light"),
            ["dark"] = new("Dark"),
        },
        ["audio.roles"] = new(StringComparer.OrdinalIgnoreCase)
        {
            ["console"] = new("Default device", "games, system sounds"),
            ["multimedia"] = new("Multimedia", "music and video"),
            ["communications"] = new("Communications", "calls and voice chat"),
        },
    };

    /// <summary>How a value of a radio-button (or checkbox-list) setting reads, if the catalog says.</summary>
    public static OptionText? OptionFor(string scope, string key, string value) =>
        Options.TryGetValue($"{scope}.{key}", out var o) && o.TryGetValue(value, out var t) ? t : null;

    // ---- settings shown as one choice

    private static readonly Dictionary<string, Choice[]> Choices = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launch"] = new[]
        {
            new Choice("If it's already running",
                "What the step does if the program is already running. Restarting closes it the way \"How to close it\" says.",
                new[] { "skipIfRunning", "restartIfRunning", "restartIfAudioChanged" },
                new[]
                {
                    new ChoiceOption("Leave it", null, true, IfRunning(skip: null, restart: null, audio: null)),
                    new ChoiceOption("Restart it", null, false, IfRunning(skip: null, restart: "true", audio: null)),
                    new ChoiceOption("Restart it if the sound devices changed", "it picks its microphone and speakers when it starts",
                                     false, IfRunning(skip: null, restart: null, audio: "true")),
                    new ChoiceOption("Start another copy", null, false, IfRunning(skip: "false", restart: null, audio: null)),
                },
                // The same precedence as the launch step itself: restart wins, then restart-if-sound-changed.
                v => Is(v("restartIfRunning"), "true") ? 1
                   : Is(v("restartIfAudioChanged"), "true") ? 2
                   : Is(v("skipIfRunning"), "false") ? 3
                   : 0,
                Key: true),
        },
    };

    private static Dictionary<string, string?> IfRunning(string? skip, string? restart, string? audio) => new()
    {
        ["skipIfRunning"] = skip,
        ["restartIfRunning"] = restart,
        ["restartIfAudioChanged"] = audio,
    };

    public static IReadOnlyList<Choice> ChoicesFor(string scope) =>
        Choices.TryGetValue(scope, out var c) ? c : Array.Empty<Choice>();

    // ---- when a setting applies. Settings that don't apply to a step as it's set up are hidden.
    // Each rule is given a lookup: key → the value in effect (set, or the default) as text.

    private static bool Is(string? value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>A launch step closes its program after the flight, or to restart it.</summary>
    private static bool LaunchCloses(Func<string, string?> v) =>
        !Is(v("closeOnExit"), "never") || Is(v("restartIfRunning"), "true") || Is(v("restartIfAudioChanged"), "true");

    /// <summary>The close methods that fall back to killing it when "force" is on.</summary>
    private static bool CanForce(string? method) => Is(method, "graceful") || Is(method, "sessionEnd");

    private static readonly Dictionary<string, Func<Func<string, string?>, bool>> Rules = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launch.arguments"] = v => !Is(v("via"), "scheduledTask"),
        ["launch.workingDirectory"] = v => Is(v("via"), "direct"),
        ["launch.window"] = v => Is(v("via"), "direct"),
        ["launch.taskName"] = v => Is(v("via"), "scheduledTask"),
        ["launch.closeMethod"] = LaunchCloses,
        ["launch.closeTimeoutSeconds"] = LaunchCloses,
        ["launch.closeTaskName"] = v => LaunchCloses(v) && Is(v("closeMethod"), "scheduledTask"),
        ["launch.forceClose"] = v => LaunchCloses(v) && CanForce(v("closeMethod")),
        ["stop.taskName"] = v => Is(v("method"), "scheduledTask"),
        ["stop.force"] = v => CanForce(v("method")),
        ["stop.restorePath"] = v => Is(v("restore"), "true"),
        ["stop.restoreArguments"] = v => Is(v("restore"), "true"),
        ["stop.restoreTaskName"] = v => Is(v("restore"), "true"),
        ["stop.restoreWindow"] = v => Is(v("restore"), "true"),
        ["run.timeoutSeconds"] = v => Is(v("wait"), "true"),
        ["run.expectedExitCode"] = v => Is(v("wait"), "true") && Is(v("hidden"), "true"),
        ["service.disable"] = v => Is(v("state"), "stopped"),
        ["audio.roles"] = v => Is(v("setDefault"), "true"),
        ["wait.timeoutSeconds"] = v => !string.IsNullOrEmpty(v("untilProcess")) || !string.IsNullOrEmpty(v("untilWindow")),
        ["profile.restoreAudio"] = v => !string.IsNullOrEmpty(v("playbackDevice")) || !string.IsNullOrEmpty(v("microphoneDevice")) ||
                                        !string.IsNullOrEmpty(v("audioVolume")),
    };

    /// <summary>When a setting applies, or null if it always does.</summary>
    public static Func<Func<string, string?>, bool>? AppliesWhen(string scope, string key) =>
        Rules.TryGetValue($"{scope}.{key}", out var rule) ? rule : null;

    // ---- sections: the cards a page's settings are grouped on, in order

    private static readonly Dictionary<string, Section[]> SectionTable = new(StringComparer.OrdinalIgnoreCase)
    {
        ["launch"] = new[]
        {
            new Section("Program", new[] { "name", "path", "arguments", "workingDirectory", "processName", "via", "taskName", "window" }),
            new Section("Starting it", new[] { "skipIfRunning", "restartIfRunning", "restartIfAudioChanged", "waitForStartSeconds", "waitAfterSeconds" }),
            new Section("Closing it", new[] { "closeOnExit", "closeMethod", "closeTaskName", "closeTimeoutSeconds", "forceClose" }),
        },
        ["stop"] = new[]
        {
            new Section("Program", new[] { "name", "process", "processes", "method", "taskName", "timeoutSeconds", "force", "waitForIdleSeconds" }),
            new Section("After the flight", new[] { "restore", "restorePath", "restoreArguments", "restoreTaskName", "restoreWindow" }),
        },
        ["run"] = new[]
        {
            new Section("Command", new[] { "name", "command", "arguments", "workingDirectory", "wait", "hidden", "timeoutSeconds", "expectedExitCode" }),
            new Section("After the flight", new[] { "undoCommand", "undoArguments" }),
        },
        ["schtask"] = new[] { new Section("Scheduled task", new[] { "name", "taskName", "undoTaskName" }) },
        ["service"] = new[] { new Section("Service", new[] { "name", "serviceName", "state", "disable", "restore", "timeoutSeconds" }) },
        ["window"] = new[] { new Section("Windows", new[] { "name", "title", "match", "process", "operation", "waitSeconds" }) },
        ["wait"] = new[] { new Section("Wait", new[] { "name", "seconds", "untilProcess", "untilWindow", "timeoutSeconds" }) },
        ["optionsPreset"] = new[] { new Section("Options preset", new[] { "name", "preset", "presetFile", "operation" }) },
        ["dcsUpdateCheck"] = new[] { new Section("Update check", new[] { "name", "onUpdate", "url" }) },
        ["group"] = new[] { new Section("Group", new[] { "name", "ref" }) },
        ["audio"] = new[]
        {
            new Section("Device", new[] { "name", "device", "flow", "setDefault", "roles", "waitSeconds" }),
            new Section("Volume", new[] { "volume", "mute", "restore" }),
        },
        ["profile"] = new[]
        {
            new Section("Profile", new[] { "name", "description", "when", "dcsArguments", "autoRestore" }),
            new Section("Audio", new[] { "playbackDevice", "microphoneDevice", "audioVolume", "restoreAudio" }),
        },
        ["dcs"] = new[]
        {
            new Section("DCS", new[] { "installPath", "executable", "arguments", "savedGames", "processName", "startTimeoutSeconds", "exitGraceSeconds" }),
        },
        ["general"] = new[]
        {
            new Section("Appearance", new[] { "theme" }),
            new Section("While it runs", new[] { "notifications", "progressWindow" }),
        },
    };

    /// <summary>The card with the settings every step has, shown last.</summary>
    public const string StepSection = "When it runs";

    /// <summary>A page's section titles in order ("" is an untitled card).</summary>
    public static IReadOnlyList<string> SectionTitles(string scope, bool isStep)
    {
        var titles = SectionTable.TryGetValue(scope, out var sections) ? sections.Select(x => x.Title).ToList() : new List<string> { "" };
        if (isStep) titles.Add(StepSection);
        return titles;
    }

    /// <summary>The section a setting sits in.</summary>
    public static string SectionOf(string scope, string key, bool isStep)
    {
        SectionTable.TryGetValue(scope, out var sections);
        if (sections != null)
            foreach (var section in sections)
                if (section.Keys.Contains(key, StringComparer.OrdinalIgnoreCase)) return section.Title;
        if (isStep && key is "description" or "when" or "delaySeconds" or "continueOnError" or "enabled") return StepSection;
        return sections is { Length: > 0 } ? sections[0].Title : "";
    }

    /// <summary>Settings whose label says it all, or whose help doesn't fit on a line.</summary>
    private static readonly HashSet<string> NoDescription = new(StringComparer.OrdinalIgnoreCase) { "name", "description", "arguments", "when" };

    /// <summary>The line shown under a setting: the first sentence of its help.</summary>
    public static string Describe(string scope, string key)
    {
        if (NoDescription.Contains(key)) return "";
        var help = Get(scope, key).Help.Replace("\n", " ");
        var end = help.IndexOf(". ", StringComparison.Ordinal);
        return (end < 0 ? help : help[..(end + 1)]).Trim();
    }

    /// <summary>The unit shown after a number field, if any.</summary>
    public static string? UnitFor(string key) =>
        key.EndsWith("Seconds", StringComparison.Ordinal) ? "seconds"
        : key is "volume" or "audioVolume" ? "%"
        : null;

    /// <summary>A label without the unit in brackets, for fields that show the unit after the box.</summary>
    public static string WithoutUnit(string label) => label.Replace(" (seconds)", "").Replace(" (%)", "");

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
