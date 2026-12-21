package ink.etech.gametracker.fragments

import android.content.Context
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.ImageButton
import android.widget.TextView
import android.widget.EditText
import android.text.Editable
import android.text.TextWatcher
import androidx.fragment.app.Fragment
import androidx.lifecycle.lifecycleScope
import androidx.recyclerview.widget.ItemTouchHelper
import androidx.recyclerview.widget.LinearLayoutManager
import androidx.recyclerview.widget.RecyclerView
import androidx.swiperefreshlayout.widget.SwipeRefreshLayout
import ink.etech.gametracker.ApiClient
import ink.etech.gametracker.PendingRemovals
import ink.etech.gametracker.BacklogOrder
import ink.etech.gametracker.BacklogReorderRequest
import ink.etech.gametracker.CalendarHelper
import ink.etech.gametracker.GameAdapter
import ink.etech.gametracker.GameStatus
import ink.etech.gametracker.R
import ink.etech.gametracker.Game
import ink.etech.gametracker.SnackbarHelper
import com.google.android.material.bottomsheet.BottomSheetDialog
import com.google.android.material.chip.ChipGroup
import com.google.android.material.chip.Chip
import com.google.android.material.snackbar.Snackbar
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import android.widget.ImageView
import java.text.SimpleDateFormat
import java.util.Locale
import ink.etech.gametracker.Session
import ink.etech.gametracker.ErrorText
import ink.etech.gametracker.MainActivity
import ink.etech.gametracker.LibraryRepository

class LibraryFragment : Fragment() {
    private lateinit var recyclerView: RecyclerView
    private lateinit var swipeRefreshLayout: SwipeRefreshLayout
    private lateinit var chipGroup: ChipGroup
    private lateinit var gameAdapter: GameAdapter
    private lateinit var emptyStateLayout: View
    private lateinit var emptyTitle: TextView
    private lateinit var emptyBody: TextView
    private lateinit var emptyAction: com.google.android.material.button.MaterialButton

    /** The last load reached nobody and nothing is held: the empty state must not say "empty". */
    private var loadFailed = false
    private lateinit var librarySearchEditText: EditText
    private lateinit var btnClearSearch: ImageView

    private var currentFilter = "all"
    private var allGames = mutableListOf<Game>()
    private var searchQuery = ""
    private var itemTouchHelper: ItemTouchHelper? = null

    /** Persisted sort preference — key "library_sort" in "app_prefs". */
    private var currentSort = "default"

    override fun onCreateView(
        inflater: LayoutInflater, container: ViewGroup?, savedInstanceState: Bundle?
    ): View? = inflater.inflate(R.layout.fragment_library, container, false)

    override fun onViewCreated(view: View, savedInstanceState: Bundle?) {
        super.onViewCreated(view, savedInstanceState)
        // Load persisted sort preference
        currentSort = requireContext()
            .getSharedPreferences("app_prefs", Context.MODE_PRIVATE)
            .getString("library_sort", "default") ?: "default"

        try {
            initializeViews(view)
            setupRecyclerView()
            setupDragToReorder()
            setupChipGroup()
            setupSwipeRefresh()
            setupLibrarySearch()
            setupSortButton(view)
            // Not loaded here: onResume follows for a visible tab and loads it (MOB-41). Loading in
            // both drew the screen twice, and a failure flashed its "couldn't load" snackbar twice.
        } catch (e: Exception) {
            android.util.Log.e("LibraryFragment", "Init error: ${e.message}", e)
            showSnackbar("Error loading library", SnackbarHelper.Type.ERROR)
        }
    }

    // A hidden tab is resumed with the activity too: only the visible one reads (MOB-19).
    override fun onResume() {
        super.onResume()
        if (!isHidden) loadLibrary()
    }

    /** Shown again, by a tab tap or by Back from Game Details (MOB-19). */
    override fun onHiddenChanged(hidden: Boolean) {
        super.onHiddenChanged(hidden)
        if (!hidden && view != null) loadLibrary()
    }

    // ── View init ────────────────────────────────────────────────────────────

    private fun initializeViews(view: View) {
        recyclerView = view.findViewById(R.id.recyclerView)
        swipeRefreshLayout = view.findViewById(R.id.swipeRefreshLayout)
        chipGroup = view.findViewById(R.id.chipGroup)
        emptyStateLayout = view.findViewById(R.id.tvEmptyState)
        emptyTitle = view.findViewById(R.id.tvEmptyTitle)
        emptyBody = view.findViewById(R.id.tvEmptyBody)
        emptyAction = view.findViewById(R.id.btnEmptyAction)
        librarySearchEditText = view.findViewById(R.id.etLibrarySearch)
        btnClearSearch = view.findViewById(R.id.btnClearSearch)
    }

    private fun setupRecyclerView() {
        if (context == null) return
        gameAdapter = GameAdapter(
            onAddToLibrary = {},
            hideAddButton = true,
            onItemClick = { game ->
                (activity as? MainActivity)?.openDetails(GameDetailsFragment.newInstance(game))
            },
            onDelete = { game -> deleteGameFromLibrary(game) },
            onLongPress = { game -> showStatusBottomSheet(game) }
        )
        // The same save as a finished drag (MOB-30): the whole order, in one call.
        gameAdapter.onReordered = { persistBacklogOrder(gameAdapter.getGames()) }
        recyclerView.apply {
            layoutManager = LinearLayoutManager(context)
            adapter = gameAdapter
        }
    }

    // ── Sort button ───────────────────────────────────────────────────────────

    private val sortLabels = mapOf(
        "default" to "Default", "name_az" to "A–Z", "name_za" to "Z–A",
        "release_newest" to "Newest", "release_oldest" to "Oldest", "by_status" to "Status"
    )

    private fun setupSortButton(view: View) {
        view.findViewById<View>(R.id.btnSort)?.setOnClickListener { showSortBottomSheet() }
        updateSortLabel()
    }

    private fun updateSortLabel() {
        view?.findViewById<TextView>(R.id.tvSortLabel)?.text = sortLabels[currentSort] ?: "Sort"
    }

    private fun showSortBottomSheet() {
        val dialog = BottomSheetDialog(requireContext())
        val sheetView = layoutInflater.inflate(R.layout.bottom_sheet_sort, null)
        dialog.setContentView(sheetView)

        // Map sort key → check-mark ImageView id
        val sortRows = mapOf(
            "default"       to Pair(R.id.sortDefault,    R.id.ivCheckDefault),
            "name_az"       to Pair(R.id.sortNameAz,     R.id.ivCheckNameAz),
            "name_za"       to Pair(R.id.sortNameZa,     R.id.ivCheckNameZa),
            "release_newest" to Pair(R.id.sortRelNewest,  R.id.ivCheckRelNewest),
            "release_oldest" to Pair(R.id.sortRelOldest,  R.id.ivCheckRelOldest),
            "by_status"     to Pair(R.id.sortByStatus,   R.id.ivCheckByStatus)
        )

        // Show checkmark next to active sort
        sortRows[currentSort]?.second?.let { sheetView.findViewById<ImageView>(it)?.visibility = View.VISIBLE }

        sortRows.forEach { (sortKey, ids) ->
            sheetView.findViewById<View>(ids.first)?.setOnClickListener {
                currentSort = sortKey
                requireContext().getSharedPreferences("app_prefs", Context.MODE_PRIVATE)
                    .edit().putString("library_sort", sortKey).apply()
                updateSortLabel()
                dialog.dismiss()
                filterGames()
            }
        }

        dialog.show()
    }

    // ── Sort logic ────────────────────────────────────────────────────────────

    private fun parseDateOrNull(dateStr: String?): Long? {
        if (dateStr.isNullOrBlank()) return null
        return try {
            SimpleDateFormat("yyyy-MM-dd", Locale.US).parse(dateStr)?.time
        } catch (e: Exception) {
            null
        }
    }

    private fun applySortToList(list: List<Game>): List<Game> = when (currentSort) {
        "name_az"        -> list.sortedBy { it.displayName.lowercase() }
        "name_za"        -> list.sortedByDescending { it.displayName.lowercase() }
        "release_newest" -> list.sortedWith(compareByDescending { parseDateOrNull(it.release_date ?: it.releaseDate) ?: Long.MIN_VALUE })
        "release_oldest" -> list.sortedWith(compareBy { parseDateOrNull(it.release_date ?: it.releaseDate) ?: Long.MAX_VALUE })
        "by_status" -> {
            val order = listOf("playing", "paused", "done", "backlog", "wishlist", "unreleased")
            list.sortedBy { order.indexOf(it.status?.lowercase() ?: "").let { i -> if (i < 0) 99 else i } }
        }
        else -> list // "default" = API order preserved
    }

    // ── Drag-to-reorder ───────────────────────────────────────────────────────

    private fun setupDragToReorder() {
        var draggedGameId: String? = null
        var dragFromPos = -1
        var fromHandle = false

        val callback = object : ItemTouchHelper.SimpleCallback(
            ItemTouchHelper.UP or ItemTouchHelper.DOWN, 0
        ) {
            override fun getMovementFlags(rv: RecyclerView, vh: RecyclerView.ViewHolder): Int {
                return if (BacklogOrder.canDrag(currentFilter, searchQuery))
                    makeMovementFlags(ItemTouchHelper.UP or ItemTouchHelper.DOWN, 0)
                else 0
            }

            override fun onSelectedChanged(vh: RecyclerView.ViewHolder?, actionState: Int) {
                super.onSelectedChanged(vh, actionState)
                if (actionState == ItemTouchHelper.ACTION_STATE_DRAG && vh != null) {
                    vh.itemView.performHapticFeedback(android.view.HapticFeedbackConstants.LONG_PRESS)
                    fromHandle = gameAdapter.dragFromHandle
                    gameAdapter.dragFromHandle = false
                    dragFromPos = vh.adapterPosition
                    val g = gameAdapter.getGames().getOrNull(dragFromPos)
                    draggedGameId = g?.game_id ?: g?.id
                    vh.itemView.alpha = 0.8f
                    vh.itemView.scaleX = 1.03f
                    vh.itemView.scaleY = 1.03f
                }
            }

            override fun clearView(rv: RecyclerView, vh: RecyclerView.ViewHolder) {
                super.clearView(rv, vh)
                vh.itemView.alpha = 1f
                vh.itemView.scaleX = 1f
                vh.itemView.scaleY = 1f
                val toPos = vh.adapterPosition
                val id = draggedGameId
                if (dragFromPos >= 0 && dragFromPos != toPos && id != null) {
                    // The list on screen IS the whole backlog: drag is off while a search
                    // narrows it (BacklogOrder.canDrag).
                    persistBacklogOrder(gameAdapter.getGames())
                } else if (dragFromPos >= 0 && !fromHandle && vh.bindingAdapterPosition == dragFromPos) {
                    // Still the row that was pressed: a reload mid-press must not open a sheet.
                    // A long press that did not move: what a long press always did (MOB-42).
                    gameAdapter.getGames().getOrNull(dragFromPos)?.let { g -> recyclerView.post { showStatusBottomSheet(g) } }
                }
                dragFromPos = -1
                draggedGameId = null
                fromHandle = false
            }

            override fun onMove(rv: RecyclerView, vh: RecyclerView.ViewHolder, target: RecyclerView.ViewHolder): Boolean {
                gameAdapter.moveItem(vh.adapterPosition, target.adapterPosition)
                return true
            }

            override fun onSwiped(vh: RecyclerView.ViewHolder, direction: Int) {}
            // MOB-42: in the Backlog view a long press on the card drags it (getMovementFlags
            // is 0 everywhere else, so nothing else can be dragged).
            override fun isLongPressDragEnabled() = BacklogOrder.canDrag(currentFilter, searchQuery)
        }

        val helper = ItemTouchHelper(callback)
        helper.attachToRecyclerView(recyclerView)
        itemTouchHelper = helper
        gameAdapter.setItemTouchHelper(helper)
    }

    /**
     * The whole backlog order in ONE call (MOB-14). It used to be one call per step moved,
     * none of them checked, so a failure part-way left the backlog half-moved with no error.
     * On failure the list is reloaded from the server, which still has the old order.
     */
    private var persistJob: kotlinx.coroutines.Job? = null

    private fun persistBacklogOrder(ordered: List<Game>) {
        // Built HERE, on the main thread: the adapter's list is live, and a second drag during
        // the call would change what is sent (Architect review, PR #15).
        val body = BacklogOrder.request(ordered.toList())
        // The "#" badges and the held copy follow the move at once, not after the round trip:
        // a reload in between used to snap the card back (MOB-42). Posted: a drop can end
        // inside a layout pass. Covers the drag and the TalkBack Move up/down path alike.
        recyclerView.post { applyLocalBacklogOrder(body.order) }
        persistBacklogOrder(body)
    }

    /**
     * MOB-42: the new order shown at once. The backlog games in [allGames] get their new
     * positions, and the list redraws from it, so a filter change or a tab switch before the
     * server answers cannot put the old order back. The server's answer then replaces it.
     */
    private fun applyLocalBacklogOrder(order: List<String>) {
        if (view == null) return
        val rank = order.withIndex().associate { (i, id) -> id to i + 1 }
        for (i in allGames.indices) {
            val g = allGames[i]
            rank[g.game_id ?: g.id]?.let { allGames[i] = g.copy(backlog_order = it) }
        }
        filterGames()
    }

    /** Moves [game] to the top of the backlog, from any view of the library (MOB-42). */
    private fun moveToTopOfBacklog(game: Game) {
        val id = game.game_id ?: game.id ?: return
        val body = BacklogOrder.moveTo(allGames, id, 0) ?: return
        applyLocalBacklogOrder(body.order)
        persistBacklogOrder(body, saved = "${game.displayName} is now first in your backlog")
    }

    private fun persistBacklogOrder(body: BacklogReorderRequest, saved: String? = null) {
        // Quick TalkBack moves: only the LATEST order is sent, after a short pause, so two
        // whole-order PUTs cannot land out of order (Architect review, PR #15).
        persistJob?.cancel()
        persistJob = viewLifecycleOwner.lifecycleScope.launch {
            kotlinx.coroutines.delay(400)
            val session = Session.get(requireContext())
            val token = session.token ?: return@launch
            val username = session.username ?: return@launch
            val ok = try {
                withContext(Dispatchers.IO) {
                    ApiClient.api.reorderBacklog("Bearer $token", username, body).isSuccessful
                }
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e   // the view is gone: no snackbar, no reload
            } catch (e: Exception) {
                false
            }
            if (!ok) showSnackbar("Couldn't save the new backlog order. It has been put back.", SnackbarHelper.Type.ERROR)
            else saved?.let { showSnackbar(it, SnackbarHelper.Type.SUCCESS) }
            loadLibrary()
        }
    }

    // ── Status bottom sheet with adaptive CTA ─────────────────────────────────

    private fun showStatusBottomSheet(game: Game) {
        val dialog = BottomSheetDialog(requireContext())
        val sheetView = layoutInflater.inflate(R.layout.bottom_sheet_status, null)
        dialog.setContentView(sheetView)

        sheetView.findViewById<TextView>(R.id.tvSheetGameName).text = game.displayName
        // The XML heading attribute works only from API 28; minSdk is 24 (UI/UX review).
        androidx.core.view.ViewCompat.setAccessibilityHeading(sheetView.findViewById(R.id.tvSheetTitle), true)

        // MOB-42: an unreleased game's status is the server's until release day. No choices
        // that would only come back "kept as Unreleased"; say why, keep the reminder.
        val locked = !GameStatus.canChange(game)   // by the date too (MOB-43)
        if (locked) {
            sheetView.findViewById<TextView>(R.id.tvSheetTitle).text = GameStatus.lockedTitle(game)
            sheetView.findViewById<View>(R.id.statusChoices).visibility = View.GONE
            sheetView.findViewById<TextView>(R.id.tvStatusLocked).apply {
                visibility = View.VISIBLE
                text = GameStatus.lockedReason(game, formatDate = GameStatus::displayDate)
            }
        }

        // MOB-42: Move to top, for a backlog game that is not first already. Works from any
        // filter: the whole order is rebuilt from the library, not from the list on screen.
        val gid = game.game_id ?: game.id
        val pos = gid?.let { BacklogOrder.positions(allGames)[it] }
        if (pos != null && pos > 1) {
            sheetView.findViewById<View>(R.id.ctaMoveTop).visibility = View.VISIBLE
            sheetView.findViewById<View>(R.id.btnCtaMoveTop).setOnClickListener {
                dialog.dismiss()
                moveToTopOfBacklog(game)
            }
        }

        // Adaptive CTA. A locked game (MOB-43) gets the reminder, never "Mark as Done": the
        // server would store Unreleased for that too.
        // No date, no reminder: it could only say "no release date known yet" (UI/UX review).
        // Move to top stays for a locked backlog game: it writes the ORDER, never the status.
        when (if (locked) (if (game.release.isBlank()) "" else "unreleased") else game.status?.lowercase()) {
            "playing" -> {
                sheetView.findViewById<View>(R.id.ctaMarkDone)?.visibility = View.VISIBLE
                sheetView.findViewById<View>(R.id.btnCtaMarkDone)?.setOnClickListener {
                    dialog.dismiss()
                    // Congratulated only once the server has stored it (UI/UX review, PR #15).
                    updateGameStatus(game, GameStatus.DONE, celebrate = true)
                }
            }
            "paused" -> {
                // MOB-54: the one move a paused game usually waits for. Its clock restarts.
                sheetView.findViewById<View>(R.id.ctaResume)?.visibility = View.VISIBLE
                sheetView.findViewById<View>(R.id.btnCtaResume)?.setOnClickListener {
                    dialog.dismiss()
                    updateGameStatus(game, GameStatus.PLAYING)
                }
            }
            "unreleased" -> {
                sheetView.findViewById<View>(R.id.ctaReleaseReminder)?.visibility = View.VISIBLE
                sheetView.findViewById<View>(R.id.btnCtaReleaseReminder)?.setOnClickListener {
                    dialog.dismiss()
                    addReleaseReminder(game)
                }
            }
        }

        // Unreleased is not offered: the server decides it from the release date (MOB-13).
        val statuses = listOf(GameStatus.WISHLIST, GameStatus.PLAYING, GameStatus.PAUSED, GameStatus.DONE, GameStatus.BACKLOG)
        val ids = listOf(R.id.itemWishlist, R.id.itemPlaying, R.id.itemPaused, R.id.itemDone, R.id.itemBacklog)

        statuses.zip(ids).forEach { (status, id) ->
            sheetView.findViewById<View>(id).setOnClickListener {
                dialog.dismiss()
                updateGameStatus(game, status)
            }
        }
        dialog.show()
    }

    private fun addReleaseReminder(game: Game) {
        val ctx = context ?: return
        if (!CalendarHelper.isSyncEnabled(ctx)) {
            showSnackbar("Enable Calendar Sync in Profile to get release reminders")
            return
        }
        val releaseDate = game.release
        if (releaseDate.isBlank()) {
            showSnackbar("No release date known yet for ${game.displayName}")
            return
        }
        val activity = requireActivity() as? ink.etech.gametracker.MainActivity ?: return
        activity.requestCalendarPermissions { granted ->
            if (!granted) {
                showSnackbar("Calendar permission required", SnackbarHelper.Type.ERROR)
                return@requestCalendarPermissions
            }
            val gameId = game.game_id ?: game.id ?: return@requestCalendarPermissions
            viewLifecycleOwner.lifecycleScope.launch {
                val result = withContext(Dispatchers.IO) {
                    CalendarHelper.addGameEvent(ctx, gameId, game.displayName, releaseDate)
                }
                if (result != null) {
                    showSnackbar("Release reminder added for ${game.displayName}", SnackbarHelper.Type.SUCCESS)
                } else {
                    showSnackbar("Couldn't add the reminder. Check calendar access, then try again.", SnackbarHelper.Type.ERROR)
                }
            }
        }
    }

    // ── Status update ─────────────────────────────────────────────────────────

    private fun updateGameStatus(game: Game, newStatus: String, celebrate: Boolean = false) {
        // UX, not a control (CISO review): the app does not offer a change the server would
        // override. The server enforces it, in statusForDate (MOB-43).
        if (!GameStatus.canChange(game)) return
        val gameId = game.game_id ?: game.id
        val index = if (gameId != null) allGames.indexOfFirst { it.game_id == gameId || it.id == gameId } else -1
        val previousGame = if (index >= 0) allGames[index] else null
        if (index >= 0) {
            allGames[index] = allGames[index].copy(status = newStatus)
            filterGames()
        }

        viewLifecycleOwner.lifecycleScope.launch {
            try {
                val session = Session.get(requireContext())
                val token = session.token ?: return@launch
                val username = session.username ?: return@launch
                val id = game.game_id ?: game.id ?: return@launch

                val request = GameStatus.request(game.copy(game_id = id), newStatus)
                val response = withContext(Dispatchers.IO) {
                    ApiClient.api.addOrUpdateGame("Bearer $token", username, request)
                }
                if (!response.isSuccessful) {
                    if (index >= 0 && previousGame != null) allGames[index] = previousGame
                    filterGames()
                    showSnackbar("Couldn't save the status. Try again.", SnackbarHelper.Type.ERROR)
                    return@launch
                }
                // The server's answer, not the request, is the status now (MOB-13).
                val answer = response.body()
                val saved = GameStatus.stored(newStatus, answer)
                val at = allGames.indexOfFirst { it.game_id == id || it.id == id }
                if (at >= 0 && allGames[at].status != saved) {
                    allGames[at] = allGames[at].copy(status = saved)
                    filterGames()
                }
                val coerced = answer?.coerced == true
                val message = if (celebrate && saved == GameStatus.DONE) "🎉 Congrats on finishing ${game.displayName}!"
                    else GameStatus.outcome(game, newStatus, answer)
                // The why-not explanation is two lines and the point of MOB-13: give it time.
                showSnackbar(message, if (coerced) SnackbarHelper.Type.DEFAULT else SnackbarHelper.Type.SUCCESS,
                    if (coerced) Snackbar.LENGTH_LONG else Snackbar.LENGTH_SHORT)
            } catch (e: Exception) {
                if (index >= 0 && previousGame != null) allGames[index] = previousGame
                filterGames()
                showSnackbar(ErrorText.action(e, "Couldn't save the status."), SnackbarHelper.Type.ERROR)
            }
        }
    }

    // ── Filter chips ──────────────────────────────────────────────────────────

    private val filterLabels = listOf("All", "Wishlist", "Playing", "Paused", "Done", "Backlog", "Unreleased")
    private val filterChips = mutableMapOf<String, Chip>()

    private fun setupChipGroup() {
        if (context == null) return
        filterChips.clear()
        filterLabels.forEach { label ->
            val key = label.lowercase()
            val chip = Chip(requireContext()).apply {
                text = label
                isCheckable = true
                isChecked = label == "All"
                setOnCheckedChangeListener { _, isChecked ->
                    if (isChecked) {
                        currentFilter = key
                        gameAdapter.showBacklogControls = (currentFilter == "backlog")
                        filterGames()
                    }
                }
            }
            filterChips[key] = chip
            chipGroup.addView(chip)
        }
    }

    /** Appends live counts to each filter chip, e.g. "Playing 3". */
    private fun updateChipCounts() {
        fun n(key: String) = when (key) {
            "all" -> allGames.size
            "unreleased" -> allGames.count {
                GameStatus.canonical(it.status) == GameStatus.UNRELEASED   // the status only (MOB-18)
            }
            else -> allGames.count { it.status?.lowercase() == key }
        }
        filterChips.forEach { (key, chip) ->
            val label = filterLabels.first { it.lowercase() == key }
            chip.text = "$label  ${n(key)}"
        }
    }

    private fun setupSwipeRefresh() {
        swipeRefreshLayout.setOnRefreshListener { loadLibrary(force = true) }
    }

    private fun setupLibrarySearch() {
        librarySearchEditText.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {
                searchQuery = s.toString()
                btnClearSearch.visibility = if (searchQuery.isBlank()) View.GONE else View.VISIBLE
                filterGames()
            }
            override fun afterTextChanged(s: Editable?) {}
        })
        btnClearSearch.setOnClickListener {
            librarySearchEditText.setText("")
        }
    }

    // ── Load + filter + sort ─────────────────────────────────────────────────

    /** From the shared copy (MOB-19); [force] (pull-to-refresh) always asks the server. */
    private fun loadLibrary(force: Boolean = false) {
        val ctx = requireContext()
        // No spinner for a copy already held: the list is drawn at once.
        swipeRefreshLayout.isRefreshing = force || LibraryRepository.peek(ctx) == null
        viewLifecycleOwner.lifecycleScope.launch {
            try {
                val username = Session.get(ctx).username ?: return@launch
                val games = LibraryRepository.load(ctx, force)
                if (games == null) {
                    // Not reached: say so. With games already on screen they stay, and a
                    // snackbar reports it; with none, the empty state offers a retry.
                    loadFailed = allGames.isEmpty()
                    if (allGames.isNotEmpty()) {
                        showSnackbar("Couldn't refresh your library", SnackbarHelper.Type.ERROR)
                    }
                    filterGames()
                    return@launch
                }
                loadFailed = false
                allGames.clear()
                // A removal still inside its undo window has not reached the server yet,
                // so the server still lists it. Keep it hidden until it lands or is undone.
                val pendingRemoval = PendingRemovals.app.pendingIds(username)
                allGames.addAll(games.filterNot { (it.game_id ?: it.id) in pendingRemoval })
                filterGames()
            } catch (e: kotlinx.coroutines.CancellationException) {
                throw e
            } catch (e: Exception) {
                android.util.Log.e("LibraryFragment", "Load error: ${e.message}", e)
            } finally {
                swipeRefreshLayout.isRefreshing = false
            }
        }
    }

    private fun filterGames() {
        val filtered = when (currentFilter) {
            "wishlist"   -> allGames.filter { it.status?.lowercase() == "wishlist" }
            "playing"    -> allGames.filter { it.status?.lowercase() == "playing" }
            "paused"     -> allGames.filter { GameStatus.canonical(it.status) == GameStatus.PAUSED }
            "done"       -> allGames.filter { it.status?.lowercase() == "done" }
            "backlog"    -> BacklogOrder.backlog(allGames)
            "unreleased" -> allGames.filter {
                GameStatus.canonical(it.status) == GameStatus.UNRELEASED   // the status only (MOB-18)
            }
            else -> allGames.toList()
        }

        val searched = if (searchQuery.isBlank()) filtered
        else filtered.filter { it.displayName.lowercase().contains(searchQuery.lowercase()) }

        // Apply sort (skip when backlog — order is fixed there)
        val sorted = if (currentFilter == "backlog") searched else applySortToList(searched)

        // Real positions in the WHOLE backlog, even when a search narrows the list (MOB-14).
        gameAdapter.backlogPositions = BacklogOrder.positions(allGames)
        gameAdapter.dragEnabled = BacklogOrder.canDrag(currentFilter, searchQuery)
        gameAdapter.longPressDrag = gameAdapter.dragEnabled
        // MOB-42: say that the backlog can be reordered, and how; the drag was undiscoverable.
        view?.findViewById<View>(R.id.tvBacklogHint)?.visibility =
            if (gameAdapter.dragEnabled && sorted.size > 1) View.VISIBLE else View.GONE
        gameAdapter.submitList(sorted)
        if (sorted.isEmpty()) bindEmptyState()
        emptyStateLayout.visibility = if (sorted.isEmpty()) View.VISIBLE else View.GONE
        recyclerView.visibility = if (sorted.isEmpty()) View.GONE else View.VISIBLE
        updateStats()
    }

    /** Which kind of nothing this is, and the one action that helps (ScreenStates). */
    private fun bindEmptyState() {
        val label = filterLabels.firstOrNull { it.lowercase() == currentFilter }?.takeIf { currentFilter != "all" }
        val state = ink.etech.gametracker.ScreenStates.library(allGames.size, label, searchQuery, loadFailed)
        emptyTitle.text = state.title
        emptyBody.text = state.body
        emptyAction.text = state.actionLabel
        emptyAction.setOnClickListener {
            when (state.action) {
                ink.etech.gametracker.ScreenStates.Action.RETRY -> loadLibrary(force = true)
                ink.etech.gametracker.ScreenStates.Action.DISCOVER ->
                    (activity as? MainActivity)?.selectTab(R.id.navigation_search)
                ink.etech.gametracker.ScreenStates.Action.CLEAR_SEARCH -> librarySearchEditText.setText("")
                ink.etech.gametracker.ScreenStates.Action.SHOW_ALL -> filterChips["all"]?.isChecked = true
            }
        }
    }

    // ── Delete with undo ──────────────────────────────────────────────────────

    private fun deleteGameFromLibrary(game: Game) {
        val gameId = game.game_id ?: game.id ?: return

        allGames.removeAll { it.game_id == gameId || it.id == gameId }
        filterGames()

        // MOB-12: the countdown and the DELETE live in PendingRemovals, which outlives this
        // view. They used to run from the snackbar's onDismissed through viewLifecycleOwner:
        // leaving the screen within 5 s crashed the app, and the removal was never sent.
        // Everything below is captured up front, so nothing reaches for the view later.
        val appContext = requireContext().applicationContext
        val session = ink.etech.gametracker.Session.get(appContext)
        val bearer = session.bearer()
        val username = session.username
        if (bearer == null || username == null) {
            allGames.add(game)
            filterGames()
            return
        }
        val snackbar = Snackbar.make(requireView(), "\"${game.displayName}\" removed", UNDO_WINDOW_MS.toInt())
        PendingRemovals.app.schedule(
            owner = username,
            gameId = gameId,
            delayMs = UNDO_WINDOW_MS,
            delete = {
                val response = withContext(Dispatchers.IO) {
                    ApiClient.api.deleteGame(bearer, username, gameId)
                }
                if (response.isSuccessful) {
                    withContext(Dispatchers.IO) { CalendarHelper.deleteGameEvent(appContext, gameId) }
                }
                response.isSuccessful
            },
            onFailed = {
                // Only if this screen is still showing; otherwise the next load shows the
                // game again, which is the truth: it was not removed.
                // The id leaves the pending set BEFORE the DELETE is sent, so a reload that
                // landed mid-request already shows the game again: never add it twice.
                // (This lambda keeps the fragment reachable until the request ends; that is
                // bounded by OkHttp's timeouts.)
                if (isAdded && view != null) {
                    if (allGames.none { (it.game_id ?: it.id) == gameId }) allGames.add(game)
                    filterGames()
                }
                // The message comes from MainActivity (PendingRemovals.failures): this tab may
                // be hidden by now (MOB-39).
            },
            label = game.displayName,
            // The window has closed, so Undo would do nothing: take it off screen. Snackbar
            // extends its own timeout for accessibility services, past UNDO_WINDOW_MS.
            onCommitted = { snackbar.dismiss() },
        )

        snackbar.setAction("UNDO") {
            // Undo only cancels the countdown: no network, no view needed after this line.
            if (PendingRemovals.app.undo(username, gameId)) {
                if (isAdded && view != null) {
                    allGames.add(game)
                    filterGames()
                }
            } else if (isAdded) {
                // Too late: the removal was already sent. Say so rather than do nothing.
                showSnackbar("Already removed. Couldn't undo.", SnackbarHelper.Type.DEFAULT)
            }
        }
        activity?.findViewById<android.view.View>(R.id.bottom_navigation)
            ?.let { snackbar.anchorView = it }
        SnackbarHelper.applyStyle(snackbar, SnackbarHelper.Type.DEFAULT)
        snackbar.show()
    }

    // ── Stats ─────────────────────────────────────────────────────────────────

    private fun updateStats() {
        val v = view ?: return
        v.findViewById<TextView>(R.id.tvTotalGames)?.text =
            if (allGames.size == 1) "1 game" else "${allGames.size} games"
        updateChipCounts()
    }

    private fun showSnackbar(
        message: String,
        type: SnackbarHelper.Type = SnackbarHelper.Type.DEFAULT,
        duration: Int = Snackbar.LENGTH_SHORT,
    ) {
        SnackbarHelper.show(this, message, type, duration)
    }
}

/** How long a removal can be undone before it is sent (MOB-12). */
private const val UNDO_WINDOW_MS = 5000L
