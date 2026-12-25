// The values a JavaScript hook hands to Go, and the ones a template gets back. Part "numbers": whole numbers past 32 bits
// (Date.now()), which goja keeps as integers: in SQL parameters, record fields, filters, the store and tokens. Part
// "templates": the Go type a record's fields, a query's rows and JSON values have in $template (printf "%.2f" of a price,
// range over rows, a json field in a page and in a script tag). One line per case; run it with pb and sb and diff the two
// outputs:
//   node tests/probe/values-js-probe.mjs pb > pb.txt; node tests/probe/values-js-probe.mjs sb > sb.txt
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] === 'pb' ? 'pb' : 'sb';
const hooks = mkdtempSync(join(tmpdir(), 'values-js-'));

writeFileSync(join(hooks, 'values.pb.js'), String.raw`
routerAdd("GET", "/numbers", (e) => {
  const out = [], line = (n, f) => { try { out.push(n + " -> " + JSON.stringify(f())) } catch (err) { out.push(n + " throws " + err) } }
  const db = $app.db(), one = (sql) => { const r = new DynamicModel({ s: "" }); db.newQuery(sql).one(r); return r.s }
  db.newQuery("CREATE TABLE IF NOT EXISTS numbers (t TEXT, i INTEGER, n NUMERIC, b)").execute()
  const fields = ["text", "json", "number", "date", "bool", "email"].map((type) => ({ name: type, type }))
  const collection = new Collection({ name: "numbers_x", fields })
  for (const x of [5, -7, 1000000, 2147483647, 2147483648, -2147483649, 1709168523000, -1709168523000, 9007199254740991, 9007199254740992, 1e16, 1e18, 9.3e18, 1e21, 1.5, 1709168523000.5, -0, 3000000000 / 2, Date.UTC(2024, 1, 1)]) {
    const n = Object.is(x, -0) ? "-0" : String(x)
    line("bind " + n, () => { db.newQuery("DELETE FROM numbers").execute(); db.newQuery("INSERT INTO numbers VALUES ({:x}, {:x}, {:x}, {:x})").bind({ x }).execute(); return one("SELECT typeof(t)||' '||t||' '||typeof(i)||' '||typeof(n)||' '||typeof(b)||' '||b AS s FROM numbers") })
    line("insert " + n, () => { db.newQuery("DELETE FROM numbers").execute(); db.insert("numbers", { t: x, b: x }).execute(); return one("SELECT typeof(t)||' '||t||' '||typeof(b) AS s FROM numbers") })
    line("hash " + n, () => { const r = new DynamicModel({ c: 0 }); db.select("count(*) as c").from("numbers").where($dbx.hashExp({ t: x })).one(r); return r.c })
    line("list " + n, () => { const r = new DynamicModel({ c: 0 }); db.select("count(*) as c").from("numbers").where($dbx.in("t", x, "a")).one(r); return r.c })
    line("fields " + n, () => { const r = new Record(collection); for (const f of fields) if (f.type !== "date" || Math.abs(x) < 2e11) r.set(f.name, x); return fields.map((f) => f.type === "json" ? r.getString("json") : r.get(f.name) instanceof DateTime ? r.getString(f.name) : r.get(f.name)) })
    line("getters " + n, () => { const r = new Record(collection); r.set("number", x); r.set("other", x); return ["number", "other"].map((k) => [r.getInt(k), r.getInt64 ? r.getInt64(k) : r.getInt(k), r.getFloat(k), r.getString(k), r.getBool(k)]) })
    line("filter " + n, () => $app.findRecordsByFilter("_superusers", "id != {:x}", "", 1, 0, { x }).length)
    line("store " + n, () => { $app.store().set("x", x); return $app.store().get("x") })
    line("token " + n, () => $security.parseUnverifiedJWT($security.createJWT({ x }, "a".repeat(32), 60)).x)
    line("text " + n, () => [toString(x), String(new DateTime(String(x)))])
    line("template " + n, () => $template.loadString('{{.x}} {{printf "%T %v" .x .x}} {{index .l 0}}').render({ x, l: [x] }))
  }
  return e.json(200, out)
})
routerAdd("GET", "/templates", (e) => {
  const out = [], line = (n, f) => { try { out.push(n + " -> " + JSON.stringify(f())) } catch (err) { out.push(n + " throws " + String(err).replace(/\[?\]?\*?struct \{.*\}/, "a struct")) } }
  const r = new Record(new Collection({ name: "templates_x", fields: [{ name: "n", type: "number" }, { name: "j", type: "json" }, { name: "g", type: "geoPoint" }, { name: "t", type: "text" }, { name: "b", type: "bool" }, { name: "d", type: "date" }, { name: "s", type: "select", maxSelect: 3, values: ["x", "y", "<z>"] }] }))
  for (const n of [5, 1250000, 19.5, 0]) {
    r.load({ n, j: { a: n, l: [n, "<b>"] }, g: { lon: n % 100, lat: 7 }, t: "<i>text</i>", b: true, d: "2024-01-02 03:04:05.006Z", s: ["x", "<z>"], custom: n })
    const shape = { f: -0.1, i: 0, m: {}, a: [], t: "", x: nullString(), y: nullFloat() }
    const sql = "SELECT {:n} AS f, {:i} AS i, {:m} AS m, {:a} AS a, '<u>' AS t, NULL AS x, {:n} AS y", values = { n, i: Math.floor(n), m: JSON.stringify({ k: n }), a: JSON.stringify([n, "<b>"]) }
    const row = new DynamicModel(shape); $app.db().newQuery(sql).bind(values).one(row)
    const rows = arrayOf(new DynamicModel(shape)); $app.db().newQuery(sql + " UNION ALL SELECT 1.5, 2, '{}', '[]', 'b', 'x', NULL").bind(values).all(rows)
    const floats = arrayOf(-0.1); $app.db().newQuery("SELECT {:n} UNION ALL SELECT 2").bind({ n }).column(floats)
    const data = { r, row, rows, floats, plain: { n, l: [n] }, got: r.get("n"), float: r.getFloat("n"), exp: r.publicExport(), fields: r.fieldsData(), db: r.dbExport($app), custom: r.customData(), copy: { ...r.publicExport() }, json: JSON.parse(JSON.stringify(r)), f: row.f, m: row.m, a: row.a }
    const values_ = ['.r.Get "n"', '.r.GetFloat "n"', '.r.GetInt "n"', '.r.GetRaw "n"', '.r.Get "custom"', '.plain.n', 'index .plain.l 0', '.got', '.float', '.exp.n', 'index .exp "n"', '.fields.n', '.db.n', '.custom.custom', '.copy.n', '.json.n', '.row.F', '.row.I', '.row.M.k', 'index .row.A 0', '.f', '.m.k', '(index .rows 0).F', 'index .floats 0', '.exp.g.Lon', '(.r.Get "g").Lon', '(.r.GetGeoPoint "g").Lat', '.r.PublicExport.n', '.r.FieldsData.n']
    for (const x of values_) line("number " + n + " " + x, () => $template.loadString('{{' + x + '}}|{{with $x := ' + x + '}}{{printf "%v|%.2f|%d" $x $x $x}}{{else}}empty{{end}}').render(data))
    const pages = {
      rows: '{{len .rows}}{{range $i, $x := .rows}} {{$i}}:{{.F}} {{.T}} {{printf "%.1f" .F}} {{len .A}} {{range .A}}[{{.}}]{{end}}{{range $k, $v := .M}}({{$k}}={{$v}}){{end}}{{end}}',
      "no rows": '{{range .none}}x{{else}}none{{end}}{{if .rows}} some{{end}}{{if .row.A}} list{{end}}{{if .row.M}} map{{end}}',
      nullable: '{{range .rows}}[{{.X}}][{{.Y}}][{{if .Y}}{{.Y}}{{else}}-{{end}}]{{end}}',
      json: '{{.r.Get "j"}} {{.exp.j}} {{.row.M}} {{.row.A}} {{.exp.g}} {{.r.Get "g"}}',
      "json in a script": '<script>var a = {{.r.Get "j"}}, b = {{.row.M}}, c = {{.row.A}}, d = {{.exp.g}}, e = {{.r.Get "n"}}, f = {{.exp.s}}, g = {{.r.Get "d"}}, h = {{.exp}}</script>',
      "json in an attribute": '<a data-x="{{.r.Get "j"}}" title={{.row.A}} href="/x?q={{.r.Get "j"}}&n={{.r.Get "n"}}">x</a>',
      others: '{{.r.Get "t"}} {{.r.Get "b"}} {{.r.Get "d"}} {{.r.Get "s"}} {{range .exp.s}}<{{.}}>{{end}} {{len .exp.s}} {{.exp.d}} {{.exp.t}} {{.r.Get "none"}}',
      compare: '{{eq .exp.n .row.F}} {{gt .row.F 1.5}} {{lt (.r.GetInt "n") 10}} {{eq .row.I 5}} {{and .exp.b .exp.n}} {{not .exp.n}}',
      map: '{{range $k, $v := .fields}}{{if ne $k "g" "j"}}{{$k}}={{$v}};{{end}}{{end}} {{len .row.M}}',
    }
    for (const [name, page] of Object.entries(pages)) line("page " + n + " " + name, () => $template.loadString(page).render(data))
  }
  return e.json(200, out)
})
routerAdd("GET", "/maps", (e) => {
  const out = [], line = (n, f) => { try { out.push(n + " -> " + JSON.stringify(f())) } catch (err) { out.push(n + " throws " + err) } }
  const r = new Record(new Collection({ name: "maps_x", fields: [{ name: "n", type: "number" }, { name: "j", type: "json" }, { name: "s", type: "select", maxSelect: 3, values: ["x", "y"] }] }))
  r.load({ n: 5, j: { a: 1 }, s: ["x", "y"], custom: [1, 2] }); r.withCustomData(true)
  const maps = { publicExport: () => r.publicExport(), fieldsData: () => r.fieldsData(), dbExport: () => r.dbExport($app), customData: () => r.customData() }
  for (const [name, get] of Object.entries(maps)) {
    line(name + " keys", () => Object.keys(get()).sort())
    line(name + " json", () => { const m = get(), sorted = {}; for (const k of Object.keys(m).sort()) sorted[k] = m[k]; return sorted })
    line(name + " spread", () => { const m = { ...get(), extra: 1 }; return [m.n, m.extra, Object.keys(m).length] })
    line(name + " for in", () => { const keys = []; for (const k in get()) keys.push(k); return keys.sort() })
    line(name + " in", () => { const m = get(); return ["n" in m, "none" in m, m.none === undefined, typeof m, Array.isArray(m), Array.isArray(m.s), String(m)] })
    line(name + " own", () => { const m = get(); return [Object.prototype.hasOwnProperty.call(m, "n"), Object.hasOwn(m, "none"), m.hasOwnProperty === undefined] })
    line(name + " change", () => { const m = get(); m.n = 7; m.added = { x: 1 }; delete m.j; m.added.x = 2; return [m.n, m.added, "j" in m, r.get("n"), get().added === undefined] })
    line(name + " list", () => { const m = get(); if (!m.s || !m.s.push) return typeof m.s; m.s.push("z"); return [m.s.length, m.s.join(), m.s.map((x) => x + 1), r.get("s").length] })
    line(name + " entries", () => Object.entries(get()).map(([k, v]) => k + "=" + JSON.stringify(v)).sort())
    line(name + " assign", () => { const m = Object.assign({}, get()); return Object.keys(m).length })
    line(name + " load", () => { const other = new Record(r.collection()); other.load(get()); return [other.get("n"), other.get("s"), other.getString("j")] })
    line(name + " destructured", () => { const { n, ...rest } = get(); return [n, Object.keys(rest).length] })
  }
  return e.json(200, out)
})
`);

const server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooks] });
try {
  const parts = await Promise.all(['numbers', 'templates', 'maps'].map(async (p) => [p, await (await fetch(server.url + '/' + p)).json()]));
  for (const [part, lines] of parts) for (const l of Array.isArray(lines) ? lines : [JSON.stringify(lines)]) console.log(`${part} ${l}`);
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10 });
}
