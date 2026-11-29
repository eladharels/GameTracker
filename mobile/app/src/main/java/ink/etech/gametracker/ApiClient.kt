package ink.etech.gametracker

import android.content.Context
import okhttp3.Interceptor
import okhttp3.OkHttpClient
import okhttp3.logging.HttpLoggingInterceptor
import retrofit2.Retrofit
import retrofit2.converter.gson.GsonConverterFactory
import java.util.concurrent.TimeUnit

object ApiClient {
    // Per build type, from build.gradle.kts (MOB-23): release is always production.
    private val BASE_URL = BuildConfig.API_BASE

    @Volatile private var appContext: Context? = null

    /** Called once by [GameTrackerApp]; the session interceptor needs the preferences. */
    fun init(context: Context) {
        appContext = context.applicationContext
    }

    /**
     * The HTTP client, built in one testable place (MOB-1).
     *
     * It used to log at Level.BODY in EVERY build, release included: every request's
     * `Authorization: Bearer …` header and the login body -- the password in clear -- went to
     * logcat. Now a release build has no logging interceptor at all, and a debug build logs
     * only the request line and status (BASIC: no headers, no bodies). `redactHeader` is kept
     * for anyone who raises the level while debugging; BODY must never come back, because
     * the login body IS the password.
     */
    internal fun buildClient(
        debug: Boolean,
        interceptors: List<Interceptor> = emptyList(),
        logger: HttpLoggingInterceptor.Logger = HttpLoggingInterceptor.Logger.DEFAULT,
    ): OkHttpClient {
        // MOB-41: explicit timeouts (search fans out to three catalogs server-side, so reads get
        // a little longer than OkHttp's 10 s), and HTTP/2 pings so a connection whose path died
        // while the app was idle is noticed and dropped instead of being handed to the next call.
        val builder = OkHttpClient.Builder()
            .connectTimeout(CONNECT_TIMEOUT_S, TimeUnit.SECONDS)
            .readTimeout(READ_TIMEOUT_S, TimeUnit.SECONDS)
            .writeTimeout(WRITE_TIMEOUT_S, TimeUnit.SECONDS)
            .pingInterval(PING_INTERVAL_S, TimeUnit.SECONDS)
        interceptors.forEach { builder.addInterceptor(it) }
        if (debug) {
            builder.addInterceptor(HttpLoggingInterceptor(logger).apply {
                level = HttpLoggingInterceptor.Level.BASIC
                redactHeader("Authorization")
            })
        }
        return builder.build()
    }

    internal const val CONNECT_TIMEOUT_S = 10L
    internal const val READ_TIMEOUT_S = 15L
    internal const val WRITE_TIMEOUT_S = 15L
    internal const val PING_INTERVAL_S = 20L

    /** The app's one client, once [api] has been built; null before that. */
    @Volatile private var client: OkHttpClient? = null

    /**
     * MOB-41: the app came back to the foreground after [awayMs] in the background. Every idle
     * pooled connection is closed: while the process was frozen its TCP path may have died
     * silently (Doze, a NAT timeout, a network change), and reusing one cost the first screen
     * a full read timeout and then a "couldn't load". Opening a fresh connection is cheap.
     */
    fun onReturnToForeground(awayMs: Long) {
        if (awayMs >= STALE_AFTER_MS) client?.connectionPool?.evictAll()
    }

    private const val STALE_AFTER_MS = 5_000L

    val api: GameTrackerApi by lazy {
        val context = appContext ?: error("ApiClient.init() was not called")
        val expiry = SessionExpiryInterceptor(
            clearIfCurrent = { Session.get(context).clearIfCurrent(it) },
            onEnded = {
                Session.redirecting = true
                Session.ended.tryEmit(Unit)
            },
        )
        Retrofit.Builder()
            .baseUrl(BASE_URL)
            .client(
                buildClient(BuildConfig.DEBUG,
                    listOf(
                        expiry,
                        LibraryWriteInterceptor { LibraryRepository.invalidate() },
                        // Innermost of the three: a retried read still reaches the expiry check once.
                        IdempotentRetryInterceptor { client?.connectionPool?.evictAll() },
                    ),
                ).also { client = it }
            )
            .addConverterFactory(GsonConverterFactory.create())
            .build()
            .create(GameTrackerApi::class.java)
    }
}
