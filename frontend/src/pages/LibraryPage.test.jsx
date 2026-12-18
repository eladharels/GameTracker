// FE-1, FE-5 and FE-6 as BEHAVIOUR (FE-10 retires the source-text pins in
// test/runtime.test.js that read these fixes' shape out of App.jsx).
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import LibraryPage from './LibraryPage'
import { api } from '../api'
import { ToastProvider } from '../contexts/ToastContext'
import { ROUTER_PROPS } from '../routerConfig'

const deferred = () => { let resolve, reject; const p = new Promise((a, b) => { resolve = a; reject = b }); return { p, resolve, reject } }
const row = (id, name, status, extra = {}) => ({
  game_id: id, game_name: name, cover_url: null, release_date: '2020-01-01', status, ...extra,
})

let library, posts, puts, postAnswer
beforeEach(() => {
  library = [row('igdb_1', 'Alpha', 'wishlist'), row('igdb_2', 'Bravo', 'wishlist')]
  posts = []
  puts = []
  postAnswer = () => Promise.resolve({ data: { success: true } })
  vi.spyOn(api, 'get').mockImplementation((url) => {
    if (/\/user\/alice\/games\?t=/.test(url)) return Promise.resolve({ data: library })
    return Promise.resolve({ data: [] })   // stats, history, anything else
  })
  vi.spyOn(api, 'post').mockImplementation((url, body) => { posts.push({ url, body }); return postAnswer(url, body) })
  vi.spyOn(api, 'put').mockImplementation((url, body) => { puts.push({ url, body }); return Promise.resolve({ data: {} }) })
})
afterEach(() => { cleanup(); vi.restoreAllMocks() })

const flush = () => act(async () => { await new Promise((r) => setTimeout(r, 0)) })
async function renderLibrary() {
  render(
    <MemoryRouter {...ROUTER_PROPS}>
      <ToastProvider><LibraryPage user={{ username: 'alice' }} /></ToastProvider>
    </MemoryRouter>,
  )
  await flush()
}
const crackPosts = () => posts.filter((p) => p.url.includes('crackrelease-status'))
const toggleCrack = () => act(async () => {
  fireEvent.click(screen.getByRole('button', { name: /crack status/i }))
})
const statusOf = (name) => screen.getByRole('combobox', { name: `Status for ${name}` })
const setStatus = (name, value) => act(async () => { fireEvent.change(statusOf(name), { target: { value } }) })

describe('crack-status checks (FE-1, SEC-15)', () => {
  it('sends ONE request per game however often the page re-renders or the toggle flips', async () => {
    const pending = []
    postAnswer = (url) => { if (url.includes('crackrelease')) { const d = deferred(); pending.push(d); return d.p } return Promise.resolve({ data: {} }) }
    await renderLibrary()
    await toggleCrack()
    expect(crackPosts()).toHaveLength(2)
    // Re-render repeatedly while both are in flight: switch views, flip the toggle.
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'List view' })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Grid view' })) })
    await toggleCrack()
    await toggleCrack()
    expect(crackPosts()).toHaveLength(2)
    await act(async () => { pending.forEach((d) => d.resolve({ data: { status: 'cracked' } })) })
    await flush()
    await toggleCrack()
    await toggleCrack()
    expect(crackPosts()).toHaveLength(2)   // answered: nothing left to ask
  })

  it('a 429 is "not now": nothing is re-sent before Retry-After has passed', async () => {
    postAnswer = (url) => url.includes('crackrelease')
      ? Promise.reject({ response: { status: 429, headers: { 'retry-after': '120' } } })
      : Promise.resolve({ data: {} })
    await renderLibrary()
    await toggleCrack()
    await flush()
    expect(crackPosts()).toHaveLength(2)
    await toggleCrack()
    await toggleCrack()
    await flush()
    expect(crackPosts()).toHaveLength(2)
  })
})

describe('a failed status change rolls back only itself (FE-5)', () => {
  it("one game's failure does not undo another game's change made meanwhile", async () => {
    const alphaWrite = deferred()
    postAnswer = (url, body) => (body?.gameId === 'igdb_1' ? alphaWrite.p : Promise.resolve({ data: {} }))
    await renderLibrary()
    await setStatus('Alpha', 'playing')
    await setStatus('Bravo', 'done')
    await flush()
    await act(async () => { alphaWrite.reject(new Error('500')) })
    await flush()
    expect(statusOf('Alpha').value).toBe('wishlist')   // its own change, rolled back
    expect(statusOf('Bravo').value).toBe('done')       // not a whole-library snapshot restore
  })

  it('a late failure does not undo a NEWER change to the same game', async () => {
    const first = deferred()
    let n = 0
    postAnswer = (url, body) => (body?.gameId === 'igdb_1' && ++n === 1 ? first.p : Promise.resolve({ data: {} }))
    await renderLibrary()
    await setStatus('Alpha', 'playing')   // request 1, slow
    await setStatus('Alpha', 'done')      // request 2, succeeds
    await flush()
    await act(async () => { first.reject(new Error('500')) })
    await flush()
    expect(statusOf('Alpha').value).toBe('done')
  })
})

describe('library cards and chips are reachable and named (FE-6)', () => {
  it('the seven status chips are toggle buttons, and pressing one filters the list', async () => {
    library = [row('igdb_1', 'Alpha', 'wishlist'), row('igdb_2', 'Bravo', 'done')]
    await renderLibrary()
    const chips = screen.getAllByRole('button', { name: /show only these|show all games/ })
    expect(chips).toHaveLength(7)
    for (const c of chips) expect(c.getAttribute('aria-pressed')).toMatch(/^(true|false)$/)
    const done = screen.getByRole('button', { name: 'Done: 1 — show only these' })
    await act(async () => { fireEvent.click(done) })
    expect(done.getAttribute('aria-pressed')).toBe('true')
    const list = screen.getByRole('region', { name: 'Your games' })
    expect(within(list).queryByRole('group', { name: 'Alpha' })).toBeNull()
    expect(within(list).getByRole('group', { name: 'Bravo' })).toBeTruthy()
  })

  it('each card is a group named by its title; the title button opens the details', async () => {
    await renderLibrary()
    const card = screen.getByRole('group', { name: 'Alpha' })
    expect(card.hasAttribute('aria-label')).toBe(false)   // the invalid role-less aria-label
    for (const name of ['Status for Alpha', 'Refresh metadata for Alpha', 'Remove Alpha']) {
      expect(within(card).getByLabelText(name)).toBeTruthy()
    }
    expect(card.hasAttribute('tabindex')).toBe(false)     // not a tab stop outside the backlog
    await act(async () => { fireEvent.click(within(card).getByRole('button', { name: 'Alpha' })) })
    expect(screen.getByRole('dialog')).toBeTruthy()
  })

  it('in the backlog a card is focusable, and Escape from a control inside it drops a held card', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    const card = screen.getByRole('group', { name: 'Alpha' })
    expect(card.getAttribute('tabindex')).toBe('0')
    // The FE-6 regression as it SHIPPED was an aria-label on the card in the BACKLOG view.
    expect(card.hasAttribute('aria-label')).toBe(false)
    await act(async () => { fireEvent.keyDown(card, { key: 'Enter' }) })
    expect(card.className).toContain('card-keyboard-selected')
    // Escape from the status select, not the card itself.
    await act(async () => { fireEvent.keyDown(within(card).getByLabelText('Status for Alpha'), { key: 'Escape' }) })
    expect(card.className).not.toContain('card-keyboard-selected')
    // Enter on a control inside the card does that control's job, not a pick-up.
    await act(async () => { fireEvent.keyDown(within(card).getByRole('button', { name: 'Alpha' }), { key: 'Enter' }) })
    expect(card.className).not.toContain('card-keyboard-selected')
  })
})

describe('keyboard reordering of the backlog (FE-23)', () => {
  it('Enter on one card, then Enter on another, moves the first to the second\'s place', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Charlie', 'backlog', { backlog_order: 3 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Charlie' }), { key: 'Enter' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Alpha' }), { key: 'Enter' }) })
    await flush()
    expect(puts).toHaveLength(1)
    expect(puts[0].url).toMatch(/\/user\/alice\/backlog-reorder$/)
    expect(puts[0].body).toEqual({ order: ['igdb_3', 'igdb_1', 'igdb_2'] })
    expect(screen.getByRole('group', { name: 'Charlie' }).className).not.toContain('card-keyboard-selected')
    // ...and a screen-reader user is told it landed, not left with a silent live region.
    expect(screen.getByText('Moved Charlie to position 1 in the backlog.')).toBeTruthy()
  })

  it('a mouse drag still reorders through the same function', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    await act(async () => { fireEvent.dragStart(screen.getByRole('group', { name: 'Alpha' })) })
    await act(async () => { fireEvent.drop(screen.getByRole('group', { name: 'Bravo' })) })
    await flush()
    expect(puts.map((p) => p.body)).toEqual([{ order: ['igdb_2', 'igdb_1'] }])
  })

  it('Enter twice on the SAME card puts it back without sending anything', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    const card = screen.getByRole('group', { name: 'Bravo' })
    await act(async () => { fireEvent.keyDown(card, { key: 'Enter' }) })
    expect(card.className).toContain('card-keyboard-selected')
    await act(async () => { fireEvent.keyDown(card, { key: 'Enter' }) })
    await flush()
    expect(card.className).not.toContain('card-keyboard-selected')
    expect(puts).toHaveLength(0)
  })

  it('Space picks up and drops exactly as Enter does', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Bravo' }), { key: ' ' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Alpha' }), { key: ' ' }) })
    await flush()
    expect(puts.map((p) => p.body)).toEqual([{ order: ['igdb_2', 'igdb_1'] }])
  })

  it('after a keyboard move, focus is on the card that moved', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Charlie', 'backlog', { backlog_order: 3 })]
    // The refetch returns the NEW order, as the server would.
    api.get.mockImplementation((url) => (/\/user\/alice\/games\?t=/.test(url)
      ? Promise.resolve({ data: puts.length ? puts[puts.length - 1].body.order.map((id, i) => ({ ...library.find((g) => g.game_id === id), backlog_order: i + 1 })) : library })
      : Promise.resolve({ data: [] })))
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Charlie' }), { key: 'Enter' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Alpha' }), { key: 'Enter' }) })
    await flush()
    await flush()
    expect(document.activeElement).toBe(screen.getByRole('group', { name: 'Charlie' }))
    // The announcement belongs to that view: leaving it clears the live region.
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /total — show all games/ })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    expect(screen.queryByText(/Moved Charlie/)).toBeNull()
  })

  it('a slow move does not pull focus back from where the user went meanwhile', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    const slow = deferred()
    api.put.mockImplementation((url, body) => { puts.push({ url, body }); return slow.p })
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Bravo' }), { key: 'Enter' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Alpha' }), { key: 'Enter' }) })
    const box = screen.getByPlaceholderText('Search your library...')
    box.focus()   // the user moved on while the PUT is in flight
    await act(async () => { slow.resolve({ data: {} }) })
    await flush()
    await flush()
    expect(document.activeElement).toBe(box)
  })

  it('a move still focuses the moved card when focus stayed inside the list meanwhile', async () => {
    library = [row('igdb_1', 'Alpha', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Bravo', 'backlog', { backlog_order: 2 })]
    const slow = deferred()
    api.put.mockImplementation((url, body) => { puts.push({ url, body }); return slow.p })
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 2/ })) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Bravo' }), { key: 'Enter' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Alpha' }), { key: 'Enter' }) })
    screen.getByRole('region', { name: 'Your games' }).focus()   // inside the list, not <body>
    await act(async () => { slow.resolve({ data: {} }) })
    await flush()
    await flush()
    expect(document.activeElement).toBe(screen.getByRole('group', { name: 'Bravo' }))
  })

  it('with a search typed, a move reorders the WHOLE backlog, not the visible subset (FE-24)', async () => {
    library = [row('igdb_1', 'Apple', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Berry', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Cherry', 'backlog', { backlog_order: 3 }), row('igdb_4', 'Apricot', 'backlog', { backlog_order: 4 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 4/ })) })
    await act(async () => { fireEvent.change(screen.getByPlaceholderText('Search your library...'), { target: { value: 'ap' } }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Apricot' }), { key: 'Enter' }) })
    await act(async () => { fireEvent.keyDown(screen.getByRole('group', { name: 'Apple' }), { key: 'Enter' }) })
    await flush()
    expect(puts.map((p) => p.body)).toEqual([{ order: ['igdb_4', 'igdb_1', 'igdb_2', 'igdb_3'] }])
    expect(screen.getByText('Moved Apricot to position 1 in the backlog.')).toBeTruthy()
  })

  it('with a search typed, "move to top" also sends the whole backlog (FE-24)', async () => {
    library = [row('igdb_1', 'Apple', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Berry', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Apricot', 'backlog', { backlog_order: 3 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    await act(async () => { fireEvent.change(screen.getByPlaceholderText('Search your library...'), { target: { value: 'ap' } }) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Move Apricot to the top of the backlog' })) })
    await flush()
    expect(puts.map((p) => p.body)).toEqual([{ order: ['igdb_3', 'igdb_1', 'igdb_2'] }])
  })
})

// Found in the December review. Each of these failed on the code before its fix.
describe('removal, refetches and sorting', () => {
  it('a game in its undo window stays off screen when a refetch brings the server copy back', async () => {
    library = [row('igdb_1', 'Apple', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Berry', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Cherry', 'backlog', { backlog_order: 3 })]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Remove Cherry' })) })
    expect(screen.queryByRole('group', { name: 'Cherry' })).toBeNull()
    // A reorder inside the 5 s window refetches the library, which still holds Cherry.
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Move Berry to the top of the backlog' })) })
    await flush()
    expect(puts).toHaveLength(1)
    expect(screen.queryByRole('group', { name: 'Cherry' })).toBeNull()
  })

  it('...and stays off screen while its DELETE is in flight', async () => {
    library = [row('igdb_1', 'Apple', 'backlog', { backlog_order: 1 }), row('igdb_2', 'Berry', 'backlog', { backlog_order: 2 }),
      row('igdb_3', 'Cherry', 'backlog', { backlog_order: 3 })]
    const del = deferred()
    vi.spyOn(api, 'delete').mockImplementation(() => del.p)
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Backlog: 3/ })) })
    vi.useFakeTimers()
    try {
      await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Remove Cherry' })) })
      await act(async () => { await vi.advanceTimersByTimeAsync(5100) })   // DELETE sent, not answered
      expect(api.delete).toHaveBeenCalledTimes(1)
      await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Move Berry to the top of the backlog' })) })
      await act(async () => { await vi.advanceTimersByTimeAsync(10) })
      expect(puts).toHaveLength(1)
      expect(screen.queryByRole('group', { name: 'Cherry' })).toBeNull()
      await act(async () => { del.resolve({ data: {} }) })
    } finally {
      vi.useRealTimers()
    }
  })

  it('Undo after the DELETE was sent says so instead of restoring a game the server no longer has', async () => {
    const deletes = []
    vi.spyOn(api, 'delete').mockImplementation((url) => { deletes.push(url); return Promise.resolve({ data: {} }) })
    await renderLibrary()
    vi.useFakeTimers()
    try {
      await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Remove Alpha' })) })
      const undo = screen.getByRole('button', { name: 'Undo' })
      await act(async () => { await vi.advanceTimersByTimeAsync(5100) })   // DELETE sent; toast still up
      expect(deletes).toHaveLength(1)
      await act(async () => { fireEvent.click(undo) })
      expect(screen.queryByRole('group', { name: 'Alpha' })).toBeNull()
      expect(screen.getByText(/Too late to undo/)).toBeTruthy()
    } finally {
      vi.useRealTimers()
    }
  })

  it('sorting survives a legacy row with no status or no name', async () => {
    library = [row('igdb_1', 'Alpha', 'wishlist'), row('igdb_2', null, 'done'), row('igdb_3', 'Gamma', null)]
    await renderLibrary()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Sort by Status/ })) })
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Sort by Name/ })) })
    expect(screen.getByRole('group', { name: 'Alpha' })).toBeTruthy()
  })

  it("the details dialog reads the game's history only after the status write is stored", async () => {
    const write = deferred()
    postAnswer = () => write.p
    await renderLibrary()
    await act(async () => { fireEvent.click(within(screen.getByRole('group', { name: 'Alpha' })).getByRole('button', { name: 'Alpha' })) })
    await flush()
    const historyGets = () => api.get.mock.calls.filter(([url]) => /\/games\/igdb_1\/history/.test(url)).length
    const before = historyGets()
    expect(before).toBe(1)
    await setStatus('Alpha', 'done')
    expect(historyGets()).toBe(before)        // not while the POST is in flight
    await act(async () => { write.resolve({ data: { success: true } }) })
    await flush()
    expect(historyGets()).toBe(before + 1)    // once it is stored
  })
})

describe('installed badges (AG-4)', () => {
  it('a game installed on a paired computer is badged with its name; odd ids break nothing', async () => {
    library = [row('igdb_1', 'Alpha', 'wishlist'), row('__proto__', 'Bravo', 'wishlist'), row('constructor', 'Charlie', 'wishlist')]
    const installed = [
      { agentId: 1, agentName: 'Desk PC', libraryGameId: 'igdb_1' },
      { agentId: 2, agentName: 'Laptop', libraryGameId: 'igdb_1' },
      { agentId: 1, agentName: 'Desk PC', libraryGameId: '__proto__' },
      { agentId: 1, agentName: 'Desk PC', libraryGameId: null },
    ]
    api.get.mockImplementation((url) => {
      if (/\/user\/alice\/games\?t=/.test(url)) return Promise.resolve({ data: library })
      if (/\/user\/me\/installed$/.test(url)) return Promise.resolve({ data: { games: installed } })
      return Promise.resolve({ data: [] })
    })
    await renderLibrary()
    const alpha = screen.getByRole('group', { name: 'Alpha' })
    expect(within(alpha).getByText('Installed on Desk PC, Laptop')).toBeTruthy()
    expect(within(screen.getByRole('group', { name: 'Bravo' })).getByText('Installed on Desk PC')).toBeTruthy()
    expect(within(screen.getByRole('group', { name: 'Charlie' })).queryByText(/Installed on/)).toBeNull()
  })
})

describe('paused (migration 014)', () => {
  it('a paused game has its own chip and filter, and its card shows the frozen play time', async () => {
    library = [row('igdb_1', 'Alpha', 'paused'), row('igdb_2', 'Bravo', 'playing')]
    api.get.mockImplementation((url) => {
      if (/\/user\/alice\/games\?t=/.test(url)) return Promise.resolve({ data: library })
      if (/\/user\/alice\/stats$/.test(url)) {
        return Promise.resolve({ data: {
          durations: [], inProgress: [],
          paused: [{ gameId: 'igdb_1', name: 'Alpha', startedAt: '2026-01-01T00:00:00Z', pausedAt: '2026-01-09T00:00:00Z', days: 8 }],
        } })
      }
      return Promise.resolve({ data: [] })
    })
    await renderLibrary()
    expect(within(screen.getByRole('group', { name: 'Alpha' })).getByText('Paused · played 8d')).toBeTruthy()
    await act(async () => { fireEvent.click(screen.getByRole('button', { name: /^Paused: 1/ })) })
    expect(screen.queryByRole('group', { name: 'Bravo' })).toBeNull()
    expect(screen.getByRole('group', { name: 'Alpha' })).toBeTruthy()
    // It can be chosen from the card's status picker like any other status.
    expect(within(statusOf('Alpha')).getByRole('option', { name: 'paused' })).toBeTruthy()
  })
})
