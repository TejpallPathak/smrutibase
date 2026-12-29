// The patterns in the tests of Go's regexp and regexp/syntax and in RE2's (tests/unit/vectors/regexp.json, copied by
// tools/gen-go-std-tests.mjs), as patterns of a text field on both servers. For each one: what the check of the collection
// says about it, whether a text can be made from it ($security.randomStringByRegex), which of its own texts it accepts, and
// which of the texts below, that no test of Go's has: lines, letters of two UTF-16 units, letters with three cases.
// tests/unit/Regexps compares the same patterns with Go's own answers.
// One line for each pattern: node tests/probe/go-regexps-js-probe.mjs [pb|sb]
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { root, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const go = JSON.parse(readFileSync(join(root, 'tests', 'unit', 'vectors', 'regexp.json'), 'utf8'));

const hooks = String.raw`
routerAdd("POST", "/regexps", (e) => {
  const { cases, common } = e.requestInfo().body, out = []
  const c = $app.findCollectionByNameOrId("texts"), field = c.fields.getByName("t")
  const accepts = (text) => {
    const r = new Record(c)
    r.set("id", "aaaaaaaaaaaaaaa")
    r.set("t", text)
    try { $app.validate(r); return "1" } catch (err) { const s = String(err); return s === "GoError: t: Invalid value format.." ? "0" : "(" + s + ")" }
  }
  for (const [pattern, texts] of cases) {
    field.pattern = pattern
    // a pattern that leaves a choice may meet something it can't make, or not, each time
    let check = "ok", made = /[|*]|[^(]\?|\{0/.test(pattern) ? "-" : "a text"
    // parsed again: PocketBase writes < as \\u003c in there, which is the same text
    try { $app.validate(c) } catch (err) { check = JSON.stringify(JSON.parse(JSON.stringify(err.value))) }
    if (made !== "-") try { $security.randomStringByRegex(pattern) } catch (err) { made = String(err) }
    out.push([pattern, check, made, texts.map(accepts).join(""), common.map(accepts).join("")])
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

const common = ['a', 'A', 'ab', 'abc', 'a b', 'a\n', '\na', 'a\nb', '\n', ' ', '\u00a0', '\v', '0', '٣', '_', '-', 'k', 'K', '\u212a', 's', 'ſ', 'é', 'É', 'e\u0301', 'ß', 'ẞ', 'σς', 'Σ', 'ǆ', 'ǅ', '日本語', '😀', 'a😀b', '😀\n', '𝒜', '\ufffd', '\u2028', '\r\n', 'xx yy', '\u0000'];

// pattern → its own texts; a text that isn't UTF-8 can't be written in JavaScript, and an empty one is never checked
const cases = new Map();
const add = (pattern, ...texts) => {
  if (typeof pattern !== 'string' || pattern === '') return; // no pattern: every text is fine
  if (!cases.has(pattern)) cases.set(pattern, new Set());
  for (const t of texts) if (typeof t === 'string' && t !== '') cases.get(pattern).add(t);
};
for (const name of ['trees', 'foldTrees', 'literalTrees', 'newlineTrees', 'noNewlineTrees', 'errors']) for (const [p] of go[name]) add(p);
for (const name of ['invalid', 'onlyPerl', 'onlyPosix', 'good', 'simplify']) for (const p of go[name]) add(p);
for (const [p, text] of go.find) add(p, text);
for (const { texts, patterns } of go.search) for (const [p] of patterns) add(p, ...texts);
const long = (s, n) => s.repeat(n);
for (const p of [long('(', 999) + long(')', 999), long('(', 1000) + long(')', 1000), long('(?:', 999) + long(')*', 999), long('(?:', 1000) + long(')*', 1000), `(${long('|', 12345)})`, `(${long('(xx?)', 1000)}){1000}`, long('(xx?){1000}', 1000), long('\\pL', 27000)]) add(p);

const dir = mkdtempSync(join(tmpdir(), `go-regexps-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = async (path, body, token) => {
    const res = await fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(600_000) });
    return { status: res.status, body: await res.json() };
  };
  const token = (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).body.token;
  await post('/api/collections', { name: 'texts', type: 'base', fields: [{ name: 't', type: 'text' }] }, token);
  const show = (text, n) => (text.length > n ? `${text.slice(0, n)}… (${text.length})` : text);
  const list = [...cases].map(([p, texts]) => [p, [...texts]]);
  for (let i = 0; i < list.length; i += 100) {
    const res = await post('/regexps', { cases: list.slice(i, i + 100), common }, token);
    if (!Array.isArray(res.body)) { console.log(`${i}: ${res.status} ${JSON.stringify(res.body)}`); continue; }
    for (const [pattern, check, made, own, others] of res.body) console.log(`${show(JSON.stringify(pattern), 120)}: ${show(check, 400)} | ${show(made, 300)} | ${own} | ${others}`);
  }
} finally {
  await srv.stop();
  for (let i = 0; ; i++) try { rmSync(dir, { recursive: true, force: true }); break; } catch (e) { if (i === 20) throw e; await new Promise((r) => setTimeout(r, 50)); }
}
