// The Computers page (ROADMAP AG-4): what it shows, what it may send, and what a failure
// looks like. The server decides everything; these pin that the page shows its answer and
// never offers an action on an offline computer.
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import ComputersPage from './ComputersPage'
import { api } from '../api'

const NOW = new Date().toISOString()
const AGENTS = [
  { id: 1, name: 'ANN-DESKTOP', online: true, lastSeenAt: NOW, agentVersion: '0.1.0', ludusaviVersion: '0.31.0',
    summary: { discovered: 11, withSaves: 8, changed: 2, neverBackedUp: 2, failed: 0 }, installedGames: 2 },
  { id: 2, name: 'OLD-LAPTOP', online: false, lastSeenAt: '2026-12-01T00:00:00Z', summary: null, installedGames: 1 },
]
const GAMES = [
  { agentId: 1, gameKey: 'steam:367520', name: 'Hollow Knight', source: 'steam', hasSaves: true, saveBytes: 1800000, libraryGameId: 'igdb_1', match: 'steam' },
  { agentId: 1, gameKey: 'epic:fn', name: 'Fortnite', source: 'epic', hasSaves: false, saveBytes: null, libraryGameId: null, match: null },
  { agentId: 2, gameKey: 'steam:1145360', name: 'Hades', source: 'steam', hasSaves: true, saveBytes: 3200000, libraryGameId: null, match: null },
]
const COMMANDS = [
  { id: 5, agentId: 1, kind: 'backup', gameKey: 'steam:367520', state: 'failed', errorCode: 'game_running', createdAt: NOW },
]

function serve(overrides = {}) {
  const answers = {
    '/user/me/agents': { agents: AGENTS },
    '/user/me/installed': { games: GAMES },
    '/user/me/commands': { commands: COMMANDS },
    '/user/me/backups': { backups: [], usage: { storedBytes: 1e9, reservedBytes: 0, quotaBytes: 5e9 } },
    ...overrides,
  }
  return vi.spyOn(api, 'get').mockImplementation(async (url) => {
    const key = Object.keys(answers).find((k) => url.endsWith(k))
    const answer = answers[key]
    if (answer instanceof Error) throw answer
    return { data: answer }
  })
}

beforeEach(() => {
  vi.spyOn(api, 'post').mockResolvedValue({ data: {} })
  vi.spyOn(api, 'delete').mockResolvedValue({})
  // The installer download (AG-6 part 2): not published unless a test says so.
  vi.spyOn(api, 'head').mockRejectedValue({ response: { status: 404 } })
})
afterEach(() => { cleanup(); vi.restoreAllMocks() })

const card = async (name) => (await screen.findByRole('heading', { name })).closest('li')

it('shows each computer, the server\'s online answer, the agent\'s counts and storage used', async () => {
  serve()
  render(<ComputersPage />)
  const desktop = within(await card('ANN-DESKTOP'))
  expect(desktop.getByText('Online')).toBeTruthy()
  expect(desktop.getByText('Games found').nextSibling.textContent).toBe('11')
  expect(desktop.getByText('Back up Hollow Knight')).toBeTruthy()          // the request, by the game's name
  expect(desktop.getByText('The game was running')).toBeTruthy()           // its failure, in words
  expect(within(await card('OLD-LAPTOP')).getByText('Offline')).toBeTruthy()
  expect(screen.getByText(/Save backups use/).textContent).toContain('1.0 GB')
  expect(screen.getByRole('meter', { name: 'Backup storage used' }).getAttribute('aria-valuenow')).toBe('20')
})

it('sends a scan to an online computer and says so', async () => {
  serve()
  render(<ComputersPage />)
  fireEvent.click(within(await card('ANN-DESKTOP')).getByRole('button', { name: 'Scan now' }))
  await waitFor(() => expect(api.post).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/agents\/1\/commands$/), { kind: 'rescan' }))
  expect(await screen.findByText('ANN-DESKTOP will scan for games now.')).toBeTruthy()
})

it('backs up one game by its key, and offers no backup for a game without saves', async () => {
  serve()
  render(<ComputersPage />)
  const desktop = within(await card('ANN-DESKTOP'))
  fireEvent.click(desktop.getByRole('button', { name: 'Back up Hollow Knight' }))
  await waitFor(() => expect(api.post).toHaveBeenCalledWith(expect.stringMatching(/\/agents\/1\/commands$/), { kind: 'backup', gameKey: 'steam:367520' }))
  expect(desktop.queryByRole('button', { name: 'Back up Fortnite' })).toBeNull()
})

it('never sends anything to an offline computer, and says why', async () => {
  serve()
  render(<ComputersPage />)
  const laptop = within(await card('OLD-LAPTOP'))
  const scan = laptop.getByRole('button', { name: 'Scan now' })
  expect(scan.getAttribute('aria-disabled')).toBe('true')
  fireEvent.click(scan)
  fireEvent.click(laptop.getByRole('button', { name: 'Back up Hades' }))
  expect(api.post).not.toHaveBeenCalled()
  expect(laptop.getByText(/Offline: start GameTracker Agent/)).toBeTruthy()
})

it('shows the server\'s refusal of a command', async () => {
  serve()
  api.post.mockRejectedValueOnce({ response: { status: 409, data: { error: 'this computer already has a command in progress' } } })
  render(<ComputersPage />)
  fireEvent.click(within(await card('ANN-DESKTOP')).getByRole('button', { name: 'Scan now' }))
  expect(await screen.findByText('this computer already has a command in progress')).toBeTruthy()
})

it('a failed load says so, and never reads as "no computers"', async () => {
  serve({ '/user/me/agents': new Error('down') })
  render(<ComputersPage />)
  expect(await screen.findByText(/Couldn.t load your computers/)).toBeTruthy()
  expect(screen.queryByText('No computers paired yet')).toBeNull()
})

it('with nothing paired, explains how to pair', async () => {
  serve({ '/user/me/agents': { agents: [] }, '/user/me/installed': { games: [] }, '/user/me/commands': { commands: [] } })
  render(<ComputersPage />)
  expect(await screen.findByText('No computers paired yet')).toBeTruthy()
})

it('unpairs only after the alertdialog, which opens on Cancel', async () => {
  serve()
  render(<ComputersPage />)
  fireEvent.click(within(await card('OLD-LAPTOP')).getByRole('button', { name: 'Unpair…' }))
  const dialog = screen.getByRole('alertdialog', { name: 'Unpair OLD-LAPTOP?' })
  expect(document.activeElement).toBe(within(dialog).getByRole('button', { name: 'Cancel' }))
  expect(api.delete).not.toHaveBeenCalled()
  fireEvent.click(within(dialog).getByRole('button', { name: 'Unpair' }))
  await waitFor(() => expect(api.delete).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/agents\/2$/)))
  expect(await screen.findByText('OLD-LAPTOP was unpaired. Its backups are still here.')).toBeTruthy()
})

it('a failed storage read hides only the meter, never the computers (UI/UX review)', async () => {
  serve({ '/user/me/backups': new Error('500') })
  render(<ComputersPage />)
  expect(await card('ANN-DESKTOP')).toBeTruthy()
  expect(screen.queryByRole('meter')).toBeNull()
  expect(screen.queryByText(/Couldn.t load your computers/)).toBeNull()
})

it('a nearly full quota is said in words, not only by the bar\'s colour', async () => {
  serve({ '/user/me/backups': { backups: [], usage: { storedBytes: 4.6e9, reservedBytes: 0, quotaBytes: 5e9 } } })
  render(<ComputersPage />)
  expect(await screen.findByText('Almost full')).toBeTruthy()
})

it('a computer that has reported no games says so without an empty list to open', async () => {
  serve({ '/user/me/installed': { games: GAMES.filter((g) => g.agentId === 1) } })
  render(<ComputersPage />)
  const laptop = within(await card('OLD-LAPTOP'))
  expect(laptop.getByText('Installed games: none reported yet.')).toBeTruthy()
  expect(laptop.queryByText(/with saves/)).toBeNull()
})

it('an open request can be cancelled; a finished one offers nothing (AG-2b follow-up)', async () => {
  const open = { id: 9, agentId: 1, kind: 'rescan', gameKey: null, state: 'claimed', errorCode: null, createdAt: NOW }
  serve({ '/user/me/commands': { commands: [open, ...COMMANDS] } })
  render(<ComputersPage />)
  const desktop = within(await card('ANN-DESKTOP'))
  const buttons = desktop.getAllByRole('button', { name: /^Cancel:/ })
  expect(buttons.map((b) => b.getAttribute('aria-label'))).toEqual(['Cancel: Scan for games'])   // the failed one has none
  fireEvent.click(buttons[0])
  await waitFor(() => expect(api.post).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/commands\/9\/cancel$/)))
  expect(await screen.findByText(/Cancelled: Scan for games\. ANN-DESKTOP may still finish it\./)).toBeTruthy()
  // Focus stays in the card, on its requests heading, never falls to <body> (FE-19).
  await waitFor(() => expect(document.activeElement).toBe(desktop.getByRole('heading', { name: 'Recent requests' })))
})

it('a cancelled request reads as muted, not as a failure; a deleted backup stays red', async () => {
  serve({ '/user/me/commands': { commands: [
    { id: 11, agentId: 1, kind: 'rescan', gameKey: null, state: 'failed', errorCode: 'cancelled', createdAt: NOW },
    { id: 12, agentId: 1, kind: 'rescan', gameKey: null, state: 'failed', errorCode: 'backup_deleted', createdAt: NOW },
  ] } })
  render(<ComputersPage />)
  const desktop = within(await card('ANN-DESKTOP'))
  const rows = desktop.getAllByRole('listitem').filter((li) => li.classList.contains('computer-command'))
  expect(rows.map((li) => li.classList.contains('computer-command--cancelled'))).toEqual([true, false])
})

it('a restore the computer has started offers no Cancel and says why (AG-5)', async () => {
  const started = { id: 13, agentId: 1, kind: 'restore', gameKey: 'steam:367520', backupId: 4, state: 'claimed',
    errorCode: null, createdAt: NOW, startedAt: NOW }
  const waiting = { id: 14, agentId: 2, kind: 'rescan', gameKey: null, state: 'claimed', errorCode: null, createdAt: NOW, startedAt: null }
  serve({ '/user/me/commands': { commands: [started, waiting] } })
  render(<ComputersPage />)
  const desktop = within(await card('ANN-DESKTOP'))
  expect(desktop.getByText('Running — can no longer be cancelled')).toBeTruthy()
  expect(desktop.queryAllByRole('button', { name: /^Cancel:/ })).toEqual([])
  const laptop = within(await card('OLD-LAPTOP'))
  expect(laptop.getByText('Running on the computer')).toBeTruthy()
  expect(laptop.getAllByRole('button', { name: /^Cancel:/ })).toHaveLength(1)
})

// AG-6 part 2: the Windows agent's installer, offered only when the server has one, linked
// by its ETag (MOB-46), with the one SmartScreen line; and a computer whose agent is older
// than the published one says so.
it('offers the Windows installer when it is published, and marks a computer whose agent is older', async () => {
  serve({ '/download/gametracker-agent.json': { version: '0.2.57', sha256: 'a'.repeat(64) } })
  const head = vi.spyOn(api, 'head').mockResolvedValue({ status: 200, headers: { etag: '"65f0-6b0bdb7a"' } })
  render(<ComputersPage />)
  const link = await screen.findByRole('link', { name: /Download for Windows/ })
  expect(link.getAttribute('href')).toBe('/download/gametracker-agent.exe?v=65f0-6b0bdb7a')
  expect(link.getAttribute('download')).toBe('gametracker-agent.exe')
  expect(head).toHaveBeenCalledWith('/download/gametracker-agent.exe', { headers: { 'Cache-Control': 'no-cache' } })
  expect(api.get).toHaveBeenCalledWith('/download/gametracker-agent.json', { headers: { 'Cache-Control': 'no-cache' } })
  expect(await screen.findByText('GameTracker Agent 0.2.57 is available.')).toBeTruthy()
  expect(screen.getByText(/More info/).closest('p').textContent).toMatch(/SmartScreen.*More info.*Run anyway/)
  // ANN-DESKTOP runs 0.1.0: older. OLD-LAPTOP reported no version: never "out of date".
  // The pill is a link to the download card, which sits BELOW the list once a computer is
  // paired, and following it moves focus there (UI/UX).
  const pill = within(await card('ANN-DESKTOP')).getByRole('link', { name: 'Update available: 0.2.57 — download below' })
  expect(pill.getAttribute('href')).toBe('#agent-download-title')
  expect(within(await card('OLD-LAPTOP')).queryByText(/Update available/)).toBeNull()
  const heading = screen.getByRole('heading', { name: 'Download the Windows agent' })
  const list = document.querySelector('.computer-list')
  expect(list.compareDocumentPosition(heading) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
  fireEvent.click(pill)
  expect(document.activeElement).toBe(heading)
})

it('puts the download card first while no computer is paired', async () => {
  serve({ '/user/me/agents': { agents: [] } })
  render(<ComputersPage />)
  const heading = await screen.findByRole('heading', { name: 'Download the Windows agent' })
  const empty = screen.getByRole('heading', { name: 'No computers paired yet' })
  expect(heading.compareDocumentPosition(empty) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy()
})

it('says the installer is not published yet on a 404, and offers no download', async () => {
  serve()
  render(<ComputersPage />)
  expect(await screen.findByText(/Windows agent hasn.t been published on this server yet/)).toBeTruthy()
  expect(screen.queryByRole('link', { name: /Download for Windows/ })).toBeNull()
  expect(within(await card('ANN-DESKTOP')).queryByText(/Update available/)).toBeNull()
})

it('does not claim "not published" when the installer check itself failed', async () => {
  serve()
  vi.spyOn(api, 'head').mockRejectedValue(new Error('Network Error'))
  render(<ComputersPage />)
  expect(await screen.findByText(/Couldn.t check whether the installer is available/)).toBeTruthy()
  const fallback = screen.getByRole('link', { name: /Try the download anyway/ })
  expect(fallback.getAttribute('href')).toMatch(/^\/download\/gametracker-agent\.exe\?v=\d+$/)
  expect(fallback.hasAttribute('download')).toBe(false)
})
