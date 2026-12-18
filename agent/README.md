# GameTracker Agent (Windows)

The program that runs on your gaming PC. It finds your installed games, backs up their save
files to your GameTracker server, and answers the web app's requests while it is online.
`PLAN.md` holds the design and the owner's decisions. `SPIKE.md` records what Ludusavi 0.31
really does. `SAVE_DETECTION.md` explains how a scan decides a game has saves, and
tracks the OPEN problem of many installed games showing none (start there for that work).

This is **AG-3**: the core library, a command-line host (`gt-agent`), and the window with its
tray icon (`GameTrackerAgent.exe`). Both hosts run the same core; neither has rules of its own.
**AG-5** adds restore: from the web app (it asks "are you sure?" and your password), from
`gt-agent restore`, and from the window's *Restore…*. See "Restoring" below.

## Layout

| Path | What it is |
|---|---|
| `src/GameTracker.Agent.Core` | Everything that is not a user interface: the server client (`Api/`), pairing, the launcher scanners (`Games/`), Ludusavi (`Ludusavi/`), packing and upload (`Backup/`), the agent's files (`Storage/`), `AgentService` (scan, backup, heartbeat, commands), and `Automation/` (`BackupAutomation`: the scheduled and after-exit passes, the schedule's bookkeeping, process polling and the backoff; it calls the service's one backup loop) |
| `src/GameTracker.Agent.Cli` | `gt-agent`, a thin host over `AgentService` |
| `src/GameTracker.Agent.Window` | `GameTrackerAgent.exe`: the WPF window and tray icon, a host over `AgentRuntime` (Windows only; it also BUILDS on Linux). Also Windows' uninstaller: `--uninstall [--quiet] [--remove-data]` |
| `src/GameTracker.Agent.Setup` | AG-6 part 2: `GameTrackerAgentSetup.exe`, the installer (published as `/download/gametracker-agent.exe`). A thin host over `Core/Install` |
| `src/GameTracker.Agent.Core/Install` | AG-6 part 2: `Installer` (the rules), `IInstallSystem` and `WindowsInstallSystem` (HKCU, the Start Menu, the process table) |
| `src/GameTracker.Agent.Core/Updates` | AG-6 part 2: `UpdateCheck`, which reads the server's `gametracker-agent.json` and only ever SAYS a newer version exists |
| `tests/GameTracker.Agent.Tests` | xunit tests. No network, no registry, no Ludusavi |
| `ludusavi.json` | The ONE Ludusavi pin: version, release zip URL, zip SHA-256 and exe SHA-256, and the manifest pin (commit, URL, SHA-256). Embedded in the agent, and read by CI |
| `src/GameTracker.Agent.Core/Automation` | AG-6: the backup schedule (`BackupSchedule`), and the after-exit detector with the process lister it reads |
| `src/GameTracker.Agent.Core/Restore` | AG-5: the outer-archive unpacker, the allow-list built from the pinned manifest, Windows path rules, and `RestoreGuard`, which checks Ludusavi's restore preview |
| `manifest-rules.json` | The ONE set of rules for which manifest save locations a restore may never write to. The agent embeds it; `ci/audit-manifest.js` reports what it drops from the pinned manifest |
| `ci/check-backup.js` | CI only: opens a stored backup and checks what it holds |
| `ci/tamper-backup.js`, `ci/zip.js` | CI only: makes a tampered copy of a stored backup for the refusal test |
| `ci/audit-manifest.js` | CI only: the manifest audit (a report, not a gate) |

## Using the CLI

```text
gt-agent pair --server https://games.example.com --user alice [--name "Gaming PC"]
gt-agent add-folder "D:\Games"                       # each sub-folder is a game
gt-agent add-custom "My Game" "C:\Users\me\Saved Games\My Game"
gt-agent scan                                        # find games and saves; report them
gt-agent links                                       # saves found but not matched, and your links
gt-agent link "folder:GTAVEnhanced" "Grand Theft Auto V"   # those saves are this game's (next scan)
gt-agent unlink "folder:GTAVEnhanced"
gt-agent status                                      # pairing, version (and a newer one), last scan, each game
gt-agent backup "steam:570"                          # one game, by the key `status` shows
gt-agent restore 42 [--yes]                          # restore backup 42 (asks first unless --yes)
gt-agent config --schedule 6 --after-exit on         # automatic backups (no options: show them)
gt-agent run                                         # stay connected (heartbeat, commands, automatic backups)
gt-agent forget                                      # delete the token here
```

- **Password.** `pair` asks for it. It is used for the sign-in and the pairing call, and never
  stored. `GT_AGENT_PASSWORD` is for CI and automation only: the agent clears it from its own
  environment as soon as it is read, so Ludusavi never inherits it.
- **Exit codes.** 0 means OK, 1 failed, 2 a usage error, 3 not paired or the token was revoked.
- **Linking saves by hand (AG-7).** A game is matched to Ludusavi's saves by name, so a game
  folder named differently from the game (`GTAVEnhanced`, `CONTROL Resonant (2006)`) gets
  none. `links` lists the saves the last scan found that no game took; `link <game-key>
  <title>` says they are that game's, and the next scan uses exactly that title. The rules
  (`Games/GameLinks.cs`): a title must be one the last scan found saves for, it may be linked
  to ONE game, a custom game is never linked, and a link beats a name match, so linked saves
  are never also another game's. Links are kept in `settings.json`; unlinking keeps the
  game's backups on the server.
- **Data folder.** Default `%LOCALAPPDATA%\GameTracker Agent`; override with `--data-dir`. It is
  never the roaming profile: with roaming profiles the DPAPI token would decrypt on every PC
  the user signs in to, and the backup copies would sync to the profile server. It holds:
  - `settings.json` (no secrets) and `state.json`;
  - `token.bin`, the agent token, DPAPI-protected for the current Windows user;
  - Ludusavi's config, the pinned manifest, and its local copy of the latest backup;
  - `agent.log`, everything the Activity tab shows, timestamped. At most 1 MB: then it moves to
    `agent.log.1` (replacing the older one) and a new file starts. Anything that looks like a
    token (`gt_pat_…`, `Bearer …`) is masked before it is written; the password never reaches
    the log. `gt-agent` writes it too, except for `status`.

## The window

`GameTrackerAgent.exe` (`--minimized` starts it in the tray, as *Start with Windows* does;
`--data-dir`, `--ludusavi` and `--ludusavi-unpinned` mean what they do for `gt-agent`).

- **Top bar:** the connection state and the button that fixes it (*Pair this computer*,
  *Try again*, *Pair again*); server, account, computer, last heartbeat and latency, versions.
- **Overview, Games, Activity, Settings.** Overview counts what the heartbeat sends the web
  app, so both show the same numbers, says when the next scan is due (every 6 hours), and
  shows why the last scan could not check saves. Games backs up the selected games (Ctrl or
  Shift to select several), or every game that is not up to date, one after another, and opens
  a game's save folder in Explorer (local folders only, never a network path). Settings pairs
  and forgets (the button reads *Pairing…* meanwhile), picks the accent colour (the web app's
  six presets, saved in `settings.json`), edits the game folders and custom games, links saves
  found but not matched to a game (*Saves found but not matched*, AG-7), and sets
  *Start with Windows* (the current user's `Run` key, no administrator rights).
- **Tray:** green dot (connected), amber triangle (connecting, the server unreachable, or a
  backup failed last time) or red cross (not paired, or unpaired on the web): a shape as well
  as a colour, drawn at 16, 20, 24 and 32 px. The menu starts with a status line. Closing the
  window hides it there, and says so once ever. Quit asks first while an upload is running.
- **Where the words come from:** `Presentation/StatusText.cs` in Core, so the tray and the
  window cannot describe one state two ways, and the wording is unit-tested on Linux.
- **Colours:** the accent's shades are computed in `Presentation/Palette.cs` (Core) and
  unit-tested for contrast: text on an accent fill at least 4.5:1, the focus ring, input,
  checkbox and scrollbar borders at least 3:1 on every surface. The selected row's border is
  grey, so it never looks like the focus ring.
- **High contrast:** in Windows' high-contrast mode the window draws with the system's
  colours (`Themes/Colors.HighContrast.xaml`), not the dark theme, and it follows the system
  when high contrast is turned on or off, or its colours change, while it runs. Errors are
  drawn in the window text colour, never HotTrack (the link colour).
- **One agent per data folder.** The window and every `gt-agent` command except `status`
  hold an exclusive lock file, `agent.lock`, released by Windows when the process ends.
  A second window brings the first one forward; a `gt-agent` beside the window is refused
  with a message saying why.

## Rules the code keeps

- **The server address.**
  - It must be `https://`. Plain `http://` is allowed only to this computer itself, because the
    agent token never expires and is sent on every request.
  - Redirects are not followed.
- **Ludusavi.**
  - It runs only after its SHA-256 matches the pin in `ludusavi.json`.
  - It always runs with the agent's own `--config` and with stdin closed.
  - Its arguments are passed as a list, and game titles come after `--`.
  - It never downloads its manifest (`--no-manifest-update` on every call). The agent puts
    the PINNED manifest where Ludusavi looks (`<config>/manifest.yaml`), checking its SHA-256
    before Ludusavi may read it. It copies it from the one the installer shipped
    (`ludusavi-manifest.yaml` next to `ludusavi.exe`), and downloads it from the pin's URL
    only when that copy is missing or does not match (a development build, a damaged
    install). A copy that no longer matches is replaced, and a fallback from the installed
    copy to the download is written to the agent's log. The installed copy is looked for next
    to the `ludusavi.exe` in use, so `--ludusavi <elsewhere>` (development) downloads instead. Until `ludusavi.json` holds a real pin, the agent refuses to use any manifest:
    scans report the games without saves and say why, and backups fail.
  - The pin covers the PRIMARY manifest only. Ludusavi also merges a SECONDARY manifest, a
    `.ludusavi.yaml` in a game's own folder (`<steam>/steamapps/common/*/` and `<root>/*/`),
    whatever its flags say, and any program that can write a game folder could plant one.
    So before every Ludusavi run the agent looks for them in exactly those folders and, if
    one exists, refuses to run Ludusavi at all and names the file (`UntrustedManifest`): a
    scan keeps what the last good scan knew about each game's saves, and a backup fails.
    Delete the file (or the game's folder from Settings) and scan again.
  - The checked manifest is held open, readable but not writable, for the whole Ludusavi
    run, so it cannot be swapped between the check and the read. A download that stalls
    ends after 10 minutes as a game-list failure.
  - When Ludusavi is missing or fails, a scan still reports the launcher games, with
    `hasSaves: false`, and the error shows in `status`, Overview and Activity.
  - `--ludusavi-unpinned` skips the hash check. It exists for development only.
- **Custom save folders.**
  - They are written as escaped globs, because Ludusavi reads custom paths as globs and
    `Game [GOTY]` would otherwise match `Game G`.
  - Every YAML value is double-quoted and escaped.
  - Registry saves are not backed up (PLAN R5).
- **What is uploaded.** Exactly two files: Ludusavi's `mapping.yaml` and its zip for the game,
  packed deterministically. An unchanged game is not uploaded again. A game whose local
  backup differs from the last one uploaded counts as changed until it is uploaded. If an
  upload's `complete` answer was lost, the next attempt first looks the hash up in
  `GET /api/v2/agent/backups` and does not upload it twice.
- **Cancelled requests.** When the web app cancels a request, or deletes the backup a
  restore names, the result report gets a 404. The agent logs that the web app cancelled it;
  it is not a failure.
- **Privacy.** Each backup records `sourceRoot`, the Windows profile folder it came from
  (for example `C:\Users\<name>`), because a restore to another PC must re-map it (SPIKE
  finding 6). The server shows it only to the backup's owner.
- **Save folders.** A drive, the whole profile, or a system folder is refused as a game or
  save folder. A Steam library on a network path is skipped.

## Restoring (AG-5)

Ludusavi does not confine a restore: a tampered backup could write anywhere (SPIKE finding 7).
So the agent decides what may be written, before anything is:

1. It finds the backup in its own list (`GET /api/v2/agent/backups`) and checks it is the
   game's. It downloads it into a folder only the current user can open, under
   `work\restores\`, and checks the server's SHA-256 and size.
2. It unpacks the outer archive itself: exactly `mapping.yaml` plus one `backup-*.zip`, plain
   names, no `registry.yaml`, sizes capped. The mapping must name the game.
3. It builds the game's allow-list from the pinned manifest: the game's save locations on
   Windows, with `<home>`, `<winAppData>`, `<base>` and the rest resolved on this PC, and the
   game's custom folders. Entries `manifest-rules.json` matches are dropped first, among them
   every `C:\Users\Public` and `C:\ProgramData` path: a game that keeps its saves there backs
   up, but the agent will not restore it.
4. It runs `ludusavi restore --preview` with a config of its own for this restore. Every file
   Ludusavi would write must be inside the allow-list, after junctions and symlinks are
   followed; a link that leads nowhere is refused. Executables, device names, alternate data
   streams, short names, registry entries, a save zip whose entries are not the size they
   claim, and files of another game all refuse the WHOLE backup (`unsafe_archive`). Nothing
   is written.
5. It backs up the current saves first (`before_restore`). Unchanged saves are skipped only
   while their last backup is still on the server. If that fails, nothing is restored.
6. It tells the server the restore is starting (`POST .../commands/{id}/start`). A request the
   web app cancelled before this point is left alone.
7. It checks the targets again, links resolved, and refuses if any changed (a folder swapped
   for a junction meanwhile). Then it runs `ludusavi restore --force` with the SAME config and
   staging folder as the preview.

A backup made under another Windows profile is redirected to this one. Restoring while the
game runs can fail on locked files; the agent reports `restore_failed`, so close the game first.
The error codes the web app shows are `hash_mismatch`, `download_failed`, `unsafe_archive`,
`backup_failed` (the safety backup), `unknown_game`, `ludusavi_missing` and `restore_failed`.

## Automatic backups (AG-6)

While the agent runs (the window, or `gt-agent run`), it backs up on its own:

- **On a schedule.** Off, or every 1, 6, 12 or 24 hours; daily by default. Each pass backs up
  every game with saves that is not running, trigger `scheduled`. Saves that equal the last
  upload are skipped, but only while that upload is still on the server: the pass fetches the
  server's list of backups ONCE (not once per game). That list holds only the owner's newest
  500, across all computers: when it comes back full, a backup missing from it is checked in
  that game's own list before anything is uploaded, so a rarely played game is not sent again
  on every pass. A backup really gone is uploaded again. When a pass ends is kept in
  `state.json`, so a restart does not run another at once. A newly paired computer runs its
  first pass after its first scan. An agent upgraded from a version without schedules (it has
  scanned or backed up before) starts the period at its first start instead, so the upgrade
  does not back up every game at once. The same rule cannot tell an install that scanned
  BEFORE it was paired (a game folder added first) from an upgrade, so its first scheduled pass
  comes one period later too; a manual "Back up" covers the meantime.
- **Storage.** The first pass after pairing backs up every game with saves and can fill the
  account's quota (5 GB by default). Once it is full, new backups are refused, including the
  safety backup a restore takes first, so restores fail until space is freed (delete or unpin
  old backups on the web, or ask the admin for a larger quota). If the clock goes back past the last pass, the period
  starts again from now, and that is written to `state.json` too.
- **After a game is closed.** On by default. At each heartbeat (every 30 s) the agent lists the
  executable paths of the programs in the signed-in user's own Windows session (by
  `QueryFullProcessImageNameW`, never by reading a program's memory or its command line). A
  game is running while a program inside its install folder is. About two minutes after the
  last one closes, that game is backed up once, trigger `after_exit`. Starting it again inside
  those two minutes waits for the next exit. Custom games are not watched (their folder is the
  saves', not the game's), and neither is a folder too broad to be one game (a drive or one
  level under it). The programs are listed while either kind of automatic backup is on, because
  the schedule skips running games too; with both off, nothing is listed. An exit seen while the
  server cannot be reached is backed up once it answers. A program whose path Windows will not
  give (a protected or anti-cheat process) is never seen at all: its game is never "running",
  so it is not backed up after it closes, and the scheduled pass may back it up while it is
  being played.
- **Never in the way.** An automatic pass never waits for a backup, scan or restore in
  progress: it does nothing then and asks again at the next heartbeat (a closed game stays due).
  It gives way, between two games, to a request from the web app or a click in the window, and
  goes on later; a pass that did not finish is not recorded, so it stays due. A 429 or an
  unreachable server stops the pass at once, leaves that game as it was (not "failed"), and
  nothing automatic is tried again for 5 minutes, doubling with each pass stopped in a row up
  to an hour; the server's `Retry-After` is the minimum, and a pass that completes starts the
  doubling over. One game failing for itself is recorded on that game and the pass goes on.
- **A cut-short scheduled pass goes on where it stopped.** The games it already went through
  in this period (uploaded, unchanged, or failed for themselves) are not tried again by the next
  attempt; the game it stopped on is. So an account whose checks keep hitting the server's
  budget still reaches every game, a part at a time, instead of starting from the first game on
  every attempt. A game counts as done for ONE schedule period from when it was handled, never
  longer (passes cut short again and again record no period, so a game handled seven hours
  into a 6-hour schedule is due again), and never when that time is later than the clock (a
  clock put back). A new period, a new schedule, or turning the schedule off starts from the
  first game again. This is kept in memory only, like the backoff: a restart starts the
  period's pass over.

Change them in the window's Settings (*Automatic backups*), or with `gt-agent config` when the
window is not running (`config` with options needs the agent's lock, which the running window
holds; `gt-agent config` with no options only shows them). They are kept in `settings.json` as
`backupSchedule` (`"off"`, `"1"`, `"6"`, `"12"`, `"24"`) and `afterExitBackups` (`true`/`false`;
the text `"on"`/`"off"` is read too); a damaged or unknown value reads as the default, and never
makes the rest of the file unreadable.

## Installing and updating (AG-6 part 2)

The owner chose an installer and **no auto-update** (agent/PLAN.md, "As built: AG-6 part 2").

- **Install.** Download it from the web app's **Computers** page (or
  `https://<server>/download/gametracker-agent.exe`) and run it. It installs for the current
  Windows user without administrator rights, into `%LOCALAPPDATA%\Programs\GameTracker
  Agent`, with a Start Menu shortcut and an "Installed apps" entry. It is not code-signed, so
  Windows SmartScreen may stop it: **More info**, then **Run anyway**.
- **Update.** When the server has a newer version, the window shows "Version X is available"
  with a **Download** button (it opens your browser), and `gt-agent status` prints the same.
  Quit the agent (tray icon, **Quit**), run the new installer. The pairing, settings and log
  are kept: they live in the data folder, which the installer never writes.
- **Refusals.** The installer refuses an OLDER version than the one installed (exit 10) and
  refuses to run while the agent runs (exit 11): it asks you to quit it, it never kills it.
- **Uninstall.** From Windows' "Installed apps", or `GameTrackerAgent.exe --uninstall`. It asks
  whether to delete the data folder too (default: keep it). `--quiet` asks nothing and keeps
  the data unless `--remove-data` is given. Backups on the server are never touched.
- **Exit codes** of `GameTrackerAgentSetup.exe [--quiet]`: 0 installed, 1 failed, 2 usage,
  3 no payload, 10 a newer version is installed, 11 the agent is running, 12 a damaged
  payload, 13 cancelled. `--uninstall`: 0, 1, 11, 13 the same.
- **Version.** `0.2.<agent.yml run number>` (`AgentBuildNumber`; a local build is 0.2.0),
  always exactly three parts. The payload's `version.txt` must equal the setup's version.
- **Version recovery.** `publish-agent` FAILS when the published version is newer than the
  build at main's head: the run number was reset (the workflow was renamed or re-created), or
  the JSON was edited by hand. On the host, delete
  `/home/docker/gametracker/agent-download/gametracker-agent.json`, then re-run the failed
  `agent.yml` run (it must still be main's head; otherwise push an `agent/` change). Agents
  already on the higher version will not see the lower one as an update: tell their users to
  uninstall and install, or raise the version's minor part in `Directory.Build.props`.

Building it locally (the payload is two self-contained publishes and the pinned
`ludusavi.exe`, zipped, embedded into the setup):

```bash
dotnet publish src/GameTracker.Agent.Cli    -c Release -p:AgentPublish=true -p:DebugType=none -o out/payload
dotnet publish src/GameTracker.Agent.Window -c Release -p:AgentPublish=true -p:DebugType=none -o out/payload
cp /path/to/pinned/ludusavi.exe out/payload/           # must match ludusavi.json exeSha256
printf '0.2.0\n' > out/payload/version.txt              # must equal the setup's version
(cd out/payload && zip -qr ../payload.zip .)
dotnet publish src/GameTracker.Agent.Setup  -c Release -p:AgentPayload="$PWD/out/payload.zip" -p:DebugType=none -o out/setup
```

The runtime identifier is set in the projects (under `AgentPublish=true`), never with `-r` on
the command line: `-r` flows into Core's restore and breaks the locked-mode restore.

## Building and testing

Install the .NET 10 SDK (LTS, supported to November 2028); `global.json` accepts any 10.0
feature band.

```bash
cd agent
dotnet test                      # restore, build, unit tests
```

Restores are locked to `packages.lock.json` when `CI=true`. After changing a package
reference, run `dotnet restore --force-evaluate` and commit the lock files.
On a Linux distribution's own .NET SDK (e.g. Ubuntu's `/usr/lib/dotnet`), add
`-p:_WorkloadLibraryPacksFolder=<an empty folder>`: that SDK also restores from its bundled
`library-packs`, whose source-built packages have different content hashes from nuget.org's,
and a lock file written from them fails CI with NU1403 (it happened to
`Microsoft.NET.ILLink.Tasks`, pinned in the Setup project's csproj for the same reason).

CI is `.github/workflows/agent.yml`, on GitHub-hosted `windows-latest` only. It must never run
on the self-hosted runner, which is the production host, because it downloads and runs a
third-party binary; `test/runtime.test.js` pins that. First, `build-installer` builds the
installer in a job with NO npm, node, backend or Postgres (its trust base is the .NET SDK,
the locked NuGet packages and the Ludusavi pin; Ludusavi is hash-checked, never run) and
outputs its hash. Then `windows-agent`:

1. Builds the agent and runs the unit tests.
2. Runs `GameTrackerAgent.exe --self-test`: the real window over sample data. It fails on any
   WPF binding error (a mistyped binding is otherwise just an empty field), and prints each
   screen as a base64 PNG between `BEGIN-PNG` and `END-PNG` in the log. To view one, copy the
   line between the markers into `base64 -d > screen.png`.
3. Downloads the Ludusavi release zip and checks its SHA-256 BEFORE extracting, then checks the
   exe's SHA-256.
4. Downloads the pinned manifest and checks its SHA-256 (see "The manifest pin"). The
   end-to-end runs put it next to `ludusavi.exe`, as the installer does, and run every
   `gt-agent` behind a dead https proxy: Ludusavi finding the saves proves the agent used that
   copy and downloaded nothing.
5. Starts the backend and a throwaway Postgres on the runner.
6. Drives the real `gt-agent` through pairing, a scan, a backup, an unchanged re-backup, a
   changed backup, the folder lock (a `scan` beside a running `run` is refused), a queued
   rescan and a revoked token.
7. BEFORE step 5: downloads `build-installer`'s file, checks it against that job's hash,
   installs it, self-tests the INSTALLED window, upgrades over it (the data folder survives
   byte for byte), checks the downgrade and running-agent refusals, and uninstalls it (with
   and without `--remove-data`).
8. On a push to main only, `publish-agent` (the one self-hosted job) recomputes the hash
   `build-installer` output and publishes the file with `gametracker-agent.json`. It never
   runs the file. A lower version than the published one fails it: see "Version recovery".

## The Ludusavi pin

Ludusavi's releases publish no checksum files, so the pin was taken by trust on first use:
the GitHub-hosted runner downloaded `ludusavi-v0.31.0-win64.zip` from
`github.com/mtkennerly/ludusavi` over HTTPS on 2026-12-14, and the hashes it printed went into
`ludusavi.json`. On every run since, CI also compares the zip pin with the SHA-256 digest
GitHub itself recorded when the asset was uploaded. That digest is independent of any
download, so it would catch a pin taken from a tampered transfer, and a replaced asset shows
up as a new upload date in the log. For 0.31.0 it matched: GitHub's digest is
`sha256:f47a8ad8…8706`, uploaded 2026-04-04T20:56:00Z, eight months before the pin was taken.

To upgrade Ludusavi, on a branch:

1. Change `version` and `zipUrl`.
2. Set both hashes to 64 zeros. `test/runtime.test.js` and the agent itself refuse the zero
   placeholder, so the branch stays red and cannot merge in this state.
3. Push. The job prints the new zip hash (and GitHub's digest) and stops.
4. Pin the zip hash and push again. The job prints the exe hash and stops.
5. Pin the exe hash.

Read Ludusavi's changelog for changes to the CLI or the `--api` output first. `SPIKE.md` lists
what the agent relies on.

## The manifest pin

Ludusavi's manifest decides which files a backup reads, and in AG-5 it is the restore
allow-list (SPIKE finding 7), so it is pinned like the exe: `manifest` in `ludusavi.json` names
one commit of `github.com/mtkennerly/ludusavi-manifest`, the raw URL of `data/manifest.yaml`
at that commit, and the file's SHA-256. The agent refuses a URL that is not exactly that
commit's file, a branch name, or the all-zero placeholder.

Pinned 2026-12-15 to commit `38430b5` of the `data` branch. When a pull request or push
CHANGES the pin, `agent.yml` checks that the commit is on `mtkennerly/ludusavi-manifest`'s own
`data` branch (raw.githubusercontent.com also serves commits that exist only in a fork's pull
request) BEFORE it downloads the file. Every run checks the hash. The ancestry check is not
repeated for an unchanged pin because upstream SQUASHES the `data` branch into a single new
commit on every update: the day after a pin is taken it is no longer on the branch (this made
every run fail on 2026-12-15). The download follows no redirect and speaks only https.
So a pin must be checked by CI while it is still the branch's head: re-pin in one pull
request, the same day.

To pin it, or to move to a newer manifest, on a branch:

1. Set `manifest.commit` and `manifest.sha256` to zeros (40 and 64), and `manifest.url` to
   `https://raw.githubusercontent.com/mtkennerly/ludusavi-manifest/<the zero commit>/data/manifest.yaml`.
2. Push. The job resolves the head of the manifest's `data` branch, downloads that commit's
   file, prints `commit`, `url` and `sha256`, and stops.
3. Copy the three values into `ludusavi.json` and push again. The job downloads the pinned
   file and checks the hash before anything uses it.

Every run also prints which save locations `manifest-rules.json` drops from the pinned
manifest (the log and the job summary). That report is what a reviewer reads when the pin
moves. It does not fail on what it finds: the upstream manifest legitimately lists paths such
as `C:/...` and `<winDir>/...`, and the agent's drop is the enforcement.

The manifest changes daily; a pin is a snapshot. Move it when a game's saves are missing,
and at least before each agent release. The pin is embedded in the agent, so a new manifest
ships with a new agent build.

**The installer carries the manifest.** `build-installer` downloads the pinned file, checks
its SHA-256 and puts it in the payload as `ludusavi-manifest.yaml`; the setup refuses a payload
whose copy is not the pin, and installs it next to `ludusavi.exe`. An installed agent copies
it into place and never needs GitHub for it. That matters because the pinned commit is on no
branch upstream a day after it is taken: GitHub still serves it today, and nothing promises it
will. The download is kept only as a fallback (a development build run from its output
folder, or an install whose copy was damaged or deleted).

**After the pin lands, only the SHA-256 protects the content.** The commit's provenance (on
the official `data` branch) is checked once, in the pull request that changes the pin; from
then on the commit is unreferenced upstream, and every later check, in CI, in the installer
and in the agent, is the hash alone. Never loosen it.
