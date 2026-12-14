// Migration lock integration test — needs a REAL Postgres, run by the smoke-test job
// inside the backend container. NOT part of `npm test`.
//
// ROADMAP CC-7: runMigrations took a SESSION-level advisory lock and then only called
// client.release(), which returns the connection to the pool with the session -- and
// the lock -- still alive. Whether a lock is held is a fact only the server knows, so
// this asks pg_locks after a run.
const assert = require('assert');
const db = require('../../db');
const { runMigrations } = require('../../schema-migrate');

let n = 0, failed = 0;
const ok = (label) => { n++; console.log('  ok  ' + label); };
const fail = (label, e) => { n++; failed++; console.log('  FAIL ' + label + ' -> ' + e.message); };
async function check(label, fn) { try { await fn(); ok(label); } catch (e) { fail(label, e); } }

// 4127710501 fits in 32 bits, so pg_locks shows it as classid 0 / objid <key>.
const HELD = `SELECT count(*)::int AS n FROM pg_locks
               WHERE locktype = 'advisory' AND classid = 0 AND objid = 4127710501 AND granted`;

(async () => {
  console.log('\nthe migration lock (CC-7):');
  await check('no session still holds the migration lock after a run', async () => {
    await runMigrations();
    const { n: held } = await db.promises.get(HELD, []);
    assert.strictEqual(held, 0, 'the advisory lock survived on a pooled connection');
  });
  await check('a second PROCESS migrating straight after is not blocked by the first', async () => {
    // A separate process, because the lock is re-entrant within one session: this
    // process's pool would reuse the connection that holds it and sail through. The
    // case that hung was a SECOND backend -- an overlapping deploy or a rollback.
    const { execFile } = require('child_process');
    const path = require('path');
    const code = "require('./schema-migrate').runMigrations()"
      + ".then(() => process.exit(0)).catch((e) => { console.error(e.message); process.exit(1); })";
    await new Promise((resolve, reject) => {
      execFile(process.execPath, ['-e', code],
        { cwd: path.join(__dirname, '..', '..'), timeout: 8000, env: process.env },
        (err, stdout, stderr) => (err
          ? reject(new Error(err.killed ? 'the second process blocked on the migration lock' : String(stderr).trim()))
          : resolve()));
    });
  });


  console.log('\nthe migration ignores the pool\'s statement_timeout (REV-13):');
  await check('a migration that waits on the lock longer than statement_timeout still succeeds', async () => {
    // Another session holds the lock for 1.5 s; the migrating PROCESS runs with a
    // 300 ms pool timeout. Before REV-13 the lock wait itself was cancelled (57014)
    // and the backend exited -- a crash-loop on every overlapping start.
    const { execFile } = require('child_process');
    const path = require('path');
    const holder = await db.pool.connect();
    try {
      await holder.query('SELECT pg_advisory_lock($1)', [4127710501]);
      const code = "require('./schema-migrate').runMigrations()"
        + ".then(() => process.exit(0)).catch((e) => { console.error(e.message); process.exit(1); })";
      const child = new Promise((resolve, reject) => {
        execFile(process.execPath, ['-e', code],
          { cwd: path.join(__dirname, '..', '..'), timeout: 10000,
            env: { ...process.env, PG_STATEMENT_TIMEOUT_MS: '300' } },
          (err, stdout, stderr) => (err ? reject(new Error(String(stderr).trim() || err.message)) : resolve()));
      });
      child.catch(() => {}); // it may fail before it is awaited; the await below reports it
      await new Promise((r) => setTimeout(r, 1500));
      await holder.query('SELECT pg_advisory_unlock($1)', [4127710501]);
      await child;
    } finally {
      holder.release(true);
    }
  });
  await check('no pooled connection inherits the unbounded timeout', async () => {
    await runMigrations();
    // Several reads, so any connection the pool hands out is looked at.
    const seen = await Promise.all([1, 2, 3, 4].map(() =>
      db.promises.get('SHOW statement_timeout', [])));
    for (const row of seen) {
      assert.notStrictEqual(row.statement_timeout, '0', 'a pooled session kept statement_timeout = 0');
    }
  });

  console.log(`\n${n - failed}/${n} passed`);
  await db.close?.();
  process.exit(failed ? 1 : 0);
})().catch((e) => { console.error('HARNESS ERROR:', e); process.exit(1); });
