// The probe suite: runs every *-probe.mjs in this folder and gives a verdict. Most probes print one line for each case
// and are run on PocketBase and on SmrutiBase; every line must be the same, but for the known differences. The others
// check SmrutiBase alone and end with exit code 1 when something is wrong. A new probe is picked up by its name:
// nothing has to be registered.
//
//   node tests/probe/run.mjs [--only=dbx,views] [--skip=crons] [--alone=no|only] [--shard=1/3] [--jobs=6] [--list] [--accept] [--out=<folder>]
//        [--patience=4]   that many times the usual limit, for a busy machine
//
// tools/steady.mjs runs it many times on few CPUs, to find what depends on chance.
//
// --alone=only runs just the probes that measure time or memory (nothing else should run then), --alone=no the others.
//
// The known differences are exact lines, in known/<name>.txt ("- " what PocketBase prints, "+ " what SmrutiBase prints;
// known/<name>.<windows|linux|macos>.txt where one system has its own), and expected.mjs says why. So a known
// difference that changes fails as a new one does, and one that is gone has to be taken out. --accept writes those files
// from this run: read their diff before you keep it, and write the reason in expected.mjs.
// Both outputs of each probe are kept in artifacts/probes/. SMRUTIBASE_EXE and POCKETBASE_EXE pick other builds.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, readFileSync, readdirSync, rmSync, writeFileSync } from 'node:fs';
import { availableParallelism } from 'node:os';
import { join } from 'node:path';
import { root } from '../lib/servers.mjs';
import { expected } from './expected.mjs';

const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const list = (v) => v?.split(',').map((s) => s.trim().replace(/-probe(\.mjs)?$/, ''));
const dir = join(root, 'tests', 'probe'), known = join(dir, 'known'), out = arg('out') ?? join(root, 'artifacts', 'probes');
const accept = process.argv.includes('--accept');
const os = { win32: 'windows', darwin: 'macos', linux: 'linux' }[process.platform];

const all = readdirSync(dir).filter((f) => f.endsWith('-probe.mjs')).map((f) => f.slice(0, -'-probe.mjs'.length)).sort();
const only = list(arg('only')), skip = new Set(list(arg('skip')) ?? []);
for (const name of [...(only ?? []), ...skip, ...Object.keys(expected)])
  if (!all.includes(name)) throw new Error(`there is no probe "${name}" in tests/probe`);

const probes = all.filter((n) => (!only || only.includes(n)) && !skip.has(n))
  .map((name) => ({ name, seconds: 10, ...expected[name] }))
  .filter((p) => !p.os || p.os.includes(os))
  .filter((p) => arg('alone') === undefined || (arg('alone') === 'only') === !!p.alone);

// The longest first, so none is left running alone at the end; a shard takes every n-th of them.
probes.sort((a, b) => b.seconds - a.seconds || (a.name < b.name ? -1 : 1));
const [shard, shards] = (arg('shard') ?? '1/1').split('/').map(Number);
const mine = probes.filter((_, i) => i % shards === shard - 1);
if (process.argv.includes('--list')) {
  for (const p of mine) console.log(`${p.name}: ${p.check ? 'checks SmrutiBase' : 'compared'}${p.why ? `, known differences: ${p.why.join('; ')}` : ''}`);
  process.exit(0);
}
mkdirSync(out, { recursive: true });

const running = new Set();
// A stopped probe can't stop its servers any more: they go with it.
function stop(p) {
  if (process.platform === 'win32') spawnSync('taskkill', ['/pid', String(p.pid), '/t', '/f'], { stdio: 'ignore' });
  else try { process.kill(-p.pid, 'SIGKILL'); } catch { /* it has just ended */ }
}
function run(probe, kind) {
  return new Promise((done) => {
    let text = '', err = '';
    const args = probe.check && probe.args ? probe.args : [kind, ...(probe.args ?? [])];
    const p = spawn(process.execPath, [join(dir, probe.name + '-probe.mjs'), ...args], { cwd: root, stdio: ['ignore', 'pipe', 'pipe'], detached: process.platform !== 'win32' });
    running.add(p);
    const limit = (probe.limit ?? 180) * 1000 * Number(arg('patience') ?? 1);
    const timer = setTimeout(() => { err += `\nstopped after ${limit / 1000} s`; stop(p); }, limit);
    p.stdout.setEncoding('utf8').on('data', (d) => (text += d));
    p.stderr.setEncoding('utf8').on('data', (d) => (err += d));
    p.on('error', (e) => (err += e.message));
    p.on('close', (code) => {
      clearTimeout(timer);
      running.delete(p);
      writeFileSync(join(out, `${probe.name}.${kind}.txt`), text + (err ? '\n--- stderr\n' + err : ''));
      done({ code, text, err });
    });
  });
}
process.on('exit', () => { for (const p of running) stop(p); });
for (const signal of ['SIGINT', 'SIGTERM']) process.on(signal, () => process.exit(130));

const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).sort(([a], [b]) => (a < b ? -1 : 1)).map(([k, x]) => [k, sorted(x)])) : v;
// The JSON objects and arrays in a line, with their keys sorted: PocketBase writes a Go map's keys in random order.
function sortKeys(line) {
  let from = 0, result = '';
  for (let i = 0; i < line.length; i++) {
    if (line[i] !== '{' && line[i] !== '[') continue;
    let depth = 0, text = false, end = -1;
    for (let j = i; j < line.length; j++) {
      const c = line[j];
      if (text) { if (c === '\\') j++; else if (c === '"') text = false; continue; }
      if (c === '"') text = true;
      else if (c === '{' || c === '[') depth++;
      else if ((c === '}' || c === ']') && --depth === 0) { end = j; break; }
    }
    if (end < 0) break;
    try {
      result += line.slice(from, i) + JSON.stringify(sorted(JSON.parse(line.slice(i, end + 1))));
      from = end + 1;
      i = end;
    } catch { /* not JSON: look inside it */ }
  }
  return result + line.slice(from);
}

// Go's json v2 says "cannot" or "unable to" in its errors, one of them for as long as a process runs.
const always = [[/unable to (?=(un)?marshal)/g, 'cannot ']];

function lines(probe, text) {
  return text.replace(/\r/g, '').trimEnd().split('\n').filter((l) => !probe.ignore?.some((re) => re.test(l))).map((l) => {
    for (const [re, to] of [...always, ...(probe.mask ?? [])]) l = l.replace(re, to);
    return probe.anyOrder?.some((re) => re.test(l)) ? sortKeys(l) : l;
  });
}

// The lines only one side has: the common start and end are cut off, the rest is a longest common subsequence.
function diff(a, b) {
  let start = 0, end = 0;
  while (start < a.length && start < b.length && a[start] === b[start]) start++;
  while (end < a.length - start && end < b.length - start && a[a.length - 1 - end] === b[b.length - 1 - end]) end++;
  a = a.slice(start, a.length - end);
  b = b.slice(start, b.length - end);
  if (a.length * b.length > 25_000_000) return { pb: a, sb: b };
  const w = b.length + 1, len = new Uint32Array((a.length + 1) * w);
  for (let i = a.length - 1; i >= 0; i--)
    for (let j = b.length - 1; j >= 0; j--)
      len[i * w + j] = a[i] === b[j] ? len[(i + 1) * w + j + 1] + 1 : Math.max(len[(i + 1) * w + j], len[i * w + j + 1]);
  const pb = [], sb = [];
  let i = 0, j = 0;
  while (i < a.length || j < b.length) {
    if (i < a.length && j < b.length && a[i] === b[j]) { i++; j++; }
    else if (j >= b.length || (i < a.length && len[(i + 1) * w + j] >= len[i * w + j + 1])) pb.push(a[i++]);
    else sb.push(b[j++]);
  }
  return { pb, sb };
}

// A pair of differing lines, cut to the part around their first difference.
function show(pb, sb) {
  const from = Math.max(0, [...(pb ?? '')].findIndex((c, i) => c !== sb?.[i]) - 80);
  const cut = (l) => (l === undefined ? '(no such line)' : (from > 0 ? l.slice(0, 60) + ' ... ' : '') + l.slice(from, from + 300));
  return `     PocketBase: ${cut(pb)}\n     SmrutiBase: ${cut(sb)}`;
}

// The lines of `have` that aren't in `want`, each counted as often as it is there.
function without(have, want) {
  const left = [...want];
  return have.filter((l) => { const at = left.indexOf(l); if (at >= 0) left.splice(at, 1); return at < 0; });
}

// PocketBase writes a Go map's keys in random order, so a line may differ in the order of its keys alone. A few such lines
// in one run are PocketBase's; more of them mean that SmrutiBase's own order changed.
const MAX_REORDERED = 3;
function takeReordered(left) {
  const sorted = queues(left.sb, sortKeys), taken = new Set();
  left.pb = left.pb.filter((l) => { const at = sorted.get(sortKeys(l))?.shift(); if (at !== undefined) taken.add(at); return at === undefined; });
  left.sb = left.sb.filter((_, i) => !taken.has(i));
  return taken.size;
}

// Where each key of a list is, in order: a broken build differs in thousands of lines, too many to search the list for each.
function queues(list, keyOf) {
  const found = new Map();
  list.forEach((l, i) => { const key = keyOf(l); if (found.has(key)) found.get(key).push(i); else found.set(key, [i]); });
  return found;
}

function compare(probe, pbText, sbText) {
  const problems = [];
  let a = lines(probe, pbText), b = lines(probe, sbText);
  const count = a.length, floor = probe.lines ?? 1;
  if (count < floor) problems.push(`PocketBase's output has ${count} lines, at least ${floor} are expected: the probe stopped early, or cases are gone`);
  // a case that names something PocketBase doesn't have fails in the same way on both servers and compares nothing
  const unknown = a.filter((l) => /ReferenceError: [\w$]+ is not defined/.test(l));
  if (unknown.length) problems.push(`${unknown.length} cases use a name that PocketBase doesn't know, so they compare nothing\n     ${unknown.slice(0, 3).map((l) => l.slice(0, 200)).join('\n     ')}`);
  // what PocketBase answers at random can't be compared: SmrutiBase's own line is checked against the known one
  const random = (l) => probe.random?.some((re) => re.test(l)) ?? false;
  const own = b.filter(random);
  a = a.filter((l) => !random(l));
  b = b.filter((l) => !random(l));
  const left = diff(a, b), files = [join(known, `${probe.name}.${os}.txt`), join(known, `${probe.name}.txt`)];
  const reordered = takeReordered(left);
  if (reordered > MAX_REORDERED) problems.push(`${reordered} lines have their JSON keys in another order`);
  left.sb.push(...own);
  const file = files.find((f) => existsSync(f));
  if (accept) {
    if (left.pb.length + left.sb.length === 0) { if (file) rmSync(file); return { problems, count, known: 0 }; }
    mkdirSync(known, { recursive: true });
    writeFileSync(file ?? files[1], [...left.pb.map((l) => '- ' + l), ...left.sb.map((l) => '+ ' + l)].join('\n') + '\n');
    if (!probe.why) problems.push(`write in expected.mjs why these ${left.pb.length + left.sb.length} lines may differ`);
    return { problems, count, known: left.sb.length };
  }
  // what --accept would write here, to be reviewed: from a system that isn't at hand, it comes with CI's artifacts
  const text = [...left.pb.map((l) => '- ' + l), ...left.sb.map((l) => '+ ' + l)].join('\n');
  const saved = file ? readFileSync(file, 'utf8').replace(/\r/g, '').trimEnd().split('\n') : [];
  const side = (mark) => saved.filter((l) => l.startsWith(mark)).map((l) => l.slice(2));
  const [pb, sb] = [side('- '), side('+ ')];
  const fresh = { pb: without(left.pb, pb), sb: without(left.sb, sb) }, gone = [...without(pb, left.pb), ...without(sb, left.sb)];
  // pair the lines by their label (the text before the first ": ")
  const label = (l) => l.split(': ')[0], ours = queues(fresh.sb, label), used = new Set();
  const pairs = fresh.pb.map((l) => { const at = ours.get(label(l))?.shift(); if (at !== undefined) used.add(at); return [l, fresh.sb[at]]; });
  const rest = fresh.sb.filter((_, i) => !used.has(i));
  // a line whose PocketBase side is as before: the known difference itself changed
  pairs.push(...rest.map((l) => [pb.find((x) => label(x) === label(l)), l]));
  if (pairs.length) problems.push(`${pairs.length} lines differ\n${pairs.slice(0, 12).map(([x, y]) => show(x, y)).join('\n')}${pairs.length > 12 ? `\n     ... and ${pairs.length - 12} more` : ''}`);
  else if (gone.length) problems.push(`${gone.length} lines of a known difference are gone: take them out of tests/probe/known/ (--accept)\n${gone.slice(0, 6).map((l) => '     ' + l.slice(0, 200)).join('\n')}`);
  if (problems.length) {
    mkdirSync(join(out, 'known'), { recursive: true });
    writeFileSync(join(out, 'known', `${probe.name}.${os}.txt`), text + '\n');
  }
  if (saved.length && !probe.why) problems.push('tests/probe/known/ has differences for it, and expected.mjs has no reason ("why")');
  return { problems, count, known: sb.length };
}

let compared = 0, knownCount = 0;
// The checks that failed, each with the indented lines below it, which say why.
function failures(text) {
  let on = false;
  return text.split('\n').filter((l) => (on = /FAIL|lost/.test(l) || (on && /^\s+\S/.test(l)))).map((l) => l.slice(0, 1000));
}

const failed = [];
async function one(probe) {
  const t = performance.now(), problems = [];
  let note = '';
  const kinds = probe.check ? ['sb'] : ['pb', 'sb'];
  const results = await Promise.all(kinds.map((k) => run(probe, k)));
  results.forEach((r, i) => {
    if (r.code !== 0) problems.push(`the probe failed on ${kinds[i] === 'pb' ? 'PocketBase' : 'SmrutiBase'} (exit code ${r.code})\n${(failures(r.text).slice(0, 20).join('\n') + '\n' + r.err.trim().split('\n').slice(0, 12).join('\n')).trim().replace(/^/gm, '     ')}`);
  });
  if (!problems.length && probe.check) {
    const floor = probe.lines ?? 1, got = lines(probe, results[0].text).length;
    if (got < floor) problems.push(`${got} lines, at least ${floor} are expected: the probe stopped early, or cases are gone`);
    note = 'checks passed';
  } else if (!problems.length) {
    const r = compare(probe, results[0].text, results[1].text);
    problems.push(...r.problems);
    compared += r.count;
    knownCount += r.known;
    note = `${r.count} lines${r.known ? `, ${r.known} of them known differences` : ''}`;
  }
  const seconds = ((performance.now() - t) / 1000).toFixed(0);
  if (problems.length) {
    failed.push(probe.name);
    console.log(`FAIL ${probe.name} (${seconds} s)\n   - ${problems.join('\n   - ')}`);
  } else console.log(`ok   ${probe.name} (${seconds} s) ${note}`);
}

// Two processes for each probe. The ones that measure time or memory run alone, after the others.
const jobs = Number(arg('jobs') ?? Math.max(2, Math.min(8, Math.ceil(availableParallelism() * 0.75))));
const queue = mine.filter((p) => !p.alone);
await Promise.all(Array.from({ length: jobs }, async () => { while (queue.length) await one(queue.shift()); }));
for (const p of mine.filter((p) => p.alone)) await one(p);

console.log(failed.length
  ? `\nProbes: ${failed.length} of ${mine.length} failed: ${failed.join(', ')} (outputs in artifacts/probes/)`
  : `\nProbes: all ${mine.length} passed (${compared} lines compared with PocketBase, ${knownCount} known differences)`);
process.exit(failed.length ? 1 : 0);
