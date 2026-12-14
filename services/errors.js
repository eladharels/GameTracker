// Typed errors for the service layer.
//
// Services must not know about HTTP. They throw a ServiceError carrying a stable
// `code`; the route adapter maps that code to a status and a body. That is what lets
// the same service back both the current /api routes and the future /api/v2 routes
// without the two disagreeing about what an operation means — the failure taxonomy
// lives in one place instead of being re-decided in every handler.
//
// `details` carries structured, caller-actionable data (e.g. which usernames were
// unknown). Keep it free of anything sensitive: it is destined for a response body.
//
// TWO RULES FOR ADAPTERS, both learned the hard way:
//
//   1. AWAIT EVERY SERVICE CALL AND HANDLE ITS REJECTION — including calls to a
//      service documented as non-throwing. That documentation describes the intended
//      shape, not the database underneath it: a pool error rejects regardless. An
//      unhandled rejection in an Express handler means the response is never sent
//      and the request hangs until the client gives up.
//
//   2. THE ONE DELIBERATE EXCEPTION TO THE TAXONOMY is
//      services/notifications.js#dispatch, which never throws. It returns
//      {channel: {sent, error}} because the operation has four INDEPENDENT outcomes
//      and no single status code describes "email sent, Gotify refused" — forcing
//      that through an exception is what made three call sites re-derive per-channel
//      state and drift apart, which is the bug that service exists to prevent.
//
//      Its result is ADVISORY. No adapter may turn a channel error into a request
//      failure: adding a game must not 500 because the user's self-hosted ntfy box
//      is down. If you find yourself wanting to, you are recreating the defect.
class ServiceError extends Error {
  constructor(code, message, details) {
    super(message);
    this.name = 'ServiceError';
    this.code = code;
    if (details !== undefined) this.details = details;
  }
}

// The codes in use. Exported as a frozen object so a typo is a TypeError at the
// throw site rather than an error that silently maps to a 500.
const CODES = Object.freeze({
  // 401. Added for v2: the taxonomy had NO code mapping to 401, so patRequired was
  // forced to answer 403 for a missing or expired credential — and 403 is what an
  // insufficient SCOPE returns, so "re-authenticate" and "stop retrying" became
  // distinguishable only by English prose in `detail`, which Problem tells clients
  // never to branch on. For an agent holding a long-lived token, expiry is the one
  // failure it is guaranteed to hit, and misreading it as a permission problem is a
  // retry loop. v1 never needed this: it hand-writes 401 in authRequired.
  UNAUTHENTICATED: 'unauthenticated',
  NOT_FOUND: 'not_found',
  FORBIDDEN: 'forbidden',
  VALIDATION: 'validation',
  UNKNOWN_USERS: 'unknown_users',
  NOT_SHARED: 'not_shared',
  NOT_IN_BACKLOG: 'not_in_backlog',
  CONFLICT: 'conflict',
  // 502. Every catalog provider that could have answered failed. NOT the same as an
  // empty result and deliberately not merged with one: a caller reading `[]` during a
  // total outage concludes the game does not exist, and an agent then acts on that.
  // Promoted here from the spec's "planned" set when services/catalog.js#search
  // started emitting it.
  PROVIDER_UNAVAILABLE: 'provider_unavailable',
  // 429. Promoted from the spec's "planned" set when the library write limiter started
  // emitting it, the same route PROVIDER_UNAVAILABLE took. It exists because every
  // status write appends a row to user_game_status_events, and that table has no UNIQUE
  // to bound it — so an authenticated caller alternating one game between two statuses
  // can inflate it indefinitely. The limit is far above any real use; it bounds abuse,
  // it does not shape normal behaviour.
  RATE_LIMITED: 'rate_limited',
  // 413. A request body over the operation's own limit (ROADMAP AG-2b: the installed-games
  // report, parsed at 1 MB on its route). Without it body-parser's error reached the v2
  // error handler with no code and answered 500, which an agent retries forever.
  PAYLOAD_TOO_LARGE: 'payload_too_large',
  // 409. A save backup would take its owner past their storage quota (AG-2b part 2).
  // Checked when the upload is CREATED, with in-flight uploads reserved, so the agent
  // learns before sending a byte.
  QUOTA_EXCEEDED: 'quota_exceeded',
  // 503. Save storage cannot take this: the saves volume is not set up, or the disk is
  // below its free-space floor (the UP-25 lesson: never fill the production host's
  // disk). The server's problem, not the caller's, and temporary.
  STORAGE_UNAVAILABLE: 'storage_unavailable',
});

const serviceError = (code, message, details) => new ServiceError(code, message, details);

module.exports = { ServiceError, CODES, serviceError };
