// An account's save-backup quota (ROADMAP AG-6), from User Management. The server holds
// the rules (services/saves.js: 0 to 1000 GB, null = the default, lowering deletes
// nothing); this dialog reads the account's usage and quota and writes one number.
import { useEffect, useRef, useState } from 'react'
import { FaExclamationCircle } from 'react-icons/fa'
import { api, API_BASE } from './api'
import { useDialogFocus } from './useDialogFocus'
import { formatBytes } from './agentText'
import { userApiError } from './userApiError'

// Decimal, like formatBytes and the server's quota (services/saves.js).
const GB = 1000 ** 3
const MAX_GB = 1000

// "5", "0.5": what the field shows for a quota. One decimal is all the field takes.
const toGb = (bytes) => String(Math.round((bytes / GB) * 10) / 10)

export default function SaveQuotaDialog({ target, onClose, onSaved }) {
  const [quota, setQuota] = useState(null)        // the server's view, or { failed: true }
  const [value, setValue] = useState('')
  const [error, setError] = useState('')
  const [saving, setSaving] = useState(false)
  const [attempt, setAttempt] = useState(0)
  const dialogRef = useRef(null)
  const inputRef = useRef(null)
  const headingRef = useRef(null)
  const { onKeyDown } = useDialogFocus(true, { dialogRef, onEscape: () => { if (!saving) onClose() } })

  useEffect(() => {
    let cancelled = false
    setQuota(null)
    api.get(`${API_BASE}/users/${target.id}/save-quota`)
      .then((res) => {
        if (cancelled) return
        const d = res.data
        if (!d || typeof d.quotaBytes !== 'number') { setQuota({ failed: true }); return }
        setQuota(d)
        setValue(toGb(d.quotaBytes))
      })
      .catch(() => { if (!cancelled) setQuota({ failed: true }) })
    return () => { cancelled = true }
  }, [target.id, attempt])

  // Into the field once it exists; it is not there while the quota loads.
  const ready = quota && !quota.failed
  useEffect(() => { if (ready) inputRef.current?.focus() }, [ready])

  async function save(quotaBytes) {
    if (saving) return
    setSaving(true); setError('')
    try {
      const res = await api.put(`${API_BASE}/users/${target.id}/save-quota`, { quotaBytes })
      onSaved(target, res.data)
    } catch (err) {
      setError(userApiError(err, 'Couldn\u2019t save the quota. Try again.'))
      setSaving(false)
      inputRef.current?.focus()
    }
  }

  function submit(e) {
    e.preventDefault()
    const text = value.trim()
    const gb = Number(text)
    if (!/^\d+(\.\d)?$/.test(text) || gb > MAX_GB) {
      setError(`Enter a number of GB from 0 to ${MAX_GB}, with at most one decimal.`)
      inputRef.current?.focus()
      return
    }
    save(Math.round(gb * GB))
  }

  return (
    <div className="user-modal-bg" ref={dialogRef} tabIndex={-1} aria-modal="true" role="dialog"
         aria-labelledby="quota-dialog-title" onKeyDown={onKeyDown}
         onClick={(e) => { if (e.target === dialogRef.current && !saving) onClose() }}>
      <div className="user-modal-window" style={{ maxWidth: 420 }}>
        <button className="user-modal-close" aria-label="Close" aria-disabled={saving || undefined}
                onClick={() => { if (!saving) onClose() }}>&times;</button>
        {/* The account on its own line: the one thing to check before changing a quota, and
            a long directory name must never run under the close button. */}
        <h3 id="quota-dialog-title" className="quota-title" ref={headingRef} tabIndex={-1}>
          Backup storage <span className="quota-user">{target.username}</span>
        </h3>
        {quota === null && <p className="quota-note" role="status">Loading…</p>}
        {quota?.failed && (
          <div className="gt-alert gt-alert--danger" role="alert">
            <FaExclamationCircle aria-hidden="true" />
            <div>
              Couldn&rsquo;t load this account&rsquo;s storage.{' '}
              <button type="button" className="icon-btn enhanced-icon-btn quota-retry"
                      onClick={() => { headingRef.current?.focus(); setAttempt((n) => n + 1) }}>Try again</button>
            </div>
          </div>
        )}
        {ready && (
          <form onSubmit={submit} noValidate>
            <p className="quota-note">
              Uses <strong>{formatBytes(quota.storedBytes + quota.reservedBytes)}</strong> of {formatBytes(quota.quotaBytes)}
              {quota.custom ? '' : ' (the default)'}.
            </p>
            {quota.storedBytes + quota.reservedBytes > quota.quotaBytes && (
              <p className="quota-over"><FaExclamationCircle aria-hidden="true" /> Over the quota: new backups and restores are refused.</p>
            )}
            <div className="user-form-group" style={{ flexDirection: 'column' }}>
              <label htmlFor="quota-gb-input" style={{ fontWeight: 600, marginBottom: '0.35rem' }}>Quota in GB</label>
              <input id="quota-gb-input" ref={inputRef} className="ent-input" inputMode="decimal" autoComplete="off"
                     value={value} readOnly={saving}
                     onChange={(e) => { setValue(e.target.value); if (error) setError('') }}
                     aria-invalid={error ? true : undefined}
                     aria-describedby={`quota-help${error ? ' quota-error' : ''}`} />
              <p id="quota-help" className="quota-note quota-help">
                Lowering it deletes nothing: new backups, and restores (each takes a safety backup
                first), are refused until the account is under it again. 0 allows no backups.
              </p>
            </div>
            {error && <div id="quota-error" className="gt-alert gt-alert--danger" role="alert"><FaExclamationCircle aria-hidden="true" /><div>{error}</div></div>}
            <div className="quota-actions">
              {quota.custom && (
                <button type="button" className="icon-btn enhanced-icon-btn quota-default-btn" aria-disabled={saving || undefined}
                        title={`Use the default, ${formatBytes(quota.defaultQuotaBytes)}`}
                        onClick={() => save(null)}>Use default</button>
              )}
              <button type="button" className="icon-btn enhanced-icon-btn quota-btn" aria-disabled={saving || undefined}
                      onClick={() => { if (!saving) onClose() }}>Cancel</button>
              <button type="submit" className="create-user-btn enhanced-btn quota-btn" aria-disabled={saving || undefined}>
                {saving ? 'Saving…' : 'Save'}
              </button>
            </div>
          </form>
        )}
      </div>
    </div>
  )
}
