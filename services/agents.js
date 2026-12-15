// Paired computers: pairing, the heartbeat, and what each one reports as installed
// (ROADMAP AG-2b, agent/PLAN.md). Promise-based, no req/res, like every service.
//
// THE AGENT'S IDENTITY IS ITS TOKEN. Every agent-side function here takes the presenting
// token's id (req.auth.tokenId) and looks the agent up from it -- never an agent id from a
// path or a body. An agent can therefore only ever act as itself, and revoking its token
// (which cascades to `agents`) unpairs it everywhere at once.
//
// Owner-side functions take the owner's user id and carry it in every WHERE clause, so an
// id belonging to another account matches nothing and reads as NOT_FOUND, the same answer
// as an id that never existed.
//
// Called through `db.promises` / `db.withTransaction` on the module, never destructured,
// so the tests can observe the SQL that is actually issued (see CLAUDE.md).

const db = require('../db');
const { serviceError, CODES } = require('./errors');
const { sanitizeText } = require('../user-rules');
const authService = require('./auth');
const library = require('./library');

// Seen within this long counts as online. The agent beats every 30 s, so 90 s tolerates
// two lost beats. The web app greys out restore past it, and the server re-checks it
// when a command is created (AG-2b-3) -- the button is never the only control.
const ONLINE_WINDOW_MS = 90 * 1000;

// A person with more computers than this is not the threat model; a script pairing in a
// loop is. Each pairing also costs a password check, which is rate limited separately.
const MAX_AGENTS_PER_USER = 10;
const MAX_AGENT_NAME = 40;

// Report limits (R8): the agent is a program on a PC the server does not control, so
// everything it sends is validated in shape and bounded before it is stored.
const SOURCES = Object.freeze(['steam', 'epic', 'gog', 'ea', 'ubisoft', 'folder', 'custom']);
const MAX_GAMES = 5000;
const MAX_GAME_KEY = 200;
const MAX_GAME_NAME = 200;
const MAX_OS_VERSION = 64;
const MAX_COUNT = 1000000;
const MAX_SAVE_BYTES = 1024 ** 4; // 1 TiB: a bound, not a quota
const VERSION_RE = /^[0-9A-Za-z][0-9A-Za-z.+_-]{0,31}$/;
const STEAM_APP_ID_RE = /^[0-9]{1,10}$/;
const SUMMARY_COUNTS = Object.freeze(['discovered', 'withSaves', 'changed', 'neverBackedUp', 'failed']);

const iso = (value) => (value ? new Date(value).toISOString() : null);

function validationError(message, field) {
  return serviceError(CODES.VALIDATION, message, { field });
}

function cleanName(raw) {
  const name = sanitizeText(raw, MAX_AGENT_NAME);
  if (!name) throw validationError('a computer name is required', 'name');
  return name;
}

function isCount(n) {
  return Number.isInteger(n) && n >= 0 && n <= MAX_COUNT;
}

// An optional version string: absent is fine, anything else must look like a version.
function optionalVersion(value, field) {
  if (value === undefined || value === null) return null;
  if (typeof value !== 'string' || !VERSION_RE.test(value)) {
    throw validationError(`${field} must be a short version string`, field);
  }
  return value;
}

// The heartbeat summary. Only known keys, only bounded integers; anything else refuses
// the whole beat rather than storing a partial or reshaped object, so the Computers page
// never renders a field this function did not write.
function normaliseSummary(raw) {
  if (raw === undefined || raw === null) return null;
  if (typeof raw !== 'object' || Array.isArray(raw)) {
    throw validationError('summary must be an object', 'summary');
  }
  const out = {};
  for (const key of Object.keys(raw)) {
    if (key === 'bySource') continue;
    if (!SUMMARY_COUNTS.includes(key)) throw validationError(`unknown summary field '${sanitizeText(key, 40)}'`, 'summary');
    if (!isCount(raw[key])) throw validationError(`summary.${key} must be a non-negative integer`, 'summary');
    out[key] = raw[key];
  }
  if (raw.bySource !== undefined) {
    const by = raw.bySource;
    if (!by || typeof by !== 'object' || Array.isArray(by)) {
      throw validationError('summary.bySource must be an object', 'summary');
    }
    out.bySource = {};
    for (const key of Object.keys(by)) {
      if (!SOURCES.includes(key)) throw validationError(`unknown source '${sanitizeText(key, 40)}'`, 'summary');
      if (!isCount(by[key])) throw validationError(`summary.bySource.${key} must be a non-negative integer`, 'summary');
      out.bySource[key] = by[key];
    }
  }
  return out;
}

function normaliseGame(raw, index) {
  const field = `games[${index}]`;
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) throw validationError(`${field} must be an object`, 'games');
  const key = typeof raw.key === 'string' ? raw.key.trim() : '';
  // The key is an identifier the agent chose, never displayed as a name, so control
  // characters are refused rather than replaced: two keys must not collapse into one.
  if (!key || key.length > MAX_GAME_KEY || /[\u0000-\u001f\u007f-\u009f]/.test(key)) {
    throw validationError(`${field}.key must be 1-${MAX_GAME_KEY} printable characters`, 'games');
  }
  // Over-long text is REFUSED, not truncated, so the spec's maxLength is what happens.
  if (typeof raw.name === 'string' && raw.name.length > MAX_GAME_NAME) {
    throw validationError(`${field}.name is longer than ${MAX_GAME_NAME} characters`, 'games');
  }
  const name = sanitizeText(raw.name, MAX_GAME_NAME);
  if (!name) throw validationError(`${field}.name is required`, 'games');
  if (!SOURCES.includes(raw.source)) throw validationError(`${field}.source must be one of: ${SOURCES.join(', ')}`, 'games');
  let steamAppId = null;
  if (raw.steamAppId !== undefined && raw.steamAppId !== null) {
    const v = String(raw.steamAppId);
    if (!STEAM_APP_ID_RE.test(v)) throw validationError(`${field}.steamAppId must be numeric`, 'games');
    steamAppId = v;
  }
  if (raw.ludusaviTitle !== undefined && raw.ludusaviTitle !== null
      && (typeof raw.ludusaviTitle !== 'string' || raw.ludusaviTitle.length > MAX_GAME_NAME)) {
    throw validationError(`${field}.ludusaviTitle must be a string of at most ${MAX_GAME_NAME} characters`, 'games');
  }
  const ludusaviTitle = raw.ludusaviTitle === undefined || raw.ludusaviTitle === null
    ? null : (sanitizeText(raw.ludusaviTitle, MAX_GAME_NAME) || null);
  if (raw.hasSaves !== undefined && typeof raw.hasSaves !== 'boolean') {
    throw validationError(`${field}.hasSaves must be a boolean`, 'games');
  }
  let saveBytes = null;
  if (raw.saveBytes !== undefined && raw.saveBytes !== null) {
    if (!Number.isSafeInteger(raw.saveBytes) || raw.saveBytes < 0 || raw.saveBytes > MAX_SAVE_BYTES) {
      throw validationError(`${field}.saveBytes must be a non-negative integer`, 'games');
    }
    saveBytes = raw.saveBytes;
  }
  return { key, name, source: raw.source, steamAppId, ludusaviTitle, hasSaves: raw.hasSaves === true, saveBytes };
}

// --- owner side (the browser) ----------------------------------------------------

function ownerView(row, now = Date.now()) {
  const lastSeen = row.last_seen_at ? new Date(row.last_seen_at).getTime() : null;
  return {
    id: row.id,
    name: row.name,
    createdAt: iso(row.created_at),
    lastSeenAt: iso(row.last_seen_at),
    online: lastSeen !== null && now - lastSeen <= ONLINE_WINDOW_MS,
    agentVersion: row.agent_version || null,
    ludusaviVersion: row.ludusavi_version || null,
    osVersion: row.os_version || null,
    summary: row.summary || null,
    installedGames: Number(row.game_count || 0),
  };
}

// Pair a computer: mint its token and create its row in ONE transaction, so neither can
// exist without the other. The caller (a browser-session route) has already confirmed
// the password. The plaintext token is in the result and nowhere else, ever again.
async function pair(userId, rawName) {
  const name = cleanName(rawName);
  return db.withTransaction(async (tx) => {
    // Serialises concurrent pairings by the same owner, so the cap below holds.
    const owner = await tx.query('SELECT id FROM users WHERE id = ? FOR UPDATE', [userId]);
    if (!owner.rows.length) throw serviceError(CODES.NOT_FOUND, 'User not found');
    const count = await tx.query('SELECT count(*)::int AS n FROM agents WHERE user_id = ?', [userId]);
    if (count.rows[0].n >= MAX_AGENTS_PER_USER) {
      throw serviceError(CODES.CONFLICT,
        `you already have ${MAX_AGENTS_PER_USER} paired computers; unpair one first`);
    }
    const taken = await tx.query('SELECT 1 FROM agents WHERE user_id = ? AND name = ?', [userId, name]);
    if (taken.rows.length) {
      throw serviceError(CODES.CONFLICT, `you already have a computer named '${name}'`, { field: 'name' });
    }
    const tokenName = `Agent · ${name}`;
    const minted = await authService.mintAgentToken(tx, { userId, name: tokenName }).catch((err) => {
      // The token is named after the computer. Say which token is in the way, so the user
      // is not told about a token they never knowingly created.
      if (err && err.code === CODES.CONFLICT) {
        throw serviceError(CODES.CONFLICT,
          `an API token named '${tokenName}' already exists; revoke or rename it in My Account, `
          + 'or pick another computer name', { field: 'name' });
      }
      throw err;
    });
    const inserted = await tx.query(
      `INSERT INTO agents (user_id, token_id, name) VALUES (?, ?, ?)
       RETURNING id, name, created_at, last_seen_at, agent_version, ludusavi_version, os_version, summary`,
      [userId, minted.id, name]
    );
    return { agent: ownerView(inserted.rows[0]), token: minted.token };
  });
}

async function listForOwner(userId) {
  const rows = await db.promises.all(
    `SELECT a.id, a.name, a.created_at, a.last_seen_at, a.agent_version, a.ludusavi_version,
            a.os_version, a.summary,
            (SELECT count(*) FROM agent_games g WHERE g.agent_id = a.id) AS game_count
       FROM agents a
      WHERE a.user_id = ?
      ORDER BY a.id ASC`,
    [userId]
  );
  const now = Date.now();
  return rows.map((row) => ownerView(row, now));
}

// What is installed on the owner's computers, each game linked to the library game it is
// (ROADMAP AG-4; the rule is library.linkInstalled). Feeds the Computers page and the
// library's "installed" badges. Owner-scoped by agent_games.user_id; every value the
// agent reported was validated and bounded when it arrived (R8), and the web app renders
// it as text only.
async function installedForOwner(userId) {
  const [games, rows] = await Promise.all([
    db.promises.all(
      `SELECT g.agent_id, a.name AS agent_name, g.game_key, g.name, g.source, g.steam_app_id,
              g.has_saves, g.save_bytes
         FROM agent_games g
         JOIN agents a ON a.id = g.agent_id AND a.user_id = g.user_id
        WHERE g.user_id = ?
        ORDER BY g.agent_id ASC, lower(g.name) ASC, g.game_key ASC`,
      [userId]),
    library.listLinkRows(userId),
  ]);
  return games.map((g) => {
    const link = library.linkInstalled(rows, { gameKey: g.game_key, steamAppId: g.steam_app_id, name: g.name });
    return {
      agentId: g.agent_id,
      agentName: g.agent_name,
      gameKey: g.game_key,
      name: g.name,
      source: g.source,
      hasSaves: !!g.has_saves,
      saveBytes: g.save_bytes == null ? null : Number(g.save_bytes),
      libraryGameId: link ? link.gameId : null,
      match: link ? link.match : null,
    };
  });
}

// Unpair: delete the TOKEN, owner-scoped in the same statement. The agents row and its
// installed-games list go with it through ON DELETE CASCADE, and the computer's next
// request is a 401.
async function unpair(userId, agentId) {
  const ctx = await db.promises.run(
    `DELETE FROM api_tokens
      WHERE id = (SELECT token_id FROM agents WHERE id = ? AND user_id = ?)
        AND user_id = ?`,
    [agentId, userId, userId]
  );
  if (ctx.changes === 0) throw serviceError(CODES.NOT_FOUND, 'Computer not found');
  return { unpaired: true };
}

// --- agent side (the token) ------------------------------------------------------

// The agent behind a token. A valid agent-scoped token with no row cannot be minted
// (pair() is one transaction), but if one existed it is refused, not served.
async function agentForToken(tokenId) {
  const row = await db.promises.get(
    `SELECT a.id, a.user_id, a.name, a.created_at, a.last_seen_at, u.username
       FROM agents a JOIN users u ON u.id = a.user_id
      WHERE a.token_id = ?`,
    [tokenId]
  );
  if (!row) throw serviceError(CODES.FORBIDDEN, 'this token is not paired with a computer');
  return row;
}

function agentView(row) {
  return {
    id: row.id,
    name: row.name,
    username: row.username,
    pairedAt: iso(row.created_at),
    lastSeenAt: iso(row.last_seen_at),
  };
}

async function self(tokenId) {
  return agentView(await agentForToken(tokenId));
}

// The heartbeat. Records when the agent was seen and what it reports about itself.
// ONE rule for every reported field: omitted (or null) keeps the last value.
// `commands` is where pending work from the web app will be delivered (AG-2b-3); it is
// in the response from the first release so the agent's parser never changes shape.
async function heartbeat(tokenId, body) {
  const input = body && typeof body === 'object' && !Array.isArray(body) ? body : {};
  const agentVersion = optionalVersion(input.agentVersion, 'agentVersion');
  const ludusaviVersion = optionalVersion(input.ludusaviVersion, 'ludusaviVersion');
  if (input.osVersion !== undefined && input.osVersion !== null
      && (typeof input.osVersion !== 'string' || input.osVersion.length > MAX_OS_VERSION)) {
    throw validationError(`osVersion must be a string of at most ${MAX_OS_VERSION} characters`, 'osVersion');
  }
  const osVersion = input.osVersion === undefined || input.osVersion === null
    ? null : (sanitizeText(input.osVersion, MAX_OS_VERSION) || null);
  const summary = normaliseSummary(input.summary);

  const row = await db.promises.get(
    `UPDATE agents
        SET last_seen_at = now(),
            agent_version = COALESCE(?, agent_version),
            ludusavi_version = COALESCE(?, ludusavi_version),
            os_version = COALESCE(?, os_version),
            summary = COALESCE(?::jsonb, summary)
      WHERE token_id = ?
      RETURNING id`,
    [agentVersion, ludusaviVersion, osVersion, summary === null ? null : JSON.stringify(summary), tokenId]
  );
  if (!row) throw serviceError(CODES.FORBIDDEN, 'this token is not paired with a computer');
  // Required here, not at the top: commands.js reads ONLINE_WINDOW_MS from this module, and
  // a top-level require in both directions would hand one of them a half-built exports.
  const commands = await require('./commands').claimForAgent(row.id);
  return { serverTime: new Date().toISOString(), commands };
}

// Replace this agent's installed-games list with the one reported. One transaction, so
// a reader sees the old list or the new one, never half of each.
async function reportGames(tokenId, body) {
  const list = body && Array.isArray(body.games) ? body.games : null;
  if (!list) throw validationError('games must be an array', 'games');
  if (list.length > MAX_GAMES) throw validationError(`at most ${MAX_GAMES} games per report`, 'games');
  const games = list.map(normaliseGame);
  const seen = new Set();
  for (const g of games) {
    if (seen.has(g.key)) throw validationError(`duplicate game key '${g.key}'`, 'games');
    seen.add(g.key);
  }

  await db.withTransaction(async (tx) => {
    // Looked up INSIDE the transaction and locked: two reports from one computer at once
    // then run one after the other, instead of both deleting and both inserting the same
    // keys into a primary-key violation.
    const found = await tx.query('SELECT id, user_id FROM agents WHERE token_id = ? FOR UPDATE', [tokenId]);
    if (!found.rows.length) throw serviceError(CODES.FORBIDDEN, 'this token is not paired with a computer');
    const agent = found.rows[0];
    await tx.query('DELETE FROM agent_games WHERE agent_id = ?', [agent.id]);
    if (games.length) {
      // One statement for the whole list: unnest over parallel arrays, every value bound.
      await tx.query(
        `INSERT INTO agent_games
           (agent_id, user_id, game_key, name, source, steam_app_id, ludusavi_title, has_saves, save_bytes)
         SELECT ?::int, ?::int, * FROM unnest(?::text[], ?::text[], ?::text[], ?::text[], ?::text[], ?::boolean[], ?::bigint[])`,
        [
          agent.id, agent.user_id,
          games.map((g) => g.key), games.map((g) => g.name), games.map((g) => g.source),
          games.map((g) => g.steamAppId), games.map((g) => g.ludusaviTitle),
          games.map((g) => g.hasSaves), games.map((g) => g.saveBytes),
        ]
      );
    }
  });
  return { stored: games.length };
}

module.exports = {
  installedForOwner,
  ONLINE_WINDOW_MS, MAX_AGENTS_PER_USER, MAX_GAMES, MAX_GAME_KEY, MAX_GAME_NAME, MAX_OS_VERSION,
  SOURCES, SUMMARY_COUNTS,
  normaliseSummary, normaliseGame, ownerView,
  pair, listForOwner, unpair, self, heartbeat, reportGames,
};
