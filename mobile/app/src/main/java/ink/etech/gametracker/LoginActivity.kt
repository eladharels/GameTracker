package ink.etech.gametracker

import android.os.Build
import android.os.Bundle
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import androidx.appcompat.app.AppCompatActivity
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import android.content.Intent
import ink.etech.gametracker.MainActivity
import ink.etech.gametracker.ThemeManager
import android.widget.Toast
import androidx.core.content.ContextCompat
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.withResumed

class LoginActivity : AppCompatActivity() {
    // Created in onCreate: a BiometricPrompt must exist before the activity is resumed.
    private lateinit var cryptoPrompt: CryptoPrompt
    private lateinit var btnFingerprint: Button
    private lateinit var btnSignIn: Button

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Apply the user's chosen accent theme overlay BEFORE view inflation (after super so
        // AppCompat is initialised, but before setContentView so views pick up the colours)
        theme.applyStyle(ThemeManager.getThemeResId(this), true)
        setContentView(R.layout.activity_login)
        // MOB-31: drawn edge-to-edge; the form stays clear of both bars.
        EdgeToEdge.enable(this)
        EdgeToEdge.pad(findViewById<android.view.ViewGroup>(android.R.id.content).getChildAt(0), top = true, bottom = true, ime = true)

        val etUsername = findViewById<EditText>(R.id.etUsername)
        val etPassword = findViewById<EditText>(R.id.etPassword)
        val btnLogin = findViewById<Button>(R.id.btnLogin)
        btnSignIn = btnLogin
        val tvLoginStatus = findViewById<TextView>(R.id.tvLoginStatus)
        // After a dismissed prompt: a way back to the fingerprint without restarting the app.
        btnFingerprint = findViewById(R.id.btnBiometric)
        btnFingerprint.text = "Unlock with fingerprint"
        btnFingerprint.setOnClickListener { unlockWithFingerprint(tvLoginStatus) }
        progress = findViewById(R.id.progressLogin)

        val session = Session.get(this)
        cryptoPrompt = CryptoPrompt.forActivity(this)
        Session.redirecting = false
        errorColor = tvLoginStatus.currentTextColor

        // Signing out keeps the username (MOB-3): prefill it, and start in the password (MOB-36).
        session.username?.let {
            if (etUsername.text.isNullOrEmpty()) etUsername.setText(it)
            etPassword.requestFocus()
        }

        // Arrived here because the session expired (a boolean extra, never text: this activity
        // is exported, and any app could otherwise put its own words on the login screen).
        val sessionEnded = intent.getBooleanExtra(EXTRA_SESSION_ENDED, false)
        if (sessionEnded) notice(tvLoginStatus, SESSION_EXPIRED_TEXT)

        // MOB-6: the fingerprint DECRYPTS the session (TokenVault); it is no longer a UI gate.
        // Offered only for a LIVE sealed session: it cannot bring back an expired or
        // signed-out one, and prompting anyway would end in "no saved login" after the user
        // had already touched the sensor.
        //
        // MOB-41: the prompt is SHOWN from onResume, never from here. Started in onCreate it
        // raced the window: on several phones it came up and was cancelled at once
        // (ERROR_CANCELED), and the screen looked as if fingerprint unlock had done nothing.
        val fingerprintOn = FingerprintUnlock.isOn(this)
        if (!sessionEnded) when {
            fingerprintOn && FingerprintUnlock.canUse(this) && session.hasSealedLiveSession() ->
                onFirstResume = { unlockWithFingerprint(tvLoginStatus) }
            fingerprintOn && FingerprintUnlock.canUse(this) && session.hasLiveToken() ->
                // Updated from a version that kept the token in the clear: it was moved into
                // memory (SessionStore.migrateLegacyToken). Seal it now, once. This prompt is
                // the way in, so cancelling it must not let the old token through.
                onFirstResume = {
                    FingerprintUnlock.enable(this, cryptoPrompt, FingerprintUnlock.KEEP_ON_PROMPT) { result ->
                        if (result == FingerprintUnlock.Result.Done) {
                            verifyAndEnter(tvLoginStatus)
                        } else {
                            session.endSession()
                            notice(tvLoginStatus, "Sign in with your password to continue.")
                        }
                    }
                }
            !fingerprintOn && session.hasLiveToken() -> {
                // MOB-41: this process still holds a live session (the app was reopened from
                // the launcher after Back closed the main screen). Without fingerprint unlock
                // there is nothing to unlock, and Recents would have gone straight back in:
                // asking for the password here made the app look signed out "after a while".
                enterApp(offline = false)
                return
            }
            fingerprintOn && !FingerprintUnlock.canUse(this) ->
                // It used to say nothing: the switch in Profile said "on" and no prompt came.
                notice(tvLoginStatus, FINGERPRINT_UNAVAILABLE_TEXT)
            fingerprintOn && session.hasSealedExpiredSession() ->
                // The saved session ran out (a 12-hour one sealed from Profile, or the 30 days).
                // Say so, instead of a silent password form.
                notice(tvLoginStatus, FINGERPRINT_EXPIRED_TEXT)
            fingerprintOn ->
                // Signed out, or a 401 ended it: the password is the way in, and renews unlock.
                notice(tvLoginStatus, FINGERPRINT_RENEW_TEXT)
        }

        btnLogin.setOnClickListener {
            val username = etUsername.text.toString()
            val password = etPassword.text.toString()
            tvLoginStatus.setTextColor(errorColor)
            tvLoginStatus.text = ""

            // Not a security control (the server decides): it names the empty field (MOB-34).
            LoginInput.problem(username, password)?.let {
                tvLoginStatus.text = it
                return@setOnClickListener
            }

            // A pending fingerprint prompt must not pop up over a password sign-in (MOB-41).
            onFirstResume = null
            // Disable button and show loading state
            btnLogin.isEnabled = false
            btnLogin.text = "Signing in…"
            tvLoginStatus.text = ""
            setBusy(true)

            val normalizedUsername = LoginInput.username(username)

            // Tied to this screen: a result arriving after it is gone is dropped, not acted on.
            lifecycleScope.launch(Dispatchers.IO) {
                try {
                    val response = ApiClient.api.login(LoginRequest(normalizedUsername, password))
                    withContext(Dispatchers.Main) {
                        // Re-enabled only on failure: a success stays disabled until the token
                        // step is done and the app opens, so a second tap cannot start a
                        // second sign-in mid-mint (Architect review, PR #14).
                        if (!(response.isSuccessful && response.body() != null)) {
                            btnLogin.isEnabled = true
                            btnLogin.text = "Sign in"
                            setBusy(false)
                        } else {
                            btnLogin.text = "Signing in…"
                        }

                        if (response.isSuccessful && response.body() != null) {
                            val jwt = response.body()!!.token
                            // If username or password changed, disable biometrics
                            val oldUsername = session.username
                            if (oldUsername != null && oldUsername != normalizedUsername) {
                                FingerprintUnlock.disable(this@LoginActivity)
                            }
                            session.save(jwt, normalizedUsername)
                            // The password lives on only in this call's local, for the token
                            // mint below; never in a field or saved state (MOB-9).
                            etPassword.text.clear()
                            tvLoginStatus.text = "Signed in"
                            afterPasswordSignIn(jwt, normalizedUsername, password)
                        } else {
                            // Fixed text by status (MOB-27): never the server's body.
                            tvLoginStatus.text = ErrorText.signIn(response.code(), response.headers()["Retry-After"])
                        }
                    }
                } catch (e: Exception) {
                    withContext(Dispatchers.Main) {
                        // Re-enable button
                        btnLogin.isEnabled = true
                        btnLogin.text = "Sign in"
                        setBusy(false)
                        tvLoginStatus.text = if (e is java.io.IOException) ErrorText.signIn(null) else ErrorText.signIn(-1)
                    }
                }
            }
        }
    }

    private var errorColor: Int = 0
    private lateinit var progress: View

    /** What to start once the screen is actually in front (MOB-41); run once, then cleared. */
    private var onFirstResume: (() -> Unit)? = null

    override fun onResume() {
        super.onResume()
        val start = onFirstResume ?: return
        onFirstResume = null
        // Posted: the window has focus by the time it runs, which some phones' prompts need.
        window.decorView.post {
            // Not over a password sign-in that began after this was posted (Architect review).
            if (busy) return@post
            if (!isFinishing && lifecycle.currentState.isAtLeast(androidx.lifecycle.Lifecycle.State.RESUMED)) start()
            else onFirstResume = start
        }
    }

    private fun unlockWithFingerprint(status: TextView) {
        onFirstResume = null
        btnFingerprint.visibility = View.GONE
        FingerprintUnlock.unlock(this, cryptoPrompt) { result -> afterUnlock(result, status) }
    }

    private fun afterUnlock(result: FingerprintUnlock.Result, status: TextView) {
        when (result) {
            FingerprintUnlock.Result.Done -> verifyAndEnter(status)
            FingerprintUnlock.Result.KeyInvalidated -> notice(status, FingerprintUnlock.KEY_CHANGED_TEXT)
            is FingerprintUnlock.Result.Cancelled -> {
                val live = Session.get(this).hasSealedLiveSession()
                // A lockout or sensor fault is the system's to explain; only a dismissal is ours.
                notice(status, if (result.byUser) "Sign in with your password, or use your fingerprint." else result.message.toString())
                if (result.retryable && live) btnFingerprint.visibility = View.VISIBLE
                // Taken down by the system (the app went to the background mid-prompt): offer it
                // again when the screen is back in front, instead of leaving only the button.
                if (result.bySystem && live) onFirstResume = { unlockWithFingerprint(status) }
            }
            is FingerprintUnlock.Result.Unavailable -> notice(status, result.message)
        }
    }

    /**
     * MOB-41: something is visibly happening. "Signing in…" and "Checking session…" used to be
     * the only signs, with the fields still editable, so a slow network read as a frozen screen.
     */
    private var busy = false

    private fun setBusy(busy: Boolean) {
        this.busy = busy
        progress.visibility = if (busy) View.VISIBLE else View.GONE
        findViewById<View>(R.id.etUsername).isEnabled = !busy
        findViewById<View>(R.id.etPassword).isEnabled = !busy
        if (busy) {
            fingerprintWasVisible = btnFingerprint.visibility == View.VISIBLE
            btnFingerprint.visibility = View.GONE
        } else if (fingerprintWasVisible && Session.get(this).hasSealedLiveSession()) {
            // A mistyped password must not take away the way back to the fingerprint (UI/UX review).
            btnFingerprint.visibility = View.VISIBLE
        }
    }

    private var fingerprintWasVisible = false

    /**
     * MOB-9, after a password sign-in. With fingerprint unlock on, the 12-hour JWT is swapped
     * for this phone's 30-day library token (MobileToken), sealed at once. Rules from the CISO
     * design review:
     *  - a token an earlier sign-in here left behind is revoked first, with the fresh JWT;
     *  - the new token is never kept unsealed: if the prompt does not seal it, it is revoked
     *    with the JWT, and the JWT is the session again;
     *  - a failed mint is not retried, and the 12-hour session carries on;
     *  - with fingerprint unlock off, no token is minted: it would not survive the process.
     */
    private fun afterPasswordSignIn(jwt: String, username: String, password: String) {
        val session = Session.get(this)
        val wantsPat = FingerprintUnlock.isOn(this) && FingerprintUnlock.canUse(this)
        val now = System.currentTimeMillis()
        lifecycleScope.launch {
            // NonCancellable: once the server may have minted, the id must be recorded even if
            // this screen is torn down meanwhile, or the token is an orphan nothing can find.
            val minted = withContext(NonCancellable + Dispatchers.IO) {
                // While an earlier token's revocation is unconfirmed, do not mint: its id is the
                // one recorded, and a new token would overwrite it (Architect review, PR #14).
                val earlierGone = session.pendingRevokeId()?.let { old ->
                    MobileTokenApi.revoke("Bearer $jwt", old).also { gone -> if (gone) session.forgetPatId(old) }
                } ?: true
                if (wantsPat && earlierGone) {
                    MobileTokenApi.mint("Bearer $jwt", MobileToken.request(password, Build.MODEL, now))
                        ?.also { session.trackPatId(it.id) }
                } else null
            }
            // MOB-48: the prompt below is a no-op once this screen's state is saved
            // (androidx.biometric ignores authenticate() then and never calls back), so a user
            // who pressed Home during the mint came back to "Signing in…" for good, with the
            // 30-day token unsealed in memory. Wait until the screen is in front again. Nothing
            // is adopted before that: meanwhile the session is still the JWT, and the minted id
            // is already recorded, so the next sign-in revokes it if the screen never returns.
            lifecycle.withResumed { }
            if (session.token != jwt) {
                // Another sign-in replaced this one while the mint was in flight.
                minted?.let {
                    if (withContext(Dispatchers.IO) { MobileTokenApi.revoke("Bearer $jwt", it.id) }) session.forgetPatId(it.id)
                }
                return@launch
            }
            when {
                minted != null -> {
                    session.adoptPat(minted.token, minted.id, MobileToken.expiry(now).first)
                    FingerprintUnlock.enable(this@LoginActivity, cryptoPrompt, FingerprintUnlock.KEEP_ON_PROMPT) { result ->
                        if (result == FingerprintUnlock.Result.Done) {
                            enterApp(offline = false)
                            return@enable
                        }
                        session.save(jwt, username)
                        lifecycleScope.launch {
                            val gone = withContext(Dispatchers.IO) { MobileTokenApi.revoke("Bearer $jwt", minted.id) }
                            if (gone) session.forgetPatId(minted.id)
                            Toast.makeText(this@LoginActivity, "Fingerprint unlock is off. Turn it on again in Profile.", Toast.LENGTH_LONG).show()
                            enterApp(offline = false)
                        }
                    }
                }
                wantsPat -> {
                    Toast.makeText(
                        this@LoginActivity,
                        "Couldn't set up the 30-day sign-in. This time you'll need your password again after 12 hours.",
                        Toast.LENGTH_LONG,
                    ).show()
                    sealThen { enterApp(offline = false) }
                }
                FingerprintUnlock.isOn(this@LoginActivity) -> sealThen { enterApp(offline = false) }
                else -> enterApp(offline = false)
            }
        }
    }

    /**
     * Seals the session just made behind the fingerprint. If that does not happen (cancelled,
     * or not possible), fingerprint unlock is OFF and the user is told where to turn it on:
     * a flag that says "on" with nothing sealed would quietly ask for the password next time.
     */
    private fun sealThen(next: () -> Unit) {
        FingerprintUnlock.enable(this, cryptoPrompt, FingerprintUnlock.KEEP_ON_PROMPT) { result ->
            if (result != FingerprintUnlock.Result.Done) {
                Toast.makeText(this, "Fingerprint unlock is off. Turn it on again in Profile.", Toast.LENGTH_LONG).show()
            }
            next()
        }
    }

    private fun notice(status: TextView, text: String) {
        status.setTextColor(ContextCompat.getColor(this, R.color.gt_text_secondary))
        status.text = text
        // Set in onCreate, before the view is attached, the live region may not speak: say it
        // once laid out (MOB-36).
        status.post { status.announceForAccessibility(text) }
    }

    /**
     * After the fingerprint: ask the server whether the stored session still works, then go in.
     * A 401 means it has ended (the interceptor has already cleared it). A network failure is
     * NOT a sign-out: the user goes in and is told they are offline.
     */
    private fun verifyAndEnter(status: TextView) {
        // No password sign-in while the stored session is being checked (MOB-36).
        btnSignIn.isEnabled = false
        setBusy(true)
        val session = Session.get(this)
        val bearer = session.bearer()
        if (bearer == null || !session.hasLiveToken()) {
            session.endSession()
            setBusy(false)
            btnSignIn.isEnabled = true   // the password is the way in now (Architect review)
            notice(status, SESSION_EXPIRED_TEXT)
            return
        }
        notice(status, "Checking session…")
        lifecycleScope.launch {
            val code: Int? = try {
                withContext(Dispatchers.IO) { ApiClient.api.getMe(bearer).code() }
            } catch (e: java.io.IOException) {
                null
            }
            when (code) {
                null -> enterApp(offline = true)
                401 -> {
                    // Only if it is still the token that was checked: the user may have signed
                    // in with the password while the check was in flight.
                    session.clearIfCurrent(bearer)
                    Session.redirecting = false
                    setBusy(false)
                    btnSignIn.isEnabled = true
                    notice(status, SESSION_EXPIRED_TEXT)
                }
                else -> enterApp(offline = false)
            }
        }
    }

    private fun enterApp(offline: Boolean) {
        Session.redirecting = false
        startActivity(Intent(this, MainActivity::class.java).putExtra(MainActivity.EXTRA_OFFLINE, offline))
        finish()
    }

    companion object {
        const val EXTRA_SESSION_ENDED = "session_ended"
        const val SESSION_EXPIRED_TEXT = "Your session expired. Please sign in again."
        const val FINGERPRINT_EXPIRED_TEXT = "Fingerprint unlock has expired. Sign in with your password once, " +
            "and it will keep you signed in for up to 30 days."
        const val FINGERPRINT_RENEW_TEXT = "Sign in with your password. Fingerprint unlock will then keep you " +
            "signed in for up to 30 days."
        const val FINGERPRINT_UNAVAILABLE_TEXT = "Fingerprint unlock is on, but no fingerprint is available on this " +
            "phone right now. Check your fingerprint settings, or sign in with your password."
    }
}
