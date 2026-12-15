// Remote commands for a paired computer (ROADMAP AG-2b part 3, agent/PLAN.md R4 and R9).
// Promise-based, no req/res: the browser routes check the session and (for a restore) the
// password, then call in here; the agent routes pass req.auth.tokenId and nothing else.
//
// THE RULES (R4):
//   - Creating a command: the computer AND the backup belong to the caller, and the
//     computer was seen within agent-presence.ONLINE_WINDOW_MS. An offline computer cannot be given
//     work -- the owner asked that the web app offer a restore only while the agent is up.
//   - One open command per computer at a time (pending or claimed): a second click is a
//     CONFLICT, never a queue of restores that would run back to back.
//   - Delivery is one atomic UPDATE ... WHERE agent_id = <the token's computer> AND
//     state = 'pending' AND expires_at > now() RETURNING: exactly once, only to its own
//     computer, never after it expired.
//   - A result is accepted once, from that computer, for a command it claimed.
//
// A command carries ids, never a path or a program (migration 010). What a restore may write
// on the computer is the AGENT's rule (R5), not something the server can widen.
//
// R9 (owner decision): no confirmation on the PC. The web app shows an "are you sure?"
// summary instead -- restoreSummary() is what it renders, so the dialog describes the SAME
// backup and computer this service will act on.

const db = require('../db');
const notifications = require('./notifications');
const { serviceError, CODES } = require('./errors');
const { ONLINE_WINDOW_MS } = require('./agent-presence');

const KINDS = Object.freeze(['restore', 'backup', 'rescan']);
const PENDING_TTL_MS = 5 * 60 * 1000;      // unclaimed for this long = never delivered
const CLAIMED_TTL_MS = 30 * 60 * 1000;     // claimed with no result for this long = timed out
// start() is refused this long after the claim, so a granted start always leaves the computer
// at least 10 minutes to replace the files and report before the claim reads as `timeout`
// (a restore that ran must never be recorded as timed out; AG-5 Architect review).
const START_DEADLINE_MS = 20 * 60 * 1000;
const MAX_LIST = 50;
// What a command's `state` can read as on the wire (the spec's AgentCommandStatus.state).
const STATES = Object.freeze(['pending', 'claimed', 'succeeded', 'failed']);
const MAX_GAME_KEY = 200;
// What an agent may report as the reason a command failed. CLOSED: the computer's free text
// never reaches the web app. `timeout` is the server's own, never accepted from an agent.
const ERROR_CODES = Object.freeze([
  'busy', 'game_running', 'unknown_game', 'ludusavi_missing', 'backup_failed',
  'download_failed', 'hash_mismatch', 'unsafe_archive', 'restore_failed', 'other',
]);

// Reasons only the SERVER writes, never accepted from an agent: the owner cancelled an open
// command, or deleted the backup an open restore named (migration 011's trigger). With
// `expired` and `timeout` (folded in on read) they complete what a client may see.
const SERVER_ERROR_CODES = Object.freeze(['cancelled', 'backup_deleted', 'expired', 'timeout']);

const iso = (v) => (v ? new Date(v).toISOString() : null);
const invalid = (message, field) => serviceError(CODES.VALIDATION, message, { field });
const notFound = (what) => serviceError(CODES.NOT_FOUND, `${what} not found`);
const positiveId = (v) => (Number.isInteger(v) && v > 0 ? v : null);

// What the owner sees. `state` folds the two time limits in, so no reader has to.
function commandView(row, now = Date.now()) {
  let state = row.state;
  let errorCode = row.error_code || null;
  if (state === 'pending' && new Date(row.expires_at).getTime() <= now) {
    state = 'failed'; errorCode = 'expired';
  } else if (state === 'claimed' && row.claimed_at && new Date(row.claimed_at).getTime() + CLAIMED_TTL_MS <= now) {
    state = 'failed'; errorCode = 'timeout';
  }
  return {
    id: Number(row.id),
    agentId: row.agent_id,
    kind: row.kind,
    backupId: row.backup_id || null,
    gameKey: row.game_key || null,
    state,
    errorCode,
    createdAt: iso(row.created_at),
    claimedAt: iso(row.claimed_at),
    // Set when the computer began replacing anything (a restore, AG-5): from then on the
    // command can no longer be cancelled from the web.
    startedAt: iso(row.started_at),
    finishedAt: iso(row.finished_at),
  };
}

// What the agent receives: ids and a key, nothing it could execute.
function agentView(row) {
  return {
    id: Number(row.id),
    kind: row.kind,
    backupId: row.backup_id || null,
    gameKey: row.game_key || null,
  };
}

// The caller's computer, locked, and whether it is online now. Another account's computer
// is the same NOT_FOUND as one that does not exist.
async function ownedAgent(tx, userId, agentId) {
  const res = await tx.query(
    `SELECT id, name, (last_seen_at IS NOT NULL AND last_seen_at > now() - (? * interval '1 millisecond')) AS online
       FROM agents WHERE id = ? AND user_id = ? FOR UPDATE`,
    [ONLINE_WINDOW_MS, agentId, userId]);
  if (!res.rows.length) throw notFound('Computer');
  return res.rows[0];
}

async function ownedBackup(q, userId, backupId) {
  const res = await q('SELECT id, game_key, game_name, size_bytes, agent_name, created_at FROM save_backups WHERE id = ? AND user_id = ?',
    [backupId, userId]);
  if (!res.rows.length) throw notFound('Backup');
  return res.rows[0];
}

// Queue one command. The computer row is locked first, so two clicks serialise and the
// second sees the first as open.
// A RESTORE overwrites saves on the computer, so it needs the caller's password re-checked
// (R4). The check itself is sudo mode in index.js (withPasswordConfirmed, the one
// implementation); this refuses a restore that did not come through it, so a new route
// cannot forget it.
// The request's SHAPE, checked with no database and no password. Exported so the route can
// refuse a malformed restore BEFORE sudo mode spends a password attempt on it (CISO and
// Architect review, PR #38); create() runs it again, so no caller can skip it.
function parseCreate(body) {
  const b = body && typeof body === 'object' && !Array.isArray(body) ? body : {};
  const kind = b.kind;
  if (!KINDS.includes(kind)) throw invalid(`kind must be one of: ${KINDS.join(', ')}`, 'kind');
  let backupId = null;
  let gameKey = null;
  if (kind === 'restore') {
    backupId = positiveId(b.backupId);
    if (!backupId) throw invalid('backupId is required for a restore', 'backupId');
  } else if (kind === 'backup') {
    gameKey = typeof b.gameKey === 'string' ? b.gameKey.trim() : '';
    if (!gameKey || gameKey.length > MAX_GAME_KEY || /[\u0000-\u001f\u007f-\u009f]/.test(gameKey)) {
      throw invalid(`gameKey must be 1-${MAX_GAME_KEY} printable characters`, 'gameKey');
    }
  }
  return { kind, backupId, gameKey };
}

async function create(userId, agentId, body, { passwordConfirmed = false } = {}) {
  const parsed = parseCreate(body);
  const { kind, backupId } = parsed;
  let { gameKey } = parsed;
  if (kind === 'restore' && passwordConfirmed !== true) {
    throw serviceError(CODES.FORBIDDEN, 'a restore needs your password');
  }
  const aId = positiveId(agentId);
  if (!aId) throw notFound('Computer');

  const queued = await db.withTransaction(async (tx) => {
    const q = (sql, p) => tx.query(sql, p);
    const agent = await ownedAgent(tx, userId, aId);
    const backup = kind === 'restore' ? await ownedBackup(q, userId, backupId) : null;
    if (backup) gameKey = backup.game_key;
    if (!agent.online) {
      throw serviceError(CODES.CONFLICT, `${agent.name} is offline; a command can only be sent to a computer that is online`);
    }
    const open = await tx.query(
      `SELECT 1 FROM agent_commands c WHERE c.agent_id = ? AND ${OPEN_COMMAND_SQL('c')} LIMIT 1`,
      [aId, CLAIMED_TTL_MS]);
    if (open.rows.length) {
      throw serviceError(CODES.CONFLICT, `${agent.name} is already working on a command; wait for it to finish`);
    }
    let inserted;
    try {
      inserted = await tx.query(
        `INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, game_key, expires_at)
         VALUES (?, ?, ?, ?, ?, now() + (? * interval '1 millisecond')) RETURNING *`,
        [userId, aId, kind, backupId, gameKey, PENDING_TTL_MS]);
    } catch (err) {
      // The backup went (retention, or a delete) after ownedBackup read it: the same
      // NOT_FOUND as a backup that was never there, not a 500.
      if (err.code === '23503' && backupId !== null) throw serviceError(CODES.NOT_FOUND, 'Backup not found');
      throw err;
    }
    return { view: commandView(inserted.rows[0]), agentName: agent.name, backup };
  });
  // R4 (CISO): a restore is announced on the owner's own channels. With no confirmation on
  // the PC (R9), this is how a restore queued with a stolen session and password is seen.
  // AFTER the commit, and never awaited into the answer: a notice is a side effect and must
  // not fail, or slow, the request it reports (notifications.dispatch never rejects).
  if (kind === 'restore') {
    void notifyRestoreQueued(userId, queued.agentName, queued.backup).catch(() => {});
  }
  return queued.view;
}

async function notifyRestoreQueued(userId, computerName, backup) {
  const owner = await db.promises.get('SELECT username FROM users WHERE id = ?', [userId]);
  if (!owner || !backup) return;
  await notifications.notifyRemoteRestore(owner.username, {
    gameName: backup.game_name,
    computerName,
    backupCreatedAt: iso(backup.created_at),
    madeOn: backup.agent_name || null,
  });
}

// What the "are you sure?" dialog says (R9), read from the same rows create() will use.
async function restoreSummary(userId, agentId, backupId) {
  const aId = positiveId(agentId);
  const bId = positiveId(backupId);
  if (!aId) throw notFound('Computer');
  if (!bId) throw notFound('Backup');
  const q = async (sql, p) => ({ rows: await db.promises.all(sql, p) });
  const agents = await q(
    `SELECT id, name, (last_seen_at IS NOT NULL AND last_seen_at > now() - (? * interval '1 millisecond')) AS online
       FROM agents WHERE id = ? AND user_id = ?`, [ONLINE_WINDOW_MS, aId, userId]);
  if (!agents.rows.length) throw notFound('Computer');
  const backup = await ownedBackup(q, userId, bId);
  const installed = await q('SELECT 1 FROM agent_games WHERE agent_id = ? AND game_key = ? LIMIT 1', [aId, backup.game_key]);
  return {
    computer: { id: agents.rows[0].id, name: agents.rows[0].name, online: !!agents.rows[0].online },
    backup: {
      id: backup.id,
      gameKey: backup.game_key,
      gameName: backup.game_name,
      sizeBytes: Number(backup.size_bytes),
      madeOn: backup.agent_name || null,
      createdAt: iso(backup.created_at),
    },
    installedOnComputer: installed.rows.length > 0,
    // Stated by the server so every client says the same thing.
    effects: [
      'The game\'s current saves on this computer are backed up first.',
      'Then they are replaced by this backup.',
      'Close the game on that computer before restoring.',
    ],
  };
}

async function listForOwner(userId, { agentId } = {}) {
  const params = [userId];
  let where = 'user_id = ?';
  if (agentId !== undefined) {
    const aId = positiveId(agentId);
    if (!aId) throw notFound('Computer');
    where += ' AND agent_id = ?';
    params.push(aId);
  }
  const rows = await db.promises.all(
    `SELECT * FROM agent_commands WHERE ${where} ORDER BY created_at DESC, id DESC LIMIT ${MAX_LIST}`, params);
  return rows.map((r) => commandView(r));
}

// The owner withdraws an OPEN command (pending, or claimed and not timed out). This is how a
// computer that claimed a command and never answered stops blocking new ones before its
// 30 minutes are up. A command the computer has STARTED (start() below, before a restore
// replaces anything) cannot be cancelled: the restore is happening, and recording it as
// cancelled would make the history untrue (Architect, PR #42). Otherwise the computer's
// later start or report finds nothing to update and gets NOT_FOUND, which the agent reads as
// "no longer open on the web" and, for a restore, stops before touching a file.
async function cancel(userId, commandId) {
  const id = positiveId(commandId);
  if (!id) throw notFound('Command');
  const row = await db.promises.get(
    `UPDATE agent_commands SET state = 'failed', error_code = 'cancelled', finished_at = now()
      WHERE id = ? AND user_id = ?
        AND ((state = 'pending' AND expires_at > now())
          OR (state = 'claimed' AND started_at IS NULL AND claimed_at > now() - (? * interval '1 millisecond')))
      RETURNING *`, [id, userId, CLAIMED_TTL_MS]);
  if (row) return commandView(row);
  const exists = await db.promises.get(
    `SELECT (state = 'claimed' AND started_at IS NOT NULL AND claimed_at > now() - (? * interval '1 millisecond')) AS running
       FROM agent_commands WHERE id = ? AND user_id = ?`, [CLAIMED_TTL_MS, id, userId]);
  if (!exists) throw notFound('Command');
  if (exists.running) throw serviceError(CODES.CONFLICT, 'The computer has already started it; it can no longer be cancelled');
  throw serviceError(CODES.CONFLICT, 'That request has already finished');
}

// Delivery. Called by the heartbeat: claims every pending command for THIS computer in one
// statement, so a command is delivered once even when two heartbeats race.
async function claimForAgent(agentId) {
  const rows = await db.promises.all(
    `UPDATE agent_commands SET state = 'claimed', claimed_at = now()
      WHERE agent_id = ? AND state = 'pending' AND expires_at > now()
      RETURNING *`, [agentId]);
  return rows.sort((a, b) => Number(a.id) - Number(b.id)).map(agentView);
}

// The computer asks to begin the destructive part of a command it claimed (a restore, right
// before it replaces any file; AG-5). Granted once, to THIS computer, for an open command:
// after it, cancel() refuses. A command the owner cancelled, or one that timed out, is
// NOT_FOUND -- the agent then stops without touching anything. A retry of a start that
// already landed (its response was lost) gets the same answer again.
async function start(tokenId, commandId) {
  const id = positiveId(commandId);
  if (!id) throw notFound('Command');
  const row = await db.promises.get(
    `UPDATE agent_commands c SET started_at = COALESCE(c.started_at, now())
       FROM agents a
      WHERE c.id = ? AND c.agent_id = a.id AND a.token_id = ?
        AND c.state = 'claimed'
        AND (c.started_at IS NOT NULL OR c.claimed_at > now() - (? * interval '1 millisecond'))
        AND c.claimed_at > now() - (? * interval '1 millisecond')
      RETURNING c.*`,
    [id, tokenId, START_DEADLINE_MS, CLAIMED_TTL_MS]);
  if (!row) throw notFound('Command');
  return commandView(row);
}

// Inside the transaction that deletes a backup (saves.deleteForOwner), BEFORE the DELETE:
// a restore of it that the computer has STARTED is replacing the saves right now, so the
// delete is refused. Otherwise migration 011's trigger would fail it as `backup_deleted`
// while the saves were in fact replaced. Every open claimed restore of the backup is locked,
// started or not, so a start() cannot land between this check and the trigger: the two
// have exactly one winner (a start that loses then reads the row as failed: not_found).
async function refuseDeletingRunningRestore(tx, userId, backupId) {
  const open = await tx.query(
    `SELECT id, started_at FROM agent_commands
      WHERE backup_id = ? AND user_id = ? AND kind = 'restore' AND state = 'claimed'
        AND claimed_at > now() - (? * interval '1 millisecond')
      FOR UPDATE`,
    [backupId, userId, CLAIMED_TTL_MS]);
  if (open.rows.some((r) => r.started_at)) {
    throw serviceError(CODES.CONFLICT, 'A restore of this backup is running on a computer; it can be deleted once that finishes.');
  }
}

// The computer's report. Once, for a command THIS computer claimed and has not timed out.
async function reportResult(tokenId, commandId, body) {
  const id = positiveId(commandId);
  if (!id) throw notFound('Command');
  const b = body && typeof body === 'object' && !Array.isArray(body) ? body : {};
  const unknown = Object.keys(b).filter((k) => k !== 'state' && k !== 'errorCode');
  if (unknown.length) throw invalid('unknown field in the result', 'body');
  if (b.state !== 'succeeded' && b.state !== 'failed') throw invalid('state must be succeeded or failed', 'state');
  let errorCode = null;
  if (b.state === 'failed') {
    errorCode = b.errorCode === undefined || b.errorCode === null ? 'other' : b.errorCode;
    if (!ERROR_CODES.includes(errorCode)) throw invalid(`errorCode must be one of: ${ERROR_CODES.join(', ')}`, 'errorCode');
  } else if (b.errorCode !== undefined && b.errorCode !== null) {
    throw invalid('errorCode is only for a failed command', 'errorCode');
  }
  const row = await db.promises.get(
    `UPDATE agent_commands c SET state = ?, error_code = ?, finished_at = now()
       FROM agents a
      WHERE c.id = ? AND c.agent_id = a.id AND a.token_id = ?
        AND c.state = 'claimed' AND c.claimed_at > now() - (? * interval '1 millisecond')
      RETURNING c.*`,
    [b.state, errorCode, id, tokenId, CLAIMED_TTL_MS]);
  if (row) return commandView(row);
  // A RETRY of a report that already landed (its response was lost) gets the stored row, not
  // a 404 the agent would read as "not yours" (Architect, PR #38). Same token, same outcome
  // only: a different outcome for a finished command is still NOT_FOUND.
  const done = await db.promises.get(
    `SELECT c.* FROM agent_commands c JOIN agents a ON c.agent_id = a.id
      WHERE c.id = ? AND a.token_id = ? AND c.state = ? AND c.error_code IS NOT DISTINCT FROM ?`,
    [id, tokenId, b.state, errorCode]);
  if (!done) throw notFound('Command');
  return commandView(done);
}

// The ONE "is this command still open?" rule, as SQL over a table alias: pending and not
// expired, or claimed and not timed out (expired/timeout are never written back, so the
// stored state alone is not enough). Binds ONE parameter, CLAIMED_TTL_MS. Used by create()
// here and by saves.js#applyRetention, so the two cannot disagree (Architect, AG-6).
function OPEN_COMMAND_SQL(a) {
  if (!/^[a-z]$/.test(a)) throw new Error('bad alias');
  return `((${a}.state = 'pending' AND ${a}.expires_at > now())
            OR (${a}.state = 'claimed' AND ${a}.claimed_at > now() - (? * interval '1 millisecond')))`;
}

module.exports = {
  OPEN_COMMAND_SQL,
  KINDS, PENDING_TTL_MS, CLAIMED_TTL_MS, START_DEADLINE_MS, ERROR_CODES, SERVER_ERROR_CODES, STATES,
  commandView, agentView,
  parseCreate, create, restoreSummary, listForOwner, cancel, start, claimForAgent, reportResult,
  refuseDeletingRunningRestore,
};
