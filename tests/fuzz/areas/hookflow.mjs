// What hooks do to requests: values of every kind put into answers (custom data, expand, hidden fields), changed records,
// errors thrown at every point, and routes that answer with records, queries and values of their own.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { makeApp, sorted, texts } from '../lib.mjs';

const requestPoints = ['onRecordsListRequest', 'onRecordViewRequest', 'onRecordCreateRequest', 'onRecordUpdateRequest', 'onRecordDeleteRequest', 'onRecordAuthRequest', 'onRecordAuthWithPasswordRequest', 'onBatchRequest', 'onCollectionViewRequest', 'onSettingsListRequest', 'onFileDownloadRequest'];
const modelPoints = ['onRecordEnrich', 'onRecordValidate', 'onRecordCreate', 'onRecordCreateExecute', 'onRecordAfterCreateSuccess', 'onRecordAfterCreateError', 'onRecordUpdate', 'onRecordUpdateExecute', 'onRecordAfterUpdateSuccess', 'onRecordAfterUpdateError', 'onRecordDelete', 'onRecordDeleteExecute', 'onRecordAfterDeleteSuccess', 'onRecordAfterDeleteError'];
const file = [...requestPoints, ...modelPoints].map((h) => `${h}((e) => {
  const plan = JSON.parse($app.store().get("plan") || "{}"), code = plan["${h}"]
  if (!code || (e.record && e.record.collection().name !== "docs")) return e.next() // a hook that saves a tag doesn't call itself
  const say = (x) => $app.store().set("said", ($app.store().get("said") || "") + "${h}:" + x + ";")
  return new Function("e", "say", code)(e, say)
})`).join('\n') + String.raw`
routerAdd("POST", "/plan", (e) => { $app.store().set("plan", toString(e.requestInfo().body.plan)); $app.store().set("said", ""); return e.string(200, "") })
routerAdd("GET", "/said", (e) => e.string(200, $app.store().get("said") || ""))
routerAdd("POST", "/run", (e) => new Function("e", e.requestInfo().body.code)(e))
`;
const dir = mkdtempSync(join(tmpdir(), 'fuzz-hookflow-'));
writeFileSync(join(dir, 'main.pb.js'), file);
export const options = { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] };
export const cleanup = () => rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
export async function prepare(p, r) { await makeApp(p, r); }

const values = ['5', '1.5', '-0', '1e21', '"text"', '""', '"<b>&"', 'true', 'null', 'undefined', '[]', '[1, "a", null]', '{}', '{ a: { b: [1.5, null] } }', 'new Date(0)', 'new DateTime("2024-01-02 03:04:05Z")', 'new DateTime("2024-01-02 03:04:05Z").time()', 'e.record', '[e.record, e.record]', '{ rec: e.record }',
  'e.record.collection().name', 'e.record.get("j")', 'e.record.get("g")', 'e.record.get("s2")', 'e.record.get("d")', 'e.record.publicExport()', 'new Set([1])', 'new Map([["a", 1]])', 'new GeoPoint({ lon: 1, lat: 2 })', '$app.findRecordsByFilter("tags", "n > 0", "id", 2)', '$app.countRecords("tags")', '10n', 'new Error("x")'];
// a record inside itself: PocketBase's whole process ends when it writes one (SmrutiBase answers 400)
const plain = values.filter((v) => !/e\.record(?![.\w])/.test(v));
const fields = ['t', 't2', 'ed', 'n', 'i', 'b', 'em', 'u', 'd', 's1', 's2', 'r1', 'r2', 'own', 'j', 'g', 'hid', 'self', 'id', 'created', 'nope', 'expand', 'collectionName'];
const change = (r) => r.of(
  [6, () => `e.record.set(${JSON.stringify(r.pick(fields))}, ${r.pick(plain)})`], [2, () => `e.record.set(${JSON.stringify(r.pick(['custom', 'x y', 'data']))}, ${r.pick(plain)}); e.record.withCustomData(${r.pick(['true', 'true', 'false'])})`],
  [2, () => `e.record.hide(${JSON.stringify(r.pick(fields))}, ${JSON.stringify(r.pick(fields))})`], [1.5, () => `e.record.unhide(${JSON.stringify(r.pick(['hid', 'pw', 'nope']))})`], [2, () => `e.record.setExpand({ x: ${r.pick(plain)}, r1: ${r.pick(plain)} })`], [1, () => `e.record.mergeExpand({ y: ${r.pick(plain)} })`],
  [1, () => `$app.expandRecord(e.record, ["${r.pick(['r1', 'r2', 'own', 'self.r1', 'docs_via_self', 'nope'])}"], null)`], [1, () => `e.record.ignoreEmailVisibility(true)`], [1, () => `say(e.record.${r.pick(['getString', 'getInt', 'getFloat', 'getBool', 'getStringSlice', 'getDateTime', 'get', 'getRaw'])}("${r.pick(fields)}"))`],
  [0.5, () => `say(JSON.stringify(e.record.original().get("t")) + e.record.isNew())`], [0.5, () => `const o = $app.findRecordById("tags", "fuzztag00000001"); o.set("n+", 1); $app.save(o)`], [0.5, () => `say(Object.keys(e).filter((k) => typeof e[k] !== "function").sort().join(","))`]);
const errors = ['throw new BadRequestError("no", { t: new ValidationError("c", "m") })', 'throw new ForbiddenError()', 'throw new Error("plain")', 'throw new ApiError(418, "tea", { a: 5 })', 'throw "text"', 'throw null', 'throw new ValidationError("code", "message")', 'throw { a: 1 }', 'return "x"', 'return 5', 'nope()', 'throw new NotFoundError("gone", { x: "y" })'];
const plan = (r) => {
  const out = {};
  for (const h of r.some(modelPoints, 2).concat(r.chance(0.5) ? r.some(requestPoints.slice(0, 5), 1) : [])) {
    const c = [];
    const list = h === 'onRecordsListRequest';
    if (list) c.push(r.pick(['e.records = e.records.slice(0, 2)', 'e.records.forEach((x) => { x.set("t", "z") })', 'e.result.totalItems = 5', 'say(e.records.length)', 'e.result.page = 9']));
    else for (let i = r.int(3); i >= 0; i--) c.push(r.chance(0.12) ? r.pick(errors) : change(r));
    const next = r.of([6, 'return e.next()'], [1, 'try { e.next() } catch (err) { say(err); throw err }'], [1, 'try { e.next() } catch (err) { say(err) }'], [0.6, ''], [0.6, () => r.pick(errors)], [1, () => `e.next(); ${list ? 'return null' : change(r)}`]);
    out[h] = `${c.join('; ')}; ${next}`;
  }
  return out;
};
const answer = (r) => r.of([4, () => `return e.json(200, ${r.pick(values.filter((v) => !v.includes('e.record') && !/=>|NaN/.test(v)))})`], [4, () => `e.record = $app.findRecordById("docs", "fuzzdoc0000000${r.int(9)}"); ${change(r)}; return e.json(200, ${r.pick(['e.record', '[e.record]', '{ a: e.record }', 'e.record.publicExport()', 'e.record.fieldsData()', 'e.record.get("expand")', '{ ...e.record.publicExport(), more: 1 }'])})`],
  [2, () => `const all = $app.findRecordsByFilter("docs", "n > 0", "${r.pick(['@rowid', '-n,@rowid', 't,@rowid'])}", ${r.int(5)}, ${r.int(3)}); $apis.enrichRecords(e, all, "${r.pick(['r1', 'r2', 'own'])}"); return e.json(200, all)`],
  [1, () => `const x = arrayOf(new DynamicModel({ id: "", n: 0, b: false, j: nullObject(), t: "" })); $app.db().select("id", "n", "b", "j", "t").from("docs").orderBy("rowid").limit(3).all(x); x.forEach((y) => { y.${r.pick(['n', 't', 'b'])} = ${r.pick(['5', '"q"', 'true', 'null'])} }); return e.json(200, x)`], [2, () => r.pick(errors)], [0.5, () => `return e.string(${r.pick([200, 404, 999, 418])}, "${r.pick(texts.filter((t) => /^[\w ]*$/.test(t)))}")`]);

export async function step(p, r) {
  if (r.chance(0.35)) { const code = answer(r); await p.send({ method: 'POST', path: `/run${r.pick(['', '', '?expand=r1,own', '?fields=id,t,expand.r1.name'])}`, as: r.pick(['su', 'ann', undefined]), body: { code } }, { normal: sorted, note: code, group: undefined }); return; }
  const code = plan(r), id = r.id(), known = r.pick(p.docs);
  await p.send({ method: 'POST', path: '/plan', body: { plan: JSON.stringify(code) } });
  const body = { t: r.pick(texts), n: r.pick([1, 5]), r1: r.pick([...p.tags, '', 'nope']), i: r.pick([1, 1.5]), s1: r.pick(['a', 'x', '']) };
  const [method, path, sent] = r.of([3, ['POST', '/api/collections/docs/records', { id, ...body }]], [3, ['PATCH', `/api/collections/docs/records/${known}`, body]], [3, ['GET', `/api/collections/docs/records/${known}`]], [2, ['GET', '/api/collections/docs/records?perPage=3&sort=@rowid']], [1, ['DELETE', `/api/collections/docs/records/${r.pick([id, known])}`]],
    [0.7, ['POST', '/api/batch', { requests: [{ method: 'POST', url: '/api/collections/docs/records', body: { id, ...body } }, { method: 'PATCH', url: `/api/collections/docs/records/${known}`, body }] }]]);
  const q = r.pick(['', '', 'expand=r1,own', 'fields=id,t,custom,expand']), as = r.pick(['su', 'ann', undefined]);
  await p.send({ method, path: q ? path + (path.includes('?') ? '&' : '?') + q : path, body: sent, as }, { normal: sorted, note: `${method} ${path}?${q} ${JSON.stringify(sent)} as ${as} with ${JSON.stringify(code)}` });
  await p.send({ path: '/said' }, { note: `what the hooks said: ${method} ${path} with ${JSON.stringify(code)}` });
  await p.send({ method: 'POST', path: '/plan', body: { plan: '{}' } });
  // a record that only one server has now would show in every later step
  if (method !== 'GET') { const x = await p.send({ path: `/api/collections/docs/records/${sent?.id ?? known}`, as: 'su' }, { note: `the record after: ${method} ${path} ${JSON.stringify(sent)} with ${JSON.stringify(code)}` }); if (!x.same) for (const i of [sent?.id ?? known]) await p.send({ method: 'DELETE', path: `/api/collections/docs/records/${i}`, as: 'su' }, { check: false }); }
}
