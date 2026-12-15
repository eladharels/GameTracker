// Computers (ROADMAP AG-4): the Windows PCs paired with this account through GameTracker
// Agent. Whether each is online, what its agent counted, what is installed on it, and the
// two commands the web app may send it: scan, and back up one game. Restoring from here is
// AG-5. Every rule lives on the server (services/agents.js, commands.js, saves.js); this
// page only shows what it says and asks it to act.
//
// "Online" is the SERVER's answer (seen in the last 90 s), never worked out here, and it
// is re-read every 15 seconds while the page is visible: a button for an offline computer
// is unavailable, and the server refuses the command anyway (agent/PLAN.md R4).

import { useCallback, useEffect, useRef, useState } from 'react'
import { FaDesktop, FaExclamationCircle, FaCheckCircle, FaSync, FaUnlink, FaHdd } from 'react-icons/fa'
import { api, API_BASE } from '../api'
import { useDialogFocus } from '../useDialogFocus'
import { ago, commandStateText, commandTitle, errorText, formatBytes, SOURCE_LABEL } from '../agentText'
import AgentDownloadSection from '../AgentDownloadSection'
import { isNewerVersion } from '../agentDownload'

const POLL_MS = 15000
const RECENT_COMMANDS = 5

// The agent's own counts from its last heartbeat (R8: validated by the server, shown as
// text only). The same five numbers, in the same order, as the agent window's Overview.
const COUNTS = [
  ['discovered', 'Games found'],
  ['withSaves', 'With saves'],
  ['changed', 'Changed since backup'],
  ['neverBackedUp', 'Never backed up'],
  ['failed', 'Failed last time'],
]

function shapeOk(d) {
  return d && Array.isArray(d.agents) && Array.isArray(d.games) && Array.isArray(d.commands)
}

export default function ComputersPage() {
  const [data, setData] = useState(null)          // { agents, games, commands, usage }
  const [loadError, setLoadError] = useState(false)
  const [notice, setNotice] = useState(null)      // { kind: 'success' | 'error', text }
  const [pending, setPending] = useState({})      // which buttons are waiting for the server
  const [focusCard, setFocusCard] = useState(null) // after a cancel: which card takes focus back
  const [unpairTarget, setUnpairTarget] = useState(null)
  const [unpairing, setUnpairing] = useState(false)
  const [publishedVersion, setPublishedVersion] = useState(null) // the server's agent installer (AG-6 part 2)
  const generation = useRef(0)

  // One read of everything the page shows. Generation-counted: a slow answer that lands
  // after a newer one must not put the page back in time (the REV-5 lesson).
  const load = useCallback(async () => {
    const mine = ++generation.current
    try {
      const [agents, installed, commands, backups] = await Promise.all([
        api.get(`${API_BASE}/user/me/agents`),
        api.get(`${API_BASE}/user/me/installed`),
        api.get(`${API_BASE}/user/me/commands`),
        // Only the storage meter reads this: its failure hides the meter, not the page.
        api.get(`${API_BASE}/user/me/backups`).catch(() => null),
      ])
      if (mine !== generation.current) return
      const next = {
        agents: agents.data?.agents,
        games: installed.data?.games,
        commands: commands.data?.commands,
        usage: backups?.data?.usage || null,
      }
      if (!shapeOk(next)) throw new Error('unexpected response')
      setData(next)
      setLoadError(false)
    } catch {
      // A failed read keeps what was last shown and SAYS so: an empty list here would
      // read as "your computers were unpaired".
      if (mine === generation.current) setLoadError(true)
    }
  }, [])

  // "Try again" stays visibly busy for a moment, or a fast second failure looks like the
  // button did nothing (the library page's retry floor, for the same reason).
  const [retrying, setRetrying] = useState(false)
  const retrying_ = useRef(false)
  const retry = useCallback(async () => {
    if (retrying_.current) return
    retrying_.current = true
    setRetrying(true)
    await Promise.all([load(), new Promise((r) => setTimeout(r, 600))])
    retrying_.current = false
    setRetrying(false)
  }, [load])

  // A success notice clears itself once the request list can say the rest; an error stays.
  useEffect(() => {
    if (notice?.kind !== 'success') return undefined
    const t = setTimeout(() => setNotice(null), 10000)
    return () => clearTimeout(t)
  }, [notice])

  useEffect(() => {
    load()
    const timer = setInterval(() => {
      if (document.visibilityState === 'visible') load()
    }, POLL_MS)
    const onVisible = () => { if (document.visibilityState === 'visible') load() }
    document.addEventListener('visibilitychange', onVisible)
    return () => { clearInterval(timer); document.removeEventListener('visibilitychange', onVisible) }
  }, [load])

  async function send(agent, body, key, doneText) {
    if (pending[key]) return
    setPending((p) => ({ ...p, [key]: true }))
    setNotice(null)
    try {
      await api.post(`${API_BASE}/user/me/agents/${agent.id}/commands`, body)
      setNotice({ kind: 'success', text: doneText })
      await load()
    } catch (err) {
      setNotice({ kind: 'error', text: errorText(err, `Couldn't send that to ${agent.name}. Try again.`) })
    } finally {
      setPending((p) => { const n = { ...p }; delete n[key]; return n })
    }
  }

  // Withdraw an open request. A computer that claimed one and went quiet otherwise blocks new
  // requests for 30 minutes; the server decides whether it is still open (409 if not).
  async function cancel(agent, command, title) {
    const key = `cancel-${command.id}`
    if (pending[key]) return
    setPending((p) => ({ ...p, [key]: true }))
    setNotice(null)
    try {
      await api.post(`${API_BASE}/user/me/commands/${command.id}/cancel`)
      setNotice({ kind: 'success', text: `Cancelled: ${title}.${command.state === 'claimed' ? ` ${agent.name} may still finish it.` : ''}` })
      await load()
    } catch (err) {
      setNotice({ kind: 'error', text: errorText(err, `Couldn't cancel that. Try again.`) })
      await load()
    } finally {
      setPending((p) => { const n = { ...p }; delete n[key]; return n })
      // The Cancel button is gone after the reload; keep focus in the card rather than
      // letting it fall to <body> (FE-19). The card focuses its own heading once rendered.
      setFocusCard({ agentId: agent.id })
    }
  }

  async function unpair() {
    if (!unpairTarget || unpairing) return
    setUnpairing(true)
    try {
      await api.delete(`${API_BASE}/user/me/agents/${unpairTarget.id}`)
      setNotice({ kind: 'success', text: `${unpairTarget.name} was unpaired. Its backups are still here.` })
      setUnpairTarget(null)
      await load()
    } catch (err) {
      setNotice({ kind: 'error', text: errorText(err, `Couldn't unpair ${unpairTarget.name}. Try again.`) })
      setUnpairTarget(null)
    } finally {
      setUnpairing(false)
    }
  }

  // The alertdialog opens on Cancel, its least destructive action (FE-19).
  const cancelRef = useRef(null)
  const dialog = useDialogFocus(!!unpairTarget, { initialRef: cancelRef })
  const onDialogKey = (e) => {
    if (e.key === 'Escape' && !unpairing) { e.stopPropagation(); setUnpairTarget(null); return }
    dialog.onKeyDown(e)
  }

  if (!data) {
    return (
      <div className="computers-page">
        {loadError
          ? <div className="gt-alert gt-alert--danger" role="alert"><FaExclamationCircle aria-hidden="true" /><div>Couldn&rsquo;t load your computers. <button className="link-btn" onClick={retry} aria-disabled={retrying || undefined}>{retrying ? 'Trying again…' : 'Try again'}</button></div></div>
          : <p className="computers-loading" role="status">Loading your computers…</p>}
      </div>
    )
  }

  const { agents, games, commands, usage } = data
  const nameOf = (agentId, key) => games.find((g) => g.agentId === agentId && g.gameKey === key)?.name

  return (
    <div className="computers-page">
      <p className="computers-intro">
        Windows PCs paired with your account through GameTracker Agent. The agent finds your
        installed games and backs their saves up to this server.
      </p>

      {loadError && (
        <div className="gt-alert gt-alert--warning" role="alert">
          <FaExclamationCircle aria-hidden="true" />
          <div>Couldn&rsquo;t refresh. What you see may be out of date. <button className="link-btn" onClick={retry} aria-disabled={retrying || undefined}>{retrying ? 'Trying again…' : 'Try again'}</button></div>
        </div>
      )}

      {/* Polite and always present, so a result is announced when it arrives. */}
      <div className="computers-notice" role="status" aria-live="polite">
        {notice && (
          <div className={`gt-alert gt-alert--${notice.kind === 'error' ? 'danger' : 'success'}`}>
            {notice.kind === 'error' ? <FaExclamationCircle aria-hidden="true" /> : <FaCheckCircle aria-hidden="true" />}
            <div>{notice.text}</div>
          </div>
        )}
      </div>

      {usage && <StorageMeter usage={usage} />}

      {/* First thing to do with no computer; below the list once there is one (UI/UX). */}
      {agents.length === 0 && <AgentDownloadSection onVersion={setPublishedVersion} />}

      {agents.length === 0 ? (
        <div className="computer-card computer-empty">
          <FaDesktop className="computer-empty-icon" aria-hidden="true" />
          <h2>No computers paired yet</h2>
          <p>
            Install GameTracker Agent on a Windows PC, open its <strong>Settings</strong> tab and
            pair it with your GameTracker account. It shows up here once it has connected.
          </p>
        </div>
      ) : (
        <ul className="computer-list" role="list">
          {agents.map((agent) => (
            <ComputerCard
              key={agent.id}
              agent={agent}
              games={games.filter((g) => g.agentId === agent.id)}
              commands={commands.filter((c) => c.agentId === agent.id).slice(0, RECENT_COMMANDS)}
              nameOf={(key) => nameOf(agent.id, key)}
              pending={pending}
              onScan={() => send(agent, { kind: 'rescan' }, `scan-${agent.id}`, `${agent.name} will scan for games now.`)}
              onBackup={(g) => send(agent, { kind: 'backup', gameKey: g.gameKey }, `backup-${agent.id}-${g.gameKey}`, `${agent.name} will back up ${g.name} now.`)}
              onUnpair={() => setUnpairTarget(agent)}
              onCancel={(c, title) => cancel(agent, c, title)}
              focusRequest={focusCard && focusCard.agentId === agent.id ? focusCard : null}
              updateAvailable={isNewerVersion(publishedVersion, agent.agentVersion) ? publishedVersion : null}
            />
          ))}
        </ul>
      )}

      {agents.length > 0 && <AgentDownloadSection onVersion={setPublishedVersion} />}

      {unpairTarget && (
        <div className="user-modal-bg" role="alertdialog" aria-modal="true" aria-labelledby="unpair-title" aria-describedby="unpair-desc"
             tabIndex={-1} onKeyDown={onDialogKey}
             onClick={(e) => { if (e.target === e.currentTarget && !unpairing) setUnpairTarget(null) }}>
          <div className="user-modal-window" style={{ maxWidth: 440 }}>
            <h3 id="unpair-title" style={{ marginTop: 0 }}>Unpair {unpairTarget.name}?</h3>
            <p id="unpair-desc" style={{ color: 'var(--color-fg-muted)' }}>
              The computer&rsquo;s token is revoked: it stops reporting and backing up until it is
              paired again. Its backups stay on the server.
            </p>
            <div className="computer-dialog-actions">
              <button ref={cancelRef} className="icon-btn enhanced-icon-btn" aria-disabled={unpairing || undefined}
                      onClick={() => { if (!unpairing) setUnpairTarget(null) }}>Cancel</button>
              <button className="computer-btn computer-btn--danger" aria-disabled={unpairing || undefined} onClick={unpair}>
                {unpairing ? 'Unpairing…' : 'Unpair'}
              </button>
            </div>
          </div>
        </div>
      )}
    </div>
  )
}

function StorageMeter({ usage }) {
  const used = (usage.storedBytes || 0) + (usage.reservedBytes || 0)
  const quota = usage.quotaBytes || 0
  const pct = quota > 0 ? Math.min(100, Math.round((used / quota) * 100)) : 0
  return (
    <div className="computer-storage">
      <div className="computer-storage-label">
        <FaHdd aria-hidden="true" />
        <span>Save backups use <strong>{formatBytes(used)}</strong> of {formatBytes(quota)}</span>
        {pct >= 90 && <span className="computer-storage-warn">Almost full</span>}
      </div>
      <div className="computer-storage-bar" role="meter" aria-label="Backup storage used"
           aria-valuemin={0} aria-valuemax={100} aria-valuenow={pct} aria-valuetext={`${pct}%`}>
        <div className={`computer-storage-fill${pct >= 90 ? ' computer-storage-fill--full' : ''}`} style={{ width: `${pct}%` }} />
      </div>
    </div>
  )
}

// The pill is a link to the download card further down. Focus moves WITH the scroll, so a
// keyboard or screen-reader user lands on the card's heading, not back at the top.
function toDownload(e) {
  const heading = document.getElementById('agent-download-title')
  if (!heading) return
  e.preventDefault()
  heading.focus()
  heading.scrollIntoView?.({ block: 'start', behavior: 'smooth' })
}

function ComputerCard({ agent, games, commands, nameOf, pending, onScan, onBackup, onUnpair, onCancel, focusRequest, updateAvailable }) {
  const requestsHeading = useRef(null)
  const cardHeading = useRef(null)
  useEffect(() => {
    if (!focusRequest) return
    ;(requestsHeading.current || cardHeading.current)?.focus()
  }, [focusRequest])
  const seen = ago(agent.lastSeenAt)
  const summary = agent.summary || null
  const offlineReason = agent.online ? null
    : agent.lastSeenAt ? 'Offline: start GameTracker Agent on this computer.' : 'Not connected yet: open GameTracker Agent on this computer.'
  const scanKey = `scan-${agent.id}`
  const withSaves = games.filter((g) => g.hasSaves).length
  return (
    <li className={`computer-card${agent.online ? ' computer-card--online' : ''}`} aria-labelledby={`computer-${agent.id}`}>
      <div className="computer-head">
        <FaDesktop className="computer-icon" aria-hidden="true" />
        <div className="computer-title">
          <h2 id={`computer-${agent.id}`} ref={cardHeading} tabIndex={-1}>{agent.name}</h2>
          <div className="computer-sub">
            <span className={`computer-pill ${agent.online ? 'computer-pill--online' : 'computer-pill--offline'}`}>
              {agent.online ? 'Online' : 'Offline'}
            </span>
            <span>{seen ? `Last seen ${seen}` : 'Never connected'}</span>
            {agent.agentVersion && <span>Agent {agent.agentVersion}</span>}
            {updateAvailable && (
              <a className="computer-pill computer-pill--update" href="#agent-download-title" onClick={toDownload}>
                Update available: {updateAvailable}<span className="visually-hidden"> — download below</span>
              </a>
            )}
            {agent.ludusaviVersion && <span>Ludusavi {agent.ludusaviVersion}</span>}
          </div>
        </div>
        <div className="computer-actions">
          <button className="computer-btn" onClick={() => { if (agent.online && !pending[scanKey]) onScan() }}
                  aria-disabled={!agent.online || pending[scanKey] || undefined}
                  aria-describedby={offlineReason ? `computer-offline-${agent.id}` : undefined}>
            <FaSync aria-hidden="true" className={pending[scanKey] ? 'spin' : ''} /> {pending[scanKey] ? 'Sending…' : 'Scan now'}
          </button>
          <button className="computer-btn computer-btn--quiet" onClick={onUnpair}>
            <FaUnlink aria-hidden="true" /> Unpair…
          </button>
        </div>
      </div>
      {offlineReason && <p className="computer-offline" id={`computer-offline-${agent.id}`}>{offlineReason}</p>}

      {summary ? (
        <dl className="computer-counts">
          {COUNTS.map(([key, label]) => (
            <div key={key} className={`computer-count${(key === 'changed' || key === 'failed') && summary[key] > 0 ? ` computer-count--${key}` : ''}`}>
              <dt>{label}</dt>
              <dd>{Number.isInteger(summary[key]) ? summary[key] : '—'}</dd>
            </div>
          ))}
        </dl>
      ) : (
        <p className="computer-muted">No scan reported yet.</p>
      )}

      {commands.length > 0 && (
        <div className="computer-section">
          <h3 ref={requestsHeading} tabIndex={-1}>Recent requests</h3>
          <ul className="computer-commands" role="list">
            {commands.map((c) => {
              const title = commandTitle(c, nameOf(c.gameKey))
              // A started command (AG-5 startedAt) can no longer be cancelled: the server refuses it.
              const open = c.state === 'pending' || (c.state === 'claimed' && !c.startedAt)
              const busy = !!pending[`cancel-${c.id}`]
              return (
                <li key={c.id} className={`computer-command computer-command--${c.state}${c.errorCode === 'cancelled' ? ' computer-command--cancelled' : ''}`}>
                  <span className="computer-command-what">{title}</span>
                  <span className="computer-command-state">{commandStateText(c)}</span>
                  <time className="computer-muted" dateTime={c.createdAt}>{ago(c.createdAt)}</time>
                  {open ? (
                    <button className="computer-btn computer-btn--small computer-command-cancel"
                            onClick={() => { if (!busy) onCancel(c, title) }}
                            aria-disabled={busy || undefined}
                            aria-label={`Cancel: ${title}`}>
                      {busy ? 'Cancelling…' : 'Cancel'}
                    </button>
                  ) : <span />}
                </li>
              )
            })}
          </ul>
        </div>
      )}

      {games.length === 0 ? (
        <p className="computer-section computer-muted">Installed games: none reported yet.</p>
      ) : (
      <details className="computer-section computer-games">
        <summary>
          Installed games <span className="computer-muted">({games.length}, {withSaves} with saves)</span>
        </summary>
          <ul className="computer-game-list" role="list">
            {games.map((g) => {
              const key = `backup-${agent.id}-${g.gameKey}`
              const canBackUp = g.hasSaves && agent.online && !pending[key]
              return (
                <li key={g.gameKey} className="computer-game">
                  <span className="computer-game-name">{g.name}</span>
                  <span className="computer-muted">{SOURCE_LABEL[g.source] || g.source}</span>
                  <span className="computer-muted">{g.hasSaves ? formatBytes(g.saveBytes) : 'No saves found'}</span>
                  {g.libraryGameId ? <span className="computer-chip">In your library</span> : <span />}
                  {g.hasSaves ? (
                    <button className="computer-btn computer-btn--small"
                            onClick={() => { if (canBackUp) onBackup(g) }}
                            aria-disabled={!canBackUp || undefined}
                            aria-label={`Back up ${g.name}`}
                            aria-describedby={offlineReason ? `computer-offline-${agent.id}` : undefined}>
                      {pending[key] ? 'Sending…' : 'Back up'}
                    </button>
                  ) : <span />}
                </li>
              )
            })}
          </ul>
      </details>
      )}
    </li>
  )
}
