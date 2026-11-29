package ink.etech.gametracker

import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.provider.Settings

/**
 * MOB-43: the app id changed in MOB-20 (`com.example.gmaetrackermobile` →
 * `ink.etech.gametracker`). Android treats those as two different apps, so installing the new
 * APK leaves the old one in place, with the same name and icon. The owner then tested the OLD
 * app: it let a 2027 game be set to Playing and crashed on search, two defects the new one
 * had already fixed.
 *
 * This only ASKS Android whether that one package is installed (named in the manifest's
 * `<queries>`, so no broad package visibility), and offers its system settings page, where
 * Uninstall is one tap. It never removes anything itself: that needs a permission this app
 * should not hold.
 */
object OldAppCheck {
    const val OLD_PACKAGE = "com.example.gmaetrackermobile"

    fun isInstalled(context: Context): Boolean = try {
        @Suppress("DEPRECATION")
        context.packageManager.getPackageInfo(OLD_PACKAGE, 0)
        true
    } catch (e: PackageManager.NameNotFoundException) {
        false
    }

    /** The old app's system page (App info), where the user taps Uninstall. */
    fun settingsIntent(): Intent =
        Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.parse("package:$OLD_PACKAGE"))
            .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
}
