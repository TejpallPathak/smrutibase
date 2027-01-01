// "tokenKeyChanged": what the JSON of an auth record says when its tokens stopped working (a new password or email, a
// tokenKey set by a superuser or a hook). The SDK forgets its sign-in when it reads it. In answers, picked by ?fields=, in a
// batch, in a realtime event, in hooks (publicExport, JSON, hide, custom data) and with a collection that has a field of this
// name from before. One line per case.
// Usage: node tests/probe/token-key-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', hooks = mkdtempSync(join(tmpdir(), 'token-key-js-'));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => { try { const v = new Function("e", e.request.header.get("x-code"))(e); return e.json(200, v === undefined ? "nothing" : v) } catch (err) { return e.json(200, "threw " + err) } })
onRecordEnrich((e) => {
  const how = e.requestInfo.headers["x_enrich"]
  if (how === "hide") e.record.hide("tokenKeyChanged")
  if (how === "show") e.record.unhide("tokenKeyChanged")
  if (how === "own") { e.record.withCustomData(true); e.record.set("tokenKeyChanged", "its own") }
  if (how === "other") { e.record.withCustomData(true); e.record.set("zebra", 1); e.record.hide("name") }
  e.next()
}, "members")
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
const call = async (method, path, body, token = '', headers = {}) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', authorization: token, ...headers }, body: body === undefined ? undefined : JSON.stringify(body) }), text = await res.text();
  return { status: res.status, text, json: text.startsWith('{') ? JSON.parse(text) : text };
};
const tidy = (text) => text.replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, '<time>');
const show = (what, { status, text }) => console.log(`${what}: ${status} ${tidy(text)}`);
const run = async (what, code) => console.log(`${what}: ${tidy(await (await fetch(srv.url + '/run', { method: 'POST', headers: { 'x-code': code.replace(/\n\s*/g, ' ') } })).text())}`);

try {
  const su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  await call('POST', '/api/collections', { id: 'tokenkeymembers', name: 'members', type: 'auth', listRule: '', viewRule: '', createRule: '', updateRule: 'id = @request.auth.id', deleteRule: null, authAlert: { enabled: false },
    fields: [{ id: 'textmembername1', name: 'name', type: 'text' }, { id: 'textmemberzone1', name: 'zone', type: 'text' }] }, su);
  await call('PATCH', '/api/settings', { batch: { enabled: true } }, su);
  const id = 'ann000000000000', ann = `/api/collections/members/records/${id}`, signIn = async (password) => (await call('POST', '/api/collections/members/auth-with-password', { identity: 'ann@example.test', password })).json.token;
  const password = (p, oldPassword) => ({ password: p, passwordConfirm: p, oldPassword });
  show('created', await call('POST', '/api/collections/members/records', { id, email: 'ann@example.test', emailVisibility: true, name: 'Ann', ...password('password-1') }));
  let token = await signIn('password-1');
  show('another field', await call('PATCH', ann, { name: 'Anne' }, token));
  show('new password', await call('PATCH', ann, password('password-2', 'password-1'), token));
  show('the old token', await call('PATCH', ann, { name: 'x' }, token));
  show('read afterwards', await call('GET', ann, undefined, su));
  token = await signIn('password-2');
  show('the same password again', await call('PATCH', ann, password('password-2', 'password-2'), token));
  show('by a superuser', await call('PATCH', ann, password('password-3'), su));
  show('new email by a superuser', await call('PATCH', ann, { email: 'ann@example.test', verified: true }, su));
  show('another email by a superuser', await call('PATCH', ann, { email: 'anna@example.test' }, su));
  show('the email back', await call('PATCH', ann, { email: 'ann@example.test' }, su));
  show('tokenKey:autogenerate', await call('PATCH', ann, { 'tokenKey:autogenerate': '' }, su));
  show('tokenKey', await call('PATCH', ann, { tokenKey: 'k'.repeat(40) }, su));
  show('the same tokenKey', await call('PATCH', ann, { tokenKey: 'k'.repeat(40) }, su));
  show('tokenKey as a guest of the rule', await call('PATCH', ann, { tokenKey: 'z'.repeat(40) }, await signIn('password-3')));
  for (const fields of ['id', 'id,tokenKeyChanged', 'tokenKeyChanged', 'tokenKeyChanged:excerpt(2)', 'tokenKeyChanged.x', '*,-tokenKeyChanged', 'tokenKey*', '*'])
    show(`?fields=${fields}`, await call('PATCH', `${ann}?fields=${encodeURIComponent(fields)}`, password('password-4'), su));
  for (const how of ['hide', 'show', 'own', 'other']) {
    show(`enrich: ${how}`, await call('PATCH', ann, password('password-5'), su, { 'x-enrich': how }));
    show(`enrich: ${how}, no change`, await call('PATCH', ann, { name: 'A' }, su, { 'x-enrich': how }));
  }
  show('batch', await call('POST', '/api/batch', { requests: [{ method: 'PATCH', url: ann, body: { name: 'B' } }, { method: 'PATCH', url: ann, body: password('password-6') }, { method: 'PATCH', url: ann, body: { name: 'C' } }, { method: 'PUT', url: '/api/collections/members/records', body: { id, ...password('password-7') } }] }, su));
  show('a superuser record', await call('POST', '/api/collections/_superusers/records', { id: 'super0000000000', email: 'other@example.test', ...password('password-1') }, su));
  show('its new password', await call('PATCH', '/api/collections/_superusers/records/super0000000000', password('password-2'), su));

  // a realtime event of the change
  const stop = new AbortController(), events = (await fetch(srv.url + '/api/realtime', { signal: stop.signal })).body.getReader(), decoder = new TextDecoder();
  let seen = '';
  const event = async (name) => { for (;;) { const at = seen.indexOf(`event:${name}`), end = seen.indexOf('\n\n', at); if (at >= 0 && end >= 0) { const found = seen.slice(at, end); seen = seen.slice(end + 2); return found; } const { value, done } = await events.read(); if (done) return 'the connection ended'; seen += decoder.decode(value, { stream: true }); } };
  const clientId = (await event('PB_CONNECT')).match(/"clientId":"([^"]+)"/)[1];
  await call('POST', '/api/realtime', { clientId, subscriptions: [`members/${id}`] });
  await call('PATCH', ann, { name: 'D' }, su);
  console.log(`realtime, another field: ${tidy(await event('members')).replaceAll('\n', ' ')}`);
  await call('PATCH', ann, password('password-8'), su);
  console.log(`realtime, new password: ${tidy(await event('members')).replaceAll('\n', ' ')}`);
  stop.abort();

  const show1 = 'const show = (r) => [Object.keys(r.publicExport()).sort().join(), r.publicExport().tokenKeyChanged, JSON.parse(JSON.stringify(r)).tokenKeyChanged, r.get("tokenKeyChanged")];';
  const ann1 = `${show1} const r = $app.findRecordById("members", "${id}"); const out = [show(r)];`;
  await run('hook: a new password, before and after the save', `${ann1} r.setPassword("password-9"); out.push(show(r)); $app.save(r); out.push(show(r), show(r.fresh()), show(r.original()), show(r.clone()), show($app.findRecordById("members", r.id))); return out`);
  await run('hook: refreshTokenKey', `${ann1} r.refreshTokenKey(); out.push(show(r)); return out`);
  await run('hook: set and set back', `${ann1} const key = r.tokenKey(); r.set("tokenKey", "q".repeat(40)); out.push(show(r)); r.set("tokenKey", key); out.push(show(r)); return out`);
  await run('hook: an empty tokenKey', `${ann1} r.set("tokenKey", ""); out.push(show(r)); return out`);
  await run('hook: hidden', `${ann1} r.refreshTokenKey(); r.hide("tokenKeyChanged"); out.push(show(r)); r.unhide("tokenKeyChanged"); out.push(show(r)); return out`);
  await run('hook: custom data of this name', `${ann1} r.set("tokenKeyChanged", "mine"); r.withCustomData(true); out.push(show(r)); r.refreshTokenKey(); out.push(show(r)); r.hide("tokenKeyChanged"); out.push(show(r)); return out`);
  await run('hook: marked as new', `${ann1} r.refreshTokenKey(); r.markAsNew(); out.push(show(r)); r.markAsNotNew(); out.push(show(r)); return out`);
  await run('hook: a new record', `${show1} const r = new Record($app.findCollectionByNameOrId("members"), { email: "new@example.test" }); r.setPassword("password-1"); const out = [show(r)]; $app.save(r); out.push(show(r)); r.refreshTokenKey(); out.push(show(r)); return out`);
  await run('hook: as a new record with a tokenKey', `${show1} const r = new Record($app.findCollectionByNameOrId("members"), { email: "two@example.test", tokenKey: "t".repeat(40) }); r.setPassword("password-1"); const out = [show(r)]; $app.save(r); out.push(show(r)); return out`);

  // the name is taken now, but an app may have such a field from before
  const fields = (await call('GET', '/api/collections/members', undefined, su)).json.fields;
  for (const name of ['tokenKeyChanged', 'tokenkeychanged', 'passwordConfirm']) show(`a field named ${name}`, { status: '', text: JSON.stringify((({ status, json }) => [status, json.data])(await call('PATCH', '/api/collections/members', { fields: [...fields, { name, type: 'text' }] }, su))) });
  const without = (...names) => fields.filter((f) => !names.includes(f.name));
  for (const names of [['password'], ['tokenKey'], ['password', 'tokenKey'], ['email', 'tokenKey']]) show(`without ${names}`, { status: '', text: JSON.stringify((({ status, json }) => [status, json.data])(await call('POST', '/api/collections', { name: 'broken', type: 'auth', fields: without(...names).map((f) => ({ ...f, id: undefined, system: f.system })) }, su))) });
} finally {
  await srv.stop();
  rmSync(hooks, { recursive: true, force: true });
}
