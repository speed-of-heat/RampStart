# RampStart

A Windows tray app that gets the PC ready for a DCS World flight, launches DCS, and puts everything back afterwards.

It replaces the DCS Updater + `DCSUpdater.bat` combination with one config-driven tool:

| Before | RampStart |
|---|---|
| DCS Updater swaps the options preset | `optionsPreset` **sync** before and after each flight: the newer file wins, and the other is backed up first |
| Batch file starts companions | `launch` actions, skipped if already running |
| Nothing cleans up after DCS exits | Post-flight phase + automatic restore |
| Hard-coded labels and `goto`s | Profiles, reusable groups and conditions in one JSONC file |
| Performance-hurting apps stay running | `stop` actions with optional `restore` after the flight |

## How a session runs

```
Fly ─► pick profile (first whose "when" is true, e.g. Varjo headset present)
    ─► preFlight   stop background apps · apply options preset · start companions
    ─► launch DCS  (or attach if it's already running)
    ─► inFlight    once DCS.exe is up: VoiceAttack, window tidying, focus DCS
    ─► wait        until DCS has been gone for exitGraceSeconds
    ─► postFlight  save options back to the preset, anything else you add
    ─► restore     close companions marked closeOnExit, relaunch what was stopped
```

Teardown always runs: DCS exits normally, a pre-flight step fails, or you pick **End session now**.
Everything to undo is written to `%LOCALAPPDATA%\RampStart\session-journal.json` as it happens.
If the app or PC dies mid-flight, the next start offers **Restore previous session**.

## Using it

* **Tray icon:** grey = idle, amber = pre-flight / launching, green = in flight, blue = restoring.
  Double-click = Fly.
* **Log:** `%LOCALAPPDATA%\RampStart\logs`, kept for 14 days. Your own folders, account and computer
  name are written as environment variables (`%USERPROFILE%`, `%LOCALAPPDATA%`,
  `%USERDOMAIN%\%USERNAME%`, `%COMPUTERNAME%`...), so a log can be shared as it is.
* **Fly & hold (repeat flights):** like Fly, but closing DCS doesn't end the session. Pre-flight stays in
  place, the in-flight steps run again each time DCS starts, and the tray menu offers **Start DCS** for the
  next run. Post-flight and restore only run when you **End session**. Useful for back-to-back runs on a
  fresh DCS each time, e.g. performance testing.
* **Adding apps:** in **Scan running apps**, tick apps, pick a group or phase and whether to *stop* them
  (clean-up, restored afterwards) or *start* them (companion apps), then **Add**. Or drag a program, a
  shortcut (including Start-menu shortcuts to Store apps) or an internet shortcut (e.g. a Steam game)
  from Explorer or the desktop onto a group, phase or step in **Edit config…**.
* **Progress window:** during pre-flight and post-flight a small window in the bottom-right corner
  shows each step as it runs, ticks it off and flags anything that warned or failed. It never takes
  focus and clicks pass straight through it. It hides itself a few seconds after each phase ends
  (longer if something went wrong). Turn it off with `"general": { "progressWindow": false }`.
* **Menu:** Fly (auto profile) · Fly with profile · Prepare & wait for DCS · End session now ·
  Restore previous session · Edit config… · Edit config as text · Reload config · Open log · Start with Windows.
* **Command line**, which talks to the running tray instance (useful for a Stream Deck button):

  ```
  RampStart.exe --fly [profile]    run a session
  RampStart.exe --wait [profile]   pre-flight, then wait for DCS to be started some other way
  RampStart.exe --hold [profile]   like --fly, but closing DCS doesn't end the session (repeat flights)
  RampStart.exe --start-dcs        start DCS while a session is waiting for it
  RampStart.exe --end              end the current session now
  RampStart.exe --restore          restore an unfinished session
  RampStart.exe --exit             close the tray app (refused while a session is running)
  RampStart.exe --validate         check the config
  RampStart.exe --config <path>    use a specific config file
  ```

  The running instance only accepts these from programs running under your own Windows account.

* **Prepare & wait** lets you keep launching from DCS Updater during migration. Point the updater at
  `RampStart.exe --wait` instead of the .bat. Preset sync is newest-wins, so it copes with the updater
  touching `Options.lua` too.

## Config

`rampstart.jsonc` sits next to the exe for a portable install, otherwise in `%APPDATA%\RampStart\`.
On first run it's created from `samples/rampstart.jsonc`, which is a straight translation of `DCSUpdater.bat` v4.9.5.
See [docs/config-reference.md](docs/config-reference.md).

The file is JSON with comments and trailing commas. **Unknown keys are errors**, so a typo is reported with its line number instead of being silently ignored.

**Edit config…** opens a structured editor: settings, groups and profiles in a tree on the left, the
selected item's settings on the right, grouped on cards with a line of description under each. Each
step shows its main settings and anything you've set; the rest are under **More settings**. On/off settings are checkboxes and choices are radio buttons in
plain English, with the default marked; going back to a default removes the line from the file.
Settings that don't apply to a step as it's set up (a close task for a program that's never closed)
stay hidden until they do. Paths have **Browse…** and say whether the file is there. Hover a setting
for help, or click **Help** (F1) for the full reference. Right-click a step › **Test this step now**
(Ctrl+T) runs it on its own and offers to put back what it changed; **Test** and **Enabled** are also
at the top of each step.

RampStart's windows and tray menu are light or dark: **Settings › General › Theme** follows Windows'
app mode by default, or is always light or always dark. You see a new theme as you pick it; Save keeps it. **+ Add** adds a step, group or profile; right-click in the tree to duplicate, disable,
move, rename or delete; drag steps to reorder them or move them between groups and phases. It edits
the file's text in place, so your comments and layout are kept. It checks the config as you go and
won't save one RampStart couldn't load; the old file is backed up first. Ctrl+Z / Ctrl+Y undo and
redo, Ctrl+S saves. **Edit config as text** still opens the file in your editor.

## Extending

Add a new action or condition type by writing one class:

```csharp
[RampType("powerPlan")]
public sealed class PowerPlanAction : ActionBase
{
    public string Plan { get; set; } = "";
    protected override string Summary => $"power plan {Plan}";
    public override Task ExecuteAsync(ActionContext ctx) { /* ... */ return Task.CompletedTask; }
    public override IEnumerable<string> Validate(RampConfig cfg)
    {
        if (string.IsNullOrWhiteSpace(Plan)) yield return "needs \"plan\"";
    }
}
```

Public settable properties become config keys. Put the class in `RampStart.Core`: RampStart deliberately doesn't load code from separate DLLs.
Add something to `ctx.Journal` if the action needs undoing after the flight.

## Build and install

Requirements: Windows 10/11 and the .NET 8 SDK (or newer; the app rolls forward).

```powershell
git pull
.\scripts\Publish-RampStart.ps1
```

Run it from a normal (non-admin) PowerShell window: it refuses to run as administrator, because nothing in it needs admin rights. It builds a single `RampStart.exe` into `%LOCALAPPDATA%\Programs\RampStart`, stopping and restarting a running copy first. It won't stop a running session. It also keeps **Start with Windows** pointing at the installed exe. Re-run it to update. Config and logs live elsewhere and are left alone.

For a plain development build, run `dotnet build -c Release`.

## Elevation

RampStart never needs admin rights, and everything it starts inherits whatever rights it has. If it is started as administrator (from an admin PowerShell window, say, or by an elevated Stream Deck), it says so at startup and offers to restart itself as a normal user. If you choose to continue, the tray icon carries a yellow warning triangle, the tooltip shows **[ADMIN]** and the menu shows a warning for as long as it runs.

Windows won't let an unelevated app close or kill an elevated one: WM_CLOSE is dropped (UIPI) and Kill is denied. RampStart logs a warning when that happens.

For elevated apps (VoiceAttack, MOZA Cockpit, Varjo Base), use scheduled tasks set to "Run with highest privileges":

* start: `"via": "scheduledTask", "taskName": "..."`
* stop/close: `"method"` / `"closeMethod": "scheduledTask"` with a kill task

Create the kill tasks from an elevated PowerShell, signed in as the account you fly with:

```powershell
.\scripts\New-RampStartKillTask.ps1 -TaskName KillMozaCockpit -ProcessName "MOZA Cockpit.exe"
.\scripts\New-RampStartKillTask.ps1 -TaskName KillVarjoBase  -ProcessName VarjoBase.exe
.\scripts\New-RampStartKillTask.ps1 -TaskName KillVoiceAttack -ProcessName VoiceAttack.exe
```

Each task closes only that account's copies of the app. RampStart likewise only waits on, closes and restarts programs in your own Windows session.

A `service` action needs RampStart itself to run elevated.

## Relationship to DCS-PreFlight

[DCS-PreFlight](https://github.com/SYNTAX-DCS/DCS-PreFlight) scans for VRAM/RAM hogs, records flights and suggests settings.
It has no licence that allows modified redistribution, so RampStart doesn't reuse its code.
The two tools fit together: add it as a `launch` action if you want its scan or recording alongside.

## Roadmap

- [x] GUI config editor (profiles/actions list, add/remove/reorder, live validation)
- [ ] Config editor, round 2
  - conditions ("Only when") built from fields and pickers instead of typed JSON
  - lists (processes) edited as lists, not JSON (roles: done, as checkboxes)
  - ~~on/off settings as checkboxes, choices as radio buttons in plain English, settings that don't apply
    hidden, Browse and a found/not found check on paths~~ (done)
  - ~~themes: light, dark, or follow Windows~~ (done: Settings › General › Theme)
  - ~~a cleaner look: grouped sections, a description under each setting, icons in the tree, a flat toolbar~~ (done)
  - ~~show problems next to the field they belong to~~ (done: red field labels, click the status line to jump there)
  - new steps start with their required fields filled from a picker (e.g. a running app for "stop")
  - ~~a test button per step~~ (done: right-click › Test this step now, Ctrl+T)
  - ~~Scan: add a running app to any group or phase, as a start or a stop step~~ (done)
  - ~~drag an .exe or a shortcut onto a group or phase in the editor to add a start step~~ (done)
- [ ] Hardware-neutral profiles, for sharing RampStart beyond one setup
  - Flat: head tracking is optional and varies (Tobii, OpenTrack, TrackIR, none); today's Flat profile assumes Tobii
  - VR: the headset software varies (Varjo Base, SteamVR, Meta/Oculus, Pimax Play, Virtual Desktop…); today's VR profile assumes Varjo
  - a "what do you use?" setup step in the editor that fills in the right launch/stop/condition steps
    per tool from built-in templates, alongside the existing headset and audio device pickers
  - make the sample config neutral, with the Varjo/Tobii versions as worked examples
- [x] Scan view: running apps by VRAM/RAM/CPU; add them to any group or phase as a `stop` (clean-up) or `launch` (companion) step
- [x] DCS update check before launch (notify or ask; never auto-updates) and from the tray menu
- [x] Built-in audio default-device action (drop the nircmd dependency)
- [x] Service steps without admin rights: "Set up admin tasks…" creates fixed sc.exe tasks per service (one UAC prompt)
- [ ] Scheduled tasks for elevated apps, created for you
  - when a step targets an app that runs elevated (spotted by Scan or the editor: its token can't be read
    without admin), offer to create the start and stop tasks RampStart needs, instead of making them by hand
  - one UAC prompt at setup time only; RampStart itself stays non-elevated. A "Create tasks…" button starts a
    one-shot elevated copy (RampStart.exe --create-tasks …) that only creates or removes RampStart\ tasks of
    the two fixed shapes, checks every argument, and exits; no long-lived elevated helper to talk to
  - the same route could make service steps work without running RampStart as admin
  - tasks in a RampStart\ folder in Task Scheduler, run as the current user, "highest privileges", and
    the stop task filtered to the user's own processes (as with today's kill tasks)
  - fill in via/taskName, closeMethod/closeTaskName (launch) or method/taskName (stop) on the step
  - warn when the app's exe is in a folder the user can write to: an elevated task pointing there is a
    way for anything running as the user to get admin; and offer to remove the tasks again
- [ ] Power plan / timer resolution / Process Lasso profile actions
- [ ] Per-session summary: what was stopped, started, restored, and how long it took
- [ ] JSON schema for editor autocomplete
- [ ] Release pipeline, for sharing RampStart: separate build from install
  - GitHub Actions builds on version tags (1.0.0, 1.0.1…) and publishes GitHub Releases with checksums
  - per-user installer with no admin needed (Velopack): Start menu and uninstall entries
  - update checks that only notify, and never update during a session
  - protect version tags with a GitHub ruleset, so only the owner can cut a release
  - decide on code signing (unsigned installers show a SmartScreen warning)
  - keep `scripts/Publish-RampStart.ps1` as the quick dev install

## Licence

MIT
