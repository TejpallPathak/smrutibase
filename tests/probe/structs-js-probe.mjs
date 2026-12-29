// The Go structs a script makes or changes, on both servers: every field of new Cookie, RequestInfo, MailerMessage and
// SubscriptionMessage, of a file writer's options, an upload's header, a mail client and a hook's event, with values of
// every kind: given to the constructor, set by sloppy code and by strict code. Then their methods, which a script can't
// replace, and functions that take a list or a struct. PocketBase converts each value by the field's Go type.
// Each case is a request of its own, because a Go panic ends the whole request; one line for each case.
// Usage: node tests/probe/structs-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  // Go writes a map's keys in any order, so they are sorted
  const sorted = (v) => Array.isArray(v) ? v.map(sorted) : v && typeof v === "object" ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sorted(v[k])])) : v
  const show = (v) => v === undefined ? "undefined" : JSON.stringify(sorted(JSON.parse(JSON.stringify(v) ?? "null")))
  // the engines word an assignment to a method differently
  const T = (fn) => { try { return show(fn()) } catch (err) { return "throws " + String(err).replace(/Cannot assign to property (\w+) of a host object|'(\w+)' is read-only/, "$1$2: not assignable") } }
  return e.string(200, String(new Function("e", "T", "show", e.requestInfo().body.code)(e, T, show)))
}, $apis.requireSuperuserAuth())
onMailerSend((e) => {
  const code = $app.store().get("mail")
  throw new Error(code ? new Function("ev", code)(e) : "no code")
})
`;

const kinds = {
  text: '"x"', number: '5', half: '1.5', negative: '-1', big: '1e20', yes: 'true', no: 'false', 'the text false': '"false"', 'the text 7': '"7"', 'the text 2024-01-02': '"2024-01-02"', empty: '""', none: 'null', undefined: 'undefined', list: '[1, 2]', texts: '["a", null]',
  object: '{ a: 1, b: null, c: [1] }', lists: '{ "X-A": ["1", 2] }', nested: '{ a: { b: 1 } }', bytes: 'toBytes("ab")', 'a typed array': 'new Uint8Array([1, 2])', 'a set': 'new Set(["1"])', 'a map': 'new Map([["a", 1]])', 'an address': '{ address: "a@example.test", name: 5 }', addresses: '[{ address: "a@example.test" }, { name: "B" }]',
};
const cases = [];
const add = (name, code) => cases.push([name, code]);

const made = {
  Cookie: ['name', 'value', 'quoted', 'path', 'domain', 'expires', 'rawExpires', 'maxAge', 'secure', 'httpOnly', 'sameSite', 'partitioned', 'raw', 'unparsed'],
  SubscriptionMessage: ['name', 'data'],
  RequestInfo: ['query', 'headers', 'body', 'method', 'context'],
  MailerMessage: ['from', 'to', 'bcc', 'cc', 'subject', 'html', 'text', 'headers'],
};
for (const [type, fields] of Object.entries(made))
  for (const f of fields)
    for (const [k, v] of Object.entries(kinds))
      add(`${type} ${f}, ${k}`, `const v = ${v}; return [T(() => new ${type}({ ${f}: v }).${f}), T(() => { const o = new ${type}({}); o.${f} = v; return o.${f} }), T(() => { "use strict"; const o = new ${type}({}); o.${f} = v; return "set" })].join(" | ")`);
for (const type of Object.keys(made)) add(`${type}, other arguments`, `return [undefined, null, 5, "x", [1], new Map([["name", "x"]]), Object.create({ name: "x" }), { nothing: 1 }, { toString: 1 }].map((v) => T(() => new ${type}(v))).join(" | ")`);

// what the writer's hook gets, given to newWriter and set in the hook
const options = 'const read = (o) => o && [o.bufferSize, o.maxConcurrency, o.cacheControl, o.contentDisposition, o.contentEncoding, o.contentLanguage, o.contentType, o.disableContentTypeDetection, o.contentMD5, o.metadata]; const fs = $app.newFilesystem(); let seen; ';
const bind = (code) => `fs.onNewWriter().bindFunc((ev) => { ${code}; throw new BadRequestError("stop") }); `;
for (const f of ['bufferSize', 'maxConcurrency', 'cacheControl', 'contentDisposition', 'contentEncoding', 'contentLanguage', 'contentType', 'disableContentTypeDetection', 'contentMD5', 'metadata'])
  for (const [k, v] of Object.entries(kinds)) {
    add(`writer option ${f}, ${k}`, `${options}${bind('seen = read(ev.options)')}const r = T(() => { fs.newWriter("a.txt", { ${f}: ${v} }) }); return r + " | " + show(seen)`);
    add(`writer option ${f} set, ${k}`, `${options}${bind(`try { ev.options.${f} = ${v} } catch (err) { seen = String(err) }; seen = [seen, read(ev.options)]`)}T(() => { fs.newWriter("a.txt", { bufferSize: 9, contentType: "x/y", metadata: { q: 1 } }) }); return show(seen)`);
  }
for (const [k, v] of Object.entries({ ...kinds, options: '{ contentType: "a/b", metadata: { q: 1 } }', 'go names': '{ ContentType: "x/y" }', 'a getter': 'new (class { get contentType() { return "g" } })()', inherited: 'Object.create({ contentType: "p/q" })', 'a collection': '$app.findCollectionByNameOrId("users")' })) {
  add(`writer options, ${k}`, `${options}${bind('seen = read(ev.options)')}const r = T(() => { fs.newWriter("a.txt", ${v}) }); return r + " | " + show(seen)`);
  add(`writer options set, ${k}`, `${options}${bind(`try { ev.options = ${v} } catch (err) { seen = String(err) }; seen = [seen, read(ev.options)]`)}T(() => { fs.newWriter("a.txt", { bufferSize: 9, contentType: "x/y" }) }); return show(seen)`);
}

const header = 'const read = (h) => h && [h.filename, h.size, h.header.values("X-A"), h.header.values("A"), h.header.values("a"), h.header.values("0")]; ';
for (const f of ['filename', 'size', 'header'])
  for (const [k, v] of Object.entries(kinds)) {
    add(`upload header ${f}, ${k}`, `${header}return T(() => read($filesystem.fileFromMultipart({ ${f}: ${v} }).reader.header))`);
    add(`upload header ${f} set, ${k}`, `${header}const h = $filesystem.fileFromMultipart({ filename: "a.txt", size: 3, header: { "X-A": ["1"] } }).reader.header; return [T(() => { h.${f} = ${v}; return read(h) }), T(() => { "use strict"; h.${f} = ${v}; return "set" })].join(" | ")`);
  }

const smtp = 'const s = $app.settings(); s.smtp.enabled = true; s.smtp.host = "smtp.example.test"; const c = $app.newMailClient(); s.smtp.enabled = false; ';
for (const f of ['host', 'port', 'username', 'password', 'tls', 'authMethod', 'localName'])
  for (const [k, v] of Object.entries(kinds)) add(`mail client ${f}, ${k}`, `${smtp}return T(() => { c.${f} = ${v}; return c.${f} })`);

for (const [k, v] of Object.entries({ ...kinds, 'a message': 'new MailerMessage({ subject: "new" })', subject: '{ subject: "new" }', 'a wrong list': '{ subject: "new", to: 5 }', 'a wrong map': '{ headers: 5, html: "new" }' }))
  add(`e.message, ${k}`, `$app.store().set("mail", ${JSON.stringify(`ev.message = ${v}; const m = ev.message; return m === null ? "none" : JSON.stringify([m.subject, m.html, m.to, Object.keys(m.headers).sort()])`)}); return T(() => { $app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "s", html: "h", headers: { A: "1" } })) })`);

// what a hook throws reaches the caller whole
for (const n of [254, 255, 256, 3000]) add(`an error of ${n} letters`, `$app.store().set("mail", 'return "x".repeat(${n - 1}) + "\u00e9"'); try { $app.newMailClient().send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }] })) } catch (err) { return [err.message.length, err.message.slice(-3)].join(" ") }`);

// methods can't be replaced or removed
for (const o of ['$app.newMailClient()', '$app.newFilesystem()', 'new DateTime().time()', 'new DateTime().sub(new DateTime())', '$filesystem.fileFromBytes("a", "a.txt")', '$filesystem.fileFromBytes("a", "a.txt").reader.open()', '$os.stat($app.dataDir())', 'new Command({ use: "x" })', '$os.cmd("x")', 'new Cookie({ name: "a" })', '$template.loadString("x")', 'new MailerMessage({ from: {} }).from', '$app', 'e.request', '$app.settings()'])
  add(`methods of ${o}`, `const o = ${o}, out = []; for (const k of Object.keys(o).sort()) { if (k === "newMailClient" || k === "onMailerSend" || typeof o[k] !== "function") continue; out.push(k + " " + [T(() => { o[k] = 1; return typeof o[k] }), T(() => { "use strict"; o[k] = 1; return "set" }), T(() => { delete o[k]; return typeof o[k] })].join(" ")) } return show(out)`);

// a list or a struct as an argument
for (const [k, v] of Object.entries(kinds)) {
  add(`findRecordsByIds, ${k}`, `return T(() => $app.findRecordsByIds("_superusers", ${v}).length)`);
  add(`expandRecord, ${k}`, `return T(() => $app.expandRecord(new Record($app.findCollectionByNameOrId("users")), ${v}, null))`);
  add(`canAccessRecord, ${k}`, `const r = new Record($app.findCollectionByNameOrId("users")); return ["query", "headers", "body", "method", "context"].map((f) => T(() => $app.canAccessRecord(r, { [f]: ${v} }, "@request.context = ''"))).join(" | ")`);
  add(`client.send, ${k}`, `const c = $app.subscriptionsBroker(); return T(() => { const m = new SubscriptionMessage({ name: "n", data: ${v} }); return [m.name, m.data] })`);
  add(`toBytes of a list, ${k}`, `return T(() => toBytes([${v}]))`);
}
for (const s of ['+7', '++7', '0x10', '0X1f', '0b11', '0o7', '1_0', '0x_1', '7.9', '.5', '-.5', '+.5', '7.', '7.a', '-7', ' 7', '300', '9223372036854775808', '18446744073709551615', '18446744073709551616', '007', '08', '1e2', '.', '-', '+', '-0', '0']) add(`toBytes of the text ${s}`, `return T(() => toBytes([${JSON.stringify(s)}]))`);

// a byte of a number that is too large depends on the CPU
for (const n of ['255.9', '300.5', '2147483647.5', '2147483903.5', '4294967297', '4294967297.5', '9.3e18', '1e20', 'NaN', 'Infinity', '-0.5']) add(`toBytes of the number ${n}`, `return T(() => toBytes([${n}]))`);

// a message's lists and maps, one put in the place of another
for (const code of ['m.headers = new Map([["A", 1]]); return m.headers', 'm.headers = m.headers; return m.headers', 'const n = new MailerMessage({ headers: m.headers, to: m.to, from: m.from }); return [n.headers, n.to, n.from]', 'm.from = m.to[0]; m.from.name = "f"; return [m.from, m.to]', 'm.cc = m.to; m.cc.push({ address: "x@example.test" }); return [m.cc, m.to]', 'm.to.length = 2; return m.to', 'm.to.length = 0; return m.to', 'm.to.push(null); return m.to', 'm.to.push(5); return m.to', 'm.to[3] = { address: "z@example.test" }; return m.to', 'Object.assign(m.headers, { D: 1, E: null }); return m.headers', 'delete m.headers.A; return Object.keys(m.headers)', 'return { ...m.headers }', 'return Object.defineProperty(m.headers, "B", { value: 5 })', 'm.headers = { D: new DateTime("2024-01-02 03:04:05Z") }; return typeof m.headers.D'])
  add(`message: ${code}`, `const m = new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], headers: { A: "1" } }); return T(() => { ${code} })`);

const dir = mkdtempSync(join(tmpdir(), `structs-js-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = (path, body, token) => fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
  const { token } = await (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json();
  for (const [name, code] of cases) {
    const res = await post('/run', { code }, token);
    const text = await res.text();
    console.log(`${name}: ${res.status === 200 ? text : `${res.status} ${text}`}`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
