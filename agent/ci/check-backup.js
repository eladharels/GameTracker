'use strict';
// CI only (.github/workflows/agent.yml): opens a stored save backup -- the agent's outer zip
// of mapping.yaml + Ludusavi's zip -- and asserts what the inner zip holds. No dependencies:
// the zip reader is ./zip.js.
//   node check-backup.js <blob> <text that must appear> <text that must not>
const fs = require('fs');
const { entries } = require('./zip');

const [blob, must, mustNot] = process.argv.slice(2);
const outer = entries(fs.readFileSync(blob));
const names = outer.map((e) => e.name);
if (names.length !== 2 || names[0] !== 'mapping.yaml' || !/^backup-[\w.-]+\.zip$/.test(names[1])) {
  throw new Error(`unexpected outer entries: ${JSON.stringify(names)}`);
}
const inner = entries(outer[1].data);
const all = inner.map((e) => e.data.toString('utf8')).join('\n');
if (!all.includes(must)) throw new Error(`the backup does not contain "${must}"`);
if (mustNot && all.includes(mustNot)) throw new Error(`the backup contains "${mustNot}"`);
console.log(`backup OK: ${inner.map((e) => e.name).join(', ')}`);
