// The shell keeps rendering when the browser or a deploy gets in the way. Both failed on
// the code before their fix: a white page, with no way back but a manual reload.
import { afterEach, beforeEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import { MemoryRouter } from 'react-router-dom'
import { api } from './api'
import { setSession } from './session'
import { ToastProvider } from './contexts/ToastContext'
import { ROUTER_PROPS } from './routerConfig'

// The lazily loaded chunk is gone: what a tab opened before a deploy meets when it asks
// for the old file name.
vi.mock('./ApiDocsPage', () => { throw new Error('Failed to fetch dynamically imported module') })

const view = { username: 'alice', can_manage_users: false, origin: 'local', display_name: 'alice', exp: 9e9, expiresIn: 3600 }

beforeEach(() => {
  setSession(null)
  vi.spyOn(api, 'get').mockImplementation((url) => url.endsWith('/auth/session')
    ? Promise.resolve({ data: { session: view } })
    : Promise.resolve({ data: [] }))
})
afterEach(() => { cleanup(); vi.restoreAllMocks() })

async function renderApp(path) {
  const { default: App } = await import('./App')
  render(
    <MemoryRouter initialEntries={[path]} {...ROUTER_PROPS}>
      <ToastProvider><App /></ToastProvider>
    </MemoryRouter>,
  )
}

it('a page whose code cannot be loaded offers a reload instead of unmounting the app', async () => {
  await renderApp('/api-docs')
  expect(await screen.findByText('This page could not be loaded.')).toBeTruthy()
  expect(screen.getByRole('button', { name: 'Reload page' })).toBeTruthy()
  expect(screen.getByRole('link', { name: /^My Library/ })).toBeTruthy()   // the shell is still there
})

it('blocked site storage does not take the app down', async () => {
  const blocked = () => { throw new DOMException('The operation is insecure.', 'SecurityError') }
  vi.spyOn(Storage.prototype, 'getItem').mockImplementation(blocked)
  vi.spyOn(Storage.prototype, 'setItem').mockImplementation(blocked)
  await renderApp('/library')
  expect(await screen.findByRole('link', { name: /^My Library/ })).toBeTruthy()
})
