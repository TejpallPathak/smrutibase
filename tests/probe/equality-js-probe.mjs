// Whether two JavaScript objects for the same Go value are equal (TASKS B31): `===`, `==`, `!==`, Object.is, switch,
// Array.prototype.includes, indexOf and lastIndexOf, and Map and Set, for every value a hook can reach, for its fields and
// for the event of every hook that requests fire.
// goja makes a new object each time a Go value reaches a script and compares what they hold: two are equal when they are
// for the same pointer or for equal values of a named number or string type (`info.mode() === info.mode()`); structs
// passed by value and slices are only equal to themselves, and a map to every object for the same one. A Map finds a key by the object itself. One line per
// value; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/equality-js-probe.mjs pb|sb
//
// Comparing two objects for a Go map type with methods (http.Header, url.Values, types.JSONMap, validation.Errors) is a Go
// panic in PocketBase, which ends the request with a 500; SmrutiBase says false. Such fields are listed after "~", uncompared.
//
// "again" compares two evaluations of the expression, the names after it are fields that hold objects, read twice from one
// object ("="), "/" is a field that isn't equal to itself, and "two objects" reads it from both evaluations.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { hookNames, moreValues, ordinaryRequests, values } from '../lib/js-values.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const collectJs = String.raw`const isObject = (v) => v !== null && typeof v === "object"
const has = (v, ...names) => names.every((n) => typeof v[n] === "function")
const isNamedMap = (v) => has(v, "add", "del") || has(v, "error", "filter") || has(v, "get", "set", "scan", "value")
// every way to compare agrees with ===, or the line says which doesn't
const same = (a, b) => {
  const r = a === b, others = { "==": a == b, "!==": !(a !== b), "!=": !(a != b), is: Object.is(a, b), includes: [a].includes(b), indexOf: [0, a].indexOf(b) === 1, lastIndexOf: [a, 0].lastIndexOf(b) === 0 }
  switch (a) { case b: others.switch = true; break; default: others.switch = false }
  const off = Object.keys(others).filter((k) => others[k] !== r)
  return r + (off.length ? " but not " + off.join(" ") : "")
}
const fields = (v, w) => {
  const yes = [], no = [], across = [], maps = []
  for (const k of Array.isArray(v) ? [] : Object.keys(v).sort()) {
    let a, b
    try { a = v[k]; b = v[k] } catch (err) { continue }
    if (!isObject(a)) continue
    if (isNamedMap(a)) { maps.push(k); continue }
    const s = same(a, b);
    if (s === "true") yes.push(k); else no.push(k + (s === "false" ? "" : " (" + s + ")"))
    if (w && same(a, w[k]) === "true") across.push(k)
  }
  return (yes.length ? " =" + yes.join(" ") : "") + (no.length ? " /" + no.join(" ") : "") + (maps.length ? " ~" + maps.join(" ") : "") + (across.length ? " two objects =" + across.join(" ") : "")
}
module.exports = {
  same, fields,
  collect: (label, make) => {
    const a = make(), b = make()
    if (!isObject(a)) return label + ": " + typeof a
    return label + ": again " + same(a, b) + ", itself " + same(a, a) + fields(a, b)
  },
}
`;

// t(label, fn): one line, what fn gives or throws.
const behaviour = String.raw`
  const info = () => $os.stat(__hooks), at = () => new DateTime("2024-01-02 03:04:05Z").time(), posts = () => $app.findRecordsByFilter("posts", "1=1", "title", 10)
  t("record of an event", () => [same(e, e), same(e.app, e.app), same(e.app, $app), same(e.auth, e.auth), same(e.auth, e.requestInfo().auth), same(e.requestInfo(), e.requestInfo())])
  t("collection of a record", () => [same(rec.collection(), rec.collection()), same(rec.collection(), $app.findCollectionByNameOrId("posts")), same($app.findCachedCollectionByNameOrId("posts"), $app.findCachedCollectionByNameOrId("posts"))])
  t("two reads of a record", () => same($app.findRecordById("posts", rec.id), rec))
  t("records of a list", () => { const all = posts(), r = all[1]; return [all.length, same(all[1], r), all.indexOf(r), all.lastIndexOf(r), all.includes(r), all.includes(rec), all.findIndex((x) => x === r), all.filter((x) => x !== r).length] })
  t("iterated", () => { const all = posts(); let i = 0, n = 0; for (const r of all) if (r === all[i++]) n++; return n })
  t("a fresh record", () => [same(rec.fresh(), rec), same(rec.original(), rec.original()), same(rec.clone(), rec)])
  t("mode", () => [same(info().mode(), info().mode()), same(info().mode(), info().mode().perm()), same(info().mode().perm(), info().mode().perm()), same(info().mode().type(), info().mode().type())])
  t("mode and its number", () => { const m = info().mode().perm(), n = Number(m); return [m === n, m == n, n == m, Object.is(m, n), [n].includes(m)] })
  t("month and weekday", () => { const x = at(), first = x.month(), second = x.weekday(); return [Number(first), Number(second), same(first, x.month()), same(second, x.weekday()), same(first, second), first == 1] })
  t("one number, two types", () => { const x = new DateTime("2024-01-01 00:00:00Z").time(); return [Number(x.month()), Number(x.weekday()), same(x.month(), x.weekday())] })
  t("other months", () => same(at().month(), new DateTime("2024-02-02 03:04:05Z").time().month()))
  t("duration", () => { const d = () => at().sub(new DateTime("2024-01-01 03:04:05Z").time()); return [Number(d()), same(d(), d()), same(d(), at().sub(at())), d() == Number(d())] })
  t("time", () => [same(at(), at()), same(at().utc(), at().utc())])
  t("one time", () => { const x = at(); return [same(x, x), same(x.utc(), x), same(x.location(), x.location()), same(x.location(), at().location())] })
  t("date field", () => [same(rec.get("created"), rec.get("created")), same(rec.getDateTime("created"), rec.getDateTime("created"))])
  t("one date", () => { const d = new DateTime("2024-01-02 03:04:05Z"); return [same(d.time(), d.time()), same(d.add(0), d)] })
  t("values of fields", () => ["data", "point"].map((k) => same(rec.get(k), rec.get(k))))
  t("fields of a collection", () => { const c = rec.collection(); return [same(c.fields, c.fields), same(c.fields.getByName("title"), c.fields.getByName("title")), same(c.fields[0], c.fields[0]), c.fields.indexOf(c.fields.getByName("title")) >= 0, same(c.fields, rec.collection().fields), same(c.indexes, c.indexes)] })
  t("auth options", () => [same(users.oauth2, users.oauth2), same(users.oauth2.mappedFields, users.oauth2.mappedFields), same(users.oauth2.providers, users.oauth2.providers), same(users.authToken, users.verificationToken)])
  t("settings", () => [same($app.settings(), $app.settings()), same($app.settings().smtp, $app.settings().smtp), same($app.settings().smtp, $app.settings().s3), same($app.settings().rateLimits.rules, $app.settings().rateLimits.rules), same($app.settings().rateLimits.rules[0], $app.settings().rateLimits.rules[0])])
  t("settings kept", () => { const s = $app.settings(), smtp = s.smtp; return [same(smtp, s.smtp), same(smtp, $app.settings().smtp)] })
  t("app", () => [same($app, $app), same($app.store(), $app.store()), same($app.cron(), $app.cron()), same($app.logger(), $app.logger()), same($app.subscriptionsBroker(), $app.subscriptionsBroker()), same($app.db(), $app.db()), same($app.rootCmd, $app.rootCmd), same($app.onRecordCreate(), $app.onRecordCreate())])
  t("transaction", () => { let r; $app.runInTransaction((tx) => { r = [same(tx, tx), same(tx, $app), same(tx.db(), tx.db())] }); return r })
  t("the same app in a transaction", () => { let first, r; $app.runInTransaction((tx) => { first = tx; tx.runInTransaction((inner) => { r = [same(inner, first)] }) }); return r })
  t("store keeps the value", () => { const s = $app.store(), o = { a: 1 }, l = [1]; s.set("eq:r", rec); s.set("eq:o", o); s.set("eq:l", l); const r = [same(s.get("eq:r"), rec), same(s.get("eq:o"), o), same(s.get("eq:l"), l), same(s.get("eq:r"), s.get("eq:r")), same(s.get("eq:o"), s.get("eq:o"))]; for (const k of ["r", "o", "l"]) s.remove("eq:" + k); return r })
  t("event store", () => { e.set("eq", rec); return [same(e.get("eq"), rec), same(e.get("eq"), e.get("eq"))] })
  t("request", () => [same(e.request, e.request), same(e.request.url, e.request.url), same(e.response, e.response), same(e.request.context(), e.request.context())])
  t("errors", () => { try { $app.findRecordById("posts", "none") } catch (err) { return [same(err, err), same(err.value, err.value)] } })
  t("thrown", () => { const x = new BadRequestError("x"); try { throw x } catch (err) { return [same(err, x)] } })
  t("api error data", () => { const x = new BadRequestError("x", { a: new ValidationError("c", "m") }); return [same(x.data, x.data), same(x.rawData, x.rawData)] })
  t("files", () => { const f = $filesystem.fileFromBytes("abc", "a.txt"); return [same(f, f), same(f.reader, f.reader), same(e.findUploadedFiles("doc")[0], e.findUploadedFiles("doc")[0])] })
  t("bytes", () => { const a = toBytes("abc"), f = $filesystem.fileFromBytes("abc", "a.txt"); return [same(a, a), same(toBytes("abc"), toBytes("abc")), same(toBytes("abc"), toBytes("x")), [toBytes("a"), toBytes("b")].indexOf(toBytes("b")), same(f.reader.bytes, $filesystem.fileFromBytes("abc", "a.txt").reader.bytes)] })
  t("file set in a record", () => { const f = $filesystem.fileFromBytes("abc", "a.txt"), r = new Record(rec.collection()); r.set("doc", f); return [same(r.get("doc"), f), same(r.getUnsavedFiles("doc")[0], f), same(r.getRaw("doc"), f)] })
  t("command", () => { const c = $os.cmd("x"); return [same(c, c), same(c.args, c.args), same(c.stdout, c.stdout), same(c.process, c.process)] })
  t("console command", () => { const c = new Command({ use: "a" }), d = new Command({ use: "b" }); c.addCommand(d); return [same(c.commands()[0], d), same(d.parent(), c), same(d.root(), c), same(c.flags(), c.flags()), same(c.flags(), d.flags())] })
  t("message", () => { const m = new MailerMessage({ to: [{ address: "a@example.test" }] }); return [same(m, m), same(m.to, m.to), same(m.to[0], m.to[0]), same(m.from, m.from), same(m.headers, m.headers)] })
  t("model", () => { const m = new DynamicModel({ a: 0, l: [], o: {} }); return [same(m, m), same(m.l, m.l), same(m.o, m.o)] })
  t("array of", () => { const l = arrayOf(new DynamicModel({ id: "" })); $app.db().select("id").from("posts").all(l); return [l.length, same(l, l), same(l[0], l[0]), same(l[0], l[1])] })
  t("expressions", () => { const x = $dbx.exp("1=1"); return [same(x, x), same($dbx.exp("1=1"), $dbx.exp("1=1")), same($dbx.hashExp({ a: 1 }), $dbx.hashExp({ a: 1 }))] })
  t("query", () => { const q = $app.db().select("id"); return [same(q, q), same(q.from("posts"), q), same(q.where($dbx.exp("1=1")), q), same(q.limit(1).offset(1), q)] })
  t("contexts", () => { const c = new Context(null, "a", 1); return [same(c, c), same(new Context(null, "a", 1), c), same(new Context(), new Context())] })
  t("folder", () => { const root = $os.openRoot(__hooks), r = [same($os.dirFS("a"), $os.dirFS("a")), same($os.dirFS("a"), $os.dirFS("b")), same(root, root), same(root.fs(), root.fs())]; root.close(); return r })
  t("form", () => { const f = new RecordUpsertForm($app, rec); return [same(f, f), same(new RecordUpsertForm($app, rec), f)] })
  t("map", () => { const m = new Map(), r = rec.collection(); m.set(r, 1); return [m.get(r), m.get(rec.collection()), m.has(rec.collection()), m.set(rec.collection(), 2).size] })
  t("set", () => [new Set([rec.collection(), rec.collection(), rec.collection()]).size, new Set([info().mode(), info().mode(), info().mode()]).size, new Set([$app.settings(), $app.settings()]).has($app.settings())])
  t("many keys", () => { const s = new Set(); for (let i = 0; i < 200; i++) s.add(rec.collection()); return [s.size, s.has(rec.collection())] })
  t("weak map", () => { const m = new WeakMap(), r = rec.collection(); m.set(r, 1); return [m.get(r), m.get(rec.collection())] })
  t("ordinary values", () => { const o = {}, l = []; return [same(o, {}), same(o, o), same(l, []), same(l, l), same(NaN, 1), Object.is(NaN, NaN), [NaN].includes(NaN), Object.is(0, -0), [0].includes(-0), same("a", "a"), same(null, null)] })
  t("a value and an ordinary object", () => [same(rec, {}), same(rec, []), same({}, rec), rec == null, rec === undefined, rec == "x", rec == 1, rec == true])
  t("heirs", () => { const o = Object.create(rec); return [same(o, rec), same(o, Object.create(rec)), same(Object.getPrototypeOf(o), rec)] })
  t("copies", () => [same({ ...rec.collection() }, rec.collection()), same({ ...rec }.collection(), rec.collection())])
  t("methods", () => [rec.get === rec.get, info().name === info().name, e.json === e.json])
  t("a function's this", () => { const f = function (x) { return this === x }; return [f.call(rec.collection(), rec.collection())] })
  t("array from", () => { const all = posts(), copy = Array.from(all), spread = [...all]; return [same(copy[0], all[0]), copy.indexOf(all[1]), spread.includes(all[1]), same(copy, spread)] })
  t("fill", () => { const c = rec.collection(), l = new Array(3).fill(c); return [l.indexOf(rec.collection()), l.lastIndexOf(rec.collection()), l.includes(rec.collection())] })
  t("sparse", () => { const l = [, rec.collection()]; l[5] = rec.collection(); return [l.indexOf(rec.collection()), l.lastIndexOf(rec.collection()), l.includes(rec.collection())] })
  t("array-like", () => { const o = { length: 2, 0: 1, 1: rec.collection() }; return [Array.prototype.indexOf.call(o, rec.collection()), Array.prototype.includes.call(o, rec.collection()), Array.prototype.lastIndexOf.call(o, rec.collection())] })
`;

const hooks = `
routerAdd("POST", "/values", (e) => {
  const users = $app.findCollectionByNameOrId("users"), rec = $app.findFirstRecordByFilter("posts", "title = 'one'")
  const fsys = () => $app.newFilesystem(), { collect } = require(__hooks + "/equality.js")
  const all = [${values}, ${moreValues}, ...Object.entries({ $apis, $dbx, $filesystem, $filepath, $http, $mails, $os, $security }).map(([k, v]) => [k, () => v])]
  const item = all[Number(e.request.url.query().get("i"))]
  if (!item) return e.json(200, null)
  if (e.request.url.query().get("name")) return e.json(200, item[0])
  try { return e.json(200, [collect(item[0], item[1])]) } catch (err) { return e.json(200, [item[0] + " throws " + err]) }
}, $apis.requireAuth())

routerAdd("POST", "/behaviour", (e) => {
  const users = $app.findCollectionByNameOrId("users"), rec = $app.findFirstRecordByFilter("posts", "title = 'one'"), { same } = require(__hooks + "/equality.js"), all = []
  const t = (label, fn) => all.push([label, fn])
  ${behaviour}
  const item = all[Number(e.request.url.query().get("i"))]
  if (!item) return e.json(200, null)
  if (e.request.url.query().get("name")) return e.json(200, item[0])
  let text
  try { const v = item[1](); text = v === undefined ? "undefined" : JSON.stringify(v) } catch (err) { text = "throws " + err }
  return e.json(200, [item[0] + ": " + text])
}, $apis.requireAuth())

routerAdd("GET", "/events", (e) => e.json(200, Object.fromEntries(Object.entries($app.store().getAll()).filter(([k]) => k.startsWith("eq:")).map(([k, v]) => [k.slice(3), v]))))

${hookNames.map((h) => `${h === 'onServe' ? '$app.onServe().bindFunc' : h}((e) => {
  if (!$app.store().has("eq:${h}")) { const q = require(__hooks + "/equality.js"); $app.store().set("eq:${h}", "${h}: itself " + q.same(e, e) + q.fields(e)) }
  return e.next()
})`).join('\n')}
`;

const dir = mkdtempSync(join(tmpdir(), 'equality-js-probe-'));
let server;
const controller = new AbortController();
try {
  writeFileSync(join(dir, 'types.pb.js'), hooks);
  writeFileSync(join(dir, 'equality.js'), collectJs);
  server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  const { call, superuserToken: st, userToken, post } = await ordinaryRequests(server, controller.signal);
  await call('POST', '/api/collections/posts/records', { title: 'three' });
  await call('PATCH', '/api/collections/users', { oauth2: { enabled: true, providers: [{ name: 'github', clientId: 'id-1', clientSecret: 'secret-1' }] } }, st);
  const form = new FormData();
  form.append('doc', new Blob(['hello']), 'b.txt');
  // a request for each: a Go panic ends its request
  for (const route of ['/values', '/behaviour']) {
    for (let i = 0; ; i++) {
      const r = await call('POST', `${route}?i=${i}`, form, userToken);
      if (r.body === null) break;
      if (Array.isArray(r.body)) for (const l of r.body) console.log(l.replaceAll('\n', ' '));
      else console.log(`${(await call('POST', `${route}?name=1&i=${i}`, form, userToken)).body} answers ${r.status}`);
    }
  }
  await call('DELETE', `/api/collections/posts/records/${post.id}`);
  const events = (await call('GET', '/events')).body;
  for (const h of hookNames) if (events[h]) console.log(events[h]); // which hooks fire: keys-js-probe.mjs
} finally {
  controller.abort();
  await server?.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
