// Probe: collections that a script (or an agent) makes and changes quickly, with --automigrate (D34). It runs on SmrutiBase
// alone: PocketBase names a file after its second, so of two changes of one collection within a second only the first gets a
// file, and files of the same second run in the order of their names, which can be the wrong one.
//
// Many changes at once, one after the other: each has a file of its own, the numbers go up in the order of the changes, and a
// new server that runs these files has the same collections.
// Usage: node tests/probe/automigrate-fast-probe.mjs
import { mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const results = [];
const check = (name, ok, detail = '') => { results.push(ok); console.log((ok ? 'ok   ' : 'FAIL ') + name + (ok ? '' : `\n     ${JSON.stringify(detail)}`)); };
const dir = mkdtempSync(join(tmpdir(), 'sb-automigrate-')), files = () => readdirSync(dir).filter((f) => f.endsWith('.js')).sort();
const signedIn = async (srv) => { const pb = new PocketBase(srv.url); pb.autoCancellation(false); await pb.collection('_superusers').authWithPassword(srv.email, srv.password); return pb; };
const shown = async (pb) => (await pb.collections.getFullList({ sort: 'name' })).filter((c) => !c.system).map((c) => ({ ...c, created: '', updated: '' }));
let was;
const one = await startServer('sb', { extraArgs: [`--migrationsDir=${dir}`, '--automigrate=true'] });
try {
  const pb = await signedIn(one), before = files().length, text = (name) => ({ name, type: 'text' });
  // "zoo" is made first and sorts last; the others point to it
  let zoo = await pb.collections.create({ name: 'zoo', type: 'base', fields: [text('t0')] });
  const animals = [];
  for (const name of ['ape', 'bee', 'cat']) animals.push(await pb.collections.create({ name, type: 'base', fields: [{ name: 'home', type: 'relation', collectionId: zoo.id, maxSelect: 1 }] }));
  for (let i = 1; i <= 6; i++) zoo = await pb.collections.update(zoo.id, { fields: [...zoo.fields, text(`t${i}`)] });
  await pb.collections.delete(animals[0].id);
  // a file is written when its request is over, which may be a moment after the answer
  for (let i = 0; i < 400 && files().length < before + 11; i++) await new Promise((r) => setTimeout(r, 25));
  const made = files().slice(before).map((f) => /^(\d+)_(.*)\.js$/.exec(f));
  check('each of the 11 changes has its file', made.length === 11, files());
  check('in the order of the changes', made.map((m) => m[2]).join() === ['created_zoo', 'created_ape', 'created_bee', 'created_cat', ...Array(6).fill('updated_zoo'), 'deleted_ape'].join(), files());
  check('each with a number of its own', new Set(made.map((m) => m[1])).size === made.length, files());
  was = await shown(pb);
} finally { await one.stop(); }
const two = await startServer('sb', { extraArgs: [`--migrationsDir=${dir}`] });
try {
  const is = await shown(await signedIn(two));
  check('a new server that runs the files has the same collections', JSON.stringify(is) === JSON.stringify(was), { is, was });
  check('with the last change in it', is.find((c) => c.name === 'zoo')?.fields.some((f) => f.name === 't6') && !is.some((c) => c.name === 'ape'));
} finally { await two.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
console.log(results.every(Boolean) ? `automigrate-fast: all ${results.length} checks passed` : `automigrate-fast: ${results.filter((x) => !x).length} of ${results.length} FAILED`);
process.exit(results.every(Boolean) ? 0 : 1);
