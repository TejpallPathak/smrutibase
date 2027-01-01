// The last pieces of PocketBase's JS API (B9 phase 2 step 4, part 11): $apis.gzip, recordAuthResponse, enrichRecord(s)
// and $apis.static with a file system; hooks bound on $app ($app.onRecordCreate("posts").bindFunc(...)); $app.rootCmd with
// new Command() (console commands, run through the program's own command line); Buffer; the logger's rarer methods; the
// field, collection and settings methods; $dbx queries with a context; the record form's drySubmit.
// One line per value; run it with pb and sb and diff the two outputs. Name groups to run only those:
//
//   node tests/probe/extras-js-probe.mjs pb|sb [group,group]
//
// Not run: Buffer.alloc(n, "") (an empty fill), which never ends in PocketBase.
//
// Known difference, left out of the comparison: an API error that ends a command has no script position in SmrutiBase
// ("No greeting." where goja adds " at runE (pb.js:1)"). In PocketBase 0.43.1 the order of an e.json object's keys is
// Go's random map order, so the routes answer with one key.
//
// Masked: tokens (<jwt>), random ids (<id>), dates of the run (<date>), the program's name and the temporary folders.
import { spawnSync } from 'node:child_process';
import { request } from 'node:http';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, join } from 'node:path';
import { gunzipSync } from 'node:zlib';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { logsStored } from '../lib/logs.mjs';
import { exePath, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const only = process.argv[3]?.split(',');
const wanted = (group) => !only || only.includes(group);

// ---- the hooks file of the server groups ----
const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const info = e.requestInfo().body
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return JSON.stringify(v)
    if (typeof v === "bigint") return v + "n"
    if (typeof v === "number" || typeof v === "boolean") return String(v)
    if (typeof v === "function") return "function/" + v.length
    try { return typeof v + " " + JSON.stringify(v) } catch (err) { return typeof v + " (json: " + err + ")" }
  }
  const out = []
  const t = (label, fn) => {
    let line
    try { line = show(fn()) } catch (err) { line = "throws " + String(err) }
    out.push(label + ": " + line)
  }
  try {
    new Function("t", "show", "e", info.code)(t, show, e)
  } catch (err) {
    out.push("case failed: " + String(err))
  }
  return e.json(200, { out })
}, $apis.requireSuperuserAuth())

// gzip
routerAdd("GET", "/gz/json", (e) => e.json(200, { text: "x".repeat(2000) }), $apis.gzip())
routerAdd("GET", "/gz/small", (e) => e.string(201, "hi"), $apis.gzip())
routerAdd("GET", "/gz/none", (e) => e.noContent(204), $apis.gzip())
routerAdd("GET", "/gz/redirect", (e) => e.redirect(302, "/other"), $apis.gzip())
routerAdd("GET", "/gz/error", (e) => { throw new BadRequestError("no way") }, $apis.gzip())
routerAdd("GET", "/gz/type", (e) => { e.response.write("<html><body>hi</body></html>"); return null }, $apis.gzip())
routerAdd("GET", "/gz/status", (e) => { e.response.writeHeader(203); e.response.write("a"); e.response.write("b"); return null }, $apis.gzip())
routerAdd("GET", "/gz/flush", (e) => { e.response.write("one "); e.flush(); e.response.write("two"); return null }, $apis.gzip())
routerAdd("GET", "/gz/file", (e) => e.fileFS($os.dirFS(__hooks + "/public"), "a.txt"), $apis.gzip())
routerAdd("GET", "/gz/id", (e) => e.json(200, [$apis.gzip().id, $apis.gzip().priority]))

// a realtime message written by hand
routerAdd("GET", "/sse-message", (e) => { new SubscriptionMessage({ name: "n", data: "a b" }).writeSSE(e.response, "5"); return null })

// static files from a file system
routerAdd("GET", "/st/{path...}", $apis.static($os.dirFS(__hooks + "/public"), false))
routerAdd("GET", "/sti/{path...}", $apis.static($os.dirFS(__hooks + "/public"), true))
routerAdd("GET", "/str/{path...}", $apis.static($os.openRoot(__hooks + "/public").fs(), false))

// auth answers
routerAdd("POST", "/auth/{collection}/{id}", (e) => {
  const record = $app.findRecordById(e.request.pathValue("collection"), e.request.pathValue("id"))
  const q = e.request.url.query()
  const meta = q.has("meta") ? JSON.parse(q.get("meta")) : undefined
  const r = $apis.recordAuthResponse(e, record, q.get("method"), meta)
  console.log("after the auth answer:", r)
  return r
})
onRecordAuthRequest((e) => { console.log("auth request hook:", e.record.id, JSON.stringify(e.authMethod), JSON.stringify(e.meta), typeof e.meta, e.collection.name); return e.next() })

// enrich
routerAdd("GET", "/enrich/{id}", (e) => {
  const record = $app.findRecordById("posts", e.request.pathValue("id"))
  const r = $apis.enrichRecord(e, record, ...e.request.url.query().get("with").split(",").filter((x) => x))
  return e.json(200, { r, record })
})
routerAdd("GET", "/enrich-all", (e) => {
  const records = $app.findRecordsByFilter("posts", "", "id")
  $apis.enrichRecords(e, records, "author")
  return e.json(200, records)
})
routerAdd("GET", "/enrich-users", (e) => {
  const records = $app.findRecordsByFilter("users", "", "id")
  $apis.enrichRecords(e, records)
  return e.json(200, records.map((r) => r.publicExport().email))
})
routerAdd("GET", "/enrich-none", (e) => e.json(200, { r: $apis.enrichRecords(e, []) }))
onRecordEnrich((e) => { if (e.record.getString("title") === "bad") throw new BadRequestError("enrich refused"); return e.next() }, "posts")

// tags() and extra on events: seen by the later handlers of the same hook
onRecordValidate((e) => { e.extra = { from: "first" }; return e.next() }, "posts")
onRecordValidate((e) => { $app.store().set("event members", [e.tags(), e.extra, typeof e.tags]); return e.next() }, "posts")
onModelValidate((e) => { if (e.model.tableName() === "posts") $app.store().set("model members", [e.tags(), e.extra]); return e.next() })
onCollectionValidate((e) => { $app.store().set("collection members", [e.tags(), e.extra]); return e.next() })
onRecordViewRequest((e) => { e.extra = { seen: 1 }; $app.store().set("request members", [e.tags(), e.extra]); return e.next() }, "posts")
onRecordEnrich((e) => { $app.store().set("enrich members", [e.tags(), e.extra]); return e.next() }, "posts")

// hooks bound on $app itself
const bound = $app.onRecordCreate("posts")
const first = bound.bindFunc((e) => { e.record.set("trail", e.record.getString("trail") + "a"); return e.next() })
const second = $app.onRecordCreate("posts").bind({ id: "second", priority: -1, func: (e) => { e.record.set("trail", e.record.getString("trail") + "b"); return e.next() } })
$app.onRecordCreate("users").bindFunc((e) => { e.record.set("name", "not for posts"); return e.next() })
$app.onRecordCreate().bind({ id: "gone", func: (e) => { throw new Error("never") } })
$app.onRecordCreate().unbind("gone")
$app.onServe().bindFunc((e) => { $app.store().set("served", typeof e.router); return e.next() })
$app.onTerminate().bindFunc((e) => e.next())
$app.store().set("bound", [first.length, second, typeof bound.length(), bound.length() === $app.onRecordCreate().length(), typeof bound.trigger, typeof bound.unbindAll, bound.canTriggerOn(["posts"]), bound.canTriggerOn(["x"])])
`;

const cases = {
  hooks: `
    t("bound at load", () => $app.store().get("bound"))
    t("served", () => $app.store().get("served"))
    t("a saved record", () => { const r = new Record($app.findCollectionByNameOrId("posts"), { id: "hookedrec000001", title: "x" }); $app.save(r); const v = r.getString("trail"); $app.delete(r); return v })`,
  buffer: `
    t("typeof", () => [typeof Buffer, Buffer.poolSize, typeof require("buffer").Buffer, require("buffer").Buffer === Buffer])
    t("from a string", () => Buffer.from("héllo"))
    t("instanceof", () => { const b = Buffer.from("a"); return [b instanceof Buffer, b instanceof Uint8Array, Array.isArray(b), b.length, b.byteLength, b[0]] })
    t("only a property's attributes defined", () => {
      const c = $app.findCollectionByNameOrId("users"), body = e.requestInfo().body, define = (o, k, d) => { try { return Object.defineProperty(o, k, d) === o } catch (err) { return err instanceof TypeError } }
      body.list = ["a", "b"]; body.text = "text"
      return [define(c, "name", { enumerable: true }), c.name, define(c, "name", { value: "members" }), c.name, define(body, "text", { writable: true }), body.text, define(body.list, 1, { enumerable: true }), body.list, define(c.indexes, 0, { enumerable: true }), typeof c.indexes[0], define(body, "text", { get: () => 1 }), body.text]
    })
    t("isBuffer", () => [Buffer.from("a"), Buffer.alloc(0), Object.create(Buffer.prototype), new Proxy(Buffer.from("a"), {}), Buffer.prototype, new Uint8Array(2), new ArrayBuffer(2), {}, [], "a", 1, null, undefined].map((v) => Buffer.isBuffer(v)).concat(Buffer.isBuffer(), typeof Buffer.isBuffer))
    t("toString", () => ["utf8", "utf-8", "hex", "base64", "base64Url", undefined].map((c) => Buffer.from("hé?>~").toString(c)))
    t("toString of a part", () => [Buffer.from("hello").toString("utf8", 1, 3), Buffer.from("hello").toString("utf8", 3), Buffer.from("hello").toString("utf8", -2), Buffer.from("hello").toString("utf8", 1, 99), Buffer.from("hello").toString("utf8", 4, 1)])
    t("toString unknown", () => Buffer.from("a").toString("nope"))
    t("toString base64url", () => Buffer.from("a").toString("base64url"))
    t("from hex", () => [Buffer.from("616263", "hex").toString(), Buffer.from("6162zz63", "hex").toString(), Buffer.from("616", "hex").toString(), Buffer.from("61", "HEX").toString()])
    t("from base64", () => [Buffer.from("aGk=", "base64").toString(), Buffer.from("aGk", "base64").toString(), Buffer.from("aGk-_w", "base64").toString("hex"), Buffer.from("aGk-_w", "base64url").toString("hex"), Buffer.from("a G\\nk=", "base64").toString()])
    t("from an unknown encoding", () => Buffer.from("a", "nope"))
    t("from an array", () => Buffer.from([1, 256, -1, 2.7, "3", null]))
    t("from a typed array", () => Buffer.from(new Uint8Array([1, 2, 3])))
    t("from another typed array", () => Buffer.from(new Uint16Array([1, 300])))
    t("from a buffer copies", () => { const a = Buffer.from("ab"); const b = Buffer.from(a); b[0] = 0; return [a[0], b[0]] })
    t("from an ArrayBuffer shares", () => { const u = new Uint8Array([1, 2, 3, 4]); const b = Buffer.from(u.buffer, 1, 2); b[0] = 9; return [Array.from(u), b.length] })
    t("from an ArrayBuffer out of range", () => Buffer.from(new Uint8Array(2).buffer, 3))
    t("from a number", () => Buffer.from(5))
    t("from null", () => Buffer.from(null))
    t("from an object", () => Buffer.from({ length: 2, 0: 5, 1: 6 }))
    t("new Buffer", () => [new Buffer("ab").toString(), new Buffer([1]).length])
    t("alloc", () => [Buffer.alloc(3), Buffer.alloc(5, "ab"), Buffer.alloc(3, 7), Buffer.alloc(4, "6162", "hex")])
    t("alloc bad", () => Buffer.alloc("x"))
    t("alloc negative", () => Buffer.alloc(-1))
    t("concat", () => [Buffer.concat([Buffer.from("ab"), Buffer.from("cd")]).toString(), Buffer.concat([Buffer.from("ab"), Buffer.from("cd")], 3).toString(), Buffer.concat([Buffer.from("ab")], 4), Buffer.concat([]).length])
    t("concat bad", () => Buffer.concat("x"))
    t("concat bad item", () => Buffer.concat([1]))
    t("equals", () => [Buffer.from("a").equals(Buffer.from("a")), Buffer.from("a").equals(new Uint8Array([98]))])
    t("equals bad", () => Buffer.from("a").equals("a"))
    const n = Buffer.from([0x81, 0x02, 0x03, 0x84, 0x05, 0x06, 0x07, 0x88])
    for (const k of ["readBigInt64BE", "readBigInt64LE", "readBigUInt64BE", "readBigUInt64LE", "readDoubleBE", "readDoubleLE", "readFloatBE", "readFloatLE", "readInt8", "readInt16BE", "readInt16LE", "readInt32BE", "readInt32LE", "readUInt8", "readUint8", "readUInt16BE", "readUInt16LE", "readUInt32BE", "readUInt32LE", "readUint32LE"]) t(k, () => n[k]())
    for (const k of ["readIntBE", "readIntLE", "readUIntBE", "readUIntLE", "readUintLE"]) t(k, () => [n[k](0, 3), n[k](2, 6), n[k](1, 1)])
    t("read at an offset", () => [n.readInt8(3), n.readUInt16BE(2)])
    t("read past the end", () => n.readInt32BE(6))
    t("read at -1", () => n.readInt8(-1))
    t("read at a text", () => n.readInt8("1"))
    t("readIntBE without a length", () => n.readIntBE(0))
    t("readIntBE of 7", () => n.readIntBE(0, 7))
    const w = (fn) => { const b = Buffer.alloc(8); const r = fn(b); return [r, b.toString("hex")] }
    t("write", () => [w((b) => b.write("héy")), w((b) => b.write("abc", 2)), w((b) => b.write("abcdef", 1, 2)), w((b) => b.write("6162", 0, 2, "hex")), w((b) => b.write("6162", 1, 1, "hex")), w((b) => b.write("0123456789")), w((b) => b.write("aGk=", 0, undefined, "base64"))])
    t("write with an encoding as offset", () => w((b) => b.write("6162", "hex")))
    t("write a number", () => w((b) => b.write(5)))
    for (const [k, v] of [["writeInt8", -5], ["writeInt16BE", -300], ["writeInt16LE", 300], ["writeInt32BE", -70000], ["writeInt32LE", 70000], ["writeUInt8", 200], ["writeUInt16BE", 60000], ["writeUInt16LE", 60000], ["writeUInt32BE", 4000000000], ["writeUInt32LE", 4000000000], ["writeDoubleBE", 1.5], ["writeDoubleLE", -2.25], ["writeFloatBE", 0.1], ["writeFloatLE", 3.5]]) t(k, () => [w((b) => b[k](v)), w((b) => b[k](v, 0))])
    for (const [k, v] of [["writeBigInt64BE", -5n], ["writeBigInt64LE", 5n], ["writeBigUInt64BE", 2n ** 64n - 1n], ["writeBigUInt64LE", 7n]]) t(k, () => w((b) => b[k](v)))
    for (const [k, v] of [["writeIntBE", -70000], ["writeIntLE", -70000], ["writeUIntBE", 70000], ["writeUIntLE", 70000]]) t(k, () => w((b) => b[k](v, 1, 3)))
    t("write out of range", () => w((b) => b.writeInt8(200)))
    t("writeUInt16BE out of range", () => w((b) => b.writeUInt16BE(-1)))
    t("writeInt32BE out of range", () => w((b) => b.writeInt32BE(3e9)))
    t("writeIntBE out of range", () => w((b) => b.writeIntBE(40000, 0, 2)))
    t("write past the end", () => w((b) => b.writeInt32BE(1, 6)))
    t("typed array methods", () => { const b = Buffer.from("hello"); return [b.subarray(1, 3) instanceof Buffer, b.subarray(1, 3).toString(), b.indexOf(108), b.includes(104), Array.from(b).length] })
    t("as Go bytes", () => [toString(Buffer.from("hi")), $security.sha256(toString(Buffer.from("a"))).slice(0, 8)])
    t("String()", () => String(Buffer.from("hi")))`,
  logger: `
    const l = $app.logger(), ctx = new Context()
    t("lengths", () => ["log", "logAttrs", "enabled", "handler", "debugContext", "infoContext", "warnContext", "errorContext"].map((k) => typeof l[k] + "/" + l[k].length))
    t("log", () => l.log(ctx, 4, "extras log", "a", 1))
    t("logAttrs", () => l.logAttrs(ctx, 8, "extras attrs"))
    t("infoContext", () => l.infoContext(ctx, "extras info", "k", "v"))
    t("warnContext", () => l.warnContext(null, "extras warn", "k", "v"))
    t("errorContext", () => l.errorContext(ctx, "extras error"))
    t("debugContext", () => l.debugContext(ctx, "extras debug"))
    t("enabled", () => [l.enabled(ctx, 0), l.enabled(ctx, -4), l.enabled(ctx, 8)])
    t("handler", () => typeof l.handler())
    t("with a group", () => l.withGroup("g").with("b", 2).infoContext(ctx, "extras group", "c", 3))`,
  loggerRows: `
    const rows = arrayOf(new DynamicModel({ message: "", level: 0, data: {} }))
    $app.logQuery().andWhere($dbx.exp("message LIKE 'extras %'")).andSelect("message", "level", "data").orderBy("message").all(rows)
    t("rows", () => rows.map((r) => [r.message, r.level, String(r.data)]))`,
  fields: `
    const posts = $app.findCollectionByNameOrId("posts")
    const p = $app.findRecordById("posts", "postrec00000001")
    const f = (n) => posts.fields.getByName(n)
    const all = posts.fields.map((x) => x.name)
    t("lengths", () => all.map((n) => n + ": " + ["columnType", "prepareValue", "validateValue", "validateSettings", "calculateMaxBodySize", "findSetter", "findGetter", "intercept", "driverValue", "isMultiple", "validatePlainValue"].map((k) => typeof f(n)[k] === "function" ? f(n)[k].length : "-").join(" ")))
    t("columnType", () => all.map((n) => n + " " + f(n).columnType($app)))
    t("prepareValue", () => [f("title").prepareValue(p, 5), f("n").prepareValue(p, "7.5"), f("on").prepareValue(p, "true"), f("tags").prepareValue(p, "a"), f("author").prepareValue(p, ["x", "y"]), String(f("meta").prepareValue(p, { a: 1 })), f("at").prepareValue(p, "2024-01-02").string()])
    t("driverValue", () => [f("title").driverValue ? f("title").driverValue(p) : "none", f("tags").driverValue(p), String(f("fans").driverValue(p))])
    t("validateValue ok", () => all.filter((n) => n !== "docs").map((n) => { try { return f(n).validateValue($app, p) === undefined ? "ok" : "value" } catch (err) { return n + ": " + String(err) } }))
    t("validateValue bad", () => { const r = new Record(posts, { title: "", tags: ["zz"], site: "nope" }); return ["title", "tags", "site"].map((n) => { try { return f(n).validateValue($app, r) } catch (err) { return String(err) } }) })
    t("validateSettings ok", () => f("title").validateSettings($app, posts))
    t("validateSettings bad", () => new SelectField({ name: "s", values: [], maxSelect: 5 }).validateSettings($app, posts))
    t("validateSettings a bad pattern", () => new TextField({ name: "s", pattern: "(" }).validateSettings($app, posts))
    t("calculateMaxBodySize", () => [f("meta").calculateMaxBodySize(), f("docs").calculateMaxBodySize(), f("body").calculateMaxBodySize()])
    t("findSetter", () => [typeof f("tags").findSetter("tags+"), f("tags").findSetter("nope"), typeof f("n").findSetter("n")])
    t("a setter", () => { const r = $app.findRecordById("posts", "postrec00000001"); f("tags").findSetter("tags+")(r, "c"); return r.get("tags") })
    t("findGetter", () => [typeof f("docs").findGetter("docs:unsaved"), f("docs").findGetter("nope")])
    t("isMultiple", () => ["tags", "author", "docs"].map((n) => f(n).isMultiple()))`,
  models: `
    const posts = $app.findCollectionByNameOrId("posts")
    t("integrityChecks", () => posts.integrityChecks(false))
    t("a save without checks", () => { const c = $app.findCollectionByNameOrId("posts"); c.integrityChecks(false); c.listRule = "nope = 1"; try { $app.save(c) } catch (err) { return "threw " + String(err).slice(0, 40) } const r = $app.findCollectionByNameOrId("posts").listRule; c.listRule = ""; $app.save(c); return r })
    t("dbExport", () => { const d = posts.dbExport($app); return [Object.keys(d).sort(), d.name, d.type, d.system] })
    t("postScan", () => { const c = new Collection({ name: "x", type: "base" }); const a = c.isNew(); c.postScan(); return [a, c.isNew()] })
    t("postScan without an id", () => { const c = new Collection(); c.id = ""; c.postScan() })
    const s = $app.settings()
    t("settings", () => [s.pk ? s.pk() : "none", s.lastSavedPK(), s.isNew(), s.tableName()])
    t("settings postScan", () => s.postScan())
    t("settings dbExport", () => Object.keys(s.dbExport($app)).sort())
    t("a template", () => { const x = $app.findCollectionByNameOrId("users").verificationTemplate; const r = x.resolve({ "{APP_NAME}": "My app" }); return [Array.isArray(r) ? r.length : typeof r, String(r[0] ?? r).slice(0, 40)] })
    t("drySubmit", () => { const form = new RecordUpsertForm($app, new Record(posts)); form.load({ title: "dry" }); const seen = []; const r = form.drySubmit((txApp, drv) => { seen.push(typeof txApp.save, drv.isNew(), txApp.countRecords("posts")) }); return [r === undefined, seen, $app.countRecords("posts")] })
    t("drySubmit bad", () => { const form = new RecordUpsertForm($app, new Record(posts)); form.load({ title: "dry", site: "nope" }); form.drySubmit(null) })`,
  queries: `
    const over = new TimeoutContext(60); over.cancel()
    const live = new Context(null, "k", "v")
    t("select withContext", () => { const ids = arrayOf(""); $app.db().select("id").from("posts").orderBy("id").withContext(live).column(ids); return ids })
    t("select over", () => { const ids = arrayOf(""); $app.db().select("id").from("posts").withContext(over).column(ids); return ids })
    t("select context", () => [$app.db().select("id").from("posts").withContext(live).context().value("k"), typeof $app.db().select("id").from("posts").context()])
    t("query withContext", () => { const ids = arrayOf(""); $app.db().newQuery("SELECT id FROM posts ORDER BY id").withContext(live).column(ids); return ids.length })
    t("query over", () => $app.db().newQuery("SELECT 1").withContext(over).execute())
    t("query context", () => [$app.db().newQuery("SELECT 1").withContext(live).context().value("k"), typeof $app.db().newQuery("SELECT 1").context()])
    t("lastError", () => { const q = $app.db().newQuery("SELECT 1"); return q.lastError })
    t("info", () => { const i = $app.db().select("id").distinct(true).from("posts").where($dbx.exp("n > 1")).orderBy("id").limit(3).offset(1).info(); return [i.selects, i.distinct, i.from, i.orderBy, i.limit, i.offset, typeof i.where] })`,
  members: `
    const st = $app.store(), bytes = (v) => toString(v)
    t("store getOk", () => { st.set("m1", 5); return [st.getOk("m1"), st.getOk("nope")] })
    t("store getOrSet", () => { let calls = 0; const a = st.getOrSet("m2", () => { calls++; return { v: 1 } }); const b = st.getOrSet("m2", () => { calls++; return 2 }); return [a, b, calls] })
    t("store getOrSet throws", () => st.getOrSet("m3", () => { throw new Error("no value") }))
    t("store after the throw", () => [st.has("m3"), st.has("m1")])
    t("store setFunc", () => { st.setFunc("m4", (old) => [old === null, old === undefined]); st.setFunc("m1", (old) => old + 1); return [st.get("m4"), st.get("m1")] })
    t("store setIfLessThanLimit", () => [st.setIfLessThanLimit("m5", 1, 1), st.has("m5"), st.setIfLessThanLimit("m1", 9, 1), st.get("m1"), st.setIfLessThanLimit("m6", 1, 100000)])
    t("store keys", () => { const k = st.keys(); return [Array.isArray(k), k.includes("m1"), k.length === st.length()] })
    t("store lengths", () => ["getOk", "getOrSet", "setFunc", "setIfLessThanLimit", "keys", "reset", "marshalJSON", "unmarshalJSON"].map((k) => typeof st[k] + "/" + st[k].length))
    const rec = $app.findRecordById("posts", "postrec00000001"), posts = rec.collection()
    t("record getInt64", () => [rec.getInt64("n"), rec.getInt64("title"), rec.getInt64("nope")])
    t("record getUploadedFiles", () => rec.getUploadedFiles("docs"))
    t("record ignoreUnchangedFields", () => rec.ignoreUnchangedFields(true) === rec || typeof rec.ignoreUnchangedFields(false))
    t("a save of the changed fields only", () => {
      const a = $app.findRecordById("posts", "postrec00000001"), b = $app.findRecordById("posts", "postrec00000001"), was = [a.get("title"), a.get("body")]
      b.set("body", "from b"); $app.save(b)
      a.ignoreUnchangedFields(true).set("title", "from a"); $app.save(a)
      const c = $app.findRecordById("posts", "postrec00000001"), out = [c.get("title"), c.get("body")]
      c.set("title", was[0]); c.set("body", was[1]); $app.save(c)
      return out
    })
    t("record marshalJSON", () => { const v = rec.marshalJSON(); return [Array.isArray(v), JSON.parse(bytes(v)).title] })
    t("record unmarshalJSON", () => { const r = new Record(posts); r.unmarshalJSON(toBytes('{"title":"un","n":"4"}')); return [r.get("title"), r.get("n")] })
    t("record unmarshalJSON of a string", () => { const r = new Record(posts); r.unmarshalJSON('{"title":"un"}'); return r.get("title") })
    t("record unmarshalJSON bad", () => new Record(posts).unmarshalJSON(toBytes("nope")))
    t("collection string", () => JSON.parse(posts.string()).name)
    t("collection marshalJSON", () => JSON.parse(bytes(posts.marshalJSON())).name)
    t("collection unmarshalJSON", () => { const c = new Collection(); c.unmarshalJSON(toBytes('{"name":"zz","type":"auth"}')); return [c.name, c.type, c.isAuth()] })
    t("fields string", () => JSON.parse(posts.fields.string()).length === posts.fields.length)
    t("fields marshalJSON", () => JSON.parse(bytes(posts.fields.marshalJSON()))[0].name)
    t("fields value", () => { const v = posts.fields.value(); return [typeof v, JSON.parse(String(v))[0].name] })
    t("fields scan", () => { const l = new FieldsList(); l.scan('[{"name":"a","type":"text"}]'); return l.string().includes('"name":"a"') })
    t("fields unmarshalJSON", () => { const l = new FieldsList(); l.unmarshalJSON(toBytes('[{"name":"a","type":"bool"}]')); return l.fieldNames() })
    const s = $app.settings()
    t("settings clone", () => { const c = s.clone(); c.meta.appName = "cloned"; return [c.meta.appName, s.meta.appName !== "cloned", c.isNew()] })
    t("settings merge", () => { const c = s.clone(), o = s.clone(); o.meta.appName = "merged"; c.merge(o); return c.meta.appName })
    t("settings string", () => { const j = JSON.parse(s.string()); return Object.keys(j).sort() })
    t("settings marshalJSON", () => JSON.parse(bytes(s.marshalJSON())).meta.appName === s.meta.appName)
    t("validate ok", () => ["meta", "logs", "batch", "backups", "s3", "trustedProxy", "rateLimits"].map((k) => s[k].validate() === undefined || String(s[k].validate())))
    t("validate bad meta", () => { const c = s.clone(); c.meta.appName = ""; c.meta.appURL = "nope"; c.meta.validate() })
    t("validate bad smtp", () => { const c = s.clone(); c.smtp.enabled = true; c.smtp.host = ""; c.smtp.port = 0; c.smtp.validate() })
    t("validate bad backups", () => { const c = s.clone(); c.backups.cron = "nope"; c.backups.validate() })
    t("a rate limit rule", () => { const c = s.clone(); c.rateLimits.rules = [{ label: "/a", maxRequests: 5, duration: 10 }]; const r = c.rateLimits.rules[0]; return [r.durationTime().seconds(), r.string(), r.validate() === undefined, c.rateLimits.findRateLimitRule(["/x", "/a"])] })
    t("a bad rate limit rule", () => { const c = s.clone(); c.rateLimits.rules = [{ label: "", maxRequests: 0, duration: 0 }]; c.rateLimits.rules[0].validate() })
    t("no such rate limit rule", () => s.clone().rateLimits.findRateLimitRule(["/none"]))
    const users = $app.findCollectionByNameOrId("users")
    t("auth options", () => [users.otp.durationTime().seconds(), users.mfa.durationTime().seconds(), users.authToken.durationTime().seconds()])
    t("auth options validate", () => ["otp", "mfa", "authToken", "authAlert", "passwordAuth", "oauth2", "verificationTemplate"].map((k) => { try { return users[k].validate() === undefined } catch (err) { return String(err) } }))
    t("auth options validate bad", () => { const c = new Collection({ type: "auth", name: "q" }); c.authToken.duration = 1; c.authToken.validate() })
    const d = new DateTime("2024-01-02 03:04:05.678Z")
    t("DateTime", () => { return [d.value(), bytes(d.marshalJSON())] })
    t("GeoPoint", () => { const c = new Collection({ type: "base", name: "geo", fields: [{ name: "p", type: "geoPoint" }] }), r = new Record(c, { p: { lon: 1.5, lat: -2 } }); const g = r.get("p"); return [g.asMap(), g.string(), String(g.value()), g.lon, r.getGeoPoint("p").lat] })
    t("JSONRaw", () => { const j = $app.findRecordById("posts", "postrec00000001"); j.set("meta", { a: [1] }); const v = j.get("meta"); return [v.string(), String(v.value()), bytes(v.marshalJSON())] })
    const u = e.request.url
    t("url joinPath", () => u.joinPath("a", "../b").string().replace(/^.*?\\/types/, ""))
    t("url clone", () => { const c = u.clone(); c.path = "/other"; return [c.path, u.path] })
    t("url parse", () => [u.parse("../x?y=1").string(), u.parse("https://example.test/a").string()])
    t("url parse bad", () => u.parse("http://[::1"))
    t("url resolveReference", () => u.resolveReference(u.parse("/z")).string())
    t("url marshalBinary", () => bytes(u.marshalBinary()))
    t("values clone", () => { const q = u.query(); q.set("a", "1"); const c = q.clone(); c.set("a", "2"); return [q.get("a"), c.get("a")] })
    t("request fields", () => [e.request.close, e.request.trailer, e.request.transferEncoding, e.request.tls, e.request.response, typeof e.request.getBody])
    t("request withContext", () => { const r = e.request.withContext(new Context(null, "k", "v")); return [r.context().value("k"), r.method, r.url.path === e.request.url.path] })
    t("request clone", () => { const r = e.request.clone(new Context(null, "k", "v")); r.header.set("x-cloned", "1"); return [r.context().value("k"), r.header.get("x-cloned"), e.request.header.get("x-cloned")] })
    t("e.extra", () => { const before = e.extra; e.extra = { a: 1 }; return [before, e.extra] })
    t("handler func", () => [typeof $apis.requireAuth().func, typeof new Middleware((x) => x.next()).func])
    t("api error is", () => { const a = new BadRequestError("x"); return [a.is(a), a.is(new BadRequestError("x")), a.is(new NotFoundError("y"))] })
    t("validation error", () => { const v = new ValidationError("code", "text {{.a}}"); return [v.setMessage("other {{.a}}").error(), v.setParams({ a: 5 }).error(), v.error()] })
    t("cron job marshalJSON", () => { const j = $app.cron().jobs().find((x) => x.id() === "__pbLogsCleanup__"); return bytes(j.marshalJSON()) })
    t("model query context", () => [$app.db().model(rec).withContext(new Context(null, "k", "v")).context().value("k"), typeof $app.db().model(rec).context()])
    t("event members", () => { $app.save($app.findRecordById("posts", "postrec00000001")); $app.save($app.findCollectionByNameOrId("posts")); return ["event members", "model members", "collection members", "request members", "enrich members"].map((k) => $app.store().get(k)) })
    t("url changed", () => { const was = u.path; u.path = "/changed"; const out = [e.request.url.path, e.request.url.string()]; u.path = was; return out })
    t("url user", () => { const x = u.parse("https://an%40n:p%3Aw@example.test:8080/a"); return [x.user.username(), x.user.password(), x.user.string(), x.host, x.hostname(), x.port(), x.isAbs(), x.redacted(), u.user] })`,
  request: `
    t("context", () => [typeof e.request.context(), e.request.context().err()])
    t("header clone", () => { const h = e.request.header.clone(); h.set("x-new", "1"); return [h.get("x-new"), e.request.header.get("x-new")] })`,
};

// ---- the console commands ----
const commands = String.raw`
const suffix = "!"
$app.rootCmd.addCommand(new Command({
  use: "hello [name]", short: "Says hello", long: "Says hello to everyone given.", example: "  hello ann", aliases: ["hi"],
  run: (cmd, args) => { console.log("hello", args.join("+") + suffix, args.length, cmd.name(), cmd.calledAs(), cmd.use) },
}))
const count = new Command({ use: "count", short: "Counts", run: (cmd, args) => {
  const f = cmd.flags()
  console.log("count", f.getString("name"), f.getInt("times"), f.getBool("loud"), JSON.stringify(f.getStringSlice("tag")), f.changed("name"), args.join(","), f.nArg(), $app.countRecords("users"))
} })
count.flags().string("name", "none", "the name to count")
count.flags().intP("times", "n", 3, "how many times")
count.flags().bool("loud", false, "loudly")
count.flags().stringSlice("tag", [], "some tags")
$app.rootCmd.addCommand(count)
const sub = new Command({ use: "sub", short: "Has commands", persistentPreRun: (cmd, args) => { console.log("pre", cmd.commandPath().split(" ").slice(1).join(" "), args.length) } })
sub.persistentFlags().bool("deep", false, "for all below")
sub.addCommand(
  new Command({ use: "one", short: "The first", preRun: () => { console.log("preRun") }, run: (cmd) => { console.log("one", cmd.flags().getBool("deep"), cmd.parent().name()) }, postRun: () => { console.log("postRun") } }),
  new Command({ use: "two", hidden: true, run: () => { console.log("two") } }),
)
$app.rootCmd.addCommand(sub)
$app.rootCmd.addCommand(new Command({ use: "fails", runE: (cmd, args) => { throw new BadRequestError("it failed") } }))
$app.rootCmd.addCommand(new Command({ use: "throws", run: (cmd, args) => { throw new Error("plain error") } }))
$app.rootCmd.addCommand(new Command({ use: "returns", runE: (cmd, args) => new ApiError(400, "returned", null) }))
$app.rootCmd.addCommand(new Command({ use: "quiet", silenceUsage: true, runE: (cmd, args) => { throw new BadRequestError("quietly") } }))
const req = new Command({ use: "req", run: (cmd) => { console.log("req", cmd.flags().getString("x")) } })
req.flags().string("x", "", "needed")
req.markFlagRequired("x")
$app.rootCmd.addCommand(req)
$app.rootCmd.addCommand(new Command({ use: "old", deprecated: "use hello", run: () => { console.log("old ran") } }))
$app.rootCmd.addCommand(new Command({ use: "check", args: (cmd, args) => { if (args.length !== 1) throw new Error("one argument, please") }, run: (cmd, args) => { console.log("checked", args[0]) } }))
$app.rootCmd.addCommand(new Command({ use: "versioned", version: "1.2.3", run: () => { console.log("ran") } }))
$app.rootCmd.addCommand(new Command({ use: "raw", disableFlagParsing: true, run: (cmd, args) => { console.log("raw", args.join(" ")) } }))
$app.rootCmd.addCommand(new Command({ use: "info", run: (cmd, args) => { console.log($app.rootCmd.commands().map((c) => c.name()).filter((n) => n && n !== "update").sort().join(","), cmd.root() !== null, cmd.hasParent(), cmd.runnable(), cmd.hasSubCommands(), cmd.useLine().split(" ").slice(1).join(" "), $app.isBootstrapped(), typeof cmd.help) } }))
`;

const commandLines = [
  [], ['hello'], ['hello', 'ann', 'bob'], ['hi', 'x'], ['hello', '--help'], ['helo'], ['count'], ['count', '--name=x', '-n', '5', '--loud', '--tag=a,b', '--tag', 'c', 'rest', 'more'],
  ['count', '--bad'], ['count', '-n', 'x'], ['count', '--help'], ['sub'], ['sub', 'one', '--deep', 'z'], ['sub', 'two'], ['sub', '--help'], ['sub', 'three'], ['fails'], ['throws'], ['returns'], ['quiet'],
  ['req'], ['req', '--x=1'], ['old'], ['check'], ['check', 'a'], ['versioned', '--version'], ['versioned', '-v'], ['raw', '--a', 'b', '--help'], ['info'],
];

// A raw GET, the body unpacked when it is gzip (fetch would hide the headers).
const rawGet = (url, headers = {}) => new Promise((resolve, reject) => {
  const req = request(url, { headers }, (res) => {
    const chunks = [];
    res.on('data', (c) => chunks.push(c));
    res.on('end', () => {
      let body = Buffer.concat(chunks);
      if (res.headers['content-encoding'] === 'gzip') body = gunzipSync(body);
      const h = ['content-type', 'content-encoding', 'vary', 'location', 'content-range'].filter((k) => res.headers[k]).map((k) => `${k}=${res.headers[k]}`);
      if (res.headers['content-encoding'] !== 'gzip') h.push(`length=${res.headers['content-length'] ?? res.headers['transfer-encoding'] ?? 'none'}`);
      const text = body.toString();
      resolve(`${res.statusCode} [${h.join('; ')}] ${text.length > 400 ? `${text.length} bytes ${JSON.stringify(text.slice(0, 40))}` : JSON.stringify(text)}`);
    });
  });
  req.on('error', reject);
  req.end();
});

const dir = mkdtempSync(join(tmpdir(), `extras-${kind}-`));
try {
  // ---- the server groups ----
  const serverGroups = ['gzip', 'static', 'auth', 'enrich', ...Object.keys(cases)];
  if (serverGroups.some(wanted)) {
    const hooksDir = join(dir, 'hooks');
    mkdirSync(join(hooksDir, 'public', 'sub'), { recursive: true });
    writeFileSync(join(hooksDir, 'extras.pb.js'), hooks);
    writeFileSync(join(hooksDir, 'public', 'a.txt'), 'a text file\n'.repeat(20));
    writeFileSync(join(hooksDir, 'public', 'index.html'), '<h1>root</h1>');
    writeFileSync(join(hooksDir, 'public', 'sub', 'index.html'), '<h1>sub</h1>');
    const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooksDir}`], env: { TZ: 'UTC' } });
    const mask = (s) => s.replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<jwt>').replace(/20(2[5-9]|3\d)-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>')
      .replace(/"mfaId":"\w{15}"/g, '"mfaId":"<id>"').replace(/_[a-z0-9]{10}\.txt/g, '_<id>.txt');
    const out = (s) => console.log(mask(s));
    // Go's maps have no order: an answer's JSON is shown with sorted keys
    const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v;
    const canon = (text) => { try { return JSON.stringify(sorted(JSON.parse(text))); } catch { return text; } };
    try {
      const su = new PocketBase(server.url);
      await su.collection('_superusers').authWithPassword(server.email, server.password);
      const users = await su.collections.getOne('users');
      const mk = (id, name) => su.collection('users').create({ id, email: `${name}@x.com`, name, password: '12345678', passwordConfirm: '12345678', emailVisibility: name === 'bob' });
      await mk('userrec00000001', 'ann'); await mk('userrec00000002', 'bob');
      await su.collections.create({ id: 'postscoll000001', name: 'posts', type: 'base', listRule: '', viewRule: '', fields: [
        { name: 'title', type: 'text' }, { name: 'n', type: 'number' }, { name: 'author', type: 'relation', collectionId: users.id, maxSelect: 1 },
        { name: 'fans', type: 'relation', collectionId: users.id, maxSelect: 5 }, { name: 'tags', type: 'select', maxSelect: 3, values: ['a', 'b', 'c'] },
        { name: 'meta', type: 'json' }, { name: 'on', type: 'bool' }, { name: 'at', type: 'date' }, { name: 'docs', type: 'file', maxSelect: 3 },
        { name: 'site', type: 'url' }, { name: 'body', type: 'editor' }, { name: 'trail', type: 'text' }, { name: 'secret', type: 'text', hidden: true } ] });
      const post = (id, d) => su.collection('posts').create({ id, ...d });
      await post('postrec00000001', { title: 'one', n: 1, author: 'userrec00000001', fans: ['userrec00000001', 'userrec00000002'], tags: ['a', 'b'], secret: 's' });
      await post('postrec00000002', { title: 'two', n: 2, author: 'userrec00000002' });
      const token = su.authStore.token;
      const ann = new PocketBase(server.url);
      await ann.collection('users').authWithPassword('ann@x.com', '12345678');

      if (wanted('gzip')) {
        const gz = { 'accept-encoding': 'gzip' };
        for (const p of ['json', 'small', 'none', 'redirect', 'error', 'type', 'status', 'flush', 'file', 'id']) out(`gzip / ${p}: ${await rawGet(server.url + '/gz/' + p, gz)}`);
        for (const p of ['json', 'small', 'type', 'file']) out(`gzip / ${p} not asked for: ${await rawGet(server.url + '/gz/' + p)}`);
        out(`gzip / a list of encodings: ${await rawGet(server.url + '/gz/small', { 'accept-encoding': 'deflate, gzip;q=0.5, br' })}`);
        out(`gzip / a file's range: ${await rawGet(server.url + '/gz/file', { ...gz, range: 'bytes=0-5' })}`);
      }
      if (wanted('static'))
        for (const base of ['st', 'sti', 'str'])
          for (const p of ['', '/', '/a.txt', '/index.html', '/sub', '/sub/', '/nope', '/sub/nope.txt', '/../extras.pb.js', '/%2e%2e/extras.pb.js', '/a.txt/'])
            out(`static / ${base}${p}: ${await rawGet(server.url + '/' + base + p)}`);
      if (wanted('auth')) {
        const answer = async (label, path, headers = {}) => {
          const mark = server.stdout().length;
          const res = await fetch(server.url + path, { method: 'POST', headers });
          const text = await res.text();
          await new Promise((r) => setTimeout(r, 60));
          const printed = server.stdout().slice(mark).split('\n').map((l) => l.replace(/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /, '').trim()).filter((l) => l);
          out(`auth / ${label}: ${res.status} ${canon(text)} ${JSON.stringify(printed)}`);
        };
        await answer('a user', '/auth/users/userrec00000001?method=custom');
        await answer('no method', '/auth/users/userrec00000001');
        await answer('meta', '/auth/users/userrec00000001?method=custom&meta=' + encodeURIComponent('{"a":[1,"x"]}'));
        await answer('meta null', '/auth/users/userrec00000001?meta=null');
        await answer('meta text', '/auth/users/userrec00000001?meta=%22t%22');
        await answer('fields', '/auth/users/userrec00000001?fields=token,record.id');
        await answer('a base record', '/auth/posts/postrec00000001');
        await su.collections.update('users', { authRule: 'emailVisibility = true' });
        await answer('the auth rule refuses', '/auth/users/userrec00000001');
        await answer('the auth rule allows', '/auth/users/userrec00000002');
        await su.collections.update('users', { authRule: '', mfa: { enabled: true, duration: 600, rule: '' }, otp: { enabled: true } });
        await answer('mfa', '/auth/users/userrec00000001?method=password');
        await answer('mfa without a method', '/auth/users/userrec00000001');
        await su.collections.update('users', { mfa: { enabled: false } });
      }
      if (wanted('enrich')) {
        const get = async (label, path, t) => { const res = await fetch(server.url + path, { headers: t ? { authorization: t } : {} }); out(`enrich / ${label}: ${res.status} ${canon(await res.text())}`); };
        // the auth options changed above, so whether the first session still works is compared too
        await get('the first session', '/enrich-users', ann.authStore.token);
        ann.authStore.clear();
        await ann.collection('users').authWithPassword('ann@x.com', '12345678');
        await get('a guest', '/enrich/postrec00000001');
        await get('with a relation', '/enrich/postrec00000001?with=author');
        await get('with a relation and ?expand', '/enrich/postrec00000001?with=author&expand=fans');
        await get('as a user', '/enrich/postrec00000001?with=author,fans', ann.authStore.token);
        await get('as a superuser', '/enrich/postrec00000001?with=author', token);
        await get('an unknown relation', '/enrich/postrec00000001?with=nope');
        await get('a list', '/enrich-all');
        await get('emails for a guest', '/enrich-users');
        await get('emails for a user', '/enrich-users', ann.authStore.token);
        await get('emails for a superuser', '/enrich-users', token);
        await get('an empty list', '/enrich-none');
        await su.collection('posts').update('postrec00000002', { title: 'bad' }).catch(() => {});
        await get('a hook that refuses', '/enrich/postrec00000002');
        await get('a list with it', '/enrich-all');
      }
      if (wanted('members')) {
        await fetch(server.url + '/api/collections/posts/records/postrec00000001'); // fires the request and enrich hooks
        out(`members / a message as SSE: ${await rawGet(server.url + '/sse-message')}`);
      }
      for (const name of Object.keys(cases)) {
        if (!wanted(name)) continue;
        if (name === 'loggerRows') await logsStored(server.url, token);
        const res = await fetch(server.url + '/run', { method: 'POST', headers: { 'content-type': 'application/json', authorization: token }, body: JSON.stringify({ code: cases[name] }), signal: AbortSignal.timeout(120_000) });
        const text = await res.text();
        let body;
        try { body = JSON.parse(text); } catch { /* shown as it is */ }
        if (!body?.out) out(`${name}: ${res.status} ${text}`);
        else for (const line of body.out) out(`${name} / ${line}`);
      }
    } finally {
      await server.stop();
    }
  }

  // ---- the console commands: the program runs once per line ----
  if (wanted('commands')) {
    const hooksDir = join(dir, 'cmd-hooks');
    mkdirSync(hooksDir);
    writeFileSync(join(hooksDir, 'cmd.pb.js'), commands);
    const exe = exePath(kind), data = join(dir, 'cmd-data');
    const name = basename(exe).replace(/\.exe$/, '');
    for (const line of commandLines) {
      const r = spawnSync(exe, [`--dir=${data}`, `--hooksDir=${hooksDir}`, ...line], { encoding: 'utf8', timeout: 15_000, env: { ...process.env, NO_COLOR: '1' } });
      const clean = (s) => s.replaceAll('\r\n', '\n').replaceAll(`${name}.exe`, '<exe>').replaceAll(name, '<exe>').replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d /g, '').replaceAll(dir, '<dir>')
        // the root's own help differs by design (its texts)
        .replace(/\n\nGlobal Flags:\n[\s\S]*?(?=\n\n|\n$|$)/g, '\n\n<global flags>')
        // where a script's error happened: the engines count columns differently, and an API error has no position here
        .replace(/ at (\S+ \()?[^\s()]*pb\.js:(\d+):\d+(\(\d+\))?\)?/g, '').split('\ngoroutine ')[0].replace(/^(\[SafeWrap\].*)\n$/, '$1');
      const text = line.length === 0 ? clean(r.stdout).split('\n').filter((l) => /^ {2}(hello|count|sub|fails|old|check|info|two)\b/.test(l)).join('\n') : clean(r.stdout);
      console.log(`commands / ${JSON.stringify(line.join(' '))}: ${r.status} ${JSON.stringify(text)} ${JSON.stringify(clean(r.stderr))}`);
    }
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
