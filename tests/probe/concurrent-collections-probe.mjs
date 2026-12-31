// Collections that several requests change at the same time (TASKS B92). The server keeps them in memory and reads them
// again after each change. What one request read must never replace what a later one read, which would then be missing until
// the next change. PocketBase has this mistake, so this runs on SmrutiBase alone.
//  1. Inside a transaction, another request that fails makes the server read the collections again, in their old state.
//  2. Many clients create, use and delete collections at once.
// Usage: node tests/probe/concurrent-collections-probe.mjs
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const dir = mkdtempSync(join(tmpdir(), 'concurrent-collections-'));
writeFileSync(join(dir, 'main.pb.js'), String.raw`
routerAdd("POST", "/in-a-transaction", (e) => {
  const { url, code, fail } = e.requestInfo().body, other = () => $http.send({ url: url + "/api/collections", method: "POST", headers: { authorization: e.request.header.get("authorization"), "content-type": "application/json" }, body: '{"name":"not a name"}' }).statusCode
  let status
  try { $app.runInTransaction((tx) => { new Function("tx", code)(tx); status = other(); if (fail) throw new Error("no") }) } catch (err) { if (!fail) throw err }
  return e.json(200, status)
})
`);
let failed = 0;
const check = (name, ok, detail = '') => { if (!ok) failed++; console.log(`${ok ? 'ok   ' : 'FAIL '}${name}${ok ? '' : `: ${detail}`}`); };
const srv = await startServer('sb', { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
try {
  let su = '';
  const call = async (method, path, body, token = su) => { const r = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: body && JSON.stringify(body) }), text = await r.text(); return { status: r.status, text, data: text.startsWith('{') ? JSON.parse(text) : text }; };
  su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password }, '')).data.token;
  await call('POST', '/api/collections', { name: 'open', type: 'base', listRule: '', fields: [{ name: 't', type: 'text' }] });

  const inside = async (code, fail = false) => { const r = await call('POST', '/in-a-transaction', { url: srv.url, code, fail }); if (r.status !== 200 || r.text.trim() !== '400') throw new Error(`the test itself: ${r.status} ${r.text}`); };
  const guest = async (name) => (await call('GET', `/api/collections/${name}/records`, undefined, '')).status;
  await inside('tx.save(new Collection({ name: "made", type: "base", listRule: "", fields: [{ name: "t", type: "text" }] })); tx.save(new Collection({ name: "made2", type: "base", listRule: "" }))');
  check('a collection made in a transaction is there after it', (await guest('made')) === 200 && (await guest('made2')) === 200, `${await guest('made')} ${await guest('made2')}`);
  await inside('const c = tx.findCollectionByNameOrId("open"); c.listRule = null; tx.save(c)');
  check('a rule that was locked in a transaction holds after it', (await guest('open')) === 403, await guest('open'));
  await inside('const c = tx.findCollectionByNameOrId("made2"); tx.delete(c)');
  check('a collection deleted in a transaction is gone after it', (await guest('made2')) === 404, await guest('made2'));
  await inside('tx.save(new Collection({ name: "never", type: "base", listRule: "" }))', true);
  check('one of a transaction that failed never comes', (await guest('never')) === 404, await guest('never'));

  const clients = 16, rounds = 20, wrong = new Map(), note = (what, r) => { const k = `${what}: ${r.status} ${r.text.slice(0, 160)}`; wrong.set(k, (wrong.get(k) ?? 0) + 1); };
  await Promise.all(Array.from({ length: clients }, async (_, i) => {
    const name = `client${i}`;
    for (let k = 0; k < rounds; k++) {
      const made = await call('POST', '/api/collections', { name, type: 'base', listRule: '', fields: [{ name: 't', type: 'text' }] }); if (made.status !== 200) { note('create', made); continue; }
      const list = await call('GET', `/api/collections/${name}/records`, undefined, ''); if (list.status !== 200) note('list', list);
      const locked = await call('PATCH', `/api/collections/${name}`, { listRule: null }); if (locked.status !== 200) note('update', locked);
      const refused = await call('GET', `/api/collections/${name}/records`, undefined, ''); if (refused.status !== 403) note('list with a locked rule', refused);
      const gone = await call('DELETE', `/api/collections/${name}`); if (gone.status !== 204) note('delete', gone);
    }
  }));
  check(`${clients} clients, ${clients * rounds} collections: every request sees its own change`, !wrong.size, [...wrong].map(([k, n]) => `${n}x ${k}`).join('; '));
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
console.log(failed ? `FAILED: ${failed}` : 'All held.');
process.exitCode = failed ? 1 : 0;
