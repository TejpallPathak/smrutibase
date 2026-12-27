// The request log's queue (TASKS B29): no entry is lost, not after a burst and not after a write that failed. A hook
// takes the logs table away, so the writer's next batch fails; once the table is back, logging must go on. PocketBase
// loses the failed batch's entries too. Then a burst of requests, each with its own URL, must all be in the log.
//
//   node tests/probe/log-queue-probe.mjs sb [requests]     (default 60,000 requests, 128 at a time)
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { Agent, request } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'sb', total = Number(process.argv[3] ?? 60_000);
const hooksDir = mkdtempSync(join(tmpdir(), 'log-queue-'));
writeFileSync(join(hooksDir, 'logs.pb.js'), `
routerAdd("POST", "/table/{to}", (e) => {
  const to = e.request.pathValue("to")
  $app.auxDB().newQuery(to === "away" ? "ALTER TABLE _logs RENAME TO _logs_away" : "ALTER TABLE _logs_away RENAME TO _logs").execute()
  return e.noContent(204)
})
`);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`] });
// Windows refuses a connection while 200 others wait to be accepted, which a busy machine can reach.
const CONNECTIONS = 128;
const agent = new Agent({ keepAlive: true, maxSockets: CONNECTIONS });
try {
  const url = new URL(server.url);
  const send = (method, path, token) => new Promise((done, fail) => {
    const req = request({ host: url.hostname, port: url.port, method, path, agent, headers: token ? { authorization: token } : {} }, (res) => {
      let text = '';
      res.setEncoding('utf8').on('data', (d) => (text += d)).on('end', () => done({ status: res.statusCode, text }));
    });
    req.on('error', fail).end();
  });
  const token = (await (await fetch(server.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: server.email, password: server.password }) })).json()).token;
  const count = async (tag) => JSON.parse((await send('GET', `/api/logs?perPage=1&filter=${encodeURIComponent(`message ~ "/api/health?${tag}="`)}`, token)).text).totalItems;
  const settled = async (tag) => { let n = -1, still = 0; while (still < 5) { await new Promise((r) => setTimeout(r, 1000)); const c = await count(tag); still = c === n ? still + 1 : 0; n = c; } return n; };

  await send('GET', '/api/health?before=1');
  console.log('before:', await settled('before'), 'of 1');
  await send('POST', '/table/away');
  for (let i = 0; i < 5; i++) await send('GET', `/api/health?failed=${i}`);
  await new Promise((r) => setTimeout(r, 4500)); // the batch is written, and fails
  console.log('table back:', (await send('POST', '/table/back')).status);
  for (let i = 0; i < 5; i++) await send('GET', `/api/health?after=${i}`);
  const after = await settled('after');
  console.log('after a failed write:', after, 'of 5; the failed batch:', await count('failed'), 'of 5');
  if (after !== 5) process.exitCode = 1;
  console.log('the server said:', server.stderr().split('\n').filter((l) => /log/i.test(l)).map((l) => l.replace(/^\S+ \S+ /, '')).slice(0, 1).join('') || '(nothing)');

  let next = 0;
  const t0 = performance.now();
  await Promise.all(Array.from({ length: CONNECTIONS }, async () => { while (next < total) { const i = next++; await send('GET', `/api/health?burst=${i}`); } }));
  const seconds = (performance.now() - t0) / 1000;
  const stored = await settled('burst');
  console.log(`burst: ${total} requests in ${seconds.toFixed(1)} s, ${stored} in the log`);
  if (stored !== total) process.exitCode = 1;
} finally {
  agent.destroy();
  await server.stop();
  rmSync(hooksDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
