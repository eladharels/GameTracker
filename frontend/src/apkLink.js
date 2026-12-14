// The Android APK's download address (MOB-40, MOB-46). Shared by My Account's Android App
// section and its test; React-free, so it is its own module.
export const APK_PATH = '/download/gametracker.apk'

// Always the NEWEST file (MOB-46). The site sits behind Cloudflare, whose Browser Cache TTL
// rewrites nginx's `no-cache` to `max-age=14400`: a phone that downloaded the APK once was
// handed that same copy from its own cache for four hours, however often a new build was
// published. The owner installed a three-builds-old APK that way and reported bugs fixed
// since. So the link names the version it points at: the file's ETag (changes with every
// publish) as `?v=`. A new build is a URL the browser has never cached. nginx's exact-match
// location ignores the query string. At Cloudflare each new ?v= is one edge miss per
// publish, then cached and revalidated like the bare URL.
export function apkVersionKey(headers) {
  const etag = String(headers?.etag ?? '').replace(/^W\//, '').replace(/"/g, '').trim()
  if (etag) return etag
  const modified = Date.parse(headers?.['last-modified'] ?? '')
  return Number.isFinite(modified) ? String(modified) : null
}

export function apkHref(key) {
  return `${APK_PATH}?v=${encodeURIComponent(key)}`
}
