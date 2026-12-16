# GameTracker Agent — Plan

A Windows program that runs on the owner's PC, finds the games installed there, backs up their
save files to the GameTracker server, restores them on request, and reports to the web app.

Status: owner-approved 2026-12-14. Phase 1 (the Ludusavi spike) is done:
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

- **C# / .NET 10, WPF**, one self-contained `.exe`. (Planned as .NET 8; its support ended on
  2026-11-10, so AG-3 targets .NET 10 LTS. The CLI built in CI is framework-dependent; the
  self-contained single file comes with the installer, AG-6.) A per-user app started at logon with a tray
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
  "Known save locations" come from PARSING the agent's own pinned, hash-checked
  `manifest.yaml`, never from Ludusavi's merged view (which would include a planted
  secondary `.ludusavi.yaml`; the agent already refuses to run Ludusavi next to one). A
  content audit of the pinned manifest is a prerequisite of AG-5.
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

- **A new token scope, `agent`**, reaching only `/api/v2/agent/*`: not the library, not settings,
  not v1. It is **not** a drop-in addition: see requirements R1 and R2 below, which change
  `services/auth.js`, the mint route and the tests, and ship in two releases.
- **The agent's identity is its token.** `agents.token_id` is UNIQUE with a foreign key to
  `api_tokens` ON DELETE CASCADE: revoking the token unpairs the PC. No agent route takes an agent
  id from the path or the body.
- **Tables, in new numbered migrations.** Every migration leaves the previous release able to run;
  the scope's CHECK change is its own widen-only migration (R1).
  - `agents`: owner, name, token id, agent and Ludusavi versions, last seen, last summary.
  - `agent_games`: what is installed on which agent, and its match to the library (Steam app
    id, then the existing name+year rule).
  - `save_backups`: owner, agent, game key, size, SHA-256, source profile root (SPIKE finding 6),
    trigger (manual · scheduled · after exit · before restore), pinned, created.
  - `agent_commands`: backup / restore / rescan requested from the web app; state (pending ·
    claimed · done · failed · expired), requested by, expires at, result.
  - Foreign keys: `user_id` everywhere ON DELETE CASCADE; `save_backups.agent_id` ON DELETE
    SET NULL (unpairing a PC never deletes its backups); `agent_commands.agent_id` ON DELETE
    CASCADE. Game keys are TEXT.
  - **Nothing on `user_games`**: every column there reaches the frozen v1 library response
    (`SELECT *`, see CLAUDE.md).
- **Storage**: a new bind mount, `/home/docker/gametracker/saves`, de-duplicated **per owner**
  only (R3). Per-user quota, retention, and a refusal below a free-disk floor (the UP-25 lesson).
- **Chunked upload** in about 8 MB chunks, then a completion call where the server checks the
  whole file's SHA-256 (R7).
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
- The full server and agent rules are R4 and R5.

### Delivery

- Built on **GitHub-hosted Windows runners**, never the production host. Published like the APK,
  at `/download/gametracker-agent.exe`.
- ~~**Updates are signed** (R6)~~ **Superseded by the owner's decision (AG-6 part 2, Option B):**
  an installer, NO auto-update, no signing key and no paid code signing. SmartScreen's "More
  info, Run anyway" once per new file is accepted. See "As built: AG-6 part 2" for why the
  integrity that remains still holds, and the residual risk.

---

## Design-review requirements (CISO + Architect, 2026-12-14)

The first review of this plan **rejected** it on the points below; they are now part of the
design. Each phase's PR is reviewed against them.

**R1 — The `agent` scope ships in two releases.** Today `services/auth.js#parseScopes` reads an
unknown or empty stored scope as `["library"]`, and migration 003's CHECK lists exactly three
values. A release that stored `["agent"]` and then rolled back would hand every agent token
library access: **a rollback would be a privilege escalation.**
- **AG-2a** ships alone: `parseScopes` drops unknown scopes, and a token left with none is
  refused (401), never read as library.
- **Only a later release** adds the scope, with its own migration widening the CHECK by
  `'["agent"]'`, widen-only.

**R2 — Every place the scope touches.**
- `SCOPES.AGENT`; `normaliseScopes` refuses `agent` combined with any other scope (an agent token
  is exactly `["agent"]`); `holdsScope` gets an `agent` branch, on the token's scope alone.
- ~~The v1 mint route's `granted` floor in `index.js` (library/admin today) adds `agent`.~~
  Changed in AG-2b part 1, stricter: `createToken` refuses `agent` on every path (CLI, v1,
  v2), and pairing (`services/agents.js#pair`) is the only way to mint one, in the same
  transaction as the `agents` row. A session's scopes are `SESSION_SCOPES`, which exclude it.
- A named `requireAgentScope` middleware with `.requiredScope = 'agent'` on every
  `/api/v2/agent/*` route, and no `requireLibraryScope` there.
- `tierOf` in `test/api-surface.test.js` gets a `pat-agent` branch before plain `pat`;
  `test/openapi.test.js` extends the `x-required-scope` allowlist and the `Me.scopes` enum.
- Tests: an agent token gets 403 on every v1 route and every non-agent v2 route; library and admin
  tokens get 403 on every agent route.
- Agent tokens do not expire, and are revocable from the Computers page and by an admin through
  `/api/v2/users/:id/tokens`.

**R3 — De-duplicate per owner, never across users.**
- Blobs live at `saves/<user_id>/<sha256>`.
- The server receives and hashes the full bytes before any backup row points at a blob. It never
  answers "already stored, skip the upload": that would reveal whether a hash exists, and a
  completion that trusted a declared hash would let a user claim another user's blob.
- Blobs are reference-counted per owner, and a sweeper deletes files when a backup, agent or
  user goes away (a database cascade does not delete files).
- The server never extracts or parses an uploaded archive.

**R4 — Remote-restore server rules.**
- The v1 routes that create a restore command or mint an agent token are tier
  `browser-session` (`cookieSessionOnly`) and re-check the password through
  `rate-limits.js#beginAttempt`. Otherwise the Android or MCP library token would reach them
  through v1's `authRequired`.
- Creating a command checks that the backup and the agent both belong to the caller and that the
  agent was seen in the last 90 s; it is rate-limited per user (`perUserLimit`).
- A command is claimed by the heartbeat with one atomic `UPDATE … SET state='claimed' WHERE
  agent_id=<the token's agent> AND state='pending' AND expires_at>now() RETURNING`: delivered
  once, only to its agent, never after it expires. (As built in AG-2b part 3 it claims every
  pending command for that agent rather than one id; with one open command per computer the
  two are the same.)
- A backup download with an agent token is owner-only; another user's backup id is the same 404
  as an unknown one.
- The agent restores only a backup id that arrived in a command it claimed: no replay.

**R5 — Restore confinement on the agent, beyond SPIKE finding 7.**
- **Outer archive**: the agent unpacks the mapping-plus-zip archive itself, with its own
  path-traversal check, total size capped at the size the server recorded, an entry-count cap,
  into a per-restore folder only the user can access.
- The game named in `mapping.yaml` must equal the backup's game key.
- **Windows paths**: refuse alternate data streams (a `:` past the drive letter), device names,
  `\\?\` and UNC paths, 8.3 short names, trailing dots or spaces; resolve junctions and
  symlinks on every existing ancestor; compare case-insensitively.
- **Executables**: `.exe .dll .bat .cmd .ps1 .psm1 .psd1 .psc1 .vbs .vbe .js .jse .wsf .wsh .ws
  .sct .hta .lnk .url .website .pif .scr .msi .msp .mst .com .cpl .msc .jar .reg .inf .chm .xll
  .gadget .scf .appref-ms .application .settingcontent-ms .library-ms .searchconnector-ms .asi
  .ocx .sys .drv` are refused (the second half added by the AG-5 CISO review: shell-launchable
  and loader-planted types, `.asi` being the one game loaders pick up by themselves).
- **Length**: a target longer than 1024 characters or deeper than 128 segments is refused before
  any pattern is matched against it.
- **Registry**: registry backup is off in v1, and a restore refuses any backup containing
  `registry.yaml` until AG-5 checks each key against the keys the manifest declares for that game.
- **Time of check**: the preview and the restore use the same config file and the same staging
  folder, and nothing is rewritten between them, so the ARCHIVE cannot change. The FOLDERS can
  (a save folder swapped for a junction while the safety backup uploads), so the targets are
  checked again, links resolved, right before `restore --force`. That narrows the gap to the
  moment between that check and Ludusavi's write; it does not close it (see "As built").

**R6 — Signed updates (blocking before AG-6, recorded now).** **SUPERSEDED (AG-6 part 2):**
the owner chose Option B, an installer with no auto-update and no signing of any kind (the
server is on their own network, and "not paying a dime"). What R6 asked for and what replaced
it is in "As built: AG-6 part 2". The second and third bullets below were kept and built.
- The installer and auto-update check a signature against a key built into the agent:
  Authenticode with a pinned publisher, or an Ed25519 key held in a GitHub-hosted environment.
  Downgrades are refused.
- The artifact's hash is recomputed on the GitHub-hosted side before the production host
  publishes it (the REV-11 pattern).
- `/download/gametracker-agent.exe` gets its own exact nginx location and its own smoke-test and
  `runtime.test.js` pins, like the APK.

**R7 — Upload limits.**
- nginx sets no `client_max_body_size` today (1 MB default) and `express.json()` is global. The
  chunk route alone gets about 9 MB in an exact nginx location, `proxy_request_buffering off`
  (otherwise nginx buffers each chunk in the frontend's tmpfs, which is memory), and
  `express.raw({limit})` on that route only.
- An upload session declares its total size and SHA-256 when it is created; the quota (counting
  in-flight reservations) and the free-disk floor are checked then. It is bound to owner and
  agent; chunk index and offset are checked and the count capped at `ceil(size / 8 MB)`; idle
  sessions expire and are swept; each agent has a cap on concurrent sessions. Staging is on the
  saves volume and completion is an atomic rename.
- Downloads carry `Cache-Control: private, no-store` and a URL with no file extension: Cloudflare
  caches `.zip` by extension and overrides headers (MOB-46).

**R8 — Untrusted heartbeat.** The summary the agent sends is validated in shape, its strings
capped, and rendered as text only.

**R9 — Confirmation for web restores. Owner decision (2026-12-14): NO confirmation on the PC.**
A restore started from the web app runs on the computer without anyone accepting it there.
Instead the web app asks "Are you sure?" before sending it, with a summary of what will happen:
- which game and which backup (date, size, the computer that made it);
- which computer it will be restored ON, and that it is online now;
- that the game's current saves on that computer are backed up first (`before_restore`) and
  then replaced by this backup;
- that the game should be closed on that computer.

That same dialog is where R4's password re-check is asked for, so it is one step, not two. The
PC-side setting planned for this is not built.
---

## Phases (one PR each, reviewed, merged)

| Phase | Scope | Done when |
|---|---|---|
| 1 — Spike | Run Ludusavi's CLI: JSON output, zip layout, custom roots and games, restore preview, and the path check | Done: [`SPIKE.md`](SPIKE.md) |
| 2a — Scope hardening | R1: an unknown or empty stored scope is refused, never read as library. Nothing else | Shipped and deployed **alone**, before 2b |
| 2b — Backend foundation | The `agent` scope (R2, its CHECK-widening migration), tables, services, v2 spec + routes, storage (R3), chunked upload (R7), v1 browser routes (R4) | Unit, contract, surface and integration tests; smoke test uploads a backup |
| 3 — Agent MVP | .NET project + Windows CI, pairing, heartbeat, installed-games scan, manual backup + upload, the window's top bar, Overview and Settings | A Windows CI job runs a backup against the smoke stack. **As built (part 1):** against a backend + Postgres started on the GitHub-hosted runner, because the smoke stack lives on the production host |
| 4 — Web app | Computers page, installed badges, backup list per game | UI/UX review |
| 5 — Restore | Local restore; remote restore with the online gate, sudo, expiry, notification; the safety backup; R5 | Restore round-trip test; refusal tests (offline, expired, outside paths, both tampered cases, ADS, junction) |
| 6 — Automation | Scheduled and after-exit backups, retention, quota, installer, signed auto-update (R6) | Retention and quota tests; published, signed installer |

Every phase: CISO and Architect review; UI/UX for the web app and the agent window.

## As built: AG-3 part 1 (core + CLI), and where it differs from this plan

- **Matching games to Ludusavi titles** is by exact normalised name (letters and digits,
  lowercased, compatibility-normalised), then `find --steam-id` for Steam games. SPIKE finding 8
  used `find --normalized` with a minimum score; fuzzy matching was left out because a wrong
  match backs up another game's saves. Revisit with real libraries.
- **`sourceRoot`** is the Windows profile folder (`%USERPROFILE%`), per SPIKE finding 6.
- **The agent's files** are in `%LOCALAPPDATA%\GameTracker Agent` (not roaming): `settings.json`
  (what the owner chose; never reset when damaged), `state.json` (rebuilt by a scan; a damaged
  one is set aside), `token.bin` (DPAPI, current user), `ludusavi\` (its config and manifest)
  and `work\` (the local copy of the latest backup, and packs on their way out).
- **Restore** was refused (`failed` / `other`) until AG-5 (see "As built: AG-5").
- **Commands**: every claimed command is answered, whatever fails. A backup that finds no saves
  reports `failed` / `backup_failed`, never `succeeded`.

## As built: AG-3 part 2 (the window and tray)

- **Scope.** The plan put the top bar, Overview and Settings in AG-3. The Games table (with
  *Back up now*, no restore) and the Activity tab came with it, because the owner asked to
  see the saved games themselves, not only their counts.
- **One agent per data folder** is a lock FILE (`agent.lock`, opened exclusively), not a
  named mutex: what two agents would race on is the folder, so the folder is what is locked,
  and `--data-dir` gives a test its own. A second window signals the first (a per-session,
  per-folder named event) to come forward.
- **The counts are exclusive** (`GameStatus`, worst first): a game whose backup failed is
  counted as failed only, not also as never backed up. The web app's Computers page (AG-4)
  reads these same numbers.
- **The accent** is the default violet. The web app's six presets are a browser setting the
  agent cannot read.
- **Forget** deletes the token on this computer. The agent cannot unpair itself on the server
  (that route is browser-session only, by design), so the window says to finish on the web.

## As built: AG-4 (the web app)

- **Computers page** at `/computers`. A request (scan, back up) is offered only while the
  computer is online; an offline computer's buttons say why instead of failing later. No
  restore here: that is AG-5, with its "are you sure?" dialog.
- **Linking an installed game to the library** is `services/library.js#linkInstalled`: the
  Steam app id (from `steam_app_id` or a `steam:<id>` key), then a UNIQUE normalised name.
  Two library rows with the same name (or the same Steam id) link neither, and a row whose
  Steam id differs from the game's is never a name match: a wrong link would show one
  game's saves on another game's card.
- **A game's backups** come from the backups whose game key links to that library row, the
  same rule. The backups belong to the account, so a backup made on a computer since unpaired
  still shows, with that computer's name.

## As built: AG-5 (the agent)

- **R5 as built.** The order is: download into a user-only folder and check the hash; unpack
  the outer archive under caps; check the mapping's game; build the allow-list; `restore
  --preview`; check every target; safety backup; `/start`; `restore --force` with the same
  config and staging folder. `agent/README.md`, "Restoring", is the user-facing version.
- **The allow-list** comes from the pinned manifest only (no secondary manifest is ever
  read): the game's `files` whose `when` applies to Windows, with the folder placeholders
  resolved. `<storeUserId>` matches one path segment; `<base>` is each library root (Steam:
  `steamapps/common`) plus the game's `installDir`. The game's custom folders are added. A
  second list is built with junctions resolved, and a resolved target must match it.
- **`agent/manifest-rules.json`** is the ONE rule for which manifest entries are dropped
  (`C:/...`, `<winDir>`, unknown placeholders, `..`, a whole profile or library root, `.ssh`,
  the Start Menu, Windows' own profile folders, any `<winPublic>` or `<winProgramData>` path, and
  a whole install folder: `<base>` or `<root>/<game>` alone or with only wildcards under it). It
  is embedded in the agent and read by the CI audit, which only REPORTS what it drops: 2204 of
  45215 save paths at the current pin (193 of them shared-folder, 7 whole-install-folder).
- **Shared folders are not restored.** `C:\Users\Public` and `C:\ProgramData` are written by
  every account on the PC and read by services, so a backup cannot put files there. The cost:
  the ~190 games that keep saves there back up but cannot be restored by the agent.
- **Links**: the walk to each target follows every junction and symlink on the way (at most 32),
  and refuses a link that leads nowhere (a dangling junction or symlink, which a later write
  would follow) and a reparse point it cannot follow. OneDrive placeholders and deduplicated
  files are plain data. The tag is read with `FindFirstFileW`, since .NET does not expose it.
- **The save zip is counted, not trusted.** The agent reads the zip's central directory itself
  and decompresses every entry: an entry larger or shorter than its header says is refused, and
  so is ZIP64, encryption or a method other than stored or deflate. .NET's own reader stops
  each entry at the size its header declares, so it cannot see the lie.
- **The safety backup is real.** A safety backup whose content equals the last upload is skipped
  only while that backup is still on the server; otherwise it is uploaded again. A deleted last
  backup used to leave the restore with no copy of what it overwrote.
- **Residual risks, recorded by the CISO review:**
  - The race between the second target check and Ludusavi's write. A local process running as
    the same user can still swap a folder in that window. It can already write those folders
    directly, so this gives it little.
  - A backup with more than 65,535 files or 4 GiB (ZIP64) cannot be restored. The server's
    1 GiB cap makes the second unreachable.
  - Registry restore is refused, and a running game is not detected (below).
- **Registry**: still refused. A backup with `registry.yaml`, or a preview with a registry
  entry, is `unsafe_archive`. Checking keys against the manifest is left for later.
- **Profile redirect**: a backup whose `sourceRoot` differs from this PC's profile is restored
  through a Ludusavi `restore` redirect to the current profile.
- **"Game running"** is not detected: there is no reliable signal. A locked file makes
  Ludusavi fail, which is reported as `restore_failed`, and the agent's own confirmation says to
  close the game first (the web dialog should say it too). `game_running` stays in the error codes for later.
- **Local restore** (`gt-agent restore`, the window's *Restore…*) runs the same checks and
  safety backup but has no command, so no `/start`.
- **Tests**: the round trip, ordering (download, safety upload, `/start`, force, result),
  tampered archives, SPIKE finding 7's cases, junctions, ADS, device names and the registry
  run on Linux through a stubbed Ludusavi. Real junctions and symlinks (`WindowsLinkTests`)
  run only on Windows, in `agent.yml`'s `dotnet test`. `agent.yml` runs a real restore, a
  tampered backup's refusal (checked in `agent.log`), an unchanged re-backup, and a restore
  whose last backup was deleted, which must upload a second safety backup.

## As built: AG-6 part 1 (the agent)

- **Scope.** The agent half of phase 6: scheduled and after-exit backups. Retention, the
  adjustable quota and pinning are the server's half (same phase); the installer and signed
  auto-update (R6) are part 2.
- **Defaults.** Scheduled backups DAILY; after-exit backups ON, which means the agent lists the
  running programs' paths while it runs (below). Both are owner decisions recorded here because
  an upgrade turns them on without the owner touching anything.
- **Scheduled backups**: `settings.json` `backupSchedule`, one of off/1/6/12/24 hours. The run
  loop checks after every heartbeat (`BackupSchedule.Evaluate`); a due pass is QUEUED on the
  same worker as the web app's commands, never run on the loop. A pass is every game with saves
  that is not running, trigger `scheduled`. `state.json` `lastScheduledBackupAt` is written when
  a pass ENDS, and only a pass that went through to the end is recorded, so a restart is not a
  new run and a pass cut short stays due. A cut-short pass goes on, at its next attempt, from
  the game it stopped on (the games done are remembered in memory with WHEN each was done, and
  count as done only for one schedule period from then and never from a time later than the
  clock; they are also keyed by the period's start and the schedule, so a new period or
  schedule starts over, and turning the schedule off forgets them; a restart forgets them). Built after the CISO's AG-6 re-review: from the first game every time, an account with
  more than 500 backups and many old games spent its transfer budget on per-game list checks
  of the same games and never reached the rest. The automation lives in
  `Automation/BackupAutomation.cs`, over a narrow `IAutomationHost` the service implements
  explicitly (Architect N6); the service keeps the gate, the loop, the commands and the ONE
  backup loop, which reports on its result whether the server pushed back (and its
  Retry-After); the backoff is decided only in BackupAutomation. A clock moved forward gives one pass, never one per
  missed period; a clock moved back past the last run restarts the period from now, written to
  `state.json` at once (when the gate is free; otherwise by the next pass).
- **Upgrade seeding.** An agent whose state shows an earlier install (a scan, or any backup)
  but no `lastScheduledBackupAt` writes "now" there when its run loop starts, before its worker
  exists: updating from a version without schedules must not back up every game at once. A
  fresh pairing has neither and backs up at the first due time (after its first scan).
  Accepted (Architect re-review): an install that scanned before it was paired (a folder
  added first) reads as upgraded, and its first scheduled pass comes one period later.
- **"Unchanged" asks the server for every automatic backup**, as it did for the safety backup:
  equal to the last upload AND that upload still listed. The list is fetched ONCE per pass
  (`GET /api/v2/agent/backups` with no game, capped at 500 by the server), not once per game:
  the per-owner budget is shared with downloads and deletes. That list is the owner's newest 500
  across all computers (MAX_LIST): when it comes back with 500 or more, a backup missing from it
  may only be older, so the game's own list (`?gameKey=`) decides, once per game per pass. A
  missing backup was re-uploaded on every pass before this (CISO B2): the server's dedupe
  answered with the same old row, `LastBackupId` never changed, and the uploads used up the
  budget the heartbeats share. A list shorter than 500 decides alone. A manual backup keeps
  the old rule (the owner asked for that one and sees its answer).
- **The server pushing back.** A 429 or an unreachable server (`Uploader.IsTransient`) in an
  automatic pass stops it at once: nothing more is sent, the pass is not recorded, the games
  not done stay due, and the game it stopped on is left as it was (not marked failed: the
  server's refusal says nothing about its saves). No automatic pass is queued for 5 minutes,
  doubling with each pass stopped in a row, up to an hour (CISO N1); `Retry-After` is the
  minimum and the hour caps it; a pass that completes resets the doubling. A clock put back
  cannot hold them longer than that hour. A game failing for itself (Ludusavi, a 4xx) is
  recorded on the game and the pass goes on.
- **Quota (CISO note).** A fresh pairing's first pass backs up every game with saves and can
  fill the 5 GB default quota; from then on, a restore's safety backup is refused too, so
  restores fail until the owner frees space or the admin raises the quota.
- **Unseen processes (Architect note).** A process whose image path cannot be read (protected,
  anti-cheat) is never matched: its game is never "running", has no after-exit backup, and
  may be backed up by a scheduled pass while it is played.
- **After-exit backups**: `afterExitBackups`. The loop lists processes at most once per
  heartbeat (every 30 s), on EVERY iteration, also when the heartbeat failed, so a game closed
  while the server is unreachable is still backed up once it answers. `IProcessLister`; on
  Windows `QueryFullProcessImageNameW` on a `PROCESS_QUERY_LIMITED_INFORMATION` handle, for the
  processes of the agent's own Windows session only (other users' sessions and session 0 are
  never looked at). Plan said `Process.MainModule`; not used, because it reads the target's
  memory (its loader data), and the requirement was never to. `AfterExitDetector` (pure, clock
  passed in) marks a game running while any process's executable is inside its install folder
  (whole segments, case-insensitive, deepest folder wins); the game is due two minutes after
  its last process ends; a relaunch inside that cancels it. Watched: games with an install
  folder (not custom games) and with saves; a folder that is a drive or one level under it is
  never watched. Processes are listed while EITHER setting is on, because the scheduled pass
  skips running games (a save being written is not a backup) and looks at the processes afresh
  when it starts; with both off nothing is listed.
- **The work gate and who can hold it.** One gate (`_work`) for scans, backups and restores,
  held by the window's and CLI's actions, by commands from the web app, and by the automatic
  passes. Both passes take it with a zero timeout: anything holding it means "not now", and the
  loop asks again next heartbeat. Once running, a pass GIVES WAY between two games when a
  command is queued for the worker or a host action is waiting for the gate (both counted), so
  neither a restore from the web nor a click in the window waits out a long pass. The window's
  "Back up selected" and both passes are one loop (`BackupGamesAsync`); the manual one takes the
  gate per game.
- **Settings are lenient**: both fields read through converters that turn a damaged value into
  null (the default), so a hand-edited `"backupSchedule": {}` does not make `settings.json`
  unreadable (which, by design, stops the agent from saving anything else to it).
  `afterExitBackups` also reads the text `"on"`/`"off"` (and true/false, yes/no).
- **The window**: an *Automatic backups* card in Settings, above Appearance: the five choices as
  the same pill list the accent uses (a WPF ComboBox would need a full template to follow the
  dark theme), a line on when the next pass is due, and the after-exit check box. That line
  promises a time only while one can be kept: not paired, the loop not running, or the server
  unreachable each say so instead. A schedule that fails to save snaps back. Words in
  `StatusText`, one wording for every "in N min/h".
- **CLI**: `gt-agent config [--schedule off|1|6|12|24] [--after-exit on|off]`. With no option it
  only reads, and runs beside the window; with options it needs the lock, so while the window
  runs, its Settings are the place.
- **Tests**: the schedule math (choices, damaged values, forward and backward clock jumps), the
  detector (delay, relaunch, two processes, whole-segment matching, broad folders), the passes
  on a real `AgentService` (unchanged versus deleted, one list request per pass, a 429 part way,
  an unreachable server, giving way to the window and to a command, one failure, off, Busy
  during a restore and during a backup), and the loop end to end (one pass, no re-run after a
  restart, the clock-back restart persisted, the upgrade seed versus a fresh pairing, a running
  game skipped with after-exit off, a game closed, one closed while offline). `agent.yml` turns
  them off for the existing steps, then runs a real scheduled pass (backdating the upgrade
  seed) and a restart that must not repeat it.

## As built: AG-6 part 2 (the installer, Option B)

The owner's decision, replacing R6: **an installer and NO auto-update.** No Ed25519 key, no
Authenticode certificate, no paid code signing. The internal network is the deployment; a
SmartScreen "More info, Run anyway" for each new download is accepted.

- **The installer** (`src/GameTracker.Agent.Setup`, `GameTrackerAgentSetup.exe`, served as
  `/download/gametracker-agent.exe`). One self-contained, single-file exe with the payload
  embedded: the window and `gt-agent`, both self-contained (no .NET install on the PC), and
  the pinned `ludusavi.exe`. No WiX or other installer toolkit: its newer releases carry a
  maintenance fee, and the install is three renames and a registry key.
  - **Per user, no administrator** (`asInvoker`): the program in
    `%LOCALAPPDATA%\Programs\GameTracker Agent`, a Start Menu shortcut, and an "Installed apps"
    entry under HKCU whose Uninstall runs `GameTrackerAgent.exe --uninstall`.
  - **The data folder is never written**: `%LOCALAPPDATA%\GameTracker Agent` (pairing, token,
    settings, log) is a separate folder, so an upgrade keeps everything. Uninstall removes it
    only when asked (`--remove-data`, or "Yes" to the question).
  - **Never under a running agent**: if an agent holds the data folder (`AgentLock`) or any
    program from the install folder runs, it refuses and asks the person to quit the agent
    (tray, Quit). It never kills it.
  - **Never a downgrade**: a version older than the installed one is refused; the same version
    again is a repair. Versions are `0.2.<agent.yml run number>`.
  - **The payload is checked whole before it replaces anything**: every entry inside the
    folder (no rooted path, drive, `..` or `.`), at most 5000 entries and 1 GiB COUNTED while
    unpacking, the three programs present, `ludusavi.exe` equal to the pin the setup was
    built with, and `version.txt` equal to the setup's own version (CI writes it from the same
    run number as every `-p:AgentBuildNumber`, pinned in `test/runtime.test.js`), so a setup
    cannot carry another build's programs. The swap is two renames in one parent; a failure
    puts the old folder back, and if THAT fails the error says so, names where the previous
    version is kept, and carries the original error. An install interrupted between the two
    renames leaves only the `.old-*` copy: the next run moves it back before it tidies up,
    never deletes it.
  - **Versions are exactly three-part** (`0.2.<run number>`). The agent
    (`UpdateCheck.IsThreePart`), the web page (`agentDownload.js`) and the publish job's regex
    all refuse anything else, so their three comparisons (C#, JS, `sort -V`) cannot disagree
    about `0.2` against `0.2.0`.
  - Rules in `Install/Installer.cs` over `IInstallSystem`, unit-tested on Linux; the real
    Windows half (`WindowsInstallSystem`) is driven end to end by agent.yml: install, the
    INSTALLED window's `--self-test`, an upgrade from 0.2.0 that keeps `settings.json` byte for
    byte, a downgrade (exit 10), a running agent (exit 11, for install and uninstall), a repair,
    uninstall keeping the data, and uninstall with `--remove-data`.
- **Publishing** (like the APK, MOB-40, and REV-11's split), three jobs:
  - `build-installer` (GitHub-hosted) builds it and outputs its SHA-256. It runs NO npm, node,
    backend or Postgres (CISO review): the end-to-end job runs `npm ci` and leaves the backend
    running, and a compromised backend dependency there could otherwise rewrite the payload
    before it is hashed. **The installer's trust base is the .NET SDK, the locked NuGet
    packages and the Ludusavi pin, nothing else.** Ludusavi is hash-checked there, never run.
    The pinned manifest goes into the payload the same way (hash-checked, then copied in), so
    an installed agent never depends on GitHub serving a commit upstream has squashed away.
    After a pin lands only its SHA-256 protects the content: the commit's provenance is
    checked once, in the pull request that changes it.
  - `windows-agent` downloads that file, checks it against `build-installer`'s hash, and tests
    it (below) before it starts its own backend.
  - `publish-agent`, the one self-hosted job, `needs:` both, downloads the file, RECOMPUTES the
    hash against `build-installer`'s output, publishes only main's head, FAILS on a version
    lower than the published one (a reset run number is a fault, not a skip; recovery in
    `agent/README.md`), renames the file and then a `{version, sha256}` JSON it writes itself
    into `/home/docker/gametracker/agent-download`, and removes anything else there. It runs in
    its own never-cancelled concurrency group, and main's runs queue rather than cancel, so a
    cancel cannot land between the two renames. It never runs the file.
  - The JSON's `sha256` is **informational**: the agent and the web page read only `version`.
    It is served by the same server as the file, so it proves nothing a download does not
    (below); it is there for a person who wants to compare by hand
    (`Get-FileHash gametracker-agent.exe`). It is deliberately not shown on the Computers page,
    where it would read as a check it is not. The frontend mounts that directory read-only; nginx serves exactly the two names.
- **The update notice**: the window (on its 30 s tick, asking the server at most every 6 hours)
  and `gt-agent status` (every time) read `/download/gametracker-agent.json` from the paired
  server, through the agent's one HttpClient (https or loopback, no redirects), without a
  token. A newer version shows "Version X is available. Download the installer and run it; your
  pairing and settings are kept." with a Download button that OPENS THE BROWSER at the installer (`?v=<version>`, so a
  browser's cached older copy is not what downloads). The agent never downloads, saves or
  runs an installer. The Computers page offers the same download and marks a computer whose
  agent is older than the published one.

**Why integrity still holds, and what does not.**
- The file a person downloads is the one CI built and tested: built on GitHub's runner from
  the commit at main's head, its hash recomputed on the host before publishing, and the
  publish job runs nothing it downloads. A pull request cannot publish (push-to-main only,
  pinned in `test/runtime.test.js`).
- Inside the installer, `ludusavi.exe` is checked against the pin compiled into it; the
  installed agent checks it again on every run, as before.
- Nothing is automatic: a newer version only changes words in a window. A person decides to
  download and run it, as with any program.
- **Residual risk, accepted by the owner:** the server is the root of trust. Anyone who
  controls the GameTracker server can serve a malicious installer, and the notice would point
  a person at it. The agent itself refuses plain HTTP to anything but loopback, so its notice
  cannot be forged on the wire; but on an install run with `SESSION_COOKIE_INSECURE=1` (plain
  HTTP on a LAN) the WEB page, and so the download a person clicks, is http, and anyone on
  that path can swap the file.
  A signature would have detected that; a hash served by the same server cannot. SmartScreen
  warns on every unsigned file alike, so it does not tell a good one from a bad one either.
  Mitigations that remain: the notice never runs anything, the server's own hardening, and
  HTTPS in front of the server. Revisit (R6) if the server is ever exposed beyond the owner's
  network or used by others.
- **Residual risk: DLL search-order planting.** The setup is a single-file .NET app and is
  usually run from Downloads, where a browser may have saved other files. A DLL planted there
  under a name Windows looks up beside the program could load into the setup. .NET's
  single-file host loads its own runtime from inside the bundle, which narrows this to the few
  system DLLs Windows resolves early; it is not eliminated, and signing would not change it.
  Mitigation: run the installer from a folder holding only it, as with any unsigned download.

