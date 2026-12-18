# Save detection: how a game gets "saves found", and why many do not

**Status (2026-12-18):** OPEN, with the PC's facts collected (§5). The owner installed
agent 0.2.61 on their own PC. Pairing, the window and the launcher scan all work, but
**many installed games show no saves**. Most turn out to have nothing local to back up
(cause C). One real bug was found and fixed: secondary Steam libraries were not Ludusavi
roots (cause F). What remains is folder-name linking (A) and hiding non-game folders.

This file is the handoff for a session running on that Windows PC with the repository cloned. It explains how detection works and why it can
miss, lists the facts to collect first, and sets out the fix options and the rules a fix
must keep.

Read `agent/README.md`, `agent/PLAN.md` (R1-R9) and `agent/SPIKE.md` alongside this. The
root `CLAUDE.md` holds the project rules: reviews, CI and the branch.

---

## 1. The pipeline, end to end

A scan is `AgentService.ScanAsync` → `ScanLockedAsync` → `ScanWithPreviewAsync`, all in
`agent/src/GameTracker.Agent.Core/AgentService.cs`. It runs these steps:

1. **Find installed games** (`FindInstalledGames`, readers in `Games/Launchers.cs`). Each
   game is an `InstalledGame(Key, Name, Source, SteamAppId, InstallDir)`:

   | Source | Read from | Key | Name | SteamAppId |
   |---|---|---|---|---|
   | Steam | `HKCU\Software\Valve\Steam\SteamPath`, then `steamapps\libraryfolders.vdf` and each library's `appmanifest_*.acf` (fully installed only, StateFlags bit 4) | `steam:<appid>` | acf `name` | yes |
   | Epic | `C:\ProgramData\Epic\EpicGamesLauncher\Data\Manifests\*.item` (add-ons and incomplete installs skipped) | `epic:<AppName>` | `DisplayName` | no |
   | GOG | `HKLM\SOFTWARE\WOW6432Node\GOG.com\Games\<id>` (DLC skipped via `dependsOn`) | `gog:<gameID>` | `gameName` | no |
   | Ubisoft | `HKLM\SOFTWARE\WOW6432Node\Ubisoft\Launcher\Installs\<id>\InstallDir` | `ubisoft:<id>` | **the install folder's name** (the registry has no title) | no |
   | Folder | each sub-folder of a folder the user added (`add-folder`) | `folder:<name>` | **the folder's name** | no |
   | Custom | `add-custom <name> <save-folder>` | `custom:<name>` | as typed | no |

   The first source to name a key wins. **The key is the game's identity on the server**:
   the backups, the commands and the web's links all hang off it. A fix must never change
   an existing game's key.

2. **Prepare Ludusavi** (`PrepareLudusaviAsync`):
   - `SecondaryManifests.Refuse(Roots(settings))` refuses to run at all if a `.ludusavi.yaml`
     is planted under any root.
   - `LudusaviConfig.Write` writes `config.yaml` into
     `%LOCALAPPDATA%\GameTracker Agent\ludusavi\`.
   - `ManifestStore` places the pinned manifest there as `manifest.yaml`.

   **The roots given to Ludusavi (`Roots()`) are ONLY:**
   - **every** Steam library (`Launchers.SteamLibraries`: the Steam root plus
     `libraryfolders.vdf`'s, network paths skipped), each its own store `steam` root.
     This file used to say Ludusavi reads `libraryfolders.vdf` itself. **It does not (0.31,
     verified on the owner's PC, §5):** with only the main Steam folder as a root, the
     `<base>` saves of every game in a second library were missed;
   - each user-added game folder, store `other`.

   `RestoreRoots()` holds the same Steam libraries, so restores of those saves were already
   allowed.

   **Epic, GOG and Ubisoft install locations are NOT roots.**

3. **Ask Ludusavi:** `ludusavi --config <dir> --no-manifest-update backup --preview --api`
   (`LudusaviRunner.PreviewBackupAsync`). Ludusavi goes through its WHOLE manifest of about
   20k games plus the custom games. Its JSON lists **only the games it found files or
   registry entries for**, keyed by **Ludusavi's manifest title**. `LudusaviRunner.Parse`
   turns each into a
   `LudusaviGame(Title, Decision, Change, Bytes, Files, Failed, SaveFolder, Paths, Registry)`.

4. **Link the Ludusavi titles to installed games.** This is the fragile step:
   - **Custom**: exact title (`preview.Games[game.Name]`). Always works, because the agent
     named the custom game itself.
   - **Everything else**: `Normalise(game.Name) == Normalise(ludusaviTitle)`. `Normalise`
     applies NFKD, keeps letters and digits only, and lowercases. So "DOOM Eternal" matches
     "Doom Eternal", but "The Witcher 3: Wild Hunt - Complete Edition" does NOT match
     "The Witcher 3: Wild Hunt".
   - **Steam only, as a fallback:** `ludusavi find --api --steam-id <appid>` returns the
     manifest title. The answer is cached in `state.json` (`steamTitles`) until the manifest
     changes; a `null` answer is cached too.
   - **Epic, GOG, Ubisoft and Folder games have NO fallback.** A name that differs from
     Ludusavi's title leaves the game unlinked, even when Ludusavi found its saves.

5. **Decide "has saves":** `HasSaves = match is { Files: > 0 }`. Registry-only games
   (`Registry > 0`, `Files == 0`) read as no saves. That is deliberate: registry backup is off
   in v1 (PLAN R5), the config ignores both hives, and a restore refuses a `registry.yaml`.

6. **Record and report:**
   - `state.json` keeps `name`, `source`, `ludusaviTitle`, `hasSaves`, `saveBytes`,
     `saveFolder` and `installDir` for each game.
   - `PUT /api/v2/agent/games` sends the list to the server.

   When the Ludusavi step fails as a whole, every game keeps what it had before (`Known()`),
   and "unknown" never becomes "none".

Every later step depends on the link made in step 4:
- **Backup** runs `backup --force -- <LudusaviTitle>`.
- **Automation** (`BackupAutomation`) only considers games with `hasSaves && ludusaviTitle`.
- **Restore** restores the title stored in the backup.

---

## 2. Why games show "no saves": the candidate causes

These are ranked by how likely they are for an ordinary library. The PC's data decides which
ones are real (§3).

### A. Ludusavi found the saves, but the agent could not link them (name mismatch)
- **Symptom:** Ludusavi's preview contains a title holding the game's files, and no
  installed game has that title (§3 step 3 lists them).
- **Who it hits:**
  - Epic: edition suffixes, ™/®, "Director's Cut" and similar;
  - GOG: "GOTY", "Enhanced Edition";
  - **Ubisoft every time** (the name is a folder name, e.g. "Assassin's Creed Valhalla" may
    be `ACValhalla`);
  - Folder games (folder names);
  - Steam games whose acf name differs and whose app id the manifest does not carry.
- **Fix options** (they combine):
  1. **GOG id:** check `ludusavi find --help`; Ludusavi 0.31 is expected to have `--gog-id`.
     Cache the answer the same way as `steamTitles` (generalise to a per-source id cache
     keyed by manifest id).
  2. **Normalised or fuzzy name:** `find --api --normalized <name>` and/or `--fuzzy`. Verify
     on the PC what 0.31 really supports and returns. Use fuzzy only with a guard; a wrong
     link backs up and RESTORES another game's saves.
  3. **Link by save location:** an unlinked preview title whose files lie under a game's
     `InstallDir` belongs to that game. This is deterministic and needs no name at all.
  4. **Let the user link it in the window:** "these saves were found but not matched", and
     a pick-a-game action, stored in settings (like custom games). **BUILT (AG-7):** the
     window's Settings card *Saves found but not matched* and `gt-agent links`/`link`/`unlink`;
     the rules are `Games/GameLinks.cs` (one game to one title, a link beats a name match,
     never a custom game), and the scan keeps the unmatched list in `state.json`.
     Relinking a game changes the title its NEXT backups are made under. Its older backups
     stay on the server (retention counts them with the new ones, the 7-day floor still
     applies), but a restore checks the archive against the game's CURRENT title, so a
     backup made under the old title is refused (`unknown_game`), never restored elsewhere.

  Whatever links them must be **unambiguous or refuse**: two installed games claiming one
  title, or one game matching two titles, links nothing. That is the same principle as
  `library.linkInstalled` on the server (AG-4). Put the rule in ONE place with unit tests in
  `tests/` (`AgentServiceTests.cs` drives `ScanAsync` with a stub `ILudusavi`, see
  `TestSupport.cs`).

### B. The saves live under the install folder, and Ludusavi was never told where it is
- **Symptom:** no preview title at all for the game. The manifest entry's file paths use
  `<base>`/`<root>` (the install dir), and the game is not on Steam.
- **Why:** `Roots()` passes only Steam and user folders. Ludusavi resolves `<base>` only for
  games it finds under a root.
- **Fix:** add roots for Epic, GOG and Ubisoft. Ludusavi has store-specific root types
  (`epic`, `gog`, `gogGalaxy`, `uplay`, `origin`, `ea`; see `LudusaviConfig.Stores`). Check in
  Ludusavi's README ("Roots") what PATH each store's root expects. Some expect the
  launcher's data folder, others the folder that contains the games. A per-game alternative
  is the PARENT of each `InstallDir` as an `other` root, which works when the folder name
  equals the manifest's `installDir`.
- **Rules that come with a new root:**
  1. `SecondaryManifests.Refuse` scans every root for `.ludusavi.yaml`. A new root is a new
     place a planted secondary manifest stops every run, which is intended. Keep the
     network-path refusal (`\\server\...`) that `SteamLibraries` applies: a UNC root makes
     every scan reach out over SMB with the user's credentials.
  2. **`RestoreRoots()` must learn the same roots, or restores of those saves fail as
     `unsafe_archive`.** The restore allow-list (`Restore/AllowList`, built from the PARSED
     pinned manifest) resolves `<base>`/`<root>` only against `RestoreRoots`. Today that
     holds the Steam libraries and the user folders. Roots and restore roots are two lists;
     consider deriving both from one function so they cannot drift.
  3. `manifest-rules.json` (locations a restore may never write) still applies unchanged. A
     whole-install-folder target stays refused.

### C. The game has no local saves to back up
- Cloud-only or online games: Ludusavi finds nothing, and that is correct.
- Registry-only saves: `Registry > 0`, `Files == 0`. These stay "no saves" by design (R5).
  The window could SAY "saves are in the registry (not backed up)" instead of "no saves".
  That is a wording change in `Presentation/StatusText.cs` and needs a UI/UX review.

### D. The game is not in the pinned manifest snapshot
- The pin is a 2026-12-15 snapshot (`agent/ludusavi.json`). A very new game may be missing.
- **Fix:** re-pin (procedure in `agent/README.md`) and publish a new installer.
- **Workaround meanwhile:** `add-custom` (window: add a custom game).

### E. Ludusavi did not run, or failed for one game
- Check `state.json` `lastScanError` / `lastScanProblems` and `agent.log`.
- A game Ludusavi failed on keeps its previous state.
- A planted `.ludusavi.yaml` under a root stops ALL detection (`SecondaryManifests`), and
  the log says so.

---

## 3. Collect the facts on the PC FIRST

Everything below only reads. Run it in PowerShell. The agent may stay running: a preview
writes nothing but Ludusavi's own cache in the agent's config folder.

```powershell
$app  = "$env:LOCALAPPDATA\Programs\GameTracker Agent"
$data = "$env:LOCALAPPDATA\GameTracker Agent"
$out  = "$env:TEMP\gt-diag"; New-Item -ItemType Directory -Force $out | Out-Null

# 1. What the agent recorded (after a scan from the window or `gt-agent scan`)
$state = Get-Content "$data\state.json" -Raw | ConvertFrom-Json
$games = $state.games.PSObject.Properties | ForEach-Object {
  [pscustomobject]@{ key=$_.Name; name=$_.Value.name; source=$_.Value.source;
                     hasSaves=$_.Value.hasSaves; title=$_.Value.ludusaviTitle; dir=$_.Value.installDir } }
$games | Group-Object source, hasSaves | Select-Object Name, Count     # per-launcher hit rate
$state.lastScanError; $state.lastScanProblems

# 2. Ludusavi's own answer, with the SAME config and manifest the agent used
& "$app\ludusavi.exe" --config "$data\ludusavi" --no-manifest-update backup --preview --api |
  Out-File -Encoding utf8 "$out\preview.json"
$p = Get-Content "$out\preview.json" -Raw | ConvertFrom-Json
$titles = $p.games.PSObject.Properties.Name

# 3. Cause A: titles Ludusavi found saves for that no installed game is linked to
$linked = $games | Where-Object title | ForEach-Object title
$titles | Where-Object { $_ -notin $linked } | Sort-Object | Out-File "$out\unlinked-titles.txt"

# 4. Games without saves, to compare by eye with the list above
$games | Where-Object { -not $_.hasSaves } | Sort-Object source, name |
  Format-Table source, name, key, dir -AutoSize | Out-File -Width 300 "$out\no-saves.txt"

# 5. The config Ludusavi ran with (which roots it had)
Get-Content "$data\ludusavi\config.yaml"
```

Then, for a few games without saves, look up the manifest entry. The YAML is large: use
`Select-String` on `$data\ludusavi\manifest.yaml` for the title, then read its `files:` keys.
If the entry has **`<base>`/`<root>` paths, it is cause B**; if it has `<winAppData>`,
`<winDocuments>` or `<home>` paths that exist on disk, it is cause A or E. Also try
`ludusavi.exe --config "$data\ludusavi" --no-manifest-update find --api --gog-id <id>` and
`find --api --normalized "<name>"` to see what 0.31 really offers (`find --help` first).

Record the counts per source and a few concrete examples of each cause in this file (§5)
before writing code. The fix's tests should use those real names, anonymised if needed.

**Privacy:** `preview.json` and `state.json` hold local paths with the Windows user name.
Do not commit them. Commit only the anonymised examples.

---

## 4. Rules any fix must keep

- **A wrong link is worse than no link.** A backup is uploaded under the game's key and a
  restore writes that title's saves. Linking A's saves to B can restore A's saves over B's
  folder (the allow-list limits WHERE a restore writes, not WHICH game's files go there).
  Ambiguous means no link, with a test for each ambiguity.
- **Ludusavi stays offline and pinned:** `--no-manifest-update` on every run, the manifest
  from `ManifestStore` only, arguments only through `ArgumentList` with names after `--`,
  and the exe hash checked (`LudusaviRunner`). A new `find` call goes through the same
  `RunAsync`/`Offline()` path and keeps its 60 s timeout. A miss exits non-zero, which is
  treated as "no answer", not a failure.
- **No new outbound host.** Everything is local (Ludusavi plus the manifest).
- **`state.json` stays readable by the previous agent version** (a downgrade is refused by
  the installer, but don't rely on that alone). Add fields; never rename or retype them.
- **Server side:** `PUT /api/v2/agent/games` validates and bounds everything
  (`services/agents.js`). `ludusaviTitle` is ≤200 chars and `name` ≤200. Nothing in a
  detection fix should need a server change. If one does, it is a v2 spec change first
  (`openapi/gametracker-v2.yaml`) and the full review set.
- **Restore roots follow scan roots** (§2 B rule 2).
- **Performance:** one `find` per unlinked game per manifest, cached. A library of several
  hundred games must not mean hundreds of Ludusavi runs on every 6-hourly scan. Prefer
  deterministic local linking (cause A, option 3) before spawning processes.
- **Tests:** xunit in `agent/tests/`, with no real Ludusavi, registry or network (stub
  `ILudusavi` and `IRegistryReader`; see `TestSupport.cs`). On Linux, run
  `cd agent && CI=true dotnet test tests/GameTracker.Agent.Tests`. On Windows, a plain
  `dotnet test` works. The real Ludusavi only runs in `agent.yml`'s Windows E2E. If a fix
  changes what the E2E sees (e.g. a new root), extend that E2E: it already plants a custom
  game and asserts `has_saves = t` server-side.
- **Process** (root `CLAUDE.md`):
  - work on branch `claude/codebase-review-hylgjy`;
  - CISO and Architect reviews, plus UI/UX for any window or web wording;
  - CI green, then a squash-merge;
  - `publish-agent` publishes the new installer, and the agent's window then shows "Update
    available".
  - Update `agent/README.md` and this file. Mark the item in `ROADMAP.md` (add one: there is
    no AG item for detection yet).

---

## 5. Findings on the owner's PC

Collected 2026-12-18 on agent 0.2.61, read-only, with the commands in §3. Three Steam
libraries (the main one, plus one each on two other drives); two user game folders; no
Epic, GOG or Ubisoft games.

| Source | Games | With saves | Without |
|---|---|---|---|
| Steam | 14 | 8 | 6 |
| Folder | 42 | 6 | 36 |

Ludusavi's preview listed 30 titles; 14 were linked to installed games.

**F (new cause, FIXED in this change): secondary Steam libraries were not roots.** Both
Black Ops games keep their saves in `<base>/players` in a second library. The folders exist
and hold exactly the files the manifest names, but Ludusavi listed neither game. With each
library added as a `steam` root in a scratch copy of the config, the preview found both. It
also found extra `<base>` files for two games that were already linked, and one game that is
not installed. `Roots()` now passes every library (test:
`AgentServiceTests.Every_steam_library_is_a_ludusavi_root`).

**A (name mismatch): 2 folder games.** These are user folder names that are not the
manifest's titles: a folder named `<Title> (<year>)` and one named with the title squashed
into one word plus an edition. Ludusavi found files for both titles. The first title's only
file is a renderer settings file, so even linked, there would be no real save to back up.
Neither a normalised nor a prefix match is safe for the second one. Option 4 (the owner
links it by hand) is now built (AG-7); renaming the folders also works.

**C (nothing local to back up): Steam 4 and most folders.**
- Steam: an online-only shooter, an online co-op game, a non-game tool, and the
  Black Ops II Zombies app. The Zombies app shares Black Ops II's folder and manifest
  title, so Black Ops II's link covers its files.
- Folder games: for six of them the manifest has an entry, but the folder it names does not
  exist on disk: the game was never played here, or this copy writes its saves elsewhere.
- About a dozen folders under the game roots are not Windows PC games: download and
  software folders, a save folder, Android and VR headset builds, and console titles. Each
  one shows as a "game" with no saves. The window could let the user hide a folder entry.
  That needs a UI/UX review and is not built.

**D (not in the pinned manifest): at least 3** (two folder games, one Steam game).
`add-custom` is the workaround.

**E: none.** `lastScanError` and `lastScanProblems` were empty.

**Saves found for games that are not installed: 13 titles.** Ludusavi finds leftover saves
in Documents and AppData for uninstalled games. Leaving them unlinked is correct: no
installed game owns them. A "saves found for games you no longer have" list is a possible
feature, not a fix.

Not yet checked on this PC: `find --help` (the `--gog-id` and `--normalized` options). No
Epic or GOG games are installed here, so causes A and B for those launchers are untested.
