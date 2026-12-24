// How deep a JavaScript hook can recurse, on PocketBase (goja) and SmrutiBase (QuickJS-ng), in a route handler and at
// load time. Each server gets a hooks folder with one route that finds the deepest recursion that still works (it
// doubles, then bisects between the last depth that worked and the first that threw), up to 200,000 levels.
// Usage: node tests/probe/js-depth-probe.mjs [pb|sb ...] [--least=N]   (default: both; exit code 1 when SmrutiBase
// recurses fewer than N levels anywhere)
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const least = Number(process.argv.find((a) => a.startsWith('--least='))?.slice(8) ?? 0);
const kinds = process.argv.slice(2).filter((a) => ['pb', 'sb'].includes(a));
const hooks = `
function deepest() {
  const works = (n) => { function f(d) { return d === 0 ? 0 : 1 + f(d - 1) } try { return f(n) === n } catch (e) { return false } }
  let ok = 0, bad = 0
  for (let n = 64; n <= 200000; n *= 2) { if (works(n)) ok = n; else { bad = n; break } }
  if (bad === 0) return ">= " + ok
  while (bad - ok > 1) { const mid = Math.floor((ok + bad) / 2); if (works(mid)) ok = mid; else bad = mid }
  return String(ok)
}
console.log("depth at load: " + deepest())
routerAdd("GET", "/depth", (e) => {
  function deepest() {
    const works = (n) => { function f(d) { return d === 0 ? 0 : 1 + f(d - 1) } try { return f(n) === n } catch (e) { return false } }
    let ok = 0, bad = 0
    for (let n = 64; n <= 200000; n *= 2) { if (works(n)) ok = n; else { bad = n; break } }
    if (bad === 0) return ">= " + ok
    while (bad - ok > 1) { const mid = Math.floor((ok + bad) / 2); if (works(mid)) ok = mid; else bad = mid }
    return String(ok)
  }
  return e.string(200, deepest())
})
`;

for (const kind of kinds.length ? kinds : ['pb', 'sb']) {
  const dir = mkdtempSync(join(tmpdir(), `js-depth-${kind}-`));
  writeFileSync(join(dir, 'depth.pb.js'), hooks);
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    const answers = [];
    for (let i = 0; i < 3; i++) answers.push(await (await fetch(server.url + '/depth')).text());
    const load = /depth at load: (.*)/.exec(server.stdout())?.[1] ?? '?';
    console.log(`| ${kind === 'pb' ? 'PocketBase (goja)' : 'SmrutiBase (QuickJS-ng)'} | ${process.platform}-${process.arch} | ${load} | ${answers.join(', ')} |`);
    const lowest = Math.min(...[load, ...answers].map((v) => Number(v.replace('>= ', ''))));
    if (kind === 'sb' && !(lowest >= least)) { console.log(`FAIL a hook recurses ${lowest} levels, at least ${least} are expected`); process.exitCode = 1; }
  } finally {
    await server.stop();
    rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
}
