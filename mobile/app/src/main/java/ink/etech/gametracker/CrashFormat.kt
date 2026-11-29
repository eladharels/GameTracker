package ink.etech.gametracker

/** The crash report's text (MOB-43). Pure Kotlin, so its privacy rules run in JVM tests. */
object CrashFormat {
    private const val FRAMES_MAX = 40
    private const val CAUSES_MAX = 5
    const val MESSAGE_MAX = 200

    /**
     * Types whose message describes the code, not the user's data. Matched by CLASS, not by
     * name: R8 may rename a library class, and a name would then silently never match
     * (Architect review). Exact class, never a subclass.
     */
    val MESSAGE_SAFE: Set<Class<*>> = setOf(
        UninitializedPropertyAccessException::class.java,
        NullPointerException::class.java,
        IllegalStateException::class.java,
        IllegalArgumentException::class.java,
        ClassCastException::class.java,
        IndexOutOfBoundsException::class.java,
        ArrayIndexOutOfBoundsException::class.java,
    )

    /**
     * Even an allowed message can quote a library's input (CISO review): Retrofit's URL errors
     * carry the path, a require() anything. What could be a credential or a request goes first,
     * BEFORE the length cut, so half a token never survives it.
     */
    private val REDACTIONS = listOf(
        Regex("https?://\\S+") to "[url]",
        Regex("(?i)bearer\\s+\\S+") to "Bearer [redacted]",
        Regex("gt_pat_\\S+") to "[token]",
        Regex("eyJ[\\w-]+\\.[\\w-]+\\.[\\w-]+") to "[jwt]",
    )

    fun redact(message: String): String = REDACTIONS.fold(message) { m, (re, with) -> re.replace(m, with) }

    /** Pure, so the privacy rules are JVM-tested. */
    fun format(error: Throwable, versionName: String, versionCode: Long, platform: String, atMillis: Long): String {
        val out = StringBuilder()
        out.append("GameTracker ").append(versionName).append(" (").append(versionCode).append(")\n")
        out.append(platform).append('\n')
        out.append("At ").append(java.text.SimpleDateFormat("yyyy-MM-dd HH:mm:ss 'UTC'", java.util.Locale.US)
            .apply { timeZone = java.util.TimeZone.getTimeZone("UTC") }.format(java.util.Date(atMillis))).append('\n')
        var current: Throwable? = error
        var depth = 0
        val seen = HashSet<Throwable>()
        while (current != null && depth < CAUSES_MAX && seen.add(current)) {
            val type = current.javaClass.name
            out.append('\n').append(if (depth == 0) "" else "Caused by: ").append(type)
            if (current.javaClass in MESSAGE_SAFE) current.message?.let { out.append(": ").append(redact(it).take(MESSAGE_MAX).replace('\n', ' ')) }
            out.append('\n')
            current.stackTrace.take(FRAMES_MAX).forEach { f ->
                out.append("  at ").append(f.className).append('.').append(f.methodName)
                    .append('(').append(f.fileName ?: "?").append(':').append(f.lineNumber).append(")\n")
            }
            if (current.stackTrace.size > FRAMES_MAX) out.append("  … ").append(current.stackTrace.size - FRAMES_MAX).append(" more\n")
            current = current.cause
            depth++
        }
        return out.toString()
    }
}
