package ink.etech.gametracker.fragments

import android.content.Context
import android.content.res.ColorStateList
import android.graphics.Color
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.LinearLayout
import android.widget.TextView
import androidx.core.content.ContextCompat
import androidx.fragment.app.Fragment
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.withStarted
import com.bumptech.glide.Glide
import com.bumptech.glide.load.resource.drawable.DrawableTransitionOptions
import ink.etech.gametracker.ApiClient
import ink.etech.gametracker.CalendarHelper
import ink.etech.gametracker.Game
import ink.etech.gametracker.SafeUrl
import ink.etech.gametracker.GameExtras
import ink.etech.gametracker.GameStatus
import ink.etech.gametracker.R
import ink.etech.gametracker.SnackbarHelper
import com.google.android.material.snackbar.Snackbar
import com.google.android.material.chip.Chip
import com.google.android.material.chip.ChipGroup
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import ink.etech.gametracker.Session
import ink.etech.gametracker.ErrorText
import ink.etech.gametracker.LibraryAdd
import ink.etech.gametracker.LibraryMatch
import ink.etech.gametracker.LibraryRepository

class GameDetailsFragment : Fragment() {

    private lateinit var ivGameCover: ImageView
    private lateinit var tvGameTitle: TextView
    private lateinit var tvMeta: TextView
    private lateinit var tvPrice: TextView
    private lateinit var chipGroupStatus: ChipGroup
    private lateinit var starContainer: LinearLayout
    private lateinit var tvHoursPlayed: TextView
    private lateinit var btnRefreshMetadata: Button
    private lateinit var btnRemoveFromLibrary: Button
    private lateinit var btnBack: View
    private lateinit var etGameNotes: EditText
    private lateinit var btnSaveNote: Button
    private lateinit var btnAddToLibrary: Button
    private lateinit var cardStatus: View
    private lateinit var cardRating: View
    private lateinit var cardNotes: View

    /** False for a search result not in the library: only "Add to library" is offered (MOB-16). */
    private var inLibrary = true

    private var currentGame: Game? = null
    /** The server has removed this game; the screen closes once it is started (MOB-49/51). */
    private var removed = false
    private var currentStatus: String = ""

    companion object {
        private const val ARG_GAME = "game"
        private const val ARG_IN_LIBRARY = "in_library"
        // Set once the server removed the game: a screen recreated before it closed (MOB-51)
        // closes itself, with the confirmation the user has not seen yet.
        private const val ARG_REMOVED = "removed"
        // Never Unreleased: the server decides that from the date (MOB-13).
        private val STATUS_OPTIONS = GameStatus.PICKABLE
        // colors.xml gt_status_*, read at use: no second copy of the palette (MOB-33).
        private val STATUS_COLORS = mapOf(
            "wishlist" to R.color.gt_status_wishlist, "backlog" to R.color.gt_status_backlog,
            "playing" to R.color.gt_status_playing, "paused" to R.color.gt_status_paused, "done" to R.color.gt_status_done,
            "unreleased" to R.color.gt_status_unreleased,
        )

        /**
         * [inLibrary]: whether [game] is the user's own library row. A search result that is
         * not shows only "Add to library": Remove, Refresh, the status chips (which silently
         * ADDED the game), rating and notes all belong to a library entry (MOB-16).
         */
        fun newInstance(game: Game, inLibrary: Boolean = true): GameDetailsFragment =
            GameDetailsFragment().apply {
                arguments = Bundle().apply {
                    putParcelable(ARG_GAME, game)
                    putBoolean(ARG_IN_LIBRARY, inLibrary)
                }
            }
    }

    override fun onCreateView(
        inflater: LayoutInflater, container: ViewGroup?, savedInstanceState: Bundle?
    ): View? = inflater.inflate(R.layout.fragment_game_details, container, false)

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        currentGame = arguments?.getParcelable(ARG_GAME)
        inLibrary = arguments?.getBoolean(ARG_IN_LIBRARY, true) ?: true
        if (currentGame == null) {
            showSnackbar("Game information not found")
            requireActivity().supportFragmentManager.popBackStack()
            return
        }
        initializeViews(view)
        populateGameDetails()
        setupStatusChips()
        setupRating()
        setupClickListeners()
        loadNoteForCurrentGame()
        showLibraryActions()
        if (arguments?.getBoolean(ARG_REMOVED, false) == true) {
            viewLifecycleOwner.lifecycleScope.launch {
                viewLifecycleOwner.lifecycle.withStarted { closeAfterRemoval(currentGame?.displayName) }
            }
        }
    }

    /**
     * After a removal: confirm it and close. Called only once the screen is started (MOB-49),
     * so the confirmation is shown when the user can see it, not while in the background.
     */
    private fun closeAfterRemoval(name: String?) {
        showSnackbar("${name ?: "Game"} removed")
        requireActivity().supportFragmentManager.popBackStack()
    }

    /** Library actions for a library entry; only "Add to library" for anything else (MOB-16). */
    private fun showLibraryActions() {
        val library = if (inLibrary) View.VISIBLE else View.GONE
        cardStatus.visibility = library
        cardRating.visibility = library
        cardNotes.visibility = library
        btnRefreshMetadata.visibility = library
        btnRemoveFromLibrary.visibility = library
        btnAddToLibrary.visibility = if (inLibrary) View.GONE else View.VISIBLE
    }

    /**
     * MOB-51: the screen is rebuilt from [getArguments] after a rotation or a theme change, so
     * what changed here (an add, a status, a refresh, a removal) is written back into them.
     * Read only from there, it came back as it was when the screen opened.
     */
    private fun rememberState() {
        arguments?.apply {
            putParcelable(ARG_GAME, currentGame)
            putBoolean(ARG_IN_LIBRARY, inLibrary)
            putBoolean(ARG_REMOVED, removed)
        }
    }

    private fun addToLibrary() {
        val game = currentGame ?: return
        btnAddToLibrary.isEnabled = false
        viewLifecycleOwner.lifecycleScope.launch {
            // The same fresh-library check as Search (MOB-10), in one place.
            val outcome = LibraryAdd.add(requireContext(), game)
            btnAddToLibrary.isEnabled = true
            val row = when (outcome) {
                is LibraryAdd.Outcome.Added -> outcome.library?.let { LibraryMatch.owned(it, game) }
                    ?: game.copy(status = outcome.saved)
                is LibraryAdd.Outcome.AlreadyOwned -> outcome.owned
                else -> null
            }
            showSnackbar(LibraryAdd.message(game, outcome), when (outcome) {
                is LibraryAdd.Outcome.Added -> SnackbarHelper.Type.SUCCESS
                is LibraryAdd.Outcome.AlreadyOwned -> SnackbarHelper.Type.DEFAULT
                else -> SnackbarHelper.Type.ERROR
            })
            if (row != null) {
                // Now a library entry: its real status, and the library actions.
                currentGame = row
                inLibrary = true
                rememberState()
                setupStatusChips()
                setupRating()
                loadNoteForCurrentGame()
                showLibraryActions()
            }
        }
    }

    private fun initializeViews(view: View) {
        ivGameCover = view.findViewById(R.id.ivGameCover)
        tvGameTitle = view.findViewById(R.id.tvGameTitle)
        tvMeta = view.findViewById(R.id.tvReleaseDate)
        tvPrice = view.findViewById(R.id.tvPrice)
        chipGroupStatus = view.findViewById(R.id.chipGroupStatus)
        starContainer = view.findViewById(R.id.starContainer)
        tvHoursPlayed = view.findViewById(R.id.tvHoursPlayed)
        btnRefreshMetadata = view.findViewById(R.id.btnRefreshMetadata)
        btnRemoveFromLibrary = view.findViewById(R.id.btnRemoveFromLibrary)
        btnBack = view.findViewById(R.id.btnBack)
        etGameNotes = view.findViewById(R.id.etGameNotes)
        btnSaveNote = view.findViewById(R.id.btnSaveNote)
        btnAddToLibrary = view.findViewById(R.id.btnAddToLibrary)
        cardStatus = view.findViewById(R.id.cardStatus)
        cardRating = view.findViewById(R.id.cardRating)
        cardNotes = view.findViewById(R.id.cardNotes)
    }

    private fun populateGameDetails() {
        val game = currentGame ?: return
        tvGameTitle.text = game.displayName

        // The year only: the genre that used to follow it was invented (MOB-11).
        tvMeta.text = GameExtras.subtitle(game)

        val price = game.last_price
        tvPrice.text = if (!price.isNullOrBlank()) price else "No price"   // "TBA" read as a release date (MOB-35)

        val coverUrl = SafeUrl.https(game.cover)   // https only (MOB-8)
        // Only a cover that can be shown full screen says so to TalkBack (it does nothing otherwise).
        androidx.core.view.ViewCompat.replaceAccessibilityAction(
            ivGameCover,
            androidx.core.view.accessibility.AccessibilityNodeInfoCompat.AccessibilityActionCompat.ACTION_CLICK,
            if (coverUrl != null) "View full screen" else null,
            null,
        )
        if (coverUrl != null) {
            Glide.with(this)
                .load(coverUrl)
                .transition(DrawableTransitionOptions.withCrossFade(250))
                .into(ivGameCover)
        }

        // Where "Nh played" was (invented, MOB-11): the rating beside it is stored on this
        // device only, and the card says so.
        tvHoursPlayed.visibility = View.GONE
    }

    // ── Status chips ─────────────────────────────────────────────────────────

    private fun setupStatusChips() {
        val game = currentGame ?: return
        currentStatus = GameStatus.canonical(game.status) ?: GameStatus.WISHLIST
        chipGroupStatus.removeAllViews()

        // Unreleased is the server's conclusion, never a choice (MOB-13), but the card must still
        // SAY it: a checked chip that cannot be tapped. MOB-42: and ONLY that chip. The four
        // choices beside it were refused by the server ("kept as Unreleased") until release day.
        // MOB-43: by the DATE too. A future-dated game stored as Playing still offered the
        // choices; the server would store Unreleased for any of them. It shows its own status,
        // locked, and why.
        val locked = !GameStatus.canChange(game)
        val shown = if (locked) listOf(currentStatus) else STATUS_OPTIONS
        view?.findViewById<TextView>(R.id.tvStatusLocked)?.apply {
            visibility = if (locked) View.VISIBLE else View.GONE
            text = GameStatus.lockedReason(game, formatDate = GameStatus::displayDate)
        }
        shown.forEach { status ->
            val color = ContextCompat.getColor(requireContext(), STATUS_COLORS[status] ?: R.color.gt_text_secondary)
            val chip = Chip(requireContext()).apply {
                text = GameStatus.label(status)
                isCheckable = true
                isChecked = currentStatus.equals(status, ignoreCase = true)
                chipStrokeWidth = resources.displayMetrics.density * 1.5f
                chipBackgroundColor = ColorStateList(
                    arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf()),
                    intArrayOf(color, Color.parseColor("#0F1118"))
                )
                chipStrokeColor = ColorStateList(
                    arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf()),
                    intArrayOf(color, Color.parseColor("#1AFFFFFF"))
                )
                setTextColor(ColorStateList(
                    arrayOf(intArrayOf(android.R.attr.state_checked), intArrayOf()),
                    intArrayOf(ContextCompat.getColor(requireContext(), R.color.gt_on_status), ContextCompat.getColor(requireContext(), R.color.gt_text_secondary))   // MOB-29
                ))
                isCheckedIconVisible = false
                if (locked) {
                    isClickable = false
                    isFocusable = false
                    contentDescription = "Status: ${GameStatus.label(status)}. " + GameStatus.lockedReason(game, formatDate = GameStatus::displayDate)
                } else {
                    setOnClickListener {
                        isChecked = true
                        updateGameStatus(status)
                    }
                }
            }
            chipGroupStatus.addView(chip)
        }
    }

    // ── Star rating (local) ──────────────────────────────────────────────────

    private fun setupRating() { drawStars(GameExtras.rating(requireContext(), currentGame ?: return)) }

    private fun drawStars(rating: Int) {
        val game = currentGame ?: return
        starContainer.removeAllViews()
        val density = resources.displayMetrics.density
        val size = (30 * density).toInt()
        val gold = ContextCompat.getColor(requireContext(), R.color.gt_star)   // not a status colour
        val empty = ContextCompat.getColor(requireContext(), R.color.gt_text_muted)   // 3:1+ for a control (MOB-29)
        for (i in 1..5) {
            val star = ImageView(requireContext()).apply {
                setImageResource(R.drawable.ic_star)
                imageTintList = ColorStateList.valueOf(if (i <= rating) gold else empty)
                layoutParams = LinearLayout.LayoutParams(size, size).apply {
                    marginEnd = (8 * density).toInt()
                }
                // MOB-30: say the current value, not only "Rate 3 star".
                contentDescription = if (i == rating) "Rated $i of 5. Tap to clear the rating."
                    else "Rate $i of 5" + if (i == 1 && rating == 0) ". Not rated yet." else ""
                setOnClickListener {
                    val newRating = if (rating == i) 0 else i
                    GameExtras.setRating(requireContext(), game, newRating)
                    drawStars(newRating)
                }
            }
            starContainer.addView(star)
        }
    }

    private fun setupClickListeners() {
        btnRefreshMetadata.setOnClickListener { refreshMetadata() }
        btnRemoveFromLibrary.setOnClickListener { confirmRemove() }
        btnAddToLibrary.setOnClickListener { addToLibrary() }
        btnBack.setOnClickListener {
            requireActivity().supportFragmentManager.popBackStack()
        }
        btnSaveNote.setOnClickListener { saveNoteForCurrentGame() }
        ivGameCover.setOnClickListener { showCoverFullScreen() }
        ivGameCover.contentDescription = "Cover art"
    }

    /** The open full-screen cover, dismissed with the view so its window cannot leak. */
    private var coverDialog: android.app.Dialog? = null

    override fun onDestroyView() {
        coverDialog?.dismiss()
        coverDialog = null
        super.onDestroyView()
    }

    /**
     * The cover, whole and as large as the screen allows, on black. The header crops it to
     * fit; this is the only place the full art is visible. Tap anywhere or Back to close.
     */
    private fun showCoverFullScreen() {
        val url = SafeUrl.https(currentGame?.cover) ?: return   // https only (MOB-8)
        val ctx = requireContext()
        coverDialog?.dismiss()
        val dialog = android.app.Dialog(ctx, android.R.style.Theme_Black_NoTitleBar_Fullscreen)
        coverDialog = dialog
        val density = resources.displayMetrics.density
        val image = ImageView(ctx).apply {
            scaleType = ImageView.ScaleType.FIT_CENTER
            setBackgroundColor(android.graphics.Color.BLACK)
            contentDescription = "${currentGame?.displayName ?: "Game"} cover art"
            setOnClickListener { dialog.dismiss() }
        }
        // A visible, 48dp close target as well as tap-anywhere and Back: TalkBack users and
        // anyone who does not guess "tap the picture" get an obvious way out.
        val close = android.widget.ImageButton(ctx).apply {
            setImageResource(android.R.drawable.ic_menu_close_clear_cancel)
            setBackgroundColor(android.graphics.Color.TRANSPARENT)
            contentDescription = "Close"
            setOnClickListener { dialog.dismiss() }
        }
        val frame = android.widget.FrameLayout(ctx).apply {
            addView(image, android.widget.FrameLayout.LayoutParams(-1, -1))
            val size = (48 * density).toInt()
            addView(close, android.widget.FrameLayout.LayoutParams(size, size, android.view.Gravity.TOP or android.view.Gravity.END).apply {
                topMargin = (24 * density).toInt()
                marginEnd = (8 * density).toInt()
            })
        }
        dialog.setContentView(frame)
        dialog.show()
        Glide.with(image).load(url).transition(DrawableTransitionOptions.withCrossFade(200)).into(image)
    }

    // ── Personal Notes ───────────────────────────────────────────────────────

    // One store, per account (MOB-7): this used to write app_prefs while GameExtras read
    // game_extras, so the two never agreed.
    private fun loadNoteForCurrentGame() {
        val game = currentGame ?: return
        etGameNotes.setText(GameExtras.note(requireContext(), game))
    }

    private fun saveNoteForCurrentGame() {
        val game = currentGame ?: return
        GameExtras.setNote(requireContext(), game, etGameNotes.text.toString())
        showSnackbar("Note saved", SnackbarHelper.Type.SUCCESS)
    }

    /**
     * A note typed and then left with Back used to be lost: only the Save button stored it.
     * Leaving the screen now keeps it, silently, when it changed. The note lives on this
     * phone only (MOB-7), so there is no request to fail.
     */
    override fun onPause() {
        super.onPause()
        val game = currentGame ?: return
        if (!inLibrary || view == null) return
        val typed = etGameNotes.text.toString()
        if (typed != GameExtras.note(requireContext(), game)) GameExtras.setNote(requireContext(), game, typed)
    }

    // ── Status update ────────────────────────────────────────────────────────

    private fun updateGameStatus(newStatus: String) {
        if (newStatus == currentStatus) return
        // UX, not a control: the server enforces the lock in statusForDate (MOB-43).
        if (currentGame?.let { GameStatus.canChange(it) } != true) return
        chipGroupStatus.performHapticFeedback(android.view.HapticFeedbackConstants.CLOCK_TICK)
        val game = currentGame ?: return
        viewLifecycleOwner.lifecycleScope.launch {
            try {
                val session = Session.get(requireContext())
                val token = session.token ?: run {
                    showSnackbar("You're signed out. Sign in again.", SnackbarHelper.Type.ERROR); return@launch
                }
                val username = session.username ?: run {
                    showSnackbar("You're signed out. Sign in again.", SnackbarHelper.Type.ERROR); return@launch
                }
                val gameRequest = GameStatus.request(game, newStatus)
                val response = withContext(Dispatchers.IO) {
                    ApiClient.api.addOrUpdateGame("Bearer $token", username, gameRequest)
                }
                withContext(Dispatchers.Main) {
                    if (response.isSuccessful) {
                        // What the server stored, which the date can make different (MOB-13).
                        val answer = response.body()
                        val saved = GameStatus.stored(newStatus, answer)
                        currentStatus = saved
                        currentGame = game.copy(status = saved)
                        rememberState()
                        setupStatusChips()
                        val coerced = answer?.coerced == true
                        showSnackbar(GameStatus.outcome(game, newStatus, answer),
                            if (coerced) SnackbarHelper.Type.DEFAULT else SnackbarHelper.Type.SUCCESS,
                            if (coerced) Snackbar.LENGTH_LONG else Snackbar.LENGTH_SHORT)
                    } else {
                        setupStatusChips()
                        showSnackbar("Couldn't save the status. Try again.", SnackbarHelper.Type.ERROR)
                    }
                }
            } catch (e: Exception) {
                withContext(Dispatchers.Main) {
                    setupStatusChips()   // undo the tapped chip's optimistic check
                    showSnackbar(ErrorText.action(e, "Couldn't save the status."), SnackbarHelper.Type.ERROR)
                }
            }
        }
    }

    private fun refreshMetadata() {
        val game = currentGame ?: return
        btnRefreshMetadata.isEnabled = false
        btnRefreshMetadata.text = "Refreshing…"
        viewLifecycleOwner.lifecycleScope.launch {
            try {
                val session = Session.get(requireContext())
                val token = session.token ?: run { restoreRefreshButton(); return@launch }
                val username = session.username ?: run { restoreRefreshButton(); return@launch }
                val gameId = game.game_id ?: game.id ?: run { restoreRefreshButton(); return@launch }
                val response = withContext(Dispatchers.IO) {
                    ApiClient.api.refreshGameMetadata("Bearer $token", username, gameId)
                }
                withContext(Dispatchers.Main) {
                    if (response.isSuccessful) {
                        // The server updated the row; read it back and draw it. This used to
                        // say "refreshed" and keep showing the old title, cover and price.
                        // The write already dropped the shared copy (LibraryWriteInterceptor).
                        val fresh = context?.let { LibraryRepository.load(it, force = true) }
                            ?.let { LibraryMatch.owned(it, game) }
                        if (!isAdded || view == null) return@withContext
                        restoreRefreshButton()
                        if (fresh != null) {
                            currentGame = fresh
                            rememberState()
                            populateGameDetails()
                            setupStatusChips()
                        }
                        showSnackbar("Game data refreshed", SnackbarHelper.Type.SUCCESS)
                    } else {
                        restoreRefreshButton()
                        showSnackbar("Couldn't refresh the game data. Try again.", SnackbarHelper.Type.ERROR)
                    }
                }
            } catch (e: Exception) {
                withContext(Dispatchers.Main) {
                    restoreRefreshButton()
                    showSnackbar(ErrorText.action(e, "Couldn't refresh the game data."), SnackbarHelper.Type.ERROR)
                }
            }
        }
    }

    private fun restoreRefreshButton() {
        btnRefreshMetadata.isEnabled = true
        btnRefreshMetadata.text = "Refresh"
    }

    /** No undo on this screen, so it asks first (MOB-16); the library list has its 5-second undo. */
    private fun confirmRemove() {
        val game = currentGame ?: return
        com.google.android.material.dialog.MaterialAlertDialogBuilder(requireContext())
            .setTitle("Remove ${game.displayName}?")
            .setMessage("It's removed from your library on the server. Notes and ratings stored on this phone are kept.")
            .setPositiveButton("Remove") { _, _ -> removeGameFromLibrary() }
            .setNegativeButton("Cancel", null)
            .show()
    }

    private fun removeGameFromLibrary() {
        val game = currentGame ?: return
        val viewLifecycle = viewLifecycleOwner.lifecycle
        // In progress: no second DELETE from a second tap, and the user sees it is working.
        val removeLabel = btnRemoveFromLibrary.text
        btnRemoveFromLibrary.isEnabled = false
        btnRemoveFromLibrary.text = "Removing…"
        viewLifecycleOwner.lifecycleScope.launch {
            try {
                val session = Session.get(requireContext())
                val token = session.token ?: run {
                    showSnackbar("You're signed out. Sign in again.", SnackbarHelper.Type.ERROR); return@launch
                }
                val username = session.username ?: run {
                    showSnackbar("You're signed out. Sign in again.", SnackbarHelper.Type.ERROR); return@launch
                }
                val gameId = game.game_id ?: game.id ?: ""
                val response = withContext(Dispatchers.IO) {
                    ApiClient.api.deleteGame("Bearer $token", username, gameId)
                }
                if (response.isSuccessful) {
                    withContext(Dispatchers.IO) { CalendarHelper.deleteGameEvent(requireContext(), gameId) }
                }
                withContext(Dispatchers.Main) {
                    if (response.isSuccessful) {
                        inLibrary = false   // so leaving does not save a note for a removed game
                        currentGame = game.copy(status = null)   // no longer the user's status
                        removed = true
                        rememberState()     // recreated before the pop: it closes itself (MOB-51)
                    } else {
                        showSnackbar("Couldn't remove the game. Try again.", SnackbarHelper.Type.ERROR)
                    }
                }
            } catch (e: Exception) {
                withContext(Dispatchers.Main) { showSnackbar(ErrorText.action(e, "Couldn't remove the game."), SnackbarHelper.Type.ERROR) }
            } finally {
                // Every way out but a removal, the early "signed out" returns included.
                if (!removed) {
                    btnRemoveFromLibrary.isEnabled = true
                    btnRemoveFromLibrary.text = removeLabel
                }
            }
            // MOB-49: outside the try, and only once the screen is started again. Popped while
            // the app was in the background (after the state was saved), the FragmentManager
            // threw, and the catch above said "Couldn't remove" for a game the server had
            // already removed. The confirmation waits too: shown in the background, it timed
            // out unseen (UI/UX review).
            if (removed) viewLifecycle.withStarted { closeAfterRemoval(game.displayName) }
        }
    }

    private fun showSnackbar(
        message: String,
        type: SnackbarHelper.Type = SnackbarHelper.Type.DEFAULT,
        duration: Int = Snackbar.LENGTH_SHORT,
    ) {
        SnackbarHelper.show(this, message, type, duration)
    }
}
