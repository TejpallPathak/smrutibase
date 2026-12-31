// Whole programs in a hook: records of a tree that refer to each other are made, changed and deleted, in transactions inside
// transactions, with errors that are caught or not, while hooks watch every step, change records, save others and refuse some.
// Left out: two copies of one record that are saved one after the other, where PocketBase loses the first change (D25).
// Compared: what the program saw, the order of all hooks, the answer, and everything that is stored afterwards.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { describe, sorted } from '../lib.mjs';

const points = ['Validate', 'Create', 'CreateExecute', 'AfterCreateSuccess', 'AfterCreateError', 'Update', 'UpdateExecute', 'AfterUpdateSuccess', 'AfterUpdateError', 'Delete', 'DeleteExecute', 'AfterDeleteSuccess', 'AfterDeleteError'];
const hooks = String.raw`
const NOTE = (what) => $app.store().set("said", ($app.store().get("said") || "") + what + "\n")
` + points.map((h) => `onRecord${h}((e) => {
  const say = (what) => $app.store().set("said", ($app.store().get("said") || "") + what + "\\n")
  const name = e.record.collection().name
  if (!/^(nodes|links|notes)$/.test(name)) return e.next()
  const at = "${h} " + name + " " + e.record.id + (e.app.isTransactional() ? " in" : "") + (e.record.isNew() ? " new" : "") + (e.error ? " " + e.error : "")
  say(at)
  const plan = JSON.parse($app.store().get("plan") || "{}")["${h}"]
  if (plan && name === "nodes" && !/^fuzzkept/.test(e.record.id) && ($app.store().get("deep") || 0) < 3) {
    $app.store().set("deep", ($app.store().get("deep") || 0) + 1)
    try { new Function("e", "a", "say", plan)(e, e.app, say) } finally { $app.store().set("deep", $app.store().get("deep") - 1) }
  }
  try { e.next() } catch (err) { say("${h} failed: " + err); throw err }
  say("${h} done " + e.record.id)
})`).join('\n') + String.raw`
routerAdd("POST", "/program", (e) => {
  const body = e.requestInfo().body, say = (what) => $app.store().set("said", ($app.store().get("said") || "") + what + "\n")
  if (!body.keep) $app.store().set("said", "")
  $app.store().set("deep", 0); $app.store().set("plan", toString(body.plan))
  let ended = "went through"
  try { new Function("e", "a", "say", toString(body.code))(e, e.app, say) } catch (err) { ended = "threw " + err }
  $app.store().set("plan", "{}")
  return e.json(200, { ended, said: $app.store().get("said") })
})
routerAdd("POST", "/plan", (e) => { $app.store().set("said", ""); $app.store().set("deep", 0); $app.store().set("plan", toString(e.requestInfo().body.plan)); return e.string(200, "") })
routerAdd("GET", "/files/{name}", (e) => {
  const out = {}, fs = $app.newFilesystem()
  try { for (const r of $app.findAllRecords(e.request.pathValue("name"))) out[r.id] = [r.get("files").length, fs.list(r.baseFilesPath() + "/").filter((f) => !f.key.endsWith(".attrs")).length] } finally { fs.close() }
  return e.json(200, out)
})
`;
const dir = mkdtempSync(join(tmpdir(), 'fuzz-programs-'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
export const options = { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] };
export const cleanup = () => rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });

const ids = Array.from({ length: 14 }, (_, i) => `fuzznode${String(i).padStart(7, '0')}`), links = Array.from({ length: 6 }, (_, i) => `fuzzlink${String(i).padStart(7, '0')}`), notes = Array.from({ length: 5 }, (_, i) => `fuzznote${String(i).padStart(7, '0')}`);
// what the hooks change: a record that is just being saved would lose a change in PocketBase (D25), so these are their own
const kept = Array.from({ length: 3 }, (_, i) => `fuzzkept${String(i).padStart(7, '0')}`);
export async function prepare(p, r) {
  const must = async (request) => { const x = await p.send({ as: 'su', ...request }); if (x.pb.status >= 300) throw new Error(`${describe(request)}: ${x.pb.text}`); };
  const key = { id: 'text3208210256', name: 'id', type: 'text', primaryKey: true, required: true, system: true, min: 15, max: 15, pattern: '^[a-z0-9]+$', autogeneratePattern: '[a-z0-9]{15}' };
  const plain = [{ id: 'n_name', name: 'name', type: 'text', required: true, max: 12 }, { id: 'n_n', name: 'n', type: 'number', max: 500 }, { id: 'n_code', name: 'code', type: 'text' }, { id: 'n_files', name: 'files', type: 'file', maxSelect: 3, maxSize: 100 }, { id: 'n_j', name: 'j', type: 'json' }, { id: 'n_up', name: 'up', type: 'autodate', onCreate: true, onUpdate: true }];
  const open = { type: 'base', listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await must({ method: 'POST', path: '/api/collections', body: { id: 'fuzznodes000001', name: 'nodes', ...open, fields: [...plain], indexes: ["CREATE UNIQUE INDEX idx_nodes_code ON nodes (code) WHERE code != ''"] } });
  const cascade = r.chance(0.5);
  await must({ method: 'PATCH', path: '/api/collections/nodes', body: { fields: [key, ...plain, { id: 'n_parent', name: 'parent', type: 'relation', collectionId: 'fuzznodes000001', maxSelect: 1, cascadeDelete: cascade }, { id: 'n_peers', name: 'peers', type: 'relation', collectionId: 'fuzznodes000001', maxSelect: 4, cascadeDelete: r.chance(0.3) }] } });
  await must({ method: 'POST', path: '/api/collections', body: { id: 'fuzzlinks000001', name: 'links', ...open, fields: [{ id: 'l_a', name: 'a', type: 'relation', collectionId: 'fuzznodes000001', maxSelect: 1, required: true, cascadeDelete: true }, { id: 'l_b', name: 'b', type: 'relation', collectionId: 'fuzznodes000001', maxSelect: 3, required: r.chance(0.6), cascadeDelete: false }] } });
  await must({ method: 'POST', path: '/api/collections', body: { id: 'fuzznotes000001', name: 'notes', ...open, fields: [{ id: 'o_t', name: 't', type: 'text' }, { id: 'o_node', name: 'node', type: 'relation', collectionId: 'fuzznodes000001', maxSelect: 1 }] } });
  p.fixed = new Set([...ids, ...kept, ...links, ...notes, 'fuzznodes000001', 'fuzzlinks000001', 'fuzznotes000001']);
  await fill(p, r);
}
async function fill(p, r) {
  for (const [c, all] of [['nodes', [...ids.slice(0, 9), ...kept.slice(0, 2)]], ['links', links.slice(0, 3)], ['notes', notes.slice(0, 2)]]) for (const [i, id] of all.entries()) {
    const body = c === 'nodes' ? { id, name: `n${i}`, n: i, parent: i && r.chance(0.6) ? ids[r.int(i)] : '', peers: i > 2 ? r.some(ids.slice(0, i), 2) : [] } : c === 'links' ? { id, a: r.pick(ids.slice(0, 9)), b: [r.pick(ids.slice(0, 9))] } : { id, t: 'x', node: r.pick(ids.slice(0, 9)) };
    await p.send({ method: 'POST', path: `/api/collections/${c}/records`, as: 'su', body }, { check: false });
  }
}

const J = JSON.stringify;
const setNode = (r, x) => r.pick([`${x}.set("name", ${J(r.pick(['a', 'bb', 'é', '', 'much too long a name']))})`, `${x}.set("n+", ${r.pick(['1', '5', '-3', '400'])})`, `${x}.set("n", ${r.pick(['1', '0', '900', '"7"'])})`, `${x}.set("parent", ${J(r.pick([...ids, '', 'nope']))})`, `${x}.set("peers${r.pick(['', '+', '-'])}", ${J(r.pick([r.pick(ids), r.some(ids, 3), []]))})`, `${x}.set("code", ${J(r.pick(['', 'c1', 'c2']))})`, `${x}.set("j", { a: ${r.int(5)}, b: ${x}.get("n") })`,
  `${x}.set("files+", $filesystem.fileFromBytes("${'z'.repeat(1 + r.int(5))}", "f.txt"))`, `${x}.set("files", [])`, `${x}.set("files", $filesystem.fileFromBytes("${'y'.repeat(r.pick([3, 200]))}", "g.txt"))`]);
let names = 0;
/** One statement; `a` is the app of the block that it stands in. */
function statement(r, a, depth, own = ids) {
  const v = `v${names++}`, node = () => J(r.pick(own));
  const wrap = (code) => (r.chance(0.45) ? `try { ${code} } catch (err) { say("caught " + err) }` : `{ ${code} }`);
  return r.of(
    [5, () => wrap(`const ${v} = new Record(${a}.findCollectionByNameOrId("nodes")); ${v}.set("id", ${node()}); ${v}.set("name", "${r.pick(['new', 'x', ''])}"); ${r.chance(0.6) ? setNode(r, v) + ';' : ''} ${a}.${r.pick(['save', 'save', 'saveNoValidate'])}(${v}); say(${v}.get("n") + " " + ${v}.isNew())`)],
    [6, () => wrap(`const ${v} = ${a}.findRecordById("nodes", ${node()}); ${setNode(r, v)}; ${r.chance(0.4) ? setNode(r, v) + ';' : ''} ${a}.${r.pick(['save', 'save', 'saveNoValidate'])}(${v}); say(${v}.getInt("n") + " " + ${v}.original().getInt("n"))`)],
    [3, () => wrap(`${a}.delete(${a}.findRecordById("${r.pick(['nodes', 'nodes', 'links'])}", ${r.chance(0.8) ? node() : J(r.pick(links))}))`)],
    [1.5, () => wrap(`const ${v} = new Record(${a}.findCollectionByNameOrId("links")); ${v}.set("id", ${J(r.pick(links))}); ${v}.set("a", ${node()}); ${v}.set("b", ${J(r.some(ids, 3))}); ${a}.save(${v})`)],
    [1, () => wrap(`const ${v} = new Record(${a}.findCollectionByNameOrId("notes")); ${v}.set("id", ${J(r.pick(notes))}); ${v}.set("node", ${node()}); ${a}.save(${v})`)],
    [2, () => `say(${a}.countRecords("nodes") + " " + ${a}.findRecordsByFilter("nodes", ${J(r.pick(['n > 2', "parent != ''", 'parent.n > 1', 'nodes_via_parent.n > 0', "links_via_a.b.n ?> 0"]))}, "id").map((x) => x.id + ":" + x.getInt("n")).join(","))`],
    [1, () => wrap(`${a}.db().newQuery("${r.pick(['UPDATE nodes SET n = n + 1 WHERE n < 5', "DELETE FROM notes WHERE t = 'x'", 'UPDATE nope SET a = 1', "UPDATE nodes SET code = 'c1'"])}").execute()`)],
    [1, () => `const ${v} = ${a}.txInfo(); say("tx " + !!${v}); if (${v}) ${v}.onComplete((err) => { $app.store().set("said", ($app.store().get("said") || "") + "complete ${v} " + err + "\\n") })`],
    [0.7, () => wrap(`const ${v} = ${a}.unsafeWithoutHooks(); const x = ${v}.findRecordById("nodes", ${node()}); ${setNode(r, 'x')}; ${v}.save(x)`)],
    [0.5, () => wrap(`const x = ${a}.findRecordById("nodes", ${node()}); ${a}.expandRecord(x, ["parent.peers", "links_via_a"], null); say(JSON.stringify(x.expandedOne("parent")?.id ?? null) + x.expandedAll("links_via_a").length)`)],
    [0.5, () => wrap(`const x = ${a}.findRecordById("nodes", ${node()}), y = x.${r.pick(['clone', 'fresh', 'original'])}(); ${setNode(r, 'y')}; ${a}.save(y); say(x.getInt("n") + " " + y.getInt("n") + y.isNew())`)],
    [0.3, () => wrap(`${a}.truncateCollection(${a}.findCollectionByNameOrId("${r.pick(['notes', 'links'])}"))`)],
    [depth > 2 ? 0 : 4, () => { const b = `t${names++}`; return wrap(`${a}.runInTransaction((${b}) => { ${block(r, r.chance(0.93) ? b : a === 'a' ? b : a, depth + 1)} ${r.chance(0.25) ? `throw new ${r.pick(['Error("out")', 'BadRequestError("bad", { x: 1 })', 'ApiError(418, "tea")'])};` : r.chance(0.05) ? 'return 5;' : ''} }); say("tx over")`); }],
    [0.4, () => r.pick(['throw new Error("stop")', 'return'])],
  );
}
const block = (r, a, depth) => Array.from({ length: 1 + r.int(3) }, () => statement(r, a, depth)).join('; ') + ';';
const inHook = (r, h) => r.of([2, () => `if (e.record.id === ${J(r.pick(ids))}) throw new BadRequestError("refused")`], [3, () => setNode(r, 'e.record')], [2, () => `if (e.record.getInt("n") % 2) { ${statement(r, 'a', 2, kept)} }`], [1, () => `const o = $app.findRecordsByFilter("nodes", "id = {:x}", "", 1, 0, { x: e.record.id }); say("outside " + o.length)`], [/After/.test(h) ? 2 : 0.5, () => statement(r, 'a', 2, kept)]);

const state = async (p, note) => {
  let same = true;
  for (const c of ['nodes', 'links', 'notes']) same = (await p.send({ path: `/api/collections/${c}/records?perPage=100&sort=id`, as: 'su' }, { note: `${c} after ${note}` })).same && same;
  return (await p.send({ path: '/files/nodes' }, { note: `the files after ${note}`, normal: sorted })).same && same;
};
export const share = 0.5;
export async function step(p, r) {
  const plan = {}; for (const h of r.some(points, 2)) plan[h] = inHook(r, h);
  const code = block(r, 'a', 0) + (r.chance(0.5) ? block(r, 'a', 0) : ''), note = `${code} with ${J(plan)}`;
  let same;
  if (r.chance(0.75)) same = (await p.send({ method: 'POST', path: '/program', body: { code, plan: J(plan) } }, { note, normal })).same;
  else { // the same hooks around a batch
    await p.send({ method: 'POST', path: '/plan', body: { plan: J(plan) } });
    const one = () => r.of([2, () => ({ method: 'POST', url: '/api/collections/nodes/records', body: { id: r.pick(ids), name: 'b', parent: r.pick(['', ...ids]) } })], [3, () => ({ method: 'PATCH', url: `/api/collections/nodes/records/${r.pick(ids)}`, body: r.pick([{ 'n+': 1 }, { name: '' }, { code: 'c1' }, { 'peers+': r.pick(ids) }]) })], [1, () => ({ method: 'DELETE', url: `/api/collections/nodes/records/${r.pick(ids)}` })], [1, () => ({ method: 'PUT', url: '/api/collections/nodes/records', body: { id: r.pick(ids), name: 'put' } })]);
    same = (await p.send({ method: 'POST', path: '/api/batch', as: 'su', body: { requests: Array.from({ length: 1 + r.int(4) }, one) } }, { normal })).same;
    same = (await p.send({ method: 'POST', path: '/program', body: { code: 'return', plan: '{}', keep: true } }, { note: `the hooks of a batch with ${J(plan)}`, normal })).same && same;
  }
  same = (await state(p, note)) && same;
  if (!same || r.chance(0.12)) { // both start again with the same records
    await p.send({ method: 'POST', path: '/program', body: { plan: '{}', code: '["notes", "links", "nodes"].forEach((c) => { a.db().newQuery("DELETE FROM " + c).execute() })' } }, { check: false });
    await fill(p, r);
  }
}
// The engines have their own words for their own errors, and their own places: goja adds the whole stack to an error's text.
const normal = (t) => sorted(t).replace(/TypeError: [^"\\]*/g, 'TypeError').replace(/(?:\\n\\tat (?:(?!\\n|").)*)+(?:\\n(?=\\n))?/g, '').replace(/ at (?:<input>|<eval>|[^" ]*\.js):\d+:\d+(?:\(\d+\))?/g, '');
