// MOB-40: My Account offers the APK only when the server actually has one. A download
// offered before the first publish would save nginx's 404 page as "gametracker.apk".
import { afterEach, expect, it, vi } from 'vitest'
import { cleanup, render, screen } from '@testing-library/react'
import MobileAppSection from './MobileAppSection'
import { APK_PATH, apkHref, apkVersionKey } from './apkLink'
import { api } from './api'

afterEach(() => { cleanup(); vi.restoreAllMocks() })

it('offers the download, with its size and date, when the APK is published', async () => {
  const head = vi.spyOn(api, 'head').mockResolvedValue({
    status: 200,
    headers: {
      'content-length': String(12.5 * 1024 * 1024),
      'last-modified': 'Mon, 28 Sep 2026 10:39:21 GMT',
      etag: '"6b0bdb7a-282187"',
    },
  })
  render(<MobileAppSection />)
  const link = await screen.findByRole('link', { name: /Download for Android/ })
  // MOB-46: the link names the published file's version, so a phone's cached older copy
  // (Cloudflare tells browsers to keep it four hours) is never what downloads.
  expect(link.getAttribute('href')).toBe('/download/gametracker.apk?v=6b0bdb7a-282187')
  expect(link.hasAttribute('download')).toBe(true)
  expect(screen.getByText(/12\.5 MB/)).toBeTruthy()
  // Only the short status line is announced, not the steps.
  expect(screen.getByRole('status').textContent).toBe('The Android app is available.')
  // The fixed nginx path, never through API_BASE (/api/...): it is not an API call. And the
  // check asks for no cached answer, so a stale 200 cannot carry an old ETag (MOB-46).
  expect(head).toHaveBeenCalledWith(APK_PATH, { headers: { 'Cache-Control': 'no-cache' } })
  expect(APK_PATH).toBe('/download/gametracker.apk')
})

it('says the app is not published yet, and offers no download, on a 404', async () => {
  vi.spyOn(api, 'head').mockRejectedValue({ response: { status: 404 } })
  render(<MobileAppSection />)
  expect(await screen.findByText(/hasn.t been published on this server yet/)).toBeTruthy()
  expect(screen.queryByRole('link')).toBeNull()
})

it('does not claim "not published" when the check itself failed', async () => {
  vi.spyOn(api, 'head').mockRejectedValue(new Error('Network Error'))
  render(<MobileAppSection />)
  expect(await screen.findByText(/Couldn.t check whether the app is available/)).toBeTruthy()
  expect(screen.queryByText(/hasn.t been published/)).toBeNull()
  const fallback = screen.getByRole('link', { name: /Try the download anyway/ })
  // Still a URL the browser has not cached (MOB-46), on the same fixed path.
  expect(fallback.getAttribute('href')).toMatch(/^\/download\/gametracker\.apk\?v=\d+$/)
  // Never `download` here: a 5xx page would be saved as gametracker.apk.
  expect(fallback.hasAttribute('download')).toBe(false)
})

it('keys the download on the ETag, else the publish date (MOB-46)', () => {
  expect(apkVersionKey({ etag: 'W/"6b0bdb7a-282187"' })).toBe('6b0bdb7a-282187')
  expect(apkVersionKey({ 'last-modified': 'Sun, 29 Nov 2026 07:59:54 GMT' })).toBe(String(Date.UTC(2026, 10, 29, 7, 59, 54)))
  expect(apkVersionKey({})).toBeNull()
  expect(apkHref('a b')).toBe('/download/gametracker.apk?v=a%20b')
})
