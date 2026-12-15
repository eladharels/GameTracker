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
import { useEffect, useId, useRef, useState } from 'react'
import { api, API_BASE } from './api'
import { errorText, formatBytes } from './agentText'
import { formatDateTimeReadable } from './dateUtils'

export default function RestorePanel({ backup, installedOn, onDone, onCancel }) {
  const [agents, setAgents] = useState(null)          // null loading, {failed} on error
  const [agentId, setAgentId] = useState(null)
  const [summary, setSummary] = useState(null)        // for agentId; {failed} on error
  const [password, setPassword] = useState('')
  const [sending, setSending] = useState(false)
  const [error, setError] = useState(null)
  const headingRef = useRef(null)
  const ids = useId()

  useEffect(() => { headingRef.current?.focus() }, [])

  useEffect(() => {
    let cancelled = false
    api.get(`${API_BASE}/user/me/agents`)
      .then((res) => {
        if (cancelled) return
        const list = Array.isArray(res.data?.agents) ? res.data.agents : null
        if (!list) { setAgents({ failed: true }); return }
        setAgents(list)
        // Where the game is installed and online first, then any online computer.
        const names = new Set(installedOn || [])
        const pick = list.find((a) => a.online && names.has(a.name)) || list.find((a) => a.online)
        setAgentId(pick ? pick.id : null)
      })
      .catch(() => { if (!cancelled) setAgents({ failed: true }) })
    return () => { cancelled = true }
  }, [installedOn])

  useEffect(() => {
    setSummary(null)
    if (!agentId) return
    let cancelled = false
    api.get(`${API_BASE}/user/me/agents/${agentId}/restore-summary`, { params: { backupId: backup.id } })
      .then((res) => { if (!cancelled) setSummary(res.data || { failed: true }) })
      .catch(() => { if (!cancelled) setSummary({ failed: true }) })
    return () => { cancelled = true }
  }, [agentId, backup.id])

  const list = Array.isArray(agents) ? agents : []
  const ready = summary && !summary.failed && summary.computer?.online
  const canSend = ready && password.length > 0 && !sending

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
    } finally {
      setSending(false)
    }
  }

  return (
    <form className="gdm-restore" onSubmit={send} aria-labelledby={`${ids}-h`}>
      <h4 id={`${ids}-h`} ref={headingRef} tabIndex={-1}>Restore this backup?</h4>

      {agents === null && <p className="stats-note">Loading your computers…</p>}
      {agents?.failed && <p className="gdm-saves-error">Couldn&rsquo;t load your computers.</p>}
      {Array.isArray(agents) && list.length === 0 && (
        <p className="stats-note">No paired computers. Pair one from GameTracker Agent first.</p>
      )}

      {list.length > 0 && (
        <fieldset className="gdm-restore-computers">
          <legend>Restore on</legend>
          {list.map((a) => (
            <label key={a.id} className={`gdm-restore-computer${a.online ? '' : ' gdm-restore-computer--offline'}`}>
              <input type="radio" name={`${ids}-pc`} value={a.id} checked={agentId === a.id}
                     disabled={!a.online || sending} onChange={() => setAgentId(a.id)} />
              <span>{a.name}</span>
              <span className="gdm-restore-state">{a.online ? 'Online' : 'Offline'}</span>
            </label>
          ))}
        </fieldset>
      )}
      {Array.isArray(agents) && list.length > 0 && !list.some((a) => a.online) && (
        <p className="stats-note">None of your computers is online. Start GameTracker Agent on one, then try again.</p>
      )}

      {agentId && summary === null && <p className="stats-note">Checking…</p>}
      {summary?.failed && <p className="gdm-saves-error">Couldn&rsquo;t check this restore. Try again.</p>}
      {summary && !summary.failed && (
        <div className="gdm-restore-summary">
          <p>
            <strong>{summary.backup.gameName}</strong>: the backup from{' '}
            <time dateTime={summary.backup.createdAt}>{formatDateTimeReadable(summary.backup.createdAt)}</time>
            {' '}({formatBytes(summary.backup.sizeBytes)}{summary.backup.madeOn ? `, made on ${summary.backup.madeOn}` : ''}),
            restored on <strong>{summary.computer.name}</strong>.
          </p>
          {!summary.installedOnComputer && (
            <p className="gdm-restore-warn">{summary.computer.name} hasn&rsquo;t reported this game as installed. The restore may fail.</p>
          )}
          <ul>
            {(summary.effects || []).map((line) => <li key={line}>{line}</li>)}
          </ul>
        </div>
      )}

      <label className="gdm-restore-password">
        <span>Your password</span>
        <input type="password" autoComplete="current-password" value={password}
               onChange={(e) => setPassword(e.target.value)} disabled={sending} />
      </label>

      <div role="alert">{error && <p className="gdm-saves-error">{error}</p>}</div>

      <div className="gdm-saves-confirm">
        <button type="submit" className="gdm-saves-btn gdm-saves-btn--danger" aria-disabled={!canSend || undefined}>
          {sending ? 'Sending…' : 'Restore'}
        </button>
        <button type="button" className="gdm-saves-btn" aria-disabled={sending || undefined}
                onClick={() => { if (!sending) onCancel() }}>Cancel</button>
      </div>
    </form>
  )
}
