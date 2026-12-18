# GameTracker Mobile — Remediation Roadmap

Source: a three-role review (CISO, Architect, UI/UX) of the Android app **as added** in
commit `9334c1a` ("add mobile"), 2026-09-27. Every item was read from
`git show 9334c1a:mobile/<path>`. Line numbers refer to that commit, not to the working tree.
Nothing was changed during the review.

Baseline at review time: `mobile/` has no tests beyond the two Android Studio templates
(`ExampleUnitTest.kt`, `ExampleInstrumentedTest.kt`). There was no CI job for it; the Android
workflow arrives in PR #6. The app talks to the frozen **v1** API
(`https://gametracker.etech.ink/api/`) with the 12-hour session JWT from
`POST /api/auth/login`.

Items marked ✔ were checked by hand against the backend as well as against the app. That
applies where the finding depends on what the server does, for example MOB-10 and MOB-13.

---

## How to use this file

- Every finding has a stable ID (`MOB-1`, `MOB-2`, …). Use the ID in commit messages and PR
  titles, for example `Fix MOB-12: undo snackbar must not touch a destroyed view`.
- Tick `[ ]` → `[x]` in the same PR that lands the fix, and add a line to the **Fix log** at
  the bottom (ID, PR, date, one line).
- If you decide not to fix an item, tick it and mark it **Won't fix** with the reason. Don't
  delete it: the reasoning is the documentation.
- **Definition of done** for each item (from `mobile/CLAUDE.md` and the root `CLAUDE.md`):
  1. A test that fails before the fix and passes after, where one can be written. Use a JVM
     unit test under `mobile/app/src/test/` for logic, and a Robolectric or instrumented test
     for lifecycle and view behaviour.
  2. The Android CI job (`.github/workflows/android.yml`) is green.
  3. CISO review for anything touching auth, storage, network or the manifest. Architect
     review for anything structural. UI/UX review for anything a user sees.
  4. Anything that changes what the app sends to the backend must keep
     `test/api-contract.test.js` and `test/api-surface.test.js` green. v1 shapes are frozen.

Severity: **Critical**: fix before anyone installs a build. **High**: fix before the next
release. **Medium**: planned work. **Low**: cleanup or polish.

---

## Progress

| Section | Items | Done |
|---|---|---|
| SEC — Security | 9 | 9 |
| COR — Correctness | 9 | 9 |
| ARC — Architecture & build | 8 | 8 |
| UX — Design & accessibility | 27 | 25 |
| **Total** | **53** | **51** |

Severity is stated in each item's heading.

---

## SEC — Security

### [x] MOB-1 ✔ Critical — Release builds log bearer tokens and the login password — *fixed in PR #6*
- **Where:** `app/src/main/java/com/example/gmaetrackermobile/ApiClient.kt:10-14`.
- **Why:** `HttpLoggingInterceptor.Level.BODY` is installed unconditionally, in release as well
  as debug. Every request and response is written to logcat, including:
  - the `Authorization: Bearer <jwt>` header on every call;
  - the `POST /auth/login` body, which holds the password in plaintext;
  - the response body, which holds the token.

  On many devices logcat is readable over `adb`, and it ends up in bug reports and OEM crash
  uploads. `mobile/CLAUDE.md:23` says the interceptor is for "debug builds". The code does not
  do that.
- **Fix:**
  - Install the interceptor only when `BuildConfig.DEBUG` is true.
  - Even in debug, use `Level.HEADERS` with `redactHeader("Authorization")`, never `BODY`,
    because the login body is the password.
  - Add a JVM test that builds the release client and asserts it has no logging interceptor.

### [x] MOB-2 ✔ Critical — `MainActivity` is exported, so any app or `adb` can skip login and biometrics — *fixed in PR #6*
- **Where:** `AndroidManifest.xml:29-33`, `MainActivity.kt:41-65`.
- **Why:** `android:exported="true"` with no permission lets any installed app, or
  `adb shell am start -n …/.MainActivity`, open the main screen directly. `MainActivity`
  never checks for a session. It reads the token from `SharedPreferences` in every fragment.
  So a device with a stored token opens straight into the library, and the fingerprint prompt
  in `LoginActivity` never runs. The biometric lock is decided by which door you use.
- **Fix:**
  - Set `exported="false"`. `LoginActivity` stays the only launcher.
  - `MainActivity.onCreate` must itself refuse to render without a live session and route to
    `LoginActivity`.

### [x] MOB-3 ✔ High — Logout keeps the token when biometrics is on — *fixed in PR #6*
- **Where:** `MainActivity.kt:149-153`, `ProfileFragment.kt:304-308`.
- **Why:** both logout paths remove `token` only when `fingerprint_enabled` is false. With
  biometrics on, "Log out" leaves a working bearer token on disk. The next fingerprint touch
  (any enrolled finger on the device) resumes the session. The user asked to end the session,
  and it did not end.
- **Fix:**
  - Logout always deletes the credential.
  - Fingerprint unlock is for a *live* session only; after a logout the user types the
    password again.
  - Clear the per-user local data at the same time (see MOB-7).

### [x] MOB-4 ✔ High — `allowBackup="true"` with empty rules backs up the token — *fixed in PR #6*
- **Where:** `AndroidManifest.xml:11-13`, `res/xml/backup_rules.xml:8-13`,
  `res/xml/data_extraction_rules.xml:6-19`. Both rule files are the unedited templates.
- **Why:** Auto Backup copies every `SharedPreferences` file to the user's cloud backup and to
  device-to-device transfers. That includes `auth.xml` (token, username, biometric flag) and
  `app_prefs.xml` (notes, search history). A restored device, or a new phone, starts with a
  still-valid bearer token that was never issued to it.
- **Fix:**
  - Exclude the `auth` preferences from `cloud-backup` and `device-transfer`, for both the
    API 31+ `data_extraction_rules` and the pre-31 `full-backup-content`.
  - Alternatively set `allowBackup="false"`.
  - Once MOB-6 lands, the token is bound to a Keystore key that never leaves the device, so a
    restored copy is useless anyway. The exclusion is still needed until then.

### [x] MOB-5 ✔ High — No 401 handling: after the 12-hour JWT expires everything fails silently — *fixed in PR #6*
- **Where:** every call site. Examples: `LibraryFragment.kt:450-475` (a non-2xx is simply not
  rendered), `HomeFragment.kt:101-115`, `InsightsFragment.kt:43-57`, `ProfileFragment.kt:78-101`
  (`// fail silently`), `SearchFragment.kt:298` (a 401 becomes "No games found").
  Also `LoginActivity.kt:45-53`: the biometric unlock succeeds on any stored token.
- **Why:** the backend session is a 12-hour JWT. After it expires, every screen shows empty
  or stale data with no message. Fingerprint unlock "succeeds" into a dead session, because it
  only checks that a string exists in preferences. Users read this as "my library is empty".
  The web app had the same defect (root ROADMAP P0-6).
- **Fix:**
  - One OkHttp interceptor that recognises a 401 on an authenticated call. It clears the
    session, records why ("session expired"), and sends the user to `LoginActivity`, which
    says so.
  - Before unlocking with a fingerprint, compare the token's `exp` with the clock and treat
    an expired token as no token.
  - A 403 is not a 401 and must not sign the user out.

### [x] MOB-6 ✔ High — Token stored in plaintext; biometric is a UI gate with no `CryptoObject` — *fixed in PR #12*
- **Fixed:**
  - The token is held in memory only. With fingerprint unlock on, a copy is SEALED by
    `TokenVault`: AES-256-GCM in the Android Keystore (StrongBox where available), per-use
    strong biometric, invalidated by a newly enrolled fingerprint. Only the ciphertext, IV
    and `exp` are in preferences.
  - `CryptoPrompt` is the app's only `BiometricPrompt` and always passes a `CryptoObject`.
    The prompt's authorised cipher is what decrypts the token.
  - `KeyPermanentlyInvalidatedException`: the sealed copy is dropped, unlock turns off, and
    the login screen says why.
  - Upgrade: the old plaintext `"token"` is deleted from disk on first start and kept in
    memory; with fingerprint unlock on, the first prompt seals it, and cancelling ends the
    session.
  - Pinned: `SessionStoreTest` (10 tests: nothing in the clear, sealed copy only for the
    current token, unseal only the sealed session while live, migration) and
    `test/runtime.test.js` (no plaintext `"token"` outside SessionStore, no prompt without a
    CryptoObject, the key's parameters, no security-crypto).
- **Behaviour change:** with fingerprint unlock OFF nothing survives the process, so after
  Android kills the app the password is needed again (before, the plaintext token restored
  the session).
- **Residual:** an attacker with code execution in the app's process can still read the
  token from memory while the app runs. Root can also do that. Out of scope for storage.
- **Where:** `LoginActivity.kt:114-118` (the token goes into `SharedPreferences("auth")` in the
  clear), `LoginActivity.kt:43-57` and `:69-78` (`BiometricPrompt.authenticate(promptInfo)`
  with no `CryptoObject`), `ProfileFragment.kt:178-211`, `SettingsActivity.kt:41-81`.
- **Why:**
  - The fingerprint check decides nothing cryptographically. Its only effect is a
    `startActivity` call. Anything that can read or bypass the app's code path gets the
    token: MOB-2 is one example, a backup is another (MOB-4), and on a rooted or debuggable
    build the preferences file itself.
  - `mobile/CLAUDE.md` and `SECURITY_FIXES.md:61` described this as secure storage.
    It wasn't.
- **Fix:**
  - Generate an AES-256-GCM key in the Android Keystore with
    `setUserAuthenticationRequired(true)` and
    `setUserAuthenticationParameters(0, AUTH_BIOMETRIC_STRONG)`. Use `StrongBox` where the
    device has it.
  - Keep only the ciphertext and IV in preferences.
  - Decrypt only inside `BiometricPrompt.authenticate(promptInfo, CryptoObject(cipher))`, so
    a successful prompt is what produces the token.
  - Handle `KeyPermanentlyInvalidatedException`, which fires when fingerprints are
    re-enrolled: drop the key and fall back to the password.
  - Do **not** use `EncryptedSharedPreferences` / `security-crypto`. It is deprecated, and it
    does not bind decryption to the biometric.
- **Behaviour note:** any finger enrolled on the device unlocks the app. That is inherent to
  Android biometrics and should be stated where the toggle is.

### [x] MOB-7 ✔ Medium — Local per-user data outlives logout, and notes are stored under two keys — *fixed in PR #13*
- **Fixed** (`UserData.kt`, `SignOut.kt`):
  - Notes, star ratings and search history are in ONE store per account: a preferences file
    named from a hash of the username. The next account on the phone sees none of it, and the
    owner gets it back on signing in again. The second, never-read note store is gone.
  - **Owner's decision:** signing out keeps it, because notes exist nowhere else. Profile ->
    "Remove my data from this phone" deletes it, together with the account's calendar events.
  - The calendar settings and event map moved out of `auth`, into `calendar.xml` under
    per-account keys. Another account's sync can no longer delete them. `calendar.xml` is
    excluded from backup and device transfer: its event ids belong to this phone's calendar, and
    a restored map made a sync on the new phone delete whatever events had those ids there (a bug
    that predates this item). Notes and ratings are still backed up, as before.
  - **Owner's decision:** signing out asks whether to remove the account's calendar events,
    when it has any. Both sign-out buttons go through `SignOut`.
  - The data from before this change moves once to the account signed in when the update first
    runs, which is the account that wrote it on the phones this shipped to.
  - Pinned: `UserDataTest` (isolation, removal, migration), and `test/runtime.test.js` (no
    per-user key outside `UserData`, both sign-outs through `SignOut`, `calendar.xml` excluded).
  - Removing calendar events never reports success it did not have: an event leaves the map
    only once its delete went through, and with access revoked the ids are kept and the user is
    told (CISO + Architect review).
- **Residual:**
  - The pre-MOB-7 data goes to the account whose username is stored when the update first runs
    (the last to sign in). On a shared phone that may not be the account that wrote it. It was
    visible to every account already, so nothing new is revealed.
  - On a shared phone, every account's notes go into the device owner's backup; restored, they
    stay in their own files, reachable only when that account signs in.
  - Signing out because the session EXPIRED does not ask about the calendar: the data is kept,
    as with any sign-out, and the next sign-out asks.

### [x] MOB-8 ✔ Low — Certificate pinning: decision recorded; add a network security config instead — *fixed in PR #14*
- **Fixed:** `res/xml/network_security_config.xml` refuses cleartext on every API level, and
  release builds trust the system CAs only; user CAs are trusted in debuggable builds only
  (`<debug-overrides>`). Every Glide load goes through `SafeUrl.https`, the app's twin of
  `safeUrl.js`: `https` with a host, or protocol-relative read as https, and nothing else.
  Pinned in `SafeUrlTest` and `test/runtime.test.js`, which also fails if a `<pin-set>` is
  added without revisiting the decision below.
- **Where:** `ApiClient.kt:13-15` (default `OkHttpClient`); there is no
  `android:networkSecurityConfig`. `minSdk = 24` (`build.gradle.kts:15`).
- **Why:**
  - **Do not pin.** The server is self-hosted behind Let's Encrypt-style certificates that
    rotate every 60–90 days, and the app ships to a handful of users with no remote config.
    A pin that goes stale bricks every installed copy until an update ships. The threat it
    addresses (a mis-issued certificate for `etech.ink`, or a user-installed CA) is small for
    this deployment.
  - What *is* worth doing: on API 24–27 cleartext is permitted by default. Glide loads
    server-supplied cover URLs, so an `http://` cover goes out in the clear. Unlike
    `frontend/src/safeUrl.js`, nothing on the client checks the scheme of those URLs.
- **Fix:**
  - Add `network_security_config.xml` with `cleartextTrafficPermitted="false"` and
    system-only trust anchors in release. User CAs are allowed in the debug overlay only.
  - Load cover URLs only when the scheme is `https`.
  - Revisit pinning (with a backup pin and an expiry) only if the app is ever distributed
    publicly.

### [x] MOB-9 ✔ Low — A longer-lived, revocable mobile credential (follow-up to MOB-5) — *fixed in PR #14*
- **Design:** CISO-reviewed before any code. Approved with 11 conditions, all implemented and
  pinned.
- **What happens:**
  - At a PASSWORD sign-in with fingerprint unlock on, the app mints a personal access token
    (`MobileToken`):
    - scope `library` only;
    - a fixed 30-day expiry, never renewed;
    - named "Android app · <model> · <time>", at most 60 characters with the timestamp whole.
  - The token replaces the 12h JWT and is sealed at once by the MOB-6 key. The sealed copy's
    kind, token id and expiry are bound into the AES-GCM AAD.
  - If the prompt does not seal it, it is revoked with the JWT, and the JWT is the session
    again. It is never kept unsealed.
  - A failed mint is not retried. The 12h session carries on, and a toast says so.
  - With fingerprint unlock off, nothing is minted.
- **Revocation:**
  - Sign-out revokes the token, presenting the token itself and only its own id.
  - Its id is kept in the clear, so a token whose sealed copy was lost (a new fingerprint, a
    failed sign-out) is revoked by the next password sign-in, using the fresh JWT.
  - Turning fingerprint unlock off asks for confirmation, then revokes and signs out.
  - The app never lists tokens.
- **Pins:**
  - `SessionStoreTest`, `MobileTokenTest`.
  - `test/api-surface.test.js` (`ANDROID_ROUTES`: every call reachable with a library token).
  - `test/api-contract.test.js` (the request reaches the real mint as sent; the response
    fields the app reads are pinned).
  - `test/runtime.test.js` (scope, lifetime, who may mint, adopt and revoke what).
- **Residual risks (CISO):**
  - A password change does not sign the phone out: revoke it in My Account.
  - Losing `ldap.requiredGroup` leaves it working for up to 30 days, unless an admin revokes it.
  - A stolen unlocked phone keeps access for up to 30 days instead of 12 hours.
  - A library token can list and revoke the owner's other tokens on v1.
  - A user switch on one phone leaves the previous account's token unrevoked until it
    expires: the new account cannot revoke it (404), and it shows in that owner's My Account.
- **Follow-ups (backend, not blocking):**
  - A PAT may revoke only itself, and minting or listing needs a session. This changes a
    frozen v1 route's status, so it needs owner sign-off and a contract pin.
  - Optionally revoke a user's PATs when their password changes.

---

## COR — Correctness

### [x] MOB-10 ✔ High — "Add" on a search result silently demotes a game already in the library
- **Where:** `SearchFragment.kt:315-321` (always sends `status = "Wishlist"`),
  `GameAdapter.kt:150-153` (the Add button shows for every result). On the backend:
  `services/library.js:408` (`ON CONFLICT(user_id, game_id) DO UPDATE SET status=excluded.status`)
  and `recordStatusEvent`.
- **Why:** tapping Add on a game the user has already marked `done` rewrites it to `wishlist`.
  The upsert does what it was asked. The consequences go beyond that one row:
  - A `source='user'` row lands in `user_game_status_events`. That history is permanent.
    Per the root CLAUDE.md it "cannot be backfilled", and it skews the statistics page.
  - A status-change notification goes out on every channel the user has configured.
  - Search results carry no "already in your library" indicator, so nothing warns the user.
    The web app refuses this case (`libraryMatch.js`, FE-3).
- **Fix:**
  - Fetch the library once and match results by `game_id`, using the shared
    `test/library-match-vectors.js` rules.
  - Show "In library · Done" instead of Add.
  - Never send a status on a re-add of an owned game.

### [x] MOB-11 High — Invented statistics are presented as the user's own
- **Where:** `GameExtras.kt:5-16`, `:36`, `:56-66`, `:71-77`. They are consumed at:
  - `HomeFragment.kt:124,129` ("Hours tracked");
  - `HomeAdapters.kt:39-41` (progress bar and "Nh played");
  - `InsightsFragment.kt:75-99` (total hours, average rating, "Top genres");
  - `LibraryFragment.kt:552-556` ("N games · Nh tracked");
  - `GameDetailsFragment.kt:115-116,128-129` (genre, "Nh played").
- **Why:** hours played, completion progress, genre and default star ratings are derived from
  a hash of the game id, "so the UI looks real" (`GameExtras.kt:9-10`). Nothing tells the user
  the numbers are invented. A finished game shows "4.5★ · 87h" the user never entered, and the
  Insights page draws a "Top genres" chart from random labels. The web app goes the other way
  on purpose: the stats page shows an em dash rather than an invented zero. This does not
  "look real". It is wrong data.
- **Fix:**
  - Remove every mock value.
  - Show only what the server knows: counts by status, release years, and the real
    `GET /api/user/:username/stats` completions and durations.
  - Where the server has nothing, show nothing or "—".
  - Genre can come from the catalog later. Hours can't come from anywhere today, so drop the
    UI for them.
  - Ratings and notes may stay as *local* features only if they are labelled "on this
    device".

### [x] MOB-12 High — Undo snackbar crashes the app when the user leaves the screen within 5 s, and the delete is lost
- **Where:** `LibraryFragment.kt:504-547`, especially `:518-523`.
- **Why:** the delete is deferred to `Snackbar.onDismissed`. That callback calls
  `viewLifecycleOwner.lifecycleScope` and `requireContext()`. If the user switches tab or opens
  a game during the 5-second window, the fragment's view is destroyed. The timeout still fires,
  and `getViewLifecycleOwner()` throws `IllegalStateException`, which is a crash. Even without
  the crash, the removal was never sent, so the "removed" game comes back on the next load.
- **Fix:**
  - Run the deferred delete in a scope that outlives the view, for example an
    application-scoped repository or `WorkManager`.
  - Or send the DELETE immediately and make Undo re-add the game.
  - Never touch `viewLifecycleOwner` from a callback that can outlive the view.
  - Add a Robolectric test: delete, then destroy the view, then advance 5 s.

### [x] MOB-13 ✔ Medium — Status writes ignore the server's answer; `unreleased` is offered as a choice; `""` is sent for an unknown date — *fixed in PR #15*
- **Fixed:** `GameStatus` is the one place the statuses are spelled. Every add/update body is
  built by `GameStatus.request`: lowercase, and `null` for an unknown date. The route's
  answer is modelled (`GameUpsertResult`). Library, Details and Search show the status the
  server STORED, and say why when it differs ("isn't out until …, so it stays Unreleased").
  Unreleased is gone from the status sheet and the chips. Pinned in `GameStatusTest`,
  `test/runtime.test.js` and the api-contract Android gate.
- **Where:**
  - `GameTrackerApi.kt:22-27`: `Response<Unit>` discards the body.
  - `LibraryFragment.kt:301` offers "Unreleased" as a choice; `:346-385` updates optimistically.
  - `GameDetailsFragment.kt:53` omits Unreleased entirely.
  - `models.kt:35`: `release` returns `""`, which `SearchFragment.kt:319`,
    `LibraryFragment.kt:367` and `GameDetailsFragment.kt:247` send as `releaseDate`.
- **Why:**
  - `POST /api/user/:u/games` answers `{success, status, coerced}`. The server decides
    `unreleased` from the stored date (`statusForDate`, D7). Asking for `playing` on a
    future-dated game stores `unreleased`, and asking for `unreleased` on a released game
    stores `wishlist`. The app shows the requested value and a success snackbar, until the
    next reload contradicts it.
  - The statuses are sent capitalised (`"Done"`). The server lowercases them only because
    this app does that (`library.js:306-312`).
  - `""` for an unknown date works today only because `effectiveReleaseDate` treats it as
    falsy. The correct value is `null`.
- **Fix:**
  - Model the response.
  - Render `status` from it, and when `coerced` is true explain why ("Not released yet, kept
    as Unreleased").
  - Remove Unreleased from the pickers.
  - Send the lowercase canonical values, and `null` for an unknown date.

### [x] MOB-14 ✔ Medium — Backlog reorder is N unconditional calls with the results ignored — *fixed in PR #15*
- **Fixed:** `BacklogOrder`. A drag sends the WHOLE backlog in one `PUT …/backlog-reorder`,
  applied in one transaction. A failure reloads the server's order and says so. Drag (and its
  handle) is off while a search narrows the list. Cards show the game's position in the
  whole backlog, like Home, never the stored number. Pinned in `BacklogOrderTest`, the
  api-contract Android gate (the real route, driven with the app's body) and
  `test/runtime.test.js`.
- **Where:** `LibraryFragment.kt:248-271`. The drag delta is computed on the filtered list at
  `:490-495`. `GameAdapter.kt:129-131` shows `#backlog_order`; `HomeAdapters.kt:74` shows
  `#position+1`.
- **Why:**
  - A drag of k places sends k sequential `PUT …/backlog-order {direction}` calls and never
    checks a response. A failure part-way leaves the backlog half-moved, with no error.
  - The positions come from the list *after* the in-library search filter. With a search
    active, "moved 2 down" in the filtered view is a different move in the real backlog.
  - Library cards show the stored `backlog_order` while Home shows the list index. Once the
    stored numbers have gaps, the two screens disagree about the same game's position (web
    FE-24).
  - The backend already has the right primitive: `PUT /api/user/:username/backlog-reorder`
    with the whole order, in one transaction (`index.js:973`).
- **Fix:**
  - Send one `backlog-reorder` call with the full backlog order.
  - Disable drag while a search filter is active.
  - Show the list position everywhere.
  - On failure, reload and say so.

### [x] MOB-15 ✔ Medium — Search: a failure reads as "No games found", and stale responses win — *fixed in PR #15*
- **Fixed:**
  - `SearchResults` classifies every search as found, empty, or failed with a reason:
    offline, signed out, rate limited, or server.
  - Each reason has its own fixed message and a Try again button (not when signed out).
  - The server's `X-Catalog-Degraded` header is shown as "results may be incomplete", so a
    provider outage is never presented as an exhaustive answer.
  - A new search cancels the one in flight, and an answer for any query but the current one
    is dropped.
  - Pinned in `SearchResultsTest` and `test/runtime.test.js`.
- **Where:** `SearchFragment.kt:292-303` (every non-2xx and every exception becomes
  `emptyList()`), `:263-289` (the `catch` is therefore unreachable), `:44-45` and `:229-241`
  (debounce with no cancellation of the previous request).
- **Why:**
  - A network outage, a 401 (MOB-5), a 429, or a provider outage all render the empty state
    "No games found for 'x'". The user concludes the game doesn't exist.
  - Each keystroke pause launches a new coroutine without cancelling the last. A slow earlier
    query can land after a later one and overwrite it. This is the web's FE-2.
- **Fix:**
  - Return a result type that can say empty, failed or unauthorised, and show a retry state
    for failures.
  - Hold the search `Job` and cancel it before starting another. Alternatively, drop any
    response whose query is not the current one.

### [x] MOB-16 ✔ Medium — Game Details offers library-only actions for games that are not in the library — *fixed in PR #15*
- **Fixed:**
  - `GameDetailsFragment.newInstance(game, inLibrary)`. Search passes the user's own
    library row when the game is owned, so Details shows its real status (this also closes
    MOB-39's first bullet).
  - A game that is not in the library gets one action, "Add to library". Status chips,
    rating, notes, Refresh and Remove are hidden. After the add, the screen becomes the
    library entry.
  - The add goes through `LibraryAdd`, now shared with Search, so the MOB-10 fresh-library
    check cannot be skipped on one screen.
  - Remove asks for confirmation (this screen has no undo).
  - Pinned in `test/runtime.test.js`.
- **Where:** `GameDetailsFragment.kt:111-130`, `:198-206`, opened from search at
  `SearchFragment.kt:121-130`.
- **Why:** the same screen serves search results and library entries. For a search result it
  still shows "Remove from library" (a DELETE for a row that doesn't exist), "Refresh"
  (metadata refresh of a non-library game fails) and local notes/rating. Its status chips
  silently *add* the game. The "Remove" button has no confirmation and no undo, while the
  library list has a 5-second undo.
- **Fix:**
  - Pass an `inLibrary` flag, or look the game up.
  - For non-library games show a single "Add to library" action.
  - Give Remove the same undo (or a confirmation) as the list.

### [x] MOB-17 ✔ Medium — Coroutine scopes: unscoped `CoroutineScope(Dispatchers.IO)` and fragment-scoped work on views — *fixed in PR #14*
- **Fixed:**
  - `ProfileFragment`'s unscoped stats load and every view-touching fragment coroutine run
    on `viewLifecycleOwner.lifecycleScope`.
  - Work that must finish after the view goes (calendar writes, "Remove my data") stays on
    the fragment's scope, marked `// outlives the view:`, and guards its UI updates.
  - `SearchFragment.onDestroyView` cancels the pending debounce.
  - The three legacy activities, never in the manifest and holding the remaining unscoped
    coroutines, are deleted with their four layouts.
  - Pinned in `test/runtime.test.js` (each rule mutation-checked).
- **Where:**
  - `LoginActivity.kt:99` and `ProfileFragment.kt:79`: unscoped `CoroutineScope(Dispatchers.IO)`.
  - Fragment `lifecycleScope` doing view work: `GameDetailsFragment.kt:234,277,311`;
    `SearchFragment.kt:263,309,357,362`; `ProfileFragment.kt:240,256`.
  - `SearchFragment.kt:44-45`: `searchHandler` is never cleared in `onDestroyView`.
- **Why:**
  - Unscoped jobs outlive the screen. `ProfileFragment` calls `requireContext()` on an IO
    thread after the fragment may have detached, and swallows the resulting exception.
  - Fragment `lifecycleScope` outlives the *view* when the fragment goes on the back stack,
    so these coroutines update destroyed views.
  - The debounce runnable can fire `performSearch()` against a destroyed view.
- **Fix:**
  - `lifecycleScope` in activities; `viewLifecycleOwner.lifecycleScope` for anything that
    touches views.
  - Remove callbacks in `onDestroyView`.
  - This is largely subsumed by MOB-19 (ViewModels).

### [x] MOB-18 Low — Library "Unreleased" filter and count include any game with a blank date
- **Where:** `LibraryFragment.kt:418-421`, `:485-487`.
- **Why:** a `done` or `playing` game with no stored date is counted, and listed, as Unreleased.
  The chip count then disagrees with the server's status and with the web app.
- **Fix:** filter on `status == "unreleased"` only.

- **Done (PR #15):** the chip count and the list use the status alone. Pinned.

---

## ARC — Architecture & build

### [x] MOB-19 Medium — No data layer: every screen refetches the whole library, twice
- **Where:**
  - `LibraryFragment.kt:74` and `:81-84`, `HomeFragment.kt:40` and `:43-46`,
    `InsightsFragment.kt:35-41` (each loads in `onViewCreated` **and** `onResume`, so there
    are two GETs every time a tab opens).
  - `ProfileFragment.kt:51` and `:78-101`, `ProfileFragment.kt:273-296` (more full fetches).
  - `MainActivity.kt:85-97`: a new fragment instance on every tab tap.
  - The token and username are read from `SharedPreferences` in about 20 places.
- **Why:**
  - The full library is downloaded roughly 2× per tab switch.
  - Scroll position, filter and search text are lost on every tab change.
  - Auth handling (MOB-5) has no single place to live.
  - `mobile/CLAUDE.md:231` already lists this as debt.
- **Fix:**
  - A `LibraryRepository` (single in-memory source, explicit refresh).
  - Finish `SessionStore` as the ONLY reader of the credential. It exists since PR #6
    (MOB-3/MOB-5), but about 25 call sites still read
    `getSharedPreferences("auth").getString("token")` themselves (Home, Library, Search,
    Insights, Profile, GameDetails), with `"auth"`/`"token"` hard-coded outside
    `SessionStore.PREFS`/`KEY_TOKEN`. Those raw reads are the debt; route them through
    `Session.get(ctx).bearer()`.
  - One `ViewModel` per screen.
  - Show/hide fragments instead of replacing them, or use Navigation with saved state.

- **Done (PR #15):**
  - `LibraryRepository` over `LibraryCache` (JVM-tested): one copy, keyed by the credential,
    30 s, concurrent readers share a request, every write drops it, and a read that started
    before a write is not stored. `getLibrary` has one caller.
  - Every `"auth"` read goes through `Session` (token, username). `display_name` reads are gone:
    nothing on the phone ever wrote it.
  - Tabs are shown and hidden; Details opens over the hidden tab.
  - Pinned in `test/runtime.test.js`.
  - **Not done, deliberately:** a ViewModel per screen. With the tabs kept and one library
    copy it adds no behaviour today; revisit if a screen needs state across a rotation.

### [x] MOB-20 Medium — Release build: no R8, a `com.example` application id, no signing or versioning
- **Where:** `app/build.gradle.kts:10`, `:14`, `:17-18`, `:24-25`; `proguard-rules.pro` (template only).
- **Why:**
  - `isMinifyEnabled = false`: no shrinking or obfuscation, so the release APK carries every
    unused library, Compose included (MOB-22).
  - `applicationId = "com.example.gmaetrackermobile"`: Google Play rejects the `com.example`
    namespace. Changing the id later is a *new app* to Android, so users lose their data and
    must reinstall. Better to change it before anyone depends on it.
  - The "gmae" typo runs through the namespace and theme (`Theme.GmaeTrackerMobile`).
  - `versionCode = 1` with no release signing config.
- **Fix:**
  - Pick the final id now, for example `ink.etech.gametracker`, and rename the package in
    the same change.
  - Enable R8, with keep rules for the Gson-reflected models in `models.kt` (a missing rule
    serialises every field as `null`) and for Retrofit interfaces.
  - Add a signing config that reads from CI secrets, never from the repo.

- **Done (PR #15):**
  - The app id and package are `ink.etech.gametracker` (owner's decision: now, with a one-time
    uninstall; the old app's on-phone notes and ratings do not move). `Theme.GameTracker`.
  - R8 and resource shrinking are on. Every `models.kt` class is kept whole, plus the Retrofit
    interface and the full-mode rules Retrofit 2.9.0 lacks. `android.yml` reads the BUILT dex
    and fails when a Gson field lost its name: a missing rule otherwise builds green.
  - Signing stays outside Gradle, in CI with a key the build never sees (MOB-40), and
    `versionCode` is the run number. So no Gradle signing config, on purpose.

### [x] MOB-21 Medium — Outdated dependencies and `kapt`
- **Where:** `app/build.gradle.kts:63-83`, `gradle/libs.versions.toml:10`.
- **Why:** several libraries are two or more years behind current stable:
  - `retrofit`/`converter-gson` 2.9.0, `okhttp logging-interceptor` 4.11.0;
  - `material` 1.9.0 (under a Material 3 theme that expects newer components);
  - `biometric` 1.1.0, `kotlinx-coroutines-android` 1.6.4 (on Kotlin 2.0.21);
  - `fragment-ktx` 1.6.2, `recyclerview` 1.3.1, `glide` 4.15.1.

  Glide's compiler runs through `kapt`, which is in maintenance mode and slows every build.
  Nothing tracks vulnerabilities for this tree: no Dependabot, and Trivy scans only the
  Docker images.
- **Fix:**
  - Move everything into `libs.versions.toml` and upgrade to current stable.
  - Glide via KSP.
  - Add a Dependabot `gradle` entry for `/mobile`, and include `mobile/` in the
    dependency-verification metadata that the CI job enforces.

- **Done (PR #15):** every version in `libs.versions.toml`; Retrofit 2.11.0, OkHttp 4.12.0,
  coroutines 1.9.0, Glide 4.16.0, RecyclerView 1.4.0, Material 1.12.0, Fragment 1.8.5
  (Biometric 1.1.0 is still the latest stable). Glide's kapt compiler is removed rather than
  moved to KSP: it only generates code for an `AppGlideModule`, which this app has none of, so
  kapt is gone entirely. The Compose plugin and dependencies are gone too (MOB-22).
  `verification-metadata.xml` was regenerated from an EMPTY Gradle home by a one-off CI step on
  the self-hosted runner, reviewed, committed, and the step removed. **That was a one-off
  exception, never a precedent** (CISO): the step ran tests, lint and assemble with a network
  and no verification on the production host. Regenerate locally or on a GitHub-hosted runner.
  The new hashes were checked off that host: 50 Maven Central artifacts by the CISO reviewer,
  three by me, and EVERY hash, Google Maven included, by `verify-maven-hashes.yml` on a
  GitHub-hosted runner (it runs whenever the file changes): **818 of 818 equal** on its first
  complete run (PR #15, run 40077599743, commit eb6064d). The Gradle wrapper is excluded
  from Dependabot, and `android.yml` refuses a distribution other than its own pinned
  `GRADLE_DISTRIBUTION_SHA256`. Not declared directly: appcompat and activity, which arrive
  transitively; declaring them is a metadata change of its own. Dependabot watches `/mobile` (Gradle only: npm
  installs run lifecycle scripts on the production host).

### [x] MOB-22 Medium — Dead code: three legacy activities, an unused Compose stack, an unreachable logout menu
- **Where:**
  - `GameDetailsActivity.kt`, `GameSearchActivity.kt`, `MyLibraryActivity.kt` (434 lines, not
    in the manifest, so they crash if ever started) and their three layouts.
  - `ui/theme/Color.kt`, `Theme.kt`, `Type.kt` (the Compose theme, never called).
  - `build.gradle.kts:4`, `:39-41`, `:47-60`: the Compose plugin, `compose = true`, the BOM,
    `ui`, `material3`, `activity-compose`, tooling and test artifacts.
  - `activity_main.xml:8-14` (a `gone`, 0-dp toolbar holding `main_menu`) and
    `MainActivity.kt:73-83` and `:149-159`: that logout path can never be reached.
  - `MainActivity.kt:161-166` (`refreshCurrentFragment`, never called).
  - `GameDetailsFragment.kt:69-74`: `callback = parentFragment as? …` is always `null`,
    because details are added to the activity container, so every `callback?.` is a no-op.
  - `GameExtras.kt:83-90` (the unused note API; see MOB-7).
  - `display_name` is read (`HomeFragment.kt:53`, `ProfileFragment.kt:65`) but never written.
- **Why:** this is the Compose runtime shipped for nothing, and two logout implementations,
  one of them dead. When MOB-3 was fixed, it had to be fixed in both. Reviewers keep
  re-reading code that cannot run.
- **Fix:**
  - Delete all of it.
  - For the display name, either fetch it from `GET /api/user/me` or drop the lookup.

- **Code part done (PR #15):** the three activities were already gone; the Compose theme
  (`ui/theme`), the hidden toolbar with its unreachable sign-out, `refreshCurrentFragment` and
  the always-null Details callback are deleted (tabs refresh in `onHiddenChanged`, MOB-19), and
  the `display_name` reads with MOB-19. The note API is in use since MOB-7. Pinned.
- **The Compose dependencies and plugin were removed with MOB-21**, whose metadata
  regeneration covers the changed resolution.

### [x] MOB-23 Medium — Server URL is hard-coded to production; debug builds use the live backend
- **Where:** `ApiClient.kt:17`; `mobile/CLAUDE.md:323` ("APK tested against the live
  production backend").
- **Why:**
  - Every debug build, test run and emulator session logs in to production with real
    accounts. Combined with MOB-1, that put real passwords in developer logcat.
  - GameTracker is self-hosted, yet the app can only ever talk to one instance.
  - Staging (`GameTracker-stg`) can't be targeted at all.
- **Fix:**
  - `buildConfigField("String", "API_BASE", …)` per build type: debug → staging, release →
    production.
  - Optionally a server-URL field on the login screen (https only; see MOB-8).

- **Done (PR #15):** `BuildConfig.API_BASE` per build type. Release is production, with no
  override, so a published APK cannot be built to talk elsewhere. Debug takes
  `-PgtDebugApiBase`; with none it still falls back to production, because no staging URL is
  recorded anywhere in this repo (owner: set it in `~/.gradle/gradle.properties`). https and a
  trailing `/api/` are required at build time. The login-screen server field is not done: one
  instance is what this app is for today. Pinned in `test/runtime.test.js`.

### [x] MOB-24 Medium — No tests
- **Where:** `app/src/test/…/ExampleUnitTest.kt` and `app/src/androidTest/…/ExampleInstrumentedTest.kt`
  (templates only).
- **Why:** none of the behaviour in this file is pinned: logging in release (MOB-1), logout
  (MOB-3), 401 handling (MOB-5), the undo crash (MOB-12), the stale-search race (MOB-15).
  The backend repo pins its equivalents; this tree has nothing.
- **Fix:** start with JVM tests for the pure logic, and Robolectric for fragment lifecycle.
  Each item above names the test it needs.

- **JVM part done (PR #6 to #15):** 13 suites under `app/src/test`, run by CI on every
  build (`testDebugUnitTest testReleaseUnitTest`). Of the items above:
  - MOB-1 logging in release: `ApiClientLoggingTest`.
  - MOB-3 logout and MOB-5 401 handling: `SessionStoreTest`, `SessionExpiryInterceptorTest`.
  - MOB-12 the undo: `PendingRemovalsTest`.
  - MOB-15 the search states: `SearchResultsTest`. The stale-search race itself is the
    fragment's (`query != currentQuery`), so it is pinned in `test/runtime.test.js`.
  - Since: `GameStatusTest`, `BacklogOrderTest`, `LibraryMatchTest` (the shared vectors),
    `LibraryCacheTest`, `LibraryWriteInterceptorTest`, `MobileTokenTest`, `UserDataTest`,
    `SafeUrlTest`.
  - The two template tests are deleted.
- **Robolectric (fragment lifecycle): not added.** It fetches the Android runtime jars itself
  at test time, from the network, which the offline phase 2 of the CI build (MOB-37) refuses.
  The fragment behaviour it would test is pinned from source in `test/runtime.test.js`.

### [x] MOB-25 Low — Emit the app's API contract from the code instead of regex-parsing Kotlin
- **Where:** the backend drift gate (`test/mobile-api.js`, added alongside PR #6) reads
  `GameTrackerApi.kt` and `models.kt` with regular expressions.
- **Why:** a regex over source text breaks on formatting, default arguments, annotations
  spread over lines, or a `@SerializedName`. A break shows up either as a false failure or,
  worse, as a silently empty route list.
- **Fix:**
  - A JVM unit test in `mobile/` reflects over `GameTrackerApi` (the Retrofit method
    annotations: verb, path, `@Path`/`@Query`/`@Body` types) and over the request and
    response models (field names, after `@SerializedName`).
  - It writes `mobile/api-contract.json`, which is committed.
  - The backend gate reads that JSON. A CI step fails if regenerating it changes it.

- **Done (PR #15):** `ApiContractTest` reflects over `GameTrackerApi` and the `models.kt`
  classes and compares the result with the committed `mobile/api-contract.json`; it runs in the
  Android job, so a stale file fails CI there. `test/mobile-api.js` reads the JSON, and still
  fails closed: counts, anchors, the model list against `models.kt`, the route count against
  the interface. The regex parser and its self-tests are gone.

### [x] MOB-26 Medium — Documentation contradicts the code
- **Where and what:**
  - `mobile/CLAUDE.md`:
    - `:14` says API 36 is "Android 15"; it is Android 16.
    - `:23` says the logging interceptor is "debug builds"; it is in every build (MOB-1).
    - `:108-114` describes 3 tabs; there are 5: Home, Discover, Library, Insights, Profile.
    - `:139` mentions a "Status spinner"; the screen uses chips.
    - `:150` says the username is trimmed; it isn't (MOB-34).
    - `:165` says the token is "Cleared on logout"; it isn't with biometrics (MOB-3).
    - `:173` says network calls use `lifecycleScope`; see MOB-17.
    - `:181-192`: the palette table matches nothing in `colors.xml` (`#181A20` vs `#111218`,
      accent `#22B8F6` vs `#5B8DEF`, wishlist `#6B7280` vs `#8890A8`).
    - `:222` says the token is protected; see MOB-4 and MOB-6.
    - `:230` says the app name is misspelled; it's the theme name that is.
  - `mobile/SECURITY_FIXES.md`:
    - `:61` claims "Tokens are stored securely in SharedPreferences".
    - `:67` claims the change "Eliminates the credential bypass vulnerability". That was a
      client-side empty-field check; the server is the control.
  - `mobile/UI_UX_IMPROVEMENTS.md` describes things that are not in the code:
    - `:7-11` a 3-item nav;
    - `:15-19` a toolbar with settings and logout (it is `gone`);
    - `:33-34` source filter chips and pull-to-refresh on search;
    - `:51` source pills.
  - Root `CLAUDE.md:1022`: `GameTracker-mobile` (`../GameTracker-mobile/`), but the app now
    lives in `mobile/` in this repo.
- **Why:** the mandatory reviewers read these files as the specification. A reviewer who
  trusted `CLAUDE.md:23` would have passed MOB-1.
- **Fix:**
  - Rewrite `mobile/CLAUDE.md` from the code.
  - Mark `SECURITY_FIXES.md` and `UI_UX_IMPROVEMENTS.md` as historical, the way the root
    repo does.
  - Update the root `CLAUDE.md` pointer.

- **Done (PR #15):** `mobile/CLAUDE.md` corrected from the code: Android 16, logging in debug
  only (true since MOB-1), the five tabs (Discover is the search tab), status chips, the login
  checks as they are, the token (MOB-3/6), coroutine scopes (MOB-17), the file tree (the new
  helpers, no Compose theme), and the palette summarised FROM `colors.xml` instead of a stale
  copy. `SECURITY_FIXES.md` and `UI_UX_IMPROVEMENTS.md` carry a "historical" banner naming what
  is false. The root `CLAUDE.md` already points at `mobile/`.

---

## UX — Design & accessibility

### [x] MOB-27 Medium — Error messages show raw server JSON and exception text; lockout and outage read as a failed password
- **Where:**
  - `LoginActivity.kt:123-126` (`"Login failed: " + errorBody().string()`) and `:128-134`
    (`"Error: ${e.localizedMessage}"`).
  - `"Error: ${e.message}"` snackbars: `LibraryFragment.kt:382,541`,
    `GameDetailsFragment.kt:268,298,337`, `SearchFragment.kt:286,338`.
  - `MainActivity.kt:130,144`.
- **Why:**
  - Users see `Login failed: {"error":"Invalid credentials"}` and
    `Error: Unable to resolve host "gametracker.etech.ink"`.
  - A 429 lockout (15 minutes) and the 503 directory outage (UP-21) are shown the same way
    as a wrong password. That invites more retries, which prolong the lockout. The web app
    fixed exactly this (FE-4, `loginErrors.js`).
  - Exception text also leaks host and stack details into screenshots.
- **Fix:** one mapping from HTTP status and exception class to a sentence:
  - 401 → "Wrong username or password";
  - 429 → "Too many attempts, try again in N min" (from `Retry-After`);
  - 503 → "Sign-in is unavailable right now";
  - I/O failure → "Can't reach the server".

  Parse `{error}` only for logging.

- **Done (PR #15):** `ErrorText` (JVM-tested) is the one mapping. Sign-in follows the web's
  `loginErrors.js`: 401 wrong password; 429 "try again in N minutes" from `Retry-After`; 403
  "ask an administrator"; 5xx "unavailable right now"; no answer "can't reach the server".
  Every other failure is "Couldn't <action>. Try again." or the unreachable sentence. No
  server body or exception message reaches the screen (`test/runtime.test.js` scans every
  line outside `Log.*`). The button says "Sign in", as the web does.

### [x] MOB-28 Medium — Settings screen states things that aren't true
- **Where:** `SettingsActivity.kt:86-96`; the biometric toggle is duplicated at
  `SettingsActivity.kt:27-83` and `ProfileFragment.kt:167-212`.
- **Why:**
  - "Notifications — On", "Connected sources — Steam, IGDB, RAWG — 3" and
    "Appearance — Dark" are string literals. The app knows nothing about the user's
    notification channels; they live in My Account on the web. It doesn't know which
    providers the server has configured either.
  - Two screens edit the same biometric flag with different copy.
- **Fix:**
  - Remove the rows, or back them with real data. `GET /api/capabilities` and the
    notification settings on `/api/user/me` are candidates.
  - Keep one biometric control.

- **Done (PR #15):** the Settings screen is deleted. Everything on it was either the second
  copy of the fingerprint control or untrue: "Notifications On", "3 connected sources",
  "Appearance Dark" and "v2.4.0" were literals. Profile keeps the ONE fingerprint switch and
  now shows the real `versionName`. Notification channels live in My Account on the web,
  which this app does not reach.

### [x] MOB-29 Medium — Text contrast fails WCAG AA across the app
- **Where and ratios (computed, WCAG 2.x):**
  - `gt_text_muted #4A5068` (`colors.xml:52`): **2.35:1** on the screen `#111218`, **2.18:1**
    on cards `#181A22`. It is used for real content, not decoration:
    - the search result header "No games found for '…'" (`fragment_search.xml:170`) and
      "Recent searches" (`:100`);
    - Game Details section labels (`fragment_game_details.xml:124,161,197`);
    - `activity_settings.xml:63,117`, `fragment_profile.xml:181,233`;
    - every input hint (`activity_login.xml:96,128`, `fragment_library.xml:105`,
      `fragment_search.xml:62`).
  - `gt_text_dim #5B6175` (`colors.xml:58`): **3.04:1** on `#111218`, **2.82:1** on `#181A22`
    (`widget_settings_row.xml:39`, `activity_settings.xml:150`).
  - White on the status badges (`item_game.xml:55`, `:103`, at 9–10 sp): **2.28:1** on done
    `#22C55E`, **2.27:1** on playing `#22B8F6`, **2.80:1** on backlog `#F97316`.
  - The error snackbar `#FF4D4F` on `#2D3142` (`SnackbarHelper.kt:41,55`): **3.94:1** at 14 sp.
  - White on the default accent `#5B8DEF` (`themes.xml:40-44`, `colorOnPrimary`): **3.23:1**,
    and **3.53:1** on the Pink preset. Passes only for large or bold ≥14 sp labels.

  AA requires 4.5:1 for body text and 3:1 for large text.
- **Fix:**
  - Raise muted/dim text to at least `#8890A8` (5.88:1), which the palette already uses as
    `gt_text_secondary`.
  - Use dark text (`#0C0D11`) on the light status colours.
  - Brighten the error red for text on dark surfaces.
  - Pick `colorOnPrimary` per preset by contrast. The web app computes it the same way for
    its presets.

- **Done (PR #15), except `colorOnPrimary`:**
  - `gt_text_muted` `#858CA4` and `gt_text_dim` `#8890A8`: both >= 4.5:1 on every surface.
  - Status badges, the backlog-position badge, the checked Details chip and "Mark as Done"
    use `gt_on_status` `#0C0D11`, >= 4.5:1 on all five status colours.
  - Error snackbar text is `#FF6B6B` (4.64:1 on its background).
  - `test/runtime.test.js` computes the ratios FROM `colors.xml`.
  - `colorOnPrimary` per preset: done with MOB-33 (dark ink wins on all six; computed in
    the test).

### [x] MOB-30 Medium — Screen-reader semantics: labels on decoration, none on controls, drag-only reorder
- **Where:**
  - Unlabelled controls: the five accent dots (`fragment_profile.xml:195-223`) are
    focusable `View`s with no `contentDescription` and no selected state.
    `ThemeManager.PRESET_NAMES` exists and is never used for accessibility. The star rating
    (`GameDetailsFragment.kt:187`) announces "Rate 3 star" with no current value.
  - Decorative icons that *are* labelled, so TalkBack reads each row twice:
    `fragment_profile.xml:261,322,397,415`; `fragment_library.xml:64,96,180`.
    Every cover is labelled "Game cover" (`item_game.xml:42`, `item_continue.xml:37`,
    `item_up_next.xml:42`), which is noise in a list.
  - The login error (`activity_login.xml:164`) has no `accessibilityLiveRegion`, so a failed
    sign-in is silent to a screen-reader user.
  - The username and password fields (`activity_login.xml:89-125`) have no `autofillHints`,
    so password managers work poorly.
  - Backlog reordering is drag-only (`GameAdapter.kt:133-138`) and the status sheet is
    long-press-only (`GameAdapter.kt:157-160`). Neither has an accessibility action. The web
    fixed the equivalent in FE-23.
- **Fix:**
  - Label the dots with the preset names and expose the selected state.
  - Set decorative icons to `importantForAccessibility="no"`.
  - Add a live region to the login error, and `autofillHints="username"` / `"password"`.
  - Add `AccessibilityAction`s "Move up", "Move down" and "Change status" to library rows.

- **Done (PR #15):** the accent dots are labelled with their preset names and expose a
  selected state; the stars say the current rating; decorative icons and covers are
  `importantForAccessibility="no"`; the sign-in fields carry `autofillHints` (the error already
  had a live region); library rows have "Change status" and, in the reorderable backlog, "Move
  up" / "Move down" actions that save the whole order like a drag. Pinned.

### [x] MOB-31 Medium — Edge-to-edge is not handled, although `targetSdk = 36`
- **Where:** `build.gradle.kts:16`; `activity_main.xml:2-35`. There are no
  `fitsSystemWindows`, `WindowInsets` or `enableEdgeToEdge` references anywhere in `mobile/`.
- **Why:** from Android 15, apps targeting SDK 35+ are drawn edge-to-edge, and on Android 16
  the opt-out is gone. Screen headers can sit under the status bar. The fixed-height 72-dp
  bottom nav, plus the fragment container's hard-coded `paddingBottom="80dp"`, will clip or
  overlap under the gesture/navigation bar. **Verify on an Android 15/16 device before
  fixing.**
- **Fix:**
  - Call `enableEdgeToEdge()` in each activity.
  - Apply the status-bar inset to screen headers, and the navigation-bar inset to the bottom
    nav (drop the fixed height).
  - Size the fragment container's bottom padding from the nav's measured height.

- **Done (PR #15), to be checked on a phone:** `EdgeToEdge` (WindowCompat, not
  androidx.activity, which arrives only through Compose). Both activities draw edge-to-edge
  with transparent bars. The screens are padded by the status bar and cutout, the bottom nav
  grows by the navigation bar (Material pads its own content), and the screens end above the
  nav AS MEASURED instead of a fixed 80dp. The sign-in form is padded on both sides. No
  emulator here, so the first look is on the owner's Android 15/16 phone with the next APK.

### [x] MOB-32 Low — Touch targets under 48 dp, and 9–11 sp text
- **Where:**
  - Game Details back button, 40×40 dp (`fragment_game_details.xml:36-38`).
  - Library clear-search button, 40×40 dp (`fragment_library.xml:114-116`).
  - Sort button, 40 dp tall (`fragment_library.xml:47-49`).
  - 14 text views at 8–11 sp, including the 9 sp and 10 sp status badges
    (`item_game.xml:55`, `:103`).
- **Why:** Material and Android accessibility guidance call for 48×48 dp targets. 9–10 sp
  all-caps on a coloured badge is unreadable for many users, and fails contrast too (MOB-29).
- **Fix:**
  - Use `minWidth`/`minHeight="48dp"`, or `TouchDelegate`, keeping the visual size.
  - Set a floor of 12 sp.

- **Done (PR #15):** Details back, Library clear-search and sort, the drag handle, the Add
  button, the Search button and the Details buttons are 48dp. Every text size is at least
  12sp, the Insights donut included (now in sp, so it follows the font scale). Pinned.

### [x] MOB-33 Low — Accent palette differs from the web app, and one preset matches a status colour
- **Where:** `ThemeManager.kt:31-40`, `themes.xml:40-73`, `colors.xml:33`.
- **Why:**
  - The web ships six presets: Violet `#8b5cf6` (the default), Blue, Emerald, Amber, Rose
    and Cyan.
  - The app ships five: Blue `#5B8DEF` (the default), Purple, Green, Orange and Pink. The
    names differ and the hues don't match, so the same user sees two brands.
  - The Purple preset `#8B5CF6` is also the *Unreleased* status colour, and Green and Orange
    match *Done* and *Backlog*. With those accents, an accent-coloured control looks like a
    status.
- **Fix:**
  - Adopt the web's six presets, names and default.
  - Move the status colours off the preset hues, or render status with a shape or icon as
    well as colour.

- **Done (PR #15):** the web's six presets, names, order and Violet default
  (`ThemeManager`, `themes.xml`), and the web's status palette (`--color-status-*`): light
  tints, none equal to a preset, and every status badge also carries its label (the owner's
  choice: distinct shades plus a label). The brand drawables moved from the old blue to
  violet. Six 48dp-tall picker cells with a centred 40dp circle. `test/runtime.test.js` reads
  both lists from the web's source and computes `colorOnPrimary` contrast per preset. A
  colour saved by the old picker falls back to Violet.

### [x] MOB-34 Low — Login input handling
- **Where:** `LoginActivity.kt:81-97`.
- **Why:**
  - The username is lowercased but not trimmed, so an autocorrect trailing space sends
    `"alice "`.
  - A password made only of spaces is refused client-side (`password.trim().isEmpty()`),
    although the server may accept it.
- **Fix:**
  - Trim the username.
  - Only check that the password is non-empty.

- **Done (PR #15):** `LoginInput` (JVM-tested) trims and lowercases the username and only
  requires a non-empty password; the message names the empty field. Pinned.

### [x] MOB-35 Low — Smaller UX defects
- **Where and what:**
  - Biometric switch (`ProfileFragment.kt:191-195`): `onAuthenticationFailed` is
    *non-terminal* (the prompt stays open), yet it un-checks the switch. That fires the
    listener, which says "Fingerprint login disabled" while the prompt is still up.
  - Cancelling the auto-shown fingerprint prompt prints
    "Authentication error: Cancel" in the error style (`LoginActivity.kt:58-62`).
  - No re-lock when the app returns from the background. The fingerprint gate runs only at
    cold start. Decide whether it is an app lock; if it is, see MOB-6.
  - Missing price shows "TBA" (`GameDetailsFragment.kt:119`), which reads as an unannounced
    release date.
  - Missing cover in list rows falls back to the system "broken image" icon
    (`GameAdapter.kt:125`); `CoverBinder` already draws a letter tile.
  - About 99% of copy is hard-coded (`strings.xml` has two entries; layouts carry
    `tools:ignore="HardcodedText"`). There is no localisation, and the RTL layout declared by
    `supportsRtl` is untested.
- **Fix:** individually small. Group them into one UI polish PR after MOB-29 to MOB-31.

- **Done (PR #15):**
  - The fingerprint switch: a finger not recognised is non-terminal and keeps the prompt up
    (MOB-6's `CryptoPrompt`); cancelling the login prompt is a neutral notice, not an error.
  - **No re-lock on return from the background: the owner's decision** (no app lock).
  - A missing price reads "No price"; a list row with no cover gets `CoverBinder`'s letter
    tile; a game with no date reads "Date unknown", never "Unreleased" (a status).
  - **Not done: localisation.** Moving ~all copy to `strings.xml` and testing RTL is a project
    of its own; nothing here makes it harder.

### [x] MOB-36 Low — Session and fingerprint polish left over from PR #6 (UI/UX review)
- **Where and what:**
  - `Session.ended` has no replay, so an expiry signalled while another activity is on top
    is dropped. Since PR #6, `MainActivity.onResume` still shows the expiry notice (it reads
    `Session.redirecting`). A future activity that calls the API must collect the flow or
    re-check the session on resume (documented on `Session.ended`).
  - The Sign In button stays enabled during "Checking session…" (`LoginActivity.verifyAndEnter`).
    The token check is already race-safe (`clearIfCurrent`); disabling the button is polish.
  - After cancelling the fingerprint prompt there is no way to retry it: `btnBiometric`
    (`activity_login.xml`) is `gone` and never shown. Show it when `hasLiveToken()` is true.
    Also treat `ERROR_NEGATIVE_BUTTON`/`ERROR_USER_CANCELED` as silent (see MOB-35).
  - Mixed terms: "Sign In" on the button, "sign in again" in the notice, "login with
    password" in the failure text. Settle on "sign in" and "fingerprint". The two toggle-off
    messages also differ ("Fingerprint unlock off." vs "Fingerprint unlock off").
  - The expiry notice is set in `onCreate`, before the view is attached, so the live region
    may not announce it. Use `announceForAccessibility` after layout.
  - When the username is prefilled, focus the password field.
  - The offline notice is a Toast. The rest of the app uses `SnackbarHelper`.
- **Fix:** one small PR, with MOB-35.

- **Done (PR #15):** `Session.ended` stays documented (no replay; `MainActivity.onResume`
  re-checks). Sign in is disabled while the stored session is checked; the fingerprint retry
  button and the silent cancel came with MOB-6. "Sign in" and "fingerprint" throughout, the
  toggle-off messages agree. The login notice is announced after layout; a prefilled
  username starts in the password field; the offline notice is a snackbar.

### [x] MOB-37 Medium — Android CI: build code has network access on the production host
- **Where:** `.github/workflows/android.yml`, the "Build and test inside the container" step.
- **What:** the Gradle container runs on Docker's default bridge network. Build code (kapt
  processors, lint jars, unit tests) can therefore reach every port the host publishes:
  - the backend on `BACKEND_BIND` (0.0.0.0:3000 by default), where `X-Forwarded-For` can be
    spoofed past the login limiter;
  - the MCP port;
  - the smoke stacks;
  - the LAN, including the directory server.

  Dependencies are hash-verified, so this needs a malicious artifact that was verified
  anyway, or a compromised PR author. It is still reach the build does not need.
- **Fix:** two phases:
  - resolve dependencies and install the SDK with network (e.g. `gradlew --dependency-verification
    strict dependencies` plus the lint and AGP runtime artifacts);
  - run `test`/`lint`/`assemble` with `--offline` in a second container under `--network none`.

  Iterate on the runner, since only it can build. Pin `--network none` on the second phase in
  `test/runtime.test.js`.
- **Interim mitigation:** `BACKEND_BIND=127.0.0.1` with `TRUST_PROXY=2` (root README, "Reverse
  proxy topology") takes the backend port off the reachable set.
- **Source:** CISO review of PR #6.

- **Done (PR #15):** two containers. Phase 1 (network) prunes the Gradle home, reinstalls the
  SDK and runs only `gtPrefetch` (`gradle/ci/prefetch.init.gradle`), which downloads every
  artifact listed in `verification-metadata.xml`, strict, and reports any the repositories
  cannot serve. Phase 2 runs tests, lint, assemble and the R8 dex check `--offline` under
  `--network none`. The wrapper distribution is re-downloaded and re-checked every job and kept
  only from phase 1 to phase 2. Residual: Gradle plugins run in phase 1, with a network.
  Pinned in `test/runtime.test.js`.

### [ ] MOB-38 High — The self-hosted runner (the production host) runs every CI job as root
- **Code side done (PR #15):** no workflow step needs root any more. gitleaks and trivy are
  cached in the runner user's home and re-checksummed on every run. The smoke data directory
  changes owner through a throwaway container. `test/runtime.test.js` fails on any `sudo`.
  **Left: the host switch**, in `OPERATOR_RUNBOOK.md` ("MOB-38"). Tick this item once that
  is done.
- **Where:** the runner service on the production host. It is not in this repository.
- **What:** every CI step runs as uid 0 beside the live stack. That covers `npm ci`, the image
  builds, Trivy, the smoke stacks, deploy and the Android job's host-side steps. PR #6 found
  this when the Android job's uid-0 guard fired. Gradle itself now runs as `BUILD_UID` 10001,
  but the other jobs are unchanged.
- **Fix (operator):**
  - Run the runner service as a dedicated non-root user in the `docker` group. Note that `docker`
    group membership is still root-equivalent on the host, so this narrows accidents, not a
    determined attacker. The durable answer is the one root `CLAUDE.md` already gives: move the
    PR path to GitHub-hosted runners, or make the repository private.
  - Re-check every step that writes outside `RUNNER_TEMP` and the workspace. For example, deploy
    writes to `/home/docker/gametracker`.
- **Owner / date:** the repository owner, date to be set. Recorded by the CISO re-check of PR
  #6 (74d21bf).

### [x] MOB-39 Low — Follow-ups from the PR #8 reviews (MOB-10/11/12)
- **Where and what:**
  - A search result opened in `GameDetailsFragment` falls back to `currentStatus = "Wishlist"`
    (`GameDetailsFragment.kt`, status chips). For a game the user already owns, tapping a chip
    overwrites a status they were never shown. It is an explicit tap and predates PR #8. Show
    the owned status (`LibraryMatch.owned`) there too. Source: CISO review.
  - A small race remains between Search's fresh library check and the add. The real fix is
    server-side: v1's upsert overwrites the stored status (frozen), and v2's
    `addResolvedGame` already keeps it. Moving the app to v2 (MOB-9's PAT) closes it.
  - The "In library · Done" badge needs a contentDescription ("In your library, status Done"),
    and `maxLines` for large font scales.
  - Add makes up to three requests with no in-flight state: disable the button while it runs.
  - "Couldn't check your library. Try again." has no Retry action.
  - Insights "Games tracked" repeats the library total; consider "Completed this year" once
    `GET /api/user/:username/stats` is on mobile.
  - New strings are hardcoded, like the rest of the app (MOB-35).
  - A removal that fails after the library screen was replaced is not reported to the NEW
    screen: its next load shows the game again (the server still has it), but nothing
    reloads it at that moment. Emit failures on a flow the visible screen collects.
  - Search runs its library refresh after the search, not in parallel, and the search row
    re-normalises every library name on each bind (`LibraryMatch.owned`). Fetch in
    parallel and precompute the normalised rows once per fetch. Source: Architect review.
  - Contrast of 10 sp white on the green and grey status fills, and the 44 dp add button
    (MOB-29, MOB-32).
- **Source:** CISO and UI/UX reviews of PR #8.

- **Done (PR #15):**
  - A search result opens Details as the OWNED row, with its real status, or with only "Add"
    (MOB-16).
  - The badge reads "In your library, status Done" to TalkBack and keeps to one line.
  - Add is disabled while its requests run; "Couldn't check your library" has a Retry action
    (nothing was posted, so retrying is safe).
  - A refused removal is said by `MainActivity`, on whatever screen is showing
    (`PendingRemovals.failures`, JVM-tested): the tab that asked may be hidden.
  - Search reads the badges' library copy in parallel with the search.
  - Contrast and target size: MOB-29 and MOB-32.
  - **Not done:** precomputing normalised rows (a 2,000-game library re-normalises on bind;
    not measured to matter), Insights "completed this year" (needs the stats route on
    mobile), and the check-then-add race, which only the server can close (v2's
    `addResolvedGame`; recorded as the move to v2).

### [x] MOB-40 ✔ Medium — Distribute the app: one signed APK at one URL — *done in PR #9*
- **Asked for:** "only one copy of the APK on each deploy, served by the server under a
  specific URL."
- **What exists now:**
  - **URL:** `https://gametracker.etech.ink/download/gametracker.apk`. The frontend's nginx
    serves it as a download (`application/vnd.android.package-archive`, `attachment`,
    `no-cache`, a `default-src 'none'` CSP). Every other `/download/` path is a 404, never
    the SPA with a 200. It is public on purpose: the APK holds no secret and is useless
    without an account.
  - **One copy:** on every push to `main` that builds the app, `android.yml` signs the
    release APK and renames it over `/home/docker/gametracker/apk/gametracker.apk`
    (atomic), then deletes anything else in that directory. No GitHub artifact is uploaded.
    The unsigned APK and the signing directory are removed with the job. The directory is
    mounted READ-ONLY into the frontend container, so a deploy serves exactly that one file.
    A deploy without an app change keeps serving the same file.
  - **Signing:** a stable release key from the `android-release` GitHub environment. The
    environment is requested only on a push to `main`, and its branch rule admits `main`
    alone. The key is never in the Gradle container. build-tools are installed fresh from the
    verified command-line tools, not from the SDK volume build code can write. The native
    parsers (`aapt2` package and version check, `zipalign`) run in a network-less container
    WITHOUT the key; the key container runs only `apksigner`, also without network (CISO
    review). With no key configured, nothing is published (a warning) and the file already
    there stays. An unsigned or debug-signed APK is never published. Setup:
    `OPERATOR_RUNBOOK.md`, "MOB-40".
  - **Never backwards:** a run publishes only if its commit is still `main`'s head
    (`git ls-remote`) and its versionCode is not lower than the published one. A re-run of
    an old run publishes nothing (CISO and Architect reviews).
  - **Updates install in place:** `versionCode` is `android.yml`'s run number
    (`-PgtVersionCode`), so each publish is higher than the last. A local build is still 1.
  - Pinned by `test/runtime.test.js`, and fetched by the smoke test.
- **Residual, open:**
  - The APK is built by the same untrusted-build container as ever. Signing attests "CI built
    this from `main`", not that the build was clean (MOB-37 and MOB-38 still apply).
  - **Publishing is not gated on the main pipeline.** `android.yml` publishes on its own
    success, even if the same push's backend tests (including the app-to-API contract gate),
    Trivy or deploy fail. So the served APK can briefly expect a backend that is not the one
    running. A real gate is not possible on one runner: the Android job would wait for a
    deploy that cannot start until it finishes, and `workflow_run` is banned here. The
    contract gate still runs on the pull request before merge. (Architect review.)
  - The web app links to it from **My Account -> Android App** (`MobileAppSection.jsx`,
    PR #10): the button appears only when the file exists, with install steps. Still open:
    show the signer certificate's SHA-256 there once it is recorded (CISO note: for a
    sideloaded app it is the only thing a user can check the first install against).
  - Partly addresses MOB-20 (signing and versioning). R8 and the `com.example` id remain.
    Changing the id later makes installed copies a different app.
  - **Lose the key and no future APK updates an installed one.** Users would have to
    uninstall, losing the device-only ratings and notes (MOB-11). Back it up (runbook).

---

### [x] MOB-41 High — Fingerprint unlock: data stops loading after a while, the prompt misbehaves
- **Reported:** "after some time no data is loaded", fingerprint unlock "not working well", and
  the UI "a little off or unresponsive".
- **Causes found, and fixes:**
  - **Dead pooled connections (the "no data" report).** After the phone slept, the app sat in
    the background or the network changed, OkHttp reused a connection whose TCP path had died
    silently. The read waited out the timeout and failed, and OkHttp does not retry a read
    timeout, so every tab said "Couldn't load your library" until a manual refresh. Now:
    `GameTrackerApp` evicts idle connections when the app returns to the foreground;
    `IdempotentRetryInterceptor` retries a failed GET/HEAD ONCE on a fresh connection (never a
    write, never on an HTTP status, never a cancelled call); explicit timeouts and HTTP/2 pings
    in `ApiClient.buildClient`. `IdempotentRetryInterceptorTest` (MockWebServer) fails without it.
  - **The prompt was started from `onCreate`.** On several phones it was cancelled at once
    (`ERROR_CANCELED`) because the window was not ready. It now starts from the first `onResume`,
    and if the system takes it down (the app left the screen mid-prompt) it is offered again on
    return instead of leaving only a button.
  - **Rotating, folding or resizing during the prompt** recreated `LoginActivity`; the answer
    reached a new screen with no handler: the finger was accepted and nothing happened.
    `LoginActivity` now handles those configuration changes itself (one scrolling column, no
    landscape layout).
  - **Silent "no prompt".** Fingerprint unlock turned on in Profile seals the session held then,
    which after a sign-in with it off is the 12-hour JWT (the 30-day token is minted only at a
    password sign-in, MOB-9). 12 hours later the prompt simply stopped appearing. The login screen
    now says why in each case (expired, no usable fingerprint, signed out), and Profile says how
    long it lasts (`SessionStore.hasSealedExpiredSession`/`sealedExpiry`, `SessionStoreTest`).
  - **Password asked for a session the process still held.** Reopening from the launcher after
    Back closed the main screen showed the password form although the in-memory session was live
    (Recents would have gone straight in). With fingerprint unlock OFF it now goes straight in;
    with it ON the fingerprint is still asked for.
  - **Unresponsive feel.** "Signing in…" and "Checking session…" had no progress indicator and
    the fields stayed editable: a progress indicator now shows and the fields lock while busy.
    Each tab loaded twice on first show (`onViewCreated` and `onResume`), drawing twice and
    flashing its failure snackbar twice; `onResume` alone loads now. A `MainActivity` restored
    after process death with no session no longer restores its tabs just to discard them.
- **Not done (needs a CISO design change):** minting the 30-day token when fingerprint unlock is
  turned on from Profile (with a password confirmation). `test/runtime.test.js` pins that only
  the password sign-in may adopt a token (MOB-9 review condition).

### [x] MOB-42 Medium — Unreleased games offered status changes; backlog reordering was undiscoverable
- **Asked for:** "games that are yet to be released shouldn't have the ability to change status",
  and "change backlog game order ... drag it to be the first or second".
- **Status:** an unreleased game's status is the server's conclusion from its release date
  (MOB-13), kept until release day, when the 08:00 sweep moves it to Wishlist. Game Details still
  offered the four choices beside the locked chip, and the long-press sheet offered them for
  every game, so each tap came back "kept as Unreleased". Now `GameStatus.canChange` (tested)
  decides: Game Details shows only the Unreleased chip with a line saying when it can change, and
  the sheet says "Not released yet" with no choices, keeping the release-reminder button.
- **Reorder:** dragging existed, but only from a small handle, only under the Backlog filter, with
  nothing saying so, and long press opened the status sheet. Now, in the Backlog view:
  - a long press on the card picks it up and drags it; a long press released without moving
    still opens the sheet, so nothing is lost;
  - a hint line says "Hold a game and drag it to change the order";
  - the "#" positions update the moment the card is dropped, not after the server answers.
  - The status sheet of any backlog game not already first, in any filter, has
    **Move to top of backlog**: the whole order is rebuilt from the library
    (`BacklogOrder.moveTo`, tested) and sent in one call (MOB-14). The handle and the
    TalkBack Move up / Move down actions (MOB-30) are unchanged.

### [x] MOB-43 High — A future game's status could be changed; search "crashed"; no crash reports
- **Reported (with a screenshot):** a 2027 game set to Playing, and the app crashing on search.
- **The screenshot was the OLD app.** Its "Status: Playing" snackbar was removed in PR #15, which
  also changed the app id (MOB-20). Android keeps `com.example.gmaetrackermobile` and
  `ink.etech.gametracker` as two apps with the same name and icon, so the owner was testing the
  old one. `OldAppCheck` now says so at start and opens that app's settings page to uninstall it.
  One named package in `<queries>`; no new permission.
- **The lock now follows the DATE, as the server does.** MOB-42 locked only a row labelled
  Unreleased. The server's `statusForDate` stores Unreleased for ANY write on a game whose date is
  absent, unreadable or in the future, and such a row can still carry another status (set before
  its date was known, or by the old app). `GameStatus.canChange(game)` follows the server's
  `isReleased`, its leniency included, probed edge case by edge case (tested). Details shows the
  current status locked with the reason and date; the sheet shows no choices and no "Mark as
  Done", and neither status write path sends one. This is UX, never a control: the SERVER
  enforces it, in `statusForDate` (CISO review).
- **Search:** no deterministic crash found in the current app. One real latent crash fixed:
  `onHiddenChanged` touched the adapter before its posted setup had run.
- **Crash reports:** none existed, so a crash could only be guessed at. `CrashReport` saves the
  type, the code locations and the build to no-backup storage; the next start offers
  "Send report" (the user picks where, or not at all). Exception MESSAGES are never written,
  except for `CrashFormat.MESSAGE_SAFE` programming-error types, cut to 200 characters (tested).
  R8 keeps the app's own class and member NAMES (`-keepnames`), so a report is readable without
  a mapping file; the source is public, so the obfuscation hid nothing.

### [x] MOB-44 Medium — A crash report was lost if its notice timed out
- **Reported:** search still crashes; an unreleased game still offers other statuses.
- **The status report matches build 1.0.80, not 1.0.87.** 1.0.87 shows one locked status for an
  unreleased game and refuses the write on both paths; its CI run published versionCode 87. The
  likeliest cause: the browser saves each download as `gametracker (n).apk`, and reopening the
  first file reinstalls 1.0.80 (Android will not downgrade, so nothing changes). Profile shows
  the running version ("GameTracker 1.0.N").
- **The search crash** was not found by a first reading of the whole path; the Architect review
  found it (MOB-45). 1.0.87's report would have named it, but its start-up
  notice DELETED the report when its 10 s ran out. Now the notice shows once per report and the
  report waits in Profile ("Send crash report", "Discard crash report") until discarded or
  replaced by a newer crash. Sending never deletes it: backing out of the share sheet would lose
  it (UI/UX review). "Remove my data from this phone" removes it too (CISO review).

### [x] MOB-45 Critical — Every search that found games crashed the app
- **Cause:** `LibraryMatch`'s whitespace pattern was `(?U)[\s\uFEFF]+`. `(?U)` (Unicode
  character classes) exists on the desktop JVM, where the unit tests run, but not in Android's
  regex engine (ICU), which rejects the pattern with `U_REGEX_RULE_SYNTAX`. The object's static
  initialiser therefore threw `ExceptionInInitializerError` the first time it was touched: by
  the "In library" badge as the first search result row was drawn. A search with no results
  did not crash. Present since MOB-10 (2026-09-27); CI was green throughout.
- **Fix:** JavaScript's `\s` set spelled out, `[\s\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]+`,
  compiled against ICU 74 (Android 15's) and the JVM; the shared vectors still pass
  (`LibraryMatchTest`). `test/runtime.test.js` now rejects an inline `(?U)` and the
  `UNICODE_CHARACTER_CLASS` / `CANON_EQ` flags anywhere in the app (mutation-checked): no JVM
  test can see this class of bug.

### [x] MOB-46 High — Phones downloaded an old APK for hours after a new one was published
- **Found by downloading the served file:** the origin served 1.0.92 correctly, but the site is
  behind Cloudflare, whose Browser Cache TTL rewrites nginx's `Cache-Control: no-cache` to
  `max-age=14400`. Cloudflare's edge revalidates (`cf-cache-status: REVALIDATED`); the PHONE's
  browser does not, and handed back its first download (1.0.80) for four hours. The owner
  installed it three times and reported bugs fixed since (MOB-42, MOB-43, MOB-45).
- **Fix (web):** My Account's download link is `/download/gametracker.apk?v=<ETag>`
  (`frontend/src/apkLink.js`, tested): every publish is a URL no browser has cached. The HEAD
  that reads the ETag carries a one-off `?check=` so it cannot be a cached answer either.
  nginx's exact-match location ignores the query (checked live).
- **Operator, recommended:** Cloudflare → Caching → Configuration → Browser Cache TTL →
  "Respect Existing Headers", so the bare URL (README, a shared link) is fresh too.

### [x] MOB-47 Critical — Every website deploy since PR #24 was skipped (Semgrep)
- **Cause:** PR #24 (MOB-41) added a `configChanges` paragraph to the comment above
  `LoginActivity` in `AndroidManifest.xml`, BELOW its `nosemgrep:` line. Semgrep honours the
  suppression only on the line directly above a finding, so the long-accepted
  `exported_activity` finding came back as blocking: SAST failed on every push to `main`
  (#24-#28) and the smoke test and deploy were skipped. Production kept running #22's images.
  The Android pipeline, which Semgrep does not gate, stayed green, so nothing looked wrong.
- **Fix:** the paragraph moved to its own comment above; `nosemgrep` is the last line before
  `<activity>` again. Checked with Semgrep 1.178.0 (CI's pin) and a local rule with the same
  id: the old layout gives the one blocking finding, the new one none.
- **Guard:** `test/runtime.test.js` fails when the line above any exported `<activity>` is not
  its `nosemgrep` (mutation-checked against the broken layout), so a PR sees it, not `main`.

### [x] MOB-48 Medium — A password sign-in can hang on "Signing in…" if the user leaves mid-way
- **Found by:** the repository review of 2026-12 (root `ROADMAP.md` REV-14). Not built or run.
- **Where:** `LoginActivity.kt` (the prompt after login, revoke and mint) → `FingerprintUnlock.kt`.
- **Cause:** androidx.biometric 1.1.0's `authenticate` does nothing once the activity's state
  is saved (it logs "Called after onSaveInstanceState()" and never calls back). Press Home
  during the slow token mint: on return the screen is locked on "Signing in…", and the 30-day
  token sits in memory unsealed.
- **Fix:** start the prompt from a resumed state (`lifecycle.withResumed { }` or the existing
  first-resume path); the same for `sealThen`.
- **Fixed (2026-12-13):** `afterPasswordSignIn` waits for `lifecycle.withResumed { }` after the
  mint and before anything else, so every prompt after it (the seal of the minted token and
  `sealThen`) starts in front. Nothing is adopted while it waits: the session is still the JWT
  and the minted id is already recorded, so a screen that never comes back leaves the next
  sign-in to revoke it. Kotlin-parsed here; not built locally (no Android SDK in that session), CI builds it.

### [x] MOB-49 Medium — Removing a game while the app is in the background reports a false failure
- **Where:** `GameDetailsFragment.kt`, `popBackStack()` after a successful DELETE.
- **Cause:** it runs after the activity saved its state, throws `IllegalStateException`, and
  the outer `catch` shows "Couldn't remove the game" for a game the server already removed.
- **Fix:** pop once started again (`withStarted { }`), or skip the pop when `isStateSaved`.
- **Fixed (2026-12-13):** the pop moved out of the `try` and waits for
  `viewLifecycle.withStarted { }`. If the screen is recreated first, MOB-51 brings it back
  without the library actions. Kotlin-parsed here; not built locally (no Android SDK in that session), CI builds it.

### [x] MOB-50 Medium — Rotating during Profile's "Turn on fingerprint unlock" prompt loses the result
- **Where:** `ProfileFragment.kt`. MainActivity is recreated on rotation (LoginActivity is not,
  MOB-41); the surviving prompt reports to a fresh `CryptoPrompt` with empty callbacks.
- **Fix:** re-issue or cancel the pending request on recreation, as MOB-41 did for login.
- **Fixed (2026-12-13), by cancelling:** Profile saves whether its "Turn on" prompt is up; a
  recreated Profile cancels the surviving prompt (`CryptoPrompt.cancel()`), says "Fingerprint
  unlock wasn't turned on. Try again." and shows the switch as it is. Re-issuing was rejected:
  the cancel's `ERROR_CANCELED` could reach the new request and turn it off again. Kotlin-parsed here; not built locally (no Android SDK in that session), CI builds it.

### [x] MOB-51 Low — Game Details shows stale state after rotation or a theme change
- **Where:** `GameDetailsFragment.kt`: `currentGame` and `inLibrary` come only from
  `arguments`, so an add, status change or refresh made on screen is lost on recreation.
- **Fix:** write them back into `arguments` when they change.
- **Fixed (2026-12-13):** `rememberState()` writes `currentGame` and `inLibrary` back after an
  add, a status change, a refresh and a removal. Kotlin-parsed here; not built locally (no Android SDK in that session), CI builds it.

### [x] MOB-52 Low — Signing out can say "Your session expired"
- **Where:** `SignOut.kt` → `SessionExpiryInterceptor`. The self-revoke answering 401 (the token
  was revoked on the web) ends the session first, so login shows the expired notice.
- **Fix:** let the self-revoke skip the interceptor's session ending (a request tag).
- **Fixed (2026-12-13), without a tag** (a tag would change `GameTrackerApi.kt` and so the
  contract the backend gates): `SessionStore.whileSigningOut(bearer)` marks that one bearer
  while the self-revoke runs, and `clearIfCurrent` ignores its 401s then; `SignOut.leave()`
  ends the session as before. Two JVM tests in `SessionExpiryInterceptorTest`: the
  self-revoke's 401 ends nothing, the mark is lifted afterwards, and another token's 401 still
  ends its session. Kotlin-parsed here; not built locally (no Android SDK in that session), CI builds it.
- **Review follow-ups (2026-12-13):**
  - CISO: a sign-out abandoned mid-revoke (screen destroyed, or already finishing) left the
    session alive on the phone. `SignOut.finish` now ends it in a `finally` whenever the
    session is still the one being signed out.
  - UI/UX (MOB-49/51): a removal finished in the background is confirmed and closed once the
    screen is started; a screen recreated before that closes itself (`ARG_REMOVED`); Remove
    shows "Removing…" and is disabled while it runs; the removed game keeps no status.
  - UI/UX (MOB-50): the copy is the existing stem, "Fingerprint unlock not turned on. Try
    again." `mobile/CLAUDE.md` UI Patterns records both rules.
  - Not changed (CISO, MOB-48): adopting the token inside `withResumed`. Nothing suspends
    between `withResumed` returning and the prompt, so there is no window to close.

### [ ] MOB-53 Medium — The fingerprint lifecycle fixes have never run on a phone with biometric 1.4
- **Where:** `LoginActivity.kt`, `ProfileFragment.kt`, `FingerprintUnlock.kt`.
- **Why it is open:** MOB-48 (prompt only once resumed) and MOB-50 (cancel a prompt orphaned by
  rotation) were written against androidx.biometric 1.1.0. PR #30 moved it to 1.4.0, which
  changes how a prompt behaves across lifecycle events. CI builds them and runs the JVM tests;
  no test here can drive a real BiometricPrompt. This item is ticked by a person with a phone.
- **Check, on an API 24 device or emulator AND one on the current Android release, with the
  release APK and a fingerprint enrolled:**
  1. Password sign-in with fingerprint unlock on: press Home while it says "Signing in…" (the
     30-day token mint), come back. The fingerprint prompt appears; touch it. You land signed in.
  2. Same, but cancel the prompt on return. Fingerprint unlock turns off, a toast says where to
     turn it back on, and you are still signed in (on the 12-hour session). On the web, My
     Account -> API Tokens shows no "Android app" token for this sign-in (it was revoked).
     Turn fingerprint unlock back on in Profile before the next steps.
  3. Close the app from Recents, reopen: one fingerprint prompt, then the library.
  4. Profile -> turn on fingerprint unlock, and rotate while the prompt is up. It says
     "Fingerprint unlock not turned on. Try again." and the switch is off. Turn it on again
     without rotating: it turns on.
  5. Login screen with fingerprint unlock on: rotate while the prompt is up. The prompt stays
     (or comes back) and touching it signs in (MOB-41).
  6. Enrol a new fingerprint in Android settings, reopen the app: it asks for the password and
     says why; fingerprint unlock is off.
- **Record:** device, Android version, APK versionCode, and pass/fail per step, here.

## Operational notes

- **Android CI runs on the production host.** `.github/workflows/android.yml` (PR #6) runs on
  the self-hosted runner, which is the machine running production (root `CLAUDE.md`,
  "CI/CD Security Pipeline"). A Gradle build executes third-party code: plugins at
  configuration time, `kapt` processors at compile time, and lint jars. So the job never runs
  Gradle on the host. It uses:
  - a throwaway container from a digest-pinned JDK image, with all capabilities dropped,
    `no-new-privileges`, resource limits and a noexec `/tmp`;
  - only `mobile/` mounted: no Docker socket, no `.git`, no secrets;
  - separate cache volumes for pull requests and `main`;
  - pinned SHA-256 hashes for the command-line tools, the Gradle distribution and the wrapper
    jar, plus strict dependency verification.

  It is a separate workflow and never a dependency of `deploy`. With one runner, a mobile
  build can delay a deploy but never skip one. The public-repo same-repo-PR gate from the
  root pipeline applies here too.
  - Nothing executable is trusted from a cache volume: the SDK is reinstalled every run, the
    Gradle distribution is re-downloaded and re-checked, and the Gradle home is pruned to
    the dependency cache BEFORE the build as well as after (CISO review, PR #6).
  - **The self-hosted runner runs as root.** Every CI step on the production host therefore runs
    as root. Gradle does not: it runs as a fixed `BUILD_UID` (10001), and a CHOWN-only container
    hands it the volumes and `mobile/` before the build and gives `mobile/` back afterwards.
    The first builds ran as uid 0 (inside the capability-dropped container) because `--user`
    took the runner's own uid; the in-container guard caught it. Running the runner service as
    a dedicated non-root user is MOB-38.
  - The PR/main volume split prevents accidents, not attacks: a PR runs its own copy of the
    workflow. The same-repo gate is the boundary.
  - **Residual risk:** the SDK components `sdkmanager` installs are verified only against
    Google's repository metadata.
  - **Residual risk (MOB-37, done):** only phase 1 has a network, and only the Gradle plugins
    run there; tests, lint, kapt and assemble run under `--network none`.
  - **Upgrades:** any dependency upgrade (MOB-21) must regenerate the verification metadata
    in the same PR.
- **Visible behaviour change from MOB-3/MOB-5:** after PR #6, a session ends 12 hours after
  sign-in. The user is sent to the login screen with an explanation and **must type their
  password**. Fingerprint no longer revives an expired or logged-out session. Tell users
  before the release that carries it. MOB-9 is the follow-up that restores convenience
  without a long-lived JWT.
- **The backend image does not contain `mobile/`.** `.dockerignore` excludes it (commit
  `96d08d9`). None of the Android tree, its Gradle wrapper jar or its docs reaches the backend
  build context. Keep it that way. A future shared artifact such as `api-contract.json`
  (MOB-25) is read by the backend's *tests*, not by the image.
- **v1 remains frozen for this client.** The app is one of the v1 clients `test/api-contract.test.js`
  protects (it binds to the `steamAppId` alias, among others). Server-side fixes prompted by
  this roadmap must not change a v1 response shape.

---

## Fix log

| ID | PR | Date | Note |
|---|---|---|---|
| MOB-1 | #6 | 2026-09-27 | No logging interceptor in release; debug logs BASIC with `Authorization` redacted. `ApiClientLoggingTest` (MockWebServer) + static pins in `test/runtime.test.js` |
| MOB-2 | #6 | 2026-09-27 | `MainActivity` `exported="false"`, and it re-checks for a live session in `onCreate`/`onResume`. Only the launcher is exported (pinned) |
| MOB-3 | #6 | 2026-09-27 | Logout always removes the token and keeps the username and fingerprint setting (`SessionStore.endSession`, `SessionStoreTest`) |
| MOB-4 | #6 | 2026-09-27 | `auth.xml` excluded from legacy backup, cloud backup and device transfer (pinned) |
| MOB-5 | #6 | 2026-09-27 | `SessionExpiryInterceptor` ends the session only for a 401 on the CURRENT token. The fingerprint unlocks only a live token, then checks `GET /api/user/me`; offline is not a sign-out. Neutral expiry notice |
| MOB-10 | #8 | 2026-09-27 | `LibraryMatch.kt`, the third copy of the shared rule, run over the same vectors (JSON copy pinned equal to `test/library-match-vectors.js`). Owned search results show "In library · Status" instead of Add; every add re-checks a FRESH library and refuses to post when that check fails |
| MOB-11 | #8 | 2026-09-27 | Invented hours, progress, genre and default ratings removed. Home shows the wishlist count, Insights games tracked and release years, details the year only. Rating and notes are labelled "this device". Pinned: nothing may be derived from a hash of the id |
| MOB-12 | #8 | 2026-09-27 | `PendingRemovals`: the undo window and the DELETE run in a process-lifetime scope, never from `Snackbar.onDismissed`; Undo only cancels; a reload keeps pending removals hidden. `PendingRemovalsTest` (JVM, no Robolectric: no new dependency) |
| MOB-41 | — | 2026-11-29 | Stale pooled connections evicted on foreground and a failed GET retried once (`IdempotentRetryInterceptor`, tested); fingerprint prompt started from `onResume`, re-offered after a system cancel, kept across rotation; the login screen says why no prompt came; progress while signing in; one load per tab show |
| MOB-42 | — | 2026-11-29 | Unreleased games offer no status change (Details and the sheet say why; `GameStatus.canChange`). Backlog: long-press drag on the card, a hint, positions update on drop, "Move to top of backlog" from any filter (`BacklogOrder.moveTo`) |
| MOB-43 | — | 2026-11-29 | Status locked by the release DATE like the server (`GameStatus.canChange(game)`); the old pre-MOB-20 app detected and offered for removal; crash reports kept on the phone and shared only by the user (`CrashReport`/`CrashFormat`, messages excluded); a Search lateinit crash fixed |
| MOB-44 | — | 2026-11-29 | Crash report kept until discarded: notice once per report, then Profile -> Send / Discard; never deleted by sharing |
| MOB-45 | — | 2026-11-29 | Search crash: `(?U)` regex rejected by Android's ICU; spelled-out whitespace class (ICU-checked) and a source pin against Java-only regex flags |
| MOB-46 | — | 2026-11-29 | Download link keyed by the APK's ETag (`?v=`), so Cloudflare's 4-hour browser cache can never hand a phone an old build |
| MOB-47 | — | 2026-11-29 | `nosemgrep` back directly above the exported launcher (Semgrep-checked); pinned in runtime.test.js. Unblocks the website deploy |
| MOB-48 | — | 2026-12-13 | The post-sign-in fingerprint prompt waits for the screen to be resumed (`withResumed`), so leaving mid-mint no longer strands "Signing in…" |
| MOB-49 | — | 2026-12-13 | Details' pop after a removal waits for `withStarted`, outside the `try`: no false "Couldn't remove" for a game the server removed |
| MOB-50 | — | 2026-12-13 | A Profile recreated mid "Turn on" cancels the orphaned prompt and says so (`CryptoPrompt.cancel`) |
| MOB-51 | — | 2026-12-13 | Details writes its game and library state back into `arguments` (`rememberState`), so rotation keeps on-screen changes |
| MOB-52 | — | 2026-12-13 | The sign-out's self-revoke 401 is not an expiry (`SessionStore.whileSigningOut`, JVM-tested) |
| MOB-54 | — | 2026-12-18 | Sixth status, `paused` (started, put on hold; the server freezes its play-time statistics): `GameStatus.PAUSED`, pickable after Playing in Details and the sheet, a Library filter chip, sort order, Insights bar, `gt_status_paused` = the web's `--color-status-paused` (`GameStatusTest`) |
