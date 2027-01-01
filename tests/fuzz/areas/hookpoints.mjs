// The hooks around everything but records: sign-ins of every kind, the emails and what their links do, collections, settings,
// files, realtime and batches. In each step a few of them get random code that shows the event, changes it, answers by
// itself, throws or doesn't go on; then a request that passes them, what the hooks saw, and what is stored afterwards.
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { makeApp, sorted } from '../lib.mjs';

/** Each hook with its event's own members, which the code shows and changes. */
const points = {
  onRecordAuthRequest: ['record', 'token', 'meta', 'authMethod'], onRecordAuthWithPasswordRequest: ['record', 'identity', 'identityField', 'password'], onRecordAuthRefreshRequest: ['record'],
  onRecordRequestPasswordResetRequest: ['record'], onRecordConfirmPasswordResetRequest: ['record'], onRecordRequestVerificationRequest: ['record'], onRecordConfirmVerificationRequest: ['record'],
  onRecordRequestEmailChangeRequest: ['record', 'newEmail'], onRecordConfirmEmailChangeRequest: ['record', 'newEmail'], onRecordRequestOTPRequest: ['record', 'password'], onRecordAuthWithOTPRequest: ['record', 'otp'],
  onMailerRecordPasswordResetSend: ['record', 'meta', 'message'], onMailerRecordVerificationSend: ['record', 'meta', 'message'], onMailerRecordEmailChangeSend: ['record', 'meta', 'message'], onMailerRecordOTPSend: ['record', 'meta', 'message'], onMailerRecordAuthAlertSend: ['record', 'meta', 'message'],
  onCollectionsListRequest: ['collections', 'result'], onCollectionViewRequest: ['collection'], onCollectionCreateRequest: ['collection'], onCollectionUpdateRequest: ['collection'], onCollectionDeleteRequest: ['collection'], onCollectionsImportRequest: ['collectionsData', 'deleteMissing'],
  onCollectionValidate: ['collection', 'type'], onCollectionCreate: ['collection', 'type'], onCollectionCreateExecute: ['collection', 'type'], onCollectionAfterCreateSuccess: ['collection', 'type'], onCollectionAfterCreateError: ['collection', 'error'], onCollectionUpdate: ['collection', 'type'], onCollectionUpdateExecute: ['collection', 'type'], onCollectionAfterUpdateSuccess: ['collection', 'type'], onCollectionAfterUpdateError: ['collection', 'error'], onCollectionDelete: ['collection', 'type'], onCollectionAfterDeleteSuccess: ['collection', 'type'], onCollectionAfterDeleteError: ['collection', 'error'],
  onSettingsListRequest: ['settings'], onSettingsUpdateRequest: ['oldSettings', 'newSettings'], onSettingsReload: [],
  onFileDownloadRequest: ['record', 'fileField', 'servedPath', 'servedName'], onFileTokenRequest: ['record', 'token'], onBatchRequest: ['batch'],
  onRealtimeConnectRequest: ['idleTimeout'], onRealtimeSubscribeRequest: ['subscriptions'], onRealtimeMessageSend: ['message'],
};
const hooks = Object.keys(points).map((h) => `${h}((e) => {
  const code = JSON.parse($app.store().get("plan") || "{}")["${h}"]
  if (!code || (e.message && e.message.name === "PB_CONNECT")) return e.next() // a client that gets no hello waits for ever
  const say = (x) => $app.store().set("said", ($app.store().get("said") || "") + "${h}: " + x + "\\n")
  return new Function("e", "say", "S", code)(e, say, require(__hooks + "/show.js"))
})`).join('\n') + String.raw`
onMailerSend((e) => { const all = JSON.parse($app.store().get("mails") || "[]"); all.push([e.message.to.map((x) => x.address), e.message.subject, e.message.html]); $app.store().set("mails", JSON.stringify(all.slice(-3))); if ($app.store().get("mailfails")) throw new Error("no mail today") })
// An email goes out beside its request's answer: what began to send one (the innermost handler, or the one-time password that
// was stored), and how the sending ended (the outermost handler). A server sets its "try again later" guard after that.
$app.onRecordRequestVerificationRequest().bind({ priority: 9999, func: (e) => { const sends = e.record && !e.record.verified(); e.next(); if (sends) $app.store().set("sending", "VerificationEmail") } })
$app.onRecordRequestPasswordResetRequest().bind({ priority: 9999, func: (e) => { e.next(); $app.store().set("sending", "PasswordResetEmail") } })
onRecordAfterCreateSuccess((e) => { $app.store().set("sending", "otp " + e.record.id); e.next() }, "_otps")
$app.onMailerRecordPasswordResetSend().bind({ priority: -9999, func: (e) => { let how = "failed"; try { e.next(); how = "sent" } finally { $app.store().set("sent", how) } } })
$app.onMailerRecordOTPSend().bind({ priority: -9999, func: (e) => { let how = "failed"; try { e.next(); how = "sent" } finally { $app.store().set("sent", how) } } })
routerAdd("GET", "/sending", (e) => {
  const [what, otp] = ($app.store().get("sending") || "").split(" "), how = $app.store().get("sent"), gone = (id) => { try { $app.findRecordById("_otps", id); return false } catch { return true } }
  const over = !what || (what === "otp" ? how === "sent" || (how === "failed" && gone(otp)) : (what === "PasswordResetEmail" && how === "failed") || Object.keys($app.store().getAll()).some((k) => k.startsWith("@limit" + what + "_")))
  if (over) $app.store().set("sending", "")
  return e.string(200, over ? "over" : "sending")
})
routerAdd("POST", "/plan", (e) => { const b = e.requestInfo().body; $app.store().set("sending", ""); $app.store().set("sent", ""); for (const k of Object.keys($app.store().getAll())) if (k.startsWith("@limit")) $app.store().remove(k); $app.store().set("plan", toString(b.plan)); $app.store().set("said", ""); $app.store().set("mails", "[]"); $app.store().set("mailfails", !!b.mailfails); return e.string(200, "") })
routerAdd("GET", "/said", (e) => e.json(200, { said: $app.store().get("said") || "", mails: JSON.parse($app.store().get("mails") || "[]") }))
`;
const show = String.raw`
// a value as text: errors and models by what they say, everything else as JSON
module.exports = (v) => {
  if (v === undefined || v === null) return String(v)
  if (typeof v === "function") return "function"
  if (typeof v !== "object") return typeof v + " " + String(v)
  const sorted = (x) => (x === null || typeof x !== "object" ? x : Array.isArray(x) ? Array.from(x, sorted) : Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k])])))
  let j; try { j = JSON.stringify(sorted(JSON.parse(JSON.stringify(v)))) } catch (err) { j = "no JSON" }
  return j === "{}" ? "{} " + String(v) : j
}
`;
const dir = mkdtempSync(join(tmpdir(), 'fuzz-hookpoints-'));
writeFileSync(join(dir, 'main.pb.js'), hooks); writeFileSync(join(dir, 'show.js'), show);
export const options = { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] };
export const cleanup = () => rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });

export const share = 0.25;
export async function prepare(p, r) {
  await makeApp(p, r); p.made = 0; p.own = [];
  const users = { otp: { enabled: true, duration: 300, length: 8 }, authAlert: { enabled: false }, passwordAuth: { enabled: true, identityFields: ['email'] } };
  await p.send({ method: 'PATCH', path: '/api/collections/users', as: 'su', body: { ...users, createRule: '' } });
  await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { batch: { enabled: true, maxRequests: 10 } } });
  const form = new FormData(); form.append('f1', new File(['0123456789'], 'a.txt', { type: 'text/plain' })); const x = await p.send({ method: 'PATCH', path: `/api/collections/docs/records/${p.docs[0]}`, as: 'su', body: form });
  p.names = { pb: JSON.parse(x.pb.text).f1, sb: JSON.parse(x.sb.text).f1 };
}
const J = JSON.stringify, errors = ['throw new BadRequestError("no", { a: new ValidationError("c", "m") })', 'throw new ForbiddenError()', 'throw new Error("plain")', 'throw new ApiError(418, "tea", null)', 'throw new ValidationError("code", "message")', 'throw "text"', 'return e.json(202, { mine: 1 })', 'return e.string(200, "own answer")', 'return null'];
/**
 * What code can do with the event of a hook. (After e.next() of a request for an email only a word: the email is on its way
 * beside it. A one-time password's record that can't be stored is in tests/probe/hook-events-js-probe.mjs: a known difference.)
 */
function change(r, h) {
  const name = { record: ['e.record.set("name", "changed")', 'e.record.setVerified(true)', 'e.record.set("avatar", "x")', 'e.record.withCustomData(true); e.record.set("extra", { a: [1] })', 'e.record.hide("name")', 'e.record.setEmailVisibility(true)', 'say(S(e.record.email()) + e.record.verified())', 'e.record = $app.findRecordById("users", "fuzzuser0000001")'] };
  const own = {
    onRecordAuthRequest: [...name.record, 'e.meta = { x: 1, y: [null] }', 'e.meta = { x: 1 }; e.meta.x = 2; e.meta.list = [1]; e.meta.list.push(2)', 'if (e.meta) e.meta.more = true', 'e.token = "mine"', 'e.token = ""', 'e.authMethod = "x"', 'say(S(e.meta))'], onRecordAuthWithPasswordRequest: [...name.record, 'e.password = "pass-ann-123"', 'e.password = ""', 'e.identity = "bob@example.test"', 'say(e.identity + e.identityField + e.password.length)'],
    onRecordRequestEmailChangeRequest: [...name.record, 'e.newEmail = "other@example.test"', 'e.newEmail = "x"', 'say(e.newEmail)'], onRecordConfirmEmailChangeRequest: [...name.record, 'e.newEmail = "other@example.test"', 'say(e.newEmail)'], onRecordRequestOTPRequest: [...name.record, 'e.password = "12345678"', 'say(e.password.length)'], onRecordAuthWithOTPRequest: [...name.record.filter((x) => !/avatar/.test(x)), 'say(S(e.otp && e.otp.sentTo()))'],
    onCollectionsListRequest: ['e.collections = e.collections.slice(0, 1)', 'e.result.totalItems = 3', 'e.result.page = 7', 'say(e.collections.length > 5)', 'e.result.items = []', 'e.collections.forEach((c) => { c.name = c.name + "x" })'], onCollectionsImportRequest: ['e.deleteMissing = false', 'say(e.collectionsData.length)', 'e.collectionsData[0].name = "renamed" + e.collectionsData[0].name', 'e.collectionsData = []', 'e.collectionsData.pop()', 'e.collectionsData[0].listRule = ""', 'e.collectionsData[0].fields.push({ name: "b", type: "bool" })'],
    onSettingsListRequest: ['e.settings.meta.appName = "shown"', 'say(e.settings.meta.appName)', 'e.settings.logs.maxDays = 99'], onSettingsUpdateRequest: ['e.newSettings.meta.appName = "by hook"', 'e.newSettings.logs.maxDays = -5', 'say(e.oldSettings.meta.appName + "/" + e.newSettings.meta.appName)', 'e.newSettings.batch.maxRequests = 9', 'e.oldSettings.meta.appName = "z"'], onSettingsReload: ['say("reloaded " + $app.settings().meta.appName)'],
    onFileDownloadRequest: ['e.servedName = "other name.txt"', 'say(e.servedPath.split("/").length + e.fileField.name)', 'e.servedPath = "nope"', 'e.servedPath = e.servedPath + "x"', 'e.response.header().set("X-Own", "1")', 'e.response.header().set("Content-Disposition", "attachment")', 'say(e.record.id)'], onFileTokenRequest: ['e.token = "mine"', 'e.token = ""', 'say(S(e.record && e.record.id))'],
    onBatchRequest: ['say(e.batch.length)', 'e.batch = e.batch.slice(0, 1)', 'e.batch.pop()', 'e.batch[0].body = { name: "by hook" }', 'e.batch[0].url = "/api/collections/tags/records"', 'say(S(e.batch[0]))', 'if (e.batch[0].body) e.batch[0].body.name = "in place"', 'e.batch[0].headers["X-A"] = "1"', 'e.batch.push(e.batch[0])', 'e.batch = [{ method: "PATCH", url: "/api/collections/tags/records/fuzztag00000001", body: { "n+": 1 } }]'], onRealtimeConnectRequest: ['e.idleTimeout = 60000000000', 'say(S(e.idleTimeout))', 'e.client.set("x", 1)'], onRealtimeSubscribeRequest: ['e.subscriptions = ["tags/*"]', 'e.subscriptions.push("tags")', 'say(S(e.subscriptions))', 'e.subscriptions = []'],
    onRealtimeMessageSend: ['e.message.data = JSON.stringify({ own: 1 })', 'say(e.message.name)', 'e.message.name = "x"'],
  }[h] ?? (/^onMailer/.test(h) ? ['e.message.subject = "by hook"', 'e.message.to = [{ address: "else@example.test", name: "E" }]', 'say(S(Object.keys(e.meta).sort()))', 'e.message.html = "<b>own</b>"', 'say(e.message.subject)', 'e.record.set("name", "mail")', 'e.meta.x = 1; say(e.meta.x)'] : h === 'onCollectionViewRequest' || h === 'onCollectionDeleteRequest' ? ['say(e.collection.name + " " + e.collection.fields.length)'] : /^onCollection/.test(h) ? ['say(e.collection.name + " " + e.collection.type + " " + e.collection.fields.length + e.collection.isNew())', 'e.collection.listRule = ""', 'e.collection.listRule = "nope = 1"', 'e.collection.fields.add(new TextField({ name: "hooked", max: 5 }))', 'e.collection.name = e.collection.name + "h"', 'e.collection.indexes = ["CREATE INDEX idx_h" + e.collection.name + " ON " + e.collection.name + " (id)"]', 'e.collection.fields.removeByName("a")', '{ const n = new Record($app.findCollectionByNameOrId("tags")); n.set("name", "made in " + e.collection.name); n.set("id", $security.md5(e.collection.name).slice(0, 15)); $app.save(n) }', ...(/Error$/.test(h) ? ['say(S(String(e.error)))'] : [])] : name.record);
  return r.pick(own);
}
const plan = (r, likely) => {
  const out = {};
  for (const h of new Set([...likely.filter(() => r.chance(0.6)), ...r.some(likely, 1)])) { const code = Array.from({ length: 1 + r.int(2) }, () => (r.chance(0.12) ? r.pick(errors) : change(r, h))).join('; ');
    out[h] = `${code}; ${r.of([8, 'return e.next()'], [1.5, () => `e.next(); ${/^onRecordRequest(OTP|Pass|Verif)/.test(h) ? 'say("after")' : change(r, h)}`], [0.7, ''], [1, 'try { e.next() } catch (err) { say("caught " + err); throw err }'], [0.7, 'try { e.next() } catch (err) { say("caught " + err) }'], [0.6, () => r.pick(errors)], [0.4, 'e.next(); e.next()'])}`; }
  return out;
};
const collectionPoints = (kind) => [`onCollection${kind}Request`, 'onCollectionValidate', ...Object.keys(points).filter((h) => new RegExp(`^onCollection(${kind}|${kind}Execute|After${kind}Success|After${kind}Error)$`).test(h))];
/** Waits until both servers are done with the email that a request asked for. One whose sending ended in a Go panic never says so. */
async function sent(p) {
  for (const end = Date.now() + 5000; Date.now() < end; await new Promise((d) => setTimeout(d, 10))) if ((await Promise.all([p.pb, p.sb].map(async (s) => (await p.ask(s, { path: '/sending' })).text))).every((t) => t === 'over')) return;
  p.unsent = (p.unsent ?? 0) + 1;
}
/** What the hooks of a realtime client said comes beside the answers: waits until both servers say the same, 2 seconds at most. */
async function settled(p, normal) {
  for (const end = Date.now() + 2000; Date.now() < end; await new Promise((d) => setTimeout(d, 20))) { const [a, b] = await Promise.all([p.pb, p.sb].map(async (s) => normal(p.mask(s, (await p.ask(s, { path: '/said' })).text)).replace(/<token>|<strong>\w+<\/strong>/g, '#'))); if (a === b) { if (p.calm === a) { p.calm = undefined; return; } p.calm = a; } }
}
/** The last email's token on each server. */
async function tokens(p) { const out = {}; for (const s of [p.pb, p.sb]) out[s.kind] = /\/(eyJ[\w-]+\.[\w-]+\.[\w-]+)/.exec((await p.ask(s, { path: '/said' })).text)?.[1] ?? 'x'; return out; }

export async function step(p, r) {
  const kind = r.of([4, 'password'], [1, 'refresh'], [2, 'otp'], [1.5, 'reset'], [1.5, 'verify'], [1.5, 'email'], [5, 'collection'], [1, 'import'], [1.5, 'collections'], [2, 'settings'], [2, 'file'], [2, 'batch'], [2, 'realtime']), u = r.pick(p.users), mail = { identity: u.email, email: u.email };
  let requests, likely, sse;
  if (kind === 'password') { likely = ['onRecordAuthWithPasswordRequest', 'onRecordAuthRequest', 'onMailerRecordAuthAlertSend']; requests = [{ method: 'POST', path: `/api/collections/users/auth-with-password${r.pick(['', '?expand=x', '?fields=record.id,meta', ''])}`, body: { identity: r.pick([u.email, u.email, 'nope@example.test']), password: r.pick([u.password, u.password, 'wrong']) } }]; }
  else if (kind === 'refresh') { likely = ['onRecordAuthRefreshRequest', 'onRecordAuthRequest']; requests = [{ method: 'POST', path: '/api/collections/users/auth-refresh', as: u.name }]; }
  else if (kind === 'otp') { likely = ['onRecordRequestOTPRequest', 'onMailerRecordOTPSend', 'onRecordAuthWithOTPRequest', 'onRecordAuthRequest']; requests = [{ method: 'POST', path: '/api/collections/users/request-otp', body: { email: r.pick([u.email, 'nope@example.test']) } }, 'otp']; }
  else if (kind === 'reset' || kind === 'verify' || kind === 'email') {
    const [ask, confirm, hook] = { reset: ['request-password-reset', 'confirm-password-reset', 'PasswordReset'], verify: ['request-verification', 'confirm-verification', 'Verification'], email: ['request-email-change', 'confirm-email-change', 'EmailChange'] }[kind];
    likely = [`onRecordRequest${hook}Request`, `onMailerRecord${hook}Send`, `onRecordConfirm${hook}Request`]; requests = [{ method: 'POST', path: `/api/collections/users/${ask}`, body: kind === 'email' ? { newEmail: r.pick(['new@example.test', 'new@example.test', 'x', u.email]) } : { email: r.pick([u.email, u.email, 'nope@example.test']) }, as: kind === 'email' ? u.name : undefined }, [confirm, kind === 'reset' ? { password: u.password, passwordConfirm: r.pick([u.password, u.password, 'y']) } : kind === 'email' ? { password: r.pick([u.password, u.password, 'wrong']) } : {}]];
  } else if (kind === 'collection') {
    const act = p.own.length > 5 ? 'Delete' : p.own.length ? r.pick(['Create', 'Create', 'Update', 'Update', 'Delete']) : 'Create', name = act === 'Create' ? `made${p.made++}` : r.pick(p.own); likely = collectionPoints(act);
    const body = act === 'Create' ? { name, type: r.pick(['base', 'base', 'auth', 'view']), fields: [{ id: 'f_a', name: 'a', type: r.pick(['text', 'number', 'nope']) }], viewQuery: 'select id from tags', listRule: r.pick([null, '', 'id != ""']) } : { listRule: r.pick([null, '', 'x = 1']), name: r.pick([name, name, `${name}u`]) };
    requests = [act === 'Create' ? { method: 'POST', path: '/api/collections', as: 'su', body } : act === 'Update' ? { method: 'PATCH', path: `/api/collections/${name}`, as: 'su', body } : { method: 'DELETE', path: `/api/collections/${name}`, as: 'su' }];
  } else if (kind === 'import') { likely = ['onCollectionsImportRequest', 'onCollectionValidate', 'onCollectionCreate', 'onCollectionAfterCreateSuccess']; const at = p.made++; requests = [{ method: 'PUT', path: '/api/collections/import', as: 'su', body: { collections: [{ id: `imp${String(at).padStart(12, '0')}`, name: `imp${at}`, type: 'base', fields: [{ id: 'f_a', name: 'a', type: 'text' }] }], deleteMissing: false } }]; }
  else if (kind === 'collections') { likely = ['onCollectionsListRequest', 'onCollectionViewRequest']; requests = [{ path: '/api/collections?perPage=3&sort=name', as: 'su' }, { path: `/api/collections/${r.pick(['tags', 'users', 'nope'])}?fields=name,listRule,fields.name`, as: 'su' }]; }
  else if (kind === 'settings') { likely = ['onSettingsListRequest', 'onSettingsUpdateRequest', 'onSettingsReload']; requests = [{ method: 'PATCH', path: '/api/settings?fields=meta,logs,batch', as: 'su', body: { meta: { appName: r.pick(['one', 'two', '']) }, logs: { maxDays: r.pick([5, 3]) } } }, { path: '/api/settings?fields=meta,logs,batch', as: 'su' }]; }
  else if (kind === 'file') { likely = ['onFileDownloadRequest', 'onFileTokenRequest']; requests = [{ path: (s) => `/api/files/docs/${p.docs[0]}/${p.names[s.kind]}${r_query}` }, { method: 'POST', path: '/api/files/token', as: u.name }]; var r_query = r.pick(['', '?download=1', '?thumb=10x10']); } // eslint-disable-line no-var
  else if (kind === 'batch') { likely = ['onBatchRequest']; requests = [{ method: 'POST', path: '/api/batch', as: r.pick(['su', undefined]), body: { requests: Array.from({ length: 1 + r.int(3) }, () => r.pick([{ method: 'PATCH', url: `/api/collections/tags/records/${r.pick(p.tags)}`, body: { 'n+': 1 } }, { method: 'POST', url: '/api/collections/tags/records', body: { id: r.id(), name: 'b' } }, { method: 'DELETE', url: '/api/collections/tags/records/nope' }])) } }]; }
  else { likely = ['onRealtimeConnectRequest', 'onRealtimeSubscribeRequest', 'onRealtimeMessageSend']; requests = []; sse = true; }
  const places = (t) => sorted(t).replace(/TypeError: [^"\\]*/g, 'TypeError').replace(/ at (?:anonymous \()?(?:<input>|<eval>|[^" ]*\.js):\d+:\d+(?:\(\d+\))?\)?/g, '');
  const code = plan(r, likely), note = `${kind} ${J(requests)} with ${J(code)}`, seen = { shownHeaders: ['x-own', 'content-disposition'], normal: places };
  await p.send({ method: 'POST', path: '/plan', body: { plan: J(code), mailfails: r.chance(0.08) } });
  for (let x of requests) {
    if (x === 'otp') { await sent(p); const last = p.last, id = (s) => { try { return JSON.parse(last[s.kind].text).otpId ?? 'nope'; } catch { return 'nope'; } }, mails = {}; for (const s of [p.pb, p.sb]) mails[s.kind] = /<strong>(\w+)<\/strong>/.exec((await p.ask(s, { path: '/said' })).text)?.[1] ?? 'x'; x = { method: 'POST', path: '/api/collections/users/auth-with-otp', body: (s) => ({ otpId: id(s), password: mails[s.kind] }) }; }
    else if (Array.isArray(x)) { await sent(p); const t = await tokens(p), [route, body] = x; x = { method: 'POST', path: `/api/collections/users/${route}`, body: (s) => ({ token: t[s.kind], ...body }) }; }
    p.last = await p.send(x, { ...seen, note });
  }
  if (sse) await realtime(p, r, note);
  // (PocketBase sends to a client's topics in Go's random map order)
  const said = (t) => (sse ? sorted(t).replace(/"said":"(.*)"/, (_, x) => `"said":"${x.split('\\n').sort().join('\\n')}"`) : sorted(t)).replace(/TypeError: [^"\\]*/g, 'TypeError').replace(/(?:\\n\\tat (?:(?!\\n|").)*)+(?:\\n(?=\\n))?/g, '').replace(/onRealtimeMessageSend: caught GoError: [^\\]*\\n/g, '').replace(/ at (?:anonymous \()?(?:<input>|<eval>|[^" ]*\.js):\d+:\d+(?:\(\d+\))?\)?/g, '').replace(/(Your one-time password is: <strong>|"password":")\w+/g, '$1#');
  if (/otp|reset|verify/.test(kind)) await sent(p); else if (sse) await settled(p, said);
  await p.send({ path: '/said' }, { note: `what the hooks saw: ${note}`, normal: said });
  await p.send({ method: 'POST', path: '/plan', body: { plan: '{}' } });
  // ---- what is stored now, and both servers the same again ----
  if (/collection|import/.test(kind)) {
    const x = await p.send({ path: '/api/collections?perPage=200&sort=name', as: 'su' }, { note: `the collections after ${note}` }), names = (y) => JSON.parse(y.text).items.map((c) => c.name).filter((n) => /^(made|imp|renamed)/.test(n)), [a, b] = [names(x.pb), names(x.sb)];
    p.own = a.filter((n) => b.includes(n)); if (!x.same) { for (const n of new Set([...a, ...b])) await p.send({ method: 'DELETE', path: `/api/collections/${n}`, as: 'su' }, { check: false }); p.own = []; }
  } else if (kind === 'settings') { const x = await p.send({ path: '/api/settings', as: 'su' }, { note: `the settings after ${note}` }); if (!x.same || r.chance(0.2)) await p.send({ method: 'PATCH', path: '/api/settings', as: 'su', body: { meta: { appName: 'Acme' }, logs: { maxDays: 5 }, batch: { maxRequests: 10 } } }, { check: false }); }
  else if (!sse) {
    const x = await p.send({ path: '/api/collections/users/records?sort=id&perPage=100', as: 'su' }, { note: `the users after ${note}` });
    // the three users as they were, and signed in: a new email or password ends the tokens
    if (kind !== 'batch' && kind !== 'file' && (!x.same || !/refresh|password/.test(kind) || r.chance(0.1))) { for (const v of p.users) await p.send({ method: 'PATCH', path: `/api/collections/users/records/${v.id}`, as: 'su', body: { email: v.email, emailVisibility: v.emailVisibility, verified: v.verified, name: v.name, password: v.password, passwordConfirm: v.password, tokenKey: v.tokenKey } }, { check: false }); await p.send({ method: 'POST', path: '/api/sql', as: 'su', body: { query: 'DELETE FROM _otps; DELETE FROM _mfas; DELETE FROM _authOrigins' } }, { check: false }); for (const v of p.users) await p.signIn(v.name, 'users', v.email, v.password); }
  }
}

/** A client that connects, subscribes and sees one change: every event it got. */
async function realtime(p, r, note) {
  const topics = r.pick([['tags/*'], ['tags', 'docs/*'], [], ['nope/*']]), tag = r.pick(p.tags), stop = new AbortController(), seen = {};
  const wait = async (test, ms) => { for (const end = Date.now() + ms; !test() && Date.now() < end;) await new Promise((d) => setTimeout(d, 10)); };
  try {
    await Promise.all([p.pb, p.sb].map(async (s) => {
      const x = (seen[s.kind] = { events: [], answer: '', id: 'x' }), res = await fetch(`${s.url}/api/realtime`, { signal: stop.signal }), decoder = new TextDecoder(); let text = '';
      if (res.status !== 200 || !/event-stream/.test(res.headers.get('content-type') ?? '')) { x.answer = `${res.status} ${p.mask(s, sorted(await res.text()))}`; return; }
      (async () => { try { for await (const part of res.body) { text += decoder.decode(part, { stream: true }); for (let i; (i = text.indexOf('\n\n')) >= 0; text = text.slice(i + 2)) x.events.push(text.slice(0, i)); } } catch { /* stopped */ } x.ended = true; })();
      await wait(() => x.events.length > 0 || x.ended, 20_000);
      x.id = /"clientId":"([^"]+)"/.exec(x.events[0] ?? '')?.[1] ?? 'x';
      const a = await p.ask(s, { method: 'POST', path: '/api/realtime', body: { clientId: x.id, subscriptions: topics } }); x.answer = `${a.status} ${p.mask(s, a.text)}`;
      await p.ask(s, { method: 'PATCH', path: `/api/collections/tags/records/${tag}`, as: 'su', body: { 'n+': 1 } });
    }));
    // each server sends an event when it gets to it: what both have after a moment is compared, a difference only after 3 seconds
    const view = (s) => { const x = seen[s.kind]; return `${x.answer}\n${x.events.map((t) => p.mask(s, t.replaceAll(x.id, '<client>').replace(/^id:.*$/m, 'id'))).sort().join('\n--\n')}`; }, both = () => [view(p.pb), view(p.sb)];
    await new Promise((d) => setTimeout(d, 60)); await wait(() => { const [a, b] = both(); return a === b; }, 3000);
    const [a, b] = both(); p.count += 3; if (a !== b) p.differs(`realtime ${J(topics)}: ${note}`, a, b, {}, `realtime ${a.slice(0, 3)}/${b.slice(0, 3)}`);
  } finally { stop.abort(); }
}
