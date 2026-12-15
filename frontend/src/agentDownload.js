// The Windows agent's installer and its version file (AG-6 part 2), served by the frontend's
// nginx like the APK (apkLink.js): two fixed paths, never through API_BASE. React-free, so the
// page and its test share it.
import { apkVersionKey } from './apkLink'

export const AGENT_INSTALLER_PATH = '/download/gametracker-agent.exe'
export const AGENT_VERSION_PATH = '/download/gametracker-agent.json'

// The same cache-buster as the APK's (MOB-46): Cloudflare tells browsers to keep a download
// for four hours, so the link names the published file's ETag and a new publish is a URL the
// browser has never cached.
export const agentVersionKey = apkVersionKey

export function agentInstallerHref(key) {
  return `${AGENT_INSTALLER_PATH}?v=${encodeURIComponent(key)}`
}

// "0.2.57" -> [0, 2, 57]; anything else -> null. The agent reports its own version on every
// heartbeat, and the publish job writes the installer's, both as dotted numbers.
function parts(v) {
  if (typeof v !== 'string' || !/^\d{1,9}(\.\d{1,9}){1,3}$/.test(v)) return null
  return v.split('.').map(Number)
}

// True only when BOTH versions read and the published one is newer: an unreadable version
// is never "out of date".
export function isNewerVersion(published, installed) {
  const a = parts(published)
  const b = parts(installed)
  if (!a || !b) return false
  for (let i = 0; i < Math.max(a.length, b.length); i++) {
    const d = (a[i] ?? 0) - (b[i] ?? 0)
    if (d !== 0) return d > 0
  }
  return false
}
