package ink.etech.gametracker

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** MOB-43: the crash report names the failing code and never carries the user's data. */
class CrashFormatTest {
    private fun report(e: Throwable) = CrashFormat.format(e, "1.0", 84, "Android 15 (API 35)", 1_800_000_000_000L)

    @Test fun aMessageThatCouldHoldDataIsNeverWritten() {
        // An IOException's message can be a URL with the search text, or a server body.
        val secret = "https://gametracker.etech.ink/api/games/search?q=my-private-query"
        val text = report(RuntimeException("wrapped", java.io.IOException(secret)))
        assertFalse(text.contains("my-private-query"))
        assertFalse("not even the wrapper's message", text.contains("wrapped"))
        assertTrue("the types are named", text.contains("java.lang.RuntimeException") && text.contains("Caused by: java.io.IOException"))
    }

    @Test fun aProgrammingErrorKeepsItsShortMessage() {
        val text = report(UninitializedPropertyAccessException("lateinit property gameAdapter has not been initialized"))
        assertTrue(text.contains("kotlin.UninitializedPropertyAccessException: lateinit property gameAdapter"))
        val long = report(IllegalStateException("x".repeat(1000)))
        assertFalse("cut to MESSAGE_MAX", long.contains("x".repeat(CrashFormat.MESSAGE_MAX + 1)))
    }

    @Test fun anAllowedMessageIsStillStrippedOfAnythingCredentialOrRequestShaped() {
        // CISO review: IllegalArgumentException is anyone's require(); Retrofit quotes URLs.
        val jwt = listOf("eyJhbGciOiJIUzI1NiJ9", "eyJpZCI6NX0", "c2lnbmF0dXJl").joinToString(".")
        val pat = "gt_pat_" + "abcDEF123"
        val text = report(IllegalArgumentException(
            "Malformed URL https://gametracker.etech.ink/api/user/jane/games?q=secret Bearer $jwt token $pat raw $jwt"))
        for (leak in listOf("gametracker.etech.ink", "q=secret", jwt, pat)) assertFalse("$leak survived", text.contains(leak))
        assertTrue(text.contains("[url]") && text.contains("Bearer [redacted]") && text.contains("[token]") && text.contains("[jwt]"))
    }

    @Test fun itNamesTheCodeAndTheBuild() {
        val e = IllegalStateException("boom")
        val text = report(e)
        assertTrue(text.startsWith("GameTracker 1.0 (84)\nAndroid 15 (API 35)\nAt 2027-01-15 08:00:00 UTC\n"))
        assertTrue("frames are written", text.contains("  at ink.etech.gametracker.CrashFormatTest.itNamesTheCodeAndTheBuild("))
    }

    @Test fun aCauseLoopEnds() {
        val a = IllegalStateException("a")
        val b = IllegalArgumentException("b", a)
        a.initCause(b)
        assertTrue(report(a).isNotEmpty())
    }
}
