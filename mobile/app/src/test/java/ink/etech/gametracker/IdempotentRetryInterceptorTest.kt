package ink.etech.gametracker

import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import okhttp3.mockwebserver.SocketPolicy
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import java.io.IOException
import java.util.concurrent.TimeUnit

/**
 * MOB-41: after the app sat idle, the first read went out on a dead pooled connection, waited
 * out the read timeout and failed, and OkHttp does not retry a read timeout by itself. Every
 * tab then said "Couldn't load your library". A server that never answers is that connection.
 */
class IdempotentRetryInterceptorTest {
    private lateinit var server: MockWebServer
    private var evictions = 0

    @Before fun setUp() {
        server = MockWebServer().also { it.start() }
    }

    @After fun tearDown() = server.shutdown()

    private fun client() = OkHttpClient.Builder()
        .readTimeout(300, TimeUnit.MILLISECONDS)
        .addInterceptor(IdempotentRetryInterceptor { evictions++ })
        .build()

    private fun get() = Request.Builder().url(server.url("/api/user/jane/games")).build()

    @Test fun aReadThatHitADeadConnectionIsRetriedOnceAndSucceeds() {
        server.enqueue(MockResponse().setSocketPolicy(SocketPolicy.NO_RESPONSE))
        server.enqueue(MockResponse().setBody("[]"))
        client().newCall(get()).execute().use { assertEquals(200, it.code) }
        assertEquals(2, server.requestCount)
        assertEquals("the stale connections were not dropped before the retry", 1, evictions)
    }

    @Test fun itRetriesAtMostOnce() {
        repeat(3) { server.enqueue(MockResponse().setSocketPolicy(SocketPolicy.NO_RESPONSE)) }
        try {
            client().newCall(get()).execute().close()
            fail("a read that failed twice reported success")
        } catch (e: IOException) {
            assertTrue("the first failure was lost", e.suppressed.isNotEmpty())
        }
        assertEquals(2, server.requestCount)
    }

    @Test fun aWriteIsNeverSentTwice() {
        // An add or a removal must not run twice because its answer was lost.
        server.enqueue(MockResponse().setSocketPolicy(SocketPolicy.NO_RESPONSE))
        server.enqueue(MockResponse().setBody("{}"))
        val post = Request.Builder().url(server.url("/api/user/jane/games"))
            .post("{}".toRequestBody("application/json".toMediaType())).build()
        try {
            client().newCall(post).execute().close()
            fail("the write's lost answer was papered over")
        } catch (e: IOException) {
            // expected
        }
        assertEquals(1, server.requestCount)
        assertEquals(0, evictions)
    }

    @Test fun anHttpErrorIsAnAnswerNotALostConnection() {
        // A 401 must reach SessionExpiryInterceptor exactly once; a 500 is the server's answer.
        for (code in listOf(401, 500)) {
            server.enqueue(MockResponse().setResponseCode(code))
            client().newCall(get()).execute().use { assertEquals(code, it.code) }
        }
        assertEquals(2, server.requestCount)
        assertEquals(0, evictions)
    }

    @Test fun theAppClientHasExplicitTimeoutsAndPings() {
        val c = ApiClient.buildClient(debug = false)
        assertEquals(ApiClient.CONNECT_TIMEOUT_S * 1000, c.connectTimeoutMillis.toLong())
        assertEquals(ApiClient.READ_TIMEOUT_S * 1000, c.readTimeoutMillis.toLong())
        assertEquals(ApiClient.WRITE_TIMEOUT_S * 1000, c.writeTimeoutMillis.toLong())
        assertTrue("no HTTP/2 pings: a dead connection is only found by a request timing out", c.pingIntervalMillis > 0)
    }
}
