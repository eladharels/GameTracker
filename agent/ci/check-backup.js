'use strict';
// CI only (.github/workflows/agent.yml): opens a stored save backup -- the agent's outer zip
// of mapping.yaml + Ludusavi's zip -- and asserts what the inner zip holds. No dependencies:
// a minimal reader of the zip central directory, stored and deflated entries only.
//   node check-backup.js <blob> <text that must appear> <text that must not>
const fs = require('fs');
const zlib = require('zlib');

function entries(buf) {
  let eocd = -1;
  for (let i = buf.length - 22; i >= Math.max(0, buf.length - 65557); i--) {
    if (buf.readUInt32LE(i) === 0x06054b50) { eocd = i; break; }
  }
  if (eocd < 0) throw new Error('not a zip');
  const count = buf.readUInt16LE(eocd + 10);
  let p = buf.readUInt32LE(eocd + 16);
  const out = [];
  for (let n = 0; n < count; n++) {
    if (buf.readUInt32LE(p) !== 0x02014b50) throw new Error('bad central directory');
    const method = buf.readUInt16LE(p + 10);
    const size = buf.readUInt32LE(p + 20);
    const nameLen = buf.readUInt16LE(p + 28);
    const extraLen = buf.readUInt16LE(p + 30);
    const commentLen = buf.readUInt16LE(p + 32);
    const local = buf.readUInt32LE(p + 42);
    const name = buf.toString('utf8', p + 46, p + 46 + nameLen);
    const dataAt = local + 30 + buf.readUInt16LE(local + 26) + buf.readUInt16LE(local + 28);
    const raw = buf.subarray(dataAt, dataAt + size);
    if (method !== 0 && method !== 8) throw new Error(`${name}: compression method ${method}`);
    out.push({ name, data: method === 0 ? raw : zlib.inflateRawSync(raw) });
    p += 46 + nameLen + extraLen + commentLen;
  }
  return out;
}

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
