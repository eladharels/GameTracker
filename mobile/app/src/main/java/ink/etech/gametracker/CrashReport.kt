package ink.etech.gametracker

import android.content.Context
import android.content.Intent
import android.os.Build
import java.io.File

/**
 * MOB-43: what crashed, for the owner to send on. The app had no way to say: the owner reported
 * "search crashes" and nothing on the phone or the server recorded why.
 *
 * Privacy rules (CISO):
 *  - The report stays on the phone, in no-backup storage, until the USER chooses to share it
 *    from the next launch. Nothing is sent anywhere by the app.
 *  - The text itself is [CrashFormat], JVM-tested.
 *  - Exception MESSAGES are left out, because a message can carry anything: a URL with a search
 *    query, a server's body, a token in a header dump. The only exceptions are the
 *    [CrashFormat.MESSAGE_SAFE] types, whose messages are written by Kotlin or the platform about the
 *    code itself ("lateinit property gameAdapter has not been initialized"), and even
 *    those are cut to [CrashFormat.MESSAGE_MAX] characters.
 *  - Stack frames are class, method, file and line: code locations, never data.
 */
object CrashReport {
    private const val FILE_NAME = "last_crash.txt"
    private const val OFFERED_NAME = "last_crash_offered"


    /** Saves [error] for the next launch, then lets the platform crash the app as before. */
    fun install(context: Context) {
        val dir = context.applicationContext.noBackupFilesDir
        val previous = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { thread, error ->
            try {
                File(dir, OFFERED_NAME).delete()   // a NEW crash is offered at the next start
                File(dir, FILE_NAME).writeText(
                    CrashFormat.format(error, BuildConfig.VERSION_NAME, BuildConfig.VERSION_CODE.toLong(),
                        "Android ${Build.VERSION.RELEASE} (API ${Build.VERSION.SDK_INT})", System.currentTimeMillis())
                )
            } catch (ignored: Throwable) {
                // Recording must never stop the crash from being reported to the platform.
            }
            // No platform handler (never seen, but possible): end the process rather than leave a
            // dead screen up (Architect review).
            previous?.uncaughtException(thread, error) ?: run {
                android.os.Process.killProcess(android.os.Process.myPid())
                kotlin.system.exitProcess(10)
            }
        }
    }

    /** The saved report, if the app crashed until it is discarded or replaced by a newer crash. */
    fun pending(context: Context): String? =
        File(context.noBackupFilesDir, FILE_NAME).takeIf { it.isFile }?.let {
            try { it.readText().takeIf { text -> text.isNotBlank() } } catch (e: Exception) { null }
        }

    fun clear(context: Context) {
        File(context.noBackupFilesDir, FILE_NAME).delete()
        File(context.noBackupFilesDir, OFFERED_NAME).delete()
    }

    /**
     * MOB-44: the start-up notice is shown ONCE per report; after that the report waits in
     * Profile. A marker file, removed with the report, and replaced when a new crash writes one.
     */
    fun markOffered(context: Context) {
        try { File(context.noBackupFilesDir, OFFERED_NAME).writeText("1") } catch (e: Exception) { }
    }

    fun wasOffered(context: Context): Boolean = File(context.noBackupFilesDir, OFFERED_NAME).isFile

    /** A share sheet with the report as plain text: the user picks where it goes, or cancels. */
    fun shareIntent(report: String): Intent = Intent.createChooser(
        Intent(Intent.ACTION_SEND).setType("text/plain")
            .putExtra(Intent.EXTRA_SUBJECT, "GameTracker crash report")
            .putExtra(Intent.EXTRA_TEXT, report),
        "Send crash report",
    )
}
