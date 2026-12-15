// What User Management shows for a failed request (FE-18), shared by the page and its
// dialogs (SaveQuotaDialog, AG-6).
// The message to show for a failed user-management request (FE-18). The server's own 4xx
// text where there is one — "User already exists", the username and password rules — is
// an `expose: true` message by construction (services/problem.js); a 403 gets a fixed
// sentence; anything else stays generic. Hiding every reason behind "Failed to …" meant
// an admin could not tell a taken username from an outage.
export function userApiError(err, fallback) {
  const status = err?.response?.status
  const reason = err?.response?.data?.error
  if (status === 403) return 'You do not have permission to manage users.'
  if (status >= 400 && status < 500 && typeof reason === 'string' && reason) return reason
  return fallback
}
