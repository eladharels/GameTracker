// Paired computers against a REAL Postgres (ROADMAP AG-2b) — run by the smoke-test job
// inside the backend container. NOT part of `npm test`.
//
// What a stub cannot see: that pairing commits the token and the computer TOGETHER, that
// revoking the token removes the computer through ON DELETE CASCADE (the unpair rule),
// that migration 007's CHECK refuses a combined scope, that the unnest() insert stores
// what was reported, and that a token minted by pairing verifies as an agent token.
const assert = require('assert');
const db = require('../../db');
const authService = require('../../services/auth');
const agents = require('../../services/agents');
const saves = require('../../services/saves');

let n = 0, failed = 0;
const ok = (label) => { n++; console.log('  ok  ' + label); };
const fail = (label, e) => { n++; failed++; console.log('  FAIL ' + label + ' -> ' + e.message); };
async function check(label, fn) { try { await fn(); ok(label); } catch (e) { fail(label, e); } }

(async () => {
  const names = ['agowner', 'agother'];
  await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
  const add = async (u) => (await db.promises.run(
    "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES (?, 'x', 1, 'now', 'local') RETURNING id",
    [u])).lastID;
  const owner = await add('agowner');
  const other = await add('agother');

  try {
    console.log('\npairing (AG-2b):');
    let paired;
    await check('pairing creates the computer and an agent-only token, which verifies', async () => {
      paired = await agents.pair(owner, 'Gaming PC');
      assert.ok(paired.token.startsWith(authService.TOKEN_PREFIX));
      const identity = await authService.verifyToken(paired.token);
      assert.ok(identity, 'the paired token does not verify');
      assert.deepStrictEqual(identity.scopes, ['agent']);
      assert.strictEqual(authService.authorize(identity).can_manage_users, false,
        'an agent token on an admin account carried the admin flag');
      const self = await agents.self(identity.tokenId);
      assert.strictEqual(self.name, 'Gaming PC');
      assert.strictEqual(self.username, 'agowner');
    });

    await check('a duplicate name is a CONFLICT and leaves no stray token behind', async () => {
      const before = (await db.promises.get('SELECT count(*)::int AS n FROM api_tokens WHERE user_id = ?', [owner])).n;
      await assert.rejects(agents.pair(owner, 'Gaming PC'), (err) => err.code === 'conflict');
      const after = (await db.promises.get('SELECT count(*)::int AS n FROM api_tokens WHERE user_id = ?', [owner])).n;
      assert.strictEqual(after, before);
    });

    await check('migration 007: the CHECK allows ["agent"] and refuses any combination', async () => {
      await assert.rejects(db.promises.run(
        `INSERT INTO api_tokens (user_id, name, token_hash, scopes, created_at)
         VALUES (?, 'mix', 'h-mix', '["agent","library"]', 'now')`, [owner]), (err) => err.code === '23514');
    });

    console.log('\nheartbeat and installed games:');
    const tokenId = (await authService.verifyToken(paired.token)).tokenId;
    await check('a heartbeat marks the computer online and stores its validated summary', async () => {
      await agents.heartbeat(tokenId, { agentVersion: '0.1.0', ludusaviVersion: '0.31.0', osVersion: 'Windows 11', summary: { discovered: 2, bySource: { steam: 2 } } });
      const [pc] = await agents.listForOwner(owner);
      assert.strictEqual(pc.online, true);
      assert.strictEqual(pc.agentVersion, '0.1.0');
      assert.deepStrictEqual(pc.summary, { discovered: 2, bySource: { steam: 2 } });
      // ONE rule: an omitted field keeps its last value -- the summary and the versions alike.
      await agents.heartbeat(tokenId, {});
      const kept = (await agents.listForOwner(owner))[0];
      assert.deepStrictEqual(kept.summary, { discovered: 2, bySource: { steam: 2 } });
      assert.deepStrictEqual([kept.agentVersion, kept.ludusaviVersion, kept.osVersion], ['0.1.0', '0.31.0', 'Windows 11']);
    });

    await check('two reports from one computer at the same time both succeed (no key collision)', async () => {
      const games = (n) => ({ games: Array.from({ length: n }, (_, i) => ({ key: `steam:${i}`, name: `G${i}`, source: 'steam' })) });
      await Promise.all([agents.reportGames(tokenId, games(50)), agents.reportGames(tokenId, games(40))]);
      const n = (await db.promises.get('SELECT count(*)::int AS n FROM agent_games WHERE user_id = ?', [owner])).n;
      assert.ok(n === 50 || n === 40, `a concurrent report left ${n} rows`);
    });

    await check('a games report REPLACES the list, and stores what was sent', async () => {
      await agents.reportGames(tokenId, { games: [
        { key: 'steam:620', name: 'Portal 2', source: 'steam', steamAppId: '620', hasSaves: true, saveBytes: 1234 },
        { key: 'folder:Indie', name: 'Indie', source: 'folder' },
      ] });
      await agents.reportGames(tokenId, { games: [
        { key: 'steam:620', name: 'Portal 2', source: 'steam', steamAppId: '620', hasSaves: true, saveBytes: 999 },
      ] });
      const rows = await db.promises.all('SELECT game_key, user_id, save_bytes, has_saves FROM agent_games WHERE user_id = ?', [owner]);
      assert.deepStrictEqual(rows.map((r) => [r.game_key, r.user_id, Number(r.save_bytes), r.has_saves]),
        [['steam:620', owner, 999, true]]);
      assert.strictEqual((await agents.listForOwner(owner))[0].installedGames, 1);
    });

    console.log('\nlinking to the library (AG-4):');
    await check('installed games and a game\'s backups link to the library by Steam id, owner-scoped', async () => {
      // The library: Portal 2 by its Steam id under ANOTHER name, Indie by name only.
      await db.promises.run(
        `INSERT INTO user_games (user_id, game_id, game_name, status, steam_app_id)
         VALUES (?, 'igdb_72', 'Portal 2 (2011)', 'done', '620'), (?, 'igdb_99', 'Indie', 'backlog', NULL)`, [owner, owner]);
      await agents.reportGames(tokenId, { games: [
        { key: 'steam:620', name: 'Portal 2', source: 'steam', steamAppId: '620', hasSaves: true, saveBytes: 999 },
        { key: 'folder:Indie', name: 'Indie', source: 'folder' },
      ] });
      const installed = await agents.installedForOwner(owner);
      assert.deepStrictEqual(installed.map((g) => [g.gameKey, g.libraryGameId, g.match]),
        [['folder:Indie', 'igdb_99', 'name'], ['steam:620', 'igdb_72', 'steam']]);
      const [named] = await agents.listForOwner(owner);
      assert.ok(installed.every((g) => g.agentName === named.name), 'each installed game names its computer');
      assert.deepStrictEqual(await agents.installedForOwner(other), [], "another account saw this owner's computer");

      const [pc] = await agents.listForOwner(owner);
      const sha = 'c'.repeat(64);
      await db.promises.run(
        `INSERT INTO save_backups (user_id, agent_id, agent_name, game_key, game_name, size_bytes, sha256, trigger)
         VALUES (?, ?, 'Gaming PC', 'steam:620', 'Portal 2', 10, ?, 'manual'),
                (?, ?, 'Gaming PC', 'folder:Indie', 'Indie', 10, ?, 'manual')`,
        [owner, pc.id, sha, owner, pc.id, sha]);
      const forPortal = await saves.listForLibraryGame(owner, 'igdb_72');
      assert.deepStrictEqual(forPortal.map((b) => b.gameKey), ['steam:620']);
      await assert.rejects(saves.listForLibraryGame(other, 'igdb_72'), (err) => err.code === 'not_found');
      await db.promises.run('DELETE FROM save_backups WHERE user_id = ?', [owner]);
    });

    console.log('\nunpairing:');
    await check("another account's computer id is NOT_FOUND and removes nothing", async () => {
      const [pc] = await agents.listForOwner(owner);
      await assert.rejects(agents.unpair(other, pc.id), (err) => err.code === 'not_found');
      assert.strictEqual((await agents.listForOwner(owner)).length, 1);
    });

    await check('unpairing revokes the token and cascades the computer and its games away', async () => {
      const [pc] = await agents.listForOwner(owner);
      await agents.unpair(owner, pc.id);
      assert.strictEqual(await authService.verifyToken(paired.token), null, 'the token still verifies');
      assert.strictEqual((await agents.listForOwner(owner)).length, 0);
      const games = await db.promises.get('SELECT count(*)::int AS n FROM agent_games WHERE user_id = ?', [owner]);
      assert.strictEqual(games.n, 0);
    });

    await check('revoking the token from the TOKEN list also unpairs (one identity)', async () => {
      const again = await agents.pair(owner, 'Laptop');
      const identity = await authService.verifyToken(again.token);
      await authService.revokeToken(identity.tokenId, owner);
      assert.strictEqual((await agents.listForOwner(owner)).length, 0);
    });

    await check('at most 10 computers per account', async () => {
      for (let i = 0; i < agents.MAX_AGENTS_PER_USER; i++) await agents.pair(owner, `pc-${i}`);
      await assert.rejects(agents.pair(owner, 'one-too-many'), (err) => err.code === 'conflict');
    });
  } finally {
    await db.promises.run('DELETE FROM users WHERE username = ANY(?::text[])', [names]);
  }

  console.log(`\n${n - failed}/${n} passed`);
  await db.close?.();
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error('HARNESS ERROR:', e); process.exit(1); });
