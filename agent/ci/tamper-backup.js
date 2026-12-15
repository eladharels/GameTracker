'use strict';
// CI only (.github/workflows/agent.yml, AG-5): makes a TAMPERED copy of a stored save backup
// whose files point somewhere else, as a hostile server or a swapped blob would. Every path
// under <from> becomes the same path under <to>, in Ludusavi's mapping.yaml and in its zip's
// entry names, so Ludusavi's own restore --preview reports the new targets and the agent
// must refuse them. Fails if <from> appears in neither: a format change must not turn this
// into a test of nothing.
//   node tamper-backup.js <blob> <from folder> <to folder> <out>  -> prints "<sha256> <size>"
const fs = require('fs');
const crypto = require('crypto');
const { entries, build } = require('./zip');

const [blob, fromDir, toDir, out] = process.argv.slice(2);
// Ludusavi writes C:/x/y in mapping.yaml and drive-C/x/y in the zip: compare without the drive.
const tail = (p) => p.replace(/\\/g, '/').replace(/^[A-Za-z]:\//, '').replace(/\/+$/, '');
const from = tail(fromDir);
const to = tail(toDir);

const outer = entries(fs.readFileSync(blob));
if (outer.length !== 2 || outer[0].name !== 'mapping.yaml') throw new Error('unexpected outer entries');
const mapping = outer[0].data.toString('utf8');
if (!mapping.includes(from)) throw new Error(`mapping.yaml does not mention ${from}`);
const inner = entries(outer[1].data);
if (!inner.some((e) => e.name.includes(from))) throw new Error(`no zip entry under ${from}`);

const tampered = build([
  { name: 'mapping.yaml', data: Buffer.from(mapping.split(from).join(to), 'utf8') },
  { name: outer[1].name, data: build(inner.map((e) => ({ name: e.name.split(from).join(to), data: e.data }))) },
]);
fs.writeFileSync(out, tampered);
console.log(`${crypto.createHash('sha256').update(tampered).digest('hex')} ${tampered.length}`);
