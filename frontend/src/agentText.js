// The words the web app uses for the Windows agent (ROADMAP AG-4): the Computers page,
// the library's "installed" badges and the detail dialog's backups all say the same thing.
// React-free and DOM-free, so a test can import it on its own.

const UNITS = ['B', 'KB', 'MB', 'GB', 'TB']

// 1.8 MB, not 1800000. Powers of 1000, as Windows Explorer's neighbours (and the agent
// window, services/saves.js's quota text) do.
export function formatBytes(n) {
  if (typeof n !== 'number' || !Number.isFinite(n) || n < 0) return '–'
  let v = n
  let i = 0
  while (v >= 1000 && i < UNITS.length - 1) { v /= 1000; i++ }
  return `${i === 0 ? v : v.toFixed(v >= 100 ? 0 : 1)} ${UNITS[i]}`
}

// "just now", "5 min ago", "3 h ago", "2 days ago". The agent window says the same.
export function ago(iso, now = Date.now()) {
  if (!iso) return null
  const t = Date.parse(iso)
  if (Number.isNaN(t)) return null
  const s = Math.max(0, Math.round((now - t) / 1000))
  if (s < 60) return 'just now'
  const m = Math.round(s / 60)
  if (m < 90) return `${m} min ago`
  const h = Math.round(m / 60)
  if (h < 36) return `${h} h ago`
  const d = Math.round(h / 24)
  return `${d} day${d === 1 ? '' : 's'} ago`
}

export const SOURCE_LABEL = {
  steam: 'Steam', epic: 'Epic', gog: 'GOG', ea: 'EA', ubisoft: 'Ubisoft', folder: 'Folder', custom: 'Custom',
}

const KIND_LABEL = { backup: 'Back up', rescan: 'Scan', restore: 'Restore' }

// A command's failure, in words the owner can act on. errorCode is from the server's
// closed set (services/commands.js#ERROR_CODES), or one of the server's own reasons
// (SERVER_ERROR_CODES: the two time limits, a cancel, a deleted backup).
const FAILURE = {
  expired: 'The computer did not pick it up in time',
  cancelled: 'Cancelled',
  backup_deleted: 'Cancelled: the backup was deleted',
  timeout: 'The computer did not answer',
  busy: 'The computer was busy with another backup',
  game_running: 'The game was running',
  unknown_game: 'The computer no longer has this game',
  ludusavi_missing: 'Ludusavi is missing on the computer',
  backup_failed: 'The backup failed',
  download_failed: 'The download failed',
  hash_mismatch: 'The backup did not match its checksum',
  unsafe_archive: 'The backup was refused as unsafe',
  restore_failed: 'The restore failed',
  other: 'Something went wrong on the computer',
}

export function commandStateText(command) {
  switch (command?.state) {
    case 'pending': return 'Waiting for the computer'
    // startedAt (AG-5): the computer has begun; past that point it cannot be cancelled.
    case 'claimed': return command.startedAt ? 'Running \u2014 can no longer be cancelled' : 'Running on the computer'
    case 'succeeded': return 'Done'
    case 'failed': return FAILURE[command.errorCode] || FAILURE.other
    default: return ''
  }
}

// "Back up Hollow Knight". The game's name comes from the computer's own list when it
// still has the game, else the raw key, which is better than nothing.
export function commandTitle(command, gameName) {
  const what = KIND_LABEL[command?.kind] || command?.kind || ''
  if (command?.kind === 'rescan') return 'Scan for games'
  const game = gameName || command?.gameKey
  return game ? `${what} ${game}` : what
}

// The message a refused request carries: the server's {error}, else a plain fallback.
export function errorText(err, fallback) {
  const msg = err?.response?.data?.error
  return typeof msg === 'string' && msg ? msg : fallback
}
