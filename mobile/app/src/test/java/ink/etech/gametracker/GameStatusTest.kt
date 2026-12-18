package ink.etech.gametracker

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Test

class GameStatusTest {
    private val future = Game(id = "1", game_id = "igdb_1", game_name = "Hollow", release_date = "2099-01-01")
    private val undated = Game(id = "2", game_id = "igdb_2", game_name = "Mystery")

    @Test fun requestsCarryTheCanonicalStatusAndNullForAnUnknownDate() {
        // MOB-13: "Done" was sent, and "" for an unknown date.
        val r = GameStatus.request(undated, "Done")
        assertEquals("done", r.status)
        assertNull("an unknown date is null, never \"\"", r.releaseDate)
        assertEquals("2099-01-01", GameStatus.request(future, GameStatus.PLAYING).releaseDate)
        assertEquals("igdb_1", GameStatus.request(future, GameStatus.PLAYING).gameId)
    }

    @Test(expected = IllegalArgumentException::class)
    fun aNonStatusIsRefused() { GameStatus.request(future, "finished") }

    @Test fun anUnreleasedGamesStatusCannotBeChanged() {
        // MOB-42: the server keeps it Unreleased until the date passes; offering choices misled.
        assertFalse(GameStatus.canChange("unreleased"))
        assertFalse(GameStatus.canChange(" Unreleased "))
        for (s in listOf("wishlist", "backlog", "playing", "paused", "done", null)) {
            org.junit.Assert.assertTrue("$s should be changeable", GameStatus.canChange(s))
        }
    }

    @Test fun aFutureOrUnknownDateLocksTheStatusWhateverItsLabel() {
        // MOB-43: a 2027 game stored as "playing" still offered the four choices.
        val today = "2026-11-29"
        fun g(status: String?, date: String?) = Game(id = "igdb_1", game_id = "igdb_1", status = status, release_date = date)
        org.junit.Assert.assertTrue(GameStatus.canChange(g("playing", "2020-03-01"), today))
        org.junit.Assert.assertTrue("released today counts, as on the server", GameStatus.canChange(g("wishlist", "2026-11-29"), today))
        assertFalse(GameStatus.canChange(g("playing", "2027-06-15"), today))
        assertFalse("no date: the server stores Unreleased", GameStatus.canChange(g("wishlist", null), today))
        assertFalse("year only is not a date the server can read", GameStatus.canChange(g("playing", "2027"), today))
        org.junit.Assert.assertTrue("the server reads 2026-02-30 as a date; so must this",
            GameStatus.canChange(g("backlog", "2026-02-30"), today))
        // ...and these not (probed against services/library.js isReleased).
        for (bad in listOf("2026-13-01", "2026-02-32", "2026-00-10")) assertFalse(bad, GameStatus.canChange(g("done", bad), today))
        org.junit.Assert.assertTrue("V8 accepts a trailing word", GameStatus.canChange(g("done", "2026-11-29 junk"), today))
        assertFalse("the label still locks", GameStatus.canChange(g("unreleased", "2020-03-01"), today))
        org.junit.Assert.assertTrue("a timestamp tail is read as its date, like the server",
            GameStatus.canChange(g("done", "2021-05-04T00:00:00Z"), today))
    }

    @Test fun theLockSaysWhyAndPromisesOnlyWhatHappens() {
        val today = "2026-11-29"
        fun g(status: String?, date: String?) = Game(id = "a", status = status, release_date = date)
        assertEquals("You can change the status once this game comes out on 2027-06-15. It moves to your wishlist on release day.",
            GameStatus.lockedReason(g("unreleased", "2027-06-15"), today))
        // The sweep promotes only Unreleased rows: a future game stored as Playing stays Playing.
        assertEquals("You can change the status once this game comes out on 2027-06-15.",
            GameStatus.lockedReason(g("playing", "2027-06-15"), today))
        assertEquals("You can change the status once this game has a release date and is out.",
            GameStatus.lockedReason(g("wishlist", null), today))
        assertEquals("This game is out. It moves to your wishlist at the next daily check, and then you can change its status.",
            GameStatus.lockedReason(g("unreleased", "2026-01-01"), today))
        assertEquals("the UI's date format is used", "You can change the status once this game comes out on Jun 15.",
            GameStatus.lockedReason(g("playing", "2027-06-15"), today) { "Jun 15" })
        assertEquals("Not released yet", GameStatus.lockedTitle(g("playing", "2027-06-15"), today))
        assertEquals("Status locked", GameStatus.lockedTitle(g("unreleased", "2026-01-01"), today))
        assertEquals("Status locked", GameStatus.lockedTitle(g("wishlist", null), today))
    }

    @Test fun unreleasedIsNeverOffered() {
        assertFalse(GameStatus.UNRELEASED in GameStatus.PICKABLE)
        assertEquals(listOf("wishlist", "backlog", "playing", "paused", "done"), GameStatus.PICKABLE)
    }

    @Test fun pausedIsAStatusAUserMayPick() {
        // MOB-54: a started game put on hold; the server freezes its play-time statistics.
        assertEquals("paused", GameStatus.canonical("Paused"))
        assertEquals("paused", GameStatus.canonical(" PAUSED "))
        assertEquals("Paused", GameStatus.label("paused"))
        org.junit.Assert.assertTrue(GameStatus.PAUSED in GameStatus.PICKABLE)
        org.junit.Assert.assertTrue(GameStatus.PAUSED in GameStatus.ALL)
        assertEquals("paused", GameStatus.request(undated, "Paused").status)
    }

    @Test fun theStoredStatusIsTheServersAnswer() {
        assertEquals("unreleased", GameStatus.stored("playing", GameUpsertResult(true, "unreleased", true)))
        assertEquals("playing", GameStatus.stored("playing", null))
        assertEquals("playing", GameStatus.stored("playing", GameUpsertResult(true, "bogus", false)))
    }

    @Test fun aCoercedWriteSaysWhy() {
        assertEquals("Hollow isn't out until 2099-01-01, so it stays Unreleased.",
            GameStatus.outcome(future, "playing", GameUpsertResult(true, "unreleased", true)))
        assertEquals("Mystery has no release date yet, so it stays Unreleased.",
            GameStatus.outcome(undated, "done", GameUpsertResult(true, "unreleased", true)))
        assertEquals("Hollow → Done", GameStatus.outcome(future, "done", GameUpsertResult(true, "done", false)))
        assertEquals("Hollow was saved as Wishlist.", GameStatus.outcome(future, "unreleased", GameUpsertResult(true, "wishlist", true)))
    }
}
