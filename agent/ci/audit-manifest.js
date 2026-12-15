'use strict';
// CI only (.github/workflows/agent.yml, AG-5): REPORTS which save locations of the pinned
// Ludusavi manifest agent/manifest-rules.json drops, so a pin move shows in the log what a
// restore may no longer write to. It is run on the checksum-verified file in the pin step.
//
// It does NOT fail on what it finds. The upstream manifest legitimately holds entries such
// as C:/... and <winDir>/...; the agent drops them when it builds a restore's allow-list,
// and that is the enforcement. Moving the pin is a reviewed pull request, and this report
// is what the reviewer reads. It fails only when it cannot do its job: the manifest does not
// parse, holds no titles or no save paths, or the rules' own examples do not hold.
//
// No dependencies (it runs before npm ci): the manifest is the generator's fixed layout of
// "title:" at column 0, "  files:" at column 2 and one path key per line at column 4.
//   node audit-manifest.js <manifest.yaml> [<summary file>]
const fs = require('fs');
const path = require('path');

const [manifestPath, summaryPath] = process.argv.slice(2);
const rules = JSON.parse(fs.readFileSync(path.join(__dirname, '..', 'manifest-rules.json'), 'utf8'));
// The patterns are this repository's own committed manifest-rules.json (the file the agent
// embeds), read from a fixed path beside this script: never a value from the manifest or a request.
// nosemgrep: javascript.lang.security.audit.detect-non-literal-regexp.detect-non-literal-regexp
const compiled = [...rules.entryRules, ...rules.segmentRules].map((r) => ({ id: r.id, re: new RegExp(r.regex, 'i') }));
const dropReason = (p) => (compiled.find((r) => r.re.test(p)) || {}).id || null;

let failed = false;
const fail = (msg) => { console.log(`::error::${msg}`); failed = true; };

for (const p of rules.examples.drop) if (!dropReason(p)) fail(`manifest-rules.json: the drop example ${p} is kept`);
for (const p of rules.examples.keep) {
  const why = dropReason(p);
  if (why) fail(`manifest-rules.json: the keep example ${p} is dropped by ${why}`);
}

// A YAML mapping key on one line: "double" (JSON escapes), 'single' ('' escapes) or plain.
function key(text) {
  if (text.startsWith('"')) {
    let i = 1;
    while (i < text.length && text[i] !== '"') i += text[i] === '\\' ? 2 : 1;
    if (text[i + 1] !== ':') return null;
    return JSON.parse(text.slice(0, i + 1));
  }
  if (text.startsWith("'")) {
    let out = '';
    let i = 1;
    for (; i < text.length; i++) {
      if (text[i] === "'") {
        if (text[i + 1] === "'") { out += "'"; i++; continue; }
        break;
      }
      out += text[i];
    }
    return text[i + 1] === ':' ? out : null;
  }
  const m = /^(.*?):(?:\s|$)/.exec(text);
  return m && !/^[?&*!|>{[]/.test(text) ? m[1] : null;
}

const lines = fs.readFileSync(manifestPath, 'utf8').split(/\r?\n/);
let titles = 0;
let inFiles = false;
let unparsed = 0;
const paths = [];
for (const line of lines) {
  if (line === '---' || line === '' || line.startsWith('#')) continue;
  if (!line.startsWith(' ')) { titles++; inFiles = false; continue; }
  if (/^ {2}\S/.test(line)) { inFiles = line === '  files:'; continue; }
  if (inFiles && /^ {4}\S/.test(line)) {
    const k = key(line.slice(4));
    if (k === null) unparsed++; else paths.push(k);
  }
}
if (unparsed) fail(`${unparsed} save paths of the manifest could not be read by this audit`);
if (!titles) fail('the manifest has no titles');
if (!paths.length) fail('the manifest has no save paths');

const byRule = new Map();
for (const p of paths) {
  const why = dropReason(p);
  if (!why) continue;
  if (!byRule.has(why)) byRule.set(why, []);
  byRule.get(why).push(p);
}
const dropped = [...byRule.values()].reduce((n, l) => n + l.length, 0);
const report = [
  '### Ludusavi manifest: save locations a restore will not write to',
  '',
  `${titles} titles, ${paths.length} save paths, ${dropped} dropped by agent/manifest-rules.json (all OSes counted).`,
  '',
  '| Rule | Dropped | Examples |',
  '|---|---:|---|',
  ...[...byRule.entries()].sort((a, b) => b[1].length - a[1].length)
    .map(([id, l]) => `| ${id} | ${l.length} | ${l.slice(0, 3).map((p) => `\`${p.replace(/[|`]/g, '?')}\``).join(', ')} |`),
  '',
];
console.log(report.join('\n'));
if (summaryPath) fs.appendFileSync(summaryPath, `${report.join('\n')}\n`);
if (failed) process.exit(1);
