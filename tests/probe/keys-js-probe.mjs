// What a Go value looks like as a JavaScript object (TASKS B28): Object.keys of every value a hook can reach, of its fields'
// values, and of the event of every hook that requests fire; then for...in, spread, destructured and detached methods,
// property descriptors, and what happens when a script adds, replaces or deletes a property.
// goja shows a Go value's fields and methods as the object's own properties: the fields in the struct's order, then the
// methods by name. One line per value; run it with pb and sb and diff the two outputs:
//
//   node tests/probe/keys-js-probe.mjs pb|sb
//
// A field's value is listed once per set of keys ("core.Record.baseModel"), so a line isn't repeated for every event. Of a
// list only the indexes are listed (goja adds a Go list type's methods: "list methods", "json raw").
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { ordinaryRequests, values } from '../lib/js-values.mjs';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const GO_MAPS = /^(hidden|fieldsData|.*\.(headers|meta|clients)) /;

const hookNames = `onBackupCreate onBatchRequest onBootstrap onServe onSettingsListRequest onSettingsReload onSettingsUpdateRequest
  onCollectionAfterCreateError onCollectionAfterCreateSuccess onCollectionAfterDeleteError onCollectionAfterDeleteSuccess
  onCollectionAfterUpdateError onCollectionAfterUpdateSuccess onCollectionCreate onCollectionCreateExecute onCollectionCreateRequest
  onCollectionDelete onCollectionDeleteExecute onCollectionDeleteRequest onCollectionUpdate onCollectionUpdateExecute
  onCollectionUpdateRequest onCollectionValidate onCollectionViewRequest onCollectionsImportRequest onCollectionsListRequest
  onFileDownloadRequest onFileTokenRequest onMailerRecordAuthAlertSend onMailerRecordEmailChangeSend onMailerRecordOTPSend
  onMailerRecordPasswordResetSend onMailerRecordVerificationSend onMailerSend onModelAfterCreateError onModelAfterCreateSuccess
  onModelAfterDeleteError onModelAfterDeleteSuccess onModelAfterUpdateError onModelAfterUpdateSuccess onModelCreate
  onModelCreateExecute onModelDelete onModelDeleteExecute onModelUpdate onModelUpdateExecute onModelValidate onRealtimeConnectRequest
  onRealtimeMessageSend onRealtimeSubscribeRequest onRecordAfterCreateError onRecordAfterCreateSuccess onRecordAfterDeleteError
  onRecordAfterDeleteSuccess onRecordAfterUpdateError onRecordAfterUpdateSuccess onRecordAuthRefreshRequest onRecordAuthRequest
  onRecordAuthWithOAuth2Request onRecordAuthWithOTPRequest onRecordAuthWithPasswordRequest onRecordConfirmEmailChangeRequest
  onRecordConfirmPasswordResetRequest onRecordConfirmVerificationRequest onRecordCreate onRecordCreateExecute onRecordCreateRequest
  onRecordDelete onRecordDeleteExecute onRecordDeleteRequest onRecordEnrich onRecordRequestEmailChangeRequest onRecordRequestOTPRequest
  onRecordRequestPasswordResetRequest onRecordRequestVerificationRequest onRecordUpdate onRecordUpdateExecute onRecordUpdateRequest
  onRecordValidate onRecordViewRequest onRecordsListRequest`.split(/\s+/);

// Values beyond the shared list.
const more = String.raw`
  ["core.BaseApp in a transaction", () => { let keys; $app.runInTransaction((tx) => { keys = Object.fromEntries(Object.keys(tx).map((k) => [k, () => 0])) }); return keys }],
  ["url.Userinfo", () => e.request.url.parse("http://a:b@example.test/").user], ["sql.Result", () => $app.db().newQuery("UPDATE posts SET title = title").execute()],
  ["dbx.HashExp", () => $dbx.hashExp({ a: 1 })], ["dbx.Exp", () => $dbx.exp("a = {:a}", { a: 1 })], ["dbx.In", () => $dbx.in("a", 1, 2)], ["dbx.NotExp", () => $dbx.not($dbx.exp("1=1"))],
  ["dbx.AndOrExp", () => $dbx.and($dbx.exp("1=1"))], ["dbx.ExistsExp", () => $dbx.exists($dbx.exp("1=1"))], ["dbx.BetweenExp", () => $dbx.between("a", 1, 2)], ["dbx.OrLike", () => $dbx.orLike("a", "b")],
  ["DynamicModel", () => new DynamicModel({ b: "", a: 0 })], ["arrayOf", () => arrayOf(new DynamicModel({ a: 0 }))], ["nullString", () => nullString()],
  ["reflect.Type", () => { const r = $app.db().newQuery("SELECT 1 AS a").rows(), t = r.columnTypes()[0].scanType(); r.close(); return t }],
  ["context.timeout", () => { const c = new TimeoutContext(60); c.cancel(); return c }],
  ["core.OAuth2ProviderConfig", () => users.oauth2.providers[0]], ["core.ExternalAuth", () => $app.findAllExternalAuthsByCollection(users)[0]],
  ["core.MFA", () => { const m = new Record($app.findCollectionByNameOrId("_mfas")); m.set("collectionRef", users.id); m.set("recordRef", e.auth.id); m.set("method", "x"); $app.save(m); return $app.findMFAById(m.id) }],
  ["types.JSONMap", () => rec.expand()], ["raw options", () => rec.collection().rawOptions], ["uploaded file", () => e.findUploadedFiles("doc")[0]],
  ["hidden", () => { const r = $app.findFirstRecordByFilter("posts", "title = 'one'"); r.hide("title"); return r.publicExport() }], ["fieldsData", () => rec.fieldsData()],
  ["GoError", () => { try { $app.findRecordById("posts", "none") } catch (err) { return err } }], ["GoError value", () => { try { $app.findRecordById("posts", "none") } catch (err) { return err.value } }],
  ["validation errors", () => { const r = new Record(users); r.set("email", "bad"); try { $app.save(r) } catch (err) { return err.value } }],
  ["validation error of a field", () => { const r = new Record(users); r.set("email", "bad"); try { $app.save(r) } catch (err) { return err.value.email } }],
  ["ApiError thrown", () => { try { throw new BadRequestError("x", { a: new ValidationError("c", "m") }) } catch (err) { return err } }],
  ["ForbiddenError", () => new ForbiddenError("x")], ["e.error", () => e.error(400, "x", null)], ["Record of a new collection", () => new Record(new Collection({ name: "x" }))],
  ["Collection", () => new Collection({ name: "x" })], ["Collection view", () => new Collection({ name: "x", type: "view" })], ["Record", () => new Record()], ["empty DateTime", () => new DateTime()], ["RequestInfo", () => new RequestInfo({ query: { a: "b" } })],
  ["RequestInfo of a request", () => e.requestInfo()], ["GeoPoint field value", () => rec.get("point")], ["autodate value", () => users.created], ["cookie of the request", () => e.request.cookies()],
`;

// t(label, fn): one line, what fn gives or throws.
const behaviour = String.raw`
  const strict = (code) => new Function("rec", "\"use strict\"; " + code), sloppy = (code) => new Function("rec", code)
  t("own", () => [rec.hasOwnProperty("id"), "get" in rec, "nope" in rec, Object.prototype.hasOwnProperty.call(rec, "getString"), rec.hasOwnProperty("toJSON"), rec.hasOwnProperty("toString")])
  t("for in", () => { const k = []; for (const x in rec) k.push(x); return k.join(" ") === Object.keys(rec).join(" ") })
  t("prototype", () => [Object.getPrototypeOf(rec) === Object.prototype, rec.constructor === Object, Object.prototype.toString.call(rec)])
  t("instanceof", () => [rec instanceof Record, rec.collection() instanceof Collection])
  t("descriptor of a field", () => { const d = Object.getOwnPropertyDescriptor(rec, "id"); return [typeof d.value, d.writable, d.enumerable, d.configurable] })
  t("descriptor of a method", () => { const d = Object.getOwnPropertyDescriptor(rec, "get"); return [typeof d.value, d.writable, d.enumerable, d.configurable, d.value("title")] })
  t("descriptor of nothing", () => Object.getOwnPropertyDescriptor(rec, "nope"))
  t("spread", () => { const s = { ...rec }; return [Object.keys(s).length, s.id === rec.id, typeof s.get, s.get("title"), s.collection().name] })
  t("assign from", () => { const s = Object.assign({}, rec.collection()); return [Object.keys(s).length, s.name, typeof s.isAuth, s.isAuth()] })
  t("destructured", () => { const { get, getString, id } = rec; return [get("title"), getString("title"), id === rec.id] })
  t("rest", () => { const { id, ...rest } = rec; return [id === rec.id, Object.keys(rest).length, rest.getString("title")] })
  t("destructured app", () => { const { findCollectionByNameOrId, isDev } = $app; return [findCollectionByNameOrId("users").name, typeof isDev()] })
  t("destructured event", () => { const { json, requestInfo } = e; return [typeof json, requestInfo().method] })
  t("detached", () => { const f = rec.getString; return [f("title"), ["title"].map(rec.getString)] })
  t("detached index", () => { const f = rec["get" + "String"]; return f("title") })
  t("called by index", () => { const k = "getString"; return rec[k]("title") })
  t("detached call this", () => rec.getString.call(null, "title"))
  t("detached call other", () => { const o = $app.findFirstRecordByFilter("posts", "title = 'one'"); return rec.getString.call({}, "title") + rec.getString.apply(o, ["title"]) })
  t("as callback", () => ["title", "id"].map(rec.getString).length)
  t("borrowed", () => { const o = { getString: rec.getString }; return o.getString("title") })
  t("same method", () => rec.get === rec.get)
  t("method name", () => [typeof rec.get, rec.get.length > 0, typeof rec.get.prototype])
  t("optional", () => [rec?.getString("title"), rec?.getString?.("title"), rec.nope?.("x")])
  t("chained", () => rec.collection().fields.getByName("title").getName())
  t("unknown", () => { rec.nope = 1; return [rec.nope, "nope" in rec] })
  t("strict unknown", () => strict("rec.nope = 1; return rec.nope")(rec))
  t("sloppy unknown", () => sloppy("rec.nope = 1; return [rec.nope, 'nope' in rec]")(rec))
  t("method", () => { rec.get = 1; return typeof rec.get })
  t("strict method", () => strict("rec.get = 1; return typeof rec.get")(rec))
  t("sloppy method", () => sloppy("rec.get = 1; return typeof rec.get")(rec))
  t("delete", () => [delete rec.id, delete rec.nope, delete rec.get])
  t("strict delete", () => strict("return delete rec.id")(rec))
  t("strict delete unknown", () => strict("return delete rec.nope")(rec))
  t("sloppy delete", () => sloppy("return [delete rec.id, delete rec.get, typeof rec.id]")(rec))
  t("define", () => Object.defineProperty(rec, "nope", { value: 1 }))
  t("define writable", () => Object.defineProperty(rec, "nope", { value: 1, writable: true, enumerable: true }))
  t("define field", () => { const c = rec.collection(); Object.defineProperty(c, "name", { value: "x", writable: true, enumerable: true }); const n = c.name; c.name = "posts"; return n })
  t("define getter", () => Object.defineProperty(rec, "nope", { get: () => 1 }))
  t("assign to", () => Object.assign(rec, { nope: 1 }))
  t("assign a field", () => { const c = new Collection({ name: "a" }); Object.assign(c, { name: "b", listRule: "" }); return [c.name, c.listRule] })
  t("app unknown", () => { $app.nope = 1; return $app.nope })
  t("event unknown", () => { e.nope = 1; return e.nope })
  t("settings unknown", () => { $app.settings().meta.nope = 1; return $app.settings().meta.nope })
  t("undefined read", () => [rec.nope, e.nope, $app.nope])
  t("symbol", () => { const s = Symbol("x"); rec[s] = 1; return [rec[s], Object.getOwnPropertySymbols(rec).length] })
  t("extensible", () => [Object.isExtensible(rec), Object.isFrozen(rec), Object.isSealed(rec)])
  t("prevent", () => { Object.preventExtensions(rec.collection()); return Object.isExtensible(rec.collection()) })
  t("freeze", () => Object.isFrozen(Object.freeze(rec.collection())))
  t("values", () => Object.values(rec).map((v) => typeof v).join(" "))
  t("entries", () => Object.entries(new DateTime("2024-01-02 03:04:05Z")).map(([k, v]) => k + "/" + typeof v).join(" "))
  t("own names", () => Object.getOwnPropertyNames(new DateTime()).join(" "))
  t("reflect", () => [Reflect.ownKeys(new DateTime()).length, Reflect.has(rec, "get"), Reflect.set(rec, "nope", 1), Reflect.deleteProperty(rec, "id")])
  t("inherit", () => { const o = Object.create(rec); return [o.getString("title"), "get" in o, Object.keys(o)] })
  t("set on an heir", () => { const o = Object.create(rec.collection()); o.other = 1; return [o.other, Object.keys(o)] })
  t("json raw", () => Object.keys(rec.get("data")))
  t("json raw own", () => [rec.get("data").hasOwnProperty("string"), typeof rec.get("data").string, Array.isArray(rec.get("data"))])
  t("list methods", () => [Object.keys(rec.collection().fields), typeof rec.collection().fields.getByName, rec.collection().fields.hasOwnProperty("getByName")])
  t("json of a spread", () => Object.keys(JSON.parse(JSON.stringify({ ...rec.collection() }))).join(" "))
  t("json of a record", () => Object.keys(JSON.parse(JSON.stringify(rec))).sort().join(" "))
  t("json of an event", () => { const s = JSON.stringify({ a: rec.collection().fields.getByName("title") }); return s.includes("title") })
  t("template string", () => String(new DateTime("2024-01-02 03:04:05Z")) + (new DateTime("2024-01-02 03:04:05Z") + "x"))
`;

// The value's keys, then those of its fields' values.
const keysJs = String.raw`module.exports = {
  collect: (label, value) => {
    const out = [], add = (l, v) => {
      try { const k = Array.isArray(v) ? Object.keys(v).filter((x) => !isNaN(x)) : Object.keys(v); out.push(l + " (" + k.length + "): " + k.join(" ")) } catch (err) { out.push(l + " throws " + err) }
    }
    add(label, value)
    for (const k of Object.keys(value)) {
      let v
      try { v = value[k] } catch (err) { out.push(label + "." + k + " throws " + err); continue }
      if (v && typeof v === "object" && !Array.isArray(v)) add(label + "." + k, v)
    }
    return out
  },
}
`;

const hooks = `
routerAdd("POST", "/values", (e) => {
  const users = $app.findCollectionByNameOrId("users"), rec = $app.findFirstRecordByFilter("posts", "title = 'one'")
  const fsys = () => $app.newFilesystem(), { collect } = require(__hooks + "/keys.js")
  const all = [${values}, ${more}, ...Object.entries({ $apis, $dbx, $filesystem, $filepath, $http, $mails, $os, $security }).map(([k, v]) => [k, () => v])]
  const item = all[Number(e.request.url.query().get("i"))]
  if (!item) return e.json(200, null)
  if (e.request.url.query().get("name")) return e.json(200, item[0])
  try { return e.json(200, collect(item[0], item[1]())) } catch (err) { return e.json(200, [item[0] + " throws " + err]) }
}, $apis.requireAuth())

routerAdd("POST", "/behaviour", (e) => {
  const rec = $app.findFirstRecordByFilter("posts", "title = 'one'"), out = []
  const t = (label, fn) => { let text; try { const v = fn(); text = v === undefined ? "undefined" : JSON.stringify(v) } catch (err) { text = "throws " + err } out.push(label + ": " + text) }
  ${behaviour}
  return e.json(200, out)
})

routerAdd("POST", "/tokens", (e) => {
  const user = $app.findAuthRecordByEmail("users", "types@example.test"), otp = new Record($app.findCollectionByNameOrId("_otps"))
  otp.set("collectionRef", user.collection().id); otp.set("recordRef", user.id); otp.set("password", "12345678"); $app.save(otp)
  return e.json(200, { verification: user.newVerificationToken(), reset: user.newPasswordResetToken(), change: user.newEmailChangeToken("later@example.test"), otp: otp.id })
})

routerAdd("GET", "/events", (e) => e.json(200, Object.fromEntries(Object.entries($app.store().getAll()).filter(([k]) => k.startsWith("keys:")).map(([k, v]) => [k.slice(5), v]))))

${hookNames.map((h) => `${h === 'onServe' ? '$app.onServe().bindFunc' : h}((e) => {
  ${h === 'onRecordViewRequest' ? `try { $apis.enrichRecord(e.requestEvent, e.record); $app.store().set("keys:requestEvent", ["e.requestEvent for $apis: " + [e.requestEvent.requestInfo().method, e.requestEvent.realIP(), e.app.isDev() === $app.isDev()]]) } catch (err) { $app.store().set("keys:requestEvent", ["e.requestEvent for $apis: throws " + err]) }
  ` : ''}if (!$app.store().has("keys:${h}")) $app.store().set("keys:${h}", require(__hooks + "/keys.js").collect("${h}", e))${h === 'onServe' ? `
  $app.store().set("keys:router", [...require(__hooks + "/keys.js").collect("router.Router", e.router), ...require(__hooks + "/keys.js").collect("router.RouterGroup", e.router.group("/x")),
    ...require(__hooks + "/keys.js").collect("router.Route", e.router.get("/y", (e) => e.next()))])` : ''}${h === 'onBatchRequest' ? `
  $app.store().set("keys:batch", require(__hooks + "/keys.js").collect("core.InternalRequest", e.batch[0]))` : ''}
  return e.next()
})`).join('\n')}
`;

const dir = mkdtempSync(join(tmpdir(), 'keys-js-probe-'));
let server, fake;
const controller = new AbortController();
try {
  writeFileSync(join(dir, 'types.pb.js'), hooks);
  writeFileSync(join(dir, 'keys.js'), keysJs);
  fake = await startOAuth2();
  server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  const { call, superuserToken: st, userToken, user, password, post } = await ordinaryRequests(server, controller.signal);
  // the hooks that those requests don't fire
  await call('PATCH', '/api/collections/users', { otp: { enabled: true }, authAlert: { enabled: true }, oauth2: { enabled: true, providers: [{ name: 'github', clientId: 'id-1', clientSecret: 'secret-1',
    authURL: fake.url + '/github/authorize', tokenURL: fake.url + '/github/token', userInfoURL: fake.url + '/github/userinfo' }] } }, st);
  fake.code('c-1', { userinfo: { status: 200, body: { id: 701, login: 'octo', name: 'Octo', email: 'octo@example.test', avatar_url: '' } }, emails: { status: 200, body: [{ email: 'octo@example.test', primary: true, verified: true }] }, token: { body: { access_token: 'at-1', token_type: 'bearer', expires_in: 3600 } } });
  await call('POST', '/api/collections/users/auth-with-oauth2', { provider: 'github', code: 'c-1', codeVerifier: 'v', redirectURL: 'http://localhost/cb' });
  for (const agent of ['one device', 'another device'])
    await fetch(server.url + '/api/collections/users/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json', 'user-agent': agent }, body: JSON.stringify({ identity: 'types@example.test', password }) });
  const tokens = (await call('POST', '/tokens', {})).body;
  await call('POST', '/api/collections/users/auth-with-otp', { otpId: tokens.otp, password: '12345678' });
  await call('POST', '/api/collections/users/confirm-verification', { token: tokens.verification });
  await call('POST', '/api/collections/users/records', { email: 'bad', password: '1', passwordConfirm: '1' });
  await call('PATCH', `/api/collections/users/records/${user.id}`, { email: 'bad' }, st);
  const superusers = (await call('GET', '/api/collections/_superusers/records', null, st)).body;
  await call('DELETE', `/api/collections/_superusers/records/${superusers.items[0].id}`, null, st);
  await call('POST', '/api/collections', { name: '', type: 'base' }, st);
  await call('PATCH', '/api/collections/posts', { name: 'users' }, st);
  await call('DELETE', '/api/collections/_superusers', null, st);
  const form = new FormData();
  form.append('doc', new Blob(['hello']), 'b.txt');
  // the value itself always, a field's value once per set of keys
  const printed = new Set();
  const print = (lines) => lines.forEach((l, i) => {
    let [, label, k] = l.match(/^(.+? \(\d+\)): (.*)$/s) ?? [];
    if (!label) { console.log(l.replaceAll('\n', ' ')); return; }
    if (GO_MAPS.test(label)) k = k.split(' ').sort().join(' '); // a Go map's keys come in a random order
    k = k.replace(/^0( \d+)+/, (m) => '0..' + m.slice(m.lastIndexOf(' ') + 1));
    if (i === 0 || !printed.has(k)) console.log(`${label}: ${k}`);
    printed.add(k);
  });
  // a request for each: a Go panic ends its request
  for (let i = 0; ; i++) {
    const r = await call('POST', `/values?i=${i}`, form, userToken);
    if (r.body === null) break;
    if (Array.isArray(r.body)) print(r.body);
    else console.log(`${(await call('POST', `/values?name=1&i=${i}`, form, userToken)).body} answers ${r.status}`);
  }
  const b = await call('POST', '/behaviour', {}, userToken);
  if (!Array.isArray(b.body)) throw new Error(`${kind}: /behaviour answered ${b.status}: ${JSON.stringify(b.body)}\n${server.stdout().slice(-2000)}${server.stderr().slice(-2000)}`);
  for (const l of b.body) console.log(l.replaceAll('\n', ' '));
  // these end the user's sessions
  await call('POST', '/api/collections/users/confirm-password-reset', { token: tokens.reset, password: 'another-pass-1', passwordConfirm: 'another-pass-1' });
  const late = (await call('POST', '/tokens', {})).body;
  await call('POST', '/api/collections/users/confirm-email-change', { token: late.change, password: 'another-pass-1' });
  await call('DELETE', `/api/collections/posts/records/${post.id}`);
  const events = (await call('GET', '/events')).body;
  for (const h of ['router', 'batch', 'requestEvent', ...hookNames]) {
    if (events[h]) print(events[h]);
    else console.log(`${h} did not fire`);
  }
} finally {
  controller.abort();
  await server?.stop();
  await fake?.stop?.();
  await fake?.close?.();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
