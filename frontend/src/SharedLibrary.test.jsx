// The shared-library dialog shows the library it is titled with. Both tests failed on the
// code before the fix.
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { act, cleanup, fireEvent, render, screen, within } from '@testing-library/react'
import SharedLibrary from './SharedLibrary'
import { api } from './api'
import { setSession } from './session'
import { ToastProvider } from './contexts/ToastContext'

const deferred = () => { let resolve; const p = new Promise((r) => { resolve = r }); return { p, resolve } }
const game = (id, name, status) => ({ game_id: id, game_name: name, status, cover_url: null, release_date: '2020-01-01' })

let answers
beforeEach(() => {
  setSession({ username: 'me', can_manage_users: false })
  answers = {}
  vi.spyOn(api, 'get').mockImplementation((url) => {
    if (url.endsWith('/all-users')) return Promise.resolve({ data: [{ username: 'ann' }, { username: 'bob' }, { username: 'me' }] })
    if (url.endsWith('/shared-with-me')) return Promise.resolve({ data: [{ from_user: 'ann' }, { from_user: 'bob' }] })
    if (url.endsWith('/user/me/share')) return Promise.resolve({ data: { toUsers: [] } })
    const m = /\/shared\/(\w+)$/.exec(url)
    if (m) return answers[m[1]].p
    return Promise.resolve({ data: [] })
  })
})
afterEach(() => { cleanup(); vi.restoreAllMocks(); setSession(null) })

const flush = () => act(async () => { await new Promise((r) => setTimeout(r, 0)) })
async function renderPage() {
  render(<ToastProvider><SharedLibrary /></ToastProvider>)
  await flush()
}
const viewButtons = () => screen.getAllByRole('button', { name: 'View Library' })

it("a slow answer for the library closed earlier never shows under the next one's name", async () => {
  answers = { ann: deferred(), bob: deferred() }
  await renderPage()
  await act(async () => { fireEvent.click(viewButtons()[0]) })          // ann
  await act(async () => { fireEvent.click(screen.getByRole('button', { name: 'Close' })) })
  await act(async () => { fireEvent.click(viewButtons()[1]) })          // bob
  await act(async () => { answers.bob.resolve({ data: [game('igdb_2', "Bob's game", 'playing')] }) })
  await act(async () => { answers.ann.resolve({ data: [game('igdb_1', "Ann's game", 'playing')] }) })
  await flush()
  const dialog = screen.getByRole('dialog')
  expect(within(dialog).queryByText("Ann's game")).toBeNull()
  expect(within(dialog).getByText("Bob's game")).toBeTruthy()
})

it('a shared library can be filtered to its backlog', async () => {
  answers = { ann: { p: Promise.resolve({ data: [game('igdb_1', 'Queued', 'backlog'), game('igdb_2', 'Wanted', 'wishlist')] }) } }
  await renderPage()
  await act(async () => { fireEvent.click(viewButtons()[0]) })
  await flush()
  const dialog = screen.getByRole('dialog')
  expect(within(dialog).getByRole('option', { name: 'Backlog' })).toBeTruthy()
})
