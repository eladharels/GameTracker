package ink.etech.gametracker

import android.app.Activity
import android.app.Application
import android.os.Bundle
import android.os.SystemClock

class GameTrackerApp : Application() {
    override fun onCreate() {
        super.onCreate()
        CrashReport.install(this)   // first: a crash anywhere after this is recorded (MOB-43)
        ApiClient.init(this)
        registerActivityLifecycleCallbacks(ForegroundTracker())
    }

    /**
     * MOB-41: tells [ApiClient] when the app comes back from the background, so connections
     * that went stale while it was away are dropped before the first screen asks for data.
     * Counts STARTED activities: 0 means nothing of the app is on screen. No new dependency
     * (lifecycle-process would do the same with a 700 ms debounce we do not need).
     */
    private class ForegroundTracker : ActivityLifecycleCallbacks {
        private var started = 0
        private var backgroundSince = 0L

        override fun onActivityStarted(activity: Activity) {
            if (started++ == 0 && backgroundSince != 0L) {
                ApiClient.onReturnToForeground(SystemClock.elapsedRealtime() - backgroundSince)
            }
        }

        override fun onActivityStopped(activity: Activity) {
            if (--started == 0) backgroundSince = SystemClock.elapsedRealtime()
        }

        override fun onActivityCreated(activity: Activity, savedInstanceState: Bundle?) {}
        override fun onActivityResumed(activity: Activity) {}
        override fun onActivityPaused(activity: Activity) {}
        override fun onActivitySaveInstanceState(activity: Activity, outState: Bundle) {}
        override fun onActivityDestroyed(activity: Activity) {}
    }
}
