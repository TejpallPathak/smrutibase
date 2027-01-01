// An error that a hook changes before it throws it on (TASKS B102): its status, its message, and the answer's data, set as a
// whole or changed in place, with what JSON says of it, the raw data behind it and the answer that the client gets. Then the
// "extra" values of a sign-in provider, changed in place and saved. One line per case.
// Usage: node tests/probe/error-values-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', hooks = mkdtempSync(join(tmpdir(), 'error-values-js-'));
writeFileSync(join(hooks, 'main.pb.js'), String.raw`
routerAdd("POST", "/run", (e) => { try { const v = new Function("e", e.request.header.get("x-code"))(e); return e.json(200, v === undefined ? "nothing" : v) } catch (err) { return e.json(200, "caught " + err) } })
routerAdd("POST", "/throw", (e) => { const x = new BadRequestError("something is wrong", { a: new ValidationError("code_a", "the text") }); new Function("e", "x", e.request.header.get("x-code"))(e, x); throw x })
onRecordCreateRequest((e) => {
  try { e.next() } catch (err) {
    err.status = 422
    err.message = "Not yet."
    err.data.hint = { code: "hint", message: "Try another title." }
    throw err
  }
}, "notes")
`);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
let su = '';
const call = async (method, path, body, headers = {}) => {
  const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', authorization: su, ...headers }, body: body === undefined ? undefined : JSON.stringify(body) });
  return { status: res.status, text: await res.text() };
};
// Go writes the keys of a map in any order
const sorted = (v) => (Array.isArray(v) ? v.map(sorted) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : typeof v === 'string' && /^[[{]/.test(v) ? tidy(v) : v);
const tidy = (text) => { try { return JSON.stringify(sorted(JSON.parse(text))); } catch { return text; } };
// An answer with a value that has no JSON fails after its status went out. PocketBase then sends nothing or the start of the
// JSON, cut at a place that changes each time the server starts; SmrutiBase sends nothing (RESULTS §8).
const whole = (text) => { try { JSON.parse(text); return true; } catch { return false; } };
const show = (what, { status, text }) => console.log(`${what}: ${status} ${whole(text) ? tidy(text) : 'no whole JSON'}`);

const error = 'const x = new BadRequestError("something is wrong", { a: new ValidationError("code_a", "the text") }), J = () => JSON.stringify(x);';
const values = {
  'message': `${error} x.message = "other"; return [x.message, x.error(), String(x), J()]`,
  'message of another kind': `${error} const out = []; for (const v of [5, null, undefined, true, { a: 1 }, ["b"]]) { x.message = v; out.push(x.message) } return out`,
  'status': `${error} x.status = 404; return [x.status, J()]`,
  'status of another kind': `${error} const out = []; for (const v of ["7", 7.9, null, undefined, true, "x", -1, 70000]) { x.status = v; out.push(x.status) } return out`,
  'data, a key more': `${error} x.data.b = { code: "d", message: "N." }; return [Object.keys(x.data).sort(), x.data, J()]`,
  'data, a validation error': `${error} x.data.b = new ValidationError("d", "n"); return [Object.keys(x.data).sort(), typeof x.data.b]`,
  'data, a key less': `${error} delete x.data.a; return [Object.keys(x.data), "a" in x.data, J()]`,
  'data, inside a field': `${error} x.data.a.code = "changed"; x.data.a.more = { deep: [1, 2] }; x.data.a.more.deep[0] = 5; return [x.data.a.code, x.data, J()]`,
  'data, params': 'const x = new BadRequestError("x", { a: new ValidationError("c", "m {{.min}}").setParams({ min: 3 }) }); x.data.a.params.min = 4; return [x.data, JSON.stringify(x)]',
  'data, nested fields': 'const x = new BadRequestError("x", { a: { b: new ValidationError("c", "m") } }); x.data.a.b.message = "New"; delete x.data.a.b.code; return [x.data, JSON.stringify(x)]',
  'data, set': `${error} const mine = { z: 1 }; x.data = mine; mine.y = 2; return [x.data, J()]`,
  'data, null': `${error} x.data = null; return [x.data, J()]`,
  'data, undefined': `${error} x.data = undefined; return [x.data, J()]`,
  'data, a number': `${error} x.data = 5; return [x.data, J()]`,
  'data, a number in strict code': `"use strict"; ${error} x.data = 5; return x.data`,
  'data, a list': `${error} x.data = [1, 2]; return [x.data, J()]`,
  'data of another error': `${error} const y = new BadRequestError("y", { z: new ValidationError("q", "r") }); x.data = y.data; x.data.w = 1; return [J(), JSON.stringify(y)]`,
  'the raw data stays': 'const x = new ApiError(418, "x", { a: "text", b: 5 }); x.data.c = 1; x.data.a = 2; return [x.data, x.rawData()]',
  'the same each time': `${error} return [x.data === x.data, x.data.a === x.data.a]`,
  'from e.error': 'const x = e.error(403, "no", { a: new ValidationError("c", "m") }); x.data.extra = { code: "k", message: "l" }; return [x.data, JSON.stringify(x)]',
};
const thrown = {
  'as it is': '', 'read only': 'x.data.a.code', 'message': 'x.message = "another \\"text\\""', 'an empty message': 'x.message = ""', 'status': 'x.status = 409', 'data, a key more': 'x.data.b = { any: [1, null, 2.5, 1e21] }',
  'data, a key less': 'delete x.data.a', 'data, null': 'x.data = null', 'data, set': 'x.data = { only: "this" }', 'data, a validation error': 'x.data.b = new ValidationError("code_b", "text of b")', 'data, a date': 'x.data.at = new Date(0)',
  'in an answer of its own': 'x.data.b = 1; x.status = 202; e.json(x.status, x)',
};
const provider = (extra) => `const c = new Collection({ type: "auth", name: "x", oauth2: { providers: [{ name: "apple", clientId: "id", clientSecret: "secret"${extra} }] } }), p = c.oauth2.providers[0];`;
const extras = {
  'extra': `${provider(', extra: { a: 1 }')} p.extra.b = 2; delete p.extra.a; return [p.extra, JSON.stringify(c.oauth2.providers)]`,
  'extra, nested': `${provider(', extra: { a: { b: [1, { c: 2 }] } }')} p.extra.a.b[1].c = 5; p.extra.a.d = "e"; return JSON.stringify(c.oauth2.providers)`,
  'extra, none': `${provider('')} return [p.extra, JSON.stringify(c.oauth2.providers)]`,
  'extra, set then changed': `${provider('')} const mine = { a: 1 }; p.extra = mine; mine.b = 2; p.extra.c = 3; return [p.extra, mine, JSON.stringify(c.oauth2.providers)]`,
  'extra, null': `${provider(', extra: { a: 1 }')} p.extra = null; return [p.extra, JSON.stringify(c.oauth2.providers)]`,
  'extra, saved': 'const c = $app.findCollectionByNameOrId("users"); c.oauth2.providers = [{ name: "apple", clientId: "id", clientSecret: "secret", extra: { keep: 1 } }]; $app.save(c); const d = $app.findCollectionByNameOrId("users"); d.oauth2.providers[0].extra.more = { x: [1] }; $app.save(d); return $app.findCollectionByNameOrId("users").oauth2.providers[0].extra',
  'extra of a copy': 'const c = $app.findCollectionByNameOrId("users"); c.oauth2.providers[0].extra.lost = true; return $app.findCollectionByNameOrId("users").oauth2.providers[0].extra',
  'extra, the same each time': `${provider(', extra: { a: 1 }')} return p.extra === p.extra`,
};

try {
  su = JSON.parse((await call('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  await call('POST', '/api/collections', { name: 'notes', type: 'base', fields: [{ name: 'title', type: 'text', required: true }] });
  for (const [what, code] of Object.entries(values)) show(what, await call('POST', '/run', undefined, { 'x-code': code }));
  for (const [what, code] of Object.entries(thrown)) show(`thrown, ${what}`, await call('POST', '/throw', undefined, { 'x-code': code }));
  show('a record refused by its checks', await call('POST', '/api/collections/notes/records', { title: '' }));
  show('a record refused for a field', await call('POST', '/api/collections/notes/records', { id: 'x', title: '' }));
  for (const [what, code] of Object.entries(extras)) show(what, await call('POST', '/run', undefined, { 'x-code': code }));
} finally {
  await srv.stop();
  rmSync(hooks, { recursive: true, force: true });
}
