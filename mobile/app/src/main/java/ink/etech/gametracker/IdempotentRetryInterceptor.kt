package ink.etech.gametracker

import okhttp3.Interceptor
import okhttp3.Response
import java.io.IOException

/**
 * Retries a READ once when it fails on the network (MOB-41).
 *
 * The defect: after the phone slept, or the app sat in the background, or the network changed
 * (Wi-Fi to mobile), OkHttp handed the next request a pooled connection whose TCP path was
 * already dead. The request was written into a socket nobody would answer, waited out the read
 * timeout, and failed. OkHttp does not retry a read timeout by itself, so every tab showed
 * "Couldn't load your library" until the user pulled to refresh. That was the "after a while
 * nothing loads" report.
 *
 *  - Only GET and HEAD: they are idempotent, so sending one twice cannot change anything on the
 *    server. A POST/PUT/DELETE is never repeated here (an add or a removal must not run twice).
 *  - Exactly one retry, and [beforeRetry] runs first: it drops the idle pooled connections, so
 *    the retry opens a fresh one instead of picking the same dead one again.
 *  - A call the caller CANCELLED (a screen closed) is not retried: that IOException is the
 *    cancellation, not the network.
 *  - Never retries on an HTTP status: a 401 or 500 is an answer, not a lost connection, and
 *    the 401 must reach [SessionExpiryInterceptor] exactly once.
 */
class IdempotentRetryInterceptor(private val beforeRetry: () -> Unit = {}) : Interceptor {
    override fun intercept(chain: Interceptor.Chain): Response {
        val request = chain.request()
        if (request.method != "GET" && request.method != "HEAD") return chain.proceed(request)
        return try {
            chain.proceed(request)
        } catch (first: IOException) {
            if (chain.call().isCanceled()) throw first
            beforeRetry()
            try {
                chain.proceed(request)
            } catch (second: IOException) {
                second.addSuppressed(first)
                throw second
            }
        }
    }
}
