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

  // AG-5: the inline restore panel is the ONLY "are you sure?" (R9) and asks the password (R4).
  describe('restore (AG-5)', () => {
    const AGENTS = [
      { id: 3, name: 'OFFICE-PC', online: true },
      { id: 4, name: 'ANN-DESKTOP', online: true },
      { id: 5, name: 'LAPTOP', online: false },
    ]
    const SUMMARY = {
      computer: { id: 4, name: 'ANN-DESKTOP', online: true },
      backup: { id: 9, gameKey: 'steam:1145360', gameName: 'Hades', sizeBytes: 3200000, madeOn: 'ANN-DESKTOP', createdAt: '2026-12-14T10:00:00Z' },
      installedOnComputer: true,
      effects: ['Hades saves on ANN-DESKTOP are replaced by this backup.', 'A safety backup is taken first.'],
    }
    function routes(over = {}) {
      return vi.spyOn(api, 'get').mockImplementation((url, cfg) => {
        if (/\/games\/igdb_1\/backups$/.test(url)) return Promise.resolve({ data: { backups: BACKUPS } })
        if (/\/user\/me\/agents$/.test(url)) return over.agents ? over.agents() : Promise.resolve({ data: { agents: AGENTS } })
        if (/\/restore-summary$/.test(url)) return over.summary ? over.summary(url, cfg) : Promise.resolve({ data: SUMMARY })
        return Promise.reject(new Error(`unexpected ${url}`))
      })
    }

    it('picks the online computer the game is installed on, shows the server summary, needs the password', async () => {
      const get = routes()
      const post = vi.spyOn(api, 'post').mockResolvedValue({ status: 201, data: {} })
      open({ installedOn: ['ANN-DESKTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      const heading = await screen.findByRole('heading', { name: 'Restore this backup?' })
      expect(document.activeElement).toBe(heading)
      expect(await screen.findByText('A safety backup is taken first.')).toBeTruthy()
      expect(get).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/agents\/4\/restore-summary$/), { params: { backupId: 9 } })
      expect(screen.getByRole('radio', { name: /ANN-DESKTOP/ }).checked).toBe(true)
      expect(screen.getByRole('radio', { name: /LAPTOP/ }).disabled).toBe(true)

      const restore = screen.getByRole('button', { name: 'Restore on ANN-DESKTOP' })
      expect(restore.getAttribute('aria-disabled')).toBe('true')
      fireEvent.click(restore)
      expect(post).not.toHaveBeenCalled()

      fireEvent.change(screen.getByLabelText('Your password'), { target: { value: 'hunter2' } })
      fireEvent.click(screen.getByRole('button', { name: 'Restore on ANN-DESKTOP' }))
      await waitFor(() => expect(post).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/agents\/4\/commands$/),
        { kind: 'restore', backupId: 9, password: 'hunter2' }))
      expect(await screen.findByText(/Restore sent to ANN-DESKTOP/)).toBeTruthy()
      // Back to the row's own Restore… button: the opener (FE-19).
      await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: /Restore the backup from/ })))
      expect(screen.queryByLabelText('Your password')).toBeNull()
    })

    it('switching computer re-asks the server; a game not installed there is warned about', async () => {
      routes({ summary: (url) => Promise.resolve({ data: /agents\/3\// .test(url)
        ? { ...SUMMARY, computer: { id: 3, name: 'OFFICE-PC', online: true }, installedOnComputer: false }
        : SUMMARY }) })
      open({ installedOn: ['ANN-DESKTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      await screen.findByText('A safety backup is taken first.')
      expect(screen.queryByText(/hasn.t reported this game as installed/)).toBeNull()
      fireEvent.click(screen.getByRole('radio', { name: /OFFICE-PC/ }))
      expect(await screen.findByText(/OFFICE-PC hasn.t reported this game as installed/)).toBeTruthy()
    })

    it('a refused restore shows the server\'s reason and clears the password', async () => {
      routes()
      vi.spyOn(api, 'post').mockRejectedValue({ response: { status: 403, data: { error: 'Incorrect password' } } })
      open({ installedOn: ['ANN-DESKTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      await screen.findByText('A safety backup is taken first.')
      const field = screen.getByLabelText('Your password')
      fireEvent.change(field, { target: { value: 'nope' } })
      field.focus()
      fireEvent.submit(field.closest('form'))   // Enter in the field
      // Focus never drops to <body> while sending (the field goes readOnly, not disabled).
      expect(document.activeElement).toBe(field)
      expect(await screen.findByText('Incorrect password')).toBeTruthy()
      expect(field.value).toBe('')
      expect(document.activeElement).toBe(field)
    })

    it('with every computer offline nothing can be sent, and it says why', async () => {
      routes({ agents: () => Promise.resolve({ data: { agents: AGENTS.map((a) => ({ ...a, online: false })) } }) })
      const get = vi.spyOn(api, 'get')
      open()
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      expect(await screen.findByText(/None of your computers is online/)).toBeTruthy()
      expect(get.mock.calls.some(([u]) => /restore-summary/.test(u))).toBe(false)
      // Nothing can be sent, so nothing asks for a password.
      expect(screen.queryByLabelText('Your password')).toBeNull()
      expect(screen.queryByRole('button', { name: /^Restore on/ })).toBeNull()
    })

    it('Cancel closes the panel and returns focus to the section heading', async () => {
      routes()
      const post = vi.spyOn(api, 'post')
      open({ installedOn: ['ANN-DESKTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      await screen.findByText('A safety backup is taken first.')
      fireEvent.click(within(screen.getByRole('form', { name: 'Restore this backup?' })).getByRole('button', { name: 'Cancel' }))
      expect(screen.queryByRole('heading', { name: 'Restore this backup?' })).toBeNull()
      await waitFor(() => expect(document.activeElement).toBe(screen.getByRole('button', { name: /Restore the backup from/ })))
      expect(post).not.toHaveBeenCalled()
    })

    it('Escape cancels the panel only, never the whole dialog', async () => {
      routes()
      const onClose = vi.fn()
      open({ installedOn: ['ANN-DESKTOP'], onClose })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      await screen.findByText('A safety backup is taken first.')
      fireEvent.keyDown(screen.getByLabelText('Your password'), { key: 'Escape' })
      expect(screen.queryByRole('heading', { name: 'Restore this backup?' })).toBeNull()
      expect(onClose).not.toHaveBeenCalled()
    })

    it('with the game installed on no online computer, nothing is pre-selected', async () => {
      const get = routes()
      open({ installedOn: ['LAPTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      expect(await screen.findByText('Choose the computer to restore on.')).toBeTruthy()
      expect(screen.getAllByRole('radio').some((r) => r.checked)).toBe(false)
      expect(get.mock.calls.some(([u]) => /restore-summary/.test(u))).toBe(false)
    })

    it('a failed summary can be retried in place', async () => {
      let calls = 0
      routes({ summary: () => (++calls === 1 ? Promise.reject(new Error('down')) : Promise.resolve({ data: SUMMARY })) })
      open({ installedOn: ['ANN-DESKTOP'] })
      fireEvent.click(await screen.findByRole('button', { name: /Restore the backup from/ }))
      const retry = await screen.findByRole('button', { name: 'Try again' })
      retry.focus()
      fireEvent.click(retry)
      // The button is gone at once; focus goes to the panel heading, never <body> (FE-19).
      expect(document.activeElement).toBe(screen.getByRole('heading', { name: 'Restore this backup?' }))
      expect(await screen.findByText('A safety backup is taken first.')).toBeTruthy()
      expect(document.activeElement).not.toBe(document.body)
    })
  })

  it('pins and unpins a backup in place; focus stays on the toggle (AG-6)', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: { backups: BACKUPS } })
    const put = vi.spyOn(api, 'put').mockImplementation(async (url, body) => ({ data: { ...BACKUPS[0], pinned: body.pinned } }))
    open()
    expect(await screen.findByText(/newest 10 backups of a game/)).toBeTruthy()
    const pin = screen.getByRole('button', { name: /Pin the backup from/ })
    expect(pin.getAttribute('aria-pressed')).toBe('false')
    pin.focus()
    fireEvent.click(pin)
    await waitFor(() => expect(pin.getAttribute('aria-pressed')).toBe('true'))
    expect(put).toHaveBeenCalledWith(expect.stringMatching(/\/user\/me\/backups\/9\/pin$/), { pinned: true })
    expect(pin.textContent.trim()).toBe('Pin')
    expect(screen.getByText('Pinned')).toBeTruthy()
    expect(document.activeElement).toBe(pin)
    fireEvent.click(pin)
    await waitFor(() => expect(pin.getAttribute('aria-pressed')).toBe('false'))
    expect(put).toHaveBeenLastCalledWith(expect.stringMatching(/\/pin$/), { pinned: false })
  })

  it('a failed pin says so and leaves the state as it was (AG-6)', async () => {
    vi.spyOn(api, 'get').mockResolvedValue({ data: { backups: BACKUPS } })
    vi.spyOn(api, 'put').mockRejectedValue(new Error('down'))
    open()
    const pin = await screen.findByRole('button', { name: /Pin the backup from/ })
    fireEvent.click(pin)
    expect(await screen.findByText(/Couldn.t pin that backup/)).toBeTruthy()
    expect(pin.getAttribute('aria-pressed')).toBe('false')
  })

  it('a search result (no showBackups) asks for nothing', () => {
    const get = vi.spyOn(api, 'get')
    render(<GameDetailModal game={GAME} onClose={() => {}} onSetStatus={() => {}} onRemove={() => {}} />)
    expect(get).not.toHaveBeenCalled()
    expect(screen.queryByText('Save backups')).toBeNull()
  })
})
