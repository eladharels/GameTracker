# GameTracker Agent — Plan

A Windows program that runs on the owner's PC, finds the games installed there, backs up their
save files to the GameTracker server, restores them on request, and reports to the web app.

Status: **planned**, owner-approved 2026-12-14. Phase 1 (the Ludusavi spike) is in
[`SPIKE.md`](SPIKE.md). Items are tracked as `AG-*` in the root [`ROADMAP.md`](../ROADMAP.md).

---

## Decisions (owner, 2026-12-14)

| Question | Decision |
|---|---|
| Operating systems | **Windows only** for v1 |
| Where backups live | **On the GameTracker server**, uploaded through the API |
| Where save files are | **Ludusavi** (the program, bundled), **plus folders the user picks in the agent** |
| Who can restore | **The PC itself, and the web app** — the web app only while the agent is **online** (keepalive); offline, the option is not available |
| Agent window | A real window: connection status, saved and discovered games, counts, activity |
| Xbox / Game Pass | **Out of scope for now** (their saves sit in protected app containers) |

Defaults chosen in planning, open to change: 5 GB per user (admin-adjustable), the last 10
backups per game kept plus any pinned, no encryption at rest in v1 (the server is the owner's),
the Android app not involved.

---

## Architecture

```
 Windows PC                                  GameTracker server
┌───────────────────────────┐   HTTPS      ┌────────────────────────────────┐
│ GameTracker Agent         │ ───────────► │ /api/v2/agent/*  (agent token) │
│  • window + tray icon     │  heartbeat   │ services/agents.js, saves.js   │
│  • finds installed games  │  every 30 s  │ Postgres: agents, agent_games, │
│  • runs Ludusavi          │ ◄─────────── │   save_backups, agent_commands │
│  • uploads / restores     │  commands    │ /home/docker/gametracker/saves │
└───────────────────────────┘              └───────────────┬────────────────┘
                                                           │ /api/user/me/agents/* (browser)
                                               Web app: Computers, Saves, Restore
```

### The agent (Windows)

- **C# / .NET 8, WPF**, one self-contained `.exe`. A per-user app started at logon with a tray
  icon, **not** a Windows service: saves live in the user's profile, which a service account
  does not see. WPF so the window can follow the web app's dark theme and accent colour.
- **Installed games**, read from the launchers' own records: Steam (`libraryfolders.vdf`,
  `appmanifest_*.acf`), Epic (`ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item`), GOG,
  EA and Ubisoft (registry). Plus **folders the user picks**: each subfolder is a game, and the
  folder is passed to Ludusavi as a root so it finds those games' saves too.
- **Custom save folders**: for a game Ludusavi does not know, the user points at its save folder;
  it becomes a Ludusavi custom game.
- **Ludusavi** (MIT) is bundled, pinned by version and SHA-256, and driven only through its
  `--api` JSON interface. The agent never runs any other program.
- **Backup**: Ludusavi writes one zip per game; the agent hashes it and skips the upload when the
  hash equals the last backup's.
- **Restore**: download → verify the SHA-256 → Ludusavi **preview** → refuse if any target path
  is outside that game's known save locations → back up the current saves to a local folder
  (so every restore can be undone) → restore. Refused while the game is running.
- **The token** is stored with DPAPI (per Windows user), never in a plain file.

### The agent window

- **Top bar, always visible**: connection state (Connected · Offline · Can't reach server ·
  Token revoked) with the action that fixes it; server address; signed-in user; last heartbeat
  and latency; agent and Ludusavi versions; "Update available". The tray icon is green, amber or
  red to match.
- **Overview**: games discovered (by source), with saves found, backed up, changed since the
  last backup, never backed up, storage used of the quota, last backup, next scheduled scan,
  failed last time (each opens the reason).
- **Games**: a searchable table: game, source, save size, last backup, status (up to date ·
  changed · never · failed), in the library or not. Back up now, restore (choose a version),
  open the save folder, backup history.
- **Activity**: scans, backups, uploads and restores, including restores requested from the web
  app (who and when), each with its outcome and a readable error.
- **Settings**: game folders to scan, custom save folders, schedule, back up after a game exits,
  start with Windows, pair/unpair, and "require my confirmation on this PC for restores started
  from the web" (optional).
- **One source per number**: the heartbeat carries the agent's counts (discovered, with saves,
  changed, failed); the server owns the backup counts and storage used. The window and the web
  app's Computers page show the same figures.

### Server

- **A new token scope, `agent`.** It reaches only `/api/v2/agent/*`: not the library, not
  settings. A scope only narrows (the existing rule), so an agent token held by an admin is not
  an admin. Minted in **My Account → Computers → Add a computer** with the password re-check
  (sudo mode) the existing token flow uses, and pasted into the agent once. No new
  unauthenticated route.
- **Tables, in new numbered migrations** (each additive, so the previous release still runs):
  - `agents`: owner, name, token id, agent and Ludusavi versions, last seen, last summary.
  - `agent_games`: what is installed on which agent, and its match to the library (Steam app
    id, then the existing name+year rule).
  - `save_backups`: owner, agent, game key, size, SHA-256, file count, trigger (manual ·
    scheduled · after exit · before restore), pinned, created.
  - `agent_commands`: backup / restore / rescan requested from the web app; state (pending ·
    claimed · done · failed · expired), requested by, expires at, result.
  - **Nothing on `user_games`**: every column there reaches the frozen v1 library response
    (`SELECT *`, see CLAUDE.md).
- **Storage**: a new bind mount, `/home/docker/gametracker/saves`, content-addressed by SHA-256
  so identical backups are stored once. Per-user quota, retention, and a refusal below a free-disk
  floor (the UP-25 lesson).
- **Chunked upload**: about 8 MB chunks, then a completion call where the server checks the whole
  file's SHA-256. nginx's default body limit is 1 MB and Cloudflare's is 100 MB per request.
- **APIs**: the agent uses new **v2** routes (spec first, `x-implemented`, tier `pat-agent`);
  the web app uses new **v1** browser routes under the narrow-door rule. Both are adapters over
  the same services, and every route gets its tier in `test/api-surface.test.js`.

### Keepalive and restore from the web app

- The agent sends a heartbeat every 30 s; the response carries any pending command.
- The web app polls the agent's status while the page is open. **Restore is disabled unless the
  agent was seen in the last 90 s.**
- The server **re-checks** that when a command is created and refuses it for an offline agent, so
  the disabled button is not the only control.
- A command **expires after 5 minutes** unclaimed: a restore never fires hours later.
- A restore from the web asks for the password again, shows a Windows notification on the PC,
  and is logged in the Activity tab and on the server.
- The command carries only a **backup id**: the server can never name a path or a program.

### Delivery

- Built on **GitHub-hosted Windows runners**, never the production host. Published like the APK,
  at `/download/gametracker-agent.exe`, with its SHA-256 from the API.
- Auto-update: the agent checks the published version, downloads it and verifies the hash before
  replacing itself.
- Code signing is an owner decision (Azure Trusted Signing, about $10 a month); unsigned, Windows
  SmartScreen warns on first run.

---

## Phases (one PR each, reviewed, merged)

| Phase | Scope | Done when |
|---|---|---|
| 1 — Spike | Run Ludusavi's CLI: JSON output, zip layout, custom roots and games, restore preview, and the path check | [`SPIKE.md`](SPIKE.md) records the answers; open Windows-only questions listed |
| 2 — Backend foundation | Migrations, `agent` scope, services, v2 spec + routes, storage, chunked upload, v1 browser routes | Unit, contract, surface and integration tests; smoke test uploads a backup |
| 3 — Agent MVP | .NET project + Windows CI, pairing, heartbeat, installed-games scan, manual backup + upload, the window's top bar, Overview and Settings | A Windows CI job runs a backup against the smoke stack |
| 4 — Web app | Computers page, installed badges, backup list per game | UI/UX review |
| 5 — Restore | Local restore; remote restore with the online gate, sudo, expiry, notification; the safety backup | Restore round-trip test, refusal tests (offline, expired, outside paths) |
| 6 — Automation | Scheduled and after-exit backups, retention, quota, installer, auto-update | Retention and quota tests; published installer |

Every phase: CISO and Architect review; UI/UX for the web app and the agent window.
