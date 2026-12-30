// Hooks that wait (TASKS B89): 150 requests at once whose hooks ask a slow service, or sleep, on a server with 2 CPUs. All of
// them must wait at the same time, and other requests must be answered meanwhile. .NET's own thread pool has as many threads
// as CPUs and adds more slowly: such hooks stopped the whole server (on Linux and macOS; on Windows the program uses the
// system's pool). The service answers only when every hook has asked it, so nothing here depends on how fast a computer is,
// but for the limit that says "stopped". Runs on SmrutiBase alone.
// Usage: node tests/probe/waiting-hooks-probe.mjs
import { createServer } from 'node:http';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const hooks = 150, limit = 20_000, dir = mkdtempSync(join(tmpdir(), 'waiting-hooks-'));
writeFileSync(join(dir, 'main.pb.js'), String.raw`
routerAdd("GET", "/ask/{port}", (e) => e.json(200, $http.send({ url: "http://127.0.0.1:" + e.request.pathValue("port"), timeout: 100 }).json))
routerAdd("GET", "/inside/{port}", (e) => { let x; $app.runInTransaction((tx) => { x = tx.countRecords("users") }); return e.json(200, $http.send({ url: "http://127.0.0.1:" + e.request.pathValue("port"), timeout: 100 }).json) })
routerAdd("GET", "/quick", (e) => e.string(200, "ok"))
`);
let failed = 0;
const check = (name, ok, detail = '') => { if (!ok) failed++; console.log(`${ok ? 'ok   ' : 'FAIL '}${name}${ok ? '' : `: ${detail}`}`); };
const waiting = [], service = createServer((req, res) => { waiting.push(res); arrived?.(); });
let arrived;
await new Promise((r) => service.listen(0, '127.0.0.1', r));
const srv = await startServer('sb', { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'], env: { DOTNET_PROCESSOR_COUNT: '2' } });
/** True when the work ends in time. */
const inTime = (work) => { let timer; return Promise.race([work.then(() => true), new Promise((r) => { timer = setTimeout(() => r(false), limit); })]).finally(() => clearTimeout(timer)); };
try {
  for (const [route, what] of [['ask', 'hooks that ask a slow service'], ['inside', 'hooks that do so after a transaction']]) {
    waiting.length = 0;
    const answers = Array.from({ length: hooks }, () => fetch(`${srv.url}/${route}/${service.address().port}`).then(async (r) => `${r.status} ${await r.text()}`).catch((e) => `no answer: ${e.cause?.code ?? e.name}`));
    const all = new Promise((r) => { arrived = () => { if (waiting.length === hooks) r(); }; });
    const quick = (async () => { for (let i = 0; i < 20; i++) for (const path of ['/quick', '/api/health']) await fetch(srv.url + path); })().catch(() => new Promise(() => {})); // no answer: not in time
    check(`${what}: all ${hooks} wait at the same time`, await inTime(all), `only ${waiting.length} after ${limit / 1000} s`);
    check(`${what}: other requests are answered meanwhile`, await inTime(quick), `not in ${limit / 1000} s`);
    const release = setInterval(() => { for (const res of waiting.splice(0)) res.end('{"a":1}'); }, 20); // also those that come later, when a check failed
    const got = await Promise.all(answers); clearInterval(release);
    check(`${what}: each gets its answer`, got.every((x) => x === '200 {"a":1}'), got.find((x) => x !== '200 {"a":1}'));
  }
} finally { await srv.stop(); service.closeAllConnections(); service.close(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
console.log(failed ? `FAILED: ${failed}` : 'All held.');
process.exitCode = failed ? 1 : 0;
