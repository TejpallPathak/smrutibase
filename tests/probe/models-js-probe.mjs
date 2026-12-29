// What a script may put into a model (goja's conversion to a Go field) and what comes back, one line per case: every
// property of each of the 14 field types, of a collection, its auth options, its templates, tokens and providers, and of
// the settings, set to values of every JavaScript kind; the constructors with odd data; unmarshal() into every model; the
// list of fields and the indexes; and records with values of every kind in every field type.
// Usage: node tests/probe/models-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const sorted = (x, depth) => {
    if (depth > 12 || x === null || typeof x !== "object") return x
    if (Array.isArray(x)) return Array.from(x, (y) => sorted(y, depth + 1))
    return Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k], depth + 1)]))
  }
  const S = (v) => {
    if (v === undefined) return "undefined"
    if (typeof v === "function") return "function"
    if (typeof v === "number") return Object.is(v, -0) ? "-0" : v !== v ? "null" : String(v)
    try { return typeof v === "string" ? JSON.stringify(v) : JSON.stringify(sorted(JSON.parse(JSON.stringify(v)), 0)) } catch (err) { return typeof v + " " + String(v) }
  }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "ok" : S(v) } catch (err) { return "throws " + String(err) } }
  const out = []
  try { new Function("S", "T", "line", e.requestInfo().body.code)(S, T, (...a) => { out.push(a.join(" ")) }) } catch (err) { out.push("stopped: " + String(err)) }
  return e.string(200, out.join("\n"))
}, $apis.requireSuperuserAuth())
`;

const q = JSON.stringify;
const values = ['"text"', '""', '"5"', '"false"', '"0"', '"é✓"', '5', '0', '-1.9', '1e20', 'NaN', 'true', 'false', 'null', 'undefined', '[]', '["a", 5, null, true]', '[["a"]]', '[{ a: 1 }]', '{}', '{ a: 1 }', '{ enabled: "false", duration: "7", length: 9, subject: 5, body: null, secret: "s", rule: "x", maxRequests: "4", host: 6 }', 'new Date(Date.UTC(2024, 1, 29, 10, 0, 0, 5))', '"2024-02-29T10:00:00Z"', 'new DateTime("2024-02-29 10:00:00.000Z")', 'new Set(["a", "b"])', 'new Map([["a", 1]])', 'new Uint8Array([65, 66])', '() => 1', 'Symbol("s")', '10n'];
const madeOf = (all) => `[${all.map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]`;
const made = madeOf(values);
const FIELDS = ['TextField', 'NumberField', 'BoolField', 'EmailField', 'URLField', 'EditorField', 'DateField', 'AutodateField', 'JSONField', 'FileField', 'SelectField', 'RelationField', 'PasswordField', 'GeoPointField'];
const cases = {};
const setAll = (create, names, strict, from = values) => `${strict ? '"use strict"; ' : ''}for (const name of ${names}) for (const [shown, make] of ${madeOf(from)}) { const x = ${create}; const how = T(() => { x[name] = make() }); line(name, shown, how, S(x[name])) }`;
const properties = (create) => `Object.keys(${create}).filter((k) => typeof (${create})[k] !== "function").sort()`;
// (a whole number past 32 bits as a field's option isn't compared: Go's int has 64)
const small = values.filter((v) => v !== '1e20' && !v.startsWith('new Date('));
for (const type of FIELDS) cases[`${type}: its properties`] = setAll(`new ${type}({ name: "f", id: "fid", required: true, min: 3, max: 9, pattern: "p", values: ["v"], thumbs: ["1x1"], mimeTypes: ["m/x"], onlyDomains: ["d.test"], maxSelect: 2, maxSize: 7, collectionId: "c", onCreate: true })`, properties(`new ${type}()`), false, small);
cases['a field in strict code'] = setAll('new TextField({ name: "f", min: 3 })', '["name", "min", "required", "pattern"]', true) + `; ${setAll('new SelectField({ name: "f", values: ["v"] })', '["values", "maxSelect"]', true, small).replace('"use strict"; ', '')}; ${setAll('new NumberField({ name: "f", min: 3 })', '["min"]', true).replace('"use strict"; ', '')}; ${setAll('new DateField({ name: "f" })', '["min"]', true).replace('"use strict"; ', '')}`;
const auth = 'new Collection({ type: "auth", name: "people", listRule: "id = 1" })';
// (what a base collection shows as its auth options, which it doesn't have, isn't compared)
cases['a collection'] = setAll('new Collection({ type: "base", name: "things", listRule: "id = 1", indexes: ["CREATE INDEX i ON things (id)"], fields: [{ type: "text", name: "t" }] })', '["id", "name", "type", "system", "created", "updated", "indexes", "listRule", "viewRule", "createRule", "updateRule", "deleteRule", "viewQuery"]');
cases['an auth collection'] = setAll(auth, '["authRule", "manageRule", "passwordAuth", "oauth2", "mfa", "otp", "authAlert", "authToken", "passwordResetToken", "verificationTemplate", "resetPasswordTemplate"]');
cases['an auth collection in strict code'] = setAll(auth, '["authRule", "passwordAuth", "authToken", "verificationTemplate", "type", "indexes"]', true);
for (const part of ['passwordAuth', 'oauth2', 'mfa', 'otp', 'authAlert', 'authToken', 'verificationTemplate']) cases[`an auth collection's ${part}`] = `const names = Object.keys((${auth}).${part}).filter((k) => typeof (${auth}).${part}[k] !== "function").sort(); for (const name of names) for (const [shown, make] of ${made}) { if (name === "providers" && /^\\["a"|Set|Uint8/.test(shown)) continue; const c = ${auth}; const how = T(() => { c.${part}[name] = make() }); line(name, shown, how, S(c.${part}[name])) }`;
cases["an auth collection's providers"] = `for (const [shown, make] of [${['[{ name: "google", clientId: 5, clientSecret: null, pkce: "x", extra: { a: [1] }, authURL: true }]', '[{ name: "a" }, null]', '[{ pkce: null, extra: null }]', '[{ pkce: 0, extra: "text" }]', '[{ nope: 1 }]', 'null', '{ length: 1, 0: { name: "b" } }', 'new Set([{ name: "c" }])', '[{ name: new Date(NaN) === 1, displayName: ["x"], tokenURL: {}, userInfoURL: 1.5 }]'].map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]) { const c = ${auth}; line(shown, T(() => { c.oauth2.providers = make() }), S(c.oauth2.providers), T(() => c.oauth2.providers.length)) }
const c = ${auth}; c.oauth2.providers = [{ name: "google" }]; const p = c.oauth2.providers[0]; for (const name of Object.keys(p).filter((k) => typeof p[k] !== "function").sort()) for (const [shown, make] of ${made}) { const how = T(() => { p[name] = make() }); line(name, shown, how, S(p[name])) }`;
cases['the settings'] = `const s = $app.settings(); for (const part of ["meta", "smtp", "s3", "backups", "batch", "logs", "rateLimits", "trustedProxy"]) for (const name of Object.keys(s[part]).filter((k) => typeof s[part][k] !== "function").sort()) for (const [shown, make] of ${made}) { const x = $app.settings().clone(); const before = S(x[part][name]); if (name === "rules" && shown.startsWith("new ") && /Set|Uint8/.test(shown)) continue; const how = T(() => { x[part][name] = make() }); line(part + "." + name, shown, how, S(x[part][name])); T(() => { x[part][name] = JSON.parse(before) }) }`;

const data = ['{}', '[]', 'null', '5', '"text"', 'true', '{ name: "n", required: true, min: 5, values: ["x"] }', '{ name: 5 }', '{ min: "x" }', '{ type: "number", name: "z" }', '{ fields: [{ type: "text", name: "q" }] }', '{ fields: [{ name: "q" }] }', '{ fields: [{ type: "nope" }] }', '{ fields: [{ type: "date", min: 5 }] }', '{ fields: "x" }', '{ listRule: null, name: "m" }', '{ indexes: [5] }', '{ passwordAuth: { enabled: false } }', '[{ type: "text", name: "a" }, { type: "bool", name: "a" }]', '[{ type: "nope" }]', '[5]', '[null]', '{ nope: 1, title: "t", n: "7" }', '{ meta: { appName: "A", appURL: 5 } }', '{ meta: { appName: "A" }, smtp: { port: 7 } }', 'new Date(0)', 'NaN', '() => 1', '{ a: () => 1 }', 'new Set([1])', 'undefined'];
// Go reads an object's members in random order: one with a mistake and other members leaves a different rest each time
const dataMade = madeOf(data);
const thing = '(() => { const r = new Record($app.findCollectionByNameOrId("things")); r.set("title", "before"); r.set("n", 1); return r })()';
for (const [name, create] of Object.entries({ 'a record': thing, 'a collection': 'new Collection({ type: "base", name: "c", listRule: "id = 1" })', 'an auth collection': auth, 'a text field': 'new TextField({ name: "f", id: "i", min: 1 })', 'a select field': 'new SelectField({ name: "f", values: ["v"], maxSelect: 3 })', 'a date field': 'new DateField({ name: "f" })', 'a list of fields': 'new FieldsList([{ type: "text", name: "old" }])', 'a plain object': '({ a: 1 })', 'a DynamicModel': 'new DynamicModel({ name: "", n: 0, min: 0, values: [], required: false })', 'nothing': 'null', 'a text': '"x"' }))
  cases[`unmarshal into ${name}`] = `for (const [shown, make] of ${dataMade}) { const x = ${create}; const how = T(() => unmarshal(make(), x)); line(shown, how, how === "ok" ? S(x && x.publicExport ? [x.fieldsData(), x.customData()] : x) : "") }`;
const parts = {
  'arrayOf(new DynamicModel({ id: "", n: 0 }))': ['[{ id: "a", n: 2 }, { id: "b" }]', '[]', 'null', '[{ id: 5 }]', '[{ n: 1 }, null, 5]', '{ id: 5 }'], 'arrayOf("")': ['["a", null, "b"]', '["a", 5]', '"a"'], 'arrayOf(0)': ['[1, 2]', '[1, 2.5]', '[1e300]'],
  'nullString()': ['"abc"', '5', 'null'], 'nullInt()': ['7', '"x"', '1.5'], 'nullFloat()': ['1.5', 'true'], 'nullBool()': ['true', '0'], 'nullArray()': ['[1, "a"]', '{}'], 'nullObject()': ['{ a: { b: 1 } }', '[]'],
  'new DateTime("2024-02-29 10:00:00.000Z")': ['"2020-01-01 00:00:00.000Z"', '5'], '$app.settings().meta': ['{ appName: "Zed", nope: 1 }', '{ appName: 5 }', '{ appName: null }', '[]'], '$app.settings().rateLimits': ['{ rules: [{ label: "x", maxRequests: 3 }] }', '{ rules: [{ label: 5 }] }', '{ rules: null }'],
  '$app.settings().smtp': ['{ port: 7, host: "h.example.com", tls: true }', '{ port: "7" }'], '$app.settings().backups': ['{ s3: { bucket: "b" } }', '{ s3: { bucket: 5 } }'],
  [`(${auth}).passwordAuth`]: ['{ enabled: false, identityFields: ["name"] }', '{ identityFields: "name" }'], [`(${auth}).oauth2`]: ['{ enabled: true, mappedFields: { id: "x" }, providers: [{ name: "google", clientId: "c", pkce: true, extra: { a: 1 } }] }', '{ providers: [{ name: 5 }] }'],
  [`(${auth}).mfa`]: ['{ duration: 5, rule: "x = 1" }', '{ duration: "5" }'], [`(${auth}).otp`]: ['{ length: 9, emailTemplate: { subject: "s" } }'], [`(${auth}).authAlert`]: ['{ enabled: false }'], [`(${auth}).authToken`]: ['{ duration: 5 }', '{ secret: 5 }'], [`(${auth}).verificationTemplate`]: ['{ subject: "s" }', '{ subject: {} }'],
  'new MailerMessage({ subject: "a", to: [{ address: "a@example.com" }] })': ['{ subject: "b", html: null, headers: { a: "b" } }', '{ to: [{ Name: "n", Address: "x@example.com" }, { address: "y@example.com" }] }', '{ to: "x" }', '{ headers: { a: 5 } }'],
};
cases['unmarshal into parts and pointers'] = Object.entries(parts).map(([create, all]) => `for (const [shown, make] of ${madeOf(all)}) { const x = ${create}; const how = T(() => unmarshal(make(), x)); line(${q(create)}, shown, how, how === "ok" || ${create.startsWith('arrayOf')} ? S(x) : "") }`).join('\n');
cases['a JSON field read into a value'] = `const r = ${thing}; for (const [shown, make] of ${madeOf(['[{ id: "a", n: 2 }]', '["a"]', '{ id: "a" }', '5'])}) { r.set("any", make()); for (const dst of [arrayOf(new DynamicModel({ id: "", n: 0 })), new DynamicModel({ id: "" }), arrayOf(""), nullInt()]) { const how = T(() => r.unmarshalJSONField("any", dst)); line(shown, how, S(dst)) } }`;
cases['unmarshal into the settings'] = `for (const [shown, make] of ${dataMade}) { const x = $app.settings(); const how = T(() => unmarshal(make(), x)); line(shown, how, how === "ok" ? [S(x.meta.appName), S(x.meta.appURL), x.smtp.port] : ""); x.meta.appName = "Acme"; x.meta.appURL = "http://localhost:8090"; x.smtp.port = 587 }`;
// (what a member with a mistake in it leaves of itself isn't compared)
const mistakes = { Collection: ['{ indexes: [5] }'], NumberField: ['{ min: "x" }'], DateField: [data.find((v) => v.includes('min: 5, '))] };
for (const name of ['Collection', 'FieldsList', 'Field', ...FIELDS]) cases[`new ${name}`] = `for (const [shown, make] of ${madeOf(data.filter((v) => !mistakes[name]?.includes(v)))}) { line(shown, T(() => { const x = new ${name}(make()); ${name === 'Collection' ? 'if (x) { x.id = "id" }' : ''} return x })) }`;
// (a plain object is taken as a field here, and ends PocketBase's call with an error; null panics there)
cases['the list of fields'] = `const make = () => new FieldsList([{ type: "text", name: "a", id: "ia" }, { type: "bool", name: "b", id: "ib" }]); const names = (l) => Array.from(l, (f) => f.type() + ":" + f.name + ":" + f.id).join(","); const tries = { add: [[new TextField({ name: "c" })], [new BoolField({ name: "A" })], [new TextField({ name: "z", id: "ib" })], [new TextField({ name: "" })], [5], [new TextField({ name: "y" }), "x"], [], [new TextField({ name: "x" }), new TextField({ name: "x" })]], addAt: [[0, new TextField({ name: "c" })], [-1, new TextField({ name: "c" })], [9, new TextField({ name: "c" })], [0, new BoolField({ name: "b", id: "ib" })]], addMarshaledJSON: [['{"type":"text","name":"j"}'], ['[{"type":"text","name":"j"}]'], ['x'], ['{"name":"j"}'], [""], ['5'], [[123, 125]]], addMarshaledJSONAt: [[0, '{"type":"text","name":"j"}'], [9, '[]'], [-1, '{"type":"text","name":"a"}'], [9, '[{"type":"text","name":"j"},{"type":"text","name":"k"}]']], scan: [[null], [""], ['[{"type":"text","name":"j"}]'], [5], [["a"]], ["{}"]], unmarshalJSON: [['[{"type":"text","name":"j"}]'], ["null"], [""], ["{}"]], getByName: [["a"], ["A"], ["ia"], [""], [null]], getById: [["ia"], ["a"], [""]], removeByName: [["a"], ["A"], ["zz"]], removeById: [["ib"], ["zz"]], fieldNames: [[]], asMap: [[]], clone: [[]], string: [[]] }; for (const [method, all] of Object.entries(tries)) for (const args of all) { const l = make(); line(method, S(args), T(() => l[method](...args)), names(l)) }`;
cases['the indexes'] = `const make = () => new Collection({ type: "base", name: "things", fields: [{ type: "text", name: "t" }], indexes: ["CREATE INDEX \`one\` ON \`things\` (t)", "create unique index two on things (id) where id > 1"] }); const tries = { addIndex: [["three", true, "t", ""], ["ONE", false, "t", "t != ''"], ["", false, "", ""], ["x y", true, "a, b", ""], [5, 1, null, undefined], []], removeIndex: [["one"], ["ONE"], ["zz"], [""]], getIndex: [["one"], ["Two"], ["zz"], []] }; for (const [method, all] of Object.entries(tries)) for (const args of all) { const c = make(); line(method, S(args), T(() => c[method](...args)), S(c.indexes)) }`;
cases['a record of odd values'] = `const names = ["title", "n", "yes", "mail", "link", "text", "day", "any", "pick", "picks", "one", "many", "place", "custom", "id"]; for (const name of names) for (const [shown, make] of ${made}) { if (name === "custom" && shown === "() => 1") continue; const r = ${thing}; r.set("id", "abcdefghijklmno"); const how = T(() => r.set(name, make())); line(name, shown, how, T(() => r.get(name)), T(() => r.getString(name)), T(() => r.getInt(name)), T(() => r.getFloat(name)), T(() => r.getBool(name)), T(() => r.getStringSlice(name)), T(() => String(r.getDateTime(name)))) }`;
cases['a record loaded'] = `for (const [shown, make] of [${['{ title: "x", n: "5", picks: ["a"], nope: 1 }', '{ "n+": 2, "picks+": "b" }', 'null', '"x"', '[]', '[1]', '{ id: 5 }', 'new Map([["title", "m"]])', '{ title: undefined }', 'new Set(["title"])'].map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]) { const r = ${thing}; line(shown, T(() => r.load(make())), S(r.fieldsData()), S(r.customData())) } for (const [shown, make] of ${madeOf(data.filter((v) => !v.includes('=>')))}) line("new Record", shown, T(() => { const r = new Record($app.findCollectionByNameOrId("things"), make()); return [r.fieldsData(), r.customData()] }))`;

const dir = mkdtempSync(join(tmpdir(), `models-probe-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
// Go writes "cannot" or "unable to" in a JSON error, by chance once for each start
const quiet = (text) => text.replaceAll('json: unable to ', 'json: cannot ').replace(/(GMT[+-]\d{4}) \([^)]*\)/g, '$1').replace(/"(secret)":"[A-Za-z0-9]{50}"/g, '"$1":"SECRET"').replace(/"[A-Za-z0-9]{50}"/g, '"SECRET"').replace(/\(<(?:eval|input)>:[\d:]+(?:\(\d+\))?\)/g, '(POSITION)');
try {
  const post = async (path, body, token) => fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
  const token = (await (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json()).token;
  const users = (await (await fetch(srv.url + '/api/collections/users', { headers: { authorization: token } })).json()).id;
  const res = await post('/api/collections', { name: 'things', type: 'base', fields: [{ name: 'title', type: 'text' }, { name: 'n', type: 'number' }, { name: 'yes', type: 'bool' }, { name: 'mail', type: 'email' }, { name: 'link', type: 'url' }, { name: 'text', type: 'editor' }, { name: 'day', type: 'date' }, { name: 'any', type: 'json' }, { name: 'pick', type: 'select', values: ['a', 'b'], maxSelect: 1 }, { name: 'picks', type: 'select', values: ['a', 'b', 'text'], maxSelect: 3 }, { name: 'one', type: 'relation', collectionId: users, maxSelect: 1 }, { name: 'many', type: 'relation', collectionId: users, maxSelect: 5 }, { name: 'place', type: 'geoPoint' }] }, token);
  if (res.status !== 200) throw new Error(`the collection was refused: ${await res.text()}`);
  for (const [name, code] of Object.entries(cases)) console.log(`=== ${name}\n${quiet(await (await post('/run', { code }, token)).text())}`);
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
