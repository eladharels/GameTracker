// services/stats.js against a REAL Postgres. Run by the smoke-test job inside the
// backend container; NOT part of `npm test`.
//
// The pairing logic is why this cannot be a unit test. "How long did that take" is a
// correlated subquery picking the most recent `playing` BEFORE each `done`, and the
// case it exists for — a game finished, replayed and finished again — is a property of
// what Postgres returns, not of any JavaScript this file could stub. A test that
// asserted the SQL string would pass on a query that produces the wrong rows.

const assert = require('assert');
const db = require('../../db');
const lib = require('../../services/library');
const stats = require('../../services/stats');

let n = 0, failed = 0;
async function check(label, fn) {
  try { await fn(); n++; console.log('  ok  ' + label); }
  catch (e) { n++; failed++; console.log('  FAIL ' + label + ' -> ' + e.message); }
}

// changed_at defaults to now(), so ordering is controlled by moving rows afterwards.
const shift = (userId, gameId, toStatus, daysAgo) => db.promises.run(
  `UPDATE user_game_status_events SET changed_at = now() - (? || ' days')::interval
    WHERE id = (SELECT MAX(id) FROM user_game_status_events
                 WHERE user_id = ? AND game_id = ? AND to_status = ?)`,
  [String(daysAgo), userId, gameId, toStatus]);

(async () => {
  await db.promises.run("DELETE FROM users WHERE username = 'statstest'");
  await db.promises.run(
    "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES ('statstest','x',0,'now','local')");
  const { id: uid } = await db.promises.get("SELECT id FROM users WHERE username='statstest'");
  const past = '2020-01-01';

  await check('an empty log reports zero coverage, not a fabricated start date', async () => {
    const s = await stats.summary(uid);
    assert.strictEqual(s.trackingSince, null, 'invented a tracking start with no events');
    assert.deepStrictEqual(s.completions, []);
    assert.deepStrictEqual(s.durations, []);
    assert.strictEqual(s.coverage.recordedCompletions, 0);
  });

  // One game played straight through.
  await lib.upsertGame(uid, { gameId: 'igdb_a', gameName: 'Alpha', releaseDate: past, status: 'wishlist' });
  await lib.setStatus(uid, 'igdb_a', 'playing');
  await shift(uid, 'igdb_a', 'playing', 20);
  await lib.setStatus(uid, 'igdb_a', 'done');
  await shift(uid, 'igdb_a', 'done', 5);

  await check('a finished game reports a duration from playing -> done', async () => {
    const s = await stats.summary(uid);
    assert.strictEqual(s.durations.length, 1, `expected 1 duration, got ${s.durations.length}`);
    assert.strictEqual(s.durations[0].name, 'Alpha');
    assert.strictEqual(s.durations[0].days, 15, `expected 15 days, got ${s.durations[0].days}`);
  });

  // The case the correlated MAX exists for: replayed and finished again.
  await lib.setStatus(uid, 'igdb_a', 'playing');
  await shift(uid, 'igdb_a', 'playing', 3);
  await lib.setStatus(uid, 'igdb_a', 'done');

  await check('a REPLAYED game pairs each done with the playing that preceded IT', async () => {
    const s = await stats.summary(uid);
    assert.strictEqual(s.durations.length, 2, `expected 2 durations, got ${s.durations.length}`);
    const [first, second] = s.durations;
    assert.strictEqual(first.days, 15, 'the first run changed');
    // Second run: playing 3 days ago -> done now. NOT 20 days, which is what pairing
    // against the earliest `playing` would give.
    assert.ok(second.days >= 2.9 && second.days <= 3.1,
      `second run should be ~3 days, got ${second.days} — it paired with the wrong start`);
  });

  await check('a done with no preceding playing is DROPPED, not guessed from added_at', async () => {
    await lib.upsertGame(uid, { gameId: 'igdb_b', gameName: 'Beta', releaseDate: past, status: 'done' });
    const s = await stats.summary(uid);
    assert.strictEqual(s.completions.length, 3, 'the completion itself should still count');
    assert.strictEqual(s.durations.length, 2, 'a duration was invented for a game never marked playing');
  });

  await check('the release sweep does NOT appear as a completion', async () => {
    await lib.upsertGame(uid, { gameId: 'igdb_c', gameName: 'Gamma', releaseDate: '2099-01-01', status: 'wishlist' });
    await db.promises.run(
      `INSERT INTO user_game_status_events (user_id, game_id, from_status, to_status, source)
       VALUES (?, 'igdb_c', 'unreleased', 'done', 'release_sweep')`, [uid]);
    const s = await stats.summary(uid);
    assert.strictEqual(s.completions.length, 3,
      'a release_sweep event was counted as the user finishing a game');
    assert.ok(s.coverage.totalEvents > s.coverage.userEvents,
      'system events should still be counted in the total, for provenance');
  });

  await check('removing a game KEEPS its completion, with a null name', async () => {
    await lib.removeGame(uid, 'igdb_b');
    const s = await stats.summary(uid);
    assert.strictEqual(s.completions.length, 3, 'tidying the library destroyed a completion');
    const orphan = s.completions.find((c) => c.gameId === 'igdb_b');
    assert.ok(orphan, 'the removed game vanished from history');
    assert.strictEqual(orphan.name, null, 'expected a null name for a removed game');
  });

  await check('another user\'s completions are NEVER visible', async () => {
    // stats.js calls `WHERE user_id = ?` "the entire authorization boundary" and
    // nothing asserted it. Dropping that predicate from completions(), durations() or
    // the libraryDone count would show one account another's history with CI green —
    // the LEFT JOINs carry the user predicate too, so this covers those as well.
    await db.promises.run("DELETE FROM users WHERE username = 'statsother'");
    await db.promises.run(
      "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES ('statsother','x',0,'now','local')");
    const other = await db.promises.get("SELECT id FROM users WHERE username='statsother'");
    await lib.upsertGame(other.id, { gameId: 'igdb_zz', gameName: 'NotYours', releaseDate: past, status: 'wishlist' });
    await lib.setStatus(other.id, 'igdb_zz', 'playing');
    await lib.setStatus(other.id, 'igdb_zz', 'done');

    const mine = await stats.summary(uid);
    assert.ok(!mine.completions.some((c) => c.gameId === 'igdb_zz'),
      "another account's completion appeared in this user's statistics");
    assert.ok(!mine.durations.some((d) => d.gameId === 'igdb_zz'),
      "another account's duration appeared in this user's statistics");
    assert.ok(!mine.completions.some((c) => c.name === 'NotYours'),
      "another account's game_name leaked through the LEFT JOIN");

    const theirs = await stats.summary(other.id);
    assert.strictEqual(theirs.completions.length, 1, 'the other user should see exactly their own');
    assert.strictEqual(theirs.coverage.libraryDone, 1, 'libraryDone counted across accounts');
    await db.promises.run('DELETE FROM users WHERE id = ?', [other.id]);
  });

  await check('a duration ignores a non-user `playing` between start and finish', async () => {
    // durations() filters p.source = 'user' on the inner scan. Without it a
    // metadata_refresh landing between a real start and the finish would be picked as
    // the start and report a much shorter time than the user actually spent.
    await lib.upsertGame(uid, { gameId: 'igdb_src', gameName: 'Src', releaseDate: past, status: 'wishlist' });
    await lib.setStatus(uid, 'igdb_src', 'playing');
    await shift(uid, 'igdb_src', 'playing', 10);
    await db.promises.run(
      `INSERT INTO user_game_status_events (user_id, game_id, from_status, to_status, source, changed_at)
       VALUES (?, 'igdb_src', 'playing', 'playing', 'metadata_refresh', now() - interval '1 day')`, [uid]);
    await lib.setStatus(uid, 'igdb_src', 'done');
    const s = await stats.summary(uid);
    const d = s.durations.find((x) => x.gameId === 'igdb_src');
    assert.ok(d, 'no duration recorded for the game');
    assert.ok(d.days >= 9.5, `paired with a non-user event: got ${d.days} days, expected ~10`);
  });

  await check('coverage states what the log does NOT know', async () => {
    const s = await stats.summary(uid);
    assert.ok(typeof s.coverage.libraryDone === 'number');
    assert.ok(typeof s.coverage.recordedCompletions === 'number');
    assert.ok(s.trackingSince, 'trackingSince missing once events exist');
    assert.ok(!Number.isNaN(Date.parse(s.trackingSince)), 'trackingSince is not a valid ISO date');
  });

  await check('counts are NUMBERS, not the strings Postgres returns for bigint', async () => {
    const s = await stats.summary(uid);
    // `truncated` is a boolean by design; every other coverage field is a count and
    // must be a NUMBER. Postgres returns bigint as a string (db.js divergence #8), so a
    // dropped ::int cast turns `3 + 4` into '34' on the page.
    for (const [k, v] of Object.entries(s.coverage)) {
      const expected = k === 'truncated' ? 'boolean' : 'number';
      assert.strictEqual(typeof v, expected,
        `coverage.${k} is ${typeof v}, expected ${expected}` +
        (expected === 'number' ? ' — the ::int cast is missing' : ''));
    }
    assert.strictEqual(s.coverage.truncated, false, 'a small fixture reported as truncated');
  });

  console.log('\nwhich game, and when (the page names games, not just counts):');

  await check('inProgress reports a start date and elapsed days', async () => {
    // The one thing the library response cannot answer: `status='playing'` is on the row,
    // but WHEN it became playing exists only here.
    await lib.upsertGame(uid, { gameId: 'igdb_ip', gameName: 'Hades', releaseDate: past, status: 'playing' });
    await shift(uid, 'igdb_ip', 'playing', 23);
    const s = await stats.summary(uid);
    const row = s.inProgress.find((g) => g.gameId === 'igdb_ip');
    assert.ok(row, 'a game currently playing is missing from inProgress');
    assert.strictEqual(row.name, 'Hades');
    assert.ok(Math.abs(row.days - 23) < 0.1, `elapsed was ${row.days}, expected ~23`);
  });

  await check('a game playing since BEFORE tracking reports null days, not zero', async () => {
    // The distinction the whole feature rests on. A 0 here would render as "started
    // today" on a game someone has been playing for a year.
    await lib.upsertGame(uid, { gameId: 'igdb_old', gameName: 'Old Save', releaseDate: past, status: 'playing' });
    await db.promises.run("DELETE FROM user_game_status_events WHERE user_id = ? AND game_id = 'igdb_old'", [uid]);
    const s = await stats.summary(uid);
    const row = s.inProgress.find((g) => g.gameId === 'igdb_old');
    assert.ok(row, 'a game with no recorded start was dropped instead of reported');
    assert.strictEqual(row.startedAt, null);
    assert.strictEqual(row.days, null, 'an unknown start was reported as a number');
  });

  await check('a finished game carries the name and date the page shows', async () => {
    // Creates its own fixture: an earlier test in this file REMOVES a game on purpose,
    // to prove its history survives with a null name. Depending on what those left
    // behind would make this pass or fail for reasons unrelated to what it asserts.
    await lib.upsertGame(uid, { gameId: 'igdb_named', gameName: 'Named Game', releaseDate: past, status: 'playing' });
    await lib.setStatus(uid, 'igdb_named', 'done');
    const s = await stats.summary(uid);
    const done = s.completions.filter((c) => c.name);
    assert.ok(done.some((c) => c.gameId === 'igdb_named' && c.name === 'Named Game'),
      'a completion did not carry the game name the page renders');
    for (const c of done) {
      assert.ok(c.gameId && c.at, 'a completion is missing its id or date');
      assert.ok(!Number.isNaN(Date.parse(c.at)), `unparseable completion date: ${c.at}`);
    }
  });

  console.log('\ngameHistory (the per-game timeline behind the card and the modal):');

  await check('a played-then-finished game reports its duration and both events', async () => {
    await lib.upsertGame(uid, { gameId: 'igdb_h1', gameName: 'Elden Ring', releaseDate: past, status: 'playing' });
    await shift(uid, 'igdb_h1', 'playing', 40);
    await lib.setStatus(uid, 'igdb_h1', 'done');
    await shift(uid, 'igdb_h1', 'done', 8);
    const h = await stats.gameHistory(uid, 'igdb_h1');
    assert.ok(Math.abs(h.daysToFinish - 32) < 0.1, `daysToFinish was ${h.daysToFinish}, expected ~32`);
    assert.deepStrictEqual(h.events.map((e) => `${e.from}->${e.to}`), ['null->playing', 'playing->done']);
    assert.ok(h.events.every((e) => e.source === 'user'));
  });

  await check('history is ordered oldest-first, which is how a timeline reads', async () => {
    const h = await stats.gameHistory(uid, 'igdb_h1');
    const times = h.events.map((e) => Date.parse(e.at));
    assert.deepStrictEqual(times, [...times].sort((a, b) => a - b), 'history came back out of order');
  });

  await check('a game with no recorded history is EMPTY, not an error', async () => {
    const h = await stats.gameHistory(uid, 'igdb_never_touched');
    assert.deepStrictEqual(h.events, []);
    assert.strictEqual(h.daysToFinish, null);
    assert.strictEqual(h.finishedAt, null);
  });

  await check('history includes SYSTEM transitions, unlike the achievement queries', async () => {
    // The sweep is excluded from completions because nobody did it; here it is exactly
    // what the user needs explained — "why did this move on its own?"
    // Set up the way reality does it: a genuinely future-dated game is stored
    // `unreleased`, and later its date ARRIVES. Creating it with a past date instead
    // would be coerced straight to `wishlist` by the D7 rule, leaving the sweep nothing
    // to promote — which is the fix working, not a fixture problem.
    await lib.upsertGame(uid, { gameId: 'igdb_sw', gameName: 'Swept', releaseDate: '2099-01-01', status: 'unreleased' });
    await db.promises.run(
      "UPDATE user_games SET release_date = ? WHERE user_id = ? AND game_id = 'igdb_sw'", [past, uid]);
    // promoteReleased takes a USERNAME, not an id — it is the sweep's own signature.
    const swept = await lib.promoteReleased('statstest', 'igdb_sw');
    assert.strictEqual(swept.promoted, true, 'the fixture did not actually get swept');
    const h = await stats.gameHistory(uid, 'igdb_sw');
    const sys = h.events.filter((e) => e.source !== 'user');
    assert.ok(sys.length >= 1, 'the release sweep is missing from the game history');
    assert.strictEqual(sys[0].source, 'release_sweep');
    // ...and it must NOT be counted as a completion anywhere.
    const s = await stats.summary(uid);
    assert.ok(!s.completions.some((c) => c.gameId === 'igdb_sw'),
      'a swept game was counted as something the user finished');
  });

  await check('another user\'s history is NEVER visible', async () => {
    // `WHERE user_id = ?` is the entire authorization boundary for this read.
    await db.promises.run(
      "INSERT INTO users (username,password,can_manage_users,origin) VALUES ('statsnoop','x',0,'local') ON CONFLICT (username) DO NOTHING");
    const other = await db.promises.get("SELECT id FROM users WHERE username='statsnoop'");
    const h = await stats.gameHistory(other.id, 'igdb_h1');
    assert.deepStrictEqual(h.events, [], 'one user read another user\'s game history');
    await db.promises.run('DELETE FROM users WHERE id = ?', [other.id]);
  });

  await check('coverage counts GAMES the log saw finished, not completion EVENTS (CC-16)', async () => {
    // One account, two done games: A finished TWICE (done, replay, done), B done with no
    // recorded event at all (it predates the log). The old count was events: 2 -- which
    // made "unrecorded" 2 - 2 = 0 and hid B. The truth is 1 recorded, 1 unrecorded.
    await db.promises.run("DELETE FROM users WHERE username = 'statscov'");
    await db.promises.run(
      "INSERT INTO users (username, password, can_manage_users, created_at, origin) VALUES ('statscov','x',0,'now','local')");
    const { id: cid } = await db.promises.get("SELECT id FROM users WHERE username='statscov'");
    await lib.upsertGame(cid, { gameId: 'igdb_ca', gameName: 'A', releaseDate: past, status: 'playing' });
    await lib.setStatus(cid, 'igdb_ca', 'done');
    await lib.setStatus(cid, 'igdb_ca', 'playing');
    await lib.setStatus(cid, 'igdb_ca', 'done');
    // B is written straight to the table: a game done before the event log existed.
    await db.promises.run(
      "INSERT INTO user_games (user_id, game_id, game_name, release_date, status) VALUES (?, 'igdb_cb', 'B', ?, 'done')",
      [cid, past]);
    const s = await stats.summary(cid);
    assert.strictEqual(s.coverage.libraryDone, 2);
    assert.strictEqual(s.coverage.recordedCompletions, 1, `recordedCompletions=${s.coverage.recordedCompletions}`);
    const a = await stats.agentSummary(cid, {});
    assert.strictEqual(a.coverage.unrecordedCompletions, 1, 'a game finished twice hid one never recorded');
    await db.promises.run('DELETE FROM users WHERE id = ?', [cid]);
  });

  console.log('\npaused (migration 014): time on hold is not play time:');

  // Each step's event is moved into the past after it is written; `shift` moves the
  // NEWEST event with that status, so a second `playing` is shifted after it exists.
  await check('a paused stretch is left out of the finished duration', async () => {
    // Added straight as playing: an `added` event left at now() would sit AFTER the
    // shifted start and, being neither playing nor paused, end the run there.
    await lib.upsertGame(uid, { gameId: 'igdb_pz', gameName: 'Paused One', releaseDate: past, status: 'playing' });
    await shift(uid, 'igdb_pz', 'playing', 30);
    await lib.setStatus(uid, 'igdb_pz', 'paused');
    await shift(uid, 'igdb_pz', 'paused', 25);
    await lib.setStatus(uid, 'igdb_pz', 'playing');
    await shift(uid, 'igdb_pz', 'playing', 10);
    await lib.setStatus(uid, 'igdb_pz', 'done');
    await shift(uid, 'igdb_pz', 'done', 5);
    const s = await stats.summary(uid);
    const d = s.durations.find((r) => r.gameId === 'igdb_pz');
    assert.ok(d, 'a paused-then-finished game has no duration');
    // 30 -> 25 played, 25 -> 10 paused, 10 -> 5 played: 10 days of play over a 25-day span.
    assert.strictEqual(d.days, 10, `expected 10 days of play, got ${d.days}`);
    assert.strictEqual(new Date(d.startedAt).toISOString().slice(0, 10),
      new Date(Date.now() - 30 * 86400000).toISOString().slice(0, 10), 'the run starts at its FIRST playing');
    const h = await stats.gameHistory(uid, 'igdb_pz');
    assert.strictEqual(h.daysToFinish, 10, `the modal headline says ${h.daysToFinish}`);
  });

  await check('a paused game is listed apart, its clock standing still', async () => {
    // Added straight as playing: an `added` event left at now() would sit AFTER the
    // shifted start and, being neither playing nor paused, end the run there.
    await lib.upsertGame(uid, { gameId: 'igdb_hold', gameName: 'On Hold', releaseDate: past, status: 'playing' });
    await shift(uid, 'igdb_hold', 'playing', 12);
    await lib.setStatus(uid, 'igdb_hold', 'paused');
    await shift(uid, 'igdb_hold', 'paused', 4);
    const s = await stats.summary(uid);
    assert.ok(!s.inProgress.some((g) => g.gameId === 'igdb_hold'), 'a paused game is listed as playing');
    const row = s.paused.find((g) => g.gameId === 'igdb_hold');
    assert.ok(row, 'a paused game is missing from the paused list');
    assert.ok(Math.abs(row.days - 8) < 0.1, `play time was ${row.days}, expected ~8 (12 days ago to 4 days ago)`);
    assert.ok(row.pausedAt, 'pausedAt is missing');
  });

  await check('resuming continues the same run: earlier play still counts', async () => {
    await lib.setStatus(uid, 'igdb_hold', 'playing');
    await shift(uid, 'igdb_hold', 'playing', 1);
    const s = await stats.summary(uid);
    const row = s.inProgress.find((g) => g.gameId === 'igdb_hold');
    assert.ok(row, 'a resumed game is not in progress');
    // 8 days before the pause, then 1 day since resuming; the 3 paused days do not count.
    assert.ok(Math.abs(row.days - 9) < 0.1, `play time was ${row.days}, expected ~9`);
    assert.ok(!s.paused.some((g) => g.gameId === 'igdb_hold'), 'a resumed game is still listed as paused');
  });

  await check('a game paused without ever playing has no clock, never a zero', async () => {
    await lib.upsertGame(uid, { gameId: 'igdb_np', gameName: 'Never Played', releaseDate: past, status: 'backlog' });
    await lib.setStatus(uid, 'igdb_np', 'paused');
    const s = await stats.summary(uid);
    const row = s.paused.find((g) => g.gameId === 'igdb_np');
    assert.ok(row, 'a paused game is missing');
    assert.strictEqual(row.startedAt, null);
    assert.strictEqual(row.days, null, 'a game never played reports play time');
  });

  await check('paused is a status the database accepts, counted for the agent', async () => {
    const a = await stats.agentSummary(uid, {});
    assert.strictEqual(typeof a.statusCounts.paused, 'number', 'statusCounts has no paused');
    assert.ok(a.statusCounts.paused >= 1);
  });

  await db.promises.run('DELETE FROM users WHERE id = ?', [uid]);

  console.log(`\n${n - failed}/${n} passed`);
  await db.close?.();
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error('HARNESS ERROR:', e); process.exit(1); });
