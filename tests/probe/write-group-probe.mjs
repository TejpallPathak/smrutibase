// Probe: record writes that share a transaction (TASKS C1). When creates, updates and deletes wait for the one writing
// connection, SmrutiBase runs them in one transaction, each in a savepoint. So this checks what must hold whatever the
// grouping: with 128 requests at a time, some of which must fail,
//  1. a value under a UNIQUE index is stored once, and each other request gets the 400 for it;
//  2. a refused write leaves nothing behind, and doesn't undo the ones around it;
//  3. updates of one record (count+) all count in SmrutiBase (PocketBase loses most of them: C7), and creates, updates, deletes and batches at the same time add up;
//  4. every write that was answered with a 200 is still there after the server is killed in the middle of a load.
// Prints one line per check; each must say "ok". It runs against both servers.
//
//   node tests/probe/write-group-probe.mjs [pb|sb]
import { spawn } from 'node:child_process';
import { cpSync, mkdtempSync, rmSync } from 'node:fs';
import { Agent, request } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { exePath, freePort, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'sb';
const agent = new Agent({ keepAlive: true, maxSockets: 128 }); // Windows refuses a connection while 200 others wait to be accepted
const sender = (base, token) => {
  const url = new URL(base);
  return (method, path, body) => new Promise((done) => {
    const data = body === undefined ? undefined : JSON.stringify(body);
    const req = request({ host: url.hostname, port: url.port, method, path, agent, headers: { authorization: token, ...(data ? { 'content-type': 'application/json', 'content-length': Buffer.byteLength(data) } : {}) } }, (res) => {
      let text = '';
      res.on('data', (d) => (text += d)).on('end', () => { let json; try { json = JSON.parse(text); } catch { json = null; } done({ status: res.statusCode, json }); }).on('error', () => done({ status: 0 }));
    });
    req.on('error', () => done({ status: 0 })).end(data);
  });
};
const check = (name, ok, detail = '') => { console.log(`${ok ? 'ok  ' : 'FAIL'} ${name}${detail ? ': ' + detail : ''}`); if (!ok) process.exitCode = 1; };
const many = (n, fn) => Promise.all(Array.from({ length: n }, (_, i) => fn(i)));

let server = await startServer(kind);
let killedDir;
try {
  const su = new PocketBase(server.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  await su.settings.update({ batch: { enabled: true, maxRequests: 10, timeout: 10 } });
  await su.collections.create({ name: 'parents', type: 'base', fields: [{ name: 'n', type: 'number' }] });
  const parents = (await su.collections.getOne('parents')).id;
  await su.collections.create({ name: 'items', type: 'base', indexes: ['CREATE UNIQUE INDEX idx_items_code ON items (code)'],
    fields: [{ name: 'code', type: 'text' }, { name: 'count', type: 'number' }, { name: 'parent', type: 'relation', collectionId: parents, maxSelect: 1 }] });
  const send = sender(server.url, su.authStore.token);
  const total = async (filter) => (await send('GET', `/api/collections/items/records?perPage=1&fields=id&filter=${encodeURIComponent(filter)}`)).json.totalItems;
  const items = '/api/collections/items/records';

  // 1 and 2: every code is sent 4 times, every 7th request is invalid in another way
  const sent = await many(2000, async (i) => ({ i, ...(await send('POST', items, i % 7 === 3 ? { code: `x${i}`, parent: 'missingparent00' } : { code: `c${i % 500}` })) }));
  const good = sent.filter((r) => r.status === 200), unique = sent.filter((r) => r.json?.data?.code?.code === 'validation_not_unique'), relation = sent.filter((r) => r.json?.data?.parent);
  check('each code is stored once', good.length === 500 && (await total('code ~ "c%"')) === 500, `${good.length} answered 200, ${await total('code ~ "c%"')} stored`);
  check('every other request got its own error', good.length + unique.length + relation.length === 2000 && relation.length === sent.filter((r) => r.i % 7 === 3).length, `${unique.length} not unique, ${relation.length} with a missing parent`);
  check('a refused write leaves nothing', (await total('code ~ "x%"')) === 0);
  const stored = new Map((await su.collection('items').getFullList()).map((r) => [r.id, r.code]));
  check('each answer is the record that was stored', good.every((r) => stored.get(r.json.id) === r.json.code));

  // 3: one record's counter, then everything at once
  const one = good[0].json.id;
  const added = await many(600, () => send('PATCH', `${items}/${one}`, { 'count+': 1 }));
  const count = (await send('GET', `${items}/${one}`)).json.count, answered = added.filter((r) => r.status === 200).length;
  if (kind === 'pb') console.log(`PocketBase counted ${count} of ${answered} "count+" updates at the same time (each reads the record first)`);
  else check('600 "count+" updates at the same time all count', count === 600 && answered === 600, `${count} of ${answered}`);
  const victims = good.slice(1, 201).map((r) => r.json.id);
  const mixed = await many(1000, (i) => i % 5 === 0 ? send('DELETE', `${items}/${victims[i / 5]}`)
    : i % 5 === 1 ? send('PATCH', `${items}/${good[201 + (i % 200)].json.id}`, { count: i })
    : i % 5 === 2 ? send('POST', '/api/batch', { requests: [{ method: 'POST', url: items, body: { code: `b${i}` } }, { method: 'POST', url: items, body: { code: i % 10 === 2 ? `b${i}` : `B${i}` } }] })
    : send('POST', items, { code: `m${i}` }));
  const of = (k, s) => mixed.filter((r, i) => i % 5 === k && r.status === s).length;
  check('deletes, updates and creates beside batches', of(0, 204) === 200 && of(1, 200) === 200 && of(3, 200) + of(4, 200) === 400 && (await total('code ~ "m%"')) === 400, `${of(0, 204)} deleted, ${of(1, 200)} updated, ${await total('code ~ "m%"')} created`);
  check('a batch is stored whole or not at all', of(2, 200) === 100 && of(2, 400) === 100 && (await total('code ~ "b%"')) === 200, `${of(2, 200)} stored, ${of(2, 400)} refused, ${await total('code ~ "b%"')} records of batches`);
  check('nothing else changed', (await total('id != ""')) === 500 - 200 + 400 + 200);

  // 4: kill the server under load, start it again on the same data
  const kept = [];
  let stop = false;
  const load = many(200, async (w) => { for (let i = 0; !stop; i++) { const r = await send('POST', items, { code: `k${w}-${i}` }); if (r.status === 200) kept.push(r.json.id); else if (r.status === 0) return; } });
  await new Promise((r) => setTimeout(r, 1500));
  server.proc.kill('SIGKILL');
  stop = true;
  await load;
  killedDir = mkdtempSync(join(tmpdir(), 'write-group-'));
  cpSync(server.dataDir, killedDir, { recursive: true });
  const port = await freePort();
  const again = spawn(exePath(kind), ['serve', `--http=127.0.0.1:${port}`, `--dir=${killedDir}`, '--dev=false', '--automigrate=false', `--hooksDir=${join(killedDir, 'h')}`, `--migrationsDir=${join(killedDir, 'm')}`], { stdio: 'ignore' });
  try {
    const base = `http://127.0.0.1:${port}`;
    for (let i = 0; i < 200; i++) { try { if ((await fetch(base + '/api/health')).ok) break; } catch { /* not yet */ } await new Promise((r) => setTimeout(r, 50)); }
    const after = new PocketBase(base);
    after.autoCancellation(false);
    await after.collection('_superusers').authWithPassword(server.email, server.password);
    const ids = new Set((await after.collection('items').getFullList({ fields: 'id', batch: 1000 })).map((r) => r.id));
    check('every answered create survives a killed server', kept.length > 100 && kept.every((id) => ids.has(id)), `${kept.length} answered, ${kept.filter((id) => !ids.has(id)).length} missing`);
  } finally {
    again.kill();
    await new Promise((r) => setTimeout(r, 300));
  }
} finally {
  agent.destroy();
  await server.stop();
  if (killedDir) for (let i = 0; i < 20; i++) { try { rmSync(killedDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await new Promise((r) => setTimeout(r, 100)); } }
}
