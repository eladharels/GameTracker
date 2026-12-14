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
// blob between its rename into place and the COMMIT of the row that points at it.

const fs = require('fs');
const path = require('path');
const crypto = require('crypto');
const db = require('../db');
const { serviceError, CODES } = require('./errors');
const { sanitizeText } = require('../user-rules');

const CHUNK_SIZE = 8 * 1024 * 1024;           // R7: ~8 MB; nginx allows 9 MB on the chunk route
const MAX_BACKUP_BYTES = 1024 * 1024 * 1024;  // 1 GiB per backup: 128 chunks
const DEFAULT_QUOTA_BYTES = 5 * 1024 ** 3;    // 5 GiB per owner (agent/PLAN.md default)
const FREE_DISK_FLOOR_BYTES = 5 * 1024 ** 3;  // the UP-25 floor: never fill the host's disk
const UPLOAD_IDLE_MS = 60 * 60 * 1000;        // an upload with no chunk for an hour is abandoned
const MAX_UPLOADS_PER_AGENT = 3;
const TRIGGERS = Object.freeze(['manual', 'scheduled', 'after_exit', 'before_restore']);
const MAX_GAME_KEY = 200;
const MAX_GAME_NAME = 200;
const MAX_SOURCE_ROOT = 260;                  // a Windows MAX_PATH
const MAX_LIST = 500;

// The one tunable read at call time. Production never changes it; the integration test
// lowers it, because it runs on a tmpfs that may hold less than the floor, and raises it
// to prove the refusal.
const limits = { freeDiskFloorBytes: FREE_DISK_FLOOR_BYTES };

const SHA256_RE = /^[0-9a-f]{64}$/;
const UPLOAD_ID_RE = /^[0-9a-f]{32}$/;
const STAGING = '.staging';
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
  return path.join(dir, String(userId), sha256);
}
function stagingPath(dir, uploadId) {
  if (!UPLOAD_ID_RE.test(uploadId)) throw new Error('bad upload id');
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

async function unlinkQuietly(file) {
  try { await fs.promises.unlink(file); } catch (err) { if (err.code !== 'ENOENT') throw err; }
}

// --- the agent behind a token -----------------------------------------------------

async function agentFor(q, tokenId, { lock = false } = {}) {
  const res = await q(`SELECT id, user_id, name FROM agents WHERE token_id = ?${lock ? ' FOR UPDATE' : ''}`, [tokenId]);
  const row = res.rows ? res.rows[0] : res;
  if (!row) throw serviceError(CODES.FORBIDDEN, 'this token is not paired with a computer');
  return row;
}
const viaPool = async (sql, params) => ({ rows: await db.promises.all(sql, params) });

// --- validation -------------------------------------------------------------------

function normaliseUpload(body) {
  const b = body && typeof body === 'object' && !Array.isArray(body) ? body : {};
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

// Stored bytes count each distinct blob ONCE (that is what is on disk); uploads in
// flight are reserved at their declared size.
async function usage(q, userId) {
  const res = await q(
    `SELECT
       COALESCE((SELECT sum(size_bytes) FROM (SELECT DISTINCT sha256, size_bytes FROM save_backups WHERE user_id = ?) b), 0)::bigint AS stored,
       COALESCE((SELECT sum(size_bytes) FROM save_uploads WHERE user_id = ? AND expires_at > now()), 0)::bigint AS reserved`,
    [userId, userId]);
  const row = res.rows[0];
  return { storedBytes: Number(row.stored), reservedBytes: Number(row.reserved), quotaBytes: DEFAULT_QUOTA_BYTES };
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
        `this backup would take your saves past your ${Math.round(use.quotaBytes / 1024 ** 3)} GB quota; delete old backups first`);
    }
    if (freeBytes(dir) - input.sizeBytes < limits.freeDiskFloorBytes) {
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
    const fh = await fs.promises.open(stagingPath(dir, up.id), 'r+');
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

// Finish: every chunk present, the SERVER's hash and size equal the declared ones, then
// the staged file becomes the blob (or is dropped if the owner already has that exact
// content) and the backup row is written -- all under the owner's blob lock.
async function completeUpload(tokenId, uploadId) {
  const dir = requireStorage();
  return db.withTransaction(async (tx) => {
    const agent = await agentFor((sql, p) => tx.query(sql, p), tokenId);
    await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, agent.user_id]);
    const up = await lockedUpload(tx, agent.id, uploadId);
    const missing = [];
    const have = new Set(up.received || []);
    for (let i = 0; i < up.chunk_count && missing.length < 20; i++) if (!have.has(i)) missing.push(i);
    if (missing.length) throw invalid(`chunks not received yet: ${missing.join(', ')}`, 'chunks');

    const staged = stagingPath(dir, up.id);
    const actual = await hashFile(staged);
    if (actual.size !== Number(up.size_bytes) || actual.sha256 !== up.sha256) {
      // The upload is spent either way: a retry starts a fresh one.
      await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
      await unlinkQuietly(staged);
      return { mismatch: true };
    }
    const target = blobPath(dir, agent.user_id, up.sha256);
    await fs.promises.mkdir(path.dirname(target), { recursive: true, mode: 0o700 });
    if (fs.existsSync(target)) {
      await unlinkQuietly(staged);
    } else {
      await fs.promises.rename(staged, target);
    }
    const inserted = await tx.query(
      `INSERT INTO save_backups (user_id, agent_id, agent_name, game_key, game_name, size_bytes, sha256, source_root, trigger)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?) RETURNING *`,
      [agent.user_id, agent.id, agent.name, up.game_key, up.game_name, up.size_bytes, up.sha256, up.source_root, up.trigger]);
    await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
    return { backup: backupView(inserted.rows[0]) };
  }).then((out) => {
    // Thrown AFTER the transaction committed the upload's removal: inside it, the throw
    // would have rolled the cleanup back and left the upload to be retried as-is.
    if (out.mismatch) {
      throw invalid('the uploaded bytes do not match the declared size and sha256; start a new upload', 'sha256');
    }
    return out.backup;
  });
}

async function abortUpload(tokenId, uploadId) {
  const dir = requireStorage();
  await db.withTransaction(async (tx) => {
    const agent = await agentFor((sql, p) => tx.query(sql, p), tokenId);
    const up = await lockedUpload(tx, agent.id, uploadId);
    await tx.query('DELETE FROM save_uploads WHERE id = ?', [up.id]);
    await unlinkQuietly(stagingPath(dir, up.id));
  });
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

async function listForAgent(tokenId, opts) {
  const agent = await agentFor(viaPool, tokenId);
  return listForOwner(agent.user_id, opts);
}

async function usageForOwner(userId) {
  return usage(viaPool, userId);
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

// Delete one backup, and its blob when no other backup of this owner points at it.
async function deleteForOwner(userId, backupId) {
  const dir = requireStorage();
  if (!Number.isInteger(backupId) || backupId <= 0) throw notFound('Backup');
  await db.withTransaction(async (tx) => {
    await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, userId]);
    const gone = await tx.query('DELETE FROM save_backups WHERE id = ? AND user_id = ? RETURNING sha256', [backupId, userId]);
    if (!gone.rows.length) throw notFound('Backup');
    const sha = gone.rows[0].sha256;
    const still = await tx.query('SELECT 1 FROM save_backups WHERE user_id = ? AND sha256 = ? LIMIT 1', [userId, sha]);
    if (!still.rows.length) await unlinkQuietly(blobPath(dir, userId, sha));
  });
  return { deleted: true };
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
      if (st.mtimeMs > cutoff) continue;
      await unlinkQuietly(file);
      stats.staging++;
    }
  }

  for (const name of await fs.promises.readdir(dir)) {
    if (!/^[1-9][0-9]{0,9}$/.test(name)) continue; // owner directories only
    const userId = Number(name);
    const ownerDir = path.join(dir, name);
    await db.withTransaction(async (tx) => {
      await tx.query('SELECT pg_advisory_xact_lock(?, ?)', [db.LOCKS.SAVE_BLOBS, userId]);
      const res = await tx.query('SELECT DISTINCT sha256 FROM save_backups WHERE user_id = ?', [userId]);
      const keep = new Set(res.rows.map((r) => r.sha256));
      for (const file of await fs.promises.readdir(ownerDir)) {
        if (keep.has(file)) continue;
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
  CHUNK_SIZE, MAX_BACKUP_BYTES, DEFAULT_QUOTA_BYTES, FREE_DISK_FLOOR_BYTES, UPLOAD_IDLE_MS,
  MAX_UPLOADS_PER_AGENT, TRIGGERS, limits, MAX_GAME_KEY, MAX_GAME_NAME, MAX_SOURCE_ROOT,
  normaliseUpload, chunkCountFor, chunkLength, blobPath, stagingPath,
  createUpload, putChunk, completeUpload, abortUpload,
  listForOwner, listForAgent, usageForOwner, openForAgent, deleteForOwner, sweep,
};
