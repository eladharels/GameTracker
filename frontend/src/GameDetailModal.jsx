// GameDetailModal.jsx — reference implementation of the card-press popup.
//
// This is the ONE piece that is not yet in your source (the CSS/JSX refactor
// already is). Drop this component into your app and render it from the page
// that holds the game grid (LibraryPage / SearchPage). Styling lives in
// App.css under the "GAME DETAIL MODAL" section — see the README.
//
// It is intentionally self-contained and uses the same status values and
// fields your library cards already have (game_name, cover_url, release_date,
// status). Wire the status buttons to your existing setGameStatus / removeGame
// handlers.

import { useEffect, useRef, useState } from 'react'
import { api, API_BASE } from './api'
import { FaGamepad, FaTimes, FaHourglassHalf, FaDesktop, FaThumbtack } from 'react-icons/fa'
import { formatDurationLong, formatDateTimeReadable, statusProse } from './dateUtils'
import { useDialogFocus } from './useDialogFocus'
import { errorText, formatBytes } from './agentText'
import RestorePanel from './RestorePanel'

// Retention (AG-6): services/saves.js#KEEP_PER_GAME, held equal by test/runtime.test.js.
const KEEP_PER_GAME = 10
const RETENTION_FLOOR_DAYS = 7   // services/saves.js#RETENTION_FLOOR_MS

// Why a backup exists, in words (services/saves.js#TRIGGERS).
const TRIGGER_LABEL = {
  manual: 'Backed up by you',
  scheduled: 'Scheduled',
  after_exit: 'After playing',
  before_restore: 'Before a restore',
}


// How a single transition reads in prose. `from` is null for the row that records the
// game being added, which is why that case is spelled out rather than left to render as
// "null → wishlist".
function describe(ev) {
  if (!ev.from) return `Added as ${statusProse(ev.to)}`
  return `${statusProse(ev.from)} → ${statusProse(ev.to)}`
}

// What performed the transition. `user` is the default and says nothing — a label on
// every row would be noise. The system sources are named, because "I never did that" is
// the reasonable reaction to seeing an unexplained status change in your own history.
const SOURCE_LABEL = {
  release_sweep: 'auto · released',
  metadata_refresh: 'auto · metadata',
  backfill: 'backfill',
}

// Maps a normalized status to the kicker line shown above the title.
const KICKER = {
  playing: 'Currently playing',
  paused: 'Paused',
  done: 'Completed',
  wishlist: 'On your wishlist',
  backlog: 'In your backlog',
  unreleased: 'Unreleased',
}

export default function GameDetailModal({ game, onClose, onSetStatus, onRemove, username, fallbackFocusRef, historyVersion, installedOn, showBackups }) {
  // This game's status history. Fetched per-open rather than carried in the library
  // response: the timeline is unbounded per game and only ever one game is on screen.
  //
  // A failure SAYS SO. It used to store null, which renders exactly what "this game
  // predates tracking" renders — the one conflation CLAUDE.md and frontend/README.md
  // both single out, because an absence and a failure that look alike teach the user
  // their data is gone.
  //
  // The response is SHAPE-CHECKED before it is stored. `res.data` was trusted, so a 200
  // carrying a proxy's HTML error page (a String) or any object without `events` made
  // `history` truthy and `history.events.length` a TypeError thrown during render. There
  // is no error boundary anywhere in this app, so that empties #root: no sidebar, no nav,
  // no way back — from a modal opened by clicking any card.
  const [history, setHistory] = useState(null)
  const gameId = game ? (game.game_id || game.gameId) : null
  useEffect(() => {
    if (!gameId || !username) { setHistory(null); return }
    let cancelled = false
    setHistory(null)
    api.get(`${API_BASE}/user/${encodeURIComponent(username)}/games/${encodeURIComponent(gameId)}/history`)
      .then((res) => {
        if (cancelled) return
        const d = res.data
        if (!d || typeof d !== 'object' || !Array.isArray(d.events)) {
          setHistory({ failed: true, events: [] })
          return
        }
        setHistory(d)
      })
      .catch(() => { if (!cancelled) setHistory({ failed: true, events: [] }) })
    return () => { cancelled = true }
    // Keyed on the game's ID, not the object: the library refetches produce a new object
    // for the same game on every poll, which would re-issue this request while the modal
    // sits open. And on historyVersion, which the page bumps once the SERVER has stored a
    // change. It was keyed on game.status, which the page sets optimistically BEFORE its
    // POST: the GET raced the write, usually missed the new transition, and nothing
    // fetched it again (the same race the library's timings badge had).
  }, [gameId, historyVersion, username])

  // This game's save backups (ROADMAP AG-4), from every paired computer, linked to the
  // library game by the server. Only the LIBRARY opens the dialog with showBackups: a
  // search result is not in the library, and has none. Like the history, a failure says
  // so rather than rendering as "no backups".
  const [backups, setBackups] = useState(null)
  const [confirmDelete, setConfirmDelete] = useState(null)   // a backup id awaiting "Delete"
  const [deleting, setDeleting] = useState(false)
  const [backupError, setBackupError] = useState(null)
  // Set once a delete succeeded: the section stays, reading "No backups yet", so deleting
  // the LAST one does not take the heading focus is moving to away with it.
  const [deletedAny, setDeletedAny] = useState(false)
  // AG-5: the backup whose inline "Restore on…" panel is open, and what the last one said.
  const [restoring, setRestoring] = useState(null)
  const [restoreNotice, setRestoreNotice] = useState(null)
  const [restoreClosed, setRestoreClosed] = useState(null)   // {id}: the row whose panel just closed
  // Focus follows the confirmation: to "Keep" (the safe answer) when it opens, and to the
  // section's heading once the row it was on is gone. Never left on a removed button.
  const keepRef = useRef(null)
  const savesHeadingRef = useRef(null)
  useEffect(() => { if (confirmDelete !== null) keepRef.current?.focus() }, [confirmDelete])
  // After the commit that removed the row, so the heading is still there to take it.
  useEffect(() => { if (deletedAny) savesHeadingRef.current?.focus() }, [deletedAny, backups])
  // The panel is gone once it closes: focus returns to that row's own Restore… button (the
  // opener, FE-19), else the section's heading, never <body>.
  useEffect(() => {
    if (!restoreClosed) return
    const opener = savesHeadingRef.current?.parentElement?.querySelector(`[data-restore-for="${restoreClosed.id}"]`)
    ;(opener || savesHeadingRef.current)?.focus()
  }, [restoreClosed])
  useEffect(() => {
    setConfirmDelete(null); setBackupError(null); setDeletedAny(false)
    setRestoring(null); setRestoreNotice(null)
    if (!gameId || !showBackups) { setBackups(null); return }
    let cancelled = false
    setBackups(null)
    api.get(`${API_BASE}/user/me/games/${encodeURIComponent(gameId)}/backups`)
      .then((res) => {
        if (cancelled) return
        setBackups(Array.isArray(res.data?.backups) ? res.data.backups : { failed: true })
      })
      .catch(() => { if (!cancelled) setBackups({ failed: true }) })
    return () => { cancelled = true }
  }, [gameId, showBackups])

  // AG-6: pin a backup so retention (the newest 10 per game) never removes it. The button
  // stays the same element through the toggle, so focus stays on it.
  const [pinning, setPinning] = useState(null)   // the backup id whose pin is being saved
  async function togglePin(b) {
    if (pinning !== null) return
    setPinning(b.id); setBackupError(null)
    try {
      const res = await api.put(`${API_BASE}/user/me/backups/${b.id}/pin`, { pinned: !b.pinned })
      const pinned = typeof res.data?.pinned === 'boolean' ? res.data.pinned : !b.pinned
      setBackups((list) => (Array.isArray(list) ? list.map((x) => (x.id === b.id ? { ...x, pinned } : x)) : list))
    } catch (err) {
      setBackupError(errorText(err, b.pinned ? 'Couldn\u2019t unpin that backup. Try again.' : 'Couldn\u2019t pin that backup. Try again.'))
    } finally {
      setPinning(null)
    }
  }

  async function deleteBackup(id) {
    if (deleting) return
    setDeleting(true); setBackupError(null)
    try {
      await api.delete(`${API_BASE}/user/me/backups/${id}`)
      setBackups((list) => (Array.isArray(list) ? list.filter((b) => b.id !== id) : list))
      setConfirmDelete(null)
      setDeletedAny(true)
    } catch (err) {
      setBackupError(errorText(err, 'Couldn\u2019t delete that backup. Try again.'))
    } finally {
      setDeleting(false)
    }
  }

  // Focus (FE-7): INTO the dialog on open, BACK to whatever opened it on close — or, when
  // Remove or a filter took the opener away, to the list (fallbackFocusRef), then the page
  // heading, never <body>. The shared hook since FE-19; this dialog had the first copy.
  const closeRef = useRef(null)
  const { onKeyDown: dialogKeyDown } = useDialogFocus(!!game, { initialRef: closeRef, fallbackRef: fallbackFocusRef })

  // Close on Escape + lock background scroll while open.
  useEffect(() => {
    if (!game) return
    const onKey = (e) => { if (e.key === 'Escape') onClose() }
    document.addEventListener('keydown', onKey)
    document.body.style.overflow = 'hidden'
    return () => {
      document.removeEventListener('keydown', onKey)
      document.body.style.overflow = ''
    }
  }, [game, onClose])

  if (!game) return null

  const status = (game.status || 'wishlist').toLowerCase()
  const cover = game.cover_url || game.coverUrl
  const date = game.release_date || game.releaseDate || 'Unreleased'

  return (
    <div className="gdm-overlay" onClick={(e) => { if (e.target === e.currentTarget) onClose() }}>
      <div className="gdm-modal" role="dialog" aria-modal="true" aria-labelledby="gdm-title" tabIndex={-1} onKeyDown={dialogKeyDown}>
        {cover && <img className="gdm-bg" src={cover} alt="" aria-hidden />}
        <div className="gdm-scrim" />
        <button ref={closeRef} className="gdm-close" onClick={onClose} aria-label="Close"><FaTimes /></button>

        <div className="gdm-body">
          <div className="gdm-cover">
            {cover
              ? <img src={cover} alt={game.game_name || game.name} />
              : <div className="gdm-cover-placeholder"><FaGamepad /></div>}
          </div>

          <div className="gdm-info">
            <div className="gdm-kicker">{KICKER[status] || 'In your library'}</div>
            <h1 id="gdm-title" className="gdm-title">{game.game_name || game.name}</h1>

            <div className="gdm-meta">
              <div><span className="meta-label">Released</span><span>{date}</span></div>
              <div><span className="meta-label">Status</span><span className="genre-tag">{statusProse(status)}</span></div>
            </div>

            {/* THE HISTORY. Shown when there is something to show OR something to say:
                a game added before tracking began has no events, and an empty spine under
                a "History" heading reads as a bug rather than as an absence — but a
                FAILED load must not render as that same absence. */}
            {history?.failed && (
              <div className="gdm-timeline">
                <h3>History</h3>
                <p className="stats-note">Couldn&rsquo;t load this game&rsquo;s history.</p>
              </div>
            )}
            {!history?.failed && history?.events?.length > 0 && (
              <div className="gdm-timeline">
                {/* The direction is STATED. Both statistics panels are newest-first and say
                    so in their headings; a bare "History" left the reader to infer it from
                    the content. Oldest-first here because a timeline is read as a story. */}
                <h3>History <span className="gdm-timeline-dir">oldest first</span></h3>
                {history.daysToFinish != null && (
                  <div className="gdm-timeline-headline">
                    <FaHourglassHalf aria-hidden="true" />
                    <span>Took {formatDurationLong(history.daysToFinish)} to finish</span>
                  </div>
                )}
                {/* role="list" because `list-style: none` strips the implicit role in
                    Safari/VoiceOver, so "list, 12 items" would never be announced. */}
                <ul className="gdm-timeline-list" role="list">
                  {history.events.map((ev, i) => (
                    <li
                      key={`${ev.at}-${i}`}
                      className={`gdm-timeline-item${ev.source !== 'user' ? ' gdm-timeline-item--system' : ''}`}
                    >
                      <span>{describe(ev)}</span>
                      {/* WITH the time: two transitions on the same day render as two
                          identical dates otherwise, which reads as a duplicated row. */}
                      <time className="gdm-timeline-when" dateTime={ev.at}>
                        {formatDateTimeReadable(ev.at)}
                      </time>
                      {ev.source !== 'user' && (
                        <span className="gdm-timeline-src">{SOURCE_LABEL[ev.source] || ev.source}</span>
                      )}
                    </li>
                  ))}
                </ul>
                {/* OLDER, and that is now true: the query takes the newest rows and the
                    service reverses them, so truncation drops the old end. */}
                {history.truncated && (
                  <p className="stats-note">Older entries are not shown.</p>
                )}
              </div>
            )}

            {/* SAVES (AG-4). Shown when there is something to show or to say: installed on a
                paired computer, a backup exists, or the list failed to load. */}
            {showBackups && (installedOn?.length > 0 || deletedAny || backups?.failed || (Array.isArray(backups) && backups.length > 0)) && (
              <div className="gdm-saves">
                <h3 ref={savesHeadingRef} tabIndex={-1}>Save backups</h3>
                {installedOn?.length > 0 && (
                  <p className="gdm-saves-installed"><FaDesktop aria-hidden="true" /> Installed on {installedOn.join(', ')}</p>
                )}
                {backups?.failed && <p className="stats-note">Couldn&rsquo;t load this game&rsquo;s backups.</p>}
                {Array.isArray(backups) && backups.length === 0 && (
                  <p className="stats-note">No backups yet. Back it up from the Computers page or GameTracker Agent.</p>
                )}
                {Array.isArray(backups) && (
                  <p className="stats-note gdm-saves-retention">
                    Each computer keeps its newest {KEEP_PER_GAME} backups of a game, and every backup from the
                    last {RETENTION_FLOOR_DAYS} days; older ones are removed automatically. Pinned backups are kept until you delete them.
                  </p>
                )}
                {Array.isArray(backups) && backups.length > 0 && (
                  <ul className={`gdm-saves-list${restoring !== null ? ' gdm-saves-list--open' : ''}`} role="list">
                    {backups.map((b) => (
                      <li key={b.id} className="gdm-saves-item">
                        <div className="gdm-saves-when">
                          <time dateTime={b.createdAt}>{formatDateTimeReadable(b.createdAt)}</time>
                          <span className="gdm-saves-meta">
                            {formatBytes(b.sizeBytes)} · {b.agentName || 'An unpaired computer'} · {TRIGGER_LABEL[b.trigger] || b.trigger}
                            {b.pinned && <> · <strong className="gdm-saves-pinned">Pinned</strong></>}
                          </span>
                        </div>
                        {restoring === b.id ? null : confirmDelete === b.id ? (
                          <div className="gdm-saves-confirm">
                            <button className="gdm-saves-btn gdm-saves-btn--danger" aria-disabled={deleting || undefined}
                                    onClick={() => deleteBackup(b.id)}>{deleting ? 'Deleting…' : 'Delete'}</button>
                            <button ref={keepRef} className="gdm-saves-btn" aria-disabled={deleting || undefined}
                                    onClick={() => { if (!deleting) setConfirmDelete(null) }}>Keep</button>
                          </div>
                        ) : (
                          <div className="gdm-saves-actions">
                            <button className={`gdm-saves-btn gdm-saves-pin${b.pinned ? ' gdm-saves-pin--on' : ''}`}
                                    aria-pressed={!!b.pinned} aria-disabled={pinning !== null || undefined}
                                    onClick={() => togglePin(b)}
                                    aria-label={`Pin the backup from ${formatDateTimeReadable(b.createdAt)}`}>
                              {/* The label stays "Pin": a toggle's name does not change with its
                                  state, and the row does not reflow. "Pinned" is said in the
                                  row's text and by aria-pressed. */}
                              <FaThumbtack aria-hidden="true" /> Pin
                            </button>
                            <button className="gdm-saves-btn" data-restore-for={b.id}
                                    onClick={() => { setBackupError(null); setRestoreNotice(null); setConfirmDelete(null); setRestoring(b.id) }}
                                    aria-label={`Restore the backup from ${formatDateTimeReadable(b.createdAt)}`}>Restore…</button>
                            <button className="gdm-saves-btn" onClick={() => { setBackupError(null); setRestoring(null); setConfirmDelete(b.id) }}
                                    aria-label={`Delete the backup from ${formatDateTimeReadable(b.createdAt)}`}>Delete…</button>
                          </div>
                        )}
                        {restoring === b.id && (
                          <RestorePanel backup={b} installedOn={installedOn}
                                        onDone={(msg) => { setRestoring(null); setRestoreNotice(msg); setRestoreClosed({ id: b.id }) }}
                                        onCancel={() => { setRestoring(null); setRestoreClosed({ id: b.id }) }} />
                        )}
                      </li>
                    ))}
                  </ul>
                )}
                <div role="status" aria-live="polite">
                  {backupError && <p className="gdm-saves-error">{backupError}</p>}
                  {restoreNotice && <p className="gdm-saves-notice">{restoreNotice}</p>}
                </div>
              </div>
            )}

            <div className="gdm-actions">
              <h3>Update Status</h3>
              <div className="action-buttons">
                <button className="action-btn wishlist-btn" onClick={() => onSetStatus(game, 'wishlist')}>Wishlist</button>
                <button className="action-btn playing-btn"  onClick={() => onSetStatus(game, 'playing')}>Playing</button>
                <button className="action-btn paused-btn"   onClick={() => onSetStatus(game, 'paused')}
                  title="On hold: its play time stops counting until you set it to Playing again">Paused</button>
                <button className="action-btn done-btn"     onClick={() => onSetStatus(game, 'done')}>Done</button>
                <button className="action-btn remove-btn"   onClick={() => { onRemove(game); onClose() }}>Remove</button>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  )
}

/*  HOW TO TRIGGER IT (in LibraryPage / SearchPage):

    const [openGame, setOpenGame] = useState(null)

    // on each .game-card, add an onClick that ignores clicks on inner controls:
    <div className="game-card ..."
         onClick={(e) => { if (e.target.closest('select,button,a')) return; setOpenGame(game) }}>
      ...existing card content...
    </div>

    // render once, after the grid:
    <GameDetailModal
      game={openGame}
      onClose={() => setOpenGame(null)}
      onSetStatus={setGameStatus}   // your existing handler
      onRemove={removeGame}         // your existing handler
    />
*/
