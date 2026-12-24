// The JavaScript hooks suite, part 2 (B9 phase 2 step 3): the request, record, app, collection and settings API that
// hooks and migrations use (Tier A: what a real app uses, and the members beside them). Every route answers what
// JavaScript sees, so the two servers can be compared value by value.

// ---- a global middleware, as an app would bind one: a header on every answer, and a path it refuses ----
routerUse((e) => {
  const path = e.request.url.path
  e.response.header().set("X-Js", "mw " + e.request.method + " " + path)
  if (/^\/js\/api\/refused(\/|$)/.test(path)) throw new ForbiddenError("Refused by a middleware.")
  return e.next()
})

// ---- the request ----
routerAdd("GET", "/js/api/request/{name}", (e) => {
  const u = e.request.url
  const h = e.response.header()
  h.add("X-Js-Multi", "a")
  h.add("X-Js-Multi", "b")
  h.del("X-Js-Gone")
  return e.json(200, {
    path: u.path, rawQuery: u.rawQuery, query: u.query().get("y"), queryAll: u.query()["y"] === undefined,
    odd: u.query().get("z"), encoded: u.query().encode(), hasZ: u.query().has("z"),
    scheme: u.scheme, urlHost: u.host, fragment: u.fragment, string: u.string(),
    method: e.request.method, header: e.request.header.get("X-Test"), missingHeader: e.request.header.get("X-None"),
    headerValues: e.request.header.values("X-Test"), pathValue: e.request.pathValue("name"), host: e.request.host.split(":")[0],
    remoteAddr: e.request.remoteAddr.split(":")[0], requestURI: e.request.requestURI, proto: e.request.proto,
    contentLength: e.request.contentLength, userAgent: e.request.userAgent(), referer: e.request.referer(),
    multi: h.values("X-Js-Multi"), mw: h.get("X-Js"), missing: h.get("X-None"), auth: e.auth,
  })
})
routerAdd("GET", "/js/api/refused", (e) => e.string(200, "not reached"))

routerAdd("POST", "/js/api/info", (e) => {
  const info = e.requestInfo()
  return e.json(200, {
    method: info.method, context: info.context, query: info.query, body: info.body,
    headerKeys: Object.keys(info.headers).sort(), contentLength: info.headers.content_length,
    contentType: info.headers.content_type, custom: info.headers.x_custom_header,
    auth: info.auth === null ? null : info.auth.collection().name, superuser: info.hasSuperuserAuth(),
    again: e.requestInfo().body.a, base: String((info.body || {}).base_updated || ""),
  })
})

// ---- e.auth ----
routerAdd("GET", "/js/api/auth", (e) => {
  const a = e.auth
  if (!a) return e.json(200, { auth: a, type: typeof a })
  return e.json(200, {
    collection: a.collection().name, idLength: a.id.length, email: a.getString("email"), emailFn: a.email(),
    verified: a.verified(), isSuperuser: a.isSuperuser(), hasSuperuserAuth: e.hasSuperuserAuth(),
    tokenKeyLength: a.tokenKey().length, password: a.getString("password"), hash: a.getString("password:hash").slice(0, 4),
    emailVisibility: a.emailVisibility(), validPassword: a.validatePassword("wrong"), isNew: a.isNew(),
  })
})
routerAdd("POST", "/js/api/signout", (e) => {
  const rec = e.auth
  rec.refreshTokenKey()
  e.app.save(rec)
  return e.json(200, { ok: true })
}, $apis.requireAuth("users"))

// ---- record values ----
routerAdd("GET", "/js/api/values/{id}", (e) => {
  const { describe, attempt } = require(`${__hooks}/lib/describe.js`)
  const r = e.app.findRecordById("jsrec", e.request.pathValue("id"))
  const out = {}
  for (const name of ["id", "title", "num", "flag", "mail", "site", "body", "when", "one", "many", "data", "rel", "point", "created", "missing"]) {
    out[name] = {
      get: describe(r.get(name)), string: r.getString(name), int: r.getInt(name), float: r.getFloat(name),
      bool: r.getBool(name), slice: describe(r.getStringSlice(name)), date: attempt(() => r.getDateTime(name).string()),
    }
  }
  return e.json(200, out)
})
routerAdd("GET", "/js/api/record/{id}", (e) => {
  const { describe } = require(`${__hooks}/lib/describe.js`)
  const r = e.app.findRecordById("jsrec", e.request.pathValue("id"))
  return e.json(200, {
    sameId: r.id === e.request.pathValue("id"), isNew: r.isNew(), collection: r.collection().name, tableName: r.tableName(),
    original: r.original().getString("title"), fresh: r.fresh().getString("title"), clone: r.clone().getString("title"),
    described: describe(r), record: r, list: [r],
  })
})
routerAdd("POST", "/js/api/set", (e) => {
  const { describe } = require(`${__hooks}/lib/describe.js`)
  const c = e.app.findCollectionByNameOrId("jsrec")
  const r = new Record(c)
  r.set("title", 123)
  r.set("num", "5")
  r.set("num+", 2)
  r.set("flag", "true")
  r.set("many", ["x"])
  r.set("many+", "y")
  r.set("one", "z")
  r.set("when", new DateTime("2024-01-02 03:04:05.678Z"))
  r.set("data", { k: [1, "a"] })
  r.set("custom", 5)
  r.set("point", { lon: 1.5, lat: -2 })
  const r2 = new Record(c, { title: "from data", num: 7, nope: 1 })
  const r3 = new Record(c)
  r3.load({ title: "loaded", flag: 1 })
  return e.json(200, {
    r, r2, r3, custom: r.get("custom"), isNew: r.isNew(), id: r.id, when: r.getString("when"), data: describe(r.get("data")),
    many: describe(r.get("many")), point: describe(r.get("point")), collection: r.collection().name,
  })
})
routerAdd("POST", "/js/api/save", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const c = e.app.findCollectionByNameOrId("jsrec")
  const r = new Record(c)
  r.set("title", "saved by js")
  r.set("when", new DateTime("2030-05-06 07:08:09.000Z"))
  e.app.save(r)
  const saved = { isNew: r.isNew(), idLength: r.id.length, createdSet: r.getString("created") !== "", when: r.getString("when") }
  const found = e.app.findRecordById("jsrec", r.id)
  found.set("title", "changed")
  e.app.save(found)
  const changed = e.app.findRecordById("jsrec", r.id).getString("title")
  e.app.delete(found)
  const gone = attempt(() => e.app.findRecordById("jsrec", r.id))
  const need = new Record(e.app.findCollectionByNameOrId("jsneed"))
  need.set("cnt", 0)
  let failed = null, failedValue = null
  try { e.app.save(need) } catch (err) { failed = String(err); failedValue = JSON.stringify(err.value) }
  const validate = attempt(() => e.app.validate(need))
  need.set("name", "no checks")
  e.app.saveNoValidate(need)
  const kept = e.app.findRecordById("jsneed", need.id).getInt("cnt")
  e.app.delete(need)
  return e.json(200, { saved, changed, gone, failed, failedValue, validate, kept })
})

// ---- a finder's error that the handler doesn't catch (PocketBase answers sql.ErrNoRows with a 404) ----
routerAdd("GET", "/js/api/uncaught/{kind}", (e) => {
  switch (e.request.pathValue("kind")) {
    case "record": return e.json(200, e.app.findRecordById("jsrec", "nope"))
    case "collection": return e.json(200, e.app.findCollectionByNameOrId("nope"))
    case "query": return e.json(200, e.app.db().select("id").from("jsrec").where($dbx.exp("0")).one(new DynamicModel({ id: "" })))
    case "rethrown": try { e.app.findRecordById("jsrec", "nope") } catch (err) { throw err }
    case "wrapped": try { e.app.findRecordById("jsrec", "nope") } catch (err) { throw new Error(String(err)) }
    case "transaction": return e.app.runInTransaction((tx) => { tx.findRecordById("jsrec", "nope") })
    case "sql": return e.json(200, e.app.db().newQuery("SELECT nope").execute())
  }
})

// ---- the app's finders ----
routerAdd("GET", "/js/api/find", (e) => {
  const { attempt, describe } = require(`${__hooks}/lib/describe.js`)
  const c = e.app.findCollectionByNameOrId("jsrec")
  const titles = (list) => list.map((r) => r.getString("title"))
  const user = e.app.findFirstRecordByFilter("users", "email = {:e}", { e: "js-user@example.test" })
  return e.json(200, {
    missing: attempt(() => e.app.findRecordById("jsrec", "nope")),
    missingCollection: attempt(() => e.app.findRecordById("nope", "x")),
    byName: titles(e.app.findRecordsByFilter("jsrec", "title != {:t}", "-title", 10, 0, { t: "" })),
    byCollection: titles(e.app.findRecordsByFilter(c, "title ~ 'a'", "title", 1, 1)),
    noParams: titles(e.app.findRecordsByFilter("jsrec", "num > 0", "title", 0, 0)),
    twoArgs: attempt(() => titles(e.app.findRecordsByFilter("jsrec", "num > 0"))),
    emptyFilter: attempt(() => titles(e.app.findRecordsByFilter("jsrec", "", "title", 0, 0))),
    isArray: Array.isArray(e.app.findRecordsByFilter("jsrec", "num > 0", "", 0, 0)),
    badFilter: attempt(() => e.app.findRecordsByFilter("jsrec", "title ===", "", 0, 0)),
    badSort: attempt(() => e.app.findRecordsByFilter("jsrec", "num > 0", "-nope", 0, 0)),
    first: e.app.findFirstRecordByFilter("jsrec", "title = {:t}", { t: "alpha" }).getString("title"),
    firstMissing: attempt(() => e.app.findFirstRecordByFilter(c, "title = 'zzz'")),
    collectionMissing: attempt(() => e.app.findCollectionByNameOrId("nope")),
    collection: e.app.findCollectionByNameOrId("jsrec").name,
    byId: e.app.findCollectionByNameOrId(c.id).name,
    externalAuths: describe(e.app.findAllExternalAuthsByRecord(user)),
    userEmail: user.email(),
    byIds: attempt(() => titles(e.app.findRecordsByIds("jsrec", [e.app.findFirstRecordByFilter("jsrec", "title = 'alpha'").id])).length),
  })
})

// ---- collections ----
routerAdd("POST", "/js/api/collection", (e) => {
  const { attempt, describe } = require(`${__hooks}/lib/describe.js`)
  const users = e.app.findCollectionByNameOrId("users")
  const c = new Collection({
    type: "base", name: "jsnew", listRule: 'id != ""', viewRule: null,
    fields: [
      { type: "text", name: "t", max: 5 },
      { type: "number", name: "n", onlyInt: true },
      { type: "relation", name: "u", collectionId: users.id, maxSelect: 1, cascadeDelete: true },
    ],
    indexes: ["CREATE INDEX idx_jsnew_t ON jsnew (t)"],
  })
  c.fields.add(new BoolField({ name: "b" }))
  c.fields.add(new SelectField({ name: "s", values: ["x", "y"], maxSelect: 1 }))
  c.fields.add(new DateField({ name: "d" }))
  c.fields.add(new TextField({ name: "secret", max: 4000, hidden: true }))
  c.fields.add(new JSONField({ name: "j", maxSize: 100 }))
  c.fields.getByName("t").max = 10
  c.fields.removeByName("n")
  const before = {
    name: c.name, type: c.type, id: c.id, listRule: c.listRule, viewRule: c.viewRule, createRule: c.createRule,
    names: c.fields.map((f) => f.name + ":" + f.type()), length: c.fields.length, missingField: describe(c.fields.getByName("nope")),
    isNew: c.isNew(), indexes: describe(c.indexes), json: JSON.parse(JSON.stringify(c)), fieldsArray: Array.isArray(c.fields),
    first: describe(c.fields[0]), fieldNames: c.fields.fieldNames(),
  }
  e.app.save(c)
  const saved = e.app.findCollectionByNameOrId("jsnew")
  const after = {
    sameId: saved.id === c.id, isNew: c.isNew(), fields: saved.fields.map((f) => f.name), tmax: saved.fields.getByName("t").max,
    hidden: saved.fields.getByName("secret").hidden, values: describe(saved.fields.getByName("s").values),
  }
  e.app.delete(saved)
  return e.json(200, { before, after, gone: attempt(() => e.app.findCollectionByNameOrId("jsnew")) })
})
routerAdd("GET", "/js/api/users", (e) => {
  const { describe } = require(`${__hooks}/lib/describe.js`)
  const users = e.app.findCollectionByNameOrId("users")
  const read = () => ({
    authToken: users.authToken.duration, oauth2: users.oauth2.enabled, mappedName: users.oauth2.mappedFields.name,
    passwordAuth: users.passwordAuth.enabled, identityFields: describe(users.passwordAuth.identityFields),
    verificationSubject: users.verificationTemplate.subject, passwordMin: users.fields.getByName("password").min,
    authRule: users.authRule, manageRule: users.manageRule, listRule: users.listRule, mfa: users.mfa.enabled, otp: users.otp.length,
    providers: describe(users.oauth2.providers), alert: users.authAlert.enabled,
  })
  // a snapshot: goja reads a rule (a Go *string) as a live reference to the field, so a later change would show here
  const first = JSON.parse(JSON.stringify(read()))
  users.authToken.duration = 99
  users.oauth2.enabled = true
  users.oauth2.mappedFields.name = "name"
  users.passwordAuth.identityFields = ["email", "name"]
  users.verificationTemplate.subject = "Hi {APP_NAME}"
  users.fields.getByName("password").min = 10
  users.listRule = null
  users.manageRule = "id != ''"
  unmarshal({ passwordAuth: { enabled: false }, otp: { length: 6 }, mfa: { enabled: true } }, users)
  const changed = read()
  // not saved: a new copy has the stored values
  const again = e.app.findCollectionByNameOrId("users").authToken.duration
  return e.json(200, { first, changed, again })
})

// ---- settings ----
routerAdd("GET", "/js/api/settings", (e) => {
  const { describe } = require(`${__hooks}/lib/describe.js`)
  const s = e.app.settings()
  return e.json(200, {
    appName: s.meta.appName, appURL: s.meta.appURL, batch: s.batch.enabled, rules: describe(s.rateLimits.rules),
    rule0: s.rateLimits.rules[0].label, maxDays: s.logs.maxDays, cron: s.backups.cron, cronMaxKeep: s.backups.cronMaxKeep,
    headers: describe(s.trustedProxy.headers), leftmost: s.trustedProxy.useLeftmostIP, smtp: s.smtp.enabled, s3: s.s3.enabled,
  })
})
routerAdd("POST", "/js/api/settings", (e) => {
  const s = e.app.settings()
  s.meta.appName = "JS App"
  s.logs.maxDays = 7
  s.backups.cronMaxKeep = 5
  s.rateLimits.rules = [{ label: "/api/js", audience: "", duration: 10, maxRequests: 50 }, { label: "*:auth", audience: "@guest", duration: 3, maxRequests: 2 }]
  s.trustedProxy.headers = ["X-Real-IP"]
  e.app.save(s)
  let failed = null
  s.meta.appName = ""
  try { e.app.save(s) } catch (err) { failed = String(err) }
  s.meta.appName = "JS App"
  return e.json(200, { failed, rules: e.app.settings().rateLimits.rules.length })
})

// ---- DateTime, $os, unmarshal ----
routerAdd("GET", "/js/api/misc", (e) => {
  const { attempt, describe } = require(`${__hooks}/lib/describe.js`)
  const now = new DateTime()
  const d = new DateTime("2024-01-02 03:04:05.678Z")
  return e.json(200, {
    now: /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/.test(now.string()), d: describe(d), zero: new DateTime("").isZero(),
    unix: d.unix(), bad: attempt(() => new DateTime("not a date").string()), iso: new DateTime("2024-01-02T03:04:05Z").string(),
    env: $os.getenv("JSHOOKS_VAR"), noEnv: $os.getenv("JSHOOKS_NOT_SET"),
    unmarshalMap: attempt(() => { const x = {}; unmarshal({ a: 1 }, x); return x }),
  })
})

// $security (step 4): hashes, random strings by length and alphabet, a JWT made and read back, AES-GCM both ways,
// and the errors (a wrong key, a bad AES key size, a negative length)
routerAdd("GET", "/js/api/security", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const key = "abcdefghijklmnopqrstuvwxyz012345"
  const token = $security.createJWT({ sub: "u1", n: 7 }, "secret", 60)
  const claims = $security.parseJWT(token, "secret")
  return e.json(200, {
    md5: $security.md5("text"), sha256: $security.sha256("text"), sha512: $security.sha512("text"),
    hs256: $security.hs256("text", "secret"), hs512: $security.hs512("text", "secret"),
    equal: [$security.equal("a", "a"), $security.equal("a", "b")],
    random: [$security.randomString(12).length, /^[a-c]{4}$/.test($security.randomStringByRegex("[a-c]{4}")),
      $security.pseudorandomStringWithAlphabet(5, "x"), $security.randomStringWithAlphabet(3, "y")],
    jwt: [claims.sub, claims.n, claims.exp - Math.floor(Date.now() / 1000) >= 59, $security.parseUnverifiedJWT(token).sub],
    wrongKey: attempt(() => $security.parseJWT(token, "other")),
    roundTrip: $security.decrypt($security.encrypt("स्मृति", key), key),
    badKey: attempt(() => $security.encrypt("x", "short")),
    badText: attempt(() => $security.decrypt("not base64!", key)),
    negative: attempt(() => $security.randomString(-1)),
    badPattern: attempt(() => $security.randomStringByRegex("(")),
  })
})

// $app.db() and $dbx (step 4): a table made, rows written and read back into a DynamicModel, arrayOf and records, a
// query with {{table}}, [[column]] and {:name}, expressions built into SQL, a transaction, and the errors (no rows, bad
// SQL, a value that can't be scanned, a transaction that returns a value)
routerAdd("POST", "/js/api/dbx", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const db = $app.db()
  db.newQuery("CREATE TABLE jsdbx (id TEXT PRIMARY KEY NOT NULL, n INTEGER, f REAL, j JSON)").execute()
  try {
    const inserted = db.insert("jsdbx", { id: "a", n: 9007199254740991, f: 1.5, j: '{"k":[1,2]}' }).execute().rowsAffected()
    db.insert("jsdbx", { id: "b", n: null, f: null, j: null }).execute()
    const one = new DynamicModel({ id: "", n: 0, f: -0, j: {} })
    db.select("*").from("jsdbx").where($dbx.hashExp({ id: "a" })).one(one)
    const all = arrayOf(new DynamicModel({ id: "", n: nullInt(), j: nullObject() }))
    db.select("id", "n", "j").from("jsdbx").orderBy("id DESC").all(all)
    const ids = arrayOf("")
    db.newQuery("SELECT [[id]] FROM {{jsdbx}} WHERE [[n]] IS NULL OR [[n]] > {:min} ORDER BY [[id]]").bind({ min: 5 }).column(ids)
    const supers = arrayOf(new Record)
    $app.recordQuery("_superusers").all(supers)
    $app.runInTransaction((tx) => {
      tx.db().update("jsdbx", { f: 2.5 }, $dbx.hashExp({ id: "b" })).execute()
    })
    const after = new DynamicModel({ f: nullFloat() })
    db.select("f").from("jsdbx").where($dbx.hashExp({ id: "b" })).one(after)
    const built = db.select("id").from("jsdbx")
      .where($dbx.and($dbx.like("id", "a"), $dbx.not($dbx.in("n", 1, 2)), $dbx.between("f", 0, 9)))
      .orderBy("id").limit(3).build()
    return e.json(200, {
      inserted, one, all, ids, after, seen: [one.n, one.j.k, all.length, all[0].id, all[1].n, ids.join(",")],
      supers: [supers.length > 0, supers[0].collection().name, supers[0].isNew(), typeof supers[0].email()],
      sql: built.sql(), params: built.params(),
      noRows: attempt(() => db.select("id").from("jsdbx").where($dbx.hashExp({ id: "none" })).one(new DynamicModel({ id: "" }))),
      badSql: attempt(() => db.newQuery("SELECT nope FROM jsdbx").execute()),
      badScan: attempt(() => db.select("id").from("jsdbx").where($dbx.hashExp({ id: "a" })).one(new DynamicModel({ id: 0 }))),
      txReturn: attempt(() => $app.runInTransaction(() => 5)),
    })
  } finally {
    db.newQuery("DROP TABLE jsdbx").execute()
  }
})

// a Go panic from $dbx (an unexported DynamicModel field) can't be caught by the script: PocketBase's panic recovery
// answers it
routerAdd("GET", "/js/api/dbx-panic", (e) => {
  try {
    new DynamicModel({ _a: "x" })
  } catch (err) {
    return e.string(200, "caught: " + err)
  }
  return e.string(200, "no panic")
})

// a builder's model() (dbx's ModelQuery: a DynamicModel's table is "" and its "id" key the primary key) and its
// queryBuilder() (the SQLite builder's clauses)
routerAdd("POST", "/js/api/dbx-model", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const db = $app.db()
  db.createTable("", { id: "INTEGER PRIMARY KEY", s: "TEXT", n: "REAL" }).execute()
  try {
    const a = new DynamicModel({ id: 0, s: "a", n: 1.5 })
    db.model(a).insert()
    const b = new DynamicModel({ id: nullInt(), s: "b", n: 2 })
    db.model(b).exclude("N").insert()
    a.s = "changed"
    a.n = 9
    db.model(a).update("S")
    db.model(b).delete()
    const found = new DynamicModel({ id: 0, s: "", n: nullFloat() })
    db.select().from("").model(a.id, found)
    const rows = arrayOf(new DynamicModel({ id: 0, s: nullString(), n: nullFloat() }))
    db.select().from("").orderBy("id").all(rows)
    const qb = db.queryBuilder()
    const params = {}
    return e.json(200, {
      ids: [a.id, b.id], found, rows,
      sql: [
        qb.buildSelect(["a", "t.b", "c AS x"], true, ""),
        qb.buildFrom(["t", "(SELECT 1) sub"]),
        qb.buildJoin([{ join: "INNER JOIN", table: "b x", on: $dbx.exp("x.a = 1") }], {}),
        qb.buildWhere($dbx.hashExp({ a: 1, b: [2, 3] }), params),
        qb.buildOrderByAndLimit("SELECT 1", ["a", "b desc"], 5, 2),
        qb.combineUnion("SELECT 1", qb.buildUnion([{ all: true, query: db.newQuery("SELECT 2") }], {})),
      ],
      params, qb: JSON.stringify(qb),
      notStruct: attempt(() => db.model({}).insert()),
      noPk: attempt(() => db.model(new DynamicModel({ s: "x" })).update()),
      badArg: attempt(() => qb.buildFrom("t")),
      // without FROM the table is the target's, and a DynamicModel's is "": none is added
      noFrom: attempt(() => db.select().all(arrayOf(new DynamicModel({ id: 0 })))),
    })
  } finally {
    db.dropTable("").execute()
  }
})

// ---- mails: MailerMessage, $app.newMailClient(), $mails (B9 phase 2 step 4) ----
// No mail leaves: for a "[jshooks]" subject the hook prints what it sees and answers without e.next(), or throws.
// A handler runs in a VM of its own, so what it throws comes back to the script through send() from another VM.
onMailerSend((e) => {
  const m = e.message
  if (!m || !m.subject.startsWith("[jshooks]")) return e.next()
  console.log("mailer send:", m.subject, String(m.from), JSON.stringify(m.to), JSON.stringify(m.headers), typeof e.mailer.send)
  if (m.subject.includes("throw-type")) return m.nothing.here
  if (m.subject.includes("throw-custom")) {
    const err = new Error("custom failed")
    err.name = "MailError"
    throw err
  }
  if (m.subject.includes("throw-range")) throw new RangeError("range failed")
  if (m.subject.includes("throw-object")) throw { code: 7, nested: { a: [1, 2] } }
  if (m.subject.includes("throw-string")) throw "plain failure"
  if (m.subject.includes("throw-api")) throw new BadRequestError("refused by the mailer hook", { to: new ValidationError("bad_to", "Bad recipient.") })
  if (m.subject.includes("throw")) throw new Error("mailer hook failed")
})

onRecordCreate((e) => {
  if (e.record.getString("title") === "throw-save") throw new Error("record hook failed")
  e.next()
}, "jsother")

routerAdd("POST", "/js/api/mails", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const client = $app.newMailClient()
  const message = new MailerMessage({
    from: { address: "from@example.test", name: "From Name" },
    to: [{ address: "to@example.test" }],
    subject: "[jshooks] hello",
    html: "<p>hi</p>",
    headers: { "X-Test": "1" },
  })
  message.cc = [{ address: "cc@example.test", name: "Cc" }]
  message.to.push({ address: "to2@example.test", name: "To Two" })
  const send = (subject) => {
    try {
      client.send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "[jshooks] " + subject }))
      return "sent"
    } catch (err) {
      if (err === null || typeof err !== "object") return [typeof err, String(err)]
      // the engines word their own TypeErrors differently
      return [err.name === "TypeError" ? "TypeError" : String(err), err.name, err.name === "TypeError" ? "" : err.message, require(`${__hooks}/lib/describe.js`).stable(err)]
    }
  }
  return e.json(200, {
    message,
    parts: [message.to.length, message.to[1].name, String(message.from), message.subject, message.headers["X-Test"]],
    client: [typeof client.send, JSON.stringify(client)],
    sent: attempt(() => client.send(message)),
    thrown: ["throw", "throw-type", "throw-custom", "throw-range", "throw-object", "throw-string", "throw-api"].map(send),
    save: attempt(() => $app.save(new Record($app.findCollectionByNameOrId("jsother"), { title: "throw-save" }))),
    mails: Object.keys($mails).sort().map((k) => k + "/" + $mails[k].length),
    notAuth: attempt(() => $mails.sendRecordVerification($app, new Record($app.findCollectionByNameOrId("jsother")))),
  })
})

// the hook's error, not caught: the route's error is the handler's own (its position in the log)
routerAdd("POST", "/js/api/mails-uncaught", (e) => {
  $app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "[jshooks] throw" }))
  return e.string(200, "not reached")
})

// $http.send and FormData (B9 phase 2 step 4), sent back to this server: the health answer, FormData, legacy data and
// a text body to the echo routes, FormData's methods, and the errors of a refused connection, an unsupported scheme
// and a parameter that isn't an object
routerAdd("POST", "/js/api/http", (e) => {
  const base = e.requestInfo().body.base
  const pick = (res) => ({
    status: res.statusCode, type: res.headers["Content-Type"], json: res.json, raw: res.raw.length, body: res.body.length,
    cookies: Object.keys(res.cookies), keys: Object.keys(res),
  })
  const fail = (fn) => {
    try {
      fn()
      return "no error"
    } catch (err) {
      return [String(err), JSON.stringify(err)]
    }
  }
  const fd = new FormData()
  fd.append("title", "hello")
  fd.append("tags", "a")
  fd.append("tags", "b")
  fd.set("n", 5)
  return e.json(200, {
    health: pick($http.send({ url: base + "/api/health" })),
    form: pick($http.send({ url: base + "/js/api/http-echo?x=1", method: "post", body: fd, headers: { "X-Test": "yes" } })),
    data: pick($http.send({ url: base + "/js/api/http-echo", method: "PUT", data: { a: [1, "x"], b: { c: true } }, headers: { "content-type": "application/json" } })),
    text: pick($http.send({ url: base + "/js/api/http-echo", method: "PATCH", body: "plain text", headers: { "content-type": "text/plain" } })),
    formData: [fd.has("tags"), fd.getAll("tags"), fd.get("n"), fd.keys().sort(), Object.keys(fd).join(","), typeof FormData, Object.keys($http).join(",")],
    refused: fail(() => $http.send({ url: "http://127.0.0.1:1/", timeout: 10 })),
    scheme: fail(() => $http.send({ url: "ftp://example.test/" })),
    notMap: fail(() => $http.send("x")),
  })
})

// the echo routes: what a request sent by $http.send arrived as
routerAdd("POST", "/js/api/http-echo", (e) => {
  const info = e.requestInfo()
  return e.json(200, { method: e.request.method, type: String(info.headers.content_type).split(";")[0], agent: info.headers.user_agent, test: info.headers.x_test, query: info.query, body: info.body })
})

routerAdd("PUT", "/js/api/http-echo", (e) => {
  const info = e.requestInfo()
  return e.json(200, { method: e.request.method, type: String(info.headers.content_type).split(";")[0], agent: info.headers.user_agent, test: info.headers.x_test, query: info.query, body: info.body })
})

routerAdd("PATCH", "/js/api/http-echo", (e) => {
  const info = e.requestInfo()
  return e.json(200, { method: e.request.method, type: String(info.headers.content_type).split(";")[0], agent: info.headers.user_agent, test: info.headers.x_test, query: info.query, body: info.body })
})

// $filesystem and file values (B9 phase 2 step 4): the app's storage through $app.newFilesystem() (upload, read,
// list, attributes, a file uploaded again, copy, delete), the file constructors, toString, toBytes, readerToString,
// and the errors of a missing key and a reader that isn't one
routerAdd("POST", "/js/api/files", (e) => {
  const fail = (fn) => {
    try {
      return fn()
    } catch (err) {
      return "throws " + String(err)
    }
  }
  const short = (name) => name.replace(/_[a-z0-9]{10}\./, "_<r>.").replace(/^[a-z0-9]{10,11}_<r>/, "<short>_<r>")
  const fs = $app.newFilesystem()
  try {
    fs.upload("hello files", "jsfs/a.txt")
    const f = $filesystem.fileFromBytes("from bytes", "Notes One.txt")
    fs.uploadFile(f, "jsfs/" + f.name)
    const r = fs.getReader("jsfs/a.txt")
    let read
    try {
      read = [toString(r, 5), readerToString(r, 3), toString(r), r.size(), r.contentType()]
    } finally {
      r.close()
    }
    const attrs = fs.attributes("jsfs/" + f.name)
    const again = fs.getReuploadableFile("jsfs/" + f.name, false)
    fs.uploadFile(again, "jsfs/copy/" + again.name)
    fs.copy("jsfs/a.txt", "jsfs/b.txt")
    const listed = fs.list("jsfs/").map((o) => [short(o.key), o.size, o.isDir])
    const deleted = fs.deletePrefix("jsfs/").map(String)
    return e.json(200, {
      read,
      file: [short(f.name), f.originalName, f.size, Object.keys(f), Object.keys(f.asMap()).sort().map((k) => k + "=" + short(String(f.asMap()[k])))],
      attrs: [attrs.contentType, attrs.size, attrs.metadata, Object.keys(attrs)],
      again: [short(again.name), again.originalName, typeof again.reader],
      listed,
      deleted,
      after: [fs.exists("jsfs/a.txt"), fs.isEmptyDir("jsfs")],
      bytes: [toBytes("ab"), toBytes(null), toBytes([300, 1.7, true, "7"]), toBytes({ b: 1, a: [2] }), toString({ b: 1, a: [2] }), toString(new Uint8Array([104, 105]))],
      missing: fail(() => fs.getReader("jsfs/none.txt")).replace(/\S*[\\/]storage[\\/]/, "<storage>/"),
      notReader: fail(() => readerToString("abc")),
      path: fail(() => toString($filesystem.fileFromPath(__hooks + "/nope.txt").reader.open())),
      keys: Object.keys($filesystem),
    })
  } finally {
    fs.close()
  }
})

// e.findUploadedFiles: the uploads of a multipart request, stored through $app.newFilesystem() and read back, and the
// error for a key with no files
routerAdd("POST", "/js/api/uploads", (e) => {
  const files = e.findUploadedFiles("doc")
  const fs = $app.newFilesystem()
  try {
    // A reader is closed after use: gocloud prints "A blob.Reader ... was never closed" when Go's garbage collector
    // finds an open one, at a moment of its own.
    const stored = files.map((f) => {
      fs.uploadFile(f, "jsup/" + f.name)
      const r = fs.getReader("jsup/" + f.name)
      try {
        return [f.originalName, f.size, f.name.replace(/_[a-z0-9]{10}\./, "_<r>."), toString(r), fs.attributes("jsup/" + f.name).contentType]
      } finally {
        r.close()
      }
    })
    fs.deletePrefix("jsup/")
    let missing
    try {
      e.findUploadedFiles("none")
      missing = "no error"
    } catch (err) {
      missing = [String(err), JSON.stringify(err)]
    }
    return e.json(200, { count: files.length, stored, title: e.requestInfo().body.title, missing })
  } finally {
    fs.close()
  }
})
// $os and $filepath (B9 phase 2 step 4, part 6), with results that read the same on every OS: files written, read,
// listed, walked, renamed and removed in a folder of their own, os.FileInfo, a modification time, os.Root and dirFS,
// and the errors' Go values
routerAdd("POST", "/js/api/os", (e) => {
  const fail = (fn) => {
    try {
      return fn()
    } catch (err) {
      return "throws " + String(err)
    }
  }
  const dir = $filepath.join($os.tempDir(), "jshooks-os-" + $security.randomString(10))
  const rel = (p) => $filepath.toSlash($filepath.rel(dir, p))
  $os.mkdirAll($filepath.join(dir, "sub", "deep"), 0o755)
  try {
    $os.writeFile($filepath.join(dir, "a.txt"), "file a", 0o644)
    $os.writeFile($filepath.join(dir, "sub", "b.md"), [104, 105], 0o644)
    $os.writeFile($filepath.join(dir, "sub", "deep", "c.txt"), toBytes("cee"), 0o644)
    const info = $os.stat($filepath.join(dir, "a.txt"))
    const t = info.modTime()
    const walked = []
    $filepath.walk(dir, (path, i, err) => {
      walked.push([rel(path), i.isDir(), i.isDir() ? 0 : i.size()])
    })
    const walkedDir = []
    $filepath.walkDir(dir, (path, d, err) => {
      walkedDir.push([rel(path), rel(path) === "." ? "<the folder>" : d.name(), d.isDir(), d.type().isDir()])
    })
    $os.rename($filepath.join(dir, "a.txt"), $filepath.join(dir, "renamed.txt"))
    $os.truncate($filepath.join(dir, "renamed.txt"), 4)
    const root = $os.openRoot(dir)
    let rooted
    try {
      root.writeFile("r.txt", "in root", 0o644)
      rooted = [toString(root.readFile("r.txt")), root.stat("sub").isDir(), fail(() => root.readFile("../x")), Object.keys(root).length]
    } finally {
      root.close()
    }
    let missing
    try {
      $os.readFile($filepath.join(dir, "missing.txt"))
    } catch (err) {
      missing = [String(err).startsWith("GoError: open "), err.name, err.value.op, rel(err.value.path), typeof err.value.err, Object.keys(err.value)]
    }
    const result = {
      paths: [$filepath.base("a/b.txt"), $filepath.ext("a/b.txt"), $filepath.toSlash($filepath.join("a", "b", "..", "c")), $filepath.toSlash($filepath.clean("a//b/./c/..")),
        $filepath.isAbs(dir), $filepath.match("*.txt", "b.txt"), fail(() => $filepath.match("[", "x")), $filepath.toSlash($filepath.dir("a/b/c"))],
      read: [toString($os.readFile($filepath.join(dir, "renamed.txt"))), toString($os.readFile($filepath.join(dir, "sub", "b.md")))],
      info: [info.name(), info.size(), info.isDir(), info.mode().isRegular(), info.mode().isDir(), typeof info.sys()],
      time: [Object.keys(t).length, typeof t.unix(), t.unix() > 1700000000, String(t.utc().location()), String(t.sub(t)), t.add(1500000000).sub(t).seconds(),
        t.utc().truncate(86400000000000).hour(), t.equal(t.utc())],
      walked,
      walkedDir,
      listed: $os.readDir(dir).map((d) => [d.name(), d.isDir()]),
      rooted,
      dirFS: [toString($os.dirFS(dir).readFile("sub/b.md")), fail(() => $os.dirFS(dir).readFile("../x"))],
      missing,
      removed: [$os.remove($filepath.join(dir, "renamed.txt")), fail(() => $os.stat($filepath.join(dir, "renamed.txt")).name()).startsWith("throws GoError: ")],
      env: [typeof $os.getenv("PATH"), $os.getenv("JSHOOKS_NOT_SET"), Array.isArray($os.args)],
      keys: [Object.keys($os), Object.keys($filepath)],
    }
    return e.json(200, result)
  } finally {
    $os.removeAll(dir)
  }
})

// $os.cmd and $os.exec (part 6): node, found on PATH, run with arguments, a folder, an environment and a file as its
// input; its output, an exit code and its error value, the process state, and an executable that isn't there
routerAdd("POST", "/js/api/exec", (e) => {
  const dir = $filepath.join($os.tempDir(), "jshooks-exec-" + $security.randomString(10))
  $os.mkdirAll(dir, 0o755)
  try {
    const out = toString($os.cmd("node", "-e", "process.stdout.write('out:' + process.argv.slice(1).join(','))", "a", "b c").output())
    let exit
    try {
      $os.exec("node", "-e", "process.stderr.write('bad'); process.exit(3)").output()
    } catch (err) {
      exit = [String(err), err.name, err.value.exitCode(), err.value.success(), toString(err.value.stderr), String(err.value.processState)]
    }
    const c = $os.cmd("node", "-e", "process.stdout.write(require('path').basename(process.cwd()) + '|' + process.env.JSHOOKS_EXEC)")
    c.dir = dir
    c.env = c.environ().concat(["JSHOOKS_EXEC=set"])
    const inDir = toString(c.output()) === $filepath.base(dir) + "|set"
    $os.writeFile($filepath.join(dir, "in.txt"), "piped in", 0o644)
    const input = $os.openInRoot(dir, "in.txt")
    let upper
    try {
      const u = $os.cmd("node", "-e", "let s = ''; process.stdin.on('data', (d) => s += d); process.stdin.on('end', () => process.stdout.write(s.toUpperCase()))")
      u.stdin = input
      upper = toString(u.output())
    } finally {
      input.close()
    }
    const r = $os.cmd("node", "-e", "")
    r.run()
    const state = [r.processState.exitCode(), r.processState.exited(), r.processState.success(), String(r.processState), r.process.pid > 0]
    let missing
    try {
      $os.cmd("jshooks-no-such-program").run()
    } catch (err) {
      missing = [String(err).replace(/%PATH%|\$PATH/, "<PATH>"), Object.keys(err.value), err.value.name]
    }
    let twice
    try {
      r.run()
    } catch (err) {
      twice = String(err)
    }
    return e.json(200, { out, exit, inDir, upper, state, missing, twice })
  } finally {
    $os.removeAll(dir)
  }
})

// $template (part 7): PocketBase's template registry on Go's html/template: a page and its layout from files and from
// $os.dirFS, escaping in text, attributes, URLs, srcset, scripts and styles, the raw func, printf and range, a record,
// a date, and parse, escape, execution and file errors
routerAdd("POST", "/js/api/template", (e) => {
  const fail = (fn) => {
    try {
      return fn()
    } catch (err) {
      return "throws " + String(err)
    }
  }
  const dir = $filepath.join($os.tempDir(), "jshooks-tpl-" + $security.randomString(10))
  $os.mkdirAll($filepath.join(dir, "views"), 0o755)
  try {
    $os.writeFile($filepath.join(dir, "views", "layout.html"), '{{define "base"}}<html><title>{{.title}}</title><body>{{block "content" .}}{{end}}</body></html>{{end}}', 0o644)
    $os.writeFile($filepath.join(dir, "views", "page.html"), '{{template "base" .}}{{define "content"}}<a href="{{.link}}" title="{{.title}}">{{.title}}</a><script>var data = {{.data}};</script>{{end}}', 0o644)
    const data = { title: 'Tom & "Jerry" <b>', link: "javascript:alert(1)", data: { n: 1, s: "</script>" } }
    const files = $template.loadFiles($filepath.join(dir, "views", "page.html"), $filepath.join(dir, "views", "layout.html")).render(data)
    const fromFS = $template.loadFS($os.dirFS(dir), "views/page.html", "views/layout.html").render(data)
    const contexts = $template.loadString('<p style="color: {{.c}}" data-x={{.v}}>{{.v}}</p><img srcset="{{.u}} 2x"><a href="/q?x={{.v}}">{{raw .h}}</a>{{printf "%05.1f %q" .f .v}} {{len .list}} {{index .list 1}}{{range $i, $x := .list}} {{$i}}={{$x}}{{end}}')
      .render({ c: "expression(x)", v: "a b&c", u: "javascript:x", h: "<i>raw</i>", f: 3.14159, list: ["x", "y"] })
    const rec = new Record($app.findCollectionByNameOrId("_superusers"))
    rec.set("email", "tpl@example.com")
    const record = $template.loadString("{{.r.Email}} {{.r.Collection.Name}} <script>var e = {{.r.Email}};</script>").render({ r: rec })
    const date = $template.loadString('{{.d.UTC.Year}} {{.d.UTC.Month}} {{.d.UTC.Format "2006-01-02 15:04"}}').render({ d: new Date("2026-03-04T05:06:07Z") })
    const errors = [
      fail(() => $template.loadString("{{.x").render({})),
      fail(() => $template.loadString('<a href="{{.x}}').render({ x: 1 })),
      fail(() => $template.loadString("{{.x.y}}").render({ x: 5 })),
      fail(() => $template.loadFiles($filepath.join(dir, "missing.html")).render({})),
      fail(() => $template.loadFS($os.dirFS(dir), "*.txt").render({})),
    ].map((s) => s.replaceAll(dir, "<dir>"))
    return e.json(200, { files, fromFS, contexts, record, date, errors })
  } finally {
    $os.removeAll(dir)
  }
})

// ---- record request hooks ----
onRecordCreateRequest((e) => {
  console.log("create request:", e.collection.name, e.record.isNew(), e.record.getString("title"), e.hasSuperuserAuth(), e.auth ? e.auth.collection().name : null)
  if (e.record.getString("title") === "hook-me") e.record.set("title", "changed by the hook")
  e.next()
  console.log("created:", e.record.isNew(), e.record.id.length, e.record.getString("title"))
}, "jsrec")
onRecordUpdateRequest((e) => {
  const base = String((e.requestInfo().body || {}).base || "")
  console.log("update request:", e.record.original().getString("title"), "->", e.record.getString("title"), "base:", base)
  if (base === "conflict") throw new ApiError(409, "Changed elsewhere.", { base: new ValidationError("conflict", "The server copy changed.") })
  e.next()
}, "jsrec")
onRecordViewRequest((e) => {
  console.log("view request:", e.record.id === e.request.pathValue("id"), e.collection.name)
  e.next()
}, "jsrec")
onRecordsListRequest((e) => {
  console.log("list request:", e.collection.name, e.records.length, e.result.totalItems, e.result.page, e.result.perPage)
  e.next()
}, "jsrec")
onRecordDeleteRequest((e) => {
  console.log("delete request:", e.record.getString("title"))
  if (e.record.getString("title") === "keep") throw new BadRequestError("Can't delete this one.")
  e.next()
}, "jsrec")

// ---- record model hooks ----
onRecordUpdate((e) => {
  const was = e.record.original().getString("title"), now = e.record.getString("title")
  console.log("update:", e.type, was, "->", now)
  if (now === "stamp") e.record.set("when", new DateTime("2031-01-01 00:00:00.000Z"))
  e.next()
  console.log("after update:", e.record.getString("when"))
}, "jsrec")
onRecordAfterCreateSuccess((e) => {
  console.log("after create success:", e.type, e.record.getString("title"), e.record.isNew())
  e.next()
}, "jsrec")

// ---- the request and response helpers ----
routerAdd("POST", "/js/api/request", (e) => {
  const fail = (fn) => { try { return fn() } catch (err) { return "throws " + String(err) } }
  const cookies = (list) => list.map((c) => c.name + "=" + c.value)
  e.setCookie(new Cookie({ name: "seen", value: "1", path: "/", maxAge: 60, httpOnly: true }))
  const out = {
    form: [e.request.formValue("x"), e.request.postFormValue("x"), e.request.formValue("z"), e.request.postFormValue("z"), e.request.form.get("y")],
    cookie: fail(() => e.request.cookie("q").value),
    missing: fail(() => e.request.cookie("none")),
    cookies: cookies(e.request.cookies()),
    named: cookies(e.request.cookiesNamed("a")),
    noAuth: e.request.basicAuth(),
    noFile: fail(() => e.request.formFile("doc")),
    body: readerToString(e.request.body),
    set: e.response.header().get("Set-Cookie"),
    expires: new Cookie({ name: "e", value: "a b", expires: new Date(Date.UTC(2030, 0, 2, 3, 4, 5)) }).string(),
  }
  e.request.setBasicAuth("x", "y:z")
  out.auth = e.request.basicAuth()
  out.http11 = e.request.protoAtLeast(1, 1)
  return e.json(200, out)
})

routerAdd("POST", "/js/api/multipart", (e) => {
  const [file, header] = e.request.formFile("doc")
  const text = readerToString(file)
  file.close()
  return e.json(200, { title: e.request.formValue("title"), text, name: header.filename, size: header.size,
    keys: Object.keys(e.request.multipartForm.value), files: e.request.multipartForm.file.doc.length, uploaded: e.findUploadedFiles("doc").length })
})

routerAdd("POST", "/js/api/bind", (e) => {
  const fail = (fn) => { try { return fn() } catch (err) { return "throws " + String(err).replace("json: unable to ", "json: cannot ") } }
  const a = new DynamicModel({ title: "", count: 0, tags: [], nested: {} })
  const b = new DynamicModel({ title: "" })
  e.bindBody(a)
  e.bindBody(b)
  const bad = fail(() => e.bindBody(new DynamicModel({ flag: false })))
  return e.json(200, { a, b, bad, plain: fail(() => e.bindBody({})) })
})

routerAdd("GET", "/js/api/answer/{kind}", (e) => {
  switch (e.request.pathValue("kind")) {
    case "xml": return e.xml(201, ["a<b>&", 5, 1.5, true])
    case "xml-map":
      try { return e.xml(200, { a: 1 }) } catch (err) { return e.string(500, "throws " + String(err)) }
    case "stream": {
      const f = $os.openInRoot(__hooks + "/lib", "data.json")
      try { return e.stream(202, "text/x-data", f) } finally { f.close() }
    }
    case "flush":
      e.flush()
      e.response.writeHeader(203)
      e.response.write("after the flush")
      return null
    case "file": return e.fileFS($os.dirFS(__hooks + "/lib"), "data.json")
    default: return e.fileFS($os.dirFS(__hooks), "none.txt")
  }
})

// ---- the rest of $app (step 4, part 10) ----
routerAdd("POST", "/js/api/find", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const users = $app.findCollectionByNameOrId("users")
  const rec = $app.findFirstRecordByData("jsrec", "title", "alpha")
  const user = $app.findRecordById("users", rec.getString("rel"))
  const info = (auth, data) => new RequestInfo(Object.assign(auth ? { auth } : {}, data || {}))
  const errs = $app.expandRecord(rec, ["rel", "nope"], (field, ids) => $app.findRecordsByIds(field.collectionId, ids))
  const token = user.newFileToken()
  $app.save(new Record($app.findCollectionByNameOrId("_mfas"), { id: "jsmfa0000000001", collectionRef: users.id, recordRef: user.id, method: "otp" }))
  const mfa = $app.findMFAById("jsmfa0000000001")
  const mfas = [$app.findAllMFAsByRecord(user).length, mfa.method(), mfa.hasExpired(60000000000), mfa.recordRef() === user.id]
  $app.deleteAllMFAsByRecord(user)
  mfa.hide("created", "updated", "recordRef", "collectionRef")
  return e.json(200, {
    mfas, mfa, info: info(null, { body: { n: 1, l: [1] }, query: { q: "1" }, method: "PUT" }),
    count: [$app.countRecords("jsrec"), $app.countRecords("jsrec", $dbx.exp("title = {:t}", { t: "beta" })), $app.countRecords(users, null) > 0],
    all: $app.findAllRecords("jsrec", $dbx.in("title", "alpha", "beta")).map((r) => r.getString("title")).sort(),
    filtered: $app.findRecordById("jsrec", rec.id, (q) => { q.andWhere($dbx.hashExp({ title: "alpha" })) }).getString("title"),
    filterThrows: attempt(() => $app.findRecordById("jsrec", rec.id, () => { throw new ForbiddenError("not this one") })),
    token: [$app.findAuthRecordByToken(token, "file").id === user.id, attempt(() => $app.findAuthRecordByToken(token, "auth"))],
    expand: [rec.expandedOne("rel").id === user.id, Object.keys(errs), String(errs.nope), rec.expandedAll("nope")],
    access: [$app.canAccessRecord(rec, info(user), "rel = @request.auth.id"), $app.canAccessRecord(rec, info(null), "rel = @request.auth.id"),
      $app.canAccessRecord(rec, info(null, { body: { n: 5 } }), "@request.body.n = 5"), $app.canAccessRecord(rec, info(user), null),
      attempt(() => $app.canAccessRecord(rec, info(user), "nope = 1"))],
    modifiers: rec.replaceModifiers({ "num+": 2, title: "x" }),
    raw: [rec.getRaw("title"), rec.getRaw("flag"), rec.getRaw("many"), rec.pk() === rec.id],
    origins: $app.findAllAuthOriginsByRecord(user).length,
    noMfa: attempt(() => $app.findMFAById("nope")),
  })
})

routerAdd("POST", "/js/api/tables", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  $app.saveView("jsview", "SELECT id, title FROM jsrec;")
  const view = [$app.hasTable("jsview"), $app.tableColumns("jsview")]
  $app.deleteView("jsview")
  $app.importCollections([{ id: "jsimported00001", name: "jsimported", type: "base", fields: [{ name: "a", type: "text" }] }], false)
  const imported = $app.findCollectionByNameOrId("jsimported")
  const out = {
    view, dropped: $app.hasTable("jsview"), columns: $app.tableColumns("jsimported"), info: $app.tableInfo("jsimported"),
    indexes: $app.tableIndexes("jsimported"), noTable: attempt(() => $app.tableInfo("nope")),
    fields: $app.createViewFields("SELECT id, title, count(*) as total FROM jsrec").map((f) => [f.name, f.type()]),
    badView: attempt(() => $app.createViewFields("SELECT title FROM jsrec")),
    sample: $app.dryRunView("SELECT id, title FROM jsrec WHERE title = 'alpha'", 1).sample.map((r) => r.getString("title")),
    unique: [$app.isCollectionNameUnique("JSREC"), $app.isCollectionNameUnique("free")],
    badImport: attempt(() => $app.importCollections([{ name: "b ad", type: "base" }], false)),
  }
  $app.delete(imported)
  return e.json(200, out)
})

routerAdd("POST", "/js/api/app", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const seen = []
  $app.runInTransaction((tx) => {
    tx.txInfo().onComplete((err) => { seen.push("done " + err) })
    seen.push([tx.isTransactional(), $app.isTransactional()])
  })
  const rolledBack = attempt(() => $app.runInTransaction((tx) => {
    tx.txInfo().onComplete((err) => { seen.push(String(err).split("\n")[0]) })
    throw new BadRequestError("stop")
  }))
  const ctx = new TimeoutContext(60, new Context(null, "k", "v"))
  const live = [ctx.value("k"), ctx.err(), $app.withContext(ctx).countRecords("jsrec") > 0]
  ctx.cancel()
  const cron = $app.cron()
  cron.add("js_app_job", "0 0 1 1 *", () => { $app.store().set("js_app_job", "ran") })
  const job = cron.jobs().find((j) => j.id() === "js_app_job")
  job.run()
  cron.remove("js_app_job")
  $app.auxDB().insert("_logs", { id: "jslogrow0000001", created: "2020-01-02 03:04:05.678Z", level: 4, message: "js row", data: '{"a":1}' }).execute()
  const log = $app.findLogById("jslogrow0000001")
  const mine = $dbx.hashExp({ message: "js row" })
  const logs = [log, log.data.get("a"), $app.countLogs(mine), $app.logsStats(mine)]
  $app.auxDelete(log)
  const message = new SubscriptionMessage({ name: "n", data: "hi" })
  return e.json(200, {
    seen, rolledBack, live, canceled: attempt(() => $app.withContext(ctx).countRecords("jsrec")),
    job: [job, $app.store().get("js_app_job")], badJob: attempt(() => cron.add("x", "nope", () => {})), logs, left: $app.countLogs(mine),
    zone: [new Timezone("UTC").string(), new Timezone("nope").string(), new DateTime("2024-07-02 03:04:05", "UTC").time().format("2006-01-02 15:04")],
    broker: [$app.subscriptionsBroker().totalClients(), attempt(() => $app.subscriptionsBroker().clientById("nope")), message],
    hooks: typeof $app.unsafeWithoutHooks().save,
  })
})

// ---- the last pieces (part 11): Buffer, hooks bound on $app, field and collection methods, contexts, $apis helpers ----
const extrasHook = $app.onRecordCreate("jsextras")
extrasHook.bindFunc((e) => { e.record.set("trail", e.record.getString("trail") + "a"); return e.next() })
extrasHook.bind({ id: "js_extras_first", priority: -1, func: (e) => { e.record.set("trail", e.record.getString("trail") + "b"); return e.next() } })
extrasHook.bind({ id: "js_extras_gone", func: () => { throw new Error("unbound") } })
extrasHook.unbind("js_extras_gone")

routerAdd("POST", "/js/api/extras", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const made = new Collection({ name: "jsextras", type: "base", fields: [{ name: "trail", type: "text" }, { name: "tags", type: "select", values: ["a", "b"], maxSelect: 2 }] })
  $app.save(made)
  const rec = new Record(made, { tags: ["a"] })
  $app.save(rec)
  const field = (name) => made.fields.getByName(name)
  field("tags").findSetter("tags+")(rec, "b")
  const over = new TimeoutContext(60)
  over.cancel()
  const ids = arrayOf("")
  $app.logger().warnContext(new Context(), "js extras warning", "k", 1)
  const form = new RecordUpsertForm($app, new Record(made))
  let inside = 0
  form.drySubmit((txApp) => { inside = txApp.countRecords("jsextras") })
  const b = Buffer.from("h\u00e9llo")
  const out = {
    trail: rec.getString("trail"), tags: rec.get("tags"),
    fields: [field("id").columnType($app), field("tags").columnType($app), field("tags").isMultiple(), field("trail").findGetter, attempt(() => field("tags").validateValue($app, new Record(made, { tags: ["zz"] })))],
    settings: attempt(() => new TextField({ name: "x", pattern: "(" }).validateSettings($app, made)),
    exported: [Object.keys(made.dbExport($app)).sort(), Object.keys($app.settings().dbExport($app)).sort(), $app.settings().lastSavedPK()],
    query: [attempt(() => $app.db().select("id").from("jsextras").withContext(over).column(ids)), $app.db().newQuery("SELECT 1").withContext(new Context(null, "k", "v")).context().value("k")],
    dry: [inside, $app.countRecords("jsextras")],
    buffer: [b.toString("hex"), b.toString("base64"), b.length, b instanceof Uint8Array, Buffer.concat([b, Buffer.from([33])]).toString(), Buffer.from("616263", "hex").readUInt16BE(1),
      attempt(() => Buffer.from("a").toString("nope")), attempt(() => Buffer.alloc(2).readInt32LE())],
    commands: [typeof $app.rootCmd.addCommand, $app.rootCmd.commands().some((c) => c.name() === "superuser")],
  }
  $app.delete(made)
  return e.json(200, out)
})
// members found by tests/probe/types-probe.mjs (B9 phase 2 step 5)
routerAdd("POST", "/js/api/members", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const st = $app.store(), url = e.request.url, settings = $app.settings()
  st.remove("js_m")
  let calls = 0
  const made = [st.getOrSet("js_m", () => { calls++; return { v: 1 } }), st.getOrSet("js_m", () => { calls++; return 2 }), calls]
  st.setFunc("js_m", (old) => old.v + 1)
  const a = $app.findFirstRecordByFilter("jsrec", "title = 'beta'"), b = $app.findRecordById("jsrec", a.id)
  b.set("body", "from b")
  $app.save(b)
  a.ignoreUnchangedFields(true).set("num", 7)
  $app.save(a)
  const c = $app.findRecordById("jsrec", a.id), kept = [c.getInt64("num"), c.get("body")]
  c.set("num", 0)
  c.set("body", "")
  $app.save(c)
  const copy = settings.clone()
  copy.meta.appName = ""
  const seen = [url.joinPath("..", "x").string(), url.parse("https://a:b@example.test/y?z=1").redacted(), url.clone().path === url.path]
  return e.json(200, {
    store: [made, st.getOk("js_m"), st.getOk("js_none"), st.setIfLessThanLimit("js_none", 1, 1), st.keys().includes("js_m")], kept, seen,
    settings: [settings.meta.appName !== "", attempt(() => copy.meta.validate()), settings.rateLimits.findRateLimitRule(["/none"])[1]],
    duration: $app.findCollectionByNameOrId("users").authToken.durationTime().string(),
    request: [e.request.withContext(new Context(null, "k", "v")).context().value("k"), e.request.close, e.extra],
    raw: toString(c.marshalJSON()).includes('"title":"beta"'), point: c.get("point").asMap(),
  })
})
// what a script changes in place, and errors that keep their class (B9)
routerAdd("POST", "/js/api/live", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const c = new Collection({ name: "jslive", type: "base", fields: [{ name: "title", type: "text" }] })
  c.indexes.push("CREATE INDEX `idx_jslive` ON `jslive` (`title`)")
  c.fields.push(new SelectField({ name: "kind", maxSelect: 1, values: ["a"] }))
  c.fields.getByName("kind").values.push("b")
  $app.save(c)
  const saved = $app.findCollectionByNameOrId("jslive"), s = $app.settings().clone()
  s.rateLimits.rules.push({ label: "/js-live", maxRequests: 5, duration: 60 })
  s.trustedProxy.headers.push("X-Live")
  s.smtp.host = "smtp.example.test"
  const st = $app.store()
  st.set("js_live", { list: [1, { a: 2 }] })
  st.get("js_live").list[1].a = 3
  st.get("js_live").list.push(4)
  const kept = st.get("js_live")
  st.remove("js_live")
  const r = new Record($app.findCollectionByNameOrId("jsrec"), { title: "time" })
  r.set("body", $os.stat(__hooks).modTime())
  const caught = []
  for (const make of [() => new BadRequestError("bad", { title: new ValidationError("code_x", "text x") }), () => new ForbiddenError("no"), () => new TypeError("js")]) {
    try { $app.runInTransaction(() => { throw make() }) } catch (err) {
      caught.push([err instanceof BadRequestError, err instanceof ForbiddenError, err instanceof ApiError, err instanceof TypeError, err.message, err.status || 0])
    }
  }
  const out = {
    collection: [saved.indexes.map((x) => x), saved.fields.map((f) => f.name), saved.fields.getByName("kind").values.map((x) => x)],
    settings: [JSON.stringify(s.smtp), JSON.stringify(s.trustedProxy), s.rateLimits.rules.map((x) => x.label).slice(-1), $app.settings().trustedProxy.headers.includes("X-Live")],
    store: kept, time: r.getString("body").length > 10, caught,
    bad: attempt(() => { "use strict"; c.indexes[0] = {} ; return c.indexes[0] }),
  }
  $app.delete(saved)
  return e.json(200, out)
})
// the rare members (B9): a hook on a query, scan and unmarshalJSON, hooks bound and unbound, a file system hook
routerAdd("POST", "/js/api/rare", (e) => {
  const { attempt } = require(`${__hooks}/lib/describe.js`)
  const ops = [], row = new DynamicModel({ a: 0 })
  $app.db().newQuery("SELECT 1 AS a").withOneHook((q, a, op) => { ops.push("before"); op(a); ops.push("after") }).one(row)
  const date = new DateTime(), point = $app.findFirstRecordByFilter("jsrec", "title = 'beta'").get("point")
  date.scan("2026-01-02 03:04:05.678Z")
  point.scan('{"lon":12.5,"lat":-3}')
  point.lat = 4.5
  const seen = [], hook = $app.onModelValidate("js-rare")
  const id = hook.bindFunc((x) => { seen.push("handler"); x.next() })
  const fs = $app.newFilesystem(), events = []
  let failed
  try {
    fs.upload("text", "js-rare/a.txt")
    fs.onDelete().bindFunc((x) => { throw new BadRequestError("kept") })
    failed = attempt(() => fs.delete("js-rare/a.txt"))
    events.push(fs.exists("js-rare/a.txt"))
  } finally { fs.close() }
  const left = $app.newFilesystem()
  try { left.deletePrefix("js-rare/") } finally { left.close() }
  const length = hook.length()
  hook.unbind(id)
  return e.json(200, {
    query: [ops, row.a], values: [date.string(), point.lon, point.lat], bad: attempt(() => date.unmarshalJSON(toBytes("{"))),
    hook: [length, hook.length(), seen], files: [failed, events],
  })
})
// a Go value's fields and methods as the object's own properties (B28)
routerAdd("POST", "/js/api/keys", (e) => {
  const rec = new Record($app.findCollectionByNameOrId("jsrec"), { title: "keys" }), { getString, collection, id } = rec, { json, requestInfo } = e
  const copy = { ...rec }, names = [], { type, ...rest } = collection()
  for (const k in rec) names.push(k)
  let refused
  try { rec.tittle = "a typo" } catch (err) { refused = String(err) }
  return json(200, {
    record: Object.keys(rec), same: names.join() === Object.keys(copy).join(), event: Object.keys(e), app: [Object.keys($app).length, Object.keys(e.app).length], date: Object.keys(new DateTime()),
    calls: [getString("title"), copy.getString("title"), ["title"].map(rec.getString), id === rec.id, requestInfo().method, type, rest.isAuth(), rest.fields.length === rec.collection().fields.length],
    refused, own: [rec.hasOwnProperty("get"), "title" in rec, rec.baseModel.id === rec.id], stringified: JSON.stringify(rec.baseModel),
  })
})
routerAdd("POST", "/js/api/xml", (e) => {
  const data = new DynamicModel({ name: "", n: 0, ok: false })
  e.bindBody(data)
  return e.json(200, data)
})
$app.onServe().bindFunc((e) => {
  const group = e.router.group("/js/onserve")
  group.bindFunc((x) => { x.response.header().set("X-Group", "yes"); return x.next() })
  group.get("/a/{id}", (x) => x.string(200, "group " + x.request.pathValue("id")))
  e.router.post("/js/onserve-post", (x) => x.json(201, { made: true }))
  e.next()
})
routerAdd("GET", "/js/gzip/{kind}", (e) => {
  if (e.request.pathValue("kind") === "raw") { e.response.write("<p>raw</p>"); return null }
  return e.json(200, { text: "x".repeat(100) })
}, $apis.gzip())
routerAdd("GET", "/js/fs/{path...}", $apis.static($os.dirFS(`${__hooks}/lib`), false))
routerAdd("GET", "/js/enrich/{id}", (e) => {
  const record = $app.findRecordById("jsrec", e.request.pathValue("id"))
  $apis.enrichRecord(e, record, "rel")
  const rel = record.expandedOne("rel")
  return e.json(200, [record.id === e.request.pathValue("id"), rel ? rel.publicExport().email : null])
})
routerAdd("POST", "/js/session", (e) => $apis.recordAuthResponse(e, e.auth, "", { from: "js" }), $apis.requireAuth())

// ---- OAuth2, as an app's hook: no linking to an existing account that isn't verified ----
onRecordAuthWithOAuth2Request((e) => {
  console.log("oauth2:", e.providerName, e.isNewRecord, e.record ? e.record.email() : "no record", e.oAuth2User.email,
    e.oAuth2User.username, e.collection.name, require(`${__hooks}/lib/describe.js`).stable(e.createData))
  console.log("oauth2 client:", e.providerClient.displayName(), e.providerClient.scopes().join(","), e.providerClient.pkce(), JSON.stringify(e.oAuth2User.name))
  if (e.record && !e.isNewRecord && !e.record.verified()) {
    const linked = e.app.findAllExternalAuthsByRecord(e.record).some((x) => x && x.provider() === e.providerName)
    if (!linked) throw new BadRequestError("This email already has an account. Sign in with your password.")
  }
  e.next()
  console.log("oauth2 done:", e.record.email(), e.isNewRecord, e.app.findAllExternalAuthsByRecord(e.record).map((x) => x.provider()).join(","))
}, "users")
