// Game-save backups on the server: chunked upload, storage, listing, download, deletion
// and the sweeper (ROADMAP AG-2b part 2, agent/PLAN.md R3 and R7). Promise-based, no
// req/res: the route adapters stream the download and that is all they do.
//
// STORAGE. One file per owner and content: <SAVES_DIR>/<user_id>/<sha256>. Every path is
// built here from an integer user id and a hash this server computed, so no request can
// name a path. De-duplicated per OWNER only (R3): the path contains the owner, so a
// backup row can never point at another user's blob.
//
// THE HASH IS THE SERVER'S. An upload declares its size and SHA-256 up front (so the
// quota and the disk floor are checked before a byte arrives), but on completion the
// server hashes the bytes it actually received and refuses on any mismatch. The server
// never answers "already stored, skip the upload": that would reveal whether a hash
// exists, and trusting a declared hash would let a caller claim content it never sent.
//
// NEVER PARSED. An uploaded archive is stored and returned byte for byte; the server
// does not open, extract or inspect it (R3). Restore safety is the agent's job (R5).
//
// LOCKING. Everything that adds or removes a blob for an owner holds
// pg_advisory_xact_lock(LOCKS.SAVE_BLOBS, user_id), so the sweeper can never delete a
// blob between its link into place and the COMMIT of the row that points at it.
//
// FILES CHANGE ONLY IN A WAY A ROLLBACK CANNOT STRAND. A transaction may ADD a hard link
// (a rollback leaves an unreferenced blob, which the sweeper removes), but nothing is
// deleted until the transaction that decided it has committed. Deleting inside one and
// then rolling back left a row with no file behind it (Architect review, PR #37).

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const db = require('../db');
const { serviceError, CODES } = require('./errors');
const { sanitizeText } = require('../user-rules');
const library = require('./library');
const commands = require('./commands');

const CHUNK_SIZE = 8 * 1024 * 1024;           // R7: ~8 MB; nginx allows 9 MB on the chunk route
const MAX_BACKUP_BYTES = 1024 * 1024 * 1024;  // 1 GiB per backup: 128 chunks
// Quotas are in DECIMAL units, as every byte count the web app and the agent window show
// (agentText.js#formatBytes): a 5 GiB default read "5.4 GB" on the Computers page.
const DEFAULT_QUOTA_BYTES = 5 * 1000 ** 3;    // 5 GB per owner (agent/PLAN.md default)
const FREE_DISK_FLOOR_BYTES = 5 * 1024 ** 3;  // the UP-25 floor: never fill the host's disk
const UPLOAD_IDLE_MS = 60 * 60 * 1000;        // an upload with no chunk for an hour is abandoned
const MAX_UPLOADS_PER_AGENT = 3;
const TRIGGERS = Object.freeze(['manual', 'scheduled', 'after_exit', 'before_restore']);
const MAX_GAME_KEY = 200;
const MAX_GAME_NAME = 200;
const MAX_SOURCE_ROOT = 260;                  // a Windows MAX_PATH
const MAX_LIST = 500;
// RETENTION (AG-6): each game keeps its newest KEEP_PER_GAME unpinned backups; pinned ones
// are kept whatever their age, and nothing younger than RETENTION_FLOOR_MS is ever pruned.
// Applied when a backup completes, in the same transaction.
const KEEP_PER_GAME = 10;
const RETENTION_FLOOR_MS = 7 * 24 * 60 * 60 * 1000;
const MAX_QUOTA_BYTES = 1000 ** 4;            // 1 TB: inside migration 013's 1 TiB CHECK

// SAVES_MIN_FREE_BYTES overrides the floor, read at call time. Not passed by either
// compose file (test/runtime.test.js NOT_PASSED): it exists for the integration test,
// which runs on a tmpfs that may hold less than 5 GB. Anything not a non-negative integer
// is ignored.
function freeDiskFloor() {
  const raw = process.env.SAVES_MIN_FREE_BYTES;
  return raw !== undefined && /^[0-9]{1,16}$/.test(raw) ? Number(raw) : FREE_DISK_FLOOR_BYTES;
}

const SHA256_RE = /^[0-9a-f]{64}$/;
const UPLOAD_ID_RE = /^[0-9a-f]{32}$/;
const STAGING = '.staging';
const UPLOAD_FIELDS = new Set(['gameKey', 'gameName', 'sizeBytes', 'sha256', 'trigger', 'sourceRoot']);
const STAGING_GRACE_MS = 10 * 60 * 1000;    // a staging file with no row younger than this is left alone

const iso = (v) => (v ? new Date(v).toISOString() : null);
const invalid = (message, field) => serviceError(CODES.VALIDATION, message, { field });
const notFound = (what) => serviceError(CODES.NOT_FOUND, `${what} not found`);

// --- the volume -------------------------------------------------------------------

// Read at call time, not module load, so a test can point it at a scratch directory.
function savesDir() {
  const dir = process.env.SAVES_DIR;
  return dir ? path.resolve(dir) : null;
}

// Is the saves volume there and writable? Checked per operation: cheap, and an operator
// fixing the mount must not need a restart to be noticed.
function requireStorage() {
  const dir = savesDir();
  if (!dir) throw serviceError(CODES.STORAGE_UNAVAILABLE, 'save storage is not configured on this server');
  try {
    fs.accessSync(dir, fs.constants.W_OK);
  } catch {
    throw serviceError(CODES.STORAGE_UNAVAILABLE, 'save storage is not available on this server');
  }
  return dir;
}

function freeBytes(dir) {
  const st = fs.statfsSync(dir);
  return Number(st.bavail) * Number(st.bsize);
}

// Built ONLY from validated parts: an integer id and a hex hash or upload id.
function blobPath(dir, userId, sha256) {
  if (!Number.isInteger(userId) || userId <= 0 || !SHA256_RE.test(sha256)) throw new Error('bad blob address');
  // Every part is validated on the line above: a positive integer, and 64 or 32 hex
  // characters. No '/', '.' or separator can reach the join, so it cannot leave `dir`.
  // nosemgrep: javascript.lang.security.audit.path-traversal.path-join-resolve-traversal.path-join-resolve-traversal
  return path.join(dir, String(userId), sha256);
}
function stagingPath(dir, uploadId) {
  if (!UPLOAD_ID_RE.test(uploadId)) throw new Error('bad upload id');
  // Every part is validated on the line above: a positive integer, and 64 or 32 hex
  // characters. No '/', '.' or separator can reach the join, so it cannot leave `dir`.
  // nosemgrep: javascript.lang.security.audit.path-traversal.path-join-resolve-traversal.path-join-resolve-traversal
  return path.join(dir, STAGING, uploadId);
}

async function hashFile(file) {
  const hash = crypto.createHash('sha256');
  let size = 0;
  await new Promise((resolve, reject) => {
    fs.createReadStream(file)
      .on('data', (chunk) => { size += chunk.length; hash.update(chunk); })
      .on('end', resolve)
      .on('error', reject);
  });
  return { size, sha256: hash.digest('hex') };
}

// A staging file that has gone (the sweeper, an operator) is a NOT_FOUND upload, so the
// agent starts a fresh one instead of retrying a 500 until the row expires.
async function openStaged(file, flags) {
  try { return await fs.promises.open(file, flags); } catch (err) {
    if (err.code === 'ENOENT') throw notFound('Upload');
    throw err;
  }
}

async function unlinkQuietly(file) {
  try { await fs.promises.unlink(file); } catch (err) { if (err.code !== 'ENOENT') throw err; }
}

// --- the agent behind a token -----------------------------------------------------

async function agentFor(q, tokenId, { lock = false } = {}) {
  const { rows: [row] } = await q(`SELECT id, user_id, name FROM agents WHERE token_id = ?${lock ? ' FOR UPDATE' : ''}`, [tokenId]);
  if (!row) throw serviceError(CODES.FORBIDDEN, 'this token is not paired with a computer');
  return row;
}
const viaPool = async (sql, params) => ({ rows: await db.promises.all(sql, params) });

// --- validation -------------------------------------------------------------------

function normaliseUpload(body) {
  const b = body && typeof body === 'object' && !Array.isArray(body) ? body : {};
  const unknown = Object.keys(b).filter((k) => !UPLOAD_FIELDS.has(k));
  // The caller's key is never echoed back (Architect review, PR #37): it is attacker-chosen
  // text that would otherwise reach logs and a problem+json `detail` verbatim.
  if (unknown.length) throw invalid('the upload has a field this server does not accept', 'body');
  const gameKey = typeof b.gameKey === 'string' ? b.gameKey.trim() : '';
  if (!gameKey || gameKey.length > MAX_GAME_KEY || /[\u0000-\u001f\u007f-\u009f]/.test(gameKey)) {
    throw invalid(`gameKey must be 1-${MAX_GAME_KEY} printable characters`, 'gameKey');
  }
  if (typeof b.gameName !== 'string' || b.gameName.length > MAX_GAME_NAME) {
    throw invalid(`gameName must be a string of at most ${MAX_GAME_NAME} characters`, 'gameName');
  }
  const gameName = sanitizeText(b.gameName, MAX_GAME_NAME);
  if (!gameName) throw invalid('gameName is required', 'gameName');
  if (!Number.isSafeInteger(b.sizeBytes) || b.sizeBytes <= 0) throw invalid('sizeBytes must be a positive integer', 'sizeBytes');
  if (b.sizeBytes > MAX_BACKUP_BYTES) {
    throw serviceError(CODES.PAYLOAD_TOO_LARGE, `a backup may be at most ${MAX_BACKUP_BYTES} bytes`, { field: 'sizeBytes' });
  }
  const sha256 = typeof b.sha256 === 'string' ? b.sha256.toLowerCase() : '';
  if (!SHA256_RE.test(sha256)) throw invalid('sha256 must be 64 hex characters', 'sha256');
  const trigger = b.trigger === undefined ? 'manual' : b.trigger;
  if (!TRIGGERS.includes(trigger)) throw invalid(`trigger must be one of: ${TRIGGERS.join(', ')}`, 'trigger');
  let sourceRoot = null;
  if (b.sourceRoot !== undefined && b.sourceRoot !== null) {
    if (typeof b.sourceRoot !== 'string' || b.sourceRoot.length > MAX_SOURCE_ROOT) {
      throw invalid(`sourceRoot must be a string of at most ${MAX_SOURCE_ROOT} characters`, 'sourceRoot');
    }
    sourceRoot = sanitizeText(b.sourceRoot, MAX_SOURCE_ROOT) || null;
  }
  return { gameKey, gameName, sizeBytes: b.sizeBytes, sha256, trigger, sourceRoot };
}

const chunkCountFor = (size) => Math.ceil(size / CHUNK_SIZE);
const chunkLength = (size, count, index) => (index < count - 1 ? CHUNK_SIZE : size - CHUNK_SIZE * (count - 1));

// --- usage ------------------------------------------------------------------------

// Stored bytes count each distinct blob ONCE (that is what is on disk); uploads are
// reserved at their declared size until their ROW is gone -- an expired upload's staging
// file stays on disk until the sweeper runs, so it keeps counting until then.
// The quota is the account's own row in save_quotas (an administrator set it), else the
// default.
async function usage(q, userId) {
  const res = await q(
    `SELECT
       COALESCE((SELECT sum(size_bytes) FROM (SELECT DISTINCT sha256, size_bytes FROM save_backups WHERE user_id = ?) b), 0)::bigint AS stored,
       COALESCE((SELECT sum(size_bytes) FROM save_uploads WHERE user_id = ?), 0)::bigint AS reserved,
       (SELECT quota_bytes FROM save_quotas WHERE user_id = ?) AS quota`,
    [userId, userId, userId]);
  const row = res.rows[0];
  const custom = row.quota !== null && row.quota !== undefined;
  const quotaBytes = custom ? Number(row.quota) : DEFAULT_QUOTA_BYTES;
  return { storedBytes: Number(row.stored), reservedBytes: Number(row.reserved), quotaBytes, custom };
}

// "5 GB", "500 MB": the quota as the refusal states it, in the web app's decimal units.
// Rounding to whole GB said a 500 MB quota was "1 GB".
function quotaText(bytes) {
  if (bytes >= 1000 ** 3) return `${+(bytes / 1000 ** 3).toFixed(1)} GB`;
  return `${Math.round(bytes / 1000 ** 2)} MB`;
}

// --- the upload -------------------------------------------------------------------

async function createUpload(tokenId, body) {
  const input = normaliseUpload(body);
  const dir = requireStorage();
  return db.withTransaction(async (tx) => {
    const q = (sql, params) => tx.query(sql, params);
    const agent = await agentFor(q, tokenId, { lock: true });
    await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, agent.user_id]);
    const active = await tx.query('SELECT count(*)::int AS n FROM save_uploads WHERE agent_id = ? AND expires_at > now()', [agent.id]);
    if (active.rows[0].n >= MAX_UPLOADS_PER_AGENT) {
      throw serviceError(CODES.CONFLICT, `this computer already has ${MAX_UPLOADS_PER_AGENT} uploads in progress`);
    }
    const use = await usage(q, agent.user_id);
    if (use.storedBytes + use.reservedBytes + input.sizeBytes > use.quotaBytes) {
      throw serviceError(CODES.QUOTA_EXCEEDED,
        `this backup would take your saves past your ${quotaText(use.quotaBytes)} quota; delete old backups first`);
    }
    // Every owner's uploads in progress will land on the same disk: count them too.
    const pending = await tx.query('SELECT COALESCE(sum(size_bytes), 0)::bigint AS n FROM save_uploads', []);
    if (freeBytes(dir) - Number(pending.rows[0].n) - input.sizeBytes < freeDiskFloor()) {
      console.warn('[Saves] Refused an upload: the saves volume is below its free-space floor.');
      throw serviceError(CODES.STORAGE_UNAVAILABLE, 'the server is low on disk space; try again later');
    }
    const id = crypto.randomBytes(16).toString('hex');
    const chunkCount = chunkCountFor(input.sizeBytes);
    const expires = new Date(Date.now() + UPLOAD_IDLE_MS);
    await fs.promises.mkdir(path.join(dir, STAGING), { recursive: true, mode: 0o700 });
    // 'wx': a fresh file, never an existing one (the id is random; this is belt and braces).
    const fh = await fs.promises.open(stagingPath(dir, id), 'wx', 0o600);
    await fh.close();
    await tx.query(
      `INSERT INTO save_uploads (id, user_id, agent_id, game_key, game_name, size_bytes, sha256, source_root, trigger, chunk_count, expires_at)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)`,
      [id, agent.user_id, agent.id, input.gameKey, input.gameName, input.sizeBytes, input.sha256,
        input.sourceRoot, input.trigger, chunkCount, expires.toISOString()]);
    return { uploadId: id, chunkSize: CHUNK_SIZE, chunkCount, expiresAt: expires.toISOString() };
  });
}

// The upload row, locked, for THIS computer only. Another computer's upload id, an
// expired one and an unknown one are the same NOT_FOUND.
async function lockedUpload(tx, agentId, uploadId) {
  if (typeof uploadId !== 'string' || !UPLOAD_ID_RE.test(uploadId)) throw notFound('Upload');
  const res = await tx.query(
    'SELECT * FROM save_uploads WHERE id = ? AND agent_id = ? AND expires_at > now() FOR UPDATE',
    [uploadId, agentId]);
  if (!res.rows.length) throw notFound('Upload');
  return res.rows[0];
}

// Write one chunk at its offset. The row lock serialises this against the completion,
// so the bytes cannot change while they are being hashed.
async function putChunk(tokenId, uploadId, rawIndex, bytes) {
  const dir = requireStorage();
  const index = /^[0-9]{1,4}$/.test(String(rawIndex)) ? Number(rawIndex) : -1;
  if (!Buffer.isBuffer(bytes)) throw invalid('a chunk is sent as application/octet-stream', 'body');
  return db.withTransaction(async (tx) => {
    const agent = await agentFor((sql, p) => tx.query(sql, p), tokenId);
    const up = await lockedUpload(tx, agent.id, uploadId);
    if (index < 0 || index >= up.chunk_count) throw invalid(`chunk index must be 0-${up.chunk_count - 1}`, 'index');
    const expected = chunkLength(Number(up.size_bytes), up.chunk_count, index);
    if (bytes.length !== expected) throw invalid(`chunk ${index} must be exactly ${expected} bytes`, 'body');
    if (up.completing) throw serviceError(CODES.CONFLICT, 'this upload is being completed');
    const fh = await openStaged(stagingPath(dir, up.id), 'r+');
    try {
      await fh.write(bytes, 0, bytes.length, index * CHUNK_SIZE);
    } finally {
      await fh.close();
    }
    await tx.query(
      `UPDATE save_uploads
          SET received = ARRAY(SELECT DISTINCT x FROM unnest(array_append(received, ?::int)) AS x ORDER BY x),
              expires_at = ?
        WHERE id = ?`,
      [index, new Date(Date.now() + UPLOAD_IDLE_MS).toISOString(), up.id]);
    return { received: index };
  });
}

function backupView(row) {
  return {
    id: row.id,
    gameKey: row.game_key,
    gameName: row.game_name,
    sizeBytes: Number(row.size_bytes),
    sha256: row.sha256,
    agentName: row.agent_name || null,
    sourceRoot: row.source_root || null,
    trigger: row.trigger,
    pinned: !!row.pinned,
    createdAt: iso(row.created_at),
  };
}

// Finish, in three steps so nothing slow runs under a lock and no file is removed
// before the transaction deciding it commits:
//   1. a short transaction: every chunk present; mark the upload `completing`, which
//      refuses further chunks, so the bytes cannot change while they are hashed;
//   2. hash the staged file with NO transaction open (up to 1 GiB);
//   3. a short transaction under the owner's blob lock: hard-link the staged file into
//      place (or find the owner already has that content), insert the backup, delete the
//      upload. Only AFTER it commits is the staged name unlinked.
// A rollback in step 3 leaves the staged file and the upload row as they were (retry
// works) and at worst an unreferenced blob for the sweeper.
async function completeUpload(tokenId, uploadId) {
  const dir = requireStorage();
  const up = await db.withTransaction(async (tx) => {
    const agent = await agentFor((sql, p) => tx.query(sql, p), tokenId);
    const row = await lockedUpload(tx, agent.id, uploadId);
    const missing = [];
    const have = new Set(row.received || []);
    for (let i = 0; i < row.chunk_count && missing.length < 20; i++) if (!have.has(i)) missing.push(i);
    if (missing.length) throw invalid(`chunks not received yet: ${missing.join(', ')}`, 'chunks');
    await tx.query('UPDATE save_uploads SET completing = true, expires_at = ? WHERE id = ?',
      [new Date(Date.now() + UPLOAD_IDLE_MS).toISOString(), row.id]);
    return { ...row, agent };
  });

  const staged = stagingPath(dir, up.id);
  const spend = () => db.promises.run('DELETE FROM save_uploads WHERE id = ?', [up.id]);
  let actual;
  try {
    actual = await hashFile(staged);
  } catch (err) {
    if (err.code !== 'ENOENT') throw err;
    await spend();
    throw notFound('Upload');
  }
  if (actual.size !== Number(up.size_bytes) || actual.sha256 !== up.sha256) {
    // The upload is spent: committed first, then the file goes, then the caller hears.
    await spend();
    await unlinkQuietly(staged);
    throw invalid('the uploaded bytes do not match the declared size and sha256; start a new upload', 'sha256');
  }

  const { agent } = up;
  const backup = await db.withTransaction(async (tx) => {
    await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, agent.user_id]);
    // Still ours, still there: a concurrent completion of the same upload may have won.
    await lockedUpload(tx, agent.id, up.id);
    const target = blobPath(dir, agent.user_id, up.sha256);
    await fs.promises.mkdir(path.dirname(target), { recursive: true, mode: 0o700 });
    try {
      await fs.promises.link(staged, target);
    } catch (err) {
      if (err.code === 'ENOENT') throw notFound('Upload');
      if (err.code !== 'EEXIST') throw err; // the owner already has this exact content
    }
    // The same content as THIS COMPUTER's newest backup of the game is that backup, not a
    // new one (AG-6, CISO): otherwise re-sending one save ten times would push every older
    // backup out of retention. Scoped to the computer, like retention, so the answer never
    // names another computer's row (Architect). FOR KEY SHARE: a delete of that row waits
    // for this commit, so a safety backup answered this way is still stored (CISO).
    // The answer's createdAt is then when that content was FIRST stored, not now.
    const newest = await tx.query(
      `SELECT * FROM save_backups WHERE user_id = ? AND agent_id = ? AND game_key = ?
        ORDER BY created_at DESC, id DESC LIMIT 1 FOR KEY SHARE`, [agent.user_id, agent.id, up.game_key]);
    if (newest.rows.length && newest.rows[0].sha256 === up.sha256) {
      await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
      return { view: backupView(newest.rows[0]), pruned: [] };
    }
    const inserted = await tx.query(
      `INSERT INTO save_backups (user_id, agent_id, agent_name, game_key, game_name, size_bytes, sha256, source_root, trigger)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?) RETURNING *`,
      [agent.user_id, agent.id, agent.name, up.game_key, up.game_name, up.size_bytes, up.sha256, up.source_root, up.trigger]);
    await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
    const pruned = await applyRetention(tx, agent.user_id, agent.id, up.game_key);
    return { view: backupView(inserted.rows[0]), pruned };
  });
  await unlinkQuietly(staged);
  // Only after the commit, and each under the owner's lock with its own re-check.
  for (const sha of backup.pruned) {
    await removeIfUnreferenced(dir, agent.user_id, sha).catch((err) => {
      console.error('[Saves] Could not remove a pruned blob (the sweeper will):', err.message);
    });
  }
  return backup.view;
}

// Retention (AG-6): delete this game's unpinned backups beyond the newest KEEP_PER_GAME.
// Runs inside the completion's transaction, so the new backup and the pruning commit
// together. Returns the hashes whose rows went; their FILES are removed by the caller,
// after the commit, only if nothing else points at them.
//
// What it never removes, whatever the count (CISO review, AG-6):
//   - a PINNED backup. `NOT pinned` is on the OUTER statement too: a pin committing while
//     this DELETE waits for the row is re-checked there (Postgres re-evaluates only the
//     outer WHERE after a lock wait), so a backup the owner just pinned is never lost;
//   - anything younger than RETENTION_FLOOR_MS (7 days). Hourly backups of saves that
//     ransomware encrypted would otherwise push out every good backup within 10 hours;
//   - another computer's backup. A computer's completion prunes only what THAT computer
//     made, so one compromised PC cannot erase the backups the owner's others made.
//     Backups of an unpaired computer (agent_id NULL) are left for the owner to delete;
//   - a backup an OPEN command names (commands.OPEN_COMMAND_SQL: pending and not expired,
//     or claimed and not timed out -- running or not): a restore of an old backup must not
//     lose it to the safety backup it takes first. A lapsed command protects nothing; its
//     backup goes at a later completion. A restore being queued at this moment: if this
//     DELETE commits first, the restore's INSERT fails its foreign key and commands.create
//     answers NOT_FOUND; if the INSERT commits first, its row is open and excluded here.
async function applyRetention(tx, userId, agentId, gameKey) {
  const gone = await tx.query(
    `DELETE FROM save_backups WHERE NOT pinned AND id IN (
       SELECT r.id FROM (
         SELECT id, created_at, row_number() OVER (ORDER BY created_at DESC, id DESC) AS rn
           FROM save_backups WHERE user_id = ? AND agent_id = ? AND game_key = ? AND NOT pinned
       ) r
       WHERE r.rn > ?
         AND r.created_at < now() - (? * interval '1 millisecond')
         AND NOT EXISTS (SELECT 1 FROM agent_commands c
                          WHERE c.backup_id = r.id AND ${commands.OPEN_COMMAND_SQL('c')})
     ) RETURNING sha256`,
    [userId, agentId, gameKey, KEEP_PER_GAME, RETENTION_FLOOR_MS, commands.CLAIMED_TTL_MS]);
  return [...new Set(gone.rows.map((r) => r.sha256))];
}

// Pin or unpin one of the owner's backups (AG-6). A pinned backup is never removed by
// retention; it still counts against the quota, and the owner can still delete it.
async function setPinned(userId, backupId, pinned) {
  if (!Number.isInteger(backupId) || backupId <= 0) throw notFound('Backup');
  if (typeof pinned !== 'boolean') throw invalid('pinned must be true or false', 'pinned');
  const row = await db.promises.get(
    'UPDATE save_backups SET pinned = ? WHERE id = ? AND user_id = ? RETURNING *', [pinned, backupId, userId]);
  if (!row) throw notFound('Backup');
  return backupView(row);
}

// --- the quota (administrators) ---------------------------------------------------

// What the user-management dialog shows: the account's usage, its quota and whether that
// quota is the default. A missing account is NOT_FOUND.
async function quotaForUser(userId) {
  if (!Number.isInteger(userId) || userId <= 0) throw notFound('User');
  const user = await db.promises.get('SELECT id FROM users WHERE id = ?', [userId]);
  if (!user) throw notFound('User');
  const use = await usage(viaPool, userId);
  // `custom` from the SAME read as quotaBytes, so the two cannot disagree.
  const { custom, ...rest } = use;
  return { ...rest, defaultQuotaBytes: DEFAULT_QUOTA_BYTES, custom };
}

// Set an account's quota, or with null go back to the default. Lowering it below what is
// stored deletes nothing: new uploads are refused until the owner is under it again.
async function setQuotaForUser(userId, body, adminId) {
  if (!Number.isInteger(userId) || userId <= 0) throw notFound('User');
  if (body === null || typeof body !== 'object' || Array.isArray(body)) throw invalid('a JSON object is required', 'body');
  const unknown = Object.keys(body).filter((k) => k !== 'quotaBytes');
  if (unknown.length) throw invalid(`unknown field: ${unknown[0]}`, unknown[0]);
  const q = body.quotaBytes;
  if (q !== null && !(Number.isSafeInteger(q) && q >= 0 && q <= MAX_QUOTA_BYTES)) {
    throw invalid(`quotaBytes must be a whole number of bytes from 0 to ${MAX_QUOTA_BYTES}, or null for the default`, 'quotaBytes');
  }
  const before = await db.withTransaction(async (tx) => {
    const user = await tx.query('SELECT id FROM users WHERE id = ? FOR KEY SHARE', [userId]);
    if (!user.rows.length) throw notFound('User');
    const old = await tx.query('SELECT quota_bytes FROM save_quotas WHERE user_id = ?', [userId]);
    if (q === null) {
      await tx.query('DELETE FROM save_quotas WHERE user_id = ?', [userId]);
    } else {
      await tx.query(
        `INSERT INTO save_quotas (user_id, quota_bytes, updated_at) VALUES (?, ?, now())
         ON CONFLICT (user_id) DO UPDATE SET quota_bytes = EXCLUDED.quota_bytes, updated_at = now()`,
        [userId, q]);
    }
    return old.rows.length ? Number(old.rows[0].quota_bytes) : null;
  });
  // A quota of 0 stops an account's backups AND restores (a restore takes a safety backup
  // first), so every change is on the record (CISO, AG-6).
  const show = (v) => (v === null ? 'the default' : `${v} bytes`);
  console.log(`[Saves] Admin user ${adminId} changed user ${userId}'s save quota from ${show(before)} to ${show(q)}.`);
  return quotaForUser(userId);
}

async function abortUpload(tokenId, uploadId) {
  const dir = requireStorage();
  const id = await db.withTransaction(async (tx) => {
    const agent = await agentFor((sql, p) => tx.query(sql, p), tokenId);
    const up = await lockedUpload(tx, agent.id, uploadId);
    await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
    return up.id;
  });
  await unlinkQuietly(stagingPath(dir, id));
  return { aborted: true };
}

// --- reading ----------------------------------------------------------------------

// The OWNER's backups, from any of their computers (a restore on a new PC needs the old
// one's). Optionally one game.
async function listForOwner(userId, { gameKey } = {}) {
  const params = [userId];
  let where = 'user_id = ?';
  if (gameKey !== undefined) {
    if (typeof gameKey !== 'string' || !gameKey || gameKey.length > MAX_GAME_KEY) throw invalid('gameKey is invalid', 'gameKey');
    where += ' AND game_key = ?';
    params.push(gameKey);
  }
  const rows = await db.promises.all(
    `SELECT * FROM save_backups WHERE ${where} ORDER BY created_at DESC, id DESC LIMIT ${MAX_LIST}`, params);
  return rows.map(backupView);
}

// The backups of ONE library game (ROADMAP AG-4), for the game's detail dialog. A backup
// names the agent's key and the name it had then, never a library id, so it is linked
// by library.linkInstalled -- the same rule, with the same inputs, as the installed
// badges, so the dialog and the card cannot disagree. The Steam app id is what the
// owner's computers reported for that key (two different ids reported: none), else the
// 'steam:<id>' key itself. Only the keys that link to this game are read, so the
// newest MAX_LIST of THIS game's backups are listed, whatever else the account holds.
// A game that is not in the caller's library is NOT_FOUND, like any other id not theirs.
async function listForLibraryGame(userId, gameId) {
  if (typeof gameId !== 'string' || !gameId || gameId.length > library.MAX_GAME_ID) throw serviceError(CODES.NOT_FOUND, 'Game not found');
  const rows = await library.listLinkRows(userId);
  if (!rows.some((r) => String(r.game_id) === gameId)) throw serviceError(CODES.NOT_FOUND, 'Game not found');
  const [named, reported] = await Promise.all([
    db.promises.all('SELECT DISTINCT game_key, game_name FROM save_backups WHERE user_id = ?', [userId]),
    db.promises.all(
      'SELECT DISTINCT game_key, steam_app_id FROM agent_games WHERE user_id = ? AND steam_app_id IS NOT NULL', [userId]),
  ]);
  const steamByKey = new Map();
  for (const r of reported) {
    const id = String(r.steam_app_id);
    steamByKey.set(r.game_key, steamByKey.has(r.game_key) && steamByKey.get(r.game_key) !== id ? null : id);
  }
  const linked = (key, name) => {
    const link = library.linkInstalled(rows, { gameKey: key, steamAppId: steamByKey.get(key), name });
    return link !== null && link.gameId === gameId;
  };
  const keys = [...new Set(named.filter((r) => linked(r.game_key, r.game_name)).map((r) => r.game_key))];
  if (keys.length === 0) return [];
  const found = await db.promises.all(
    `SELECT * FROM save_backups WHERE user_id = ? AND game_key = ANY(?::text[])
      ORDER BY created_at DESC, id DESC LIMIT ${MAX_LIST}`, [userId, keys]);
  return found.filter((b) => linked(b.game_key, b.game_name)).map(backupView);
}

async function listForAgent(tokenId, opts) {
  const agent = await agentFor(viaPool, tokenId);
  return listForOwner(agent.user_id, opts);
}

// The Computers page's meter: the v1 shape {storedBytes, reservedBytes, quotaBytes}.
async function usageForOwner(userId) {
  const { storedBytes, reservedBytes, quotaBytes } = await usage(viaPool, userId);
  return { storedBytes, reservedBytes, quotaBytes };
}

// What the download route streams. Owner-only: another user's id is the same NOT_FOUND
// as an unknown one (R4). A row whose file has gone is NOT_FOUND too, and logged.
async function openForAgent(tokenId, backupId) {
  const dir = requireStorage();
  const agent = await agentFor(viaPool, tokenId);
  if (!Number.isInteger(backupId) || backupId <= 0) throw notFound('Backup');
  const row = await db.promises.get('SELECT * FROM save_backups WHERE id = ? AND user_id = ?', [backupId, agent.user_id]);
  if (!row) throw notFound('Backup');
  const file = blobPath(dir, agent.user_id, row.sha256);
  if (!fs.existsSync(file)) {
    console.error(`[Saves] Backup ${row.id} has no stored file.`);
    throw notFound('Backup');
  }
  return { file, sizeBytes: Number(row.size_bytes), sha256: row.sha256 };
}

// --- deleting ---------------------------------------------------------------------

// Delete one backup, and its blob when no other backup of this owner points at it. The
// row goes first, in its own transaction; the file only after that commits, in a second
// one holding the owner's blob lock that re-checks no row points at it (a completion
// storing the same content meanwhile would otherwise lose its file). A failure between
// the two leaves an unreferenced blob, which the sweeper removes.
async function deleteForOwner(userId, backupId) {
  const dir = requireStorage();
  if (!Number.isInteger(backupId) || backupId <= 0) throw notFound('Backup');
  const sha = await db.withTransaction(async (tx) => {
    // commands.js owns that rule (a restore the computer has started).
    await commands.refuseDeletingRunningRestore(tx, userId, backupId);
    const gone = await tx.query('DELETE FROM save_backups WHERE id = ? AND user_id = ? RETURNING sha256', [backupId, userId]);
    if (!gone.rows.length) throw notFound('Backup');
    return gone.rows[0].sha256;
  });
  await removeIfUnreferenced(dir, userId, sha).catch((err) => {
    console.error('[Saves] Could not remove an unreferenced blob (the sweeper will):', err.message);
  });
  return { deleted: true };
}

async function removeIfUnreferenced(dir, userId, sha) {
  await db.withTransaction(async (tx) => {
    await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, userId]);
    const still = await tx.query('SELECT 1 FROM save_backups WHERE user_id = ? AND sha256 = ? LIMIT 1', [userId, sha]);
    // Unlinking while holding the lock is safe: no row can come to point at this file
    // until the lock is released, and this transaction writes nothing that could roll back.
    if (!still.rows.length) await unlinkQuietly(blobPath(dir, userId, sha));
  });
}

// --- the sweeper ------------------------------------------------------------------

// Hourly, and once at startup. A database cascade removes rows, never files, so this is
// what reclaims the disk after an account is deleted or a computer unpaired mid-upload.
// Removes: expired uploads and their staging files, staging files with no upload row,
// and blobs no backup row points at. Each owner's pass holds that owner's blob lock.
async function sweep() {
  const dir = savesDir();
  if (!dir || !fs.existsSync(dir)) return { skipped: true };
  const stats = { uploads: 0, staging: 0, blobs: 0 };

  const expired = await db.promises.all('DELETE FROM save_uploads WHERE expires_at <= now() RETURNING id');
  stats.uploads = expired.length;
  const stagingDir = path.join(dir, STAGING);
  if (fs.existsSync(stagingDir)) {
    const live = new Set((await db.promises.all('SELECT id FROM save_uploads')).map((r) => r.id));
    const cutoff = Date.now() - STAGING_GRACE_MS;
    for (const name of await fs.promises.readdir(stagingDir)) {
      if (UPLOAD_ID_RE.test(name) && live.has(name)) continue;
      const file = path.join(stagingDir, name);
      // createUpload makes the file BEFORE its row commits, so a young file with no row
      // may be an upload being created right now. Only an old one is a stray.
      let st;
      try { st = await fs.promises.lstat(file); } catch { continue; }
      if (!st.isFile() || st.mtimeMs > cutoff) continue;
      await unlinkQuietly(file);
      stats.staging++;
    }
  }

  for (const name of await fs.promises.readdir(dir)) {
    if (!/^[1-9][0-9]{0,9}$/.test(name)) continue; // owner directories only
    const userId = Number(name);
    const ownerDir = path.join(dir, name);
    // Only a REAL directory: never follow a symlink out of the volume.
    const dst = await fs.promises.lstat(ownerDir).catch(() => null);
    if (!dst || !dst.isDirectory()) continue;
    await db.withTransaction(async (tx) => {
      await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, userId]);
      const res = await tx.query('SELECT DISTINCT sha256 FROM save_backups WHERE user_id = ?', [userId]);
      const keep = new Set(res.rows.map((r) => r.sha256));
      for (const file of await fs.promises.readdir(ownerDir)) {
        if (keep.has(file)) continue;
        const fst = await fs.promises.lstat(path.join(ownerDir, file)).catch(() => null);
        if (!fst || !fst.isFile()) continue;
        await unlinkQuietly(path.join(ownerDir, file));
        stats.blobs++;
      }
      // Inside the lock: completeUpload makes this directory and renames into it under
      // the same lock, so removing it here cannot pull it out from under a rename.
      if (!(await fs.promises.readdir(ownerDir)).length) await fs.promises.rmdir(ownerDir).catch(() => {});
    });
  }
  return stats;
}

module.exports = {
  listForLibraryGame,
  CHUNK_SIZE, MAX_BACKUP_BYTES, DEFAULT_QUOTA_BYTES, FREE_DISK_FLOOR_BYTES, UPLOAD_IDLE_MS,
  KEEP_PER_GAME, RETENTION_FLOOR_MS, MAX_QUOTA_BYTES, quotaText, setPinned, quotaForUser, setQuotaForUser,
  MAX_UPLOADS_PER_AGENT, TRIGGERS, MAX_GAME_KEY, MAX_GAME_NAME, MAX_SOURCE_ROOT,
  normaliseUpload, chunkCountFor, chunkLength, blobPath, stagingPath,
  createUpload, putChunk, completeUpload, abortUpload,
  listForOwner, listForAgent, usageForOwner, openForAgent, deleteForOwner, sweep,
};
