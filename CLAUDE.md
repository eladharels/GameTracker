# GameTracker — CLAUDE.md

## Project Overview

GameTracker is a self-hosted, multi-user **game library management web application**. Users can search for games across multiple external databases, add them to a personal library, and track their play status. The application is containerized with Docker and deployed as a full-stack monolith.

---

## Tech Stack

### Backend
- **Runtime**: the images ship Node.js 22 (active LTS); `package.json` engines declares the
  FLOOR, `>=22`. The two are deliberately different — the floor is the oldest runtime the code
  is allowed to run on, not the one it ships. Node 20 went EOL 2026-04-30 and is below the
  floor (ROADMAP UP-2); 22 reaches EOL 2027-04-30, and `MIN_SUPPORTED_MAJOR` in
  `test/runtime.test.js` must be raised then — no test notices a date by itself. The same
  file enforces the pairing for the backend, MCP and frontend-build images
- **Framework**: Express.js 5.x
- **Database**: PostgreSQL 16 (`pg` driver, promise-based; `db.js` exposes a node-sqlite3-shaped
  callback shim so the legacy call sites in `index.js` did not have to be rewritten).
  The `sqlite3` package itself is a **devDependency** — only the one-shot migration script
  uses it, and keeping it out of the image removes the whole build toolchain
- **Authentication**: JWT (jsonwebtoken) + bcryptjs for local auth, ldapjs for LDAP/Active Directory
- **Email**: Nodemailer (SMTP)
- **Push Notifications**: ntfy.sh, Gotify, Telegram Bot API
- **Scheduling**: node-cron (release checks daily at 8 AM, price updates Mondays at 3 AM)
- **HTTP client**: Axios (for external API calls)
- **Entry point**: `index.js` (~2900 lines — Express server; the service layer under `services/`
  is progressively taking the logic out of it)

### Frontend
- **Framework**: React 18 with React Router 7
- **Build tool**: Vite 6 (component tests: Vitest 4 + jsdom)
- **HTTP client**: Axios
- **Icons**: react-icons
- **Styling**: Custom CSS, glassmorphism dark theme, 6 accent color presets (Violet default, Blue, Emerald, Amber, Rose, Cyan)
- **Entry point**: `frontend/src/App.jsx` (~260 lines — the shell and the routes. Every page extracted from it is in `src/pages/`; `StatsPage`, `SharedLibrary` and `ApiDocsPage` were always separate files in `src/`, FE-10)

### Windows agent (`agent/`, ROADMAP AG-3)
- **.NET 10** (LTS, supported to 2028-11-14), C#. .NET 8 was NOT used: its support ended on
  2026-11-10. Retarget before 2028-11, as `MIN_SUPPORTED_MAJOR` is for Node
- Core library + three hosts over the SAME `AgentRuntime`/`AgentService`/`AgentSetup` and
  `Install/` (never a second copy of their rules): the `gt-agent` CLI; `GameTrackerAgent.exe`,
  the WPF window + tray (AG-3 part 2), which also hosts `--uninstall`; and
  `GameTrackerAgentSetup.exe`, the installer (AG-6 part 2), a thin host over `Core/Install`.
  No auto-update: the agent only SAYS a newer installer exists and opens the browser. The window's words are `Presentation/StatusText.cs` and its colours
  `Presentation/Palette.cs` in Core, unit-tested on Linux (WCAG contrast for every accent);
  the WPF project only renders, and `Theme.cs` emits Palette's values, never its own copies.
  The six accents equal the web's `ACCENT_PRESETS` (runtime.test.js). One agent per data
  folder (`AgentLock`)
- Bundles **Ludusavi 0.31.0**, pinned by zip AND exe SHA-256 in `agent/ludusavi.json` (the ONE
  pin: embedded in the agent, checked by CI, held equal by runtime.test.js)
- Ludusavi's **manifest** is pinned in the same file (one commit of
  `mtkennerly/ludusavi-manifest`'s `data` branch + SHA-256). The INSTALLER ships it
  (`ludusavi-manifest.yaml` next to ludusavi.exe, hash-checked by `build-installer` and by the
  setup), because upstream squashes that branch and the pinned commit is soon on no branch.
  The agent copies that file into place and downloads from **raw.githubusercontent.com** (its
  one outbound host besides the GameTracker server) only when it is missing or not the pin.
  After the pin lands only its SHA-256 protects the content.
  It never lets Ludusavi fetch one. A SECONDARY manifest (`.ludusavi.yaml` in a game folder) is
  refused: the agent will not run Ludusavi next to one (AG-5's restore allow-list depends on it)
- NuGet: `nuget.org` only, lock files, locked-mode restore in CI

### Infrastructure
- **Containerization**: Docker + docker-compose
- **Backend port**: 3000
- **Frontend port**: 8080 (Docker), 5173 (Vite dev server)
- **Android APK** (MOB-40): `https://<host>/download/gametracker.apk`, public. Exactly one file,
  `/home/docker/gametracker/apk/gametracker.apk`, written only by `android.yml` (atomic rename,
  everything else in the directory deleted) and mounted READ-ONLY into the frontend. Only the
  commit at `main`'s head publishes, never a lower versionCode. The key container runs
  `apksigner` alone; `aapt2`/`zipalign` parse build output in a container WITHOUT the key.
  Not gated on this pipeline's checks (one runner; recorded in MOB-40). Signing key setup:
  `OPERATOR_RUNBOOK.md`
- **Windows agent installer** (AG-6 part 2, the owner's Option B: an installer, NO auto-update,
  no signing): `https://<host>/download/gametracker-agent.exe` plus
  `/download/gametracker-agent.json` (`{version, sha256}`), public. Both in
  `/home/docker/gametracker/agent-download/`, written only by `agent.yml`'s `publish-agent`
  (the one self-hosted job there: push to main only, `needs:` `build-installer` and the Windows
  test job, recomputes the hash `build-installer` output, main's head only, a lower version
  FAILS, atomic renames in its own never-cancelled concurrency group, everything else deleted;
  it NEVER executes the file). The installer is built in `build-installer`, a job with no
  npm, no backend and no Postgres: its trust base is the .NET SDK, the locked NuGet packages
  and the Ludusavi pin. The agent reads the JSON only to SAY a newer version exists.
- **The frontend has TWO read-only directory mounts**, the APK's and the agent installer's,
  and nothing else (`test/runtime.test.js` pins the exact list in both compose files)
- **Persistent volumes**: `gametracker-pgdata` (named volume, Postgres data), settings.json, sent_notifications.json
  (**obsolete** since migration 006 moved the reminder log into Postgres; still mounted for one release so a
  rollback to the previous image finds it — remove the mount in the release after)

> **The backend image has NO build toolchain, and must not regain one.** It used to install
> `python3 make g++ sqlite3` because the `sqlite3` npm package has no prebuilt NAPI binary for
> `node:18-slim` (the base at the time) and compiled from source via `node-gyp` — which made the layer order
> load-bearing and was documented here as critical.
>
> `sqlite3` is now a **devDependency**. The Postgres migration is finished and the only file
> that still requires it is `scripts/migrate-sqlite-to-postgres.js`, a one-shot that has
> already been run, so `npm ci --omit=dev` never sees it. Verified on **node:22-slim**:
> the production install resolves 135 packages, 0 vulnerabilities and **zero** `.node`
> binaries. That is also what made the Node 18 -> 22 bump cheap — nothing to rebuild.
>
> This matters beyond tidiness — the toolchain was hundreds of megabytes fetched on every
> build, and a build failed with `You don't have enough free space in /var/cache/apt/archives/`
> on the self-hosted runner. Adding a native dependency reinstates all of it.
>
> `curl` stays: `docker-compose.test.yml`'s backend healthcheck is
> `curl -sf http://localhost:3000/api/health`.
>
> Dependencies install with `npm ci` (not `npm install`) so the image matches `package-lock.json` exactly.

---

## Architecture

```
GameTracker/
├── index.js                        # Backend: Express server + all API routes + cron jobs
├── package.json                    # Backend dependencies
├── Dockerfile                      # Backend image (node:22-slim — see test/runtime.test.js)
├── docker-compose.yaml             # Production orchestration
│                                   #   (There is NO docker-compose.staging.yaml here. Staging
│                                   #   is a SEPARATE checkout, ../GameTracker-stg/, with its
│                                   #   own compose file — see "Relationship to Other Projects")
├── docker-compose.test.yml         # CI smoke-test stack (isolated ports/data)
├── .env                            # API credentials (GITIGNORED — never commit)
├── settings.example.json           # Template for settings.json (committed, no secrets)
├── settings.json                   # SMTP / LDAP / Telegram / API-key runtime config
│                                   #   (GITIGNORED — holds live credentials)
├── db.js                           # Postgres pool + node-sqlite3-compatible shim
├── ldap-helpers.js                 # RFC 4515 filter escaping, the error-listening ldapjs
│                                   #   client, case-insensitive search-entry attribute
│                                   #   access, and verifyLdapCredentials() — the ONE
│                                   #   place that binds as a USER to check a password.
│                                   #   Everything else binds as the service account to
│                                   #   READ. Shared by index.js and the operator scripts —
│                                   #   never hand-roll an LDAP filter, client or bind
│                                   #   anywhere else
├── igdb-helpers.js                 # escapeIgdbSearch() — the ONLY way to interpolate a
│                                   #   value into an APIcalypse `search "..."` literal
├── user-rules.js                   # RESERVED_USERNAMES + validateUsername(), shared by the
│                                   #   API and create-local-admin.js; directoryClaimRefusal()
│                                   #   — the ONE rule for which accounts an LDAP login may
│                                   #   sign in as (never root/me, never a row holding a
│                                   #   password hash, whatever its origin)
├── directory.js                    # getLdapEmail() — the directory read that is NOT part of
│                                   #   authentication. Lives here, not in a service, so
│                                   #   services/notifications.js can require it without a cycle;
│                                   #   passing it in as a parameter made the address validation
│                                   #   conditional on the caller remembering to
├── rate-limits.js                  # EVERY in-process rate limit: one store, one hourly
│                                   #   sweep, the login/sudo primitives, and perUserLimit()
│                                   #   — the factory for the per-user budgets (library
│                                   #   writes, test notifications, crack checks, agent reports). A limiter
│                                   #   is a NAMED middleware (the route gates find it by
│                                   #   name) that renders {error} on v1 and problem+json on
│                                   #   v2. A new budget is one perUserLimit() call, never a
│                                   #   hand-written copy (UP-22)
├── settings-store.js               # The SOLE reader/writer of settings.json, with the one
│                                   #   mtime-validated cache and the settings-over-env
│                                   #   API-key precedence (resolveApiKey). readSettings()
│                                   #   reports a DEGRADED load — writers must refuse then.
│                                   #   Saves are atomic (temp + fsync + rename) where the
│                                   #   mount allows; production's single-file bind mount does
│                                   #   not, so there it rewrites in place, write-then-truncate
│                                   #   + fsync (UP-8). SETTINGS_DIR (UP-24) selects a directory
│                                   #   mount instead; checkSettingsLocation() refuses to start on
│                                   #   a half-done migration, and a missing file there is
│                                   #   DEGRADED, so writers refuse. Operator scripts read it
│                                   #   through here too, never by their own path
├── services/                       # The service layer. Route handlers are thin adapters:
│   │                               #   they do auth and HTTP, services do the work, so /api
│   │                               #   and /api/v2 stay two skins over ONE
│   │                               #   implementation. No req/res or status codes in here
│   ├── errors.js                   # ServiceError + the frozen CODES taxonomy adapters map
│   ├── problem.js                  # The ONE code -> {status, title, expose} table. `expose`
│                                   #   decides whether a service's message may be shown to the
│                                   #   caller; a 500 never echoes one. Adapters call
│                                   #   problem.send(res, err, ...) instead of hand-rolling a ladder
│   ├── v2.js                       # The /api/v2 WIRE FORMAT: the problem+json renderer and
│   │                               #   (like problem.js, and for the same reason, this one
│   │                               #   file DOES take a `res` — it is a renderer, not logic)
│   │                               #   the camelCase mapper. Reuses problem.js's code table
│   │                               #   INCLUDING its `expose` column — a message v1 withholds
│   │                               #   is withheld here too, in a format whose `detail` field
│   │                               #   invites putting an exception message in it
│   ├── auth.js                     # Personal access tokens: minting, verification, and the
│   │                               #   scope rule. Scopes only ever NARROW the privilege
│   │                               #   read from `users` — never grant. Deliberately does
│   │                               #   NOT contain the interactive LDAP login
│   ├── agent-presence.js           # ONLINE_WINDOW_MS (90 s) alone, shared by agents.js and
│   │                               #   commands.js so neither requires the other
│   ├── agents.js                   # Paired computers (ROADMAP AG-2b): pairing (the token and
│   │                               #   its `agents` row in ONE transaction -- the only way an
│   │                               #   agent token is minted), the heartbeat, the installed-games
│   │                               #   report, unpair (deletes the TOKEN; the rest cascades).
│   │                               #   Agent-side calls take req.auth.tokenId, never an id from
│   │                               #   the request. Everything the agent sends is validated in
│   │                               #   shape and bounded (R8). installedForOwner() is the
│   │                               #   Computers page's list, each game linked to the library
│   │                               #   through library.linkInstalled (AG-4)
│   ├── saves.js                    # Save backups (AG-2b part 2, R3/R7): chunked upload (8 MiB
│   │                               #   chunks, 1 GiB max, 3 in flight per computer), the SERVER's
│   │                               #   hash decides, one blob per owner+content under SAVES_DIR,
│   │                               #   quota (5 GB) + free-disk floor (5 GB) checked BEFORE a byte
│   │                               #   arrives, owner-only download, delete, and the hourly
│   │                               #   sweeper. Paths are built only from an integer user id and
│   │                               #   a server-computed hash. Never opens an archive. A file is
│   │                               #   only ever REMOVED after the transaction deciding it has
│   │                               #   committed (completion hard-links, then unlinks the staged
│   │                               #   name); a rollback can strand an unreferenced blob for the
│   │                               #   sweeper, never a row without its file. Hashes with no
│   │                               #   transaction or lock held.
│   │                               #   AG-6: RETENTION keeps each computer's newest 10 unpinned
│   │                               #   backups of a game, plus anything under 7 days old, pinned
│   │                               #   ones and any an OPEN command names (commands.js's one
│   │                               #   OPEN_COMMAND_SQL), applied in the completing transaction.
│   │                               #   The game's newest content again is NOT a new backup;
│   │                               #   the quota is per account (save_quotas, admin-set, else
│   │                               #   5 GB). Quotas are DECIMAL bytes, like every size the web
│   │                               #   app and the agent window show
│   ├── commands.js                 # Remote commands (AG-2b part 3, R4/R9): restore, backup,
│   │                               #   rescan, queued from the browser for an ONLINE computer
│   │                               #   the account owns, one open command per computer. A
│   │                               #   restore needs the password re-check (the service refuses
│   │                               #   one without `passwordConfirmed: true`) and names an owned
│   │                               #   backup; its game is the BACKUP's. The heartbeat claims
│   │                               #   pending commands in ONE atomic UPDATE (delivered once);
│   │                               #   only the claiming computer's token may report a result,
│   │                               #   once, from a closed set of error codes. Unclaimed for 5
│   │                               #   min reads `expired`, claimed for 30 `timeout`.
│   │                               #   cancel() lets the OWNER fail an open one (`cancelled`);
│   │                               #   the computer's late result is then a 404. start() (AG-5)
│   │                               #   is the computer saying it is about to change files:
│   │                               #   it sets started_at, and from then cancel() is a
│   │                               #   conflict. Exactly one of the two wins on the row.
│   │                               #   Queuing a restore notifies the owner on every channel
│   │                               #   (notifications.notifyRemoteRestore; never blocks it)
│   │                               #   restoreSummary() is the web's "are you sure?" (R9: no
│   │                               #   confirmation on the PC)
│   ├── session.js                  # The BROWSER session (SEC-14): issue/verify the 12h JWT,
│   │                               #   the __Host-gt_session cookie strings, the cookie parser,
│   │                               #   the CSRF rule and the session view. The one owner: the
│   │                               #   login route, authRequired and /api/auth/{session,logout}
│   │                               #   are adapters over it. Never read by /api/v2
│   ├── crackwatch.js               # The DRM-status sources (UP-16): the CrackWatch title cache
│   │                               #   (load/save/refresh, exact-then-substring lookup) and the
│   │                               #   CrackRelease page scraper. One cache per process;
│   │                               #   index.js only wires CACHE_DIR, the cron and the routes.
│   │                               #   Also the library-facing reads/writes of crack_status
│   │                               #   (UP-26), every statement owner-scoped and pinned
│   ├── login.js                    # The interactive LOGIN decision (UP-16): authenticate()
│   │                               #   returns one outcome the route maps to 200/401/403/503/500.
│   │                               #   Owns the fallback policy (ambiguous REFUSES; a defect after
│   │                               #   the directory verified is a 500, never a fallback), the
│   │                               #   claim checks, the group check, provisioning and the guarded
│   │                               #   profile write. The route keeps CSRF, the lockout and the
│   │                               #   session. Every rule is pinned in helpers.test.js
│   ├── ldap-sync.js                # The admin LDAP sync (UP-16): re-reads display name and
│   │                               #   email for every ldap-origin account. One client per user,
│   │                               #   closed on every path; >1 entry is AMBIGUOUS and writes
│   │                               #   nothing; the login path's sanitising and email check.
│   │                               #   The UPDATE names only fixed columns -- directory values
│   │                               #   are always bound, never interpolated
│   ├── shares.js                   # Library sharing (outgoing/incoming/shared reads)
│   ├── library.js                  # Game library + backlog ordering + the upsert, and the
│   │                               #   ONE "already in the library?" rule (UP-19). The SPA's
│   │                               #   libraryMatch.js is a second copy held EQUAL by the shared
│   │                               #   vectors in test/library-match-vectors.js, and the Android
│   │                               #   app's LibraryMatch.kt a third (its JSON copy of the vectors
│   │                               #   is pinned equal by runtime.test.js, MOB-10).
│   │                               #   linkInstalled(): the ONE rule linking an installed game
│   │                               #   to a library row (Steam id, else a UNIQUE normalised
│   │                               #   name; ambiguous links nothing, AG-4)
│   ├── catalog.js                  # IGDB/RAWG/TheGamesDB search, normalise, merge.
│                                   #   Degrades: a provider that is down contributes
│                                   #   zero results, never an error — but reports its
│                                   #   STATUS, because "0 results" and "down" must not
│                                   #   read the same to a caller. NOTHING from a
│                                   #   provider's error body reaches the caller
│   ├── users.js                    # Admin user management; the lockout safety rules; My
│   │                               #   Account's profile read (PROFILE_COLUMNS: never the hash)
│   │                               #   and sharing toggle
│   ├── jobs.js                     # The scheduled work as CALLABLE functions: the release
│   │                               #   sweep, the weekly Steam price sync, and the metadata
│   │                               #   refresh (the fifth copy of that one, and the last that
│   │                               #   lived in a route). index.js schedules them, the admin
│   │                               #   routes and run_notifications.js call the same ones —
│   │                               #   the sweep previously existed in FOUR copies that had
│   │                               #   drifted. runJob() maps the four v2 `kind`s onto them
│   ├── job-runner.js               # The v2 job STORE: accept work, run it off the request,
│                                   #   hand back an unguessable id to poll. In memory, one
│                                   #   process — a restart loses jobs and a poll for one that
│                                   #   is gone is the same 404 as another account's. Knows
│                                   #   nothing about what a job does; jobs.js owns that
│   ├── status.js                   # The six external-dependency probes behind the System
│                                   #   Status page and GET /api/v2/system/status. Was 120
│                                   #   lines inline in a v1 route. `unconfigured` is NOT an
│                                   #   error — an optional key nobody set is not an outage —
│                                   #   and every upstream message has its URLs stripped,
│                                   #   because these requests carry API keys in query strings
│   ├── stats.js                    # The status-event log's answers: WHEN things happened —
│                                   #   completions, playing->done durations, what is in
│                                   #   progress and since when, and gameHistory() for one
│                                   #   game's timeline. Deliberately
│                                   #   returns NOTHING the library response already carries
│                                   #   (status mix, release years, provider mix), so the page
│                                   #   never has two sources for one number — and the library
│                                   #   page computes those same counts client-side already.
│                                   #   Every query filters source = 'user'; returns `coverage`,
│                                   #   including `truncated`, so the page can state what the
│                                   #   log does NOT know. `recordedCompletions` counts GAMES
│                                   #   currently done that the log saw finished, never events
│                                   #   (CC-16). ONE deliberate exception to "nothing the library
│                                   #   carries": agentSummary() returns statusCounts, because
│                                   #   an agent's only alternative is downloading the whole
│                                   #   library to count five numbers
│   ├── notifications.js            # Email/ntfy/Gotify/Telegram transports AND the fan-out.
│                                   #   dispatch() is the ONE service that never throws — four
│                                   #   independent outcomes, advisory result. See services/errors.js
│   └── settings.js                 # settings.json ADMIN-EDITING surface (mask, merge,
│                                   #   role-filter). Consumers that need an UNMASKED value
│                                   #   (SMTP, LDAP, notifications) use settings-store direct
├── test/
│   ├── helpers.test.js             # Pure-function unit tests (node:assert, no deps).
│   │                               #   `npm test`; runs in CI. NO database/directory/network
│   │                               #   AND NO FILESYSTEM — those belong in the smoke test
│   │                               #   or, for repo artifacts, in runtime.test.js.
│   │                               #   "Pure-function" is now approximate: several blocks
│   │                               #   drive REAL service functions with db.promises.* or
│   │                               #   db.withTransaction stubbed through the module. The
│   │                               #   scope rule is unchanged (nothing is reached), but
│   │                               #   what a stub CANNOT see — ON CONFLICT semantics,
│   │                               #   CHECK constraints, what a query RETURNS — is why
│   │                               #   test/integration/ exists
│   │                               #   It also pins the frontend helpers with NO DOM AT MODULE
│   │                               #   SCOPE — any DOM or storage they read at call time is
│   │                               #   stubbed per test (session.js, safeUrl.js, libraryMatch.js,
│   │                               #   loginErrors.js, focusTrap.js) through import(); a module
│   │                               #   loaded that way must not touch window, document or
│   │                               #   storage at MODULE scope, or this suite breaks.
│   ├── runtime.test.js             # The RUNTIME the images ship. Cross-checks the BACKEND
│   │                               #   and MCP Dockerfiles' `FROM node:<major>` against that
│   │                               #   package's engines floor, that the floor is a
│   │                               #   SUPPORTED Node, and that CI installs the same
│   │                               #   major. Static by necessity: the suites run on the
│   │                               #   RUNNER's Node, never the image's, so no runtime
│   │                               #   assertion can see this. No scanner covers it
│   │                               #   either — Trivy reads dpkg and the Node runtime is
│   │                               #   a tarball, so a green trivy job says NOTHING about
│   │                               #   the interpreter. engines must be a plain `>=N`:
│   │                               #   `18.x || >=20` reads like a floor of 20 and still
│   │                               #   permits 18.
│   │                               #   INCLUDING the frontend's BUILD stage (UP-2): nothing
│   │                               #   of it ships, but it runs npm ci on the production
│   │                               #   host, and it sat on EOL node:20 while this gate
│   │                               #   omitted it. It installs with --ignore-scripts.
│   │                               #   ALSO: every env var the backend reads must be in the
│   │                               #   backend `environment:` of BOTH compose files, or in
│   │                               #   its NOT_PASSED table with a reason
│   │                               #   ALSO the SPA's auth invariants (P0-6, FE-8, SEC-14):
│   │                               #   the SPA builds NO Authorization header; only api.js and
│   │                               #   ApiDocsPage's spec fetch set the CSRF header; the old
│   │                               #   `token` key is only ever DELETED, in session.js;
│   │                               #   every ending goes through endSession (two silent); a 401
│   │                               #   is the interceptor's alone. A failure there means a page
│   │                               #   is handling auth by itself again
│   │                               #   AND two WIRING pins no rendered output shows (no effect
│   │                               #   keyed on `currentGames`, FE-1; every page passes the
│   │                               #   detail dialog a focus fallback, FE-7). The component
│   │                               #   fixes themselves are tested in *.test.jsx (UP-20, FE-10)
│   │                               #   AND the Windows agent: agent.yml GitHub-hosted with its
│   │                               #   pins (Ludusavi zip/exe, the manifest and its ancestor
│   │                               #   check), the .NET floor, and the window's six accents
│   │                               #   equal to App.jsx's ACCENT_PRESETS; and its ONE
│   │                               #   self-hosted job, publish-agent (AG-6 part 2), pinned
│   │                               #   like the APK's publish, taking its hash from
│   │                               #   build-installer (no npm/node there, pinned too)
│   ├── api-surface.test.js         # Enforced route + authorization inventory. Walks the LIVE
│   │                               #   Express router and asserts every route's auth tier.
│   │                               #   Adding a route without recording its tier FAILS CI
│   ├── openapi.test.js             # Validates openapi/gametracker-v2.yaml: refs resolve,
│   │                               #   every operation is authenticated and documents its
│   │                               #   401, errors are problem+json, and the enums MATCH
│   │                               #   the services (Problem.code vs errors.js CODES,
│   │                               #   GameStatus vs library.STATUSES, scopes vs auth.js,
│   │                               #   FailureReason/Job.* vs job-runner.js and jobs.js).
│   │                               #   The path-to-router comparison lives in
│   │                               #   api-surface.test.js, which walks the live stack
│   ├── integration/                # Needs a REAL Postgres, so NOT in `npm test` — the
│   │                               #   smoke-test job runs both inside the backend
│   │                               #   container. status-events.test.js proves the five
│   │                               #   status write paths actually land rows with the
│   │                               #   right `source`. Stubbing db.promises cannot see
│   │                               #   that, and a regression is PERMANENTLY destructive:
│   │                               #   unrecorded history cannot be backfilled.
│   │                               #   stats.test.js covers the duration pairing, whose
│   │                               #   whole point (finish, replay, finish again) is a
│   │                               #   property of what Postgres RETURNS — a test asserting
│   │                               #   the SQL string would pass on a query producing the
│   │                               #   wrong rows. upsert-release-date.test.js covers D7,
│   │                               #   and specifically the half no unit test can reach:
│   │                               #   an ON CONFLICT DO UPDATE clause is invisible in the
│   │                               #   parameters bound to the INSERT, so only a database
│   │                               #   says which row came out. Verified by deleting the
│   │                               #   clause — that test fails, the unit suite stays GREEN.
│   │                               #   status-events.test.js also interleaves a concurrent
│   │                               #   writer with setStatus and the metadata refresh
│   │                               #   (CC-1, CC-2). reminders.test.js runs THREE sweeps at
│   │                               #   once and asserts one send — the old file log sent
│   │                               #   three (CC-3, CC-4). email-resolution.test.js
│   │                               #   proves only origin='ldap' accounts reach the
│   │                               #   directory for a missing email (CC-5).
│   │                               #   migration-lock.test.js asks pg_locks that the
│   │                               #   migration lock does not outlive its run, that a
│   │                               #   migration ignores the pool's statement_timeout on a
│   │                               #   destroyed-after session (REV-13), and runs
│   │                               #   a second migrating PROCESS (CC-7).
│   │                               #   All of them call services directly, so the adapters
│   │                               #   between the socket and the service are covered by
│   │                               #   curl steps in the same job instead.
│   │                               #   library-shape.test.js pins the v1 library row's EXACT
│   │                               #   keys from a REAL row: its SELECT * put added_at on the
│   │                               #   wire unnoticed, and a stubbed row cannot see a column
│   ├── api-contract.test.js        # v1 RESPONSE-SHAPE contract. api-surface proves which
│   │                               #   routes exist; this proves what they still RETURN.
│   │                               #   Without it "frozen" is only an intention: a service
│   │                               #   can rename a field and every client breaks with CI
│   │                               #   green. Ends with the ANDROID GATE: every field of the
│   │                               #   app's models is in a pinned key set, and its request
│   │                               #   bodies are driven through the real handlers
│   ├── mobile-api.js               # NOT a test: reads mobile/api-contract.json for the Android
│   │                               #   gate (api-surface: every route the app calls is live at a
│   │                               #   reachable tier; api-contract: every field is pinned). The
│   │                               #   JSON is written by REFLECTION in mobile/'s ApiContractTest,
│   │                               #   which fails when it is stale (MOB-25). Still FAILS CLOSED:
│   │                               #   counts, anchors, cross-checks against the Kotlin source
│   └── v1-shapes.js                # The published v1 key sets, ONE copy shared by the pins,
│                                   #   the Android gate and library-shape.test.js
├── schema-migrate.js               # Ordered transactional migration runner (fatal on error)
├── migrations/                     # Numbered .sql schema migrations. 014 widens the
│                                   #   three status CHECKs by `paused`. 013 adds
│                                   #   save_quotas (AG-6). 012 adds
│                                   #   agent_commands.started_at (AG-5). 011 makes a
│                                   #   finished restore outlive its backup (SET NULL +
│                                   #   a trigger failing OPEN restores). 010 adds
│                                   #   agent_commands. 009 adds save_backups
│                                   #   and save_uploads. 008 adds agents and
│                                   #   agent_games (the Windows agent). 007 widens the
│                                   #   api_tokens.scopes CHECK by '["agent"]' alone. 006 adds
│                                   #   sent_reminders (the reminder dedupe log). 005 adds
│                                   #   user_game_status_events. 004 adds user_games.added_at.
│                                   #   003 adds api_tokens. 002 adds the
│                                   #   user_games.status CHECK — its `IS NULL` disjunct
│                                   #   is mandatory (the column is nullable and a failed
│                                   #   migration takes the backend down)
├── scripts/
│   └── migrate-sqlite-to-postgres.js   # One-shot data migration (manual, idempotent).
│                                   #   Requires the `sqlite3` devDependency, so it does NOT
│                                   #   run inside the production image — use a dev checkout
├── sent_notifications.json         # OBSOLETE reminder log (gitignored) — the sent_reminders
│                                   #   table replaced it; see migrations/006
├── crackwatch-cache.json           # Cached DRM status (gitignored)
├── system-status-cache.json        # Last-OK timestamps per service (gitignored)
├── .dockerignore                   # Keeps secrets/state out of the image build context
├── .gitleaks.toml                  # Secret-scanning rules + allowlist
├── .semgrep.yml                    # Custom SAST rules
├── .trivyignore                    # Documented CVE suppressions
├── eslint.config.mjs               # Backend lint. `no-undef` is the rule that earns its
│                                   #   keep — see the CI table below
├── .github/workflows/
│   ├── docker-build-deploy.yml     # CI: scan → build → smoke test → deploy
│   ├── android.yml                 # The Android app: build, JVM tests, lint, release APK.
│                                   #   mobile/** only; NEVER a deploy dependency. Gradle runs
│                                   #   ONLY in a digest-pinned, cap-dropped container (no socket,
│                                   #   $HOME, .git or secrets), with every download pinned and
│                                   #   strict dependency verification. See the CI section.
│                                   #   On a push to main it SIGNS the APK (key from the
│                                   #   main-only `android-release` environment, never in the
│                                   #   Gradle container) and publishes ONE file that nginx
│                                   #   serves at /download/gametracker.apk (MOB-40).
│                                   #   It first recomputes every dependency hash on a
│                                   #   GITHUB-HOSTED runner (`verify-hashes`), and the build
│                                   #   and publish `needs:` that (REV-11)
│   ├── android-verification-metadata.yml  # MANUAL, GitHub-hosted only, read-only: regenerates
│                                   #   mobile/gradle/verification-metadata.xml for one dependabot/
│                                   #   or claude/ branch from an empty Gradle home (and an SDK of only
│                                   #   android.yml's packages) and prints it to
│                                   #   the log. Commits nothing; a person reviews and pushes. Never
│                                   #   the production host (runtime.test.js)
│   └── agent.yml                   # The Windows agent: GitHub-hosted windows-latest, never
│                                   #   the production host (it downloads and RUNS Ludusavi),
│                                   #   EXCEPT publish-agent (below), which runs nothing.
│                                   #   Read-only, no secrets, never a deploy dependency. Builds
│                                   #   and unit-tests agent/, self-tests the window, checks the Ludusavi zip pin (and
│                                   #   GitHub's own asset digest) BEFORE extracting and the exe
│                                   #   pin after, then runs the backend + a throwaway Postgres ON
│                                   #   THE RUNNER (the smoke stack lives on the production host)
│                                   #   and drives the real gt-agent: pair, scan (Ludusavi must
│                                   #   find the custom game's saves), backup, an
│                                   #   unchanged re-backup, a two-chunk backup checked from the
│                                   #   stored blob, a queued rescan, a revoked token (exit 3),
│                                   #   and a RESTORE queued through the web route (cookie, CSRF,
│                                   #   password): the save comes back, the safety backup
│                                   #   predates started_at, a tampered backup is unsafe_archive.
│                                   #   The pin step also runs the manifest AUDIT on the verified
│                                   #   file: a report, not a gate (the agent's drop enforces).
│                                   #   The manifest pin: commit on the official `data` branch
│                                   #   (checked first), then the hash; no redirects, https only.
│                                   #   AG-6 part 2: `build-installer` (NO npm, node, backend or
│                                   #   Postgres) builds the INSTALLER and outputs its hash;
│                                   #   windows-agent checks the downloaded file against it, installs
│                                   #   it, self-tests the installed window, upgrades over it (the
│                                   #   data folder must survive), refuses a downgrade (exit 10) and
│                                   #   a running agent (11), uninstalls -- before its backend
│                                   #   starts. publish-agent (self-hosted, push only) recomputes
│                                   #   build-installer's hash and publishes it, never runs it
├── .github/scripts/
│   └── wait-stack-healthy.sh       # The deploy's AND the rollback's health gate: every
│                                   #   compose service healthy, then / and /api/health
│                                   #   through :8080. Its service list must equal the
│                                   #   services with a healthcheck (runtime.test.js, REV-10)
├── frontend/
│   ├── src/
│   │   ├── App.jsx                 # The app shell and routes only. Pages extracted from
│   │   │                           #   it are in pages/ (FE-10); Stats, SharedLibrary and
│   │   │                           #   ApiDocs were always separate files here in src/
│   │   ├── App.css                 # Global styles (glassmorphism theme, ~6700 lines)
│   │   ├── GameDetailModal.jsx     # Game detail overlay
│   │   ├── StatsPage.jsx           # Statistics. Charts are hand-rolled — CSS bars + an
│   │   │                           #   SVG donut — because the 6 accent presets work by
│   │   │                           #   mutating --color-accent at RUNTIME and a canvas
│   │   │                           #   chart cannot inherit that. Bars are flex, NOT SVG:
│   │   │                           #   a viewBox letterboxes a narrow chart into a wide
│   │   │                           #   panel. Renders the COVERAGE banner — the event log
│   │   │                           #   starts empty, so it states how many finished games
│   │   │                           #   have no recorded date instead of drawing a zero,
│   │   │                           #   and KPIs show an em dash until something is
│   │   │                           #   observed: "nothing recorded" is not "zero"
│   │   ├── dateUtils.js            # formatDateLocal, bucketing, and formatDuration{Short,Long}
│   │   │                           #   — the card, the modal and the stats page must all
│   │   │                           #   round "32 days" the same way. Shared with the calendar
│   │   │                           #   so two pages cannot disagree about which local day
│   │   │                           #   an instant belongs to, or when a week starts.
│   │   │                           #   Bucketing is CLIENT-side on purpose: date_trunc
│   │   │                           #   would bucket in the server's timezone
│   │   ├── session.js              # The session as the SERVER describes it (SEC-14): the
│   │   │                           #   credential is an HttpOnly cookie this page cannot read,
│   │   │                           #   so nothing here decodes a JWT. One in-memory store
│   │   │                           #   (get/setSession), expiry from the server's `expiresIn`,
│   │   │                           #   a non-secret `session_hint` {username, exp}, the one
│   │   │                           #   deletion of the legacy `token` key, and the cross-tab
│   │   │                           #   broadcast. Also records WHY a session ended so the
│   │   │                           #   login page can say so (sessionStorage)
│   │   │                           #   endSession() is the ONE way a session ends (FE-17),
│   │   │                           #   and records WHOSE session it was: returnPathFor()
│   │   │                           #   sends only that same user back to the old page,
│   │   │                           #   never the next person on a shared machine (FE-14)
│   │   ├── safeUrl.js              # safeExternalUrl — the ONLY way a server-supplied URL
│   │   │                           #   may reach an `href` (http/https only)
│   │   ├── libraryMatch.js         # libraryMatch — 'same' (id, or name AND known year)
│   │   │                           #   refuses an add; 'possible' (name, a year unknown)
│   │   │                           #   adds with a note; never refuse by name alone (a
│   │   │                           #   remake is not its original, FE-3). Deliberately
│   │   │                           #   stricter than catalog.js's merge rules — see header
│   │   ├── loginErrors.js          # loginErrorMessage — a 429 lockout or an outage must
│   │   │                           #   never read as "wrong password" (FE-4)
│   │   ├── focusTrap.js            # handleModalFocusTrap — the ONE Tab trap (FE-7), React-free
│   │   │                           #   for its import() test; wraps from the container too
│   │   ├── useDialogFocus.js       # The ONE dialog focus hook (FE-19): focus in on open (the
│   │   │                           #   SAFE action for an alertdialog), back to the opener on
│   │   │                           #   close (else the list, else the page heading — never
│   │   │                           #   <body>), and the trap. Every role=dialog/alertdialog
│   │   │                           #   uses it; runtime.test.js pins that, and bans focusing
│   │   │                           #   on a setTimeout
│   │   ├── api.js                  # The ONE client for our API (FE-16): API_BASE and an
│   │   │                           #   axios.create() instance owning BOTH interceptors (the
│   │   │                           #   CSRF header on /api/ only -- never an Authorization
│   │   │                           #   header, SEC-14; a 401 ends the session while one exists),
│   │   │                           #   plus probeSession() and serverLogout(). Pages
│   │   │                           #   import { api, API_BASE }; only this file imports
│   │   │                           #   axios (pinned). Touches `window` at module scope, so
│   │   │                           #   helpers.test.js must never import it
│   │   ├── SharedLibrary.jsx       # Shared-library page (moved into src/, FE-9)
│   │   ├── gameStatus.js           # STATUSES + the unreleased/normalise helpers the search
│   │   │                           #   and library pages share (pages never import App.jsx)
│   │   ├── pages/                  # Pages extracted from App.jsx, one per change (FE-10):
│   │   │   ├── LoginPage.jsx           #   sign-in; LoginPage.test.jsx pins FE-4/SEC-7/FE-14
│   │   │   ├── UserManagementPage.jsx  #   admin user table, dialogs, LDAP sync
│   │   │   ├── SystemStatusPage.jsx    #   the six dependency probes (admin)
│   │   │   ├── SettingsPage.jsx        #   SMTP/push/LDAP/API keys (admin) + Diagnostics
│   │   │   ├── SearchPage.jsx          #   catalog search; SearchPage.test.jsx pins FE-2
│   │   │   ├── LibraryPage.jsx         #   the library; LibraryPage.test.jsx pins FE-1/5/6/23/24
│   │   │   ├── CalendarPage.jsx        #   release calendar
│   │   │   ├── AccountPage.jsx         #   My Account: channels, reminders, API tokens
│   │   │   └── ComputersPage.jsx       #   paired computers, their games, requests (AG-4); the
│   │   │                               #   installer download and "Update available" (AG-6 part 2)
│   │   ├── agentText.js            # The Computers page's words: sizes, "ago", request states
│   │   ├── RestorePanel.jsx        # AG-5: the inline "restore this backup?" in the game dialog.
│   │   │                           #   The server's restore-summary is the ONLY confirmation (R9)
│   │   ├── SaveQuotaDialog.jsx     # AG-6: User Management's "Backup storage" dialog (an account's
│   │   │                           #   quota in decimal GB, or back to the default)
│   │   ├── *.test.jsx              # COMPONENT tests: Vitest + jsdom + Testing Library
│   │   │                           #   (`cd frontend && npm test`, run by frontend-quality).
│   │   │                           #   They replace test/runtime.test.js's source-text shape
│   │   │                           #   pins one by one (UP-20). devDependencies only: nothing
│   │   │                           #   here reaches the nginx image
│   │   ├── ApiDocsPage.jsx         # The API Reference page: Swagger UI over the live v2
│   │   │                           #   contract from GET /api/openapi/v2, so the page and CI
│   │   │                           #   validate the SAME document. VENDORED, never CDN-loaded:
│   │   │                           #   frontend/nginx.conf sets `script-src 'self'`. Lazily
│   │   │                           #   imported — it is the largest chunk in the build by far
│   │   ├── ApiTokensSection.jsx    # My Account -> API Tokens. Mint/list/revoke, and the
│   │   │                           #   password re-prompt (sudo mode); the plaintext is
│   │   │                           #   shown ONCE and cannot be recovered
│   │   ├── MobileAppSection.jsx    # My Account -> Android App (MOB-40): a HEAD on the fixed
│   │   │                           #   /download/gametracker.apk decides between the download
│   │   │                           #   button, "not published yet" (404) and "could not check";
│   │   │                           #   never offers a download that would save a 404 page.
│   │   │                           #   The link carries the file's ETag as ?v= (apkLink.js,
│   │   │                           #   MOB-46): Cloudflare rewrites the APK's no-cache to a
│   │   │                           #   4-hour browser cache, which served phones OLD builds
│   │   ├── apkLink.js              # APK_PATH and the ?v=<ETag> download address (MOB-46)
│   │   ├── AgentDownloadSection.jsx # Computers -> "Download the Windows agent" (AG-6 part 2):
│   │   │                           #   MobileAppSection's HEAD check and ?v=<ETag> link, the
│   │   │                           #   SmartScreen line, and the published version for each
│   │   │                           #   computer's "Update available" (agentDownload.js)
│   │   ├── main.jsx                # React entry point
│   │   ├── index.css               # Reset + document-level defaults (App.css is the theme)
│   │   ├── contexts/
│   │   │   └── ToastContext.jsx    # Global toast notification context
│   │   └── styles/
│   │       ├── Toast.css
│   │       └── ApiDocs.css         # Swagger UI restyled into the glassmorphism theme
│   ├── nginx.conf                  # Serves the SPA + proxies /api to the backend
│   ├── vite.config.js              # Dev server + /api proxy for local development
│   ├── eslint.config.js
│   ├── package.json
│   └── Dockerfile                  # Frontend image (multi-stage: Node build → Nginx)
├── mobile/                         # The Android companion app (Kotlin), moved into this repo.
│                                   #   Its own mobile/CLAUDE.md and mobile/ROADMAP.md (MOB-*).
│                                   #   The v1 client the freeze exists for: the Android gate in
│                                   #   test/ checks its models and routes. Excluded from the
│                                   #   backend image by .dockerignore (the smoke stage proves it)
├── agent/                          # The Windows game-save agent (ROADMAP AG-*): PLAN.md is the
│                                   #   design and the owner's decisions, SPIKE.md what Ludusavi
│                                   #   0.31 really does. SAVE_DETECTION.md: how a scan links
│                                   #   Ludusavi's titles to installed games, and the partly open
│                                   #   "many games show no saves" problem (AG-7 links by hand). Key rule from the spike: Ludusavi does
│                                   #   NOT confine a restore (a tampered backup writes anywhere),
│                                   #   so the agent checks `restore --preview` before restoring.
│                                   #   Excluded from the backend image by .dockerignore.
│   │                               #   README.md: layout, CLI, the rules the code keeps, the
│   │                               #   Ludusavi pin and how to upgrade it
│   ├── src/GameTracker.Agent.Core  # Everything but a UI: Api/ (server client, pairing as a
│   │                               #   browser does it, https-or-loopback only, no redirects),
│   │                               #   Games/ (launcher scanners, bounded VDF parser), Ludusavi/
│   │                               #   (the runner: exe hashed from a held handle, ArgumentList,
│   │                               #   stdin closed; the YAML config: every value quoted, custom
│   │                               #   folders as ESCAPED globs), Backup/ (deterministic pack,
│   │                               #   chunked upload), Storage/ (%LOCALAPPDATA%, DPAPI token,
│   │                               #   flushed atomic JSON), AgentService (scan, backup, the
│   │                               #   heartbeat loop; a claimed command is ALWAYS answered;
│   │                               #   a failed scan keeps the last known saves),
│   │                               #   Automation/BackupAutomation (AG-6: the scheduled and
│   │                               #   after-exit passes, backoff, resume of a cut-short pass,
│   │                               #   over IAutomationHost; it calls the ONE backup loop),
│   │                               #   AgentSetup (pairing and folder rules, shared by hosts).
│   │                               #   Games/GameLinks (AG-7): the ONE rule for a game linked
│   │                               #   by hand to saves found under another title (one game to
│   │                               #   one title, a link beats a name match, never a custom game).
│   │                               #   Ludusavi/ILudusavi (the seam the tests stub),
│   │                               #   ManifestStore (the pinned manifest: hash-checked, HELD
│   │                               #   open for the run), SecondaryManifests (finds a planted
│   │                               #   .ludusavi.yaml and stops every run). Restore/ (AG-5):
│   │                               #   Ludusavi does not confine a restore, so the agent unpacks
│   │                               #   the outer archive itself, builds an allow-list from the
│   │                               #   PARSED pinned manifest (placeholders resolved, junctions
│   │                               #   followed), checks `restore --preview` against it, takes a
│   │                               #   `before_restore` safety backup, calls /start, then runs
│   │                               #   `restore --force` with the SAME config and staging. Any
│   │                               #   refusal is `unsafe_archive`, nothing written.
│   │                               #   agent/manifest-rules.json is the ONE rule for which
│   │                               #   manifest locations a restore may never write; the agent
│   │                               #   embeds it, ci/audit-manifest.js reports what it drops.
│   │                               #   A restore also refuses: a link on the way to a target
│   │                               #   that leads nowhere or cannot be followed; a save zip
│   │                               #   whose entries are not the size they claim (the agent
│   │                               #   counts them itself), ZIP64 or encrypted; any
│   │                               #   <winPublic>/<winProgramData> or whole-install-folder
│   │                               #   target. Targets are checked twice: at the preview and,
│   │                               #   links resolved, right before `restore --force`. The
│   │                               #   safety backup skips unchanged saves only while their
│   │                               #   last backup is still on the server
│   │                               #   FileLog: agent.log,
│   │                               #   1 MB + one rotation, tokens/cookies/JWTs masked
│   ├── src/GameTracker.Agent.Cli   # gt-agent: a thin host. Exit 0 ok, 1 failed, 2 usage, 3 not paired
│   ├── src/GameTracker.Agent.Window # GameTrackerAgent.exe: WPF window + tray over AgentRuntime.
│   │                               #   --self-test renders it over sample data and fails on any
│   │                               #   binding error (agent.yml prints the screens as PNGs).
│   │                               #   --uninstall [--quiet] [--remove-data]: Windows' uninstaller
│   ├── src/GameTracker.Agent.Setup # AG-6 part 2: GameTrackerAgentSetup.exe, the installer (a
│   │                               #   thin host over Core/Install). Per user, no admin, payload
│   │                               #   embedded (self-contained window + CLI + pinned Ludusavi
│   │                               #   and its pinned manifest, re-checked against the pins). Never a downgrade, never under
│   │                               #   a running agent, never writes the data folder. Core/Updates
│   │                               #   reads /download/gametracker-agent.json and only SAYS a newer
│   │                               #   version exists (window banner, gt-agent status); the button
│   │                               #   opens the browser. The agent never downloads or runs one
│   ├── tests/                      # xunit: no network, registry or Ludusavi. `cd agent && dotnet test`
│   ├── ludusavi.json               # THE Ludusavi pin (version, URL, zip + exe SHA-256). The
│   │                               #   all-zero placeholder is refused by the agent and the tests
│   └── ci/check-backup.js          # CI only: opens a stored backup and checks its contents
├── mcp/                            # The MCP server — a SEPARATE container and a separate
│                                   #   npm package. Exposes 16 task-shaped tools over
│                                   #   /api/v2 for AI clients. HOLDS NO CREDENTIALS: every
│                                   #   request must carry its own Bearer PAT, which it
│                                   #   forwards unchanged, so authorization stays the
│                                   #   backend's and reaching the port grants nothing.
│                                   #   Stateless — a fresh McpServer per request, token
│                                   #   closed over, nothing retained between callers.
│                                   #   DELIBERATELY EXCLUDES user management, settings,
│                                   #   token administration and instance-wide jobs, even
│                                   #   with an admin token. Tool inventory is PINNED in
│                                   #   mcp/test/tools.test.js like the route tiers are.
│                                   #   Transitive pins go in mcp/package.json `overrides`,
│                                   #   with a CARET not the backend's `>=`: npm overrides
│                                   #   BYPASS the parent's range silently, so `>=3.1.5` on
│                                   #   fast-uri resolved 4.1.2 — a major past ajv's ^3.0.1,
│                                   #   under the SDK's input validator, to fix a URI CVE.
│                                   #   Pin inside the major the advisory names.
│                                   #   Runs node:22-slim, floor >=22; HARD minimum 19 — the SDK's HTTP
│                                   #   transport calls the GLOBAL crypto.randomUUID(), and
│                                   #   globalThis.crypto is only exposed from Node 19. On
│                                   #   node:18-slim /health answered 200 while EVERY MCP
│                                   #   call returned -32700 for a full deploy cycle
├── openapi/
│   └── gametracker-v2.yaml         # The v2 contract, OpenAPI 3.1, 46 operations, ALL of them
│                                   #   now live (`x-implemented: true`). It is the SOURCE for
│                                   #   the routes, not a description of them: the drift gate in
│                                   #   api-surface.test.js fails if an operation is marked
│                                   #   implemented without a route, OR a v2 route exists that is
│                                   #   not such an operation. Validated by test/openapi.test.js.
│                                   #   NO spec for v1: a faithful one would generate a client
│                                   #   carrying three naming conventions, {success:true} as
│                                   #   every mutation's return type and a degradation flag in
│                                   #   a header — worse than none. See API_V2_DESIGN.md
├── API_V2_DESIGN.md                # The 14 contract decisions the spec implements, each with
│                                   #   the v1 defect it corrects. Read BEFORE editing the spec
├── [Docs]:
│   ├── README.md                   # Setup, API reference, operations
│   ├── OPERATOR_RUNBOOK.md         # Host-only steps code cannot take: SEC-13 audit,
│   │                               #   UP-24 settings-directory migration, UP-25 disk
│   ├── SECURITY_HARDENING_2026-07.md  # Threat history + operational runbook (authoritative)
│   ├── PRODUCTION_CHANGELOG.txt    # Record of changes promoted from staging
│   ├── SECURITY_FIXES.md           # Historical — early credential-validation fix
│   ├── NOTIFICATION_FIXES.md       # Historical — notification system rework
│   └── RELEASE_STATUS_UPDATE.md    # Historical — unreleased→wishlist transition
└── [Utility scripts]:
    ├── create-local-admin.js
    ├── create-api-token.js
    ├── reset-root-password.js
    ├── update_library_prices.js
    ├── refresh_igdb_token.js
    ├── backfill_steam_app_ids.js
    ├── backfill_ldap_display_names.js
    ├── test_ldap_sync.js
    ├── audit_ldap_hashed_accounts.js   # SEC-13: read-only list of possible pre-P0-1 takeovers
    └── run_notifications.js
```

### Architectural Pattern
- **Full-stack monolith**: All backend logic lives in a single `index.js`
- **Single-page application**: React Router over `App.jsx` (the shell and routes),
  `src/pages/*` (the pages extracted from it verbatim, one per change, FE-10), and the
  three page files that were always separate (`StatsPage`, `SharedLibrary`, `ApiDocsPage`)
- **File-based config**: Runtime settings (SMTP, LDAP, Telegram, API keys) in `settings.json`,
  read through a cached `loadSettings()` that revalidates on the file's mtime
- **Stateless API**: JWT-based authentication — no server-side session state. The token carries
  identity; **privilege is re-read from the database on every request**, so revoking admin or deleting
  an account takes effect immediately rather than at token expiry.

> **Schema changes go in `migrations/`, nowhere else.** `schema-migrate.js` applies the numbered
> `.sql` files in order, each in its own transaction, recording them in a `schema_migrations` table.
> **Any failure is fatal and rolls back** — the backend refuses to serve traffic against a schema it
> could not verify. Add a new numbered file; never edit one that has already been applied, and never
> issue DDL from a route handler.
>
> This replaced `initializeSchema()`, where `ALTER TABLE` statements raced the `CREATE TABLE`s on a
> fresh database and their empty error callbacks swallowed the failures — silently shipping installs
> missing `backlog_order`, `telegram_chat_id`, `ntfy_url` and `gotify_url`. Postgres removes the race,
> but the swallowing was the real defect. Do not reintroduce a "log and continue" migration path.
>
> **Every migration must leave the PREVIOUS release able to run.** A failed deploy rolls back
> to the previous images automatically, but it cannot roll back a schema. The previous backend
> boots on the newer schema, because it only applies files it knows. So a migration must ADD:
> drop or rename a column only in a later release than the one that stopped reading it.

> **`/api/v2` routes go on `v2Router`, BELOW the `v2Router.use(patRequired)` line, and are
> PAT-only.** "Below" is load-bearing: Express matches layers in stack order, so a route
> registered above that line runs with no authentication at all. `test/api-surface.test.js`
> models this — it credits middleware by stack position, and an earlier version that
> credited it by router membership reported such a route as authenticated. It refuses a
> session JWT deliberately: a JWT carries no scope, so accepting one would
> make the admin boundary bypassable by logging in with a password. `tierOf()` reports these
> as `pat`, a distinct tier from `auth` — folding them together would hide exactly that.
>
> The spec is the SOURCE: an operation marked `x-implemented: true` in
> `openapi/gametracker-v2.yaml` must exist on the router, and every v2 route must be such an
> operation. Both directions are enforced. All 46 are now implemented, so the practical
> effect is that a NEW v2 route requires a spec change first.
>
> **`requireAdminScope` is repeated per admin route, never applied with a path-scoped
> `v2Router.use('/users', ...)`.** Both work at runtime; only one is visible to the gate,
> which credits a `.use()` to a route only when it is mounted at the router root —
> deliberately, because attributing a path-scoped middleware to every route in a router is
> exactly the fail-open reporting that gate was once fixed for. It reads
> `req.user.can_manage_users`, which `authService.authorize()` has ALREADY narrowed by the
> token's scopes: an admin ACCOUNT presenting a library-scoped token is not an admin here.
> Re-deriving that from `req.auth.scopes` would be a second copy of the scope rule.
>
> **One sanctioned exception to "decisions live in services": migration 011's trigger**
> (`save_backups_fail_open_restores`), which closes the restores naming a backup as it is
> deleted. It is in the database only so the PREVIOUS release, which deletes backups without
> knowing the rule, cannot violate the CHECK or deliver a restore with no backup after a
> rollback. Its codes and its 30-minute window are pinned equal to `services/commands.js` in
> `test/runtime.test.js`. Do not take it as precedent: a rule goes in a trigger only when
> rollback safety cannot be had any other way.

> **The v2 adapters own no rules.** Where one calls two services in sequence
> (`POST /library/games` resolves then stores; `PATCH /settings` writes two stores) the
> DECISIONS live in the services — `catalog.resolveGame`, `library.addResolvedGame` — and the
> adapter only sequences them. A `?? 'wishlist'` in the handler is the shape of the mistake:
> it would silently demote a game already in the library on every re-add.

> **Every new route must be added to `test/api-surface.test.js`.** It walks the live Express
> router and asserts the authorization tier of all 111 routes — public / auth / browser-session /
> owner-or-admin / admin / self-only / pat / pat-library / pat-agent / pat-admin — derived from the middleware chain, not from the path. CI
> fails on a route that is not in the inventory, on a tier that changed, and on any
> unauthenticated route outside the two-item allowlist (`GET /api/health`,
> `POST /api/auth/login`).
>
> The ten tiers are not decoration. `browser-session` (authRequired + `cookieSessionOnly`,
> SEC-14) is distinct from `auth` so its guard is asserted: recorded as `auth`, deleting the
> guard would let a Bearer script read `/api/auth/session` with the table green.
> `pat` is distinct from `auth` because folding them together
> would hide the fact that `/api/v2` refuses session JWTs, which is the whole admin boundary;
> `pat-library` is distinct from `pat` because a v2 route with NO scope guard looks exactly like
> a library route otherwise — a new v2 route needs `requireLibraryScope` or `requireAdminScope`,
> and plain `pat` is accepted only for the one `as-started` operation the spec pins;
> `pat-agent` (`requireAgentScope`) is a paired computer's own API under `/api/v2/agent/*`,
> and the spec ties `x-required-scope: agent` to that path prefix in both directions;
> `self-only` is distinct from `owner-or-admin` because a shared library is a consent
> relationship between two accounts and is the one place an administrator gets no bypass.
>
> **Call `db.promises.*` through the module when the SQL TEXT is itself the safety property.**
> `users.js#listAll` (the column allowlist), `library.js#listOwnGames` (the five-column
> projection) and all of `services/auth.js` (owner-scoping in the `WHERE`, `token_hash` absent
> from the listing) do this so a test can stub `db.promises.get/run/all` and assert the
> statement that was actually issued. Asserting an exported constant instead proved nothing:
> rewriting `listAll` to `SELECT *` would have shipped every credential and the bcrypt hash
> with the suite green.
>
> **The trap:** a DESTRUCTURED binding is not interceptable. `library.js`, `shares.js`,
> `notifications.js` and `jobs.js` capture `get`/`run`/`all` at module load, so a test that
> stubs `db.promises.get` expecting to observe one of those gets a **silent false pass** — the
> stub is installed, never called, and the assertion runs against seeded data. This already
> happened once: the first auth tests hit the real database (`ENOTFOUND db`) because
> `services/auth.js` destructured.
>
> New services use the module form throughout; destructuring is the legacy shape. Don't
> convert files wholesale — where no test asserts the SQL it buys nothing.

> **A change to a v1 response shape must be reflected in `test/api-contract.test.js`, and is
> almost certainly wrong.** That file pins the shapes clients bind to — the library row's
> duplicated `steamAppId`/`crackStatus` aliases, the five-column `/api/user/me/games`
> projection, the source-prefixed string `game_id`, and the `{error: string}` envelope. The
> aliases in particular look like redundancy and exist only because clients read both
> spellings; deleting them is a one-line "cleanup" that breaks the Android app silently.
> Key sets are asserted for EXACT equality, so an added field fails too — that is deliberate,
> since an accidentally-added field leaks whatever it holds.
>
> It cannot see the Express adapters: a service can honour every shape while a handler wraps
> it in something else. Proving the wire format needs the smoke-test stage.

> This exists because authorization here has repeatedly been decided by omission: a route under
> `/api/admin/` that is not admin-gated, two different ownership rules on the same path prefix,
> debug endpoints shipped to production. A missing middleware looks exactly like a route nobody
> has read yet. When the test fails it is usually right — record the intended tier, don't
> loosen the assertion.
>
> `requirePermission()` returns a **named** middleware carrying `.requiredPermission`. Both are
> load-bearing for that check: an anonymous closure made every admin route indistinguishable
> from a merely-authenticated one.

> **Background schedulers go through `scheduleWhenServer()`, never `cron.schedule()`
> directly** — and anything else that must not happen on import (the schema migration,
> the root-user seed, the startup CrackWatch sweep) goes behind `isServerProcess`.
>
> `index.js` is `require`d by the operator scripts for its exports. When `cron.schedule()`
> ran at module scope, importing it registered all three cron jobs; node-cron's timers keep
> the event loop alive, so `run_notifications.js` printed "complete", closed the pool and
> then hung forever. The 04:00 CrackWatch job touches no database, so a stray process really
> did run a full unrequested sweep. `migrateOrExit()` was worse: a maintenance script
> migrated production's schema as an import side effect.

> **`user_games.game_id` is TEXT, not a number.** Search emits ids like `igdb_12345` / `rawg_999`
> and the frontend posts them verbatim. The old SQLite column was *declared* `INTEGER` and stored
> strings anyway, which only worked because of SQLite's flexible typing. Anything that compares,
> joins or indexes `game_id` must treat it as text.

---

## Database Schema

### `users`
| Column | Type | Notes |
|---|---|---|
| id | PK | Auto-increment |
| username | TEXT UNIQUE | Normalized to lowercase |
| password | TEXT | bcrypt hash; NULL for LDAP users |
| can_manage_users | INTEGER | Admin flag (0/1) |
| email | TEXT | For notifications |
| ntfy_url | TEXT | Per-user ntfy **server URL** (My Account); falls back to global default if empty |
| ntfy_topic | TEXT | User-specific ntfy topic (personal, set in My Account) |
| gotify_url | TEXT | Per-user Gotify **server URL** (My Account); falls back to global default if empty |
| gotify_token | TEXT | User-specific Gotify app token (personal, set in My Account) |
| telegram_chat_id | TEXT | User-specific Telegram chat ID (personal, set in My Account) |
| created_at | TEXT | ISO timestamp |
| origin | TEXT | `local` or `ldap` |
| display_name | TEXT | LDAP sync or manual |
| shares_library | INTEGER | Library sharing toggle (0/1) |
| notification_days | TEXT | JSON array of days-before-release to send reminders (e.g. `[0,7,30]`) |

### `user_games`
| Column | Type | Notes |
|---|---|---|
| id | PK | Auto-increment |
| user_id | FK → users.id | |
| game_id | **TEXT** | External API game ID — a STRING like `igdb_12345`, never numeric. Was declared `INTEGER` under SQLite and stored strings anyway |
| game_name | TEXT | |
| cover_url | TEXT | Image URL |
| release_date | TEXT | YYYY-MM-DD. **The row's own date decides its status, never the request's — and `unreleased` is a conclusion that date licenses, never a status a caller may pick** (the decision runs through `statusForDate`; both halves were D7, v1's worst trap). `upsertGame` reads it and derives the status through `effectiveReleaseDate`; the column is in the upsert's `DO UPDATE` list but cannot be overwritten, because the value bound IS the stored date whenever there is one. It only ever FILLS a row that had none -- or replaces a value that is not a readable date at all, which is the single exception and exists because such a row was otherwise pinned to `unreleased` forever. Changing a READABLE stored date is the metadata refresh's job, never a re-add's |
| status | TEXT | `wishlist`, `playing`, `paused`, `done`, `backlog`, `unreleased`. CHECK-constrained since migration 002 (014 added `paused`: a game started and put on hold, whose play time `services/stats.js` stops counting); the API also allowlists it. Was unvalidated, which is how a `Done` row reached production |
| steam_app_id | TEXT | For Steam price lookups |
| last_price | TEXT | Formatted price string (e.g., "₪59.99") |
| last_price_updated | TEXT | ISO timestamp |
| crack_status | TEXT | `cracked`, `uncracked`, `unknown` |
| backlog_order | INTEGER | Drag-and-drop position (backlog only) |
| added_at | TEXT | ISO timestamp, added by migration 004. **Nullable and never backfilled** — NULL means "unknown", not "old". Set on INSERT only; absent from the upsert's `DO UPDATE` list so re-saving does not reset it. Ordered reads must say `NULLS LAST` explicitly |

> **`SELECT *` feeds the frozen v1 library response.** `listGamesWithAliases` selects every
> column, so a new column on `user_games` lands on the wire automatically — that is how
> `added_at` joined v1's response without a decision being made. `test/api-contract.test.js`
> did not catch it because it asserts key equality against a hand-built literal passed to
> `withAliases`, never a real row. **This is the standing argument against adding columns
> here**: status history went into its own table (005) partly for this reason.

### `user_game_status_events`
| Column | Type | Notes |
|---|---|---|
| id | PK | Auto-increment |
| user_id | FK → users.id | `ON DELETE CASCADE` — deleting an account takes its history |
| game_id | **TEXT** | Same rule as `user_games.game_id`. **Deliberately NO foreign key to `user_games`**: a composite FK would cascade history away when a game is removed, and "I finished 12 games this year" must not become 11 because one was tidied up |
| from_status | TEXT | NULL = the game was added. The CHECK's `IS NULL` disjunct is **mandatory** — see migration 002 |
| to_status | TEXT | CHECK-constrained to the same six values (014 added `paused`) |
| changed_at | TIMESTAMPTZ | Not TEXT, unlike every date on `user_games`: no existing client consumes it, and `date_trunc`/range predicates need a real type |
| source | TEXT | `user` / `release_sweep` / `metadata_refresh` / `backfill` |

> **`source` is the column the whole feature rests on.** The 08:00 sweep promotes
> `unreleased → wishlist` when a date passes — **nobody did anything**. One library here has
> 58 unreleased games, so a single nightly run would otherwise post the largest number on
> the statistics page. Every achievement query filters `source = 'user'`.
>
> **Deliberately not seeded.** There is no honest `changed_at` for pre-existing rows, so the
> table starts empty and the statistics page states its own coverage. Same reasoning as 004,
> quoted there: a fabricated timestamp is indistinguishable from a real one afterwards.
>
> **Written in ONE place** — `library.js#recordStatusEvent`, called by all five status write
> paths, which drops no-op re-saves (`from === to`). Callers already inside a transaction
> pass their `tx` so the event and the write it describes commit together.

### `sent_reminders`
| Column | Type | Notes |
|---|---|---|
| user_id | FK → users.id | `ON DELETE CASCADE` |
| game_id | **TEXT** | Same rule as `user_games.game_id`; no FK, so a reminder stays sent if the game is re-added |
| type | TEXT | The threshold: `30days`, `7days`, `0days` |
| sent_at | TIMESTAMPTZ | |

> **The primary key `(user_id, game_id, type)` IS the dedupe.** `services/jobs.js#REMINDER_LOG`
> claims a reminder with `INSERT … ON CONFLICT DO NOTHING RETURNING` BEFORE sending and releases
> the claim when no channel delivered, so exactly one sweep in any process wins. It replaced
> `sent_notifications.json`: one in-memory copy per process, checked then marked, so the cron,
> the admin route and `run_notifications.js` overlapping each sent the reminder (ROADMAP CC-3/4).

### `agents` and `agent_games` (migration 008, ROADMAP AG-2b)
| Table | Notes |
|---|---|
| `agents` | One paired Windows computer. `token_id` is UNIQUE, FK to `api_tokens` **ON DELETE CASCADE**: the computer's identity IS its token, so revoking the token unpairs it. `user_id` cascades with the account. `last_seen_at` decides "online" (90 s, `services/agent-presence.js#ONLINE_WINDOW_MS`, its own module so `agents.js` and `commands.js` need not require each other). `summary` is the last heartbeat's validated counts (JSONB) |
| `agent_games` | What the computer reported as installed. Replaced wholesale by each report; `(agent_id, game_key)` primary key; `game_key` is TEXT; cascades with the agent and the account |

### `save_backups` and `save_uploads` (migration 009, ROADMAP AG-2b part 2)
| Table | Notes |
|---|---|
| `save_backups` | One stored backup. Belongs to the ACCOUNT: `agent_id` is **ON DELETE SET NULL** (unpairing keeps the backups; `agent_name` remembers which computer made it), `user_id` cascades. `sha256` is the SERVER's hash and names the file `<SAVES_DIR>/<user_id>/<sha256>`, so two backups of identical content share one file |
| `save_uploads` | An upload in progress: an unguessable 32-hex id, the declared size and hash, `received` chunk indexes, `expires_at` (an hour after the last chunk). Cascades with the computer AND the account; the sweeper deletes the staging files the cascade cannot |
| `save_quotas` | Migration 013 (AG-6). An account's quota in bytes, set by an administrator (`PUT /api/users/:id/save-quota`, admin tier; `{"quotaBytes": null}` deletes the row). No row = the default, 5 GB. 0 is allowed and means "no new backups". Its own table, not a `users` column, so no admin listing can put it on the wire. Lowering it deletes nothing |

> **Retention (AG-6)**: `services/saves.js#applyRetention` runs inside the completing
> transaction and deletes the completing COMPUTER's unpinned backups of that game beyond
> its newest 10 (`KEEP_PER_GAME`). It never deletes:
> - anything under 7 days old (`RETENTION_FLOOR_MS`): hourly backups of ransomware-encrypted
>   saves must not push out every good one before anyone notices (CISO);
> - another computer's backup, so one compromised PC cannot erase the others';
> - a backup an open command names, by `commands.js#OPEN_COMMAND_SQL`, the ONE liveness
>   rule (a lapsed command protects nothing; Architect).
>
> `NOT pinned` is on the OUTER DELETE as well, because a pin committing during the
> DELETE's lock wait is only re-checked there. A completion whose content equals the
> SAME computer's newest backup of the game returns THAT backup (locked FOR KEY SHARE)
> instead of inserting a row. Files go after
> the commit, through the same `removeIfUnreferenced` as a delete. `pinned` (migration 009) is
> set by the owner through `PUT /api/user/me/backups/:id/pin` (browser-session).

> **A cascade removes rows, never files.** The hourly sweeper (`services/saves.js#sweep`,
> scheduled in `index.js`) is what reclaims the disk: expired uploads, staging files with no
> row (older than 10 minutes), and blobs no backup points at. Everything that adds or
> removes a blob holds `pg_advisory_xact_lock(LOCKS.SAVE_BLOBS, user_id)`.

> Nothing for the agent goes on `user_games` (its `SELECT *` feeds the frozen v1 response).

### `agent_commands` (migration 010, ROADMAP AG-2b part 3)
| Column | Notes |
|---|---|
| `kind` | CHECK `restore` / `backup` / `rescan`. An OPEN restore MUST name `backup_id` (a finished one may have lost it, migration 011), nothing else may (CHECK); a backup must name `game_key` |
| `backup_id` | FK `save_backups` **ON DELETE SET NULL** (migration 011): a FINISHED restore keeps its history row. An unfinished restore naming the backup is failed by a BEFORE DELETE trigger on `save_backups` (`backup_deleted`, or the `expired`/`timeout` it already read as), so even the previous release never delivers a restore with no backup. The CHECK allows a NULL only on a finished restore |
| `user_id`, `agent_id` | Both cascade: unpairing or deleting the account drops its commands |
| `state` | `pending` → `claimed` (by a heartbeat) → `succeeded` / `failed`. `expires_at` (5 min) bounds `pending`; a claim older than 30 min reads as `timeout`. Neither is written back: `commandView` folds them on read |
| `started_at` | Migration 012 (AG-5). Set by `POST /api/v2/agent/commands/:id/start`, which a computer sends before it replaces any file. A started command cannot be cancelled (a 409 `{error}`), and its backup cannot be deleted while it runs (`commands.refuseDeletingRunningRestore`, called inside `saves.deleteForOwner`'s transaction, 409), so a restore recorded as cancelled or `backup_deleted` never touched the saves. `start` is refused 20 min after the claim (`START_DEADLINE_MS`), leaving a granted start at least 10 min to report before `timeout`. `startedAt` joined the v1 command view: `/api/user/me/commands` and the cancel route are browser-session routes whose only client is the SPA, so this added field breaks no client (pinned in api-contract) |
| `error_code` | CHECK `^[a-z_]{1,40}$`; from the agent, the service accepts only `commands.ERROR_CODES`. The server writes its own: `cancelled` (the owner), `backup_deleted` (the trigger); `expired`/`timeout` are folded on read (`SERVER_ERROR_CODES`) |

### `user_shares`
| Column | Type | Notes |
|---|---|---|
| from_user | TEXT | FK → users.username |
| to_user | TEXT | FK → users.username |
| shared_at | TEXT | ISO timestamp |

---

## External API Integrations

| API | Purpose | Auth |
|---|---|---|
| **IGDB** (igdb.com) | Primary game search + metadata | `IGDB_CLIENT_ID` + `IGDB_BEARER_TOKEN` (Twitch OAuth — expires ~60 days) |
| **RAWG.io** | Secondary game search + metadata | `RAWG_API_KEY` |
| **TheGamesDB** | Tertiary game source + box art | `THEGAMESDB_API_KEY` (optional) |
| **Steam Store API** | Game pricing by region | No auth (public) |
| **CrackWatch** | DRM/crack status (daily cached) | No auth (public) |
| **SMTP** | Email notifications | Configured in `settings.json` |
| **ntfy.sh** | Push notifications | Server URL in `settings.json`; per-user topic in `users.ntfy_topic` |
| **Gotify** | Self-hosted push notifications | Server URL in `settings.json`; per-user token in `users.gotify_token` |
| **Telegram Bot API** | Push notifications via Telegram | Bot token in `settings.json`; per-user chat ID in `users.telegram_chat_id` |
| **LDAP/Active Directory** | Enterprise authentication | Bind DN + password in `settings.json` |

### API Key Management
API keys for IGDB, RAWG, and TheGamesDB can be managed in two ways:
1. **Environment variables** (`.env`) — set at deploy time, require container restart to change
2. **Admin UI** (Settings → API Keys) — stored in `settings.json` under `apikeys`, take effect immediately, override env vars

The `resolveApiKey(envName)` helper checks `settings.json → apikeys` first, then falls back to `process.env[envName]`.

**IGDB token expiry**: Twitch OAuth `access_token` values expire every ~60 days. Use **Settings → API Keys → Refresh IGDB Token** to auto-fetch a new token from Twitch using the stored Client ID + Client Secret — no redeploy needed.

---

## Authentication & Security

- **Local auth**: bcrypt-hashed passwords stored in Postgres
- **LDAP auth**: Supports Active Directory (`sAMAccountName`) and FreeIPA (`uid`); falls back to local auth on failure.
  **A directory login never claims `root`, `me`, or any row holding a local password hash — whatever
  its `origin`**
  (`user-rules.js#directoryClaimRefusal`) — for those names the directory's answer is ignored and the
  LOCAL password decides. It used to relabel the row `origin='ldap'` and sign a session carrying its
  admin flag. `ldap.requiredGroup` is an EXACT match: the group's full DN, or its bare cn compared
  with the first RDN of each `memberOf` (write a comma escaped exactly as the directory stores it,
  e.g. `game\, club`). It was a substring test, so `gamers` admitted `cn=gamers-denied`.
  **Prefer the full group DN** where users can create groups: a bare cn matches a same-named
  group in ANY OU (in FreeIPA that includes roles, privileges and permissions)
- **Sudo mode**: minting a PAT from the browser re-checks the password, because a token
  outlives the 12-hour session that created it. Local accounts verify with bcrypt; directory
  accounts verify with a real LDAP bind through `ldap-helpers.js#verifyLdapCredentials` — the
  SAME function the login route calls, so there is one implementation of resolve-DN-then-bind
  and not two. Rate limited per user id, in its own key namespace so it cannot consume the
  login budget, plus a SECOND independent budget (20 per 2 minutes) covering every attempt that
  reaches the directory — success included — because the password counter exempts faults and is
  cleared on success, so it cannot bound outbound load on someone else's domain controller.
  A directory FAULT (unreachable, ambiguous, unconfigured) answers 503 and never "incorrect
  password": the user cannot fix an outage by retyping. **`ldap.requiredGroup` is re-checked
  here**, because it is the one authorization signal that lives in the directory and is never
  mirrored into `users` — so the per-request privilege re-read cannot revoke it, and without the
  re-check a deprovisioned account turns its residual session into a token no admin can see or
  revoke. **This does not constrain a
  stolen ADMIN session** — an admin can reset their own password through `PUT /api/users/:id`
  without the old one and then mint. That is recorded rather than fixed, because requiring the
  old password there would add a required field to a frozen v1 route.
- **Personal access tokens (PATs)**: for scripts and the planned MCP, so nothing has to store the
  owner's password. Opaque `gt_pat_<base64url>`, SHA-256 hashed in `api_tokens` (never stored in
  plaintext — a database dump yields no working credentials), revoked by DELETEing one row. Two
  scopes for people, `library` and `admin`, plus `agent` for a paired computer (below). **A scope may only NARROW the privilege read from `users`,
  never grant it**: a library-scoped token held by an admin is not an admin, and an admin-scoped
  token held by a non-admin does not become one. **A stored scope this release does not know grants nothing**, and a
  token left with no known scope is refused (`parseScopes`, ROADMAP AG-2a): it used to read as
  `library`, so a rollback past a release adding a scope would have widened those tokens. **The two are independent — `admin` does not
  imply `library`** (ROADMAP SEC-12): on v2 an admin-only token reaches exactly the `admin`
  operations; on v1 exactly the `requirePermission`-gated routes — NOT `GET/POST /api/settings`,
  which decide admin inline and so refuse it (fail closed; use v2 `PATCH /settings`). The set is
  pinned in `test/api-surface.test.js`.
  **`agent` (ROADMAP AG-2b)** is a paired Windows computer's token: exactly `["agent"]`, never
  combined, never expiring, minted ONLY by `POST /api/user/me/agents` (browser session +
  password) in the same transaction as its `agents` row — `createToken` refuses it. It reaches
  `/api/v2/agent/*` (`requireAgentScope`, tier `pat-agent`) and nothing else: v1 refuses it
  everywhere, every other v2 route 403s it, and a session never holds it (`SESSION_SCOPES`).
  Revoking it, by anyone who can revoke tokens, unpairs the computer. v2 enforces it per route with `requireLibraryScope` (tier
  `pat-library`); v1's `authRequired` lets such a token reach only routes carrying a
  `requirePermission` guard, read from `req.route`, failing closed without one. The ONE rule is
  `services/auth.js#holdsScope`. `GET /api/v2/jobs/:jobId` alone is `x-required-scope: as-started`
  (`scopeForJob`: the scope of the call that started the job). Minted by `create-api-token.js`; accepted by v1's
  `authRequired` alongside JWTs (additive — no route or response shape changed). The login rate
  limiter lives inside the login route, so token auth never reaches it; that is deliberate, since
  5 retries from an MCP client would otherwise lock the owner out for 15 minutes.
  **Revocable by an ADMIN, not only by the owner**: `GET/DELETE /api/v2/users/:id/tokens`
  (+ `/:tokenId`) exist because blocking new mints is not revoking old ones — a token
  minted before its holder lost `ldap.requiredGroup` keeps working, and destroying it used
  to mean deleting the account and its library. The bulk delete answers 200 with a COUNT
  rather than 204: zero revoked is a success, and a 204 could not tell "revoked seven"
  from "revoked none", which is v1's `{success:true}` defect wearing a new status code.
  **The Android app holds one (MOB-9).** At a password sign-in with fingerprint unlock on, it
  mints a `library` token named "Android app · <model> · <time>", fixed 30-day expiry. The
  token is sealed by the biometric-bound key at once, or revoked. Sign-out revokes it. Its
  calls are pinned in `test/api-surface.test.js` (`ANDROID_ROUTES`: none may be admin-gated).
  Residual risks, recorded by the CISO design review:
  - A password change, local or in the directory, does NOT sign the phone out. Revoke the
    token in My Account.
  - Losing `ldap.requiredGroup` leaves it working for up to 30 days, unless an admin revokes it.
  - A library-scoped token can list and revoke its owner's OTHER tokens on v1. The app never
    does either; a backend fix (a PAT may revoke only itself) is a follow-up.
- **Browser session cookie (SEC-14, phase 1: server).** The SPA opts in at login with
  `{"session": "cookie"}`. The answer is then `{session: {...}}` plus
  `Set-Cookie: __Host-gt_session=<the same 12h JWT>; Path=/; HttpOnly; Secure; SameSite=Strict`,
  with no token in the body. Without the field, login is byte-for-byte the frozen `{token}` and
  sends no Set-Cookie: Android and scripts see nothing new. `services/session.js` owns it all.
  - **CSRF:** every cookie-authenticated request, of EVERY method, must carry
    `X-Requested-With: GameTracker`, and `Sec-Fetch-Site` if sent must be `same-origin`.
    Otherwise it gets a **403, never a 401** (a 401 signs the SPA out). The cookie login itself
    requires the header too. This works only while credentialed CORS stays OFF, which is pinned.
  - **Precedence:** any `Authorization` header alone decides. An invalid or non-Bearer one is a
    401 and never falls through to the cookie. The cookie takes a JWT only, never a PAT.
  - **A 401 on the cookie path clears the cookie,** so a rotated secret or a deleted user cannot
    loop the browser. A duplicated cookie name is refused.
  - **`/api/v2` never reads the cookie.** This is tested in `api-contract.test.js` and in the
    smoke stage.
  - **Two browser-only routes (the narrow door):** `GET /api/auth/session` (the privilege
    RE-READ from `users`, plus a server-clock `expiresIn`) and `POST /api/auth/logout` (clears
    the cookie, 204). Both sit behind `cookieSessionOnly`, tier `browser-session`.
  - **`SESSION_COOKIE_INSECURE=1`:** no `Secure`, plain `gt_session`, ONLY for a plain-HTTP LAN
    install. It WARNs on every boot. Any value other than unset, 0 or 1 is fatal.
  - **Known limitations:**
    - Logout clears the cookie but cannot revoke a COPIED JWT before its exp. HttpOnly makes
      copying one a device-compromise-level act.
    - An XSS can still USE the session while the tab is open. It cannot take it away, or mint
      a PAT without the password.
    - In insecure mode, a sibling subdomain can toss a cookie.
  - **Phase 2 (the SPA) is done.**
    - The page never holds the credential: `session.js` keeps the server's description of the
      session in memory, and the boot probe (`GET /api/auth/session`) restores it on reload.
    - A 5xx or network failure at boot shows "Can't reach the server", NEVER the login page.
    - Expiry runs on the server's `expiresIn`.
    - Sign-in and sign-out are broadcast to other tabs.
    - A pre-SEC-14 `token` in localStorage is deleted at boot, with a one-time "sign-in has
      been updated" line.
    - System Status warns when `cookieSecure` is false.
- **JWT tokens**: 12-hour expiry, signed with `JWT_SECRET`. **`JWT_SECRET` is required** — the backend fail-fasts (exits) if it is missing, `<16` chars, or the old `supersecretkey` default. Supplied via env (GitHub Actions secret → compose); rotating it invalidates all sessions.
- **Route authorization**: every `/api/user/:username/*` route requires `authRequired` + ownership (self-or-admin); data routes (search/price/crack-status) require auth; `GET/POST /api/settings` never exposes secrets and all server sections are admin-only to write. See `SECURITY_HARDENING_2026-07.md`.
- **Version discovery**: `GET /api/capabilities` (auth tier, NOT `/api/health`) returns
  `{serverVersion, apiVersions[], deprecations[]}`. v2 reports `available` (`V2_MOUNTED`).
- **Statistics**: `GET /api/user/:username/stats` (auth + owner-or-admin, the same tier as the
  library it summarises) returns the status-event summary from `services/stats.js`. On v1
  because the SPA cannot reach v2 — see the freeze note below. Carries `inProgress` as well
  as `completions`/`durations`: the library row says a game is `playing`, but only the event
  log knows since WHEN, which is what the card's elapsed badge reads.
- **Game history**: `GET /api/user/:username/games/:gameId/history` (same tier) returns one
  game's transitions for the detail modal. Returns EVERY `source`, unlike the achievement
  queries — a sweep promoting a game is exactly what a user opening the history wants
  explained. An unrecorded game is an EMPTY history, never a 404.
- **Spec discovery**: `GET /api/openapi/v2` (auth tier) serves `openapi/gametracker-v2.yaml`
  verbatim, so the SPA's API Reference page renders the same contract CI validates.

> **The freeze is about SHAPES, not about the route count.** An earlier revision of this file
> called `/api/capabilities` "the last route addable to v1", and that was wrong in a way worth
> recording: it read the freeze as a headcount. What the freeze actually protects is every
> existing client — no response shape changes, no route disappears, no status moves. A NEW
> route breaks nothing, because nothing calls it yet.
>
> The first two exceptions exist for the same reason and it is not a coincidence: **v2 cannot
> bootstrap itself.** `/api/v2` takes personal access tokens only, so the endpoint that says
> "v2 exists" and the endpoint that hands you the map of it both have to live on the surface a
> browser session can already reach. Serving the map through the door the map describes is a
> loop that never starts.
>
> **The third — `GET /api/user/:username/stats` — generalises that, and the general form is
> the rule from here on.** The SPA is a first-class client and it holds a session JWT.
> `/api/v2` is PAT-only BY DESIGN, and that is not a gap to be closed: a JWT carries no scope,
> so accepting one there would make the admin boundary bypassable by logging in with a
> password. A feature whose only client is the browser is therefore unreachable on v2 for a
> reason we intend to keep. It goes on v1.
>
> **That is a narrow door, not an open one, and these three conditions are all of it:**
>   1. The client is the **browser**. "It would be convenient", "the Android app is on v1" and
>      "a script could use it" are not — a script can hold a PAT, and v2 is where it goes.
>   2. It is a **new route**. No existing response shape may move; the freeze is about shapes.
>   3. **The logic lives in a service and the v1 route is an adapter over it**, as
>      `services/stats.js` is to its route in `index.js`. This is the load-bearing one:
>      without it the eventual v2 twin is a second implementation, and the whole point of the
>      service layer is that `/api` and `/api/v2` are two skins over one. A v1 route carrying
>      its own rules is the thing to reject — not the v1 route itself.
>
> Each still has to be recorded in `test/api-surface.test.js` with its tier like any other
> route.
>
> **A per-user abuse limit is not a "status move".** Three v1 routes answer 429 when a caller
> exceeds a budget no person reaches: `libraryWriteLimit` on `POST /api/user/:u/games`,
> `testNotificationLimit` on `POST /api/admin/test-notification`, and `crackCheckLimit` on both
> crack-status routes. That is within the freeze on three conditions: the body is the frozen
> `{error}` envelope, it carries `Retry-After`, and no existing status changes meaning for a
> request within budget. The limiter must sit AFTER authentication in the chain — before it,
> `req.user` is unset and the limiter fails open (`test/api-surface.test.js` pins the order).
>
> **The second exception is a 503, not a 429:** `POST /api/auth/login` answers 503 when an
> unreachable directory is the only thing that could decide (UP-21, owner-approved; see
> "Directory outage at login" below). Same `{error}` envelope, `Retry-After`, and no status
> changes for a request the directory CAN answer. Pinned, together with its 401 controls,
> in `test/api-contract.test.js`.
- **User-chosen notification servers (SSRF)**: private/LAN ntfy and Gotify URLs are allowed on
  purpose (self-hosting is the feature); cloud-metadata and link-local addresses are not. The
  refusal is enforced on the **resolved address at connect time**
  (`services/notifications.js#guardedLookup`, via the axios agents), not only on the URL text —
  a text-only check let `169.254.169.254.nip.io` and DNS rebinding through (ROADMAP SEC-1). The
  Diagnostics test button is limited to 10 per user per 5 minutes (`testNotificationLimit`,
  pinned in `test/api-surface.test.js`)
- **CrackRelease checks** (`POST /api/user/:u/games/:id/crackrelease-status` and the admin
  variant) share ONE budget of 60 per caller per 5 minutes (`crackCheckLimit`, ROADMAP SEC-15):
  each fetches a third-party site, and the per-game route also writes to `user_games` (the
  admin variant does not). The SPA's in-flight dedupe is a courtesy, not a control. Same 429
  `{error}` + `Retry-After` shape as the other limiters; the SPA honours `Retry-After` and
  does not record a throttled check as `unknown`
- **Directory outage at login** (ROADMAP UP-21): when the directory is UNREACHABLE and
  only it could decide (no local row, or a row with no local hash), `POST /api/auth/login`
  answers **503** `{error}` + `Retry-After`, not 401. It counts against the IP only, never
  the account: an outage must not lock owners out, nor open a spray window. A row WITH a
  local hash is still decided by bcrypt. This is a new status on a frozen v1 route,
  decided by the owner, reviewed, and pinned in `test/api-contract.test.js`. Existing
  clients already treat 5xx as "try again".
- **Rate limiting**: failed logins → 15-minute lockout, counted per account (5) AND per IP (20, so a shared NAT is not locked out by five people's typos: `rate-limits.js#loginBudget`, REV-9) (`trust proxy` set so `req.ip` is the real client behind nginx; `TRUST_PROXY` configurable).
  **A success clears only the ACCOUNT's counter, never the IP's** (ROADMAP REV-1): clearing
  both let one address spray passwords by logging into its own account between guesses.
  **The slow checks hold a reservation** (`rate-limits.js#beginAttempt`, REV-2): login and
  sudo mode reserve a slot before bcrypt or the bind, so a concurrent burst gets no more
  guesses than the budget. A new password check uses it, never a read-then-count
- **Request bodies**: `express.json()`'s 100 kB default everywhere. `/api/v2` is parsed INSIDE
  `v2Router`, after `patRequired` (`v2JsonBody`), so a malformed body is problem+json and an
  unauthenticated caller makes the server parse nothing. ONE exception to the size:
  `PUT /api/v2/agent/games` (a computer's installed-games list) is parsed on its own route at
  1 MB, AFTER the agent token and the rate limit (`LARGE_JSON_ROUTES` in `index.js`). A new
  exception is a reviewed decision. The second: a save-backup CHUNK,
  `PUT /api/v2/agent/uploads/:id/chunks/:n`, raw bytes up to 8 MiB, parsed after
  `requireAgentScope`, `saveChunkLimit` (400/5 min) and `saveChunkInFlight` (4 at once per
  owner, `rate-limits.js#perUserConcurrency`: a rate budget alone let 100 parallel PUTs hold
  800 MiB of heap). The order is pinned in `test/api-surface.test.js`. nginx allows it 9 MB through
  its own regex location; every other route keeps nginx's 1 MB. An external reverse proxy in
  front must allow the same, or uploads fail with its 413 (`OPERATOR_RUNBOOK.md`)
- **Save backups (AG-2b part 2)**: stored under `SAVES_DIR` (`/home/docker/gametracker/saves`
  on the host, 1000:1000 0700, prepared by the deploy job; unset = every save operation is
  503 `storage_unavailable`). The browser lists and deletes them through
  `GET /api/user/me/backups` and `DELETE /api/user/me/backups/:id` (browser-session); a paired
  computer uploads, lists and downloads through `/api/v2/agent/uploads` and
  `/api/v2/agent/backups`. Downloads are `Cache-Control: private, no-store` with no file
  extension in the URL (Cloudflare caches by extension, MOB-46).
  AG-6: the owner pins one with `PUT /api/user/me/backups/:id/pin` `{pinned}`
  (browser-session); an administrator reads and sets an account's quota with
  `GET/PUT /api/users/:id/save-quota` (admin tier, so an admin-scoped PAT reaches it too,
  like the rest of `/api/users`). No v2 twin: the SPA is the client
- **Paired computers (ROADMAP AG-2b)**: `GET/POST /api/user/me/agents` and
  `DELETE /api/user/me/agents/:agentId` are narrow-door v1 routes at tier `browser-session`:
  pairing mints a non-expiring token, so a library PAT reaching v1 (the Android app's, the
  MCP's) must not get one. Pairing re-checks the password through the same
  `withPasswordConfirmed` as token minting (one implementation of sudo mode). The design and
  its review requirements R1-R9 are in `agent/PLAN.md`.
  AG-4 adds two more at the same tier: `GET /api/user/me/installed` (every computer's games,
  linked to the library) and `GET /api/user/me/games/:gameId/backups` (one library game's
  backups; 404 for a game not in the caller's library)
- **Remote commands (AG-2b part 3)**: the browser queues `restore` / `backup` / `rescan` through
  `POST /api/user/me/agents/:agentId/commands` (browser-session, `agentCommandLimit` 30 per
  5 min), reads `GET /api/user/me/commands` and, before a restore,
  `GET /api/user/me/agents/:agentId/restore-summary?backupId=` (the "are you sure?" dialog,
  R9). **A restore re-checks the password** through `withPasswordConfirmed` (R4); the owner
  chose no confirmation on the PC itself, so this dialog is the only one. The computer must be
  online and have no other open command. The heartbeat's answer carries the command, claimed
  atomically so it is delivered once; the computer answers on
  `POST /api/v2/agent/commands/:commandId/result` (`pat-agent`), as its OWN token's computer.
  The owner withdraws an open one with `POST /api/user/me/commands/:commandId/cancel`
  (browser-session) until the computer STARTS it: before replacing anything the agent calls
  `POST /api/v2/agent/commands/:commandId/start` (`pat-agent`), after which cancel is a
  409 (AG-5). The web's restore is an inline panel in the game dialog's Save backups list
  (`frontend/src/RestorePanel.jsx`): an online computer, the server's summary, the password.
  Queuing a restore notifies the owner on every configured channel, so a stolen session
  cannot restore silently
- **CORS**: deny-by-default allowlist via `CORS_ORIGINS` (same-origin app needs none)
- **Security headers**: X-Frame-Options, X-Content-Type-Options, X-XSS-Protection, Referrer-Policy from the Node app; CSP + Permissions-Policy from `frontend/nginx.conf`. **HSTS is not set anywhere in this repo** — it belongs on the TLS-terminating edge proxy.
- **Root user**: seeded from `ROOT_PASSWORD`, else a random password printed once at first boot (no hardcoded default; existing DBs keep their current root password)
- **Secrets never in the image**: `.dockerignore` excludes `.env`, the DB, and `settings.json` from the build context

---

## Key Features

- **Multi-source game search**: Queries IGDB, RAWG, and TheGamesDB simultaneously; deduplicates results
- **Personal game library**: Track games with statuses — wishlist, playing, done, backlog, unreleased
- **Backlog ordering**: Drag-and-drop reordering for the backlog queue with position badges
- **Steam pricing**: Weekly price sync for all library games with Steam App IDs
- **Release notifications**: Daily cron checks; sends reminders per user-configured schedule (default 0/7/30 days) via email, ntfy, Gotify, and Telegram, with game cover images
- **Per-user notification servers**: each user sets their own **ntfy/Gotify server URL** (+ topic/token) in My Account; the `settings.json` ntfy/Gotify URL is only an optional admin-set default fallback
- **Telegram push notifications**: Bot-based push support; bot token in Settings (admin-only), per-user chat ID in My Account; cover images via sendPhoto
- **CrackWatch integration**: Daily cache of DRM/crack status for all games; shown on library cards
- **Library sharing**: Share your game library (read-only) with specific other users
- **Admin panel**: Create/edit/delete users, manage permissions, LDAP sync
- **Metadata refresh**: Manual and automatic refresh of game info from source APIs
- **Widescreen layout toggle**: Sidebar button to expand to widescreen; persisted to localStorage
- **My Account page**: Per-user notification setup — email, **ntfy server URL + topic**, **Gotify server URL + token**, Telegram chat ID, and reminder schedule
- **Settings page**: Server infrastructure, **admin-only** — SMTP, LDAP, API Keys, and the optional default ntfy/Gotify/Telegram server config. Non-admins see only the **Diagnostics** tab (test their own channels).
- **System Status page** (admin-only): Real-time connectivity check for all 6 external services (IGDB, RAWG, TheGamesDB, Steam, CrackWatch, Database). Shows HTTP status code, last-OK timestamp, provider info, latency. Persists last-OK times to `system-status-cache.json`.

---

## Environment Configuration

### `.env` (Required)
```env
IGDB_CLIENT_ID=<twitch_client_id>
IGDB_BEARER_TOKEN=<twitch_bearer_token>
RAWG_API_KEY=<rawg_api_key>
THEGAMESDB_API_KEY=<optional>
JWT_SECRET=<strong_random_secret>   # REQUIRED, >=16 chars, not 'supersecretkey' — backend exits without it
PORT=3000
NODE_ENV=production
# Optional:
# ROOT_PASSWORD=<fresh-DB root password; random-printed-once if unset>
# CORS_ORIGINS=<comma-separated cross-origin allowlist; usually empty (same-origin app)>
# TRUST_PROXY=<reverse-proxy hop count for the login rate limiter; default 1>
# STEAM_REGION=<Steam storefront country code for ALL prices; default il. Read ONLY via
#   services/jobs.js#steamRegion — the cron, the v2 job and the script once disagreed>
# SESSION_COOKIE_INSECURE=<unset/0 = Secure __Host- session cookie (default); 1 = plain-HTTP LAN
#   only: no Secure flag. Anything else refuses to start. SEC-14>
# SETTINGS_DIR=<directory holding settings.json; unset = the legacy single-file mount>
#   Set ONLY together with the directory mount, per OPERATOR_RUNBOOK.md (UP-24). The backend
#   refuses to start if the directory holds no settings.json.
# BACKEND_BIND=<host interface the backend port publishes on; default 0.0.0.0>
#   0.0.0.0 is required when the reverse proxy is on ANOTHER machine. It also leaves the
#   backend directly reachable, which lets a client spoof X-Forwarded-For past the login
#   rate limiter. The fix is to route everything through the frontend port (its nginx
#   proxies /api) and then set BACKEND_BIND=127.0.0.1 AND TRUST_PROXY=2 — the extra hop
#   makes the TRUST_PROXY bump mandatory. See README "Reverse proxy topology".
```
> **Every variable the backend reads must be listed in the backend's `environment:` in BOTH
> compose files** — `test/runtime.test.js` fails otherwise, and a deliberate omission goes in its
> `NOT_PASSED` table with the reason. Compose passes nothing implicitly: `TRUST_PROXY`,
> `CORS_ORIGINS`, `THEGAMESDB_API_KEY`, `IGDB_CLIENT_SECRET` and `STEAM_REGION` were all
> documented here and silently ignored in Docker until that check existed.
>
> In deployment `JWT_SECRET` (and the API keys) come from **GitHub Actions secrets** injected into the
> compose env; the compose uses `${JWT_SECRET:?...}` (fail-fast). `.env` is gitignored and excluded from
> images via `.dockerignore`.

### `settings.json` (Runtime, managed via Admin UI)
```json
{
  "smtp":    { "host": "", "port": 587, "user": "", "pass": "", "from": "", "to": "" },
  "ntfy":    { "url": "https://ntfy.sh" },
  "gotify":  { "url": "" },
  "telegram":{ "bot_token": "" },
  "ldap":    { "url": "", "base": "", "bindDn": "", "bindPass": "", "requiredGroup": "" },
  "apikeys": {
    "igdb_client_id": "", "igdb_client_secret": "", "igdb_bearer_token": "",
    "rawg_api_key": "", "thegamesdb_api_key": ""
  }
}
```
> `apikeys` values override environment variables. The `igdb_client_secret` is used exclusively by the Settings → API Keys → **Refresh IGDB Token** button, which calls Twitch OAuth and auto-saves the new bearer token.

---

## Scheduled Tasks (Cron Jobs)

| Schedule | Task |
|---|---|
| Daily at 4:00 AM | Refresh the CrackWatch DRM-status cache for all games |
| Daily at 8:00 AM | Check released games; update status `unreleased → wishlist`; send release reminders on each user's own `notification_days` schedule (default 0/7/30) |
| Every Monday at 3:00 AM | Fetch current Steam prices for all library games with a Steam App ID |

> The same three sweeps — plus the metadata refresh — are startable on demand through
> `POST /api/v2/jobs`, which runs them via `services/jobs.js#runJob`, the SAME functions the
> cron schedules. That is the whole point of jobs.js: "run it now" and "run it at 08:00"
> cannot drift, because there is nothing to drift from. They return 202 and a job to poll —
> these walk every library against three providers and inline they outlast any reverse proxy.

---

## Relationship to Other Projects

- **GameTracker-stg** (`../GameTracker-stg/`): The staging environment for this project. All new features and fixes are developed and tested there first. The `STAGING_CHANGELOG.txt` in that project documents every pending change with step-by-step migration instructions for applying to this production instance.
- **GameTracker Mobile** now lives IN this repo at `mobile/` (it was a separate
  `../GameTracker-mobile/` checkout). A native Android app (Kotlin) that connects to this
  backend's v1 REST API at `https://gametracker.etech.ink/api/` with the 12-hour session JWT.
  It has its own `mobile/CLAUDE.md` and `mobile/ROADMAP.md`. Built by
  `.github/workflows/android.yml`; its routes and fields are gated by `test/api-surface.test.js`
  and `test/api-contract.test.js`, so a backend change that would break it fails CI by name.

---

## Utility Scripts

All of these talk to PostgreSQL through `db.js`, which takes its connection from the same
`PG*` environment variables as the backend. **Run them inside the backend container** so
those variables (and `settings.json`) are already the ones production uses:

```bash
docker compose -f docker-compose.yaml exec backend node <script> [args]
```

| Script | Purpose | `--dry-run` |
|---|---|---|
| `create-local-admin.js` | Create a new admin user from the CLI | — |
| `create-api-token.js` | Mint a personal access token (printed ONCE, on stdout alone) | — |
| `reset-root-password.js` | Reset the root user's password, read from `NEW_ROOT_PASSWORD` (argv still accepted, with a warning — it lands in `/proc` and shell history) | — |
| `update_library_prices.js` | Manually trigger a Steam price update | — |
| `refresh_igdb_token.js` | Refresh the IGDB OAuth Bearer token — stored in settings.json through the same service call as the UI button, so no restart (UP-9) | — |
| `backfill_steam_app_ids.js` | Populate missing Steam App IDs for existing library entries | yes |
| `backfill_ldap_display_names.js` | Sync display names from LDAP for all LDAP-origin users | yes |
| `test_ldap_sync.js` | Diagnose the LDAP connection and resolve every ldap-origin user (read-only) | n/a |
| `run_notifications.js` | Manually trigger the release notification check | — |
| `audit_ldap_hashed_accounts.js` | SEC-13: list `origin='ldap'` rows that still hold a local hash, with admin flag and tokens. Read-only; see `OPERATOR_RUNBOOK.md` | n/a |

> **`DB_PATH` is gone.** It pointed at the SQLite file. Because node-sqlite3 opens with
> `OPEN_CREATE`, a script aimed at a missing path silently *created* an empty database,
> operated on it, and reported success — while production was never touched.
>
> **Writes in a loop must be awaited.** `pool.end()` drains queries that already hold a
> connection but abandons any still waiting for one, *without invoking their callbacks*.
> Fire-and-forget `db.run` followed by `db.close()` therefore drops writes silently: measured
> at one lost row per run in the sequential shape, and all 50 of 50 when dispatched as a burst.

---

## CI/CD Security Pipeline

**Added**: 2026-04-24 (from staging Changes #44, #45, #46)

Every push to `main` must pass a full security gauntlet before code reaches the running production stack.

### Pipeline Job Graph

```
push: main   |   pull_request -> main
│
├── secret-scan      Gitleaks — full git history scan
├── semgrep          Semgrep auto ruleset + custom rules (.semgrep.yml) — GitHub-hosted
├── frontend-quality npm test (backend + MCP unit + frontend component tests) + ESLint + Vite build
└── build-images     Build backend + frontend + MCP Docker images
    │                  tag = `sha-<commit>` on push, `pr-<number>` on a pull request —
    │                  NEVER `latest` (only deploy promotes, after every gate)
    ├── trivy-api    Trivy — backend image  (CRITICAL/HIGH → fail)
    ├── trivy-web    Trivy — frontend image (CRITICAL/HIGH → fail)
    └── trivy-mcp    Trivy — MCP image      (CRITICAL/HIGH → fail)

smoke-test  (needs: build-images + secret-scan + semgrep + frontend-quality)
  └─► docker compose -p gametracker-smoke-<main|pr>-<run_id>-<attempt> -f docker-compose.test.yml
       Backend:  GET http://localhost:3099/api/health → {"status":"ok"}
       Frontend: GET http://localhost:8099/ → HTTP 200
       API via the frontend proxy + JSON 404 on an unknown /api route
       MCP:      POST http://127.0.0.1:3199/mcp → a real `initialize` handshake
       E2E:      a REAL PAT minted in the stack → v2 401/read/write, and MCP `whoami`
                 through to the backend (UP-7)
       The ten test/integration/ suites against the real Postgres, and a save backup
       uploaded in chunks and downloaded through nginx, then a remote restore
                 queued, delivered once by the heartbeat and reported (AG-2b)
       Teardown: if: always() — guaranteed cleanup

deploy  (needs: ALL 8 upstream jobs)   [push to main ONLY — see the guard below]
  └─► promote sha-<commit> -> :latest (old :latest kept as :previous)
      └─► pull db; docker compose up -d (no `down` first); then EVERY service healthy and
          / + /api/health through :8080 (.github/scripts/wait-stack-healthy.sh, REV-10)
          └─► on failure: :previous -> :latest, up again — the job stays FAILED

cleanup-pr-images  (needs: build-images + the 3 Trivy jobs + smoke-test + deploy)
  └─► docker rmi local/gametracker-*:<pr-N|sha-X>   [every run, if: always();
                                                     never latest/previous]
      a push run that did NOT deploy KEEPS its sha-X tags ("Re-run failed jobs" does
      not rebuild); a successful deploy sweeps every leftover sha-* tag
```

> **A pull request runs everything except `deploy`, and THREE things keep it out of
> production.** None is optional and none is obvious from reading `deploy` alone.
>
> **0. Every job is gated to SAME-REPO pull requests** —
> `github.event.pull_request.head.repo.full_name == github.repository`. **This repository is
> public and the self-hosted runner IS the production host** (`deploy` runs
> `docker compose -f docker-compose.yaml up -d` on it and health-checks `localhost:3000`).
> Without this gate a `pull_request` trigger lets anyone on the internet fork, open a PR and
> execute code beside the live database, `JWT_SECRET` and the LDAP bind password — through
> `npm ci` lifecycle scripts, a PR-authored Dockerfile's `RUN` lines, or the containers the
> smoke stack starts. The first version of this trigger shipped without the gate and a CISO
> review rejected it.
>
> **The gate's equivalence is conditional, and the condition is repo configuration nothing
> enforces.** It matches the pre-existing boundary only while push access here already implies
> deploy — true today (one admin collaborator, `main` unprotected). Add branch protection to
> `main`, or a collaborator with push-but-not-merge rights, and a contributor who cannot merge
> could run code on the production host by opening a PR; at that point the PR path has to move
> to GitHub-hosted runners or the repo has to go private. Also: a fork PR shows as ten
> **skipped** checks, and GitHub treats skipped as non-blocking — such a PR can look mergeable
> having had zero CI. "Skipped" is not "passed".
>
> **The two below prevent ACCIDENTS, not attacks.** Both live in a file the pull request
> controls on a `pull_request` event, so hostile code deletes either in one line. Do not read
> them as a sandbox. Even the gate is a stopgap: the durable answers are making the repository
> private, or running the PR path on GitHub-hosted runners and keeping self-hosted for
> `push: main`.
>
> **1. `deploy` carries `if: github.event_name == 'push' && github.ref == 'refs/heads/main'`.**
> Before the `pull_request` trigger existed, that job had NO ref check of any kind — it was
> protected entirely by the workflow being unable to run on anything else. Adding the trigger
> without adding the guard deploys every pull request to production, and no test in this repo
> fails if the guard is deleted.
>
> **2. `build-images` tags PR builds `pr-<number>`, never `latest`.** Both compose files
> resolve `local/gametracker-*:latest` and the runner is **self-hosted** — the same Docker
> daemon production runs on. A PR build tagged `latest` leaves the RUNNING containers alone
> (they hold an image ID) but repoints the tag, so the next `docker compose up` on that host —
> an operator restart, a reboot, the next deploy's own `up` — silently starts production
> on unreviewed PR code. The tag is the boundary; the guard alone does not close this.
>
> **The same applies to a push to main, which is why no build writes `latest` at all.** Main
> builds were tagged `latest` BEFORE Trivy and the smoke test ran, so a build that failed a
> HIGH CVE skipped deploy with `latest` already repointed at it. Builds are now `sha-<commit>`,
> and the deploy job's promote step is the only writer of `latest`. It keeps the old one as
> `previous`, and a failure step restores it (ROADMAP P0-5, SEC-6). `test/runtime.test.js`
> fails if another job writes `latest`, if deploy loses its rollback, or if a
> `docker compose down` comes back before `up`. That `down` stopped the whole stack, database
> included, before the new one existed. Every deploy was an outage, and a failed deploy stayed
> one. **A rollback cannot undo a migration:** write each migration so the PREVIOUS release
> still runs on it.
>
> Both compose files take the image from an environment variable, so a by-hand
> `docker compose up` is unchanged (the defaults are today's `:latest`) while CI can point the
> smoke stack at the images THIS run built. Without that, a PR's smoke stage would test
> whatever was tagged `latest` on the runner — i.e. the last thing merged, not the change
> under review.
>
> **The two files use DIFFERENT variable names, and that split is itself the control.**
> Production reads `BACKEND_IMAGE` / `FRONTEND_IMAGE` / `MCP_IMAGE`; the test stack reads
> `TEST_BACKEND_IMAGE` / `TEST_FRONTEND_IMAGE` / `TEST_MCP_IMAGE`. Shared names would mean an
> operator who exported one to poke at the smoke stack and then ran `docker compose up` on
> production in the same shell would start **production on a PR image** — the exact outcome
> the `pr-<number>` tagging exists to prevent. The `deploy` job also pins all three to
> `:latest` explicitly, so it cannot inherit a stray value from a `.env` in the project
> directory, and it logs `compose config --images` so the deploy record says what went live.
>
> **`cleanup-pr-images` (which now also removes a push run's `sha-<commit>` tags, after
> deploy has promoted them) is a separate job because the Trivy jobs and `smoke-test` run
> concurrently** (all four depend only on `build-images`), so deleting the images from inside
> smoke-test's teardown would pull them out from under a scan still using them. Nothing else
> removes them: the deploy job's prune is `docker image prune -f`, which is dangling-only, and
> these carry a tag. This runner has already failed a build once with "You don't have enough
> free space in /var/cache/apt/archives/".

> **The Windows agent job (`agent.yml`) is the one workflow that runs a third-party binary on
> purpose (Ludusavi), so it runs on GitHub-hosted `windows-latest` and NEVER on this host.**
> **The one exception is `publish-agent` (AG-6 part 2)**, a second job that runs here only on
> a push to main, after `build-installer` built the installer and `windows-agent` tested it:
> no checkout, only `download-artifact`, the hash recomputed against `build-installer`'s
> output (never `windows-agent`'s: that job runs `npm ci` and the backend), main's head only,
> a lower version fails, its own non-cancelling concurrency group, and it never executes the
> file (`runtime.test.js` pins each of these, and that `build-installer` has no npm or node).
> `test/runtime.test.js` pins that, plus `permissions: contents: read`, no `secrets.`, and its
> `LUDUSAVI_ZIP_SHA256` equal to `agent/ludusavi.json` (neither may be the zero placeholder),
> the manifest pin's commit checked to be on `mtkennerly/ludusavi-manifest`'s `data` branch
> BEFORE the file is fetched (raw.githubusercontent.com also serves commits that exist only in
> a fork's pull request), a manifest download with no redirects and https only, and the E2E
> check that Ludusavi found the custom game's saves.
> Its end-to-end step starts the backend and a throwaway Postgres on the runner instead of the
> smoke stack, which lives here. The Ludusavi pin was taken by trust on first use (the release
> publishes no checksum files); every run also compares it with GitHub's own digest of the
> asset. The procedure for a new Ludusavi version is in `agent/README.md`.

> **The Android job (`android.yml`) runs on this same production host, so Gradle never runs on
> the host.** A Gradle build executes third-party code: plugins, `kapt` processors, and the
> lint jars inside dependencies. So it runs in a throwaway `eclipse-temurin:17` container pinned
> by digest, as a fixed non-root `BUILD_UID` (the self-hosted runner itself runs as root), with `--cap-drop ALL`, `no-new-privileges`, memory/CPU/PID
> limits and a noexec `/tmp`, and with ONLY `mobile/` mounted (no Docker socket, `$HOME`, `.git`,
> secrets or runner environment). Every download is pinned:
>   - the command-line tools zip (SHA-256, re-verified and re-extracted every run);
>   - the Gradle distribution (`distributionSha256Sum`);
>   - the wrapper jar;
>   - every dependency (`gradle/verification-metadata.xml`, strict);
>   - `android.builder.sdkDownload=false`.
>
> The SDK and Gradle caches are named volumes split between PRs and main. That split prevents
> ACCIDENTS, not attacks: a PR runs its own copy of `android.yml` and could name main's
> volumes, so the same-repo gate is the boundary here too. Nothing EXECUTABLE is trusted from a
> volume: the SDK is reinstalled every run, the Gradle distribution is re-downloaded and
> re-checked, and the Gradle home is pruned to `caches/modules-2` BEFORE the build as well as
> after. The prune runs first because a killed build never reaches the second one, and an
> `init.d` script left in the Gradle home runs in the next build. A volume over 4 GiB is wiped,
> and the job refuses to build below 5 GiB free (UP-25). It is path-filtered to `mobile/**`,
> never in `deploy.needs`, and on one runner it can delay a deploy but never skip one.
> `test/runtime.test.js` pins all of this, and it now holds EVERY workflow file to:
>   - SHA-pinned actions and no fixed `/tmp`;
>   - checksum-before-extract for any `tar -x`/`unzip`;
>   - the same-repo gate on every PR-triggered job;
>   - no `pull_request_target` or `workflow_run`.
>
> Residual risk:
>   - The SDK components `sdkmanager` installs are verified only against Google's repository
>     metadata.
>   - **Gradle PLUGINS run with a network** (MOB-37). The build is two containers: phase 1
>     installs the SDK and downloads exactly the artifacts in `verification-metadata.xml`
>     (`mobile/gradle/ci/prefetch.init.gradle`), and configuring the build runs the plugins
>     there. Kapt processors, lint jars and unit tests run only in phase 2, `--offline` under
>     `--network none`. `BACKEND_BIND=127.0.0.1` with `TRUST_PROXY=2` still narrows what phase 1
>     can reach.
>
> Any dependency change in `mobile/` must regenerate the verification metadata in the same PR,
> **from an EMPTY Gradle home** (see `mobile/CLAUDE.md`). A warm cache never fetches parent POMs
> or module files, so they go unrecorded and fail the next cold build, which happened on `main`
> after PR #6.

> **The smoke test speaks the protocol; it does not ping liveness.** The MCP step asserts
> an `initialize` RESULT, not HTTP 200 — a JSON-RPC error is delivered with a 200, so a
> status check proves nothing. This is not hypothetical: the MCP server shipped a full
> deploy cycle answering `ReferenceError: crypto is not defined` to every call while
> `/health` returned 200 and the container was healthy by every orchestrator's reckoning.
>
> It went unnoticed because **the suites run on the RUNNER's Node, never the image's**.
> That gap is now covered from both sides: `mcp/test/tools.test.js` asserts the
> Dockerfile's base major against `package.json` engines (static, so it holds whatever
> Node the runner has), and this stage exercises the built container itself.
>
> **`docker-compose.test.yml` must stay identical in SHAPE to `docker-compose.yaml`** —
> same `depends_on` conditions, same healthchecks, same env keys. Only ports, credentials,
> probe timings and `container_name` may differ. The test stack has NO `container_name`, on
> purpose: fixed names stopped two stacks coexisting, which let a PR cancel a merge's
> deploy (ROADMAP UP-6). Production once lacked a `depends_on` the test stack had,
> so the smoke test could not have caught it: for six seconds of every deploy nginx served
> the SPA while the API was still starting, and the library page rendered that failed
> fetch as an empty library. A user reported their games had been deleted.

### Security Tools

| Tool | Job | Failure Condition |
|---|---|---|
| Gitleaks | `secret-scan` | Any detected secret in git history — **or** a scan that errored or covered fewer commits than the history holds. Until ROADMAP SEC-5 it scanned NOTHING on the runner: git refused the checkout ("dubious ownership"), gitleaks logged "failed to scan" and exited 0 with "no leaks found". The step now sets `safe.directory` for itself and fails closed. No documentation file is path-allowlisted; a placeholder goes in `regexes`, exactly |
| Semgrep | `semgrep` | Any ERROR-severity finding |
| Trivy | `trivy-api` | CRITICAL or HIGH unfixed CVE in backend image |
| Trivy | `trivy-web` | CRITICAL or HIGH unfixed CVE in frontend image |
| Trivy | `trivy-mcp` | CRITICAL or HIGH unfixed CVE in MCP image |
| ESLint | `frontend-quality` | Any lint error |
| Vite build | `frontend-quality` | Build failure |
| `npm test` | `frontend-quality` | Any failed assertion in `test/helpers.test.js`, `test/runtime.test.js`, `test/api-surface.test.js`, `test/api-contract.test.js` or `test/openapi.test.js` |
| ESLint (backend) | `frontend-quality` | Any error from `eslint.config.mjs`. **`no-undef` is the one that earns its keep**: a refactor deleted two `const` declarations whose every reference sat inside a try/catch, and the DRM cache silently stopped working for a whole deploy cycle |
| Smoke test | `smoke-test` | Backend health ≠ 200, frontend ≠ 200, the MCP `initialize` handshake not returning a RESULT, an unauthenticated `/api/user/:u/stats` answering anything but 401, any of the ten `test/integration/` suites failing against the real Postgres, or the end-to-end check with a REAL library-scoped PAT minted in the stack (v2 401/read/write, MCP `whoami` through to the backend) failing (UP-7), or `/download/gametracker.apk` not served as that exact file with its download headers while other `/download/` paths are not 404 (MOB-40), or `/download/gametracker-agent.exe` (a download) and `/download/gametracker-agent.json` (JSON, not a download) not served the same way (AG-6 part 2). Scratch files live in a per-run `mktemp -d` (`SMOKE_TMP`), never a fixed `/tmp` path on this production host |
| `npm test` (MCP) | `frontend-quality` | Any failed assertion in `mcp/test/tools.test.js` — the tool inventory is pinned there like the route tiers are |
| `npm test` (frontend) | `frontend-quality` | Any failed component test in `frontend/src/*.test.jsx` (Vitest + jsdom): the detail dialog's focus handling, the login page's errors and session notice, stale search responses (FE-2), the library's crack checks, status rollback and card accessibility (FE-1/5/6), keyboard backlog reordering and whole-backlog positions (FE-23/24), the undo window and refetch races (REV-5), the shared library's stale answers (REV-6), and a page whose code fails to load or blocked storage never blanking the app (REV-4/6) |

### Container Hardening

| Component | Hardening |
|---|---|
| Backend | `no-new-privileges:true`, runs as `node` user (UID 1000) |
| Frontend | `no-new-privileges:true`, `read_only: true`, tmpfs for `/tmp`, `/var/cache/nginx`, `/var/run`, runs as `nginx` user via `nginxinc/nginx-unprivileged:alpine`. Its TWO volumes are the APK directory (MOB-40) and the Windows agent installer directory (AG-6 part 2), both read-only |
| MCP | `no-new-privileges:true`, `read_only: true`, tmpfs for `/tmp`, runs as `node` user. No volumes, no database, no secrets — it needs none of them |
| Backend read_only | **Enabled.** SQLite's need for a writable `/app/` was the only blocker. Bind-mounted files (`settings.json`, `sent_notifications.json`) stay writable under `read_only`; the ephemeral CrackWatch and system-status caches live on a tmpfs at `/app/cache` via `CACHE_DIR` |
| Database | `postgres-gametracker` (postgres:16-alpine). Port **not published**; backend gated on `condition: service_healthy`. Named volume `gametracker-pgdata` |

### Smoke Test Isolation

| Property | Value |
|---|---|
| Compose project | `gametracker-smoke-<main\|pr>-<run_id>-<attempt>`: one per run, separate network, no fixed container names. The job's concurrency group is split by event (main / pull request), so a PR can never cancel a queued main run's smoke test and with it that merge's deploy (ROADMAP UP-6). A leftover stack from the same partition is removed before start |
| Backend port | `3099` for pull requests, `3098` for main (no conflict with production `3000`, nor with each other) |
| Frontend port | `8099` for pull requests, `8098` for main (no conflict with production `8080`) |
| MCP port | `3199` for pull requests, `3198` for main (no conflict with production `3001`). Published on `127.0.0.1` — unlike production it is never LAN-bound. The host↔container port skew (3199→3001) is deliberate: it forces the EXPLICIT `MCP_ALLOWED_HOSTS` path, while `MCP_PUBLIC_HOST` is also set so the DERIVED path runs on every build too |
| Data directory | a `mktemp -d` under `RUNNER_TEMP` — ephemeral, wiped after test |
| Production DB | **Never touched** — `/home/docker/gametracker/data/` not mounted |

### Docker Prune Change

Old: `docker system prune -a -f` (destroys layer cache, slow rebuilds)
New: `docker image prune -f` (dangling only — preserves cache)

### Post-Deploy Requirement

After first deployment with USER node active, run on the host:
```bash
chown -R 1000:1000 /home/docker/gametracker/data/
```

---

---

# Mandatory Agent Review Process

**Every time work is done on this project — whether adding features, fixing bugs, refactoring, or deploying — the following three agents MUST be consulted and must give approval before the work is considered complete. Their sign-off is required before any deployment.**

---

## 1. CISO Agent — Security Review (Final Authority)

**Role**: Chief Information Security Officer. Has **final say** on all security-related decisions. No deployment may proceed without CISO approval.

**Invocation**: Launch the CISO agent to review any changes before merging or deploying.

**Scope of review**:
- Authentication and authorization logic (JWT handling, LDAP integration, bcrypt usage, rate limiting)
- Input validation and sanitization (SQL injection, XSS, command injection risks)
- Secret and credential management (`.env` handling, `settings.json` exposure, API keys)
- HTTP security headers (X-Frame-Options, CSP, CORS configuration)
- Dependency vulnerabilities (outdated packages, known CVEs)
- File and data access controls
- Docker security (image hardening, exposed ports, volume permissions)
- Any new API endpoints (authentication requirements, authorization checks)
- Any changes to user management or permissions logic

**The CISO agent must explicitly approve or reject the changes. If rejected, no deployment proceeds until issues are resolved.**

---

## 2. Architect Agent — Code Structure Review

**Role**: Software Architect. Ensures the codebase structure, patterns, and technical decisions remain sound, maintainable, and scalable.

**Invocation**: Launch the Architect agent to review architectural decisions and code organization.

**Scope of review**:
- Code organization and separation of concerns (backend routes, middleware, cron jobs)
- Frontend component structure and state management patterns
- Database schema changes and migration strategy
- API design consistency (endpoint naming, HTTP methods, response shapes)
- Introduction of new dependencies (necessity, size, maintenance status)
- Avoidance of code duplication and unnecessary abstractions
- Alignment with existing patterns in `index.js` and `App.jsx`
- Docker and deployment configuration changes
- Performance implications of changes (query patterns, caching, N+1 risks)

**The Architect agent must confirm the changes are architecturally sound before deployment.**

---

## 3. UI/UX Agent — Frontend Design Review

**Role**: UI/UX Design Authority. Ensures all frontend changes meet current design standards, usability expectations, and visual consistency.

**Invocation**: Launch the UI/UX agent to review any frontend changes.

**Scope of review**:
- Visual consistency with the existing glassmorphism dark theme and accent color system
- Responsiveness across desktop and mobile screen sizes
- Accessibility (color contrast ratios, keyboard navigation, ARIA attributes)
- User interaction patterns (loading states, empty states, error states, feedback mechanisms)
- Toast/notification UX consistency
- Form design and validation feedback
- Animation and transition appropriateness
- Alignment with modern web design standards (Material Design principles where applicable)
- Icon usage consistency (react-icons library)
- Any new pages, modals, or views must match the established visual language

**The UI/UX agent must approve any frontend changes before deployment.**

---

## Deployment Checklist

Before any production deployment:

- [ ] CISO agent has reviewed and **approved** all changes
- [ ] Architect agent has reviewed and **approved** all changes
- [ ] UI/UX agent has reviewed and **approved** all frontend changes (if applicable)
- [ ] Changes were first validated in **GameTracker-stg** (staging environment)
- [ ] Migration steps are documented in `GameTracker-stg/STAGING_CHANGELOG.txt`
- [ ] `.env` and `settings.json` are not committed to version control
      (both are gitignored; `settings.json` was leaked historically — see `SECURITY_HARDENING_2026-07.md` §9.1)
- [ ] Docker images build successfully
- [ ] Health check endpoint (`GET /api/health`) passes after deployment
