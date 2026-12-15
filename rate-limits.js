// Every in-process rate limit: ONE store, ONE implementation, ONE eviction sweep.
//
// Extracted from index.js (ROADMAP UP-22). The three per-user limiters were the same
// eight lines with different keys and budgets — and only libraryWriteLimit branched on
// the mount, so the other two would have sent v1's {error} envelope from a v2 route the
// day either was mounted there. They are now one factory, and the branch is not
// optional.
//
// Also here: the login and sudo counters' primitives (lockoutMinutes / trackFailures /
// clearFailures). index.js keeps the login and sudo WRAPPERS, which own their key
// namespaces; they share this store because a second copy of "count, then lock out for
// a window" is how the two drift on the day one is tuned — and the sweep below only
// evicts from the store it knows about.
//
// Required at the TOP of index.js. The limiters used to be function declarations
// defined ~900 lines below the routes that use them, working only because of hoisting.

const problem = require('./services/problem');
const v2 = require('./services/v2');
const { CODES } = require('./services/errors');

const store = new Map();

// The login budget. The defaults of lockoutMinutes, and the sweep's horizon: no window
// defined anywhere may exceed this, or the sweep would evict a live lockout early.
const MAX_LOGIN_ATTEMPTS = 5;
const LOCKOUT_DURATION = 15 * 60 * 1000; // 15 minutes

// The per-ADDRESS budget is larger than the per-account one (ROADMAP REV-9). Since REV-1 a
// success no longer clears an address's count, so at 5 one household or office behind a
// shared NAT was locked out after five typos spread over five people. Twenty still bounds
// spraying from one address -- twenty guesses per 15 minutes across all accounts -- and
// each account keeps its own 5, which no address rotation escapes.
const IP_MAX_LOGIN_ATTEMPTS = 20;

// The login limiter's budget for one key: `ip:` keys get the address budget, every other
// key (the account's `user:`, and the sudo namespaces that use these defaults) gets 5.
const loginBudget = (key) => (key.startsWith('ip:') ? IP_MAX_LOGIN_ATTEMPTS : MAX_LOGIN_ATTEMPTS);

// `max` is a number for every key, or a function giving each key its own.
const limitFor = (max, key) => (typeof max === 'function' ? max(key) : max);

// Minutes left on the first exhausted key, or 0. An expired window is cleared here.
function lockoutMinutes(keys, max = loginBudget, duration = LOCKOUT_DURATION) {
  const now = Date.now();
  for (const key of keys) {
    const attempts = store.get(key);
    if (!attempts) continue;
    if (attempts.count >= limitFor(max, key)) {
      const elapsed = now - attempts.firstAttempt;
      if (elapsed < duration) return Math.ceil((duration - elapsed) / 1000 / 60);
      store.delete(key);
    }
  }
  return 0;
}

function trackFailures(keys) {
  const now = Date.now();
  for (const key of keys) {
    const attempts = store.get(key) || { count: 0, firstAttempt: now };
    attempts.count++;
    if (attempts.count === 1) attempts.firstAttempt = now;
    store.set(key, attempts);
  }
}

const clearFailures = (keys) => { for (const key of keys) store.delete(key); };

// Attempts that have passed the lockout check but not yet been counted, per key.
//
// The login and sudo checks are slow (bcrypt, an LDAP bind) and count a failure only
// AFTER it, so a check-then-count limiter let every request already in flight through:
// 200 concurrent POST /api/user/me/tokens passed a counter that read 0 for all of them,
// 200 password guesses where the budget is 5. beginAttempt() reserves a slot BEFORE the
// slow work and refuses once recorded failures plus attempts in flight fill the budget;
// the caller must call end() when the attempt is over (counted or cleared by then).
const inflight = new Map();

function beginAttempt(keys, max = loginBudget, duration = LOCKOUT_DURATION) {
  const lockedFor = lockoutMinutes(keys, max, duration);
  if (lockedFor) return { lockedFor, end() {} };
  const now = Date.now();
  for (const key of keys) {
    // A count whose window has passed is no count, though the hourly sweep has not
    // evicted it yet (CISO and Architect review: a stale 19 on the 2-minute directory
    // budget refused a second concurrent attempt for up to an hour).
    const entry = store.get(key);
    const recorded = entry && now - entry.firstAttempt < duration ? entry.count : 0;
    // Full only because of attempts still running: a short wait, not a lockout. Each
    // of them either clears its key or turns into a recorded failure within seconds.
    if (recorded + (inflight.get(key) || 0) >= limitFor(max, key)) return { lockedFor: 1, end() {} };
  }
  for (const key of keys) inflight.set(key, (inflight.get(key) || 0) + 1);
  let ended = false;
  return {
    lockedFor: 0,
    end() {
      if (ended) return;
      ended = true;
      for (const key of keys) {
        const n = (inflight.get(key) || 0) - 1;
        if (n > 0) inflight.set(key, n); else inflight.delete(key);
      }
    },
  };
}

// Entries for IPs that fail a few times and never return were never evicted — an
// unbounded slow leak under background scanning traffic. Sweep hourly. unref(): an
// operator script that requires index.js must still be able to exit.
setInterval(() => {
  const cutoff = Date.now() - LOCKOUT_DURATION;
  for (const [key, attempts] of store) {
    if (attempts.firstAttempt < cutoff) store.delete(key);
  }
}, 60 * 60 * 1000).unref();

// A per-USER budget for one kind of request.
//
//   name      the middleware's function NAME. Load-bearing: test/api-surface.test.js
//             and test/api-contract.test.js find a limiter in the live route stack by
//             `.name`, and an anonymous closure is invisible to both.
//   prefix    the key namespace — its own, so it cannot consume or be consumed by the
//             login budget or another limiter.
//   max, windowMs   the budget. Every request COUNTS, not only failures: what these
//             protect is consumed by success (a status-event row, an outbound request).
//   what      for the log line and the message: "Too many <what>".
//
// Keyed by user, not IP: several users behind one NAT must not share a budget. It must
// sit AFTER authentication: with no req.user it fails OPEN (authRequired is the control
// that matters, and this always runs after it — api-surface.test.js pins the order).
//
// A 429 with Retry-After in the SURFACE's wire format: problem+json on /api/v2, the
// frozen {error} envelope on v1. CLAUDE.md records why that 429 is not a v1 status move.
// `logWhat` defaults to `what`; set it where the log line predates the factory and an
// operator may be grepping for it.
function perUserLimit({ name, prefix, max, windowMs, what, logWhat = what }) {
  if (windowMs > LOCKOUT_DURATION) {
    throw new Error(`${name}: a ${windowMs}ms window outlives the sweep's ${LOCKOUT_DURATION}ms horizon`);
  }
  const limiter = function (req, res, next) {
    const userId = req.user && req.user.id;
    if (!userId) return next();
    const keys = [`${prefix}:${userId}`];
    const lockedFor = lockoutMinutes(keys, max, windowMs);
    if (lockedFor > 0) {
      console.warn(`[RateLimit] ${logWhat} throttled for user ${userId}`);
      res.set('Retry-After', String(lockedFor * 60));
      const err = {
        code: CODES.RATE_LIMITED,
        message: `Too many ${what}. Try again in ${lockedFor} minute${lockedFor === 1 ? '' : 's'}.`,
      };
      // A request without originalUrl (a hand-built one in a test) is v1: the default surface.
      return String(req.originalUrl || '').startsWith('/api/v2') ? v2.send(res, err) : problem.send(res, err);
    }
    trackFailures(keys);
    return next();
  };
  Object.defineProperty(limiter, 'name', { value: name });
  return limiter;
}

// --- The per-user budgets -------------------------------------------------------------

// Library writes. Every status write appends a row to user_game_status_events, which has
// no UNIQUE to bound it — done -> playing -> done must produce two rows, so duplicates
// are the point — so a caller flipping one game between two statuses inflates it
// indefinitely. Raised by the CISO review of the statistics feature. GENEROUS: a library
// reorganisation or an agent working through a backlog is a burst of dozens; 240 in five
// minutes is one write every 1.25 s sustained.
const libraryWriteLimit = perUserLimit({
  name: 'libraryWriteLimit', prefix: 'libwrite', max: 240, windowMs: 5 * 60 * 1000,
  what: 'library changes', logWhat: 'library writes',
});

// The Diagnostics "send test notification" button makes THIS server send a request to a
// URL the user chose. guardedLookup blocks the worst target; what is left is still an
// outbound request per click, and the 10 s timeout against an instant refusal is a timing
// signal about the server's network (ROADMAP SEC-1). Bounded so it cannot be a scanner.
const testNotificationLimit = perUserLimit({
  name: 'testNotificationLimit', prefix: 'notifytest', max: 10, windowMs: 5 * 60 * 1000,
  what: 'test notifications',
});

// CrackRelease checks (ROADMAP SEC-15). Each fetches a third-party site, and the per-game
// route also writes the answer. BOTH routes draw on this ONE budget: the cost is the same
// outbound request. The SPA's in-flight dedupe (FE-1) is a courtesy, not a control. A
// library page can ask for up to 24 at once, so generous for a person, far below a loop.
const crackCheckLimit = perUserLimit({
  name: 'crackCheckLimit', prefix: 'crackcheck', max: 60, windowMs: 5 * 60 * 1000,
  what: 'crack-status checks',
});

// A paired computer's reports (ROADMAP AG-2b): the heartbeat every 30 s and the
// installed-games list after each scan. Per OWNER, so ten computers share one budget:
// ten beating every 30 s is 100 in five minutes, and this leaves room for their scans.
// A computer in a tight loop is the thing being bounded.
const agentReportLimit = perUserLimit({
  name: 'agentReportLimit', prefix: 'agentreport', max: 240, windowMs: 5 * 60 * 1000,
  what: 'agent reports',
});

// The installed-games report separately and tighter: it is the one route that parses up
// to 1 MB of JSON, and an agent sends one after each scan -- a few an hour, not a stream.
const agentGamesLimit = perUserLimit({
  name: 'agentGamesLimit', prefix: 'agentgames', max: 20, windowMs: 5 * 60 * 1000,
  what: 'installed-games reports',
});

// Save-backup traffic (AG-2b part 2). A CHUNK is up to 8 MiB held in memory by the raw
// parser, so chunks are bounded twice: this budget (400 in five minutes is about 3 GiB,
// several full backups) and saveChunkInFlight below. The other save routes share a
// smaller one: completing re-hashes up to 1 GiB, and a download streams up to 1 GiB.
const saveChunkLimit = perUserLimit({
  name: 'saveChunkLimit', prefix: 'savechunk', max: 400, windowMs: 5 * 60 * 1000,
  what: 'save upload chunks',
});
const saveTransferLimit = perUserLimit({
  name: 'saveTransferLimit', prefix: 'savexfer', max: 120, windowMs: 5 * 60 * 1000,
  what: 'save backup requests',
});

// How many requests of one kind an owner may have IN FLIGHT at once. A rate budget alone
// does not bound memory: 100 parallel chunk PUTs fit in any per-minute budget and are
// 800 MiB of heap together. Released when the response closes, however it ends. Must sit
// after authentication (no req.user = fails open, like perUserLimit) and BEFORE the body
// parser it protects (api-surface.test.js pins both).
function perUserConcurrency({ name, max, what }) {
  const inFlight = new Map();
  const limiter = function (req, res, next) {
    const userId = req.user && req.user.id;
    if (!userId) return next();
    const n = inFlight.get(userId) || 0;
    if (n >= max) {
      res.set('Retry-After', '5');
      const err = { code: CODES.RATE_LIMITED, message: `Too many ${what} at once. Try again in a few seconds.` };
      return String(req.originalUrl || '').startsWith('/api/v2') ? v2.send(res, err) : problem.send(res, err);
    }
    inFlight.set(userId, n + 1);
    let released = false;
    const release = () => {
      if (released) return;
      released = true;
      const left = (inFlight.get(userId) || 1) - 1;
      if (left > 0) inFlight.set(userId, left); else inFlight.delete(userId);
    };
    res.on('close', release);
    res.on('finish', release);
    return next();
  };
  Object.defineProperty(limiter, 'name', { value: name });
  limiter._inFlight = inFlight;
  return limiter;
}

// Queuing work for a computer from the web app (AG-2b part 3). A person clicks a few; the
// password check on a restore has its own budget on top (sudo mode).
const agentCommandLimit = perUserLimit({
  name: 'agentCommandLimit', prefix: 'agentcmd', max: 30, windowMs: 5 * 60 * 1000,
  what: 'commands to your computers',
});

// Pinning backups (AG-6): a person toggles a few. Cheap, but every write has a budget.
const backupPinLimit = perUserLimit({
  name: 'backupPinLimit', prefix: 'backuppin', max: 60, windowMs: 5 * 60 * 1000,
  what: 'pin changes',
});

const saveChunkInFlight = perUserConcurrency({ name: 'saveChunkInFlight', max: 4, what: 'chunk uploads' });

module.exports = {
  MAX_LOGIN_ATTEMPTS, IP_MAX_LOGIN_ATTEMPTS, LOCKOUT_DURATION, loginBudget,
  lockoutMinutes, trackFailures, clearFailures, beginAttempt, perUserLimit,
  libraryWriteLimit, testNotificationLimit, crackCheckLimit, agentReportLimit, agentGamesLimit,
  perUserConcurrency, saveChunkLimit, saveTransferLimit, saveChunkInFlight, agentCommandLimit,
  backupPinLimit, _store: store,
};
