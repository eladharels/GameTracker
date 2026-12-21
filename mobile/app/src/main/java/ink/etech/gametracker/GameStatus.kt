package ink.etech.gametracker

/**
 * The six library statuses, as the server stores them (MOB-13). The ONE place the app spells
 * them: requests carry these lowercase values, never a label ("Done" worked only because the
 * server lowercases for this app's sake).
 *
 * `unreleased` is not a choice. The server decides it from the stored release date
 * (`statusForDate`, the backend's D7): asking for `playing` on a game that is not out yet stores
 * `unreleased`, and asking for `unreleased` on a released game stores `wishlist`. So the pickers
 * offer [PICKABLE] only, and every write shows what the server SAYS it stored ([outcome]).
 */
object GameStatus {
    const val WISHLIST = "wishlist"
    const val PLAYING = "playing"
    /** Started, then put on hold to play something else; its play-time statistics freeze. */
    const val PAUSED = "paused"
    const val DONE = "done"
    const val BACKLOG = "backlog"
    const val UNRELEASED = "unreleased"

    val ALL = listOf(WISHLIST, PLAYING, PAUSED, DONE, BACKLOG, UNRELEASED)

    /** What a user may pick, in picker order. */
    val PICKABLE = listOf(WISHLIST, BACKLOG, PLAYING, PAUSED, DONE)

    fun canonical(status: String?): String? = status?.trim()?.lowercase()?.takeIf { it in ALL }

    /**
     * MOB-42: whether a user may change this game's status at all. Not while it is Unreleased:
     * the server derives that from the release date and keeps it until the date passes (the
     * 08:00 sweep then moves it to Wishlist), so every choice offered here was refused
     * and came back as "kept as Unreleased".
     */
    fun canChange(status: String?): Boolean = canonical(status) != UNRELEASED

    /**
     * MOB-43: whether [game]'s status may be changed, by its DATE as well as its label. The
     * server decides with `statusForDate`: a write for a game whose release date is absent,
     * unreadable or in the future is stored as Unreleased whatever was asked. A row can still
     * carry another status (set before its date was known, or by an old app), and offering
     * the choices there only produced a status the server then overrode. [today] is
     * "yyyy-MM-dd" in local time, like the server's own date-only comparison.
     */
    fun canChange(game: Game, today: String = todayIso()): Boolean =
        canChange(game.status) && isReleased(game.release, today)

    /**
     * The server's `isReleased` (services/library.js): a value STARTING with yyyy-MM-dd, on or
     * before today. Deliberately no stricter: the server reads "2026-02-30" as a date too, and
     * a phone that locked what the server allows would be a new disagreement.
     */
    fun isReleased(release: String, today: String): Boolean {
        val day = release.trim().take(10)
        return DAY.matches(day) && day <= today   // ISO dates compare as text
    }

    /**
     * What the server's `validReleaseDate` + `Date.parse` accept as a day: month 01-12, day
     * 01-31. Probed against services/library.js: "2026-02-31" and "2026-11-29 junk" pass
     * there (V8 is lenient), "2026-13-01", "2026-02-32" and "2026-00-10" do not.
     */
    private val DAY = Regex("^\\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\\d|3[01])$")

    fun todayIso(): String = java.text.SimpleDateFormat("yyyy-MM-dd", java.util.Locale.US).format(java.util.Date())

    /**
     * Why a locked game's status cannot change, for Details and the sheet (MOB-43). Only TRUE
     * promises: the 08:00 sweep moves a game to Wishlist only when it is labelled Unreleased
     * (services/jobs.js), so a future game stored as Playing is not promised that.
     * [formatDate] turns the yyyy-MM-dd day into the phone's own format (the UI passes one).
     */
    fun lockedReason(game: Game, today: String = todayIso(), formatDate: (String) -> String = { it }): String {
        val day = game.release.trim().take(10)
        val dated = DAY.matches(day)
        val unreleased = canonical(game.status) == UNRELEASED
        return when {
            !dated -> "You can change the status once this game has a release date and is out."
            day > today && unreleased ->
                "You can change the status once this game comes out on ${formatDate(day)}. It moves to your wishlist on release day."
            day > today -> "You can change the status once this game comes out on ${formatDate(day)}."
            else -> "This game is out. It moves to your wishlist at the next daily check, and then you can change its status."
        }
    }

    /** The sheet's title for a locked game: "Not released yet" only when that is true. */
    fun lockedTitle(game: Game, today: String = todayIso()): String {
        val day = game.release.trim().take(10)
        return if (DAY.matches(day) && day > today) "Not released yet" else "Status locked"
    }

    /** "Jun 15, 2027" in the phone's locale, or the day as given when it does not parse. */
    fun displayDate(day: String): String = try {
        val parsed = java.text.SimpleDateFormat("yyyy-MM-dd", java.util.Locale.US).apply { isLenient = false }.parse(day)
        if (parsed == null) day else java.text.DateFormat.getDateInstance(java.text.DateFormat.MEDIUM).format(parsed)
    } catch (e: java.text.ParseException) {
        day
    }

    fun label(status: String?): String = canonical(status)?.replaceFirstChar { it.uppercase() } ?: "Unknown"

    /** The add/update body for [game] at [status]. An unknown date is `null`, never `""`. */
    fun request(game: Game, status: String): GameUpdateRequest = GameUpdateRequest(
        gameId = game.game_id ?: game.id ?: "",
        gameName = game.displayName,
        coverUrl = game.cover,
        releaseDate = game.release.ifBlank { null },
        status = requireNotNull(canonical(status)) { "not a status: $status" },
        steamAppId = game.steam_app_id ?: game.steamAppId,
    )

    /** The status the server stored, from its answer; [requested] when it did not say. */
    fun stored(requested: String, answer: GameUpsertResult?): String =
        canonical(answer?.status) ?: canonical(requested) ?: requested

    /**
     * What to tell the user after a write of [requested] for [game]. When the server stored
     * something else (`coerced`), say why, in its terms: the date, not "an error".
     */
    fun outcome(game: Game, requested: String, answer: GameUpsertResult?): String {
        val name = game.displayName
        val saved = stored(requested, answer)
        if (answer?.coerced != true || saved == canonical(requested)) return "$name → ${label(saved)}"
        return when (saved) {
            UNRELEASED ->
                if (game.release.isBlank()) "$name has no release date yet, so it stays Unreleased."
                else "$name isn't out until ${game.release}, so it stays Unreleased."
            else -> "$name was saved as ${label(saved)}."
        }
    }
}
