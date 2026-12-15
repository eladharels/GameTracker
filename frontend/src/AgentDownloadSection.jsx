import { useEffect, useState } from 'react'
import { FaDownload, FaExclamationCircle, FaSync, FaWindows } from 'react-icons/fa'
import { api } from './api'
import { AGENT_INSTALLER_PATH, AGENT_VERSION_PATH, agentInstallerHref, agentVersionKey } from './agentDownload'

// Computers -> "Download the Windows agent" (AG-6 part 2). The same three states as My
// Account's Android App (MobileAppSection): a HEAD on the fixed installer path tells
// "published" (200) from "not yet" (404, until the first build on main) from "could not
// check" (anything else), so the page never offers a download that would save a 404 page as
// an .exe. The version file is read for the version only; it decides nothing here.
// `onVersion` hands the published version to the page, for each computer's "update available".
export default function AgentDownloadSection({ onVersion }) {
  // 'checking' | 'available' | 'missing' | 'error'
  const [state, setState] = useState('checking')
  const [loadedAt] = useState(() => String(Date.now()))
  const [key, setKey] = useState(null)
  const [version, setVersion] = useState(null)

  useEffect(() => {
    let live = true
    // No cached answer: a stale 200 would carry an OLD ETag into the link (MOB-46).
    const fresh = { headers: { 'Cache-Control': 'no-cache' } }
    api.head(AGENT_INSTALLER_PATH, fresh)
      .then((res) => {
        if (!live) return
        setKey(agentVersionKey(res.headers))
        setState('available')
      })
      .catch((err) => {
        if (!live) return
        setState(err?.response?.status === 404 ? 'missing' : 'error')
      })
    api.get(AGENT_VERSION_PATH, fresh)
      .then((res) => {
        const v = res?.data?.version
        if (!live || typeof v !== 'string' || !/^\d{1,9}(\.\d{1,9}){1,3}$/.test(v)) return
        setVersion(v)
        onVersion?.(v)
      })
      .catch(() => { /* no version: no "update available", nothing else changes */ })
    return () => { live = false }
  }, [onVersion])

  return (
    <section className="computer-storage agent-download" aria-labelledby="agent-download-title">
      <div className="agent-download-head">
        <FaWindows className="agent-download-icon" aria-hidden="true" />
        <div>
          <h2 id="agent-download-title" className="agent-download-title" tabIndex={-1}>Download the Windows agent</h2>
          <p className="agent-download-desc">
            Installs for your Windows user only, without administrator rights. To update, download it
            again and run it: your pairing and settings are kept.
          </p>
        </div>
      </div>

      <p className={`mobile-app-status${state === 'error' ? ' mobile-app-status--error' : ''}`} role="status">
        {state === 'checking' && <><FaSync className="ent-spin" aria-hidden="true" /> Checking for the installer…</>}
        {state === 'available' && (version ? `GameTracker Agent ${version} is available.` : 'GameTracker Agent is available.')}
        {state === 'missing' && 'The Windows agent hasn’t been published on this server yet. Check back later.'}
        {state === 'error' && <><FaExclamationCircle aria-hidden="true" /> Couldn&apos;t check whether the installer is available.</>}
      </p>

      {state === 'error' && (
        // No `download`: this state covers 5xx and proxy errors, which would be saved as the .exe.
        <p className="mobile-app-fallback">
          <a className="mobile-app-inline-link" href={agentInstallerHref(loadedAt)}>Try the download anyway</a>
        </p>
      )}

      {state === 'available' && (
        <>
          <div className="mobile-app-actions">
            <a className="ent-save-btn mobile-app-download" href={agentInstallerHref(key ?? loadedAt)} download="gametracker-agent.exe">
              <FaDownload aria-hidden="true" /> Download for Windows
            </a>
          </div>
          <p className="mobile-app-note">
            The installer is not code-signed, so Windows SmartScreen may stop it the first time: choose
            {' '}<strong>More info</strong>, then <strong>Run anyway</strong>.
          </p>
        </>
      )}
    </section>
  )
}
