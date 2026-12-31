// Members of the JavaScript API that few hooks use, one line per case, and three things around them that a program meets
// without one: the errors a hook answers with, a collection whose fields hold more than one "id", and what Go's decoder
// says about the broken JSON of a collection (its request log details).
//
// 1. Records (expand, custom data, the fresh, cloned and original one), the auth-support proxies, collections, the list
//    of fields, each field type's getters and prepareValue, the app (tables, queries, store, cron, logger), the request.
// 2. ValidationError: its message is a Go template of its params, and an answer carries params of every kind.
// 3. Answers written with e.response, and routes of a group made in onServe.
//
// Usage: node tests/probe/members-js-probe.mjs [pb|sb]
//
// Left out, because PocketBase can't do them: `e.auth = 5` (a Go panic that closes the connection), and
// `group.bind(new Middleware(...))` (each request is a 500 there; here it works).
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const sorted = (x) => x === null || typeof x !== "object" ? x : Array.isArray(x) ? x.map(sorted) : Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k])]))
  const S = (v) => {
    if (v === undefined) return "undefined"
    if (typeof v === "function") return "function"
    try { return v !== null && typeof v === "object" ? JSON.stringify(sorted(JSON.parse(JSON.stringify(v)))) + " " + String(v) : typeof v + " " + JSON.stringify(v) } catch (err) { return typeof v + " " + err }
  }
  const out = []
  const T = (label, fn) => { let x; try { x = S(fn()) } catch (err) { x = "throws " + String(err) } out.push(label + ": " + x) }
  const { setup, cases } = e.requestInfo().body
  try { new Function("T", "e", setup + ";" + cases.map(([label, code]) => "T(" + JSON.stringify(label) + ", () => { " + code + " })").join("\n"))(T, e) } catch (err) { out.push("stopped: " + err) }
  return e.string(200, out.join("\n"))
})
routerAdd("POST", "/throw", (e) => {
  const V = ValidationError
  throw e.badRequestError("bad", { field: new Function("V", "return " + e.requestInfo().body.code)(V) })
})
routerAdd("GET", "/answer/{n}", (e) => {
  const r = e.response
  switch (e.request.pathValue("n")) {
    case "written": r.header().set("X-A", "1"); r.writeHeader(201); r.write("abc"); r.write([100, 101]); return
    case "flushed": r.write("abc"); r.flush(); r.write("def"); return
    case "state": { const before = [e.written(), e.status()]; e.string(202, "x"); return void $app.store().set("state", JSON.stringify([before, [e.written(), e.status()]])) }
    case "told": return e.string(200, $app.store().get("state"))
    case "path": e.request.setPathValue("n", "changed"); e.request.setPathValue("more", "y"); return e.string(200, e.request.pathValue("n") + e.request.pathValue("more") + e.request.pathValue("none"))
    case "headers": r.header().add("X-A", "1"); r.header().add("X-A", "2"); r.header().del("X-C"); return e.noContent(204)
  }
})
$app.onServe().bindFunc((e) => {
  const g = e.router.group("/group")
  g.bindFunc((e) => { e.response.header().add("X-A", "group"); return e.next() })
  g.bind($apis.requireSuperuserAuth())
  g.get("/closed", (e) => e.string(200, "closed"))
  g.get("/open", (e) => e.string(200, "open")).unbind("pbRequireSuperuserAuth")
  g.get("/more", (e) => e.string(200, "more")).unbind("pbRequireSuperuserAuth").bindFunc((e) => { e.response.header().add("X-A", "route"); return e.next() }, (e) => { e.response.header().add("X-A", "again"); return e.next() })
  const h = g.group("/in")
  h.unbind("pbRequireSuperuserAuth")
  h.bindFunc((e) => { e.response.header().add("X-A", "inner"); return e.next() })
  h.post("/x", (e) => e.string(200, "post")); h.put("/x", (e) => e.string(200, "put")); h.patch("/x", (e) => e.string(200, "patch")); h.delete("/x", (e) => e.string(200, "delete"))
  h.head("/x", (e) => e.noContent(204)); h.options("/x", (e) => e.string(200, "options")); h.search("/x", (e) => e.string(200, "search")); h.route("LINK", "/x", (e) => e.string(200, "link"))
  return e.next()
})
`;

const record = {
  setup: String.raw`const users = $app.findCollectionByNameOrId("users"), leafs = $app.findCollectionByNameOrId("leafs")
    const u = new Record(users, { id: "membersuser0001", email: "a@example.test", name: "n" }), r = new Record(leafs, { id: "membersleaf0001", t: "x" })
    const a = new Record(leafs, { id: "a", t: "a" }), b = new Record(leafs, { id: "b", t: "b" }), a2 = new Record(leafs, { id: "a", t: "a2" })
    const ids = (x) => x && x.map((y) => y.id)`,
  cases: [
    ['isNew', 'const was = u.isNew(); u.markAsNotNew(); const not = u.isNew(); u.markAsNew(); return [was, not, u.isNew()]'],
    ['setIfFieldExists', 'const f = r.setIfFieldExists("t", "y"); return [f.name, f.type(), r.get("t")]'],
    ['setIfFieldExists with a modifier', 'return [r.setIfFieldExists("n+", 5).name, r.get("n")]'],
    ['setIfFieldExists without the field', 'return [r.setIfFieldExists("nope", 1), r.get("nope")]'],
    ['setVerified', 'return [true, "false", 0, null, "x"].map((v) => { u.setVerified(v); return [u.verified(), u.get("verified")] })'],
    ['setTokenKey', 'u.setTokenKey("abc"); const x = [u.tokenKey(), u.getString("tokenKey")]; u.refreshTokenKey(); return [x, u.tokenKey().length]'],
    ['ignoreEmailVisibility', 'const x = [u.publicExport().email]; for (const on of [true, false]) x.push(u.ignoreEmailVisibility(on).publicExport().email); return x.map((y) => y ?? "none")'],
    ['setEmailVisibility', 'u.setEmailVisibility(true); u.setEmail("b@example.test"); return [u.emailVisibility(), u.publicExport().email, u.email()]'],
    ['names', 'return [u.hookTags(), r.hookTags(), r.tableName(), r.pk(), r.lastSavedPK(), r.baseFilesPath(), u.isSuperuser()]'],
    ['expandedOne', 'r.setExpand({ many: [a, b], one: a, none: [], text: "x" }); return ["many", "one", "none", "text", "nope"].map((k) => r.expandedOne(k)?.id ?? null)'],
    ['expandedAll', 'return ["many", "one", "none", "text", "nope"].map((k) => ids(r.expandedAll(k)))'],
    ['mergeExpand', `a2.setExpand({ deep: b }); r.mergeExpand({ many: [a2, new Record(leafs, { id: "c" })], one: b, more: b, none: a, text: "y" }); const e = r.expand()
      return [e.many.map((x) => x.id + ":" + x.get("t") + ":" + Object.keys(x.expand())), Array.isArray(e.one) ? ids(e.one) : e.one.id, e.more.id, Array.isArray(e.none) ? ids(e.none) : e.none.id, e.text]`],
    ['mergeExpand with nothing', 'r.mergeExpand(null); r.mergeExpand({}); return Object.keys(r.expand()).sort()'],
    ['mergeExpand on nothing', 'const x = new Record(leafs); x.mergeExpand({ a: b }); return Object.keys(x.expand())'],
    ['hide', 'r.hide("t", "expand"); const x = Object.keys(r.publicExport()).sort(); r.unhide("t"); return [x, Object.keys(r.publicExport()).sort()]'],
    ['withCustomData', 'r.set("custom", 1); const x = r.publicExport().custom ?? "none"; r.withCustomData(true); return [x, r.publicExport().custom, r.customData()]'],
    ['fresh, clone, original', 'r.set("t", "changed"); return [r.fresh().get("t"), r.clone().get("t"), r.original().get("t"), r.fresh().isNew()]'],
    ['data', 'return [r.fieldsData(), r.replaceModifiers({ "n+": 2, t: "z", other: 1 }), r.getRaw("t"), r.getRaw("n")]'],
    ['load', 'r.load({ t: "loaded", n: "7", nope: 1 }); return [r.get("t"), r.get("n"), r.get("nope")]'],
    ['files', 'return [r.findFileFieldByFile("x.txt"), r.getUnsavedFiles("t")]'],
  ],
};

const proxies = {
  setup: 'const col = (n) => $app.findCollectionByNameOrId(n)',
  cases: [
    ['constructors that hooks lack', 'return ["ExternalAuth", "MFA", "OTP", "AuthOrigin", "GeoPoint", "JSONRaw"].map((n) => typeof globalThis[n])'],
    ['an external auth', `const u = new Record(col("users"), { email: "linked@example.test", password: "1234567890" }); $app.save(u); const made = new Record(col("_externalAuths"), { collectionRef: col("users").id, recordRef: u.id, provider: "google", providerId: "7" }); $app.save(made)
      const x = $app.findAllExternalAuthsByRecord(u)[0], was = [x.provider(), x.providerId(), x.recordRef() === u.id, x.collectionRef() === col("users").id, x.proxyRecord().get("provider"), x.collection().name, x.isNew()]
      x.setProvider("github"); x.setProviderId("8"); x.setRecordRef("r"); x.setCollectionRef("c"); const now = [x.provider(), x.providerId(), x.recordRef(), x.collectionRef()]
      const r = new Record(col("_externalAuths")); r.set("provider", "p"); x.setProxyRecord(r); return [was, now, x.provider(), x.isNew()]`],
    ['a new collection', 'const c = new Collection({ name: "x", type: "base" }); return [c.isBase(), c.isAuth(), c.isView(), c.isNew(), c.baseFilesPath() === c.id, c.tableName(), c.pk() === c.id, c.lastSavedPK()]'],
    ['stored collections', 'return ["users", "leafs"].map((n) => { const c = col(n); return [c.isBase(), c.isAuth(), c.isView(), c.isNew()] })'],
    ['markAsNew', 'const c = col("leafs"); c.markAsNew(); const x = c.isNew(); c.markAsNotNew(); return [x, c.isNew()]'],
    ['dbExport', 'return Object.keys(col("leafs").dbExport($app)).sort()'],
    ['indexes', `const c = new Collection({ name: "ix", type: "base", fields: [{ name: "t", type: "text" }] }); c.addIndex("idx_t", true, "t", "t != ''")
      const x = [[...c.indexes], c.getIndex("idx_t"), c.getIndex("none")]; c.removeIndex("idx_t"); return [x, c.indexes.length]`],
    ['the list of fields', `const l = new Collection({ name: "f", type: "base" }).fields; l.add(new TextField({ name: "a" }), new NumberField({ name: "b" })); l.addAt(0, new BoolField({ name: "first" })); const n = l.fieldNames()
      l.removeByName("a"); l.removeById("nope"); return [n, l.fieldNames(), l.getByName("b").name, l.getByName("z"), l.getById("nope")]`],
    ['the list of fields as other things', 'const l = col("leafs").fields; return [Object.keys(l.asMap()).sort(), JSON.parse(String(l)).length, l.clone().fieldNames()]'],
    ['addMarshaledJSON', `const l = new Collection({ name: "f", type: "base" }).fields; l.addMarshaledJSON('[{"name":"j1","type":"text"},{"name":"j2","type":"json"}]'); l.addMarshaledJSONAt(0, '{"name":"j0","type":"bool"}'); return l.fieldNames()`],
    ...['[{"name":"j1","type":"nope"}]', '{', '{a:1}', '{"a":1,}', '{"a":}', '{"a" 1}', '{"a":1 "b":2}', '{"a":[1,]}', '{"a":[1:2]}', '{"a":{b:1}}', '{"a":1:2}', '{"a":1,"a":2}', '{,}', 'x', '{"a":1]'].map((text) => [
      `addMarshaledJSON ${text}`, `return new Collection({ name: "f", type: "base" }).fields.addMarshaledJSON(${JSON.stringify(text)})`]),
    ...Object.entries({
      TextField: { min: 2, max: 5, pattern: '^[a-z]+$' }, NumberField: { min: 1 }, BoolField: {}, DateField: {}, SelectField: { values: ['a'] }, JSONField: {}, PasswordField: {}, AutodateField: { onCreate: true },
      EmailField: {}, URLField: {}, EditorField: {}, FileField: {}, RelationField: { collectionId: 'x' }, GeoPointField: {},
    }).flatMap(([name, options]) => {
      const made = `const f = new ${name}(${JSON.stringify({ name: 'f', ...options })})`;
      return [
        [`${name}`, `${made}; const x = [f.getId().length > 0, f.getName(), f.getSystem(), f.getHidden()]; f.setId("i"); f.setName("g"); f.setSystem(true); f.setHidden(true); return [x, f.id, f.name, f.system, f.hidden, f.type(), f.columnType($app)]`],
        [`${name}.prepareValue`, `${made}, r = new Record(col("leafs")); return ["", "x", 5, true, null, ["a"], { a: 1 }, { lon: 1, lat: "2" }, '{"lon":1,"lat":2}'].map((v) => { try { return f.prepareValue(r, v) } catch (err) { return String(err) } })`],
      ];
    }),
    ['validatePlainValue', 'const f = new TextField({ name: "f", min: 2, max: 5, pattern: "^[a-z]+$" }); return ["", "a", "ab", "AB", "abcdef"].map((v) => { try { f.validatePlainValue(v); return "ok" } catch (err) { return String(err) } })'],
    ['an OAuth2 provider', `const o = col("users").oauth2; o.providers = [{ name: "github", clientId: "i", clientSecret: "s" }]; const p = o.providers[0]; p.validate(); const q = p.initProvider(), [x, ok] = o.getProviderConfig("github")
      return [p.name, q.clientId(), q.displayName(), q.authURL(), x.clientId, ok, o.getProviderConfig("none")[1]]`],
    ...['validate', 'initProvider'].map((m) => [`an unknown OAuth2 provider: ${m}`, `const o = col("users").oauth2; o.providers = [{ name: "nope" }]; return o.providers[0].${m}()`]),
  ],
};

const app = {
  setup: 'const leafs = $app.findCollectionByNameOrId("leafs"), names = (l) => l.map((c) => c.name).filter((n) => !n.startsWith("_")).sort()',
  cases: [
    ['findAllCollections', 'return [[], ["auth"], ["auth", "view"], ["nope"]].map((types) => names($app.findAllCollections(...types)))'],
    ...['badRequestError', 'unauthorizedError', 'forbiddenError', 'notFoundError', 'tooManyRequestsError', 'internalServerError'].map((n) => [
      `e.${n}`, `return [e.${n}("m", { a: 1 }), e.${n}("", null)].map((x) => [x.status, x.message, x.data, x.rawData()])`]),
    ['e.error', 'const x = e.error(418, "tea", { a: new ValidationError("c", "m") }); return [x.status, x.message, x.data, String(x)]'],
    ['the error classes', 'const x = new BadRequestError("x"); return [new ApiError(400).status, new NotFoundError().message, x instanceof BadRequestError, x instanceof ApiError]'],
    ['ValidationError', 'const v = new ValidationError("code", "hello {{.name}}"), p = v.setParams({ name: "x", n: 1 }); return [v.code(), v.message(), v.error(), v.params(), p.message(), p.error(), p.params(), String(p)]'],
    ['ValidationError: one from another', `const v = new ValidationError("a", "m {{.x}}"), p = v.addParam("x", 2)
      return [v.error(), v.params(), p.error(), p.message(), p.setMessage("n {{.x}}").error(), p.setCode("k").error(), p.setCode("k").code(), p.setParams(null).error(), p.setParams({}).params()]`],
    ['ValidationError: they share their params', 'const v = new ValidationError("a", "m {{.x}}").setParams({ x: 1 }), p = v.addParam("x", 2); return [v.error(), p.error(), v.params()]'],
    ['ValidationError: a code of the server', 'const v = new ValidationError("validation_required", "Is Needed."); return [v.error(), v.message(), v.setCode("validation_invalid_email").error()]'],
    ['ValidationError: params that are none', 'return [5, "t", null, undefined].map((p) => { try { return new ValidationError("a", "b").setParams(p).params() } catch (err) { return String(err) } })'],
    ['store', `const s = $app.store(); s.set("m1", 1); s.set("m2", { a: [1] }); const x = [s.has("m1"), s.get("m2"), s.getOrSet("m3", () => 5), s.get("m3"), s.has("nope"), Array.isArray(s.values()), s.setIfLessThanLimit("lim", 1, 1000), s.setIfLessThanLimit("lim2", 1, 1)]
      s.remove("m1"); return [x, s.has("m1")]`],
    ['logger', 'const l = $app.logger(); l.debug("m", "a", 1); l.info("m"); l.with("x", 1).warn("m", "b", 2); l.withGroup("g").error("m", "c", { d: 1 }); l.info("odd", "only"); return "ok"'],
    ['cron', 'const c = $app.cron(); c.add("m-job", "*/5 * * * *", () => {}); const n = c.total(), j = c.jobs().find((x) => x.id() === "m-job"), x = [j.expression(), JSON.stringify(j)]; c.remove("m-job"); return [x, n - c.total(), c.hasStarted()]'],
    ['cron with a bad expression', 'return $app.cron().add("bad", "* * *", () => {})'],
    ['the app itself', 'return [$app.isTransactional(), $app.txInfo(), typeof $app.dataDir(), $app.isDev(), $app.isBootstrapped(), $app.encryptionEnv()]'],
    ['tables', 'return [$app.hasTable("leafs"), $app.hasTable("nope"), $app.auxHasTable("_logs"), $app.tableColumns("leafs"), $app.tableInfo("leafs").map((x) => [x.name, x.type, x.notNull, x.pk]), $app.tableIndexes("leafs")]'],
    ['deleteTable', 'return $app.deleteTable("nope")'],
    ...['"text"', '[1, "a"]', '{ b: true }', '5', 'null'].map((type) => [`createTable with the type ${type}`, `return $app.db().createTable("tt", { a: ${type} }).sql()`]),
    ['rows without an error', 'const r = $app.db().newQuery("select 1").rows(), x = [r.err()]; r.close(); return [...x, r.next(), r.err()].map(String)'],
    ['the commands of a command', 'const c = new Command({ use: "x" }), x = c.commands(); c.addCommand(new Command({ use: "y" })); return [x, c.commands().length]'],
    ...['{}', '{ id: "a", priority: 5 }', '{ func: 5 }', '5'].map((handler) => [`a hook bound with ${handler}`, `return typeof $app.onRecordCreate("no-such-collection").bind(${handler})`]),
    // what an administrator reads who mistypes the address or the bucket of S3
    ...[['bucket', 'http://a b', true], ['bucket', 'http://a b', false], ['bucket', 'http://127.0.0.1:x', true], ['my bucket', 'http://127.0.0.1:1', true], ['my bucket', 'https://127.0.0.1:1', false], ['bückét', '127.0.0.1:1/path/', true], ['', 'http://127.0.0.1:1', true], ['bucket', '', true]].map(([bucket, url, path]) => [
      `S3 with the bucket ${JSON.stringify(bucket)} at ${JSON.stringify(url)}${path ? '' : ', in the host name'}`, `return $filesystem.s3(${JSON.stringify(bucket)}, "r", ${JSON.stringify(url)}, "key", "secret", ${path}).exists("a b")`]),
    ['vacuum', 'return $app.vacuum()'],
    ['createViewFields', 'return $app.createViewFields("select id, t from leafs").fieldNames()'],
    ['createViewFields without a table', 'return $app.createViewFields("select nope")'],
    ['findRecordByViewFile', 'return $app.findRecordByViewFile("leafs", "t", "x.txt")'],
    ['importCollections of odd lists', 'return [null, 5, "x", [5], [null], [{}], {}].map((x) => { try { return $app.importCollections(x, false) } catch (err) { return String(err) } })'],
    ['importCollectionsByMarshaledJSON of odd lists', 'return ["", "x", "5", "[5]", "[[]]", "null", "{}", "[]", "[null]"].map((x) => { try { return $app.importCollectionsByMarshaledJSON(toBytes(x), false) } catch (err) { return String(err) } })'],
    ['unmarshal into a record', 'return ["5", "[]", "null", "{}"].map((x) => { try { const r = new Record(leafs); unmarshal(JSON.parse(x), r); return r } catch (err) { return String(err) } })'],
    // Windows doesn't remove a folder that a program runs in: everything else must go all the same
    ['removeAll of a folder in use', `const d = $os.tempDir() + "/members-" + $security.randomString(10), plain = (x) => String(x).replaceAll("\\\\", "/").replaceAll(d.replaceAll("\\\\", "/"), "<dir>")
      for (const n of ["b", "held", "y"]) $os.mkdirAll(d + "/a/" + n, 0o755)
      for (const n of ["a/1.txt", "a/b/2.txt", "a/y/3.txt", "a/z.txt"]) $os.writeFile(d + "/" + n, "x", 0o644)
      const c = $os.cmd("node", "-e", "console.log(1); setTimeout(() => {}, 60000)"), left = []; c.dir = d + "/a/held"; const out = c.stdoutPipe(); c.start(); let x = "removed"
      out.read(new Uint8Array(1)) // the program holds its folder only once it runs
      try { $os.removeAll(d) } catch (err) { x = plain(err) }
      try { $filepath.walkDir(d, (path, _, err) => { left.push(err ? "gone" : plain(path)) }) } finally { c.process.kill(); try { c.wait() } catch (_) {} $os.removeAll(d) }
      return [x, left]`],
    ['isCollectionNameUnique', 'return [["leafs"], ["LEAFS"], ["free"], ["leafs", leafs.id]].map((x) => $app.isCollectionNameUnique(...x))'],
    ['queries', `return [$app.modelQuery(new Record(leafs)), $app.modelQuery(leafs), $app.auxModelQuery(new Record(leafs)), $app.recordQuery("leafs").andWhere($dbx.hashExp({ t: "x" })), $app.collectionQuery(), $app.logQuery()].map((q) => q.build().sql())`],
    ['modelQuery of an object', 'return $app.modelQuery({ a: 1 })'],
  ],
};

const request = {
  setup: 'const q = e.request',
  cases: [
    ['what it is', 'return [q.method, q.proto, q.protoMajor, q.contentLength > 0, q.requestURI, q.remoteAddr.split(":")[0], q.pattern, q.protoAtLeast(1, 1), q.protoAtLeast(2, 0)]'],
    ['url', 'const u = q.url; return [u, u.path, u.rawQuery, u.fragment, u.scheme, u.opaque, u.string(), u.escapedPath(), u.escapedFragment(), u.isAbs(), u.hostname(), u.port(), u.requestURI(), u.redacted()]'],
    ['query', 'const v = q.url.query(); v.add("a", "1"); v.add("a", "2"); v.set("b", "x y"); v.del("z"); return [v.get("a"), v.has("b"), v.has("c"), v.get("c"), v.encode()]'],
    ['header', 'const h = q.header; h.add("X-New", "1"); h.add("x-new", "2"); const x = [h.get("x-new"), h.values("X-NEW")]; h.del("X-New"); return [x, h.get("X-New"), h.values("X-New")]'],
    ['what it has none of', 'return [q.referer(), q.cookies(), q.basicAuth(), q.formValue("x"), q.postFormValue("x")]'],
    ['cookie', 'return q.cookie("none")'],
    ['the event', 'return [e.isTLS(), e.remoteIP(), e.realIP(), e.hasSuperuserAuth(), e.auth, e.written(), e.status()]'],
    ['set and get', 'e.set("k", { a: 1 }); e.setAll({ x: 1, y: 2 }); return [e.get("k"), e.get("none"), e.get("x"), e.get("y"), "k" in e.getAll()]'],
    ['requestInfo', 'const i = e.requestInfo(), c = i.clone(); c.body.more = 1; return [i.method, i.context, Object.keys(i.query), Object.keys(i.body).sort(), Object.keys(c.body).sort(), i.hasSuperuserAuth(), i.auth]'],
    ['auth', 'e.auth = new Record($app.findCollectionByNameOrId("users"), { id: "x" }); const x = e.auth.id; e.auth = null; return [x, e.auth]'],
    ['members', 'return [typeof e.app.save, typeof e.response.header, typeof e.response.write, typeof e.response.flush, typeof e.response.unwrap]'],
  ],
};

// What a function throws comes out of the Go function that called it as the same object.
const thrown = {
  setup: String.raw`let caught; try { $os.stat("none-at-all") } catch (err) { caught = err }
    const D = (call) => (was) => { try { call(() => { throw was }) } catch (err) { return [err === was, err instanceof Error, typeof err, err?.name ?? "none", err?.status ?? "none", String(err)] } return "nothing" }
    const values = [5, "x", { a: 1 }, null, new Error("e"), new TypeError("t"), new BadRequestError("b"), new ValidationError("c", "m"), caught.value, new Record($app.findCollectionByNameOrId("leafs"), { id: "x" })]`,
  cases: Object.entries({
    '$filepath.walkDir': '$filepath.walkDir($app.dataDir(), f)', '$filepath.walk': '$filepath.walk($app.dataDir(), f)', 'store().getOrSet': '$app.store().getOrSet("never", f)', 'store().setFunc': '$app.store().setFunc("never", f)',
    'runInTransaction': '$app.runInTransaction(f)', 'findRecordsByIds': '$app.findRecordsByIds("leafs", ["x"], f)',
  }).map(([name, code]) => [name, `return values.map(D((f) => ${code}))`]),
};

const dir = mkdtempSync(join(tmpdir(), `members-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
// Go's json writes "cannot" or "unable to" at random, once per process
const mask = (s) => s.replaceAll('unable to', 'cannot').replaceAll(`127.0.0.1:${srv.port}`, '<host>').replace(/ at (?:anonymous \()?(?:<input>|<eval>|[^" ]*\.js):\d+:\d+(?:\(\d+\))?\)?/g, '').replace(/pbc_\d+/g, '<id>')
  .replace(/"(created|updated)":"[^"]*"/g, '"$1":"<time>"').replace(/TypeError: [^"]*/g, 'TypeError');
const json = { 'content-type': 'application/json' };
const send = async (method, path, body, headers = json) => {
  const res = await fetch(srv.url + path, { method, headers, body: body === undefined || typeof body === 'string' ? body : JSON.stringify(body) });
  return { status: res.status, headers: res.headers, text: await res.text() };
};
try {
  const { token } = JSON.parse((await send('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text);
  const admin = { ...json, authorization: token };
  await send('POST', '/api/collections', { name: 'leafs', type: 'base', fields: [{ name: 't', type: 'text' }, { name: 'n', type: 'number' }], indexes: ['CREATE INDEX idx_leafs_t ON leafs (t)'] }, admin);

  for (const [name, part] of Object.entries({ record, proxies, app, request, thrown })) {
    const r = await send('POST', '/run', part);
    console.log(mask(r.text).split('\n').map((l) => `${name} / ${l}`).join('\n'));
  }

  const params = ['{ x: 1 }', '{ x: 1.5 }', '{ x: 1e21 }', '{ x: "a <b> & é" }', '{ x: true }', '{ x: null }', '{ x: [1, "a", null] }', '{ x: [] }', '{ x: { b: 1, a: [2] } }', '{ x: [{ a: 1 }] }', '{ b: 1, a: 2, x: 3 }', '{ y: 1 }', '{}', 'null'];
  for (const p of params) { const r = await send('POST', '/throw', { code: `new V("code", "a {{.x}} b").setParams(${p})` }); console.log(`params ${p}: ${r.status} ${r.text}`); }
  const templates = ['{{', '{{nope}}', 'a {{.x.y}} b', 'a {{index .l 5}} b', '{{.x | printf "%05d"}}', '{{if gt .x 1}}big{{else}}small{{end}}', '{{len .l}} of {{.x}}', '{{range .l}}<{{.}}>{{end}}', '{{- .x -}} t', '{{"{{"}}'];
  for (const m of templates) { const r = await send('POST', '/throw', { code: `new V("code", ${JSON.stringify(m)}).setParams({ x: 7, l: [1, "b"] })` }); console.log(`message ${m}: ${r.status} ${r.text}`); }

  for (const n of ['written', 'flushed', 'state', 'told', 'path', 'headers']) { const r = await send('GET', `/answer/${n}`); console.log(`answer ${n}: ${r.status} ${r.headers.get('x-a')} ${r.text}`); }
  for (const [method, path] of [['GET', 'closed'], ['GET', 'open'], ['GET', 'more'], ['GET', 'none'], ...['POST', 'PUT', 'PATCH', 'DELETE', 'HEAD', 'OPTIONS', 'SEARCH', 'LINK', 'GET'].map((m) => [m, 'in/x'])]) {
    const r = await send(method, `/group/${path}`, undefined, {});
    console.log(`group ${method} ${path}: ${r.status} ${r.headers.get('x-a')} ${r.text.trim()}`);
  }
  console.log(`group GET closed as a superuser: ${(await send('GET', '/group/closed', undefined, admin)).text}`);

  // The first field of every collection is the id, and PocketBase makes the list again when it adds it.
  const text = { name: 'x', type: 'text' };
  const lists = [
    [{ name: 'id', type: 'number' }], [text, { name: 'id', type: 'number' }], [{ name: 'id', type: 'number' }, { name: 'id', type: 'text' }], [{ name: 'id', type: 'text' }, { name: 'id', type: 'number' }],
    [{ id: 'a', name: 'id', type: 'number' }, { id: 'b', name: 'id', type: 'text' }], [{ id: 'q', name: 'id', type: 'text' }, { id: 'q2', name: 'id', type: 'text' }], [{ name: 'id', type: 'bool' }, text, { name: 'id', type: 'date' }],
    [{ id: 'text3208210256', name: 'other', type: 'text' }], [{ id: 'text3208210256', name: 'id', type: 'number' }], [{ id: 'text3208210256', name: 'other', type: 'number' }, { name: 'id', type: 'text' }],
    [{ name: 'ID', type: 'text' }], [{ name: 'Id', type: 'text' }, { name: 'id', type: 'text' }], [{ id: 'password901924565', name: 'other', type: 'text' }],
  ];
  let n = 0;
  for (const fields of lists) for (const type of ['base', 'auth']) {
    const r = await send('POST', '/api/collections', { name: `ids${++n}`, type, fields }, admin);
    const answer = JSON.parse(r.text);
    console.log(`fields ${type} ${JSON.stringify(fields)}: ${r.status} ${JSON.stringify(answer.fields?.map((f) => [f.id, f.name, f.type, f.system, f.primaryKey]) ?? answer)}`);
  }
  const taken = [{ name: 'id', type: 'number' }];
  console.log(`fields of a stored collection: ${mask((await send('PATCH', '/api/collections/leafs', { fields: taken }, admin)).text)}`);
  console.log(`fields of an import: ${mask((await send('PUT', '/api/collections/import', { collections: [{ name: 'imported', type: 'base', fields: taken }] }, admin)).text)}`);

  const broken = ['{', '{]', '{a:1}', "{'a':1}", '{,}', '{"a":1,}', '{"a":1,b:2}', '{1:2}', '{null:1}', '{[]:1}', '{:1}', '{"a":{b:1}}', '{"a":[{"c":1,}]}', '{"a"::1}', '{"a":,}', '{"a":}', '{"a":]}', '{"a" 1}', '{"a",1}', '{"a":1]', '{"a":1 "b":2}',
    '{"a":[1,]}', '{"a":[,1]}', '{"a":[1:2]}', '{"a":[}', '{"a":[1}', '{"a":1:2}', '{"a":x}', '{"a', '{"a"', '{"a":', '{"a":1,', '{"a":1,"a":2}', '{"a":{"b":1,"b":2}}', '{"name":"x","fields":[{"type":"text",}]}', '{é:1}', '[', '[}', '[1,', '[,]', '[1 2]', '[{]', '{"a":1}}', '{"a":1} {'];
  const routes = { create: ['POST', '/api/collections', (b) => b], update: ['PATCH', '/api/collections/leafs', (b) => b], import: ['PUT', '/api/collections/import', (b) => `{"collections":[${b}]}`] };
  for (const [name, [method, path, body]] of Object.entries(routes)) for (const b of broken) await send(method, `${path}?case=${encodeURIComponent(`${name} ${b}`)}`, body(b), admin);
  await logsStored(srv.url, token);
  const filter = encodeURIComponent("data.url ~ 'case='");
  const logs = JSON.parse((await send('GET', `/api/logs?perPage=500&filter=${filter}`, undefined, admin)).text).items;
  // sorted: PocketBase logs requests that follow each other closely in either order
  for (const l of logs.map(({ data }) => `broken ${decodeURIComponent(data.url.split('case=')[1])}: ${data.status} ${mask(JSON.stringify([data.error, data.details]))}`).sort()) console.log(l);
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
