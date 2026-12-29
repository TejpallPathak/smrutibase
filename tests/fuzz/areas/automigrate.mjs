// The migration files that --automigrate writes: for random changes to collections both servers write the same files, byte
// for byte. At the end each server builds a new database from the other one's files, and has the same collections.
import { copyFileSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../../lib/servers.mjs';
import * as collections from './collections.mjs';

const dirs = { pb: mkdtempSync(join(tmpdir(), 'fuzz-migrations-pb-')), sb: mkdtempSync(join(tmpdir(), 'fuzz-migrations-sb-')) };
export const options = (kind) => ({ extraArgs: [`--migrationsDir=${dirs[kind]}`, '--automigrate=true'] });
export const cleanup = () => { for (const d of Object.values(dirs)) rmSync(d, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); };
export const share = 0.2;
export async function prepare(p, r) { await collections.prepare(p, r); p.read = { pb: new Set(), sb: new Set() }; await compare(p, 'the first collections'); }

const files = (p, kind) => readdirSync(dirs[kind]).filter((f) => !p.read[kind].has(f)).sort().map((f) => { p.read[kind].add(f); return [f.replace(/^\d+_/, '').replace(/^collections_snapshot.*/, 'snapshot'), readFileSync(join(dirs[kind], f), 'utf8').replace('../pb_data/types', '../sb_data/types')]; }).sort(([a, x], [b, y]) => (a < b ? -1 : a > b ? 1 : x < y ? -1 : 1));
async function compare(p, what) {
  // each writes the file when the request is over, which may be a moment after its answer is here
  // (and a file is there before its text is: a complete one ends with the end of migrate())
  const fresh = (kind) => readdirSync(dirs[kind]).filter((f) => !p.read[kind].has(f)).map((f) => /\}\);?\s*$/.test(readFileSync(join(dirs[kind], f), 'utf8')));
  for (let i = 0; i < 1200; i++) { const [a, b] = [fresh('pb'), fresh('sb')]; if (a.length === b.length && [...a, ...b].every(Boolean)) break; await new Promise((next) => setTimeout(next, 25)); }
  const [a, b] = [files(p, 'pb'), files(p, 'sb')]; p.count += a.length;
  const names = (l) => l.map(([n]) => n).join(', ');
  if (names(a) !== names(b)) return p.differs(`files after ${what}`, `200 ${names(a)}`, `200 ${names(b)}`, {});
  for (const [i, [name, text]] of a.entries()) { const [x, y] = [p.mask(p.pb, text), p.mask(p.sb, b[i][1])]; if (x !== y) p.differs(`${name} after ${what}`, `200 ${x}`, `200 ${y}`, {}); }
}
// PocketBase loses the second of two changes of a collection within one second: both files have the same name
async function nextSecond() {
  const newest = Math.max(0, ...readdirSync(dirs.pb).filter((f) => f.includes('_updated_')).map((f) => Number(/^\d+/.exec(f)[0])));
  while (Date.now() < (newest + 1) * 1000) await new Promise((next) => setTimeout(next, 20));
}
export async function step(p, r, i) {
  const send = p.send.bind(p); let last = '';
  p.send = async (request, more) => { if (request.method === 'PATCH') await nextSecond(); if (request.method && request.method !== 'GET') last = `${request.method} ${request.path} ${JSON.stringify(typeof request.body === 'function' ? request.body(p.pb) : request.body)}`; return send(request, more); };
  try { await collections.step(p, r, i); } finally { p.send = send; }
  await compare(p, last.slice(0, 700));
}
export async function finish(p) {
  // (a view's field ids are made up when it is saved)
  const list = async (s) => JSON.parse((await p.ask(s, { path: '/api/collections?perPage=500&sort=name', as: 'su' })).text).items.map((c) => JSON.stringify({ ...c, created: '', updated: '', ...(c.type === 'view' && { fields: c.fields.map((f) => ({ ...f, id: '' })) }), ...(c.type === 'auth' && { indexes: c.indexes.map((x) => x.replace(/_\w{10}`/, '`')) }) }));
  const refused = {};
  for (const [reader, writer] of [['sb', 'pb'], ['pb', 'sb']]) {
    // files of the same second run in the order of their names, which need not be the one they were written in
    const inOrder = mkdtempSync(join(tmpdir(), 'fuzz-migrations-')); let s;
    const order = [...p.read[writer]], tags = order.findIndex((f) => /created_tags/.test(f)); order.unshift(...order.splice(tags, 1)); // docs has a relation to tags
    order.forEach((f, i) => copyFileSync(join(dirs[writer], f), join(inOrder, f.replace(/^\d+/, String(1700000000 + i)))));
    // a view that was right with records can be wrong without any: its files are left out, on both servers the same ones
    refused[reader] = [];
    for (let tries = 0; !s && tries < 30; tries++) try { s = await startServer(reader, { extraArgs: [`--migrationsDir=${inOrder}`, '--automigrate=false'] }); } catch (e) {
      const m = /failed to apply migration (\d+_\w+?_(\S+)\.js): (.*)/.exec(String(e)); if (!m) throw e;
      refused[reader].push(`${m[1]} ${m[3]}`); for (const f of readdirSync(inOrder)) if (f >= m[1] && f.endsWith(`_${m[2]}.js`)) rmSync(join(inOrder, f));
    }
    try {
      s.tokens = {}; const x = await p.ask(s, { method: 'POST', path: '/api/collections/_superusers/auth-with-password', body: { identity: s.email, password: s.password } }); s.tokens.su = JSON.parse(x.text).token;
      const own = (l) => l.filter((c) => !JSON.parse(c).system), is = own(await list(s)), names = new Set(is.map((c) => JSON.parse(c).name)), was = own(await list(p[writer])).filter((c) => !refused[reader].length || names.has(JSON.parse(c).name));
      for (const [i, c] of was.entries()) if (c !== is[i]) p.differs(`collection made from ${writer}'s files by ${reader}`, `200 ${c}`, `200 ${is[i]}`, {});
    } finally { await s.stop(); rmSync(inOrder, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
  }
  if (refused.pb?.join('\n') !== refused.sb?.join('\n')) p.differs('the files that are refused', `200 ${refused.pb?.join('\n')}`, `200 ${refused.sb?.join('\n')}`, {});
}
