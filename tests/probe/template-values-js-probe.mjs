// $template's own functions with values of every kind a script can hand to a template, and with functions: the bindings'
// own (Go functions, which a template can call) and a script's (which it can't). Four parts: two values in the functions
// that compare, index and cut; one value in every function and action; functions through addFuncs; functions in the data.
// template-js-probe.mjs has the escaping and the actions, go-templates-js-probe.mjs what Go's own tests render.
// One line for each case: node tests/probe/template-values-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = String.raw`
$template.addFuncs({
  up: (s) => String(s).toUpperCase(), none: () => 1, arrow: (a, b) => a, thrower: () => { throw new Error("x") }, cls: Record,
  md5: $security.md5, hs256: $security.hs256, equal: $security.equal, letters: $security.randomString, regex: $security.randomStringByRegex, jwt: $security.parseUnverifiedJWT, encrypt: $security.encrypt, decrypt: $security.decrypt,
  base: $filepath.base, isAbs: $filepath.isAbs, join: $filepath.join, match: $filepath.match, rel: $filepath.rel, splitList: $filepath.splitList, walk: $filepath.walk,
  getenv: $os.getenv, stat: $os.stat, readFile: $os.readFile, tempDir: $os.tempDir, toText: toString, toBytes,
  inTx: $app.isTransactional, find: $app.findRecordById, table: $app.hasTable,
})
routerAdd("GET", "/values", (e) => {
  const out = [], at = new DateTime("2024-01-02 03:04:05Z"), own = new Collection({ name: "own", type: "base", fields: [{ name: "g", type: "geoPoint" }, { name: "j", type: "json" }] })
  const rec = new Record(own, { g: { lon: 1, lat: 2 }, j: { k: [1, 2] } })
  const vals = {
    n: 5, m: -3, z: 0, f: 1.5, w: 2, big: 9007199254740991, huge: 1e21, s: "abc", num: "5", e: "", u: "héé日😀", t: true, no: false, nil: null, list: [1, "a", null, [2]], empty: [], map: { a: 1, b: { c: 2 }, 5: "five" }, none: {},
    date: at, same: new DateTime("2024-01-02 03:04:05.000Z"), later: new DateTime("2025-01-02 03:04:05Z"), month: at.time().month(), dur: at.sub(new DateTime("2024-01-02 03:04:04Z")), point: rec.get("g"), point2: rec.get("g"), json: rec.get("j"),
    bytes: toBytes("xyz"), set: new Set([1]), re: /a/, fn: (x) => x, md5: $security.md5, join: $filepath.join,
    get: $app.findRecordById, dev: $app.isTransactional, o: { f: () => 3, md5: $security.md5 }, app: $app, stat: $os.stat, readFile: $os.readFile, cls: Record,
  }
  // where a function is in memory
  const show = (text) => { try { return JSON.stringify($template.loadString(text).render(vals)).replace(/0x[0-9a-f]{6,}/g, "ADDRESS") } catch (err) { return "throws " + String(err).replace(/0x[0-9a-f]{6,}/g, "ADDRESS") } }
  const line = (text) => out.push(text + ": " + show(text))
  const names = Object.keys(vals).slice(0, 31) // the rest: methods, whose Go types only the errors name
  for (const f of ["eq", "ne", "lt", "le", "gt", "ge", "index", "slice", "and", "or"]) for (const a of names) for (const b of names) line("{{" + f + " ." + a + " ." + b + "}}")
  for (const a of names) for (const t of ["{{.X}}", "{{len .X}}", "{{not .X}}", "{{html .X}}", "{{js .X}}", "{{urlquery .X}}", "{{print .X}}", "{{print .X .X}}", "{{println .X 1}}", "{{index .X}}", "{{index .X 0}}", "{{index .X 9}}", "{{index .X -1}}", "{{index .X 0 0}}", '{{index .X "a"}}', '{{index .X "b" "c"}}', "{{index .X nil}}", "{{slice .X}}", "{{slice .X 1}}", "{{slice .X 1 2}}", "{{slice .X 2 1}}", "{{slice .X 0 1 2}}", "{{slice .X 0 1 2 3}}", "{{slice .X 9}}", '{{slice .X "a"}}', "{{eq .X}}", "{{eq .X 1 5 .X}}", '{{eq .X "abc"}}', "{{eq .X true}}", "{{eq .X 1.5}}", "{{eq .X nil}}", "{{lt .X 5}}", "{{.X | eq 5}}", "{{if .X}}y{{else}}n{{end}}", "{{with .X}}{{.}}{{else}}n{{end}}", "{{range .X}}[{{.}}]{{else}}n{{end}}", "{{range $i, $v := .X}}{{$i}}={{$v}};{{end}}", "{{.X.y}}", "{{.X.Y}}", "{{(.X).y}}", "{{.X 1}}", "{{and .X}}", "{{or .X .n}}", "{{raw .X}}", "{{.X | raw}}", "{{call .X}}", "{{call .X 1}}", '{{call .X "a"}}', "{{.X | call}}", '{{template "x" .X}}', "{{$v := .X}}{{$v}}", "<script>f({{.X}})</script>", '<a title="{{.X}}">'])
    if (!(t.includes("range") && ["big", "dur"].includes(a))) line(t.replaceAll("X", a)) // a range over a number counts up to it
  for (const t of ['{{up "a"}}', "{{up}}", "{{up .s .n}}", "{{none}}", "{{none | len}}", "{{arrow}}", "{{thrower}}", "{{cls}}", '{{md5 "a"}}', "{{.s | md5}}", "{{md5 .s | up}}", "{{md5 5}}", "{{md5 .n}}", "{{md5}}", '{{md5 "a" "b"}}', "{{md5 nil}}", "{{md5 .nil}}", "{{md5 .missing}}", "{{md5 .list}}", "{{md5 true}}", '{{md5 (print "a" .n)}}', "{{md5 .e}}", '{{hs256 "a" "b"}}', '{{"b" | hs256 "a"}}', '{{equal "a" "a"}}', '{{if equal .s "abc"}}y{{end}}',
    "{{len (letters 8)}}", '{{letters "a"}}', "{{letters 1.5}}", "{{letters .n | len}}", "{{letters .f}}", "{{letters nil}}", '{{regex "a{3}"}}', '{{regex "("}}', '{{regex "a" 1}}', '{{jwt "a"}}', '{{(jwt "eyJhbGciOiJIUzI1NiJ9.eyJhIjoxfQ.x").a}}', '{{encrypt "a" "b"}}', '{{decrypt "a" "b"}}', '{{decrypt (encrypt (toBytes "a" 0) "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}',
    '{{base "a/b.c"}}', '{{isAbs "a"}}', '{{join "a" "b" | base}}', "{{join}}", '{{join "a" 1}}', "{{join .s .num | base}}", '{{match "a*" "abc"}}', '{{match "[" "abc"}}', '{{rel "a" "a/b"}}', '{{index (splitList "a") 0}}', '{{len (splitList "")}}', '{{walk "a"}}', '{{walk "a" .fn}}', '{{getenv "NOT_THERE"}}', '{{stat "not-there"}}', '{{readFile "not-there"}}', "{{len tempDir | lt 0}}", "{{tempDir 1}}", '{{toText "a" 0}}', "{{toText .bytes 0}}", "{{toText 5 0}}", "{{toText .map 0}}", '{{toText "a"}}', '{{toBytes "ab" 0}}',
    "{{inTx}}", "{{inTx 1}}", '{{find "users" "nope"}}', '{{find "nope" "nope"}}', '{{table "users"}}', '{{table .s}}', '{{"users" | table}}',
    "{{call .fn}}", "{{call .fn 1}}", '{{call .md5 "a"}}', "{{call .md5 .s}}", "{{call .md5 1}}", "{{call .md5}}", '{{call .md5 "a" "b"}}', "{{call .md5 nil}}", '{{"a" | call .md5}}', "{{.md5 | call}}", '{{.md5 "a"}}', "{{.md5}}", '{{call .o.md5 "a"}}', "{{call .o.f}}", "{{call .o}}", '{{call .join "a" "b" | base}}', "{{call .join}}", '{{call .join "a" 1}}', '{{call .get "users" "nope"}}', "{{call .dev}}", "{{call .dev 1}}", "{{call .stat}}", '{{call .stat "not-there"}}', '{{call .readFile "not-there"}}', "{{call .cls}}", "{{call nil}}", "{{call}}", '{{"abc" | call}}',
    '{{printf "%T" .fn}}', '{{printf "%T" .md5}}', '{{printf "%T" .join}}', '{{printf "%T" .readFile}}', '{{printf "%v" .md5}}', "{{len .md5}}", "{{index .md5 1}}", "{{if .md5}}y{{end}}", "{{eq .md5 .md5}}", "{{eq .md5 nil}}", "{{range .md5}}x{{end}}", "{{with .md5}}{{end}}", "<script>f({{.md5}})</script>", "<script>f({{.o}})</script>",
    "{{.app.IsTransactional}}", "{{.app.IsTransactional 1}}", "{{call .app.IsTransactional}}", "{{.app.Nope}}", '{{.app.HasTable "users"}}', '{{.app.HasTable "users" | not}}', '{{.app.FindRecordById "users" "nope"}}', "{{.app.IsDev.x}}", "{{.point.lon}}", "{{.point.Lon}}", "{{.date.Unix}}", "{{.date.Unix 1}}", "{{.date.Time.Year}}", "{{.date.IsZero}}", "{{.date.String | len}}", "{{.month.String}}", "{{.month.String 1}}", "{{.date.Time.Month.String}}", "{{.date.Time.Weekday.String}}", "{{.date.Time.Month | printf \"%d\"}}", "{{.dur.Hours}}", "{{.dur.Seconds | printf \"%.2f\"}}", "{{.dur.String}}", "{{.json.String}}",
    "{{and}}", "{{or}}", "{{not}}", "{{not 1 2}}", "{{len}}", "{{len nil}}", "{{len 3}}", "{{len 1.5}}", '{{len "abc"}}', "{{len true}}", "{{eq}}", "{{eq 1}}", "{{eq 1 1.0}}", "{{eq 1i 1i}}", "{{eq 1 1i}}", "{{lt 1i 2i}}", "{{lt true false}}", "{{print nil}}", "{{print 1i 'a' 0x10 1e3 1_000}}", "{{printf nil}}", '{{printf "%d" nil}}', "{{index nil 1}}", '{{index "abc" 1}}', '{{slice "abc" 1 2}}', "{{slice nil}}", "{{html nil}}", "{{js nil}}", "{{urlquery nil}}", "{{nil}}", "{{(nil)}}", "{{nil | print}}", "{{and 1 nil}}", "{{or nil 1}}", "{{raw nil}}", '{{raw "<b>"}}', '{{raw (raw "<b>")}}', '{{raw "a" "b"}}', "{{undefined}}", "{{raw}}"]) line(t)
  return e.json(200, out)
}, $apis.requireSuperuserAuth())

// something a template can't have as a function: a panic of the next template, so each gets a request, and is put right
routerAdd("GET", "/bad/{name}", (e) => {
  const bad = { x: 5, md5: null, exit: $os.exit, split: $filepath.split, "a b": $security.md5 }, name = e.request.pathValue("name")
  $template.addFuncs({ [name]: bad[name] })
  try { return e.string(200, $template.loadString("fresh " + name).render()) } catch (err) { return e.string(200, "throws " + String(err)) } finally { $template.addFuncs({ [name]: $security.sha256 }) }
}, $apis.requireSuperuserAuth())
routerAdd("GET", "/good/{name}", (e) => { $template.addFuncs({ [e.request.pathValue("name")]: $security.sha256 }); return e.string(200, $template.loadString("{{" + e.request.pathValue("name") + " .}}").render("a")) }, $apis.requireSuperuserAuth())
`;

const dir = mkdtempSync(join(tmpdir(), `template-values-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const auth = await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) });
  const headers = { authorization: (await auth.json()).token };
  const res = await fetch(srv.url + '/values', { headers, signal: AbortSignal.timeout(120_000) });
  const text = await res.text();
  if (res.status !== 200) console.log(`${res.status} ${text}`);
  else for (const line of JSON.parse(text)) console.log(line.replace(/\n/g, '\\n'));
  for (const name of ['x', 'md5', 'exit', 'split', 'a b']) {
    const get = async (path) => { const r = await fetch(srv.url + path + encodeURIComponent(name), { headers }); return `${r.status} ${await r.text()}`; };
    console.log(`addFuncs ${name}: ${await get('/bad/')} | ${await get('/good/')}`);
  }
} finally {
  await srv.stop();
  for (let i = 0; ; i++) try { rmSync(dir, { recursive: true, force: true }); break; } catch (e) { if (i === 20) throw e; await new Promise((r) => setTimeout(r, 50)); }
}
