// Restore one backup onto one paired computer (ROADMAP AG-5, agent/PLAN.md R4 and R9).
//
// Inline inside the game dialog's "Save backups" section, under the backup it restores, the
// same way the Delete confirmation is: a second modal on top of the dialog would need its
// own focus trap inside the first.
//
// R9 (owner decision): nobody confirms a restore on the PC. THIS is the "are you sure?",
// and it shows what the SERVER says will happen (GET .../restore-summary), read from the same
// rows the restore will use, so it cannot describe a different backup or computer. R4: the
// password is asked here, in the same step, and re-checked by the server.
//
// Focus (FE-19): nothing focused is ever disabled while sending (the password goes readOnly),
// so Enter-to-send cannot drop focus to <body>; a refused send puts focus back in the field.
import { useEffect, useId, useRef, useState } from 'react'
import { api, API_BASE } from './api'
import { errorText, formatBytes } from './agentText'
import { formatDateTimeReadable } from './dateUtils'

export default function RestorePanel({ backup, installedOn, onDone, onCancel }) {
  const [agents, setAgents] = useState(null)          // null loading, {failed} on error
  const [agentsTry, setAgentsTry] = useState(0)
  const [agentId, setAgentId] = useState(null)
  const [summary, setSummary] = useState(null)        // for agentId; {failed} on error
  const [summaryTry, setSummaryTry] = useState(0)
  const [password, setPassword] = useState('')
  const [sending, setSending] = useState(false)
  const [error, setError] = useState(null)
  const headingRef = useRef(null)
  const passwordRef = useRef(null)
  const ids = useId()

  useEffect(() => { headingRef.current?.focus() }, [])

  useEffect(() => {
    let cancelled = false
    setAgents(null)
    api.get(`${API_BASE}/user/me/agents`)
      .then((res) => {
        if (cancelled) return
        const list = Array.isArray(res.data?.agents) ? res.data.agents : null
        if (!list) { setAgents({ failed: true }); return }
        setAgents(list)
        // Pre-select only an online computer the game is INSTALLED on. Anything else is an
        // explicit choice: restoring onto a computer without the game is the unusual case.
        const names = new Set(installedOn || [])
        const pick = list.find((a) => a.online && names.has(a.name))
        setAgentId(pick ? pick.id : null)
      })
      .catch(() => { if (!cancelled) setAgents({ failed: true }) })
    return () => { cancelled = true }
  }, [installedOn, agentsTry])

  useEffect(() => {
    setSummary(null)
    if (!agentId) return
    let cancelled = false
    api.get(`${API_BASE}/user/me/agents/${agentId}/restore-summary`, { params: { backupId: backup.id } })
      .then((res) => { if (!cancelled) setSummary(res.data || { failed: true }) })
      .catch(() => { if (!cancelled) setSummary({ failed: true }) })
    return () => { cancelled = true }
  }, [agentId, backup.id, summaryTry])

  const list = Array.isArray(agents) ? agents : []
  const anyOnline = list.some((a) => a.online)
  const ready = !!(summary && !summary.failed && summary.computer?.online)
  const canSend = ready && password.length > 0 && !sending
  const busy = agents === null || (!!agentId && summary === null)

  async function send(e) {
    e.preventDefault()
    if (!canSend) return
    setSending(true); setError(null)
    try {
      await api.post(`${API_BASE}/user/me/agents/${agentId}/commands`, { kind: 'restore', backupId: backup.id, password })
      setPassword('')
      onDone(`Restore sent to ${summary.computer.name}. It starts within a minute; follow it on the Computers page.`)
    } catch (err) {
      setPassword('')
      setError(errorText(err, 'Couldn’t send the restore. Try again.'))
      passwordRef.current?.focus()
    } finally {
      setSending(false)
    }
  }

  // Escape is "Cancel" here (the safe answer), not "close the whole game dialog".
  function onKeyDown(e) {
    if (e.key === 'Escape') {
      e.stopPropagation()
      if (!sending) onCancel()
    }
  }

  return (
    <form className="gdm-restore" onSubmit={send} onKeyDown={onKeyDown} aria-labelledby={`${ids}-h`} aria-busy={busy || undefined}>
      <h4 id={`${ids}-h`} ref={headingRef} tabIndex={-1}>Restore this backup?</h4>

      <div role="status" className="gdm-restore-status">
        {agents === null && <p className="stats-note">Loading your computers…</p>}
        {Array.isArray(agents) && list.length === 0 && (
          <p className="stats-note">No paired computers. Pair one from GameTracker Agent first.</p>
        )}
        {list.length > 0 && !anyOnline && (
          <p className="stats-note">None of your computers is online. Start GameTracker Agent on one, then try again.</p>
        )}
        {anyOnline && !agentId && <p className="stats-note">Choose the computer to restore on.</p>}
        {agentId && summary === null && <p className="stats-note">Checking…</p>}
      </div>

      {agents?.failed && (
        <p className="gdm-saves-error">
          Couldn&rsquo;t load your computers.{' '}
          <button type="button" className="gdm-saves-btn" onClick={() => { headingRef.current?.focus(); setAgentsTry((n) => n + 1) }}>Try again</button>
        </p>
      )}

      {list.length > 0 && (
        <fieldset className="gdm-restore-computers">
          <legend>Restore on</legend>
          {list.map((a) => (
            <label key={a.id} className={`gdm-restore-computer${a.online ? '' : ' gdm-restore-computer--offline'}`}>
              <input type="radio" name={`${ids}-pc`} value={a.id} checked={agentId === a.id}
                     disabled={!a.online} onChange={() => { if (!sending) setAgentId(a.id) }} />
              <span>{a.name}</span>
              <span className="gdm-restore-state">{a.online ? 'Online' : 'Offline'}</span>
            </label>
          ))}
        </fieldset>
      )}

      {summary?.failed && (
        <p className="gdm-saves-error">
          Couldn&rsquo;t check this restore.{' '}
          <button type="button" className="gdm-saves-btn" onClick={() => { headingRef.current?.focus(); setSummaryTry((n) => n + 1) }}>Try again</button>
        </p>
      )}
      {summary && !summary.failed && (
        <div className="gdm-restore-summary">
          <p>
            <strong>{summary.backup.gameName}</strong>: the backup from{' '}
            <time dateTime={summary.backup.createdAt}>{formatDateTimeReadable(summary.backup.createdAt)}</time>
            {' '}({formatBytes(summary.backup.sizeBytes)}{summary.backup.madeOn ? `, made on ${summary.backup.madeOn}` : ''}),
            restored on <strong>{summary.computer.name}</strong>.
          </p>
          <ul>
            {(summary.effects || []).map((line) => <li key={line}>{line}</li>)}
          </ul>
        </div>
      )}
      {/* Next to the summary it qualifies; a region that is always mounted, so the warning is
          announced when switching to a computer without the game. */}
      <div role="status" className="gdm-restore-status">
        {summary && !summary.failed && !summary.installedOnComputer && (
          <p className="gdm-restore-warn">{summary.computer.name} hasn&rsquo;t reported this game as installed. The restore may fail.</p>
        )}
      </div>

      {ready && (
        <label className="gdm-restore-password">
          <span>Your password</span>
          <input ref={passwordRef} className="ent-input" type="password" autoComplete="current-password" value={password}
                 onChange={(e) => setPassword(e.target.value)} readOnly={sending} />
        </label>
      )}

      <div role="alert">{error && <p className="gdm-saves-error">{error}</p>}</div>

      <div className="gdm-saves-confirm">
        {ready && (
          <button type="submit" className="gdm-saves-btn gdm-saves-btn--danger" aria-disabled={!canSend || undefined}>
            {sending ? 'Sending…' : `Restore on ${summary.computer.name}`}
          </button>
        )}
        <button type="button" className="gdm-saves-btn" aria-disabled={sending || undefined}
                onClick={() => { if (!sending) onCancel() }}>Cancel</button>
      </div>
    </form>
  )
}
