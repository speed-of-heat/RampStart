# Config reference

Keys are camelCase. Enum values are case-insensitive. Paths expand `%ENV%` variables, `{dcsInstall}` and `{savedGames}`.

## Top level

| Key | Meaning |
|---|---|
| `dcs` | Where DCS lives and how to launch it |
| `general` | App behaviour |
| `groups` | Named action lists, reused with `{ "type": "group", "ref": "name" }` |
| `profiles` | Tried in order. **Fly** uses the first one whose `when` is true or absent |

### `dcs`

| Key | Default | |
|---|---|---|
| `installPath` | `C:\Program Files\Eagle Dynamics\DCS World` | |
| `executable` | `bin\DCS.exe` | Relative to `installPath` unless absolute. If missing, the `bin\` ↔ `bin-mt\` equivalent is tried |
| `arguments` | `""` | For example `-w DCS.openbeta` to pick the Saved Games folder |
| `savedGames` | `%USERPROFILE%\Saved Games\DCS` | Used by `optionsPreset` and `{savedGames}` |
| `processName` | `DCS` | |
| `startTimeoutSeconds` | 120 | |
| `exitGraceSeconds` | 10 | DCS must be gone this long before the flight counts as over |

### `general`

| Key | Default | |
|---|---|---|
| `notifications` | true | Tray balloons. Warnings always show |
| `progressWindow` | true | Small always-on-top window listing pre-flight and post-flight steps as they run. Never takes focus; clicks pass through |
| `theme` | system | `system` (follow Windows' light/dark app mode), `light` or `dark`, for RampStart's windows and tray menu |

### Profile

| Key | |
|---|---|
| `name`, `description` | |
| `when` | Condition, explained below. In **Edit config…** you can pick your headset from the USB devices plugged in now (it has to be powered on to be listed) |
| `dcsArguments` | Appended to `dcs.arguments` |
| `playbackDevice`, `microphoneDevice` | Made the Windows default (all three roles) at the end of preFlight, waiting up to 30 s for the device to appear. Names as for the `audio` step; in **Edit config…** you pick them from the devices connected now (power the headset on first, or its devices won't be listed) |
| `audioVolume` | 0–100 for both devices; unset keeps the current volume |
| `restoreAudio` | Default true: the previous default devices and volume come back after the flight |
| `preFlight`, `inFlight`, `postFlight` | Action lists |
| `autoRestore` | Default true. If false, undo items are kept for **Restore previous session** |

## Common action keys

Every action takes these keys:

| Key | Default | |
|---|---|---|
| `type` | required | |
| `name` | | Label in logs |
| `enabled` | true | |
| `when` | | Run only if the condition is true |
| `delaySeconds` | 0 | Pause before running |
| `continueOnError` | true | If false, a failure ends the phase. In preFlight that ends the session, and teardown still runs |

## Actions

### `launch` – start a program
`path`, `arguments`, `workingDirectory`, `processName` (defaults to the exe name),
`via`: `direct` | `scheduledTask` (+`taskName`) | `shell` (for `shell:appsFolder\…` targets),
`window`: `normal` | `minimized` | `hidden`,
`skipIfRunning` (true), `restartIfRunning`, `restartIfAudioChanged` (restart only if it's been running since before this session switched a default sound device – e.g. VoiceAttack), `waitForStartSeconds`, `waitAfterSeconds`,
`closeOnExit`: `never` | `ifStarted` | `always`,
`closeMethod`: `graceful` | `kill` | `scheduledTask` (+`closeTaskName`) | `sessionEnd` (see `stop`), `closeTimeoutSeconds` (10), `forceClose`.

#### Apps that must run as administrator
Some apps have to run as administrator (VoiceAttack, for example), and RampStart doesn't. In **Edit config…**, select the app's start step, fill in **Program**, and click **Set up admin tasks…**: after one UAC prompt RampStart creates `app-NAME-start` (runs the program as you, with highest privileges, on your desktop, at normal priority) and `app-NAME-stop` (`taskkill` of your copies) in Task Scheduler › RampStart, and points the step at them (`via`/`taskName`, `closeMethod`/`closeTaskName`). Their permissions are set explicitly, and RampStart checks each against the step's Program before running it. If your account can write to the program's folder, the editor warns first: anything running as you could then replace the program and get admin rights through the task (true of a hand-made task too).

### `stop` – stop a program, optionally restoring it later
`process` or `processes: []`,
`method`: `graceful` (WM_CLOSE to its windows) | `kill` | `scheduledTask` (+`taskName`) | `sessionEnd`,
`sessionEnd` asks the program to close the way Windows does at sign-out or before an update (through the Restart Manager), so it saves its whole state through its own shutdown. For Chromium browsers (Edge, Chrome) that keeps every window and tab, where `graceful` closes windows one at a time and only the last one is remembered. Pair it with `"restoreArguments": "--restore-last-session"` so they all come back. As at sign-out, pages don't get to ask "leave this page?".
`timeoutSeconds` (10), `force` (kill if graceful times out; default false),
`waitForIdleSeconds` (0, up to 600): first wait up to this long for the program to stop writing (under 64 KB/s for 3 s), for example a sync engine finishing an upload. If it's still busy at the end it's left running and the log says so,
`restore`, `restorePath`, `restoreArguments`, `restoreTaskName`,
`restoreWindow`: `minimized` (default), `hidden` (for tray apps such as Command Palette) or `normal`. Some apps ignore the start-up window style, so RampStart also minimises or hides the app's window for up to 15 s after relaunch.
With `restore: true`, the exe path and command line are captured before stopping and used to relaunch it after the flight.

### `run` – run a command
`command`, `arguments`, `workingDirectory`, `wait` (true), `hidden` (true), `timeoutSeconds` (60), `expectedExitCode`,
`undoCommand` / `undoArguments`: what to run after the flight to reverse it. This is recorded for the restore step, so it also runs after a crash. `undoCommand` defaults to `command`.

### `schtask` – run a scheduled task
`taskName`, `undoTaskName`: a task to run after the flight to reverse it. This is recorded for the restore step, so it also runs after a crash.

### `window` – minimise, close, focus, restore or hide windows
`title`, `match`: `contains` | `exact` | `startsWith` | `regex`, `process`,
`operation`: `minimize` | `close` | `focus` | `restore` | `hide`, `waitSeconds`.

### `wait`
`seconds`, or `untilProcess` / `untilWindow` with `timeoutSeconds` (60).

### `service` – stop or start a Windows service
`serviceName` (the short name, e.g. `WSearch`, `wuauserv`), `state`: `stopped` | `running`,
`disable` (false): while it's stopped, also set it to Disabled so nothing starts it again (Windows Update is started on demand by other parts of Windows),
`restore` (true): afterwards put back its running state and start type, `timeoutSeconds` (30).

Changing services needs admin rights, and RampStart doesn't run as administrator. In **Edit config…**, select the step and click **Set up admin tasks…**: after one UAC prompt, RampStart creates four tasks in Task Scheduler › RampStart (`svc-NAME-stop`, `-start`, `-disable`, `-reset`). Each runs one fixed `System32\sc.exe` command for that service, as you, with highest privileges, and RampStart runs them instead of needing admin rights itself. Nothing in them comes from a file you can edit, so they can't be used to run anything else. **Remove admin tasks** deletes them. The tasks' permissions are set explicitly (Administrators and SYSTEM full control; your account read and run only), and before running one RampStart reads its definition and refuses it unless it is still the single `sc.exe` command it created. If a restore ever fails to put a disabled service back, RampStart retries the next time it starts with no session to restore. If RampStart is running as administrator anyway, it changes the service directly.

### `optionsPreset`
`preset` (any folder name under `Saved Games\…\Config\Presets`, e.g. `preset-vr`) or `presetFile`,
`operation`: `sync` (default) | `apply` (preset → live) | `save` (live → preset).
`sync` remembers which preset the live file came from. Against the same preset the newer file wins. If the live file came from a different preset, this preset is applied, so profiles with different presets never overwrite each other.
Use `sync` in both preFlight and postFlight so changes made in game, via DCS Updater or in the preset file all carry through.
The file being overwritten is backed up to `%LOCALAPPDATA%\RampStart\backups` first (backups are kept for 14 days, but the newest 3 of each kind are always kept). Nothing is copied if the files already match.

### `dcsUpdateCheck`
Compares the installed version (`autoupdate.cfg` in `dcs.installPath`) with the latest stable version on updates.digitalcombatsimulator.com. It never updates by itself.
`onUpdate`: `ask` (default) shows Fly anyway / Update DCS now / Cancel flight. "Update DCS now" ends the session, so teardown still runs, and opens the DCS updater, where you confirm. `notify` shows a notification and carries on.
`url`: the page to read. Must be `https://` (plain http, and redirects to http, are refused) and the response is capped at 1 MB. Only the `release` branch is covered. On any other branch, or if the page can't be reached, it logs a warning and the flight continues.
Put it first in `preFlight`, so cancelling leaves nothing to undo.

### `audio` – default sound device and volume
Replaces nircmd's `setdefaultsounddevice` and `setsysvolume`.
`device`: the name shown in Sound settings (`Speakers`), the full name (`Speakers (Varjo Headset)`) or hardware + name (`Varjo Headset Speakers`); `*` and `?` wildcards. If nothing matches, the error lists your active devices. In **Edit config…** the Device field lists the devices connected now, so you can pick yours (that also fills in `flow`).
`flow`: `playback` | `microphone`, only needed if the name matches one of each.
`setDefault` (true): make it the default for each of `roles` (`console`, `multimedia`, `communications`; all three by default, like nircmd 0, 1 and 2).
`volume`: 0–100. `mute`: true | false. Unset leaves them as they are.
`restore` (false): afterwards, put back the previous default devices and volume. If the old device has gone, Windows picks one itself.

### `group`
`ref`.

## Conditions

| Type | Keys |
|---|---|
| `device` | `instanceId`: wildcard against present PnP device IDs, e.g. `*VID_2F9A&PID_0200*` |
| `process` | `name` |
| `fileExists` | `path` |
| `not` | `condition` |
| `all`, `any` | `conditions: []` |

## Adding apps from the scan

Use **Tray → Scan running apps…** to list what's running in your session, with helper apps grouped under the app they belong to (▸ to expand; ← and → work too). Each app's figures include its helpers. An app counts as a helper if its owner started it and it's installed in the owner's folder, if it's an embedded runtime such as WebView2 or Qt WebEngine, or if it's installed in a subfolder of the owner's folder. Embedded runtimes are filed under the app that started them, so each app gets its own WebView2 processes; ones started by Windows components show as a row of their own. Helper rows can't be ticked: closing the main app closes them. Apps are listed by their description, as in Task Manager ("Outlook Background"), with the process name (`olkBg`) in the next column; the process name is what goes in the config. The list shows each app with VRAM, RAM, CPU, whether it runs as admin, and whether your config already handles it. Ticked apps are inserted at the top of the `performanceCleanup` group as `{ "type": "stop", "process": "…", "restore": true }`.

The rest of the file is left untouched, comments included. The edited file is checked before it's saved, and the old one is backed up to `%LOCALAPPDATA%\RampStart\backups`. Apps that run as admin aren't added, because they need a kill task (see `scripts\New-RampStartKillTask.ps1`).

Rows marked **✓ cleanup** have a one-line `stop` rule in `performanceCleanup`, the kind the scan writes. Tick them and click **Remove from performanceCleanup** to stop managing them: only those lines are removed, and the file is checked and backed up the same way. Apps handled any other way, such as companions, multi-line rules or other groups, show a plain ✓. Edit those in the config file.
