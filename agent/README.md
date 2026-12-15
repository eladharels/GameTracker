# GameTracker Agent (Windows)

The program that runs on your gaming PC. It finds your installed games, backs up their save
files to your GameTracker server, and answers the web app's requests while it is online.
`PLAN.md` holds the design and the owner's decisions. `SPIKE.md` records what Ludusavi 0.31
really does.

This is **AG-3**: the core library, a command-line host (`gt-agent`), and the window with its
tray icon (`GameTrackerAgent.exe`). Both hosts run the same core; neither has rules of its own.
Restore is AG-5: until then the agent refuses a restore request from the web app and reports
`failed` / `other`.

## Layout

| Path | What it is |
|---|---|
| `src/GameTracker.Agent.Core` | Everything that is not a user interface: the server client (`Api/`), pairing, the launcher scanners (`Games/`), Ludusavi (`Ludusavi/`), packing and upload (`Backup/`), the agent's files (`Storage/`), and `AgentService` (scan, backup, heartbeat, commands) |
| `src/GameTracker.Agent.Cli` | `gt-agent`, a thin host over `AgentService` |
| `src/GameTracker.Agent.Window` | `GameTrackerAgent.exe`: the WPF window and tray icon, a host over `AgentRuntime` (Windows only; it also BUILDS on Linux) |
| `tests/GameTracker.Agent.Tests` | xunit tests. No network, no registry, no Ludusavi |
| `ludusavi.json` | The ONE Ludusavi pin: version, release zip URL, zip SHA-256 and exe SHA-256. Embedded in the agent, and read by CI |
| `ci/check-backup.js` | CI only: opens a stored backup and checks what it holds |

## Using the CLI

```text
gt-agent pair --server https://games.example.com --user alice [--name "Gaming PC"]
gt-agent add-folder "D:\Games"                       # each sub-folder is a game
gt-agent add-custom "My Game" "C:\Users\me\Saved Games\My Game"
gt-agent scan                                        # find games and saves; report them
gt-agent status                                      # pairing, last scan, each game
gt-agent backup "steam:570"                          # one game, by the key `status` shows
gt-agent run                                         # stay connected (heartbeat, commands)
gt-agent forget                                      # delete the token here
```

- **Password.** `pair` asks for it. It is used for the sign-in and the pairing call, and never
  stored. `GT_AGENT_PASSWORD` is for CI and automation only: the agent clears it from its own
  environment as soon as it is read, so Ludusavi never inherits it.
- **Exit codes.** 0 means OK, 1 failed, 2 a usage error, 3 not paired or the token was revoked.
- **Data folder.** Default `%LOCALAPPDATA%\GameTracker Agent`; override with `--data-dir`. It is
  never the roaming profile: with roaming profiles the DPAPI token would decrypt on every PC
  the user signs in to, and the backup copies would sync to the profile server. It holds:
  - `settings.json` (no secrets) and `state.json`;
  - `token.bin`, the agent token, DPAPI-protected for the current Windows user;
  - Ludusavi's config and its local copy of the latest backup.

## The window

`GameTrackerAgent.exe` (`--minimized` starts it in the tray, as *Start with Windows* does;
`--data-dir`, `--ludusavi` and `--ludusavi-unpinned` mean what they do for `gt-agent`).

- **Top bar:** the connection state and the button that fixes it (*Pair this computer*,
  *Try again*, *Pair again*); server, account, computer, last heartbeat and latency, versions.
- **Overview, Games, Activity, Settings.** Overview counts what the heartbeat sends the web
  app, so both show the same numbers. Games backs one game up now. Settings pairs and
  forgets, edits the game folders and custom games, and sets *Start with Windows* (the
  current user's `Run` key, no administrator rights).
- **Tray:** green (connected), amber (connecting, the server unreachable, or a backup failed
  last time) or red (not paired, or unpaired on the web). Closing the window hides it there.
- **Where the words come from:** `Presentation/StatusText.cs` in Core, so the tray and the
  window cannot describe one state two ways, and the wording is unit-tested on Linux.
- **High contrast:** in Windows' high-contrast mode the window draws with the system's
  colours (`Themes/Colors.HighContrast.xaml`), not the dark theme.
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
  - It is told not to download its manifest, except by the explicit `manifest update` the agent
    runs at most weekly.
  - `--ludusavi-unpinned` skips the hash check. It exists for development only.
- **Custom save folders.**
  - They are written as escaped globs, because Ludusavi reads custom paths as globs and
    `Game [GOTY]` would otherwise match `Game G`.
  - Every YAML value is double-quoted and escaped.
  - Registry saves are not backed up (PLAN R5).
- **What is uploaded.** Exactly two files: Ludusavi's `mapping.yaml` and its zip for the game,
  packed deterministically. An unchanged game is not uploaded again.
- **Privacy.** Each backup records `sourceRoot`, the Windows profile folder it came from
  (for example `C:\Users\<name>`), because a restore to another PC must re-map it (SPIKE
  finding 6). The server shows it only to the backup's owner.
- **Save folders.** A drive, the whole profile, or a system folder is refused as a game or
  save folder. A Steam library on a network path is skipped.

## Building and testing

Install the .NET 10 SDK (LTS, supported to November 2028); `global.json` accepts any 10.0
feature band.

```bash
cd agent
dotnet test                      # restore, build, unit tests
```

Restores are locked to `packages.lock.json` when `CI=true`. After changing a package
reference, run `dotnet restore --force-evaluate` and commit the lock files.

CI is `.github/workflows/agent.yml`, on GitHub-hosted `windows-latest` only. It must never run
on the self-hosted runner, which is the production host, because it downloads and runs a
third-party binary; `test/runtime.test.js` pins that. The job:

1. Builds the agent and runs the unit tests.
2. Runs `GameTrackerAgent.exe --self-test`: the real window over sample data. It fails on any
   WPF binding error (a mistyped binding is otherwise just an empty field), and prints each
   screen as a base64 PNG between `BEGIN-PNG` and `END-PNG` in the log. To view one, copy the
   line between the markers into `base64 -d > screen.png`.
3. Downloads the Ludusavi release zip and checks its SHA-256 BEFORE extracting, then checks the
   exe's SHA-256.
4. Starts the backend and a throwaway Postgres on the runner.
5. Drives the real `gt-agent` through pairing, a scan, a backup, an unchanged re-backup, a
   changed backup, the folder lock (a `scan` beside a running `run` is refused), a queued
   rescan and a revoked token.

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
