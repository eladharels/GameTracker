package ink.etech.gametracker

/** The crash report's text (MOB-43). Pure Kotlin, so its privacy rules run in JVM tests. */
object CrashFormat {
    private const val FRAMES_MAX = 40
    private const val CAUSES_MAX = 5
    const val MESSAGE_MAX = 200

    /** Types whose message describes the code, not the user's data. Matched by exact class. */
    val MESSAGE_SAFE = setOf(
        "kotlin.UninitializedPropertyAccessException",
        "java.lang.NullPointerException",
        "java.lang.IllegalStateException",
        "java.lang.IllegalArgumentException",
        "java.lang.ClassCastException",
        "java.lang.IndexOutOfBoundsException",
        "java.lang.ArrayIndexOutOfBoundsException",
        "androidx.fragment.app.Fragment\$InstantiationException",
    )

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
            if (type in MESSAGE_SAFE) current.message?.let { out.append(": ").append(it.take(MESSAGE_MAX).replace('\n', ' ')) }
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
