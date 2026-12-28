// The rest of $app and of core.Record in JS hooks (B9 phase 2 step 4, part 10): counting and finding records with
// expressions and filter functions, tokens, expands with their own fetch function, access checks with new RequestInfo(),
// the MFA, OTP, sign-in origin and external auth finders and clean-ups, logs, the auxiliary database, table and view
// helpers, collection references and imports, settings, contexts, the cron scheduler with new Timezone(), realtime
// clients with new SubscriptionMessage() (a real SSE client reads what the script sends), backups, and an app without
// hooks. One line per value; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/app-js-probe.mjs pb > pb.txt
//   node tests/probe/app-js-probe.mjs sb > sb.txt
//
// Set ZONEINFO to Go's lib/time/zoneinfo.zip to compare the time zones on Windows, where Go has no zone data of its own
// (without it every new Timezone() is UTC there, in both).
//
// Masked: dates of the run (<date>), random ids (<id>), the SSE client's id (<client>).
//
// Known differences (2 lines): a list inside a request body keeps what a script appends to it, where goja appends to
// a copy of Go's slice ("a nested list grows"); and syncRecordTableSchema() gives a table for a collection made without
// an id field its id column.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const only = process.argv[3];

const hooks = String.raw`
routerAdd("POST", "/app", (e) => {
  const info = e.requestInfo().body
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return JSON.stringify(v)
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
    new Function("t", "show", "X", "e", info.code)(t, show, info.x, e)
  } catch (err) {
    out.push("case failed: " + String(err))
  }
  return e.json(200, { out })
}, $apis.requireSuperuserAuth())

// what the hooks saw, for "without hooks"
onRecordCreate((e) => {
  $app.store().set("seen", ($app.store().get("seen") || "") + "create " + e.record.id + ";")
  $app.store().set("context", [typeof e.context, e.app.isTransactional()])
  // a function given in a handler runs once the transaction of the script that saved the record ends
  if (e.app.isTransactional()) e.app.txInfo().onComplete((err) => { $app.store().set("late", "late " + String(err).split("\n")[0]) })
  return e.next()
}, "posts")
onRecordEnrich((e) => {
  const info = e.requestInfo
  info.body.seen = 1
  e.record.withCustomData(true)
  e.record.set("info", [info.context, info.method, typeof info.auth, info.hasSuperuserAuth(), e.requestInfo.body.seen, info.query.q])
  return e.next()
}, "comments")
onRealtimeMessageSend((e) => {
  if (e.message.name === "from-hook") {
    e.message.data = JSON.stringify({ client: typeof e.client.id(), auth: !!e.client.get("auth")?.id, was: String.fromCharCode(...e.message.data) })
  }
  return e.next()
})
`;

const cases = {
  setup: `
    const users = $app.findCollectionByNameOrId("users")
    const mk = (id, name) => { const r = new Record(users, { id, email: name + "@x.com", name, password: "12345678", verified: true }); $app.save(r); return r }
    mk("userrec00000001", "ann"); mk("userrec00000002", "bob")
    const posts = new Collection({ type: "base", name: "posts", id: "postscoll000001", listRule: "", viewRule: "", fields: [
      { type: "text", name: "title" }, { type: "number", name: "n" },
      { type: "relation", name: "author", collectionId: users.id, maxSelect: 1 },
      { type: "relation", name: "fans", collectionId: users.id, maxSelect: 5 },
      { type: "select", name: "tags", maxSelect: 3, values: ["a", "b", "c"] },
      { type: "json", name: "meta" }, { type: "bool", name: "on" }, { type: "date", name: "at" },
      { type: "file", name: "docs", maxSelect: 3, maxSize: 100000 }, { type: "file", name: "cover", maxSelect: 1, maxSize: 100000 },
      { type: "text", name: "secret", hidden: true },
    ], indexes: ["CREATE INDEX idx_posts_title ON posts (title)"] })
    $app.save(posts)
    const post = (id, d) => $app.save(new Record($app.findCollectionByNameOrId("posts"), Object.assign({ id }, d)))
    post("postrec00000001", { title: "one", n: 1, author: "userrec00000001", fans: ["userrec00000001", "userrec00000002"], tags: ["a", "b"], meta: { k: [1, "x"] }, on: true, at: "2024-01-02 03:04:05.678Z", secret: "s1",
      docs: [$filesystem.fileFromBytes("hello", "doc.txt")], cover: $filesystem.fileFromBytes("cover", "cover.txt") })
    post("postrec00000002", { title: "two", n: 2, author: "userrec00000002", tags: ["b"] })
    post("postrec00000003", { title: "three", n: 3 })
    const comments = new Collection({ type: "base", name: "comments", id: "commentscoll001", fields: [
      { type: "relation", name: "post", collectionId: "postscoll000001", maxSelect: 1 }, { type: "text", name: "text" } ] })
    $app.save(comments)
    for (const [id, post, text] of [["commentrec00001", "postrec00000001", "c1"], ["commentrec00002", "postrec00000001", "c2"], ["commentrec00003", "postrec00000002", "c3"]])
      $app.save(new Record($app.findCollectionByNameOrId("comments"), { id, post, text }))
    $app.save(new Collection({ type: "view", name: "pview", id: "viewcoll0000001", viewQuery: "SELECT id, title, docs AS papers, cover, author FROM posts" }))
    t("done", () => $app.countRecords("posts"))`,
  names: `
    for (const k of ["countRecords","findAllRecords","findRecordByViewFile","findAuthRecordByToken","expandRecord","expandRecords","canAccessRecord","findLogById","countLogs","logsStats","deleteOldLogs",
      "auxSave","auxSaveNoValidate","auxDelete","auxRunInTransaction","importCollections","importCollectionsByMarshaledJSON","syncRecordTableSchema","deleteTable","tableColumns","tableInfo","tableIndexes",
      "hasTable","vacuum","auxVacuum","reloadSettings","reloadCachedCollections","isTransactional","encryptionEnv","cron","subscriptionsBroker","unsafeWithoutHooks","auxHasTable","auxDeleteTable",
      "isCollectionNameUnique","findCollectionReferences","findCachedCollectionReferences","findAllAuthOriginsByRecord","findAllAuthOriginsByCollection","findAuthOriginById","findAuthOriginByRecordAndFingerprint",
      "findAllMFAsByRecord","findAllMFAsByCollection","findMFAById","findAllOTPsByRecord","findAllOTPsByCollection","findOTPById","findAllExternalAuthsByCollection","findFirstExternalAuthByExpr",
      "deleteAllAuthOriginsByRecord","deleteAllMFAsByRecord","deleteAllOTPsByRecord","deleteAllExternalAuthsByRecord","deleteExpiredMFAs","deleteExpiredOTPs","createViewFields","dryRunView","deleteView","saveView",
      "runAllMigrations","runAppMigrations","runSystemMigrations","createBackup","restoreBackup","restart","bootstrap","clearBootstrap","resetBootstrapState","context","withContext","txInfo","onServe","onRecordCreate"])
      t(k, () => $app[k])
    const r = new Record($app.findCollectionByNameOrId("posts"))
    for (const k of ["getRaw","setRaw","fieldsData","unmarshalJSONField","replaceModifiers","findFileFieldByFile","dbExport","postScan","pk","lastSavedPK","isSuperuserAuth"]) t("record." + k, () => r[k])`,
  count: `
    t("all", () => $app.countRecords("posts"))
    t("a collection", () => $app.countRecords($app.findCollectionByNameOrId("posts")))
    t("an id in other letters", () => $app.countRecords("POSTS"))
    t("one expression", () => $app.countRecords("posts", $dbx.exp("n > {:n}", { n: 1 })))
    t("two and a null", () => $app.countRecords("posts", $dbx.exp("n > 1"), null, $dbx.hashExp({ title: "two" })))
    t("none match", () => $app.countRecords("posts", $dbx.hashExp({ title: "x" })))
    t("a view", () => $app.countRecords("pview"))
    t("unknown collection", () => $app.countRecords("nope"))
    t("bad SQL", () => $app.countRecords("posts", $dbx.exp("nope = 1")))
    t("a number", () => $app.countRecords(5))
    t("no arguments", () => $app.countRecords())`,
  findAll: `
    const ids = (l) => l.map((r) => r.id)
    t("all", () => ids($app.findAllRecords("posts")))
    t("expressions", () => ids($app.findAllRecords("posts", $dbx.in("title", "one", "two"), $dbx.exp("n = 2"))))
    t("none", () => $app.findAllRecords("posts", $dbx.hashExp({ title: "x" })))
    t("null expression", () => ids($app.findAllRecords("posts", null)))
    t("unknown collection", () => $app.findAllRecords("nope"))
    t("bad SQL", () => $app.findAllRecords("posts", $dbx.exp("nope = 1")))
    t("array methods", () => $app.findAllRecords("posts").filter((r) => r.getInt("n") > 1).length)`,
  filters: `
    t("findRecordById", () => $app.findRecordById("posts", "postrec00000001").id)
    t("a filter that matches", () => $app.findRecordById("posts", "postrec00000001", (q) => { q.andWhere($dbx.exp("n = 1")) }).id)
    t("a filter that does not", () => $app.findRecordById("posts", "postrec00000001", (q) => { q.andWhere($dbx.exp("n = 2")) }))
    t("two filters", () => $app.findRecordById("posts", "postrec00000001", (q) => { q.andWhere($dbx.exp("n = 1")) }, (q) => q.andWhere($dbx.exp("n = 2")) && null))
    t("a filter that throws", () => $app.findRecordById("posts", "postrec00000001", (q) => { throw new BadRequestError("no way") }))
    t("a filter that throws an Error", () => $app.findRecordById("posts", "postrec00000001", (q) => { throw new Error("plain") }))
    t("a null filter", () => $app.findRecordById("posts", "postrec00000001", null).id)
    t("findRecordsByIds", () => $app.findRecordsByIds("posts", ["postrec00000003", "nope", "postrec00000001"]).map((r) => r.id))
    t("findRecordsByIds with a filter", () => $app.findRecordsByIds("posts", ["postrec00000003", "postrec00000001"], (q) => { q.andWhere($dbx.exp("n > 1")).orderBy("n DESC") }).map((r) => r.id))
    t("findRecordsByIds with none", () => $app.findRecordsByIds("posts", []))
    t("unknown collection", () => $app.findRecordById("nope", "x"))
    t("not found", () => $app.findRecordById("posts", "nope"))`,
  tokens: `
    const u = $app.findRecordById("users", "userrec00000001")
    const tokens = { auth: u.newAuthToken(), file: u.newFileToken(), verification: u.newVerificationToken(), passwordReset: u.newPasswordResetToken(), emailChange: u.newEmailChangeToken("n@x.com"), static: u.newStaticAuthToken(60000000000) }
    for (const k in tokens) t(k, () => $app.findAuthRecordByToken(tokens[k]).id)
    t("a valid type", () => $app.findAuthRecordByToken(tokens.auth, "auth").id)
    t("types", () => $app.findAuthRecordByToken(tokens.file, "auth", "file").id)
    t("the wrong type", () => $app.findAuthRecordByToken(tokens.auth, "file"))
    t("the wrong types", () => $app.findAuthRecordByToken(tokens.auth, "file", "verification"))
    t("empty", () => $app.findAuthRecordByToken(""))
    t("not a token", () => $app.findAuthRecordByToken("abc"))
    t("three parts", () => $app.findAuthRecordByToken("a.b.c"))
    t("no claims", () => $app.findAuthRecordByToken($security.createJWT({ id: "x" }, "k", 100)))
    t("an unknown collection", () => $app.findAuthRecordByToken($security.createJWT({ id: "x", collectionId: "y", type: "auth" }, "k", 100)))
    t("an unknown record", () => $app.findAuthRecordByToken($security.createJWT({ id: "x", collectionId: u.collection().id, type: "auth" }, "k", 100)))
    t("a base collection", () => $app.findAuthRecordByToken($security.createJWT({ id: "postrec00000001", collectionId: "postscoll000001", type: "auth" }, "k", 100)))
    t("an unknown type", () => $app.findAuthRecordByToken($security.createJWT({ id: u.id, collectionId: u.collection().id, type: "x" }, "k", 100)))
    t("a wrong secret", () => $app.findAuthRecordByToken($security.createJWT({ id: u.id, collectionId: u.collection().id, type: "auth" }, "k", 100)))
    t("expired", () => $app.findAuthRecordByToken($security.createJWT({ id: u.id, collectionId: u.collection().id, type: "auth" }, u.tokenKey() + u.collection().authToken.secret, -100)))`,
  expand: `
    const P = () => $app.findRecordById("posts", "postrec00000001")
    const names = (v) => v === null || v === undefined ? v : Array.isArray(v) ? v.map((x) => x.id) : v.id
    const run = (paths, fetch) => { const r = P(); const errs = $app.expandRecord(r, paths, fetch); return { errs: Object.keys(errs).sort().map((k) => k + "=" + String(errs[k]).split("\\n")[0]), keys: Object.keys(r.expand()).sort(), author: names(r.expandedOne("author")), fans: names(r.expandedAll("fans")) } }
    t("author", () => run(["author"], null))
    t("author and fans", () => run(["author", "fans"], null))
    t("undefined fetch", () => run(["author"], undefined))
    t("no fetch argument", () => { const r = P(); $app.expandRecord(r, ["author"]); return names(r.expandedOne("author")) })
    t("no paths", () => run([], null))
    t("unknown", () => run(["nope", "author"], null))
    t("nested unknown", () => run(["author.nope"], null))
    t("back-relation", () => { const r = P(); const errs = $app.expandRecord(r, ["comments_via_post"], null); return [Object.keys(errs).length, names(r.expandedAll("comments_via_post"))] })
    t("back-relation unknown", () => run(["nope_via_post", "comments_via_text"], null))
    t("the result", () => { const e2 = $app.expandRecord(P(), ["nope"], null); return [typeof e2, JSON.stringify(e2), Object.keys(e2)] })
    t("fetch", () => { const seen = []; const r = P(); const errs = $app.expandRecord(r, ["author", "fans"], (field, ids) => { seen.push([field.name, field.collectionId === r.collection().fields.getByName("author").collectionId, field.type(), field.maxSelect, Array.from(ids)]); return $app.findRecordsByIds(field.collectionId, ids) }); return [Object.keys(errs), seen, names(r.expandedAll("fans"))] })
    t("fetch for a back-relation", () => { const seen = []; const r = P(); $app.expandRecord(r, ["comments_via_post"], (field, ids) => { seen.push([field.name, field.collectionId, field.maxSelect, Array.from(ids)]); return $app.findRecordsByIds(field.collectionId, ids) }); return [seen, names(r.expandedAll("comments_via_post"))] })
    t("fetch throws", () => run(["author"], () => { throw new Error("fetch failed") }))
    t("fetch throws an api error", () => run(["author"], () => { throw new ForbiddenError("not you") }))
    t("fetch gives none", () => run(["author"], () => []))
    t("fetch gives null", () => run(["author"], () => null))
    t("a string path", () => run("author", null))
    t("expandRecords", () => { const l = $app.findAllRecords("posts"); const errs = $app.expandRecords(l, ["author"], null); return [Object.keys(errs), l.map((r) => names(r.expandedOne("author")))] })
    t("expandRecords of none", () => $app.expandRecords([], ["author"], null))
    t("nested", () => { const c = $app.findRecordById("comments", "commentrec00001"); $app.expandRecord(c, ["post.author"], null); return JSON.stringify(c.expandedOne("post").expandedOne("author").publicExport().name) })
    t("publicExport", () => { const r = P(); $app.expandRecord(r, ["author"], null); return Object.keys(r.publicExport().expand) })`,
  requestInfo: `
    t("empty", () => new RequestInfo())
    t("fields", () => { const i = new RequestInfo(); return [i.query, i.headers, i.body, i.auth, i.method, i.context] })
    t("data", () => new RequestInfo({ method: "POST", context: "x", query: { a: "1" }, headers: { h: "2" }, body: { n: 1, l: [1, "x"] } }))
    t("set", () => { const i = new RequestInfo(); i.method = "PUT"; i.query = { a: 1 }; i.body = { b: 2 }; i.headers = { x: "y" }; i.context = "c"; return i })
    t("auth", () => { const i = new RequestInfo({ auth: $app.findRecordById("users", "userrec00000001") }); return [i.auth.id, i.hasSuperuserAuth()] })
    t("superuser", () => new RequestInfo({ auth: e.auth }).hasSuperuserAuth())
    t("no auth", () => new RequestInfo().hasSuperuserAuth())
    t("clone", () => { const i = new RequestInfo({ method: "GET", body: { a: 1 } }); const c = i.clone(); c.method = "POST"; return [i.method, c.method, c.body.a] })
    t("instanceof", () => new RequestInfo() instanceof RequestInfo)
    t("a map entry", () => { const i = new RequestInfo({ body: { a: 1 } }); i.body.b = 2; i.query.q = "1"; return i })
    t("the request's", () => { const i = e.requestInfo(); i.method = "X"; i.body.extra = 1; return [e.requestInfo().method, e.requestInfo().body.extra, i.context] })`,
  access: `
    const p = $app.findRecordById("posts", "postrec00000001")
    const ann = $app.findRecordById("users", "userrec00000001"), bob = $app.findRecordById("users", "userrec00000002")
    const can = (auth, rule, data) => $app.canAccessRecord(p, new RequestInfo(Object.assign(auth ? { auth } : {}, data || {})), rule)
    t("null rule", () => can(ann, null))
    t("undefined rule", () => can(ann, undefined))
    t("empty rule", () => can(null, ""))
    t("the owner", () => can(ann, "author = @request.auth.id"))
    t("another", () => can(bob, "author = @request.auth.id"))
    t("a guest", () => can(null, "author = @request.auth.id"))
    t("a guest with a rule on id", () => can(null, "@request.auth.id != ''"))
    t("a superuser with a null rule", () => can(e.auth, null))
    t("method and query", () => can(null, "@request.method = 'POST' && @request.query.k = 'v'", { method: "POST", query: { k: "v" } }))
    t("body and headers", () => can(null, "@request.body.n = 5 && @request.headers.x_a = 'b'", { body: { n: 5 }, headers: { x_a: "b" } }))
    t("context", () => [can(null, "@request.context = 'default'"), can(null, "@request.context = 'c'", { context: "c" })])
    t("a bad rule", () => can(ann, "nope = 1"))
    t("a syntax error", () => can(ann, "a ="))
    t("the collection's rule", () => can(null, p.collection().viewRule))
    t("a rule through a collection", () => can(null, "@collection.comments.post ?= id"))
    t("an unsaved record", () => $app.canAccessRecord(new Record(p.collection(), { title: "x" }), new RequestInfo(), "title = 'x'"))`,
  authRecords: `
    const ann = $app.findRecordById("users", "userrec00000001"), bob = $app.findRecordById("users", "userrec00000002")
    const users = ann.collection()
    const add = (c, id, rec, data) => $app.save(new Record($app.findCollectionByNameOrId(c), Object.assign({ id, collectionRef: users.id, recordRef: rec.id }, data)))
    add("_mfas", "mfarec000000001", ann, { method: "otp" }); add("_mfas", "mfarec000000002", bob, { method: "password" })
    add("_otps", "otprec000000001", ann, { password: "12345678", sentTo: "a@x.com" }); add("_otps", "otprec000000002", bob, { password: "12345678" })
    add("_authOrigins", "aorrec000000001", ann, { fingerprint: "fp1" }); add("_authOrigins", "aorrec000000002", bob, { fingerprint: "fp2" })
    add("_externalAuths", "extrec000000001", ann, { provider: "google", providerId: "g1" }); add("_externalAuths", "extrec000000002", bob, { provider: "github", providerId: "h1" })
    const ids = (l) => l.map((x) => x.id)
    t("mfas by record", () => ids($app.findAllMFAsByRecord(ann)))
    t("mfas by collection", () => ids($app.findAllMFAsByCollection(users)).sort())
    t("mfa by id", () => { const m = $app.findMFAById("mfarec000000001"); return [m.id, m.method(), m.recordRef(), m.collectionRef() === users.id, m.hasExpired(60000000000), m.hasExpired(0), typeof m.created(), typeof m.updated(), m.get("method"), m.collection().name] })
    t("mfa set", () => { const m = $app.findMFAById("mfarec000000001"); m.setMethod("x"); m.setRecordRef("r"); m.setCollectionRef("c"); return [m.method(), m.recordRef(), m.collectionRef()] })
    t("mfa keys", () => Object.keys(JSON.parse(JSON.stringify($app.findMFAById("mfarec000000001")))).sort())
    t("mfa save", () => { const m = $app.findMFAById("mfarec000000001"); m.setMethod("oauth2"); $app.save(m); return $app.findMFAById("mfarec000000001").method() })
    t("no mfa", () => $app.findMFAById("nope"))
    t("otps by record", () => ids($app.findAllOTPsByRecord(ann)))
    t("otps by collection", () => ids($app.findAllOTPsByCollection(users)).sort())
    t("otp by id", () => { const o = $app.findOTPById("otprec000000001"); return [o.id, o.sentTo(), o.recordRef(), o.validatePassword("12345678"), o.hasExpired(60000000000)] })
    t("otp set", () => { const o = $app.findOTPById("otprec000000001"); o.setSentTo("b"); return o.sentTo() })
    t("no otp", () => $app.findOTPById("nope"))
    t("origins by record", () => ids($app.findAllAuthOriginsByRecord(ann)))
    t("origins by collection", () => ids($app.findAllAuthOriginsByCollection(users)).sort())
    t("origin by id", () => { const o = $app.findAuthOriginById("aorrec000000001"); return [o.id, o.fingerprint(), o.recordRef()] })
    t("origin by fingerprint", () => $app.findAuthOriginByRecordAndFingerprint(ann, "fp1").id)
    t("origin by another fingerprint", () => $app.findAuthOriginByRecordAndFingerprint(ann, "fp2"))
    t("external auths by collection", () => ids($app.findAllExternalAuthsByCollection(users)).sort())
    t("external auth by expression", () => { const a = $app.findFirstExternalAuthByExpr($dbx.hashExp({ provider: "github" })); return [a.id, a.provider(), a.providerId()] })
    t("no external auth", () => $app.findFirstExternalAuthByExpr($dbx.hashExp({ provider: "x" })))
    t("deleteExpiredMFAs", () => [$app.deleteExpiredMFAs(), $app.countRecords("_mfas")])
    t("deleteExpiredOTPs", () => [$app.deleteExpiredOTPs(), $app.countRecords("_otps")])
    t("delete by record", () => [$app.deleteAllMFAsByRecord(ann), $app.deleteAllOTPsByRecord(ann), $app.deleteAllAuthOriginsByRecord(ann), $app.deleteAllExternalAuthsByRecord(ann)])
    t("left", () => ["_mfas", "_otps", "_authOrigins", "_externalAuths"].map((c) => ids($app.findAllRecords(c)).filter((id) => id.includes("rec0000"))))
    t("delete again", () => $app.deleteAllMFAsByRecord(ann))
    t("a base record", () => $app.findAllMFAsByRecord($app.findRecordById("posts", "postrec00000001")))`,
  // a Go panic (a nil record), which passes through the script's try
  nilRecord: `t("mfas of null", () => $app.findAllMFAsByRecord(null))`,
  logs: `
    const row = (id, created, level, message, data) => $app.auxDB().insert("_logs", { id, created, level, message, data: JSON.stringify(data) }).execute()
    row("logrec000000001", "2024-01-02 03:04:05.678Z", 0, "probe one", { a: 1, b: { c: [1] } }); row("logrec000000002", "2024-01-02 03:59:05.678Z", 8, "probe two", {}); row("logrec000000003", "2024-01-02 04:04:05.678Z", 4, "probe three", { x: "y" })
    const mine = $dbx.like("message", "probe").match(false, true)
    t("findLogById", () => $app.findLogById("logrec000000001"))
    t("fields", () => { const l = $app.findLogById("logrec000000001"); return [l.id, l.level, l.message, l.created.string(), l.data.get ? "map" : typeof l.data, l.tableName(), l.isNew(), l.pk(), l.lastSavedPK()] })
    t("data", () => { const l = $app.findLogById("logrec000000001"); return [l.data.get("a"), l.data.get("b").c[0], String(l.data)] })
    t("no log", () => $app.findLogById("nope"))
    t("countLogs", () => $app.countLogs(mine))
    t("countLogs with two", () => $app.countLogs(mine, $dbx.exp("level > 0")))
    t("countLogs all", () => $app.countLogs() >= 3)
    t("countLogs bad", () => $app.countLogs($dbx.exp("nope = 1")))
    t("logsStats", () => $app.logsStats(mine))
    t("logsStats item", () => { const s = $app.logsStats(mine)[0]; return [s.total, s.date.string()] })
    t("logsStats all", () => $app.logsStats(null).length >= 2)
    t("logsStats bad", () => $app.logsStats($dbx.exp("nope = 1")))
    t("auxSave a log", () => { const l = $app.findLogById("logrec000000003"); l.message = "probe changed"; l.level = 5; $app.auxSave(l); const n = $app.findLogById("logrec000000003"); return [n.message, n.level] })
    t("auxDelete a log", () => { $app.auxDelete($app.findLogById("logrec000000003")); return $app.countLogs(mine) })
    t("auxSave a record", () => $app.auxSaveNoValidate(new Record($app.findCollectionByNameOrId("posts"), { id: "postrecaux00001", title: "aux" })))
    t("auxRunInTransaction", () => { $app.auxRunInTransaction((tx) => { tx.auxDB().delete("_logs", $dbx.hashExp({ id: "logrec000000002" })).execute(); return null }); return $app.countLogs(mine) })
    t("auxRunInTransaction rolled back", () => { try { $app.auxRunInTransaction((tx) => { tx.auxDB().delete("_logs", mine).execute(); throw new Error("stop") }) } catch (err) { return [String(err), $app.countLogs(mine)] } })
    t("isTransactional in an aux transaction", () => { let v; $app.auxRunInTransaction((tx) => { v = [tx.isTransactional(), $app.isTransactional()] }); return v })
    t("deleteOldLogs", () => { $app.deleteOldLogs(new DateTime("2024-01-02 04:00:00.000Z").time()); return $app.countLogs(mine) })
    t("deleteOldLogs with a Date", () => $app.deleteOldLogs(new Date(0)))`,
  tables: `
    t("hasTable", () => [$app.hasTable("posts"), $app.hasTable("POSTS"), $app.hasTable("pview"), $app.hasTable("nope"), $app.hasTable("_logs"), $app.auxHasTable("_logs"), $app.auxHasTable("posts")])
    t("tableColumns", () => $app.tableColumns("comments"))
    t("tableColumns of none", () => $app.tableColumns("nope"))
    t("tableInfo", () => $app.tableInfo("comments"))
    t("tableInfo row", () => { const r = $app.tableInfo("comments").find((x) => x.name === "id"); return [r.pk, r.index, r.name, r.type, r.notNull, r.defaultValue.valid, r.defaultValue.string] })
    t("tableInfo of none", () => $app.tableInfo("nope"))
    t("tableIndexes", () => $app.tableIndexes("posts"))
    t("tableIndexes of none", () => $app.tableIndexes("nope"))
    t("deleteTable", () => { $app.db().createTable("ztmp", { id: "TEXT" }).execute(); const a = $app.hasTable("ztmp"); const r = $app.deleteTable("ztmp"); return [a, r === undefined, $app.hasTable("ztmp")] })
    t("deleteTable of none", () => $app.deleteTable("nope"))
    t("deleteTable of a view", () => $app.deleteTable("pview"))
    t("vacuum", () => $app.vacuum())
    t("auxVacuum", () => $app.auxVacuum())
    t("vacuum in a transaction", () => $app.runInTransaction((tx) => { tx.vacuum() }))`,
  views: `
    t("createViewFields", () => $app.createViewFields("SELECT id, title, (n+1) as m, author, count(*) as total FROM posts").map((f) => [f.name, f.type(), f.required]))
    t("createViewFields is a list", () => { const l = $app.createViewFields("SELECT id, title FROM posts"); return [l.length, l.fieldNames(), l.getByName("title").type()] })
    t("createViewFields without id", () => $app.createViewFields("SELECT title FROM posts"))
    t("createViewFields bad", () => $app.createViewFields("SELECT id FROM nope"))
    t("createViewFields empty", () => $app.createViewFields(""))
    t("dryRunView", () => { const r = $app.dryRunView("SELECT id, title FROM posts", 2); return [String(r.sample[0].collection().id).slice(0, 4), r.fields.map((f) => f.name), r.sample.map((s) => [s.id, s.get("title")])] })
    t("dryRunView bad ids", () => $app.dryRunView("SELECT '1' as id, title FROM posts", 5))
    t("dryRunView two statements", () => $app.dryRunView("SELECT 1; SELECT 2", 5))
    t("saveView", () => { $app.saveView("ztmpview", "SELECT id, title FROM posts;"); return [$app.hasTable("ztmpview"), $app.tableColumns("ztmpview")] })
    t("saveView bad", () => $app.saveView("ztmpview2", "SELECT * FROM nope"))
    t("saveView two", () => $app.saveView("ztmpview2", "SELECT 1; SELECT 2"))
    t("deleteView", () => { $app.deleteView("ztmpview"); return $app.hasTable("ztmpview") })
    t("deleteView of a table", () => $app.deleteView("posts"))
    const p = $app.findRecordById("posts", "postrec00000001")
    t("findRecordByViewFile", () => [$app.findRecordByViewFile("pview", "papers", p.getStringSlice("docs")[0]).id, $app.findRecordByViewFile($app.findCollectionByNameOrId("pview"), "cover", p.getString("cover")).id])
    t("findRecordByViewFile unknown file", () => $app.findRecordByViewFile("pview", "papers", "nope.txt"))
    t("findRecordByViewFile unknown field", () => $app.findRecordByViewFile("pview", "docs", "x"))
    t("findRecordByViewFile not a view", () => $app.findRecordByViewFile("posts", "docs", "x"))
    t("findRecordByViewFile unknown view", () => $app.findRecordByViewFile("nope", "docs", "x"))`,
  collections: `
    t("isCollectionNameUnique", () => [$app.isCollectionNameUnique("posts"), $app.isCollectionNameUnique("POSTS"), $app.isCollectionNameUnique("new"), $app.isCollectionNameUnique(""), $app.isCollectionNameUnique("posts", "postscoll000001"), $app.isCollectionNameUnique("posts", "x", "y")])
    const refs = (m) => { const out = []; for (const k in m) out.push([k.slice(0, 40), m[k].map((f) => f.name)]); return out }
    t("findCollectionReferences", () => refs($app.findCollectionReferences($app.findCollectionByNameOrId("users"))))
    t("findCollectionReferences excluded", () => refs($app.findCollectionReferences($app.findCollectionByNameOrId("users"), "postscoll000001")))
    t("findCachedCollectionReferences", () => refs($app.findCachedCollectionReferences($app.findCollectionByNameOrId("posts"))))
    t("references as an object", () => { const m = $app.findCollectionReferences($app.findCollectionByNameOrId("users")); return [typeof m, JSON.stringify(m), Object.keys(m).length] })
    t("references of none", () => Object.keys($app.findCollectionReferences($app.findCollectionByNameOrId("comments"))).length)
    t("reloadCachedCollections", () => $app.reloadCachedCollections())
    t("importCollections", () => { const r = $app.importCollections([{ id: "importcoll00001", name: "imported", type: "base", fields: [{ name: "a", type: "text" }] }], false); const c = $app.findCollectionByNameOrId("imported"); return [r === undefined, c.id, c.fields.fieldNames()] })
    t("importCollections none", () => $app.importCollections([], false))
    t("importCollections bad", () => $app.importCollections([{ name: "b ad", type: "base" }], false))
    t("importCollectionsByMarshaledJSON", () => { $app.importCollectionsByMarshaledJSON(JSON.stringify([{ id: "importcoll00001", name: "imported2" }]), false); return $app.findCollectionByNameOrId("importcoll00001").name })
    t("importCollectionsByMarshaledJSON bad", () => $app.importCollectionsByMarshaledJSON("nope", false))
    t("importCollectionsByMarshaledJSON object", () => $app.importCollectionsByMarshaledJSON("{}", false))
    t("syncRecordTableSchema", () => { const c = $app.findCollectionByNameOrId("imported2"); const old = $app.findCollectionByNameOrId("imported2"); c.fields.add(new TextField({ name: "b" })); $app.syncRecordTableSchema(c, old); return $app.tableColumns("imported2") })
    t("syncRecordTableSchema new", () => { const c = new Collection({ type: "base", name: "zsync", fields: [{ name: "a", type: "text" }] }); $app.syncRecordTableSchema(c, null); const cols = $app.tableColumns("zsync"); $app.deleteTable("zsync"); return cols })
    t("delete", () => $app.delete($app.findCollectionByNameOrId("imported2")))`,
  app: `
    t("isTransactional", () => { let v; $app.runInTransaction((tx) => { v = [tx.isTransactional(), $app.isTransactional()] }); return [v, $app.isTransactional()] })
    t("txInfo", () => { let v; $app.runInTransaction((tx) => { v = typeof tx.txInfo() }); return [v, $app.txInfo()] })
    t("txInfo onComplete", () => { const seen = []; $app.runInTransaction((tx) => { tx.txInfo().onComplete((err) => { seen.push("done " + err) }); seen.push("in") }); return seen })
    t("encryptionEnv", () => $app.encryptionEnv())
    t("reloadSettings", () => { const s = $app.settings(); const old = s.meta.appName; s.meta.appName = "unsaved"; const r = $app.reloadSettings(); return [r === undefined, $app.settings().meta.appName === old] })
    t("context", () => [typeof $app.context(), $app.context().err()])
    t("withContext", () => $app.withContext(new Context(null, "k", "v")).context().value("k"))
    t("a write ends with its context", () => $app.nonconcurrentDB().newQuery("INSERT INTO posts (id, title) WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM c WHERE x < 3000000000) SELECT x, x FROM c WHERE x < 0").withContext(new TimeoutContext(1)).execute())
    t("withContext finds", () => $app.withContext(new Context()).findRecordById("posts", "postrec00000001").id)
    t("Context", () => { const c = new Context(new Context(null, "a", 1), "b", { x: 2 }); return [c.value("a"), c.value("b").x, c.value("c"), c.err(), c instanceof Context] })
    t("Context deadline", () => new Context().deadline())
    t("TimeoutContext", () => { const c = new TimeoutContext(60); const a = c.err(); const d = c.deadline(); c.cancel(); let err; try { c.err() } catch (x) { err = String(x) } return [a, err, typeof d[0], d[1], typeof c.context] })
    t("TimeoutContext expired", () => { const c = new TimeoutContext(1); sleep(1200); return c.err() })
    t("TimeoutContext on a parent", () => { const c = new TimeoutContext(60, new Context(null, "k", "v")); return c.value("k") })
    t("TimeoutContext without seconds", () => new TimeoutContext(60).value("x"))
    t("an app with an expired context", () => { const c = new TimeoutContext(60); c.cancel(); return $app.withContext(c).findRecordById("posts", "postrec00000001").id })
    t("restart", () => ("${process.platform}" === "win32" ? $app.restart() : "skipped"))
    t("runAllMigrations", () => [$app.runSystemMigrations(), $app.runAppMigrations(), $app.runAllMigrations()])
    t("unsafeWithoutHooks", () => { const raw = $app.unsafeWithoutHooks(); $app.store().set("seen", ""); raw.saveNoValidate(new Record($app.findCollectionByNameOrId("posts"), { id: "postrecraw00001", title: "raw" })); const a = $app.store().get("seen"); $app.save(new Record($app.findCollectionByNameOrId("posts"), { id: "postrecraw00002", title: "hooked" })); return [a, $app.store().get("seen"), $app.findRecordById("posts", "postrecraw00001").getString("created")] })
    t("unsafeWithoutHooks delete", () => { const raw = $app.unsafeWithoutHooks(); raw.delete($app.findRecordById("posts", "postrecraw00001")); $app.delete($app.findRecordById("posts", "postrecraw00002")); return $app.countRecords("posts") })`,
  transactions: `
    const attempt = (fn) => { try { return fn() } catch (err) { return [String(err).split("\\n")[0], err instanceof Error, err.message] } }
    const posts = $app.findCollectionByNameOrId("posts")
    t("throws an api error", () => attempt(() => $app.runInTransaction(() => { throw new BadRequestError("no way") })))
    t("throws an Error", () => attempt(() => $app.runInTransaction(() => { throw new Error("plain") })))
    t("throws a string", () => attempt(() => $app.runInTransaction(() => { throw "text" })))
    t("a Go error inside", () => attempt(() => $app.runInTransaction((tx) => { tx.findRecordById("posts", "nope") })))
    t("returns a value", () => attempt(() => $app.runInTransaction(() => 5)))
    t("an aux one throws", () => attempt(() => $app.auxRunInTransaction(() => { throw new ForbiddenError("not you") })))
    t("onComplete after a rollback", () => { const seen = []; try { $app.runInTransaction((tx) => { tx.txInfo().onComplete((err) => { seen.push(String(err).split("\\n")[0]) }); throw new Error("stop") }) } catch (err) { seen.push("caught") } return seen })
    t("onComplete in a nested one", () => { const seen = []; $app.runInTransaction((tx) => { tx.runInTransaction((tx2) => { tx2.txInfo().onComplete((err) => { seen.push("done " + err) }) }); seen.push("outer") }); return seen })
    t("an aux one inside", () => { const seen = []; $app.runInTransaction((tx) => { tx.auxRunInTransaction((tx2) => { tx2.txInfo().onComplete((err) => { seen.push("aux " + err) }) }); tx.txInfo().onComplete((err) => { seen.push("data " + err) }); seen.push("in") }); return seen })
    t("in a handler", () => { $app.store().set("late", null); $app.runInTransaction((tx) => { tx.save(new Record(posts, { id: "postrectx000001", title: "tx" })) }); return [$app.store().get("late"), $app.store().get("context")] })
    t("in a handler, rolled back", () => { $app.store().set("late", null); try { $app.runInTransaction((tx) => { tx.save(new Record(posts, { id: "postrectx000002", title: "tx" })); throw new Error("stop") }) } catch (err) {} return $app.store().get("late") })
    t("delete", () => $app.delete($app.findRecordById("posts", "postrectx000001")))
    t("a handler's context", () => { $app.save(new Record(posts, { id: "postrectx000003", title: "x" })); $app.delete($app.findRecordById("posts", "postrectx000003")); return $app.store().get("context") })`,
  body: `
    const b = e.requestInfo().body
    // Go's maps have no order
    const canon = (v) => Array.isArray(v) ? v.map(canon) : v && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, canon(v[k])])) : v
    t("nested values", () => { b.x.list = [3, 1, 2]; b.x.o = { a: 1 }; b.x.o.b = { c: ["z"] }; b.x.o.b.d = 5; return canon(e.requestInfo().body.x) })
    t("array methods", () => { const l = b.x.list; return [Array.isArray(l), l.length, l.map((v) => v * 2), l.indexOf(2), l.includes(9), l.slice(1), l.concat([4]), [...l], l.join("-"), l.filter((v) => v > 1), l.at(-1)] })
    t("changes in place", () => { b.x.list.sort(); b.x.list.reverse(); b.x.list[1] = "s"; return b.x.list })
    t("object functions", () => { const o = b.x.o; delete o.a; o.d = null; const sorted = (x) => Object.keys(x).sort().map((k) => [k, canon(x[k])]); return [sorted(o), "b" in o, "a" in o, sorted({ ...o }), sorted(Object.assign({}, o)), Object.entries(o).length] })
    t("into a record", () => { const r = new Record($app.findCollectionByNameOrId("posts")); r.load(e.requestInfo().body.x.o); r.set("meta", b.x); return toString(r.get("meta")) })
    t("a nested list grows", () => { b.x.list.push("p"); return b.x.list.length })`,
  raw: `
    const c = new Collection({ type: "base", name: "dated", fields: [{ type: "text", name: "t" }, { type: "autodate", name: "created", onCreate: true }, { type: "autodate", name: "updated", onCreate: true, onUpdate: true }] })
    $app.save(c)
    const dated = $app.findCollectionByNameOrId("dated")
    t("setRaw of an autodate field", () => { const r = new Record(dated, { id: "datedrec0000001", t: "a" }); r.setRaw("created", "2020-01-02 03:04:05.000Z"); $app.save(r); const f = $app.findRecordById("dated", "datedrec0000001"); return [f.getString("created"), f.getDateTime("updated").isZero()] })
    t("setRaw on update", () => { const r = $app.findRecordById("dated", "datedrec0000001"); r.setRaw("updated", new DateTime("2021-01-02 03:04:05.000Z")); r.set("t", "b"); $app.save(r); return $app.findRecordById("dated", "datedrec0000001").getString("updated") })
    t("set of an autodate field", () => { const r = $app.findRecordById("dated", "datedrec0000001"); r.set("created", "2022-01-02 03:04:05.000Z"); return r.getString("created") })
    t("setRaw then set", () => { const r = new Record(dated); r.setRaw("t", "x"); r.set("t", "y"); return [r.getRaw("t"), r.get("t")] })
    t("drop", () => $app.delete($app.findCollectionByNameOrId("dated")))`,
  time: `
    t("Timezone", () => [new Timezone("Europe/Sofia").string(), new Timezone("nope").string(), new Timezone().string(), new Timezone("UTC").string(), new Timezone() instanceof Timezone])
    t("DateTime in a timezone", () => [new DateTime("2024-01-02 03:04:05", "Europe/Sofia").string(), new DateTime("2024-07-02 03:04:05", "America/New_York").string(), new DateTime("2024-07-02 03:04:05", "nope").string(), new DateTime("nope", "Europe/Sofia").string(), new DateTime("2024-07-02 03:04:05Z", "Europe/Sofia").string(), new DateTime("2024-07-02", "Asia/Tokyo").string()])
    t("DateTime with only a timezone", () => new DateTime("", "Europe/Sofia").isZero())
    t("time", () => { const d = new DateTime("2024-01-02 03:04:05.678Z").time(); return [typeof d, d.year(), d.unixMilli(), d.format("2006-01-02")] })
    t("other zones", () => ["America/New_York", "Asia/Kolkata", "Australia/Lord_Howe", "Etc/GMT+5", "EST5EDT", "europe/sofia", "../x", "/x", "Local"].map((z) => new Timezone(z).string()).concat(["America/New_York", "Asia/Kolkata", "Australia/Lord_Howe", "Etc/GMT+5"].map((z) => new DateTime("2031-07-02 03:04:05.000Z").time().in(new Timezone(z)).string())))
    t("time in a location", () => new DateTime("2024-01-02 03:04:05.678Z").time().in(new Timezone("Europe/Sofia")).string())`,
  cron: `
    const c = $app.cron()
    t("total", () => c.total())
    t("jobs", () => c.jobs())
    t("a job", () => { const j = c.jobs()[0]; return [j.id(), j.expression(), typeof j.run] })
    t("add", () => { const r = c.add("probejob", "1 2 3 4 5", () => {}); return [r === undefined, c.total(), c.jobs().at(-1).id()] })
    t("add again", () => { c.add("probejob", "*/5 * * * *", () => {}); return [c.total(), c.jobs().at(-1).expression()] })
    t("add bad", () => c.add("bad", "x", () => {}))
    t("add without a function", () => c.add("bad", "* * * * *", null))
    t("mustAdd bad", () => { c.mustAdd("probejob2", "* * * * *", () => {}); c.remove("probejob2"); return c.total() })
    t("run", () => { $app.store().set("ran", 0); c.add("probejob", "0 0 1 1 *", () => { $app.store().set("ran", 1) }); c.jobs().at(-1).run(); return $app.store().get("ran") })
    t("remove", () => { c.remove("probejob"); c.remove("nope"); return c.total() })
    t("hasStarted", () => typeof c.hasStarted())
    t("setTimezone", () => { c.setTimezone(new Timezone("Europe/Sofia")); c.setTimezone(new Timezone("UTC")) })
    t("stop and start", () => { c.stop(); const a = c.hasStarted(); c.start(); return a })`,
  broker: `
    const b = $app.subscriptionsBroker()
    t("totalClients", () => b.totalClients())
    t("clients", () => Object.keys(b.clients()).map((k) => k === X.client))
    t("for in", () => { let n = 0; for (const id in b.clients()) if (b.clients()[id].hasSubscription("example")) n++; return n })
    t("chunkedClients", () => b.chunkedClients(10).map((l) => l.map((x) => x.id() === X.client)))
    t("clientById", () => { const x = b.clientById(X.client); return [x.id() === X.client, x.hasSubscription("example"), x.hasSubscription("posts/*"), x.isDiscarded()] })
    t("clientById unknown", () => b.clientById("nope"))
    const cl = b.clientById(X.client)
    t("subscriptions", () => cl.subscriptions())
    t("subscriptions by prefix", () => [Object.keys(cl.subscriptions("posts/")), Object.keys(cl.subscriptions("example?", "nope")), Object.keys(cl.subscriptions("nope"))])
    t("a subscription's options", () => { const s = cl.subscriptions("posts/"); const o = s[Object.keys(s)[0]]; return [o.query.filter, o.headers.x_token] })
    t("get auth", () => cl.get("auth").id === e.auth.id)
    t("set and get", () => { cl.set("k", { a: 1 }); const v = cl.get("k"); cl.unset("k"); return [v.a, cl.get("k"), cl.get("nope")] })
    t("subscribe", () => { cl.subscribe("extra", "", 'opt?options={"query":{"a":1},"headers":{"X-Y":true}}'); return [cl.hasSubscription("extra"), cl.subscriptions("opt")] })
    t("unsubscribe", () => { cl.unsubscribe("extra"); return cl.hasSubscription("extra") })
    t("message", () => { const m = new SubscriptionMessage({ name: "example", data: JSON.stringify({ a: 1 }) }); return [m.name, m, m instanceof SubscriptionMessage] })
    t("message set", () => { const m = new SubscriptionMessage(); m.name = "x"; m.data = "hi"; return [m.name, m.data, new SubscriptionMessage()] })
    t("send", () => cl.send(new SubscriptionMessage({ name: "example", data: JSON.stringify({ text: "héllo" }) })))
    t("send bytes", () => cl.send(new SubscriptionMessage({ name: "bytes", data: [104, 105] })))
    t("send through the hook", () => cl.send(new SubscriptionMessage({ name: "from-hook", data: "x" })))
    t("send empty", () => cl.send(new SubscriptionMessage({ name: "last" })))`,
  brokerEnd: `
    const b = $app.subscriptionsBroker()
    const cl = b.clientById(X.client)
    t("unregister", () => { b.unregister(X.client); b.unregister("nope"); return [b.totalClients(), cl.isDiscarded()] })
    t("send after", () => cl.send(new SubscriptionMessage({ name: "late", data: "x" })))
    t("discard again", () => cl.discard())`,
  record: `
    const p = $app.findRecordById("posts", "postrec00000001")
    t("getRaw", () => [p.getRaw("id"), p.getRaw("title"), p.getRaw("tags"), p.getRaw("n"), p.getRaw("on"), p.getRaw("nope")])
    t("getRaw json", () => { const v = p.getRaw("meta"); return [typeof v, toString(v)] })
    t("getRaw date", () => p.getRaw("at").string())
    t("getRaw password", () => typeof $app.findRecordById("users", "userrec00000001").getRaw("password"))
    t("setRaw", () => { const r = new Record(p.collection()); r.setRaw("title", "x"); r.setRaw("n", "7"); r.setRaw("custom", 1); r.setRaw("id", "abc"); return [r.get("title"), r.getRaw("n"), r.getInt("n"), r.get("custom"), r.id] })
    t("fieldsData", () => { const d = p.fieldsData(); return [Object.keys(d).sort(), d.title, d.n, d.on, d.tags, d.secret] })
    t("unmarshalJSONField", () => { const m = new DynamicModel({ k: [] }); p.unmarshalJSONField("meta", m); return m })
    t("unmarshalJSONField array", () => { const m = {}; p.unmarshalJSONField("meta", m); return m })
    t("unmarshalJSONField bad", () => p.unmarshalJSONField("title", new DynamicModel({ k: [] })))
    t("replaceModifiers", () => { const d = p.replaceModifiers({ "n+": 5, "tags+": "c", "tags-": "a", title: "z", other: 1 }); return Object.keys(d).sort().map((k) => [k, d[k]]) })
    t("replaceModifiers nothing", () => p.replaceModifiers({}))
    t("findFileFieldByFile", () => [p.findFileFieldByFile(p.getStringSlice("docs")[0]).name, p.findFileFieldByFile(p.getString("cover")).name, p.findFileFieldByFile("nope")])
    t("dbExport", () => { const d = p.dbExport($app); return [Object.keys(d).sort(), d.title, d.n, d.on] })
    t("pk", () => [p.pk(), p.lastSavedPK(), new Record(p.collection()).pk(), new Record(p.collection()).lastSavedPK()])
    t("postScan", () => { const r = new Record(p.collection(), { id: "abc" }); const a = r.isNew(); r.postScan(); return [a, r.isNew(), r.lastSavedPK()] })
    t("postScan without id", () => new Record(p.collection()).postScan())
    t("a collection's pk", () => [p.collection().pk(), p.collection().lastSavedPK(), p.collection().tableName()])`,
  backups: `
    t("createBackup", () => { const r = $app.createBackup("probe.zip"); return [r === undefined, $app.newBackupsFilesystem().exists("probe.zip")] })
    t("createBackup again", () => { $app.createBackup("probe.zip"); return 1 })
    t("createBackup with a bad name", () => $app.createBackup("a/b"))
    t("createBackup in a transaction", () => $app.runInTransaction((tx) => { tx.createBackup("probe4.zip") }))
    t("createBackup in a transaction of the logs", () => $app.auxRunInTransaction((tx) => { tx.createBackup("probe4.zip") }))
    t("the database after them", () => { $app.save($app.findCollectionByNameOrId("users")); return $app.newBackupsFilesystem().exists("probe4.zip") })
    t("createBackup while one runs", () => { $app.store().set("@activeBackup", "x"); try { $app.createBackup("probe3.zip") } finally { $app.store().remove("@activeBackup") } })`,
};

// An SSE client: connects, subscribes as the superuser, and keeps every message.
async function realtime(server, token) {
  const ctl = new AbortController();
  const res = await fetch(server.url + '/api/realtime', { signal: ctl.signal });
  const messages = [];
  let text = '', ended = false;
  const done = (async () => {
    const dec = new TextDecoder();
    try { for await (const chunk of res.body) { text += dec.decode(chunk, { stream: true }); for (let i; (i = text.indexOf('\n\n')) >= 0; text = text.slice(i + 2)) messages.push(text.slice(0, i)); } } catch { /* closed */ }
    ended = true;
  })();
  const until = async (ok) => { for (let i = 0; i < 200 && !ok(); i++) await new Promise((r) => setTimeout(r, 25)); };
  await until(() => messages.length > 0);
  const id = JSON.parse(messages[0].split('\ndata:')[1]).clientId;
  const options = encodeURIComponent(JSON.stringify({ query: { filter: 'n > 1' }, headers: { 'X-Token': 'abc' } }));
  await fetch(server.url + '/api/realtime', { method: 'POST', headers: { 'content-type': 'application/json', authorization: token }, body: JSON.stringify({ clientId: id, subscriptions: ['example', 'posts/*?options=' + options] }) });
  return { id, messages, until, ended: () => ended, close: async () => { ctl.abort(); await done; } };
}

const dir = mkdtempSync(join(tmpdir(), `app-probe-${kind}-`));
writeFileSync(join(dir, 'app.pb.js'), hooks);
try {
  // ZONEINFO (Go's zone data, a zip or a folder) gives both servers time zones on Windows, where Go has none of its own.
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`], env: { TZ: 'UTC' } });
  try {
    const su = new PocketBase(server.url);
    await su.collection('_superusers').authWithPassword(server.email, server.password);
    let sse;
    const mask = (s) => (sse ? s.replaceAll(sse.id, '<client>') : s)
      .replace(/20(2[5-9]|3\d)-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>').replace(/_[a-z0-9]{10}\.txt/g, '_<id>.txt');
    const run = async (name) => {
      const res = await fetch(server.url + '/app', {
        method: 'POST',
        headers: { 'content-type': 'application/json', authorization: su.authStore.token },
        body: JSON.stringify({ code: cases[name], x: { client: sse?.id ?? '' } }),
      });
      const text = await res.text();
      let body;
      try { body = JSON.parse(text); } catch { /* shown as it is */ }
      if (!body?.out) console.log(mask(`${name}: ${res.status} ${text}`));
      else for (const line of body.out) console.log(mask(`${name} / ${line}`));
    };
    for (const name of Object.keys(cases)) {
      if (only && !['setup', ...only.split(',')].includes(name)) continue;
      if (name === 'broker') sse = await realtime(server, su.authStore.token);
      await run(name);
      if (name === 'expand') {
        // an enrich handler's request info, through a real request
        const res = await fetch(server.url + '/api/collections/comments/records/commentrec00001?q=5', { headers: { authorization: su.authStore.token } });
        console.log(`expand / an enrich event's info: ${JSON.stringify((await res.json()).info)}`);
      }
      if (name === 'broker') {
        await sse.until(() => sse.messages.some((m) => m.includes('event:last')));
        for (const m of sse.messages.slice(1)) console.log(mask(`broker / received: ${JSON.stringify(m)}`));
      }
      if (name === 'brokerEnd') {
        await sse.until(sse.ended);
        console.log(`brokerEnd / the connection ended: ${sse.ended()}`);
        await sse.close();
        sse = undefined;
      }
    }
    if (sse) await sse.close();
  } finally {
    await server.stop();
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
