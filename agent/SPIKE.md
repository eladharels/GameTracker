# AG-1 — Ludusavi spike

Run on 2026-12-14 against **Ludusavi 0.31.0** (tag `v0.31.0`, commit `8844d7b`, MIT), built from
source on Linux. The CLI, its JSON, the backup format and the restore logic are the same code on
Windows. What only a Windows run can answer is listed at the end and belongs to AG-3/AG-5.

Every scenario ran in a sandbox: a fake home folder, a custom game, `--config <dir>`.

---

## Findings

### 1. Always start Ludusavi with no stdin
With stdin attached to a pipe or socket it waited for input indefinitely. With stdin from
`/dev/null` the same command answered at once. **The agent starts every Ludusavi process with
stdin closed, stdout read in full and parsed as JSON, and a timeout.** Ludusavi's own docs add:
stdout can be empty on some errors (check before parsing), and stderr carries human-readable
warnings worth logging.

### 2. Configuration the agent owns
The agent writes Ludusavi's `config.yaml` itself, in its own config directory (`--config`):

| Setting | Value | Why |
|---|---|---|
| `release.check` | `false` | The agent pins the Ludusavi version; it must not look for updates |
| `backup.format.chosen` | `zip` | One file per game per backup: one thing to hash and upload |
| `backup.retention` | `full: 1`, `differential: 0` (the default) | Versions are kept on the **server**; locally only the latest |
| `roots` | the launchers' libraries + the folders the user picks | How Ludusavi finds installed games (plan: "folders I choose") |
| `customGames` | the user's custom save folders | Games Ludusavi does not know |
| `redirects` | set per restore (finding 6) | Cross-PC restore |

Every command passes `--no-manifest-update`; the agent updates the manifest itself, on a schedule
(`ludusavi manifest update`, ~18 MB from `raw.githubusercontent.com`, about 1 s here).

### 3. Commands and their JSON
All with `--api`. The shape is `docs/schema/general-output.yaml` in Ludusavi's repo.

| Purpose | Command |
|---|---|
| What would be backed up | `backup --preview --api` |
| Back up | `backup --force --api --path <dir> [game…]` |
| List local backups | `backups --api --path <dir>` |
| What a restore would write | `restore --preview --api --path <dir> <game>` |
| Restore | `restore --force --api --path <dir> <game>` |
| Steam app id → title | `find --api --steam-id <id>` (Elden Ring 1245620 → "Elden Ring", score 1.0) |
| Name → title | `find --api --normalized "<name>"` (scored, e.g. 0.897) |

Per game: `decision` (Processed / Ignored), `change` (New / Different / Same) and, per file,
`bytes` and `change`. `overall.changedGames` gives `{new, different, same}`, which is exactly what
the window's "changed since last backup" card needs.

### 4. Backup layout
```
<dir>/Spike Game/
  mapping.yaml                  # name, drives, and per backup: when, os, every file's SHA-1 and size
  backup-20261214T174651Z.zip   # drive-0/<absolute path>... (drive-C/... on Windows)
```
**An unchanged game produces no new zip** (`change: Same`): the agent uploads only when `change`
is New or Different. The **upload unit** is the game's folder: `mapping.yaml` plus the one zip
(Ludusavi restores only folders that have a `mapping.yaml`). The agent packs the two into one
archive, hashes it, and uploads that.

### 5. Restore round-trip
Changed a save, previewed (the preview listed `save.dat` as Different and `options.ini` as Same),
restored, and the file was back to its backed-up content. `errors` was null.

### 6. Backups hold ABSOLUTE paths, so another PC needs a redirect
Restored on a second "PC" (another home folder) **without** a redirect, the preview targeted the
**original** absolute paths: on Windows, the first PC's `C:\Users\<name>\...`. With a `restore`
redirect from the old home to the new one, the preview targets the new location and reports
`originalPath` for each file. So:
- the server stores, with each backup, the profile root it was taken from (`C:\Users\alice`);
- before a restore, the agent adds a redirect from that root to the current profile when they
  differ. Same PC: no redirect.

### 7. A tampered backup can write anywhere, and the preview shows it
A backup whose `mapping.yaml` and zip were edited to include `…/outside/pwned.txt`, and one with
`…/SpikeGame/../../../outside2/x.txt`, both came back from `restore --preview` with those targets
(the `..` already normalised by Ludusavi). **Ludusavi itself does not confine a restore.** The
preview writes nothing, so **the agent's control is: preview, check every target, then restore**:
- every target, normalised again by the agent, must be under an allowed prefix: the save
  locations the manifest (or the user's custom game) declares for **that** game, resolved on this
  PC, plus redirect targets;
- no executables (`.exe .dll .bat .cmd .ps1 .vbs .lnk .scr`…);
- refuse the whole restore on any violation: a partly applied restore is worse than none.

The manifest makes the allowed prefixes concrete: Elden Ring declares
`<winAppData>/EldenRing/<storeUserId>` (tag `save`) and `<winAppData>/EldenRing/GraphicsConfig.xml`
(tag `config`), so its allowed prefix is `%APPDATA%\EldenRing\`.

### 8. The manifest
53,683 titles, 23,353 with save locations. Each has the Steam id (and extra ids), install folder
names, and save paths tagged `save` or `config`. Mapping an installed game to a title: Steam by
app id (`find --steam-id`), others by name with a minimum score, and an unmatched game listed as
"no known save location" with the option to add a custom folder.

---

## Consequences for the next phases

- **AG-2 (server)**: `save_backups` gets `source_profile` (the profile root) and the archive's
  SHA-256; a backup is one archive (mapping + zip). Nothing about paths is decided by the server.
- **AG-3 (agent)**: a `LudusaviRunner` that owns the config file, closes stdin, applies a timeout
  and parses JSON; installed-game mapping through `find`; upload only on New/Different.
- **AG-5 (restore)**: preview → path check (finding 7) → redirect (finding 6) → safety backup →
  restore. The path check is the security boundary of remote restore and gets its own tests,
  including both tampered cases above.

## Open, Windows only (AG-3 / AG-5)
- **Registry**: Ludusavi restores `registry.yaml` too. A tampered one could write
  `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. The path check must cover registry keys:
  only what the manifest declares for that game, never Microsoft, Classes or Policies trees.
- **Junctions and symlinks** under an allowed prefix that point elsewhere: resolve before checking.
- **Documents moved to OneDrive** (known-folder redirection): which path the game really uses.
- **Files locked** by a running game, and detecting that the game is running.
- **Steam `<storeUserId>`** paths with several Steam accounts on one PC.
- **The Windows release binary**: `ludusavi-v0.31.0-win64.zip` from the GitHub release, its
  SHA-256 pinned in the agent build. It could not be fetched from here (the release API is outside
  this session's GitHub scope), so AG-3's Windows CI job pins it.
- Starting it without a console window flashing (`CreateNoWindow`).
