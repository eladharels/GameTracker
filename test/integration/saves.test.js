// Save backups against a REAL Postgres and a real directory (ROADMAP AG-2b part 2) — run
// by the smoke-test job inside the backend container. NOT part of `npm test`.
//
// What a stub cannot see: that the chunks land at their offsets and the SERVER's hash
// decides, that a mismatch spends the upload (the cleanup commits even though the call
// fails), that one owner's identical content is stored once and its blob outlives one
// of two backups, that the quota counts distinct blobs plus reservations, that unpairing
// keeps the backups (ON DELETE SET NULL) while dropping in-flight uploads (CASCADE), and
// that the sweeper removes exactly the files no row points at.
const assert = require('assert');
const crypto = require('crypto');
const fs = require('fs');
const os = require('os');
const path = require('path');
const db = require('../../db');
const authService = require('../../services/auth');
const agents = require('../../services/agents');
const saves = require('../../services/saves');

let n = 0, failed = 0;
const ok = (label) => { n++; console.log('  ok  ' + label); };
const fail = (label, e) => { n++; failed++; console.log('  FAIL ' + label + ' -> ' + e.message); };
async function check(label, fn) { try { await fn(); ok(label); } catch (e) { fail(label, e); } }

const sha = (buf) => crypto.createHash('sha256').update(buf).digest('hex');

(async () => {
  const dir = fs.mkdtempSync(path.join(process.env.SAVES_TEST_ROOT || os.tmpdir(), 'gt-saves-'));
  const previousDir = process.env.SAVES_DIR;
  process.env.SAVES_DIR = dir;
  // The container's /tmp is a tmpfs that may hold less than the production 5 GB floor.
  const previousFloor = process.env.SAVES_MIN_FREE_BYTES;
  process.env.SAVES_MIN_FREE_BYTES = '0';

  const names = ['svowner', 'svother'];
  await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
  const add = async (u) => (await db.promises.run(
    "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES (?, 'x', 0, 'now', 'local') RETURNING id",
    [u])).lastID;
  const owner = await add('svowner');
  const other = await add('svother');
  const tokenOf = async (userId, name) => (await authService.verifyToken((await agents.pair(userId, name)).token)).tokenId;

  // Two full chunks and a short third: the offsets matter.
  const big = crypto.randomBytes(saves.CHUNK_SIZE * 2 + 1234);
  const upload = async (tokenId, bytes, extra = {}) => {
    const up = await saves.createUpload(tokenId, { gameKey: 'steam:620', gameName: 'Portal 2', sizeBytes: bytes.length, sha256: sha(bytes), ...extra });
    for (let i = up.chunkCount - 1; i >= 0; i--) { // out of order on purpose
      await saves.putChunk(tokenId, up.uploadId, String(i), bytes.subarray(i * saves.CHUNK_SIZE, (i + 1) * saves.CHUNK_SIZE));
    }
    return { up, backup: await saves.completeUpload(tokenId, up.uploadId) };
  };

  try {
    const pc = await tokenOf(owner, 'Gaming PC');
    const laptop = await tokenOf(owner, 'Laptop');
    const stranger = await tokenOf(other, 'Their PC');

    console.log('\nupload and download (R3, R7):');
    let first;
    await check('a three-chunk upload, sent out of order, stores exactly the bytes sent', async () => {
      const { up, backup } = await upload(pc, big, { trigger: 'manual', sourceRoot: 'C:\\Users\\me\\Saved Games' });
      assert.strictEqual(up.chunkCount, 3);
      assert.strictEqual(backup.sha256, sha(big));
      assert.strictEqual(backup.sizeBytes, big.length);
      assert.strictEqual(backup.agentName, 'Gaming PC');
      const stored = await saves.openForAgent(pc, backup.id);
      assert.ok(fs.readFileSync(stored.file).equals(big), 'the stored file differs from what was uploaded');
      assert.strictEqual(stored.file, path.join(dir, String(owner), sha(big)));
      first = backup;
    });

    await check('another of the OWNER\'s computers lists and downloads it; another account cannot', async () => {
      assert.deepStrictEqual((await saves.listForAgent(laptop)).map((b) => b.id), [first.id]);
      await saves.openForAgent(laptop, first.id);
      assert.deepStrictEqual(await saves.listForAgent(stranger), []);
      await assert.rejects(saves.openForAgent(stranger, first.id), (e) => e.code === 'not_found');
      await assert.rejects(saves.deleteForOwner(other, first.id), (e) => e.code === 'not_found');
    });

    await check('an upload belongs to the computer that started it', async () => {
      const small = Buffer.from('save data');
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: small.length, sha256: sha(small) });
      await assert.rejects(saves.putChunk(laptop, up.uploadId, '0', small), (e) => e.code === 'not_found');
      await assert.rejects(saves.completeUpload(stranger, up.uploadId), (e) => e.code === 'not_found');
      await saves.abortUpload(pc, up.uploadId);
      assert.ok(!fs.existsSync(path.join(dir, '.staging', up.uploadId)), 'abort left the staging file');
    });

    console.log('\nthe server\'s hash decides:');
    await check('missing chunks refuse completion and keep the upload', async () => {
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: big.length, sha256: sha(big) });
      await saves.putChunk(pc, up.uploadId, '0', big.subarray(0, saves.CHUNK_SIZE));
      await assert.rejects(saves.completeUpload(pc, up.uploadId), (e) => e.code === 'validation' && /1, 2/.test(e.message));
      await saves.abortUpload(pc, up.uploadId); // still there to abort
    });

    await check('bytes that do not match the declared hash are refused, and the upload is SPENT', async () => {
      const real = Buffer.from('the real save');
      const lie = Buffer.from('a forged save');
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: real.length, sha256: sha(real) });
      await saves.putChunk(pc, up.uploadId, '0', lie);
      await assert.rejects(saves.completeUpload(pc, up.uploadId), (e) => e.code === 'validation' && e.details.field === 'sha256');
      const row = await db.promises.get('SELECT 1 FROM save_uploads WHERE id = ?', [up.uploadId]);
      assert.ok(!row, 'the mismatched upload is still there to be retried as-is');
      assert.ok(!fs.existsSync(path.join(dir, '.staging', up.uploadId)));
      assert.ok(!fs.existsSync(path.join(dir, String(owner), sha(real))), 'a blob was stored under a hash nobody sent');
    });

    await check('a chunk of the wrong length is refused', async () => {
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 10, sha256: 'a'.repeat(64) });
      await assert.rejects(saves.putChunk(pc, up.uploadId, '0', Buffer.alloc(9)), (e) => e.code === 'validation');
      await assert.rejects(saves.putChunk(pc, up.uploadId, '1', Buffer.alloc(10)), (e) => e.code === 'validation');
      await saves.abortUpload(pc, up.uploadId);
    });

    console.log('\nde-duplication, deletion and quota:');
    let second;
    await check('the same content again is a second backup over ONE stored file', async () => {
      // Another game: the same game's newest content again is not a new backup (AG-6).
      second = (await upload(laptop, big, { gameKey: 'steam:400', gameName: 'Portal' })).backup;
      assert.notStrictEqual(second.id, first.id);
      assert.strictEqual(fs.readdirSync(path.join(dir, String(owner))).length, 1);
      const u = await saves.usageForOwner(owner);
      assert.strictEqual(u.storedBytes, big.length, 'the quota counted a de-duplicated blob twice');
    });

    await check('deleting one of two backups keeps the blob; deleting the last removes it', async () => {
      const blob = path.join(dir, String(owner), sha(big));
      await saves.deleteForOwner(owner, first.id);
      assert.ok(fs.existsSync(blob), 'the blob went while a backup still pointed at it');
      await saves.deleteForOwner(owner, second.id);
      assert.ok(!fs.existsSync(blob), 'the last backup\'s blob was left on disk');
    });

    await check('the quota counts stored blobs and uploads in flight', async () => {
      // Pretend the owner already stores just under the quota (rows only, no files).
      await db.promises.run(
        `INSERT INTO save_backups (user_id, agent_name, game_key, game_name, size_bytes, sha256, trigger)
         VALUES (?, 'x', 'k', 'G', ?, ?, 'manual')`, [owner, saves.DEFAULT_QUOTA_BYTES - 100, 'b'.repeat(64)]);
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 60, sha256: 'c'.repeat(64) });
      await assert.rejects(
        saves.createUpload(laptop, { gameKey: 'k', gameName: 'G', sizeBytes: 60, sha256: 'd'.repeat(64) }),
        (e) => e.code === 'quota_exceeded');
      await saves.abortUpload(pc, up.uploadId);
      await saves.createUpload(laptop, { gameKey: 'k', gameName: 'G', sizeBytes: 60, sha256: 'd'.repeat(64) });
      await db.promises.run('DELETE FROM save_backups WHERE user_id = ? AND sha256 = ?', [owner, 'b'.repeat(64)]);
    });

    await check('a computer may have only three uploads in progress', async () => {
      await db.promises.run('DELETE FROM save_uploads WHERE user_id = ?', [owner]);
      for (let i = 0; i < saves.MAX_UPLOADS_PER_AGENT; i++) {
        await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64) });
      }
      await assert.rejects(saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64) }),
        (e) => e.code === 'conflict');
    });

    console.log('\nrollback safety (Architect review, PR #37):');
    await check('a completion whose INSERT fails rolls back cleanly, and the retry succeeds', async () => {
      await db.promises.run('DELETE FROM save_uploads WHERE user_id = ?', [owner]);
      const bytes = Buffer.from('rollback me');
      const up = await saves.createUpload(pc, { gameKey: 'boom', gameName: 'G', sizeBytes: bytes.length, sha256: sha(bytes) });
      await saves.putChunk(pc, up.uploadId, '0', bytes);
      await db.promises.run("ALTER TABLE save_backups ADD CONSTRAINT test_fail_insert CHECK (game_key <> 'boom')");
      try {
        await assert.rejects(saves.completeUpload(pc, up.uploadId), (e) => e.code === '23514');
      } finally {
        await db.promises.run('ALTER TABLE save_backups DROP CONSTRAINT test_fail_insert');
      }
      assert.ok(fs.existsSync(path.join(dir, '.staging', up.uploadId)), 'the rollback stranded the upload without its file');
      const backup = await saves.completeUpload(pc, up.uploadId);
      assert.ok(fs.readFileSync((await saves.openForAgent(pc, backup.id)).file).equals(bytes));
      assert.ok(!fs.existsSync(path.join(dir, '.staging', up.uploadId)), 'the staged name outlived the commit');
      await saves.deleteForOwner(owner, backup.id);
    });

    await check('an upload whose staged file has gone is NOT_FOUND (start again), never a 500 loop', async () => {
      const bytes = Buffer.from('vanishing');
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: bytes.length, sha256: sha(bytes) });
      fs.unlinkSync(path.join(dir, '.staging', up.uploadId));
      await assert.rejects(saves.putChunk(pc, up.uploadId, '0', bytes), (e) => e.code === 'not_found');
      await db.promises.run("UPDATE save_uploads SET received = '{0}' WHERE id = ?", [up.uploadId]);
      await assert.rejects(saves.completeUpload(pc, up.uploadId), (e) => e.code === 'not_found');
      assert.ok(!(await db.promises.get('SELECT 1 FROM save_uploads WHERE id = ?', [up.uploadId])), 'the dead upload still holds quota');
    });

    await check('chunks are refused while an upload is being completed', async () => {
      const bytes = Buffer.from('busy');
      const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: bytes.length, sha256: sha(bytes) });
      await saves.putChunk(pc, up.uploadId, '0', bytes);
      await db.promises.run('UPDATE save_uploads SET completing = true WHERE id = ?', [up.uploadId]);
      await assert.rejects(saves.putChunk(pc, up.uploadId, '0', bytes), (e) => e.code === 'conflict');
      await saves.abortUpload(pc, up.uploadId);
    });

    await check('the sweeper running alongside completions never removes a blob a backup points at', async () => {
      // An orphan of the same content is on disk first: without the owner's blob lock the
      // sweeper can read "unreferenced", the completion link onto it (EEXIST) and commit,
      // and the sweeper then delete a referenced file. Probabilistic by nature: 8 rounds.
      for (let round = 0; round < 8; round++) {
        const bytes = Buffer.from(`race round ${round}`);
        const blob = path.join(dir, String(owner), sha(bytes));
        fs.mkdirSync(path.dirname(blob), { recursive: true });
        fs.writeFileSync(blob, bytes);
        const up = await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: bytes.length, sha256: sha(bytes) });
        await saves.putChunk(pc, up.uploadId, '0', bytes);
        const [backup] = await Promise.all([saves.completeUpload(pc, up.uploadId), saves.sweep()]);
        assert.ok(fs.existsSync(blob), `round ${round}: a referenced blob was swept`);
        await saves.deleteForOwner(owner, backup.id);
      }
    });

    console.log('\nretention, pinning and the quota (AG-6):');
    // Retention never prunes anything younger than 7 days, so these tests AGE the rows they
    // made: every backup of the game moves 8 days back after each upload, keeping the order.
    const age = (gameKey) => db.promises.run(
      "UPDATE save_backups SET created_at = created_at - interval '8 days' WHERE user_id = ? AND game_key = ?", [owner, gameKey]);
    const uniq = (tag) => Buffer.from(`${tag} ${crypto.randomBytes(8).toString('hex')}`);
    const idsOf = async (gameKey) => (await saves.listForOwner(owner, { gameKey })).map((b) => b.id).sort((a, b) => a - b);
    const pcAgentId = async () => (await db.promises.get('SELECT id FROM agents WHERE token_id = ?', [pc])).id;

    await check('a game keeps its newest 10 unpinned backups, plus pinned ones and any an open restore names', async () => {
      await db.promises.run('DELETE FROM save_uploads WHERE user_id = ?', [owner]);
      const agentId = await pcAgentId();
      const made = [];
      const one = async (i) => {
        const { backup } = await upload(pc, uniq(`retention ${i}`), { gameKey: 'ret:1', gameName: 'Retained' });
        made.push(backup);
        await age('ret:1');
      };
      // An unrelated game's backup must not be counted or touched.
      const { backup: elsewhere } = await upload(pc, uniq('other'), { gameKey: 'ret:2', gameName: 'Elsewhere' });
      await age('ret:2');
      await one(0);
      await one(1);
      await saves.setPinned(owner, made[0].id, true);
      const cmd = await db.promises.get(
        `INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, state, expires_at)
         VALUES (?, ?, 'restore', ?, 'pending', now() + interval '5 minutes') RETURNING id`, [owner, agentId, made[1].id]);
      for (let i = 2; i < 14; i++) await one(i);
      const expected = [made[0].id, made[1].id, ...made.slice(4).map((b) => b.id)].sort((a, b) => a - b);
      assert.deepStrictEqual(await idsOf('ret:1'), expected, '10 newest + 1 pinned + 1 named by an open restore');
      for (const gone of made.slice(2, 4)) {
        assert.ok(!fs.existsSync(path.join(dir, String(owner), gone.sha256)), 'a pruned backup left its file behind');
      }
      for (const kept of made.slice(4)) assert.ok(fs.existsSync(path.join(dir, String(owner), kept.sha256)));
      assert.ok((await idsOf('ret:2')).includes(elsewhere.id), 'another game lost a backup');
      // The restore finished: the next completion prunes the backup it named.
      await db.promises.run("UPDATE agent_commands SET state = 'succeeded', finished_at = now() WHERE id = ?", [cmd.id]);
      await one(14);
      const after = await idsOf('ret:1');
      assert.ok(!after.includes(made[1].id), 'a backup no open command names was kept past retention');
      assert.ok(after.includes(made[0].id), 'retention removed a PINNED backup');
      assert.strictEqual(after.length, 11);
      const history = await db.promises.get('SELECT backup_id, state FROM agent_commands WHERE id = ?', [cmd.id]);
      assert.deepStrictEqual(history, { backup_id: null, state: 'succeeded' }, 'the finished restore keeps its history row');
      await db.promises.run('DELETE FROM agent_commands WHERE id = ?', [cmd.id]);
    });

    await check('a LAPSED command protects nothing; a claimed, live one does (the one rule in commands.js)', async () => {
      const agentId = await pcAgentId();
      const before = await idsOf('ret:1');
      const pinnedId = before[0];
      const oldest = before.filter((id) => id !== pinnedId);
      const [expiredB, timedOutB, liveB] = oldest;
      const ins = (backupId, state, extra) => db.promises.get(
        `INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, state, expires_at, claimed_at)
         VALUES (?, ?, 'restore', ?, ?, ${extra}) RETURNING id`, [owner, agentId, backupId, state]);
      const c1 = await ins(expiredB, 'pending', "now() - interval '1 minute', NULL");
      const c2 = await ins(timedOutB, 'claimed', "now() - interval '40 minutes', now() - interval '31 minutes'");
      const c3 = await ins(liveB, 'claimed', "now() - interval '4 minutes', now() - interval '1 minute'");
      for (let i = 0; i < 3; i++) {
        await upload(pc, uniq(`lapse ${i}`), { gameKey: 'ret:1', gameName: 'Retained' });
        await age('ret:1');
      }
      const after = await idsOf('ret:1');
      assert.ok(!after.includes(expiredB), 'an EXPIRED pending restore kept its backup from retention');
      assert.ok(!after.includes(timedOutB), 'a TIMED-OUT claimed restore kept its backup from retention');
      assert.ok(after.includes(liveB), 'a live claimed restore lost its backup');
      await db.promises.run('DELETE FROM agent_commands WHERE id = ANY(?::bigint[])', [[c1.id, c2.id, c3.id]]);
    });

    await check('nothing younger than 7 days is pruned, however many there are', async () => {
      const ids = [];
      for (let i = 0; i < 12; i++) ids.push((await upload(pc, uniq(`fresh ${i}`), { gameKey: 'ret:4', gameName: 'Fresh' })).backup.id);
      assert.deepStrictEqual(await idsOf('ret:4'), ids.sort((a, b) => a - b), 'a backup under 7 days old was pruned');
    });

    await check('a computer prunes only its OWN backups, never another computer\'s', async () => {
      const theirs = [];
      for (let i = 0; i < 3; i++) theirs.push((await upload(laptop, uniq(`laptop ${i}`), { gameKey: 'ret:5', gameName: 'Mine' })).backup.id);
      await age('ret:5');
      for (let i = 0; i < 12; i++) {
        await upload(pc, uniq(`pc ${i}`), { gameKey: 'ret:5', gameName: 'Mine' });
        await age('ret:5');
      }
      const left = await idsOf('ret:5');
      for (const id of theirs) assert.ok(left.includes(id), 'one computer\'s completions pruned another computer\'s backup');
      assert.strictEqual(left.length, 13, 'the laptop\'s 3 plus the PC\'s newest 10');
    });

    await check('the same content as the game\'s newest backup is that backup, not a new row', async () => {
      const bytes = uniq('same');
      const { backup: a } = await upload(pc, bytes, { gameKey: 'ret:6', gameName: 'Same' });
      const { backup: b } = await upload(pc, bytes, { gameKey: 'ret:6', gameName: 'Same' });
      assert.strictEqual(b.id, a.id);
      assert.strictEqual((await idsOf('ret:6')).length, 1);
      assert.strictEqual((await db.promises.get('SELECT count(*)::int AS n FROM save_uploads WHERE user_id = ?', [owner])).n, 0, 'the upload was not spent');
      // Different content in between: the same bytes again ARE a new backup.
      await upload(pc, uniq('between'), { gameKey: 'ret:6', gameName: 'Same' });
      const { backup: c } = await upload(pc, bytes, { gameKey: 'ret:6', gameName: 'Same' });
      assert.notStrictEqual(c.id, a.id);
    });

    await check('pruning a backup whose content a pinned backup shares keeps the file', async () => {
      const same = uniq('shared');
      const { backup: keep } = await upload(pc, same, { gameKey: 'ret:3', gameName: 'Shared' });
      await saves.setPinned(owner, keep.id, true);
      await age('ret:3');
      await upload(pc, uniq('spacer'), { gameKey: 'ret:3', gameName: 'Shared' });
      await age('ret:3');
      const { backup: dup } = await upload(pc, same, { gameKey: 'ret:3', gameName: 'Shared' });
      await age('ret:3');
      for (let i = 0; i < 10; i++) {
        await upload(pc, uniq(`fill ${i}`), { gameKey: 'ret:3', gameName: 'Shared' });
        await age('ret:3');
      }
      const ids = await idsOf('ret:3');
      assert.ok(!ids.includes(dup.id), 'the 11th-newest unpinned backup was kept');
      assert.ok(ids.includes(keep.id));
      assert.ok(fs.existsSync(path.join(dir, String(owner), sha(same))), 'a file a pinned backup points at was removed');
    });

    await check('setPinned is owner-only and takes a boolean', async () => {
      const [b] = await saves.listForOwner(owner, { gameKey: 'ret:3' });
      await assert.rejects(saves.setPinned(other, b.id, true), (e) => e.code === 'not_found');
      await assert.rejects(saves.setPinned(owner, b.id, 'true'), (e) => e.code === 'validation');
      assert.strictEqual((await saves.setPinned(owner, b.id, true)).pinned, true);
      assert.strictEqual((await saves.setPinned(owner, b.id, false)).pinned, false);
    });

    await check('an administrator\'s quota applies to the next upload, and null goes back to the default', async () => {
      await db.promises.run('DELETE FROM save_uploads WHERE user_id = ?', [owner]);
      const used = (await saves.usageForOwner(owner)).storedBytes;
      const set = await saves.setQuotaForUser(owner, { quotaBytes: used + 50 });
      assert.strictEqual(set.quotaBytes, used + 50);
      assert.strictEqual(set.custom, true);
      assert.strictEqual((await saves.usageForOwner(owner)).quotaBytes, used + 50);
      await assert.rejects(
        saves.createUpload(pc, { gameKey: 'q', gameName: 'Q', sizeBytes: 60, sha256: 'e'.repeat(64) }),
        (e) => e.code === 'quota_exceeded');
      const up = await saves.createUpload(pc, { gameKey: 'q', gameName: 'Q', sizeBytes: 40, sha256: 'e'.repeat(64) });
      await saves.abortUpload(pc, up.uploadId);
      // Lowering it below what is stored deletes nothing.
      const before = (await saves.listForOwner(owner)).length;
      await saves.setQuotaForUser(owner, { quotaBytes: 0 });
      assert.strictEqual((await saves.listForOwner(owner)).length, before);
      await assert.rejects(saves.setQuotaForUser(owner, { quotaBytes: -1 }), (e) => e.code === 'validation');
      await assert.rejects(saves.setQuotaForUser(999999999, { quotaBytes: 1 }), (e) => e.code === 'not_found');
      const reset = await saves.setQuotaForUser(owner, { quotaBytes: null });
      assert.strictEqual(reset.custom, false);
      assert.strictEqual(reset.quotaBytes, saves.DEFAULT_QUOTA_BYTES);
      assert.strictEqual((await saves.quotaForUser(other)).quotaBytes, saves.DEFAULT_QUOTA_BYTES, 'one account\'s quota leaked to another');
    });

    await check('unknown upload fields are refused, not ignored', async () => {
      await assert.rejects(saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64), path: '../x' }),
        (e) => e.code === 'validation');
    });

    await check('the sweeper never follows a symlink out of the volume', async () => {
      const outside = fs.mkdtempSync(path.join(os.tmpdir(), 'gt-outside-'));
      const victim = path.join(outside, 'a'.repeat(64));
      fs.writeFileSync(victim, 'not yours');
      fs.symlinkSync(outside, path.join(dir, '999999'));
      try {
        await saves.sweep();
        assert.ok(fs.existsSync(victim), 'the sweeper deleted a file outside SAVES_DIR through a symlink');
      } finally {
        fs.unlinkSync(path.join(dir, '999999'));
        fs.rmSync(outside, { recursive: true, force: true });
      }
    });

    console.log('\nunpairing and the sweeper:');
    await check('unpairing keeps the backups (agent_id SET NULL) and drops its uploads (CASCADE)', async () => {
      const kept = (await upload(laptop, Buffer.from('laptop save'))).backup;
      const pcs = await agents.listForOwner(owner);
      await agents.unpair(owner, pcs.find((p) => p.name === 'Laptop').id);
      const row = await db.promises.get('SELECT agent_id, agent_name FROM save_backups WHERE id = ?', [kept.id]);
      assert.strictEqual(row.agent_id, null);
      assert.strictEqual(row.agent_name, 'Laptop', 'the backup forgot which computer made it');
      const left = await db.promises.get('SELECT count(*)::int AS n FROM save_uploads WHERE agent_id IS NOT NULL AND user_id = ? AND agent_id NOT IN (SELECT id FROM agents)', [owner]);
      assert.strictEqual(left.n, 0);
      assert.ok((await saves.listForAgent(pc)).some((b) => b.id === kept.id), 'the remaining computer cannot see the backup');
    });

    await check('the sweeper removes expired uploads, old stray staging files and unreferenced blobs -- only those', async () => {
      await saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64) });
      await db.promises.run("UPDATE save_uploads SET expires_at = now() - interval '1 minute' WHERE user_id = ?", [owner]);
      const strayOld = path.join(dir, '.staging', 'f'.repeat(32));
      const strayYoung = path.join(dir, '.staging', '0'.repeat(32));
      fs.writeFileSync(strayOld, 'x');
      fs.writeFileSync(strayYoung, 'x');
      const old = new Date(Date.now() - 60 * 60 * 1000);
      fs.utimesSync(strayOld, old, old);
      const orphan = path.join(dir, String(owner), '9'.repeat(64));
      fs.writeFileSync(orphan, 'nobody points at me');
      const kept = await db.promises.get('SELECT sha256 FROM save_backups WHERE user_id = ? LIMIT 1', [owner]);
      const result = await saves.sweep();
      assert.ok(result.uploads >= 1, `swept ${result.uploads} uploads`);
      assert.ok(!fs.existsSync(strayOld), 'an old stray staging file survived');
      assert.ok(fs.existsSync(strayYoung), 'a young staging file (maybe an upload being created) was removed');
      assert.ok(!fs.existsSync(orphan), 'an unreferenced blob survived');
      assert.ok(fs.existsSync(path.join(dir, String(owner), kept.sha256)), 'the sweeper removed a referenced blob');
      assert.strictEqual((await db.promises.get('SELECT count(*)::int AS n FROM save_uploads WHERE user_id = ?', [owner])).n, 0);
    });

    await check('an upload that would cross the free-disk floor is storage_unavailable (UP-25)', async () => {
      process.env.SAVES_MIN_FREE_BYTES = String(Number.MAX_SAFE_INTEGER);
      try {
        await assert.rejects(saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64) }),
          (e) => e.code === 'storage_unavailable');
      } finally { process.env.SAVES_MIN_FREE_BYTES = '0'; }
    });

    await check('with no storage configured every operation is storage_unavailable, never a crash', async () => {
      delete process.env.SAVES_DIR;
      try {
        await assert.rejects(saves.createUpload(pc, { gameKey: 'k', gameName: 'G', sizeBytes: 1, sha256: 'e'.repeat(64) }),
          (e) => e.code === 'storage_unavailable');
        assert.deepStrictEqual(await saves.sweep(), { skipped: true });
      } finally { process.env.SAVES_DIR = dir; }
    });
  } finally {
    await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
    fs.rmSync(dir, { recursive: true, force: true });
    if (previousDir === undefined) delete process.env.SAVES_DIR; else process.env.SAVES_DIR = previousDir;
    if (previousFloor === undefined) delete process.env.SAVES_MIN_FREE_BYTES; else process.env.SAVES_MIN_FREE_BYTES = previousFloor;
  }

  console.log(`\n${n - failed}/${n} save-backup checks passed`);
  await db.close();
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error('HARNESS ERROR:', e); process.exit(1); });
