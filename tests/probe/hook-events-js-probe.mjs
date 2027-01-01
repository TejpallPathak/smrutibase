// What hooks see and change around everything but records (TASKS B87, B88): the texts of errors, an answer that waits for
// what a hook does after e.next(), and values of an event that a script changes in place: a batch, the collections of an
// import, the meta of a sign-in and of an email, a batch item's body. And what the routes make of an error that a hook throws,
// also when the hook runs at the end of a transaction (B91).
// One line per case; the same on PocketBase and SmrutiBase.
// Usage: node tests/probe/hook-events-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { logsStored } from '../lib/logs.mjs';
import { startServer } from '../lib/servers.mjs';

const points = ['onCollectionCreateExecute', 'onCollectionUpdateExecute', 'onRecordRequestVerificationRequest', 'onRecordRequestPasswordResetRequest', 'onRecordRequestOTPRequest', 'onRecordValidate', 'onRecordAfterCreateError', 'onRecordAfterUpdateError', 'onRecordCreate', 'onRecordViewRequest', 'onRecordsListRequest', 'onRecordUpdateRequest', 'onRecordDeleteRequest', 'onRecordAuthRequest', 'onBatchRequest', 'onCollectionsImportRequest', 'onCollectionViewRequest', 'onCollectionCreate', 'onCollectionDelete', 'onCollectionAfterCreateError', 'onSettingsReload', 'onSettingsUpdateRequest', 'onMailerRecordEmailChangeSend', 'onMailerRecordPasswordResetSend', 'onRealtimeConnectRequest'];
const kind = process.argv[2] ?? 'pb', dir = mkdtempSync(join(tmpdir(), `hook-events-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), points.map((h) => `${h}((e) => {
  const code = $app.store().get("${h}")
  if (!code) return e.next()
  return new Function("e", "say", code)(e, (x) => $app.store().set("said", ($app.store().get("said") || "") + x + " | "))
})`).join('\n') + String.raw`
onMailerSend((e) => { $app.store().set("mail", e.message.subject + " " + e.message.html.length) })
routerUse((e) => { if (e.request.url.path !== "/late/middleware") return e.next(); e.next(); sleep(250); $app.store().set("late", true) })
routerAdd("GET", "/late/middleware", (e) => e.string(200, "x"))
routerAdd("GET", "/late/{n}", (e) => { e.json(200, { a: "x".repeat(+e.request.pathValue("n")) }); sleep(250); $app.store().set("late", true); return null })
routerAdd("GET", "/late/none", (e) => { e.noContent(204); sleep(250); $app.store().set("late", true); return null })
routerAdd("GET", "/late/error", (e) => { e.json(200, { a: 1 }); sleep(250); $app.store().set("late", true); throw new BadRequestError("too late") })
routerAdd("GET", "/late/zip", (e) => { e.json(200, { a: "x".repeat(9000) }); sleep(250); $app.store().set("late", true); return null }, $apis.gzip())
routerAdd("POST", "/set", (e) => { const b = e.requestInfo().body; for (const k in b) $app.store().set(k, b[k]); return e.string(200, "") })
routerAdd("GET", "/get", (e) => e.json(200, $app.store().get(e.request.url.query().get("k")) ?? null))
routerAdd("POST", "/run", (e) => { let v; try { v = new Function("e", toString(e.requestInfo().body.code))(e) } catch (err) { v = "throws " + err } return e.json(200, v === undefined ? null : v) })
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] });
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v);
// the place in a script that goja and QuickJS-ng write behind an error, goja with its whole stack
const mask = (t) => t.replace(/(?:\\n\\tat (?:(?!\\n|").)*)+(?:\\n)?/g, '').replace(/ at (?:anonymous \()?(?:<input>|<eval>|[^" |]*\.js):\d+:\d+(?:\(\d+\))?\)?/g, '').replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>').replace(/pbc_\d+/g, '<collection>').replace(/TypeError: [^"|]*/g, 'TypeError');
// the data of an API error is a Go map: a script on PocketBase sees its keys in another order each time
const steady = (said) => said.split(' | ').map((x) => (x.startsWith('{"data":') ? JSON.stringify(sorted(JSON.parse(x))) : x)).join(' | ');
let su = '';
const call = async (method, path, body, token = su) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: body === undefined ? undefined : JSON.stringify(body) }), text = await res.text();
  let data = text; try { data = JSON.parse(text); } catch { /* text */ }
  return { status: res.status, data, shown: `${res.status} ${mask(JSON.stringify(sorted(data)))}` };
};
const get = async (k) => (await call('GET', `/get?k=${k}`)).data;
/** One request with these hooks: the answer and what the hooks said. */
const show = async (name, hooks, method, path, body, token) => {
  await call('POST', '/set', { said: '', ...hooks });
  const x = await call(method, path, body, token), said = await get('said');
  await call('POST', '/set', Object.fromEntries(Object.keys(hooks).map((k) => [k, ''])));
  console.log(`${name} -> ${x.shown.slice(0, 700)}${said ? ` said ${mask(JSON.stringify(steady(said)))}` : ''}`);
  return x.data;
};
try {
  const signIn = async () => { su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password }, '')).data.token; }; await signIn();
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await call('POST', '/api/collections', { id: 'hookeventnotes0', name: 'notes', type: 'base', ...open, fields: [{ name: 't', type: 'text', max: 5 }, { name: 'n', type: 'number' }, { name: 'code', type: 'text' }], indexes: ["CREATE UNIQUE INDEX idx_code ON notes (code) WHERE code != ''"] });
  await call('POST', '/api/sql', { query: "CREATE TRIGGER notes_no BEFORE INSERT ON notes WHEN new.t = 'no' BEGIN SELECT RAISE(ABORT, 'the trigger says no'); END" });
  await call('PATCH', '/api/settings', { batch: { enabled: true, maxRequests: 9 } });
  await call('PATCH', '/api/collections/users', { authAlert: { enabled: false } });
  const user = (await call('POST', '/api/collections/users/records', { id: 'hookeventuser00', email: 'ann@example.test', password: 'long-enough-1', passwordConfirm: 'long-enough-1', name: 'ann' })).data, note = (i) => `/api/collections/notes/records/note0000000000${i}`;
  for (let i = 0; i < 4; i++) await call('POST', '/api/collections/notes/records', { id: `note0000000000${i}`, t: `n${i}`, code: `c${i}` });

  console.log('=== errors as texts');
  const texts = 'const x = e.error; say(String(x)); say("" + x); say(`${x}`); say(x.error()); say(toString(x)); say(JSON.stringify(x)); return e.next()', bad = { id: 'note00000000009', t: 'much too long', n: 1 };
  await show('failed checks', { onRecordAfterCreateError: texts }, 'POST', '/api/collections/notes/records', bad);
  await show('two failed checks', { onRecordAfterCreateError: texts }, 'POST', '/api/collections/users/records', { email: 'x', password: 'y', passwordConfirm: 'y' });
  await show('a value that is taken', { onRecordAfterCreateError: texts }, 'POST', '/api/collections/notes/records', { t: 'a', code: 'c1' });
  await show('a trigger', { onRecordAfterCreateError: texts }, 'POST', '/api/collections/notes/records', { t: 'no' });
  for (const thrown of ['new BadRequestError("no", { t: new ValidationError("c", "m") })', 'new ValidationError("code", "text")', 'new Error("plain")', '"text"', '{ a: 1 }', 'new ApiError(418, "tea")']) await show(`thrown ${thrown}`, { onRecordCreate: `throw ${thrown}`, onRecordAfterCreateError: texts }, 'POST', '/api/collections/notes/records', { t: 'a' });
  await show('an error while handling an error', { onRecordAfterCreateError: 'throw new BadRequestError("second")' }, 'POST', '/api/collections/notes/records', bad);
  const run = async (name, code) => console.log(`${name} -> ${(await call('POST', '/run', { code })).shown}`);
  const caught = (code) => `try { ${code} } catch (err) { return [String(err), String(err.value), "" + err.value, JSON.stringify(err.value)] } return "nothing"`;
  await run('a missing record', caught('$app.findRecordById("notes", "nope")'));
  await run('a failed save', caught('const r = new Record($app.findCollectionByNameOrId("notes")); r.set("t", "much too long"); $app.save(r)'));
  await run('a save without hooks that breaks an index', caught('const a = $app.unsafeWithoutHooks(), r = a.findRecordById("notes", "note00000000000"); r.set("code", "c1"); a.save(r)'));
  await run('a save without hooks that a trigger refuses', caught('const r = new Record($app.findCollectionByNameOrId("notes")); r.set("t", "no"); $app.unsafeWithoutHooks().save(r)'));
  await run('a deleted table', caught('$app.db().newQuery("select * from nope").execute()'));
  await call('POST', '/set', { onRecordAfterUpdateError: 'throw new Error("in the hook")' });
  await run('two errors joined', caught('const r = $app.findRecordById("notes", "note00000000000"); r.set("t", "much too long"); $app.save(r)'));
  await call('POST', '/set', { onRecordAfterUpdateError: '' });
  await call('POST', '/api/collections/notes/records', { t: 'no', id: 'note0000000log0' }); await logsStored(srv.url, su);
  const logged = (await call('GET', `/api/logs?filter=${encodeURIComponent("data.url = '/api/collections/notes/records' && data.status = 400")}&sort=-created&perPage=1`)).data.items[0].data;
  console.log(`the trigger in the request log -> ${logged.error} | ${JSON.stringify(logged.details)}`);

  console.log('=== answers wait for the hook');
  const wait = 'e.next(); sleep(250); $app.store().set("late", true)';
  const late = async (name, hooks, method, path, body, token) => { await call('POST', '/set', { late: false, ...hooks }); const x = await call(method, path, body, token), done = await get('late'); await new Promise((r) => setTimeout(r, done ? 0 : 400)); await call('POST', '/set', Object.fromEntries(Object.keys(hooks).map((k) => [k, '']))); console.log(`${name} -> ${x.status}, the hook has ended: ${done}`); };
  await late('a view', { onRecordViewRequest: wait }, 'GET', note(0)); await late('a list', { onRecordsListRequest: wait }, 'GET', '/api/collections/notes/records'); await late('an update', { onRecordUpdateRequest: wait }, 'PATCH', note(0), { n: 2 }); await late('a delete', { onRecordDeleteRequest: wait }, 'DELETE', note(3));
  await late('a sign-in', { onRecordAuthRequest: wait }, 'POST', '/api/collections/users/auth-with-password', { identity: user.email, password: 'long-enough-1' }); await late('a batch', { onBatchRequest: wait }, 'POST', '/api/batch', { requests: [{ method: 'PATCH', url: note(0), body: { n: 3 } }] });
  for (const route of ['middleware', '10', '3000', '200000', 'none', 'error', 'zip']) await late(`the route ${route}`, {}, 'GET', `/late/${route}`);

  console.log('=== a batch changed in place');
  const batch = (i) => ({ requests: [{ method: 'PATCH', url: note(1), body: { n: i } }, { method: 'PATCH', url: note(2), body: { n: i } }] });
  for (const [i, code] of ['e.batch.pop()', 'e.batch.shift()', 'e.batch.length = 0', 'e.batch = e.batch.slice(1)', 'e.batch = [{ method: "PATCH", url: "/api/collections/notes/records/note00000000001", body: { t: "own" } }]', 'e.batch.push({ method: "PATCH", url: "/api/collections/notes/records/note00000000000", body: { t: "more" } })', 'e.batch[0].body.t = "in"', 'e.batch[0].body = { t: "new" }', 'e.batch[0].url = e.batch[1].url', 'delete e.batch[0].body.n', 'e.batch[1].headers["X-A"] = "1"; say(JSON.stringify(e.batch[1]))', 'const b = e.batch[0].body; b.n = 77; say(JSON.stringify(e.batch.map((x) => x.body)))', 'e.batch[5] = null'].entries()) if (code !== 'e.batch[5] = null') await show(code, { onBatchRequest: `${code}; return e.next()` }, 'POST', '/api/batch', batch(10 + i));

  console.log('=== an import changed in place');
  const imported = (i) => ({ collections: [{ id: `hookeventimp000${i}`, name: `imp${i}`, type: 'base', fields: [{ name: 'a', type: 'text' }] }], deleteMissing: false });
  for (const [i, code] of ['e.collectionsData[0].name = "renamed"', 'e.collectionsData[0].fields.push({ name: "b", type: "bool" })', 'e.collectionsData[0].listRule = ""', 'e.collectionsData.pop()', 'e.collectionsData.push({ name: "second", type: "base" })', 'e.collectionsData = [{ name: "third", type: "base" }]'].entries()) {
    await show(code, { onCollectionsImportRequest: `${code}; return e.next()` }, 'PUT', '/api/collections/import', imported(i));
    console.log(`  now there: ${(await call('GET', "/api/collections?perPage=200&sort=name&filter=name%3D'renamed'%7C%7Cname%3D'second'%7C%7Cname%3D'third'%7C%7Cname~'imp%25'")).data.items.map((c) => `${c.name} ${JSON.stringify(c.listRule)} ${c.fields.map((f) => f.name)}`).join('; ')}`);
  }

  console.log('=== the meta of a sign-in and of an email');
  const auth = ['POST', '/api/collections/users/auth-with-password?fields=meta', { identity: user.email, password: 'long-enough-1' }, ''];
  for (const code of ['say(JSON.stringify(e.meta))', 'e.meta = { a: 1 }; e.meta.b = [1]; e.meta.b.push({ c: null })', 'e.meta = [1, 2]; e.meta.push(3)', 'e.meta = "text"', 'e.meta = 5', 'e.meta = null', 'e.meta = { user: e.record }']) await show(code, { onRecordAuthRequest: `${code}; return e.next()` }, ...auth);
  await show('the meta of an email', { onMailerRecordPasswordResetSend: 'say(Object.keys(e.meta).join(",")); e.meta.more = 1; say(e.meta.more); e.meta = { x: [1] }; e.meta.x.push(2); say(JSON.stringify(e.meta)); return e.next()' }, 'POST', '/api/collections/users/request-password-reset', { email: 'nope@example.test' });

  console.log('=== errors of hooks and the routes');
  const errors = ['new BadRequestError("no", { a: new ValidationError("c", "m") })', 'new ApiError(418, "tea")', 'new ForbiddenError()', 'new Error("plain")'];
  for (const [i, thrown] of errors.entries()) {
    await show(`a new collection, ${thrown}`, { onCollectionCreate: `throw ${thrown}` }, 'POST', '/api/collections', { name: `never${i}`, type: 'base' });
    await show(`a deleted collection, ${thrown}`, { onCollectionDelete: `throw ${thrown}` }, 'DELETE', '/api/collections/renamed');
    await show(`an import, ${thrown}`, { onCollectionCreate: `throw ${thrown}` }, 'PUT', '/api/collections/import', { collections: [{ name: `never${i}`, type: 'base' }] });
    await show(`the settings, ${thrown}`, { onSettingsReload: `throw ${thrown}` }, 'PATCH', '/api/settings?fields=meta.appName', { meta: { appName: 'Acme' } });
  }
  await show('failed checks of a record while a collection is deleted', { onCollectionDelete: 'const r = new Record($app.findCollectionByNameOrId("notes")); r.set("t", "much too long"); $app.save(r); return e.next()' }, 'DELETE', '/api/collections/renamed');
  const ann = (await call('POST', '/api/collections/users/auth-with-password', { identity: user.email, password: 'long-enough-1' }, '')).data.token;
  for (const thrown of errors) await show(`an email change, ${thrown}`, { onMailerRecordEmailChangeSend: `throw ${thrown}` }, 'POST', '/api/collections/users/request-email-change', { newEmail: 'new@example.test' }, ann);

  console.log('=== errors of hooks that run when a transaction ends');
  const failing = { requests: [{ method: 'PATCH', url: note(1), body: { n: 50 } }, { method: 'POST', url: '/api/collections/notes/records', body: { t: 'much too long' } }] };
  const last = async (url) => { await logsStored(srv.url, su); const { error, details } = (await call('GET', `/api/logs?filter=${encodeURIComponent(`data.url = '${url}' && data.status = 400`)}&sort=-@rowid&perPage=1`)).data.items[0].data; return mask(JSON.stringify([error, sorted(details)])); };
  for (const thrown of ['new BadRequestError("late", { a: new ValidationError("c", "m") })', 'new ValidationError("code", "text")', 'new Error("plain")']) {
    await show(`a batch that fails, then ${thrown}`, { onRecordAfterUpdateError: `throw ${thrown}` }, 'POST', '/api/batch', failing); console.log(`  in the request log: ${await last('/api/batch')}`);
    await call('POST', '/set', { onRecordAfterUpdateError: `throw ${thrown}` });
    await run('  a transaction that fails with its own error', caught(`$app.runInTransaction((a) => { const r = a.findRecordById("notes", "note00000000001"); r.set("n", 60); a.save(r); throw new ForbiddenError("mine") })`));
    await run('  a transaction that fails with failed checks', caught(`$app.runInTransaction((a) => { const r = a.findRecordById("notes", "note00000000001"); r.set("n", 60); a.save(r); r.set("t", "much too long"); a.save(r) })`));
    await call('POST', '/set', { onRecordAfterUpdateError: '' });
  }
  await run('two functions for the end that throw', caught('$app.runInTransaction((a) => { a.txInfo().onComplete((err) => { throw new Error("one") }); a.txInfo().onComplete((err) => { throw new BadRequestError("two") }); throw new Error("first") })'));
  await run('the same after a commit', caught('$app.runInTransaction((a) => { a.txInfo().onComplete((err) => { throw new Error("one " + err) }); a.txInfo().onComplete((err) => { throw new BadRequestError("two") }) })'));
  console.log(`the record is as it was -> ${(await call('GET', `${note(1)}?fields=n,t`)).shown}`);

  console.log('=== a taken id and files, in the request log');
  for (const fields of [['f1'], ['f1', 'f2']]) for (const sent of fields) {
    const name = `files${fields.length}`;
    await call('POST', '/api/collections', { name, type: 'base', ...open, fields: fields.map((f) => ({ name: f, type: 'file', maxSelect: 1 })) }); await call('POST', `/api/collections/${name}/records`, { id: 'taken0000000000' });
    const form = new FormData(); form.set('id', 'taken0000000000'); form.set(sent, new Blob(['x']), 'x.txt');
    const res = await fetch(`${srv.url}/api/collections/${name}/records`, { method: 'POST', body: form });
    console.log(`${fields.length} file fields, a file for ${sent} -> ${res.status} ${mask(JSON.stringify(sorted(await res.json())))} | ${await last(`/api/collections/${name}/records`)}`);
  }

  console.log('=== the indexes of an auth collection, set by a hook just before it is stored');
  const members = { type: 'auth', fields: [{ name: 'a', type: 'text' }] }, indexes = 'e.collection.indexes = ["CREATE INDEX idx_own_" + e.collection.name + " ON " + e.collection.name + " (a)"]; return e.next()';
  const stored = async (name) => { const list = (await call('GET', `/api/collections/${name}`)).data.indexes, table = (await call('POST', '/api/sql', { query: `SELECT name FROM sqlite_master WHERE type = 'index' AND sql != '' AND tbl_name = '${name}' ORDER BY name` })).data.rows; console.log(`  ${name}: ${mask(JSON.stringify([list, table])).replace(/(idx_(?:tokenKey|email)_)\w+/g, '$1<id>')}`); };
  for (const [name, code] of [['auth_own', indexes], ['auth_none', 'e.collection.indexes = []; return e.next()'], ['auth_usual', '']]) { console.log(`${name} -> ${(await call('POST', '/set', { onCollectionCreateExecute: code }), await call('POST', '/api/collections', { name, ...members })).status}`); await call('POST', '/set', { onCollectionCreateExecute: '' }); await stored(name); }
  console.log(`changed without a hook -> ${(await call('PATCH', '/api/collections/auth_none', { listRule: '' })).status}`); await stored('auth_none');

  console.log('=== a second email within two minutes');
  for (const [what, hook, key] of [['verification', 'onRecordRequestVerificationRequest', '@limitVerificationEmail_'], ['password-reset', 'onRecordRequestPasswordResetRequest', '@limitPasswordResetEmail_']]) {
    const ask = (name) => show(`${what}, ${name}`, { [hook]: 'say("asked"); return e.next()' }, 'POST', `/api/collections/users/request-${what}`, { email: user.email }, ''), key1 = `${key}_pb_users_auth_${user.id}`, guard = `$app.store().has("${key1}")`;
    await call('POST', '/run', { code: `$app.store().remove("${key1}")` }); await ask('the first');
    // the email goes out after the answer, and the guard is set after the email
    for (const end = Date.now() + 20_000; Date.now() < end && !(await call('POST', '/run', { code: `return ${guard}` })).data;) await new Promise((go) => setTimeout(go, 20));
    await run('  the guard in the store', `return [${guard}, JSON.stringify($app.store().get("${key1}")), Object.keys($app.store().getAll()).includes("${key1}")]`);
    await ask('the second'); await run('  a hook takes the guard away', `$app.store().remove("${key1}"); return ${guard}`); await ask('the third');
  }

  console.log('=== a one-time password for a record that can be saved, then for one that its checks refuse');
  // The sign-in confirms the address and sets another password. PocketBase answers with these changes and a token made from them
  // also when they couldn't be stored, and that token is refused; SmrutiBase answers with what is stored, and its token works.
  const codes = { name: 'codes', type: 'auth', ...open, otp: { enabled: true, duration: 300, length: 8 }, authAlert: { enabled: false }, fields: [{ name: 'city', type: 'text' }] };
  await call('POST', '/api/collections', codes);
  const codeFields = (await call('GET', '/api/collections/codes')).data.fields;
  for (const [what, required] of [['it can be saved', false], ['a field is required now and empty', true]]) {
    const email = `code${required}@example.test`, id = `code${required}`.toLowerCase().padEnd(15, '0');
    await call('POST', '/api/collections/codes/records', { id, email, emailVisibility: true, password: 'long-enough-1', passwordConfirm: 'long-enough-1' });
    await call('PATCH', '/api/collections/codes', { fields: codeFields.map((f) => (f.name === 'city' ? { ...f, required } : f)) });
    await call('POST', '/set', { onRecordRequestOTPRequest: 'e.password = "12345678"; return e.next()' });
    const { otpId } = (await call('POST', '/api/collections/codes/request-otp', { email }, '')).data;
    await call('POST', '/set', { onRecordRequestOTPRequest: '' });
    // the address is noted once the email is out
    for (const end = Date.now() + 20_000; Date.now() < end && !(await call('GET', `/api/collections/_otps/records/${otpId}`)).data.sentTo;) await new Promise((go) => setTimeout(go, 20));
    const answer = await call('POST', '/api/collections/codes/auth-with-otp', { otpId, password: '12345678' }, ''), { verified, tokenKeyChanged } = answer.data.record ?? {};
    console.log(`${what} -> ${answer.status} verified ${verified}, tokenKeyChanged ${tokenKeyChanged}; the token then: ${(await call('POST', '/api/collections/codes/auth-refresh', undefined, answer.data.token)).status}; stored: verified ${(await call('GET', `/api/collections/codes/records/${id}`)).data.verified}`);
  }

  console.log('=== what a hook changes is for its own answer');
  await show('a collection that a hook changes', { onCollectionViewRequest: 'e.collection.fields.removeByName("t"); say(e.collection.fields.length); return e.next()' }, 'GET', '/api/collections/notes?fields=name,fields.name');
  await show('its records', {}, 'GET', `${note(0)}?fields=id,t`);
  // the connection ends by itself, at the idle time that the hook sets
  await call('POST', '/set', { said: '', ...{ onRealtimeConnectRequest: 'say(String(e.idleTimeout)); say(e.maxTimeout.minutes()); say(e.idleTimeout > 5); e.idleTimeout = 100000000; say(e.idleTimeout.string()); return e.next()' } });
  const live = await fetch(`${srv.url}/api/realtime`), events = (await live.text()).replace(/\b[A-Za-z0-9]{40}\b/g, '<client>');
  console.log(`the times of a realtime connection -> ${live.status} ${JSON.stringify(events)} said ${JSON.stringify(await get('said'))}`);
  await call('POST', '/set', { onRealtimeConnectRequest: '' });
} finally { await srv.stop(); rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); }
