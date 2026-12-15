// Remote commands against a REAL Postgres (ROADMAP AG-2b part 3, agent/PLAN.md R4) — run by
// the smoke-test job inside the backend container. NOT part of `npm test`.
//
// What a stub cannot see: that the claim is ONE atomic UPDATE (two heartbeats racing get
// the command once between them), that it only ever matches the token's own computer, that
// an expired command is never delivered, that the online gate reads last_seen_at, that
// migration 010's CHECKs refuse a restore without a backup, and that deleting a backup
// cancels the restore that named it.
const assert = require('assert');
const fs = require('fs');
const os = require('os');
const path = require('path');
const db = require('../../db');
const authService = require('../../services/auth');
const agents = require('../../services/agents');
const commands = require('../../services/commands');

let n = 0, failed = 0;
const ok = (label) => { n++; console.log('  ok  ' + label); };
const fail = (label, e) => { n++; failed++; console.log('  FAIL ' + label + ' -> ' + e.message); };
async function check(label, fn) { try { await fn(); ok(label); } catch (e) { fail(label, e); } }

(async () => {
  const names = ['cmdowner', 'cmdother', 'cmdgone'];
  await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
  const add = async (u) => (await db.promises.run(
    "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES (?, 'x', 0, 'now', 'local') RETURNING id",
    [u])).lastID;
  const owner = await add('cmdowner');
  const other = await add('cmdother');
  const pairUp = async (userId, name) => {
    const { agent, token } = await agents.pair(userId, name);
    return { id: agent.id, tokenId: (await authService.verifyToken(token)).tokenId };
  };
  const backupOf = async (userId, gameKey) => (await db.promises.run(
    `INSERT INTO save_backups (user_id, agent_name, game_key, game_name, size_bytes, sha256, trigger)
     VALUES (?, 'PC', ?, 'G', 10, ?, 'manual') RETURNING id`, [userId, gameKey, 'a'.repeat(64)])).lastID;
  const restore = (userId, agentId, backupId) => commands.create(userId, agentId, { kind: 'restore', backupId }, { passwordConfirmed: true });
  const finishAll = (agentId) => db.promises.run("UPDATE agent_commands SET state = 'succeeded', finished_at = now() WHERE agent_id = ? AND state IN ('pending','claimed')", [agentId]);

  try {
    const pc = await pairUp(owner, 'Gaming PC');
    const laptop = await pairUp(owner, 'Laptop');
    const theirs = await pairUp(other, 'Their PC');
    const backup = await backupOf(owner, 'steam:620');
    const theirBackup = await backupOf(other, 'steam:620');

    console.log('\ncreating (R4):');
    await check('an OFFLINE computer cannot be given a command', async () => {
      await assert.rejects(restore(owner, pc.id, backup), (e) => e.code === 'conflict' && /offline/.test(e.message));
    });

    await agents.heartbeat(pc.tokenId, {});
    await agents.heartbeat(laptop.tokenId, {});
    await agents.heartbeat(theirs.tokenId, {});

    await check('another account\'s computer or backup is NOT_FOUND, the same as none', async () => {
      await assert.rejects(restore(owner, theirs.id, backup), (e) => e.code === 'not_found');
      await assert.rejects(restore(owner, pc.id, theirBackup), (e) => e.code === 'not_found');
      await assert.rejects(restore(owner, 999999, backup), (e) => e.code === 'not_found');
    });

    let first;
    await check('an online computer gets the restore, with the backup\'s own game key', async () => {
      first = await restore(owner, pc.id, backup);
      assert.strictEqual(first.state, 'pending');
      assert.strictEqual(first.gameKey, 'steam:620');
      assert.strictEqual(first.backupId, backup);
    });

    await check('one open command per computer: a second click is a CONFLICT, not a queue', async () => {
      await assert.rejects(commands.create(owner, pc.id, { kind: 'rescan' }), (e) => e.code === 'conflict');
      // Two at once on the OTHER computer: the row lock lets exactly one through.
      const both = await Promise.allSettled([
        commands.create(owner, laptop.id, { kind: 'rescan' }),
        commands.create(owner, laptop.id, { kind: 'rescan' }),
      ]);
      assert.strictEqual(both.filter((r) => r.status === 'fulfilled').length, 1, 'two concurrent commands were both queued');
      await finishAll(laptop.id);
    });

    console.log('\ndelivery and results:');
    await check('two heartbeats racing deliver the command ONCE, and only to its own computer', async () => {
      const [a, b, c] = await Promise.all([
        agents.heartbeat(pc.tokenId, {}), agents.heartbeat(pc.tokenId, {}), agents.heartbeat(laptop.tokenId, {}),
      ]);
      const delivered = [...a.commands, ...b.commands];
      assert.deepStrictEqual(delivered, [{ id: first.id, kind: 'restore', backupId: backup, gameKey: 'steam:620' }]);
      assert.deepStrictEqual(c.commands, [], 'another computer received the command');
      assert.deepStrictEqual((await agents.heartbeat(pc.tokenId, {})).commands, [], 'a claimed command was delivered again');
    });

    await check('only the computer that claimed it may report the result, once; a retry of the SAME report is answered', async () => {
      await assert.rejects(commands.reportResult(laptop.tokenId, first.id, { state: 'succeeded' }), (e) => e.code === 'not_found');
      await assert.rejects(commands.reportResult(pc.tokenId, first.id, { state: 'failed', errorCode: 'rm -rf' }), (e) => e.code === 'validation');
      const done = await commands.reportResult(pc.tokenId, first.id, { state: 'failed', errorCode: 'game_running' });
      assert.strictEqual(done.state, 'failed');
      assert.strictEqual(done.errorCode, 'game_running');
      await assert.rejects(commands.reportResult(pc.tokenId, first.id, { state: 'succeeded' }), (e) => e.code === 'not_found');
      // A RETRY of the same report (its response was lost) gets the stored row back, and
      // only to the computer that made it.
      const retry = await commands.reportResult(pc.tokenId, first.id, { state: 'failed', errorCode: 'game_running' });
      assert.deepStrictEqual([retry.id, retry.state, retry.errorCode], [first.id, 'failed', 'game_running']);
      assert.strictEqual(retry.finishedAt, done.finishedAt, 'the retry rewrote the row');
      await assert.rejects(commands.reportResult(laptop.tokenId, first.id, { state: 'failed', errorCode: 'game_running' }), (e) => e.code === 'not_found');
      await assert.rejects(commands.reportResult(pc.tokenId, first.id, { state: 'failed', errorCode: 'busy' }), (e) => e.code === 'not_found');
    });

    await check('an expired command is never delivered, and reads as failed/expired', async () => {
      const cmd = await commands.create(owner, pc.id, { kind: 'backup', gameKey: 'steam:620' });
      await db.promises.run("UPDATE agent_commands SET expires_at = now() - interval '1 second' WHERE id = ?", [cmd.id]);
      assert.deepStrictEqual((await agents.heartbeat(pc.tokenId, {})).commands, []);
      const [row] = (await commands.listForOwner(owner, { agentId: pc.id })).filter((c) => c.id === cmd.id);
      assert.strictEqual(row.state, 'failed');
      assert.strictEqual(row.errorCode, 'expired');
    });

    await check('a claimed command with no result in 30 minutes reads as failed/timeout, and frees the computer', async () => {
      const cmd = await commands.create(owner, pc.id, { kind: 'rescan' });
      await agents.heartbeat(pc.tokenId, {});
      await db.promises.run("UPDATE agent_commands SET claimed_at = now() - interval '31 minutes' WHERE id = ?", [cmd.id]);
      const [row] = (await commands.listForOwner(owner)).filter((c) => c.id === cmd.id);
      assert.deepStrictEqual([row.state, row.errorCode], ['failed', 'timeout']);
      await assert.rejects(commands.reportResult(pc.tokenId, cmd.id, { state: 'succeeded' }), (e) => e.code === 'not_found');
      const next = await commands.create(owner, pc.id, { kind: 'rescan' });
      await finishAll(pc.id);
      assert.ok(next.id > cmd.id);
    });

    console.log('\nthe schema (migration 010):');
    await check('a restore without a backup, or a backup without a game, is refused by the database', async () => {
      await assert.rejects(db.promises.run(
        "INSERT INTO agent_commands (user_id, agent_id, kind, expires_at) VALUES (?, ?, 'restore', now())", [owner, pc.id]),
      (e) => e.code === '23514');
      await assert.rejects(db.promises.run(
        "INSERT INTO agent_commands (user_id, agent_id, kind, expires_at) VALUES (?, ?, 'backup', now())", [owner, pc.id]),
      (e) => e.code === '23514');
      await assert.rejects(db.promises.run(
        "INSERT INTO agent_commands (user_id, agent_id, kind, expires_at) VALUES (?, ?, 'shell', now())", [owner, pc.id]),
      (e) => e.code === '23514');
    });

    await check('deleting the backup FAILS an open restore that named it (migration 011), never deletes the row', async () => {
      const victim = await backupOf(owner, 'steam:400');
      const cmd = await restore(owner, pc.id, victim);
      await db.promises.run('DELETE FROM save_backups WHERE id = ?', [victim]);
      const row = await db.promises.get('SELECT state, error_code, backup_id, game_key FROM agent_commands WHERE id = ?', [cmd.id]);
      assert.deepStrictEqual(row, { state: 'failed', error_code: 'backup_deleted', backup_id: null, game_key: 'steam:400' });
      assert.deepStrictEqual((await agents.heartbeat(pc.tokenId, {})).commands, []);
    });

    await check('deleting the backup KEEPS a finished restore\'s history (Architect, PR #38)', async () => {
      const kept = await backupOf(owner, 'steam:401');
      const cmd = await restore(owner, pc.id, kept);
      await finishAll(pc.id);
      await db.promises.run('DELETE FROM save_backups WHERE id = ?', [kept]);
      const row = await db.promises.get('SELECT state, backup_id, game_key FROM agent_commands WHERE id = ?', [cmd.id]);
      assert.deepStrictEqual(row, { state: 'succeeded', backup_id: null, game_key: 'steam:401' });
      const listed = (await commands.listForOwner(owner)).find((c) => c.id === cmd.id);
      assert.strictEqual(listed.kind, 'restore');
      assert.strictEqual(listed.backupId, null);
      // ...and the relaxed CHECK still refuses an OPEN restore with no backup, and a
      // non-restore that names one.
      await assert.rejects(db.promises.run(
        "INSERT INTO agent_commands (user_id, agent_id, kind, state, expires_at) VALUES (?, ?, 'restore', 'claimed', now())", [owner, pc.id]),
      (e) => e.code === '23514');
      await assert.rejects(db.promises.run(
        "INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, expires_at) VALUES (?, ?, 'rescan', ?, now())", [owner, pc.id, backup]),
      (e) => e.code === '23514');
    });

    await check('deleting the backup keeps a LAPSED restore\'s own reason, expired, not backup_deleted (CISO, Architect)', async () => {
      const old = await backupOf(owner, 'steam:402');
      const cmd = await restore(owner, pc.id, old);
      await db.promises.run("UPDATE agent_commands SET expires_at = now() - interval '1 second' WHERE id = ?", [cmd.id]);
      await db.promises.run('DELETE FROM save_backups WHERE id = ?', [old]);
      const row = await db.promises.get('SELECT state, error_code FROM agent_commands WHERE id = ?', [cmd.id]);
      assert.deepStrictEqual(row, { state: 'failed', error_code: 'expired' }, 'the trigger rewrote a lapsed restore\'s reason');
      const listed = (await commands.listForOwner(owner)).find((c) => c.id === cmd.id);
      assert.strictEqual(listed.errorCode, 'expired');
    });

    await check('deleting an ACCOUNT, or a computer\'s token, holding open and finished restores succeeds, in one transaction too (CISO)', async () => {
      // The trigger's UPDATE must not touch rows whose owner is going: in a transaction that
      // also wrote them, it would re-check their user FK and fail the whole delete.
      const gone = await add('cmdgone');
      await db.withTransaction(async (tx) => {
        const a = (await tx.query("INSERT INTO api_tokens (user_id, name, token_hash, scopes, created_at) VALUES (?, 'Agent · X', ?, '[\"agent\"]', now()) RETURNING id", [gone, 'f'.repeat(64)])).rows[0].id;
        const ag = (await tx.query("INSERT INTO agents (user_id, token_id, name, last_seen_at) VALUES (?, ?, 'X', now()) RETURNING id", [gone, a])).rows[0].id;
        const b1 = (await tx.query("INSERT INTO save_backups (user_id, agent_name, game_key, game_name, size_bytes, sha256, trigger) VALUES (?, 'X', 'steam:1', 'G', 1, ?, 'manual') RETURNING id", [gone, 'b'.repeat(64)])).rows[0].id;
        await tx.query("INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, game_key, state, finished_at, expires_at) VALUES (?, ?, 'restore', ?, 'steam:1', 'succeeded', now(), now())", [gone, ag, b1]);
        await tx.query("INSERT INTO agent_commands (user_id, agent_id, kind, backup_id, game_key, expires_at) VALUES (?, ?, 'restore', ?, 'steam:1', now() + interval '5 minutes')", [gone, ag, b1]);
        await tx.query('DELETE FROM users WHERE id = ?', [gone]);
      });
      assert.strictEqual((await db.promises.get('SELECT count(*)::int AS n FROM agent_commands WHERE user_id = ?', [gone])).n, 0);
      // Unpairing (the token goes, the agent and its commands cascade) with an open restore.
      const spare = await pairUp(owner, 'Spare');
      await agents.heartbeat(spare.tokenId, {});
      const b2 = await backupOf(owner, 'steam:403');
      const cmd = await restore(owner, spare.id, b2);
      await db.promises.run('DELETE FROM api_tokens WHERE id = ?', [spare.tokenId]);
      assert.ok(!(await db.promises.get('SELECT 1 FROM agent_commands WHERE id = ?', [cmd.id])));
      assert.ok(await db.promises.get('SELECT 1 FROM save_backups WHERE id = ?', [b2]), 'unpairing took the backup');
    });

    console.log('\ncancelling (AG-2b follow-up):');
    await check('the owner cancels a claimed command; the computer is free again and its late report is NOT_FOUND', async () => {
      const cmd = await commands.create(owner, pc.id, { kind: 'rescan' });
      const [claimed] = (await agents.heartbeat(pc.tokenId, {})).commands;
      assert.strictEqual(claimed.id, cmd.id);
      await assert.rejects(commands.cancel(other, cmd.id), (e) => e.code === 'not_found');
      const cancelled = await commands.cancel(owner, cmd.id);
      assert.strictEqual(cancelled.state, 'failed');
      assert.strictEqual(cancelled.errorCode, 'cancelled');
      await assert.rejects(commands.cancel(owner, cmd.id), (e) => e.code === 'conflict');
      await assert.rejects(commands.reportResult(pc.tokenId, cmd.id, { state: 'succeeded' }), (e) => e.code === 'not_found');
      const next = await commands.create(owner, pc.id, { kind: 'rescan' });
      assert.strictEqual(next.state, 'pending', 'a cancelled command still blocks the computer');
      await commands.cancel(owner, next.id);
      await assert.rejects(commands.cancel(owner, 999999999), (e) => e.code === 'not_found');
    });

    console.log('\nstarting (AG-5: the restore asks before it replaces anything):');
    await check('a started command cannot be cancelled; a cancelled one cannot be started', async () => {
      const notifications = require('../../services/notifications');
      const sent = [];
      const real = notifications.notifyRemoteRestore;
      notifications.notifyRemoteRestore = async (username, details) => { sent.push({ username, details }); return {}; };
      try {
        const b = await backupOf(owner, 'steam:404');
        const cmd = await restore(owner, pc.id, b);
        await new Promise((r) => setImmediate(r));
        await new Promise((r) => setTimeout(r, 50));
        assert.strictEqual(sent.length, 1, 'a queued restore notifies the owner once');
        assert.strictEqual(sent[0].username, 'cmdowner');
        assert.strictEqual(sent[0].details.computerName, 'Gaming PC');
        assert.strictEqual(sent[0].details.gameName, 'G');
        // Not started before it is claimed, nor by another computer.
        await assert.rejects(commands.start(pc.tokenId, cmd.id), (e) => e.code === 'not_found');
        const [claimed] = (await agents.heartbeat(pc.tokenId, {})).commands;
        assert.strictEqual(claimed.id, cmd.id);
        await assert.rejects(commands.start(laptop.tokenId, cmd.id), (e) => e.code === 'not_found');
        const started = await commands.start(pc.tokenId, cmd.id);
        assert.ok(started.startedAt, 'startedAt is set');
        const again = await commands.start(pc.tokenId, cmd.id);
        assert.strictEqual(again.startedAt, started.startedAt, 'a retried start keeps the first time');
        await assert.rejects(commands.cancel(owner, cmd.id), (e) => e.code === 'conflict' && /started/.test(e.message));
        const done = await commands.reportResult(pc.tokenId, cmd.id, { state: 'succeeded' });
        assert.strictEqual(done.state, 'succeeded');
        // The other way round: cancelled first, then the computer's start is refused.
        const rescan = await commands.create(owner, pc.id, { kind: 'rescan' });
        await agents.heartbeat(pc.tokenId, {});
        await commands.cancel(owner, rescan.id);
        await assert.rejects(commands.start(pc.tokenId, rescan.id), (e) => e.code === 'not_found');
        // A backup or rescan notifies nobody.
        assert.strictEqual(sent.length, 1);
      } finally {
        notifications.notifyRemoteRestore = real;
      }
    });

    await check('a backup whose restore has STARTED cannot be deleted; one deleted first cannot be started', async () => {
      const saves = require('../../services/saves');
      // deleteForOwner needs a storage folder; the suite must not depend on one being set.
      const previousDir = process.env.SAVES_DIR;
      process.env.SAVES_DIR = fs.mkdtempSync(path.join(os.tmpdir(), 'gt-cmd-saves-'));
      try {
      // claim, start, delete: the delete is refused and the restore stays open.
      const b1 = await backupOf(owner, 'steam:405');
      const c1 = await restore(owner, pc.id, b1);
      await agents.heartbeat(pc.tokenId, {});
      await commands.start(pc.tokenId, c1.id);
      await assert.rejects(saves.deleteForOwner(owner, b1), (e) => e.code === 'conflict' && /running/.test(e.message));
      const still = await db.promises.get('SELECT state, backup_id FROM agent_commands WHERE id = ?', [c1.id]);
      assert.deepStrictEqual([still.state, still.backup_id], ['claimed', b1]);
      await commands.reportResult(pc.tokenId, c1.id, { state: 'succeeded' });
      await saves.deleteForOwner(owner, b1);   // finished: deletable, and the history keeps the success
      const kept = await db.promises.get('SELECT state FROM agent_commands WHERE id = ?', [c1.id]);
      assert.strictEqual(kept.state, 'succeeded');
      // claim, delete, start: the trigger failed it, so the computer replaces nothing.
      const b2 = await backupOf(owner, 'steam:406');
      const c2 = await restore(owner, pc.id, b2);
      await agents.heartbeat(pc.tokenId, {});
      await saves.deleteForOwner(owner, b2);
      await assert.rejects(commands.start(pc.tokenId, c2.id), (e) => e.code === 'not_found');
      const failedRow = await db.promises.get('SELECT state, error_code FROM agent_commands WHERE id = ?', [c2.id]);
      assert.deepStrictEqual([failedRow.state, failedRow.error_code], ['failed', 'backup_deleted']);
      } finally {
        await finishAll(pc.id);   // one failure here must not leave the computer busy for the next check
        if (previousDir === undefined) delete process.env.SAVES_DIR; else process.env.SAVES_DIR = previousDir;
      }
    });

    await check('start is refused late in the claim, so a granted start can always report in time', async () => {
      const b = await backupOf(owner, 'steam:407');
      const late = await restore(owner, pc.id, b);
      await agents.heartbeat(pc.tokenId, {});
      await db.promises.run(`UPDATE agent_commands SET claimed_at = now() - interval '21 minutes' WHERE id = ?`, [late.id]);
      await assert.rejects(commands.start(pc.tokenId, late.id), (e) => e.code === 'not_found');
      // A start that ALREADY landed is still answered the same when retried (a lost response).
      await db.promises.run(`UPDATE agent_commands SET claimed_at = now(), started_at = NULL WHERE id = ?`, [late.id]);
      const first = await commands.start(pc.tokenId, late.id);
      await db.promises.run(`UPDATE agent_commands SET claimed_at = now() - interval '21 minutes' WHERE id = ?`, [late.id]);
      const retried = await commands.start(pc.tokenId, late.id);
      assert.strictEqual(retried.startedAt, first.startedAt);
      await commands.reportResult(pc.tokenId, late.id, { state: 'succeeded' });
    });

    await check('the restore summary describes the same backup and computer, and owner-only', async () => {
      const s = await commands.restoreSummary(owner, pc.id, backup);
      assert.strictEqual(s.computer.name, 'Gaming PC');
      assert.strictEqual(s.computer.online, true);
      assert.strictEqual(s.backup.gameKey, 'steam:620');
      assert.strictEqual(s.installedOnComputer, false);
      assert.ok(s.effects.length >= 2);
      await assert.rejects(commands.restoreSummary(other, pc.id, backup), (e) => e.code === 'not_found');
      await assert.rejects(commands.restoreSummary(owner, pc.id, theirBackup), (e) => e.code === 'not_found');
    });
  } finally {
    await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
  }

  console.log(`\n${n - failed}/${n} remote-command checks passed`);
  await db.close();
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error('HARNESS ERROR:', e); process.exit(1); });
