// Behaviour tests for the detail dialog's focus handling (FE-7). These replace the
// source-text shape pins that stood in for them in test/runtime.test.js (ROADMAP UP-20).
import { afterEach, describe, expect, it, vi } from 'vitest'
import { cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react'
import { useRef, useState } from 'react'
import GameDetailModal from './GameDetailModal'
import { api } from './api'

afterEach(cleanup)

const GAME = { game_id: 'igdb_1', game_name: 'Hades', status: 'playing', release_date: '2020-09-17' }

// A card that opens the dialog, and a list the dialog falls back to — the library's shape.
function Harness({ onRemoveCard }) {
  const [open, setOpen] = useState(null)
  const [cardShown, setCardShown] = useState(true)
  const listRef = useRef(null)
  return (
    <>
      <div ref={listRef} tabIndex={-1} role="region" aria-label="Your games">
        {cardShown && <button type="button" onClick={() => setOpen(GAME)}>Open Hades</button>}
      </div>
      <GameDetailModal
        game={open}
        onClose={() => setOpen(null)}
        onSetStatus={() => {}}
        onRemove={() => { setCardShown(false); onRemoveCard?.() }}
        fallbackFocusRef={listRef}
      />
    </>
  )
}

describe('GameDetailModal focus (FE-7)', () => {
  it('moves focus into the dialog on open', () => {
    render(<Harness />)
    const opener = screen.getByRole('button', { name: 'Open Hades' })
    opener.focus()
    fireEvent.click(opener)
    expect(screen.getByRole('dialog', { name: 'Hades' })).toBeTruthy()
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Close' }))
  })

  it('returns focus to the card that opened it on close', () => {
    render(<Harness />)
    const opener = screen.getByRole('button', { name: 'Open Hades' })
    opener.focus()
    fireEvent.click(opener)
    fireEvent.click(screen.getByRole('button', { name: 'Close' }))
    expect(screen.queryByRole('dialog')).toBeNull()
    expect(document.activeElement).toBe(opener)
  })

  it('falls back to the list when the opener is gone, never <body>', () => {
    render(<Harness />)
    const opener = screen.getByRole('button', { name: 'Open Hades' })
    opener.focus()
    fireEvent.click(opener)
    // The dialog's Remove unmounts the card and closes, as the library's does.
    fireEvent.click(screen.getByRole('button', { name: 'Remove' }))
    expect(screen.queryByRole('button', { name: 'Open Hades' })).toBeNull()
    expect(document.activeElement).toBe(screen.getByRole('region', { name: 'Your games' }))
  })

  it('closes on Escape', () => {
    render(<Harness />)
    fireEvent.click(screen.getByRole('button', { name: 'Open Hades' }))
    fireEvent.keyDown(document, { key: 'Escape' })
    expect(screen.queryByRole('dialog')).toBeNull()
  })

  it('keeps Tab inside the dialog', () => {
    render(<Harness />)
    fireEvent.click(screen.getByRole('button', { name: 'Open Hades' }))
    // The dialog's buttons are its only focusable elements; a real key event starts at
    // the focused element and bubbles to the dialog's handler.
    const buttons = within(screen.getByRole('dialog')).getAllByRole('button')
    // With one focusable element first === last and this test would pass with no trap.
    expect(buttons.length).toBeGreaterThan(1)
    const [first, last] = [buttons[0], buttons[buttons.length - 1]]
    last.focus()
    fireEvent.keyDown(last, { key: 'Tab' })
    expect(document.activeElement).toBe(first)
    fireEvent.keyDown(first, { key: 'Tab', shiftKey: true })
    expect(document.activeElement).toBe(last)
  })

  it('renders nothing when no game is open', () => {
    render(<GameDetailModal game={null} onClose={vi.fn()} />)
    expect(screen.queryByRole('dialog')).toBeNull()
  })
})

// AG-4: the dialog's save backups, for a LIBRARY game (showBackups).
describe('GameDetailModal save backups (AG-4)', () => {
  const BACKUPS = [
    { id: 9, gameKey: 'steam:1145360', gameName: 'Hades', sizeBytes: 3200000, sha256: 'a', agentName: 'ANN-DESKTOP',
      sourceRoot: null, trigger: 'manual', pinned: false, createdAt: '2026-12-14T10:00:00Z' },
  ]
  const open = (props) => render(
    <GameDetailModal game={GAME} onClose={() => {}} onSetStatus={() => {}} onRemove={() => {}} showBackups {...props} />)

  afterEach(() => vi.restoreAllMocks())

  it('lists the game\'s backups and where it is installed', async () => {
    const get = vi.spyOn(api, 'get').mockResolvedValue({ data: { backups: BACKUPS } })
    open({ installedOn: ['ANN-DESKTOP'] })
    expect(await screen.findByText(/3\.2 MB · ANN-DESKTOP · Backed up by you/)).toBeTruthy()
    expect(screen.getByText('Installed on ANN-DESKTOP')).toBeTruthy()
    expect(get).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/games\/igdb_1\/backups$/))
  })

  it('a failed load says so, never "no backups"', async () => {
    vi.spyOn(api, 'get').mockRejectedValue(new Error('down'))
    open({ installedOn: ['ANN-DESKTOP'] })
    expect(await screen.findByText(/Couldn.t load this game.s backups/)).toBeTruthy()
    expect(screen.queryByText(/No backups yet/)).toBeNull()
  })

  it('deletes only after a second, explicit answer; focus goes to Keep, then to the heading', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: { backups: BACKUPS } })
    const del = vi.spyOn(api, 'delete').mockResolvedValue({})
    open()
    fireEvent.click(await screen.findByRole('button', { name: /Delete the backup from/ }))
    expect(del).not.toHaveBeenCalled()
    expect(document.activeElement).toBe(screen.getByRole('button', { name: 'Keep' }))
    fireEvent.click(screen.getByRole('button', { name: 'Delete' }))
    await waitFor(() => expect(del).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/backups\/9$/)))
    await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('heading', { name: 'Save backups' })))
  })

  it('a search result (no showBackups) asks for nothing', () => {
    const get = vi.spyOn(api, 'get')
    render(<GameDetailModal game={GAME} onClose={() => {}} onSetStatus={() => {}} onRemove={() => {}} />)
    expect(get).not.toHaveBeenCalled()
    expect(screen.queryByText('Save backups')).toBeNull()
  })
})
