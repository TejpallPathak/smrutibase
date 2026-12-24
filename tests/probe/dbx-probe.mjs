// What PocketBase's $app.db(), $dbx, DynamicModel, arrayOf and the null* helpers give a JS hook (B9 phase 2 step 4),
// one line per case, so the outputs of PocketBase and SmrutiBase can be compared with diff. Each case is a function
// body run inside one route (new Function), in order: the early cases build SQL without running it, then a table is
// made and filled, read back into every kind of model, and changed; records, transactions and errors come last.
// Maps from Go (query params) are printed with sorted keys, because Go's map order is random; structs keep their order.
// Usage: node tests/probe/dbx-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/dbx", (e) => {
  const code = e.requestInfo().body.code
  const sorted = (v) => {
    if (Array.isArray(v)) return v.map(sorted)
    if (v && typeof v === "object") {
      const out = {}
      for (const k of Object.keys(v).sort()) out[k] = sorted(v[k])
      return out
    }
    return v
  }
  // a value as text: strings quoted, objects as their JSON (as goja or QuickJS writes it), unsorted
  const show = (v) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return "string " + JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean" || typeof v === "bigint") return typeof v + " " + String(v)
    if (typeof v === "function") return "function " + v.name + "/" + v.length
    let s
    try { s = JSON.stringify(v) } catch (err) { s = "(stringify: " + err + ")" }
    return typeof v + (Array.isArray(v) ? " array" : "") + " " + s
  }
  const sortedJson = (v) => JSON.stringify(sorted(v))
  const keys = (v) => Object.keys(v).join(",")
  let out
  try {
    const fn = new Function("e", "show", "sortedJson", "keys", code)
    const v = fn(e, show, sortedJson, keys)
    out = { value: typeof v === "string" && v.startsWith("=") ? v.slice(1) : show(v) }
  } catch (err) {
    out = { error: String(err) }
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

// Reads the table with the empty name (a DynamicModel's table, as dbx names an unnamed struct type) as JSON.
const dumpEmpty = 'const dump = () => { const rows = arrayOf(new DynamicModel({ id: nullString(), s: nullString(), n: nullFloat(), pk: nullString() })); $app.db().newQuery("SELECT id, s, n, pk FROM `` ORDER BY id").all(rows); return JSON.stringify(rows) }; ';

// [label, function body]. A body that returns a string starting with "=" prints it as it is.
const cases = [
  // ---- the objects themselves
  ['$dbx keys', 'return "=" + Object.keys($dbx).sort().join(",")'],
  ['$dbx functions', 'return "=" + Object.keys($dbx).sort().map((k) => k + ":" + typeof $dbx[k] + ":" + $dbx[k].length).join(",")'],
  ['typeof $app.db', 'return "=" + typeof $app.db + " " + $app.db.length'],
  ['db() type', 'const db = $app.db(); return "=" + typeof db + " " + (db === null)'],
  ['db() has the builder methods', 'const db = $app.db(); return "=" + ["newQuery","select","insert","upsert","update","delete","createTable","renameTable","dropTable","truncateTable","addColumn","dropColumn","renameColumn","alterColumn","addPrimaryKey","dropPrimaryKey","addForeignKey","dropForeignKey","createIndex","createUniqueIndex","dropIndex","quote","quoteSimpleTableName","quoteSimpleColumnName","generatePlaceholder","model","queryBuilder"].map((k) => k + ":" + typeof db[k]).join(",")'],
  ['select() has the query methods', 'const q = $app.db().select(); return "=" + ["select","andSelect","distinct","selectOption","from","where","andWhere","orWhere","join","innerJoin","leftJoin","rightJoin","orderBy","andOrderBy","groupBy","andGroupBy","having","andHaving","orHaving","union","unionAll","limit","offset","bind","andBind","build","one","all","row","column","rows","preFragment","postFragment","model"].map((k) => k + ":" + typeof q[k]).join(",")'],
  ['newQuery() has the query methods', 'const q = $app.db().newQuery("SELECT 1"); return "=" + ["sql","params","bind","execute","one","all","row","column","rows","prepare","close"].map((k) => k + ":" + typeof q[k]).join(",")'],
  ['an expression', 'const x = $dbx.exp("a = 1"); return "=" + typeof x + " " + typeof x.build + " " + JSON.stringify(x)'],
  ['a like expression', 'const x = $dbx.like("a", "b"); return "=" + typeof x + " " + typeof x.escape + " " + typeof x.match + " " + JSON.stringify(x)'],

  // ---- quoting helpers
  ['quote', 'return $app.db().quote("it\'s")'],
  ['quoteSimpleTableName', 'const db = $app.db(); return [db.quoteSimpleTableName("t"), db.quoteSimpleTableName("a.b"), db.quoteSimpleTableName("`x`")]'],
  ['quoteSimpleColumnName', 'const db = $app.db(); return [db.quoteSimpleColumnName("c"), db.quoteSimpleColumnName("*"), db.quoteSimpleColumnName("`c`")]'],
  ['generatePlaceholder', 'return $app.db().generatePlaceholder(3)'],

  // ---- SELECT building
  ['select *', 'const q = $app.db().select().from("t").build(); return [q.sql(), sortedJson(q.params())]'],
  ['select columns and aliases', 'return $app.db().select("a", "t.b", "c AS x", "d y", "count(*) n", "e as  z", "`f`", "g.*", "*").from("t").build().sql()'],
  ['select distinct and option', 'return $app.db().select("a").distinct(true).selectOption("SQL_NO_CACHE").from("t").build().sql()'],
  ['andSelect', 'return $app.db().select("a").andSelect("b", "c").from("t").build().sql()'],
  ['select again replaces', 'return $app.db().select("a").select("b").from("t").build().sql()'],
  ['from tables and aliases', 'return $app.db().select().from("t1", "t2 b", "t3 AS c", "s.t4", "(SELECT 1) sub", "{{t5}}").build().sql()'],
  ['no from', 'return $app.db().select("1").build().sql()'],
  ['joins', 'return $app.db().select().from("a").innerJoin("b", $dbx.exp("b.id = a.b")).leftJoin("c x", $dbx.exp("x.id = a.c")).rightJoin("d", null).join("CROSS JOIN", "e", $dbx.exp("")).build().sql()'],
  ['where exp with params', 'const q = $app.db().select().from("t").where($dbx.exp("a = {:a} AND b = {:b}", { a: 1, b: "x" })).build(); return [q.sql(), sortedJson(q.params())]'],
  ['andWhere and orWhere', 'return $app.db().select().from("t").where($dbx.exp("a")).andWhere($dbx.exp("b")).orWhere($dbx.exp("c")).build().sql()'],
  ['andWhere without where', 'return $app.db().select().from("t").andWhere($dbx.exp("b")).build().sql()'],
  ['orWhere without where', 'return $app.db().select().from("t").orWhere($dbx.exp("b")).build().sql()'],
  ['where null', 'return $app.db().select().from("t").where(null).build().sql()'],
  ['where an empty hash', 'return $app.db().select().from("t").where($dbx.hashExp({})).andWhere($dbx.exp("x")).build().sql()'],
  ['orderBy', 'return $app.db().select().from("t").orderBy("a", "b desc", "c ASC", "d  Desc", "t.e", "f desc ").build().sql()'],
  ['andOrderBy', 'return $app.db().select().from("t").orderBy("a").andOrderBy("b DESC").build().sql()'],
  ['groupBy and having', 'return $app.db().select("a", "count(*)").from("t").groupBy("a", "t.b").andGroupBy("c").having($dbx.exp("count(*) > 1")).andHaving($dbx.exp("a")).orHaving($dbx.exp("b")).build().sql()'],
  ['limit and offset', 'const db = $app.db(); return [db.select().from("t").limit(5).build().sql(), db.select().from("t").offset(3).build().sql(), db.select().from("t").limit(5).offset(3).build().sql(), db.select().from("t").limit(0).build().sql(), db.select().from("t").limit(-2).offset(-1).build().sql()]'],
  ['union', 'const db = $app.db(); const u = db.newQuery("SELECT b FROM u WHERE x = {:x}").bind({ x: 2 }); const q = db.select("a").from("t").where($dbx.exp("y = {:y}", { y: 1 })).union(u).unionAll(db.newQuery("SELECT c FROM v")).build(); return [q.sql(), sortedJson(q.params())]'],
  ['preFragment and postFragment', 'return $app.db().select().from("t").preFragment("WITH x AS (SELECT 1)").postFragment("-- end").limit(1).build().sql()'],
  ['bind and andBind', 'const q = $app.db().select().from("t").bind({ a: 1, b: 2 }).andBind({ b: 3, c: 4 }).build(); return sortedJson(q.params())'],
  ['bind replaces', 'const q = $app.db().select().from("t").bind({ a: 1 }).bind({ b: 2 }).build(); return sortedJson(q.params())'],
  ['where params win over bind', 'const q = $app.db().select().from("t").bind({ a: 1 }).where($dbx.exp("a = {:a}", { a: 9 })).build(); return sortedJson(q.params())'],

  // ---- $dbx expressions (through a WHERE clause)
  ['exp without params', 'return $app.db().select().from("t").where($dbx.exp("a = 1")).build().sql()'],
  ['exp with an empty string', 'return $app.db().select().from("t").where($dbx.exp("")).build().sql()'],
  ['hashExp', 'const q = $app.db().select().from("t").where($dbx.hashExp({ b: 1, a: null, c: [1, "x"], d: $dbx.exp("d > {:d}", { d: 5 }), e: [], "t.f": "y" })).build(); return [q.sql(), sortedJson(q.params())]'],
  ['hashExp with one key', 'return $app.db().select().from("t").where($dbx.hashExp({ a: true })).build().sql()'],
  ['hashExp with an empty expression', 'return $app.db().select().from("t").where($dbx.hashExp({ a: $dbx.exp(""), b: 2 })).build().sql()'],
  ['not', 'const db = $app.db(); return [db.select().from("t").where($dbx.not($dbx.exp("a"))).build().sql(), db.select().from("t").where($dbx.not($dbx.hashExp({}))).build().sql()]'],
  ['and and or', 'const db = $app.db(); const s = (x) => db.select().from("t").where(x).build().sql(); return [s($dbx.and()), s($dbx.and($dbx.exp("a"))), s($dbx.and($dbx.exp("a"), $dbx.exp("b"))), s($dbx.or($dbx.exp("a"), null, $dbx.exp(""), $dbx.exp("c"))), s($dbx.and($dbx.or($dbx.exp("a"), $dbx.exp("b")), $dbx.exp("c")))]'],
  ['in and notIn', 'const db = $app.db(); const s = (x) => { const q = db.select().from("t").where(x).build(); return q.sql() + " " + sortedJson(q.params()) }; return [s($dbx.in("a")), s($dbx.in("a", 1)), s($dbx.in("a", 1, "x", null, $dbx.exp("now()"))), s($dbx.notIn("a")), s($dbx.notIn("a", 1)), s($dbx.notIn("t.a", 1, 2))]'],
  ['in with an array argument', 'const q = $app.db().select().from("t").where($dbx.in("a", [1, 2])).build(); return [q.sql(), sortedJson(q.params())]'],
  ['like', 'const db = $app.db(); const s = (x) => { const q = db.select().from("t").where(x).build(); return q.sql() + " " + sortedJson(q.params()) }; return [s($dbx.like("a")), s($dbx.like("a", "x")), s($dbx.like("a", "50%_off\\\\now", "y")), s($dbx.orLike("a", "x", "y")), s($dbx.notLike("a", "x", "y")), s($dbx.orNotLike("a", "x", "y"))]'],
  ['like match and escape', 'const db = $app.db(); const s = (x) => { const q = db.select().from("t").where(x).build(); return q.sql() + " " + sortedJson(q.params()) }; return [s($dbx.like("a", "x%").match(false, true)), s($dbx.like("a", "x%").match(true, false)), s($dbx.like("a", "x%y").escape("%", "!%")), s($dbx.like("a", "x%y").escape())]'],
  ['like escape with an odd count', 'return $app.db().select().from("t").where($dbx.like("a", "x").escape("%")).build().sql()'],
  ['exists and notExists', 'const db = $app.db(); const s = (x) => db.select().from("t").where(x).build().sql(); return [s($dbx.exists($dbx.exp("SELECT 1"))), s($dbx.exists($dbx.exp(""))), s($dbx.notExists($dbx.exp("SELECT 1"))), s($dbx.notExists($dbx.exp("")))]'],
  ['between and notBetween', 'const db = $app.db(); const s = (x) => { const q = db.select().from("t").where(x).build(); return q.sql() + " " + sortedJson(q.params()) }; return [s($dbx.between("a", 1, 9)), s($dbx.notBetween("t.a", "x", null))]'],
  ['expressions number their params in order', 'const q = $app.db().select().from("t").where($dbx.and($dbx.hashExp({ a: 1 }), $dbx.in("b", 2, 3), $dbx.like("c", "z"), $dbx.between("d", 4, 5))).build(); return [q.sql(), sortedJson(q.params())]'],

  // ---- queryBuilder(): the SQLite query builder's clause builders
  ['queryBuilder methods', 'const qb = $app.db().queryBuilder(); return "=" + typeof qb + " " + JSON.stringify(qb) + " " + ["db","buildSelect","buildFrom","buildGroupBy","buildJoin","buildWhere","buildHaving","buildOrderByAndLimit","buildUnion","combineUnion","buildOrderBy","buildLimit"].map((k) => k + ":" + typeof qb[k]).join(",")'],
  ['queryBuilder buildSelect', 'const qb = $app.db().queryBuilder(); return [qb.buildSelect(["a", "t.b", "c AS x", "d y", "count(*) n"], false, ""), qb.buildSelect([], true, "SQL_X"), qb.buildSelect(null, false, ""), qb.buildSelect(["a"], true, "")]'],
  ['queryBuilder buildFrom and buildGroupBy', 'const qb = $app.db().queryBuilder(); return [qb.buildFrom(["t", "s.u x", "(SELECT 1) sub"]), qb.buildFrom([]), qb.buildGroupBy(["a", "t.b"]), qb.buildGroupBy([])]'],
  ['queryBuilder buildJoin', 'const qb = $app.db().queryBuilder(); const p = {}; const s = qb.buildJoin([{ join: "INNER JOIN", table: "b x", on: $dbx.exp("x.a = {:a}", { a: 1 }) }, { join: "LEFT JOIN", table: "c" }, { table: "d", on: $dbx.exp("") }], p); return [s, sortedJson(p), qb.buildJoin([], {})]'],
  ['queryBuilder buildJoin with other keys', 'return $app.db().queryBuilder().buildJoin([{ Join: "INNER JOIN", Table: "b", On: $dbx.exp("1") }, { x: 1 }], {})'],
  ['queryBuilder buildWhere and buildHaving', 'const qb = $app.db().queryBuilder(); const p = {}; return [qb.buildWhere($dbx.exp("a = {:a}", { a: 1 }), p), sortedJson(p), qb.buildWhere(null, {}), qb.buildWhere($dbx.exp(""), {}), qb.buildHaving($dbx.hashExp({ a: 1, b: [1, 2] }), {}), qb.buildHaving(null, {})]'],
  ['queryBuilder buildWhere with null params and no values', 'return $app.db().queryBuilder().buildWhere($dbx.exp("a = 1"), null)'],
  ['queryBuilder buildWhere with null params', 'return $app.db().queryBuilder().buildWhere($dbx.hashExp({ a: 1 }), null)'],
  ['queryBuilder buildOrderByAndLimit', 'const qb = $app.db().queryBuilder(); return [qb.buildOrderByAndLimit("SELECT 1", ["a", "b desc", "c ASC"], 5, 2), qb.buildOrderByAndLimit("S", [], -1, 0), qb.buildOrderByAndLimit("S", null, -1, 3), qb.buildOrderByAndLimit("S", ["a"], 0, -1)]'],
  ['queryBuilder buildOrderBy and buildLimit', 'const qb = $app.db().queryBuilder(); return [qb.buildOrderBy(["a", "b DESC"]), qb.buildOrderBy([]), qb.buildLimit(10, 0), qb.buildLimit(-1, 5), qb.buildLimit(0, 0), qb.buildLimit(-1, 0), qb.buildLimit(3, 4)]'],
  ['queryBuilder buildUnion and combineUnion', 'const db = $app.db(); const qb = db.queryBuilder(); const p = {}; const u = qb.buildUnion([{ all: true, query: db.newQuery("SELECT 2 WHERE x = {:x}").bind({ x: 1 }) }, { query: db.newQuery("SELECT 3") }], p); return [u, sortedJson(p), qb.buildUnion([], {}), qb.combineUnion("SELECT 1", u), qb.combineUnion("SELECT 1", "")]'],
  ['queryBuilder buildUnion without a query', 'return $app.db().queryBuilder().buildUnion([{ all: true }], {})'],
  ['queryBuilder db', 'const d = $app.db().queryBuilder().db(); const m = new DynamicModel({ n: 0 }); d.newQuery("SELECT 7 AS n").one(m); return [typeof d, typeof d.select, d.quote("x"), m.n]'],
  ['queryBuilder of the other builders', 'return [$app.concurrentDB(), $app.nonconcurrentDB(), $app.auxDB(), $app.auxConcurrentDB(), $app.auxNonconcurrentDB()].map((b) => b.queryBuilder().buildSelect(["a"], false, ""))'],
  ['queryBuilder wrong argument types', 'const qb = $app.db().queryBuilder(); const out = []; for (const f of [() => qb.buildSelect("a", false, ""), () => qb.buildFrom("t"), () => qb.buildJoin({}, {}), () => qb.buildOrderByAndLimit("S", ["a"], "x", 0), () => qb.buildWhere("a", {}), () => qb.buildSelect([1, null], 1, 5), () => qb.buildGroupBy(undefined), () => qb.buildWhere({}, {}), () => $app.db().select().where("a").build().sql(), () => qb.buildJoin(["x"], {}), () => qb.buildJoin([{ on: "a" }], {}), () => qb.buildJoin([{ on: {} }], {}), () => qb.buildJoin([{ join: 5, table: null }], {}), () => qb.buildUnion(["x"], {}), () => qb.buildUnion([{ query: "a" }], {}), () => qb.buildUnion([{ query: $dbx.exp("a") }], {}), () => qb.buildUnion([{ all: "yes", query: $app.db().newQuery("SELECT 1") }], {}), () => qb.buildSelect({ length: 2, 0: "a", 1: "b" }, false, ""), () => qb.buildSelect(new Set(["a", "b"]), false, ""), () => qb.buildSelect([{}, [1, 2], true], false, ""), () => qb.buildFrom(5)]) { try { out.push(String(f())) } catch (err) { out.push(String(err)) } } return out'],

  // ---- statements
  ['insert', 'const q = $app.db().insert("t", { b: 2, a: "x", c: null, d: $dbx.exp("now()") }); return [q.sql(), sortedJson(q.params())]'],
  ['insert nothing', 'return $app.db().insert("t", {}).sql()'],
  ['update', 'const q = $app.db().update("t", { b: 2, a: $dbx.exp("a + {:n}", { n: 1 }) }, $dbx.hashExp({ id: "x" })); return [q.sql(), sortedJson(q.params())]'],
  ['update without where', 'return $app.db().update("t", { a: 1 }, null).sql()'],
  ['delete', 'const db = $app.db(); return [db.delete("t", $dbx.exp("a = {:a}", { a: 1 })).sql(), db.delete("t", null).sql(), db.delete("s.t", $dbx.hashExp({})).sql()]'],
  ['upsert', 'const q = $app.db().upsert("t", { a: 1 }); return [q.sql(), sortedJson(q.params())]'],
  ['upsert runs', 'return $app.db().upsert("t", { a: 1 }).execute()'],
  ['createTable', 'return $app.db().createTable("t", { b: "TEXT", a: "INTEGER PRIMARY KEY" }, "WITHOUT ROWID", "STRICT").sql()'],
  ['table and column statements', 'const db = $app.db(); return [db.renameTable("a", "b").sql(), db.dropTable("a").sql(), db.truncateTable("a").sql(), db.addColumn("a", "c", "TEXT").sql(), db.dropColumn("a", "c").sql(), db.renameColumn("a", "c", "d").sql(), db.createIndex("a", "idx", "c", "d").sql(), db.createUniqueIndex("a", "uidx", "c").sql(), db.dropIndex("a", "idx").sql()]'],
  ['unsupported statements build an empty query', 'const db = $app.db(); return [db.alterColumn("a", "c", "TEXT").sql(), db.addPrimaryKey("a", "pk", "c").sql(), db.dropPrimaryKey("a", "pk").sql(), db.addForeignKey("a", "fk", ["c"], ["d"], "b").sql(), db.dropForeignKey("a", "fk").sql()]'],
  ['alterColumn runs', 'return $app.db().alterColumn("a", "c", "TEXT").execute()'],
  ['addPrimaryKey runs', 'return $app.db().addPrimaryKey("a", "pk", "c").execute()'],
  ['dropPrimaryKey runs', 'return $app.db().dropPrimaryKey("a", "pk").execute()'],
  ['addForeignKey runs', 'return $app.db().addForeignKey("a", "fk", ["c"], ["d"], "b").execute()'],
  ['dropForeignKey runs', 'return $app.db().dropForeignKey("a", "fk").execute()'],
  ['newQuery keeps its text', 'const q = $app.db().newQuery("SELECT [[a.b]], [[c]] FROM {{t}} WHERE x = {:x} AND y = {:y}"); return [q.sql(), sortedJson(q.params())]'],
  ['newQuery bind merges', 'const q = $app.db().newQuery("SELECT 1").bind({ a: 1, b: 2 }).bind({ b: 3 }); return sortedJson(q.params())'],

  // ---- a table to read and write
  ['create the table', 'const r = $app.db().createTable("dbx_t", { id: "TEXT PRIMARY KEY NOT NULL", n: "INTEGER", f: "REAL", s: "TEXT", b: "BOOLEAN", j: "JSON", d: "DATETIME", x: "BLOB", "u_v": "TEXT" }).execute(); return [typeof r, r.rowsAffected(), r.lastInsertId()]'],
  ['create it again', 'return $app.db().createTable("dbx_t", { id: "TEXT" }).execute()'],
  ['execute() result as JSON', 'const db = $app.db(); const out = [JSON.stringify(db.newQuery("SELECT 1").execute()), JSON.stringify(db.insert("dbx_t", { id: "rj" }).execute())]; $app.runInTransaction((tx) => { out.push(JSON.stringify(tx.db().delete("dbx_t", $dbx.hashExp({ id: "rj" })).execute())) }); return out'],
  ['insert r1', 'const r = $app.db().insert("dbx_t", { id: "r1", n: 1, f: 1.5, s: "one", b: true, j: \'{"a":1,"b":[1,2]}\', d: "2024-01-02 03:04:05.678Z", "u_v": "uv1" }).execute(); return [r.rowsAffected(), r.lastInsertId()]'],
  ['insert r2 with nulls', 'const r = $app.db().insert("dbx_t", { id: "r2", n: null, f: null, s: null, b: null, j: null, d: null }).execute(); return [r.rowsAffected(), r.lastInsertId()]'],
  ['insert r3 with odd values', 'return $app.db().insert("dbx_t", { id: "r3", n: "12", f: 2, s: 7, b: false, j: "[1,2,3]", d: "2024-05-06", "u_v": "" }).execute().rowsAffected()'],
  ['insert r4 with large and small numbers', 'return $app.db().insert("dbx_t", { id: "r4", n: 9007199254740991, f: -0, s: "", b: 0, j: "not json", d: "yesterday" }).execute().rowsAffected()'],
  ['insert r5 with text in numeric columns', 'return $app.db().insert("dbx_t", { id: "r5", n: "abc", f: "1.25", s: "x", b: "true", j: "{}", d: "" }).execute().rowsAffected()'],
  ['insert a taken id', 'return $app.db().insert("dbx_t", { id: "r1" }).execute()'],
  ['insert into a missing table', 'return $app.db().insert("dbx_nope", { id: "x" }).execute()'],
  ['insert an array value', 'return $app.db().insert("dbx_t", { id: "bad1", s: [1, 2] }).execute()'],
  ['insert an object value', 'return $app.db().insert("dbx_t", { id: "bad2", s: { a: 1 } }).execute()'],
  ['insert a Date value', 'return $app.db().insert("dbx_t", { id: "date1", s: new Date(Date.UTC(2024, 0, 2, 3, 4, 5, 678)) }).execute().rowsAffected()'],
  ['the Date as stored', 'const m = new DynamicModel({ s: "" }); $app.db().select("s").from("dbx_t").where($dbx.hashExp({ id: "date1" })).one(m); return m.s'],
  ['insert a DateTime value', 'return $app.db().insert("dbx_t", { id: "date2", s: new DateTime("2024-01-02 03:04:05.678Z") }).execute().rowsAffected()'],
  ['the DateTime as stored', 'const m = new DynamicModel({ s: "" }); $app.db().select("s").from("dbx_t").where($dbx.hashExp({ id: "date2" })).one(m); return m.s'],
  ['insert undefined and NaN', 'return $app.db().insert("dbx_t", { id: "odd1", s: undefined, f: NaN }).execute().rowsAffected()'],
  ['undefined and NaN as stored', 'const rows = arrayOf(new DynamicModel({ s: nullString(), f: nullFloat() })); $app.db().newQuery("SELECT s, f, typeof(s) AS ts, typeof(f) AS tf FROM dbx_t WHERE id = \'odd1\'").all(rows); return rows'],
  ['delete the odd rows', 'return $app.db().delete("dbx_t", $dbx.in("id", "date1", "date2", "odd1")).execute().rowsAffected()'],
  ['what SQLite stored', 'const rows = arrayOf(new DynamicModel({ id: "", tn: "", tf: "", ts: "", tb: "", tj: "", td: "" })); $app.db().newQuery("SELECT id, typeof(n) tn, typeof(f) tf, typeof(s) ts, typeof(b) tb, typeof(j) tj, typeof(d) td FROM dbx_t ORDER BY id").all(rows); return rows'],

  // ---- DynamicModel
  ['DynamicModel without a shape', 'return new DynamicModel()'],
  ['DynamicModel with an empty shape', 'return new DynamicModel({})'],
  ['DynamicModel defaults', 'const m = new DynamicModel({ s: "x", n: 5, f: 1.5, z: -0, b: true, a: [1, "a"], o: { k: 1 }, ns: nullString(), ni: nullInt(), nf: nullFloat(), nb: nullBool(), na: nullArray(), no: nullObject() }); return m'],
  ['DynamicModel property names', 'const m = new DynamicModel({ userId: "u", URL: "x", id: "i", a_b: "c", HTML5: "h", Ab: "y" }); return "=" + keys(m) + " " + JSON.stringify(m) + " " + [m.userId, m.URL, m.url, m.id, m.a_b, m.HTML5, m.htmL5, m.html5, m.Ab, m.ab].join("|")'],
  ['DynamicModel keys starting with a digit or underscore', 'return new DynamicModel({ "1a": "x" })'],
  ['DynamicModel key with an underscore first', 'return new DynamicModel({ _a: "x" })'],
  ['DynamicModel value types', 'const m = new DynamicModel({ s: "", n: 0, f: -0, b: false }); return "=" + [typeof m.s, typeof m.n, typeof m.f, typeof m.b, String(m.f), 1 / m.f].join(",")'],
  ['DynamicModel null helpers read', 'const m = new DynamicModel({ ns: nullString(), ni: nullInt() }); return "=" + [m.ns, m.ni, typeof m.ns].join(",")'],
  ['the null helpers alone', 'return [nullString(), nullInt(), nullFloat(), nullBool(), nullArray(), nullObject()].map((x) => typeof x + " " + JSON.stringify(x))'],
  ['DynamicModel set a field', 'const m = new DynamicModel({ s: "", n: 0 }); m.s = "set"; m.n = 7; return m'],
  ['DynamicModel set a field to another type', 'const m = new DynamicModel({ n: 0 }); m.n = "7"; return m'],
  ['DynamicModel add a property', 'const m = new DynamicModel({ n: 0 }); m.extra = 1; return [m.extra, JSON.stringify(m)]'],
  ['String of a DynamicModel', 'return "=" + String(new DynamicModel({ n: 0 }))'],
  ['two shapes share a type', 'const a = new DynamicModel({ n: 0 }), b = new DynamicModel({ n: 5 }); return [a.n, b.n]'],

  // ---- reading rows
  ['one into a model', 'const m = new DynamicModel({ id: "", n: 0, f: -0, s: "", b: false, j: {}, d: "", u_v: "", extra: "kept" }); $app.db().select("*").from("dbx_t").where($dbx.hashExp({ id: "r1" })).one(m); return m'],
  ['one, values as JS sees them', 'const m = new DynamicModel({ id: "", n: 0, f: -0, s: "", b: false, j: {}, d: "" }); $app.db().select("*").from("dbx_t").where($dbx.hashExp({ id: "r1" })).one(m); return "=" + [typeof m.n, typeof m.f, typeof m.b, typeof m.j, Array.isArray(m.j.b), m.j.a, typeof m.d, m.d].join(",")'],
  ['one with no rows', 'const m = new DynamicModel({ id: "" }); return $app.db().select("*").from("dbx_t").where($dbx.hashExp({ id: "none" })).one(m)'],
  ['one with no rows leaves the model', 'const m = new DynamicModel({ id: "kept" }); try { $app.db().select("*").from("dbx_t").where($dbx.hashExp({ id: "none" })).one(m) } catch (err) {} return m'],
  ['one returns', 'const m = new DynamicModel({ id: "" }); return $app.db().select("id").from("dbx_t").limit(1).one(m)'],
  ['all into arrayOf', 'const rows = arrayOf(new DynamicModel({ id: "", n: nullInt(), f: nullFloat(), s: nullString(), b: nullBool(), j: nullObject(), d: nullString() })); $app.db().select("*").from("dbx_t").where($dbx.in("id", "r1", "r2")).orderBy("id").all(rows); return rows'],
  ['arrayOf as JS sees it', 'const rows = arrayOf(new DynamicModel({ id: "" })); $app.db().select("id").from("dbx_t").orderBy("id").all(rows); return "=" + [typeof rows, Array.isArray(rows), rows.length, rows[0].id, rows.map((r) => r.id).join("+"), JSON.stringify(rows)].join(" ")'],
  ['arrayOf before the query', 'const rows = arrayOf(new DynamicModel({ id: "" })); return "=" + [typeof rows, Array.isArray(rows), rows.length, JSON.stringify(rows)].join(" ")'],
  ['all rows start from zero values', 'const rows = arrayOf(new DynamicModel({ id: "", s: "default", extra: "default" })); $app.db().select("id").from("dbx_t").where($dbx.hashExp({ id: "r1" })).all(rows); return rows'],
  ['all appends', 'const rows = arrayOf(new DynamicModel({ id: "" })); const q = () => $app.db().select("id").from("dbx_t").where($dbx.in("id", "r1", "r2")).orderBy("id"); q().all(rows); q().all(rows); return rows.length'],
  ['all with no rows', 'const rows = arrayOf(new DynamicModel({ id: "" })); $app.db().select("id").from("dbx_t").where($dbx.exp("0")).all(rows); return [rows.length, JSON.stringify(rows)]'],
  ['all returns', 'const rows = arrayOf(new DynamicModel({ id: "" })); return $app.db().select("id").from("dbx_t").all(rows)'],
  ['all into a model', 'return $app.db().select("id").from("dbx_t").all(new DynamicModel({ id: "" }))'],
  ['one into an array', 'return $app.db().select("id").from("dbx_t").one(arrayOf(new DynamicModel({ id: "" })))'],
  ['one into a plain object', 'return $app.db().select("id").from("dbx_t").one({})'],
  ['all into a plain array', 'return $app.db().select("id").from("dbx_t").all([])'],
  ['one into null', 'return $app.db().select("id").from("dbx_t").one(null)'],
  ['one into a string', 'return $app.db().select("id").from("dbx_t").one("x")'],
  ['all into arrayOf a string', 'const ids = arrayOf(""); return $app.db().select("id").from("dbx_t").all(ids)'],
  ['column into arrayOf a string', 'const ids = arrayOf(""); $app.db().select("id").from("dbx_t").orderBy("id").column(ids); return "=" + [Array.isArray(ids), ids.length, JSON.stringify(ids), typeof ids[0]].join(" ")'],
  ['column into arrayOf a number', 'const ns = arrayOf(0); $app.db().select("n").from("dbx_t").where($dbx.in("id", "r1", "r3", "r4")).orderBy("id").column(ns); return ns'],
  ['column with a NULL', 'const ns = arrayOf(0); return $app.db().select("n").from("dbx_t").where($dbx.in("id", "r1", "r2")).orderBy("id").column(ns)'],
  ['column into a model', 'return $app.db().select("id").from("dbx_t").column(new DynamicModel({ id: "" }))'],
  ['row into null helpers', 'const a = nullString(), b = nullInt(); $app.db().select("id", "n").from("dbx_t").where($dbx.hashExp({ id: "r1" })).row(a, b); return "=" + [typeof a, JSON.stringify(a), typeof b, JSON.stringify(b)].join(" ")'],
  ['row with too few targets', 'const a = nullString(); return $app.db().select("id", "n").from("dbx_t").limit(1).row(a)'],
  ['row with no rows', 'const a = nullString(); return $app.db().select("id").from("dbx_t").where($dbx.exp("0")).row(a)'],
  ['row into a plain value', 'return $app.db().select("id").from("dbx_t").limit(1).row("x")'],
  ['rows loop', 'const rows = $app.db().select("id").from("dbx_t").orderBy("id").rows(); const out = []; while (rows.next()) { const m = new DynamicModel({ id: "" }); rows.scanStruct(m); out.push(m.id) } rows.close(); return out'],
  ['rows columns', 'const rows = $app.db().select("id", "n AS num").from("dbx_t").limit(1).rows(); const c = rows.columns(); rows.close(); return c'],
  ['newQuery one with bind', 'const m = new DynamicModel({ a: 0, b: "", c: nullString() }); $app.db().newQuery("SELECT {:a} AS a, {:b} AS b, {:c} AS c").bind({ a: 3, b: "x", c: null }).one(m); return m'],
  ['newQuery a missing param', 'const m = new DynamicModel({ a: 0 }); return $app.db().newQuery("SELECT {:a} AS a").one(m)'],
  ['newQuery quoting runs', 'const m = new DynamicModel({ id: "" }); $app.db().newQuery("SELECT [[dbx_t.id]] FROM {{dbx_t}} WHERE [[id]] = {:id}").bind({ id: "r1" }).one(m); return m.id'],
  ['newQuery a syntax error', 'return $app.db().newQuery("SELEC 1").execute()'],
  ['newQuery a syntax error in one', 'return $app.db().newQuery("SELECT FROM WHERE").one(new DynamicModel({ a: "" }))'],
  ['newQuery an unknown column', 'return $app.db().newQuery("SELECT nope FROM dbx_t").all(arrayOf(new DynamicModel({ a: "" })))'],
  ['newQuery with leading spaces and lower case', 'const m = new DynamicModel({ n: 0 }); $app.db().newQuery("  \\n select count(*) AS n FROM dbx_t").one(m); return m.n'],
  ['newQuery WITH', 'const m = new DynamicModel({ n: 0 }); $app.db().newQuery("WITH x AS (SELECT 2 AS n) SELECT n FROM x").one(m); return m.n'],
  ['newQuery INSERT RETURNING', 'const m = new DynamicModel({ id: "", n: 0 }); $app.db().newQuery("INSERT INTO dbx_t (id, n) VALUES (\'ret1\', 42) RETURNING id, n").one(m); return m'],
  ['newQuery execute a SELECT', 'const r = $app.db().newQuery("SELECT 1").execute(); return [r.rowsAffected(), r.lastInsertId()]'],
  ['newQuery two statements', 'return $app.db().newQuery("UPDATE dbx_t SET s = \'a\' WHERE id = \'ret1\'; UPDATE dbx_t SET s = \'b\' WHERE id = \'ret1\'").execute().rowsAffected()'],
  ['after two statements', 'const m = new DynamicModel({ s: "" }); $app.db().select("s").from("dbx_t").where($dbx.hashExp({ id: "ret1" })).one(m); return m.s'],

  // ---- conversions into each field type
  ['string from each column', 'const rows = arrayOf(new DynamicModel({ id: "", n: "", f: "", s: "", b: "", j: "", d: "" })); return $app.db().select("id", "n", "f", "s", "b", "j", "d").from("dbx_t").where($dbx.in("id", "r1", "r3", "r4", "r5")).orderBy("id").all(rows) ?? rows'],
  ['string from NULL', 'return $app.db().select("s").from("dbx_t").where($dbx.hashExp({ id: "r2" })).one(new DynamicModel({ s: "" }))'],
  ['int from each value', 'const out = []; for (const id of ["r1", "r3", "r4", "r5"]) { const m = new DynamicModel({ n: 0 }); try { $app.db().select("n").from("dbx_t").where($dbx.hashExp({ id })).one(m); out.push(id + " " + m.n) } catch (err) { out.push(id + " " + err) } } return out'],
  ['int from a REAL', 'return $app.db().select("f").from("dbx_t").where($dbx.hashExp({ id: "r1" })).one(new DynamicModel({ f: 0 }))'],
  ['int from a whole REAL', 'const m = new DynamicModel({ f: 0 }); $app.db().select("f").from("dbx_t").where($dbx.hashExp({ id: "r3" })).one(m); return m.f'],
  ['int from NULL', 'return $app.db().select("n").from("dbx_t").where($dbx.hashExp({ id: "r2" })).one(new DynamicModel({ n: 0 }))'],
  ['int from text with spaces', 'return $app.db().newQuery("SELECT \' 5\' AS n").one(new DynamicModel({ n: 0 }))'],
  ['int from a big number', 'const m = new DynamicModel({ n: 0 }); $app.db().newQuery("SELECT 9223372036854775807 AS n").one(m); return [m.n, String(m.n), JSON.stringify(m)]'],
  ['float from each value', 'const out = []; for (const id of ["r1", "r3", "r4", "r5"]) { const m = new DynamicModel({ f: -0 }); try { $app.db().select("f").from("dbx_t").where($dbx.hashExp({ id })).one(m); out.push(id + " " + m.f + " " + JSON.stringify(m)) } catch (err) { out.push(id + " " + err) } } return out'],
  ['float from an INTEGER and text', 'const m = new DynamicModel({ a: -0, b: -0 }); $app.db().newQuery("SELECT 3 AS a, \'2.5e3\' AS b").one(m); return m'],
  ['float from bad text', 'return $app.db().newQuery("SELECT \'1,5\' AS a").one(new DynamicModel({ a: -0 }))'],
  ['bool from each value', 'const out = []; for (const id of ["r1", "r3", "r4", "r5"]) { const m = new DynamicModel({ b: false }); try { $app.db().select("b").from("dbx_t").where($dbx.hashExp({ id })).one(m); out.push(id + " " + m.b) } catch (err) { out.push(id + " " + err) } } return out'],
  ['bool from other values', 'const out = []; for (const v of ["2", "\'1\'", "\'t\'", "\'yes\'", "1.0", "\'TRUE\'", "\'0\'"]) { const m = new DynamicModel({ a: false }); try { $app.db().newQuery("SELECT " + v + " AS a").one(m); out.push(v + " " + m.a) } catch (err) { out.push(v + " " + err) } } return out'],
  ['object from each value', 'const out = []; for (const id of ["r1", "r3", "r4", "r5"]) { const m = new DynamicModel({ j: {} }); try { $app.db().select("j").from("dbx_t").where($dbx.hashExp({ id })).one(m); out.push(id + " " + JSON.stringify(m)) } catch (err) { out.push(id + " " + err) } } return out'],
  ['array from each value', 'const out = []; for (const id of ["r1", "r2", "r3", "r4", "r5"]) { const m = new DynamicModel({ j: [] }); try { $app.db().select("j").from("dbx_t").where($dbx.hashExp({ id })).one(m); out.push(id + " " + JSON.stringify(m)) } catch (err) { out.push(id + " " + err) } } return out'],
  ['object from NULL and from a number', 'const out = []; for (const v of ["NULL", "5", "\'\'", "\'null\'", "\'[1]\'"]) { const m = new DynamicModel({ a: {} }); try { $app.db().newQuery("SELECT " + v + " AS a").one(m); out.push(v + " " + JSON.stringify(m)) } catch (err) { out.push(v + " " + err) } } return out'],
  ['array from other values', 'const out = []; for (const v of ["NULL", "5", "\'\'", "\'null\'", "\'{\\"a\\":1}\'", "\'[1,[2,{\\"x\\":null}]]\'"]) { const m = new DynamicModel({ a: [] }); try { $app.db().newQuery("SELECT " + v + " AS a").one(m); out.push(v + " " + JSON.stringify(m)) } catch (err) { out.push(v + " " + err) } } return out'],
  ['null helpers from values', 'const out = []; for (const v of ["NULL", "5", "1.5", "\'x\'", "\'[1]\'", "\'{}\'"]) { const m = new DynamicModel({ s: nullString(), i: nullInt(), f: nullFloat(), b: nullBool(), a: nullArray(), o: nullObject() }); for (const k of ["s", "i", "f", "b", "a", "o"]) { try { $app.db().newQuery("SELECT " + v + " AS " + k).one(m) } catch (err) { m.s = "err " + k } } out.push(v + " " + JSON.stringify(m)) } return out'],
  ['a DATETIME column', 'const rows = arrayOf(new DynamicModel({ id: "", d: "" })); $app.db().select("id", "d").from("dbx_t").where($dbx.in("id", "r1", "r3", "r4", "r5")).orderBy("id").all(rows); return rows'],
  ['an integer in a DATETIME column', '$app.db().newQuery("CREATE TABLE dbx_dt (id INTEGER, d DATETIME)").execute(); $app.db().newQuery("INSERT INTO dbx_dt VALUES (1, 1767323045), (2, 1767323045678)").execute(); const rows = arrayOf(new DynamicModel({ d: "" })); $app.db().newQuery("SELECT d FROM dbx_dt ORDER BY id").all(rows); const n = new DynamicModel({ d: 0 }); $app.db().newQuery("SELECT d FROM dbx_dt WHERE id = 1").one(n); $app.db().newQuery("DROP TABLE dbx_dt").execute(); return [rows, n]'],
  ['two statements, the last one empty', 'const out = []; for (const q of ["SELECT 1 AS a; SELECT 2 AS a WHERE 1=0", "SELECT 1 AS a; SELECT 2 AS a WHERE 1=0; ", "SELECT 1 AS a; SELECT 2 AS a"]) { const rows = arrayOf(new DynamicModel({ a: 0 })); $app.db().newQuery(q).all(rows); out.push(rows) } return out'],
  ['a DATETIME column into an int', 'return $app.db().select("d").from("dbx_t").where($dbx.hashExp({ id: "r1" })).one(new DynamicModel({ d: 0 }))'],
  ['a BLOB', 'const m = new DynamicModel({ x: "", y: nullString() }); $app.db().newQuery("SELECT X\'6869\' AS x, X\'\' AS y").one(m); return m'],
  ['a column twice', 'const m = new DynamicModel({ a: "" }); $app.db().newQuery("SELECT \'first\' AS a, \'second\' AS a").one(m); return m.a'],
  ['a column name in other case', 'const m = new DynamicModel({ name: "" }); $app.db().newQuery("SELECT \'x\' AS NAME").one(m); return m.name'],
  ['an error names the column', 'return $app.db().newQuery("SELECT 1 AS a, \'x\' AS n").one(new DynamicModel({ a: 0, n: 0 }))'],

  // ---- changes
  ['update rows', 'const r = $app.db().update("dbx_t", { s: "changed" }, $dbx.in("id", "r1", "r3")).execute(); return [r.rowsAffected(), r.lastInsertId()]'],
  ['update nothing matched', 'return $app.db().update("dbx_t", { s: "x" }, $dbx.hashExp({ id: "none" })).execute().rowsAffected()'],
  ['update with an expression', 'const r = $app.db().update("dbx_t", { n: $dbx.exp("n + {:k}", { k: 10 }) }, $dbx.hashExp({ id: "r1" })).execute(); const m = new DynamicModel({ n: 0 }); $app.db().select("n").from("dbx_t").where($dbx.hashExp({ id: "r1" })).one(m); return [r.rowsAffected(), m.n]'],
  ['delete a row', 'return $app.db().delete("dbx_t", $dbx.hashExp({ id: "r5" })).execute().rowsAffected()'],
  ['an index and a unique index', 'const db = $app.db(); db.createIndex("dbx_t", "dbx_t_s", "s").execute(); db.createUniqueIndex("dbx_t", "dbx_t_uv", "u_v").execute(); const m = new DynamicModel({ n: 0 }); db.newQuery("SELECT count(*) AS n FROM sqlite_master WHERE tbl_name = \'dbx_t\' AND type = \'index\' AND name LIKE \'dbx_t_%\'").one(m); return m.n'],
  ['a unique index refuses', 'return $app.db().insert("dbx_t", { id: "u1", "u_v": "uv1" }).execute()'],
  ['drop an index', 'return $app.db().dropIndex("dbx_t", "dbx_t_s").execute().rowsAffected()'],
  ['add, rename and drop a column', 'const db = $app.db(); db.addColumn("dbx_t", "c1", "TEXT DEFAULT \'z\'").execute(); db.renameColumn("dbx_t", "c1", "c2").execute(); const m = new DynamicModel({ c2: "" }); db.select("c2").from("dbx_t").limit(1).one(m); db.dropColumn("dbx_t", "c2").execute(); return m.c2'],
  ['rename and truncate a table', 'const db = $app.db(); db.createTable("dbx_tmp", { a: "TEXT" }).execute(); db.insert("dbx_tmp", { a: "x" }).execute(); db.renameTable("dbx_tmp", "dbx_tmp2").execute(); const r = db.truncateTable("dbx_tmp2").execute(); db.dropTable("dbx_tmp2").execute(); return r.rowsAffected()'],
  ['drop a missing table', 'return $app.db().dropTable("dbx_none").execute()'],
  ['lastInsertId of a rowid table', 'const db = $app.db(); db.createTable("dbx_rowid", { id: "INTEGER PRIMARY KEY", a: "TEXT" }).execute(); db.insert("dbx_rowid", { a: "x" }).execute(); return db.insert("dbx_rowid", { a: "y" }).execute().lastInsertId()'],

  // ---- the other builders
  ['concurrentDB and nonconcurrentDB', 'const m = new DynamicModel({ n: 0 }); $app.concurrentDB().newQuery("SELECT 5 AS n").one(m); const r = $app.nonconcurrentDB().newQuery("UPDATE dbx_t SET s = \'nc\' WHERE id = \'r3\'").execute(); return [m.n, r.rowsAffected()]'],
  ['auxDB', 'const m = new DynamicModel({ n: 0 }); $app.auxDB().newQuery("SELECT count(*) >= 0 AS n FROM _logs").one(m); return m.n'],
  ['auxDB has no app tables', 'return $app.auxDB().select().from("dbx_t").all(arrayOf(new DynamicModel({ id: "" })))'],
  ['db() with params on a builder from the transaction', 'return $app.runInTransaction((tx) => { const m = new DynamicModel({ n: 0 }); tx.db().newQuery("SELECT count(*) AS n FROM dbx_t").one(m); return m.n })'],
  ['a transaction that fails rolls back', 'try { $app.runInTransaction((tx) => { tx.db().insert("dbx_t", { id: "tx1" }).execute(); throw new Error("stop") }) } catch (err) {} const m = new DynamicModel({ n: 0 }); $app.db().newQuery("SELECT count(*) AS n FROM dbx_t WHERE id = \'tx1\'").one(m); return m.n'],
  ['a transaction sees its own writes', 'return $app.runInTransaction((tx) => { tx.db().insert("dbx_t", { id: "tx2" }).execute(); const m = new DynamicModel({ n: 0 }); tx.db().newQuery("SELECT count(*) AS n FROM dbx_t WHERE id = \'tx2\'").one(m); if (m.n !== 1) throw new Error("not seen: " + m.n); tx.db().delete("dbx_t", $dbx.hashExp({ id: "tx2" })).execute() })'],

  // ---- records
  ['make a collection', 'const c = new Collection({ name: "dbx_posts", type: "base", fields: [{ name: "title", type: "text" }, { name: "n", type: "number" }, { name: "tags", type: "json" }] }); $app.save(c); for (const [t, n] of [["a", 1], ["b", 2], ["c", 3]]) { const r = new Record(c); r.set("title", t); r.set("n", n); r.set("tags", [t]); $app.save(r) } return c.name'],
  ['recordQuery all', 'const recs = arrayOf(new Record); $app.recordQuery("dbx_posts").orderBy("title").all(recs); return "=" + [recs.length, recs.map((r) => r.get("title") + ":" + r.get("n") + ":" + JSON.stringify(r.get("tags"))).join(","), recs[0].collection().name, typeof recs[0].id].join(" ")'],
  ['recordQuery one', 'const rec = new Record(); $app.recordQuery("dbx_posts").andWhere($dbx.hashExp({ title: "b" })).one(rec); return "=" + [rec.get("title"), rec.get("n"), rec.collection().name, rec.isNew()].join(" ")'],
  ['recordQuery sql', 'return $app.recordQuery("dbx_posts").andWhere($dbx.hashExp({ title: "b" })).limit(2).build().sql()'],
  ['recordQuery by collection', 'const c = $app.findCollectionByNameOrId("dbx_posts"); return $app.recordQuery(c).build().sql()'],
  ['recordQuery no rows', 'return $app.recordQuery("dbx_posts").andWhere($dbx.hashExp({ title: "none" })).one(new Record())'],
  ['recordQuery unknown collection', 'return $app.recordQuery("dbx_none").all(arrayOf(new Record))'],
  ['recordQuery unknown collection sql', 'return $app.recordQuery("dbx_none").build().sql()'],
  ['recordQuery into a DynamicModel', 'const rows = arrayOf(new DynamicModel({ title: "", n: -0 })); $app.recordQuery("dbx_posts").orderBy("title").all(rows); return rows'],
  ['recordQuery count', 'const m = new DynamicModel({ c: 0 }); $app.recordQuery("dbx_posts").select("count(*) c").one(m); return m.c'],
  ['db select into records', 'const recs = arrayOf(new Record); $app.db().select("*").from("dbx_posts").orderBy("title").all(recs); return "=" + recs.length + " " + recs.map((r) => JSON.stringify(r.id) + ":" + JSON.stringify(r.get("title"))).join(",")'],
  ['collectionQuery', 'const cols = arrayOf(new Collection); $app.collectionQuery().andWhere($dbx.hashExp({ name: "dbx_posts" })).all(cols); return "=" + cols.length + " " + cols[0].name + " " + cols[0].fields.length'],
  ['collectionQuery sql', 'return $app.collectionQuery().build().sql()'],
  ['logQuery sql', 'return $app.logQuery().build().sql()'],
  ['findRecordsByFilter still works', 'return $app.findRecordsByFilter("dbx_posts", "n > {:n}", "title", 10, 0, { n: 1 }).map((r) => r.get("title"))'],

  // ---- a builder's model(): dbx's ModelQuery on the struct's db fields (a DynamicModel's are its keys, and its table
  // name is empty, as dbx names an unnamed struct type)
  ['model() methods', 'const q = $app.db().model(new DynamicModel({ id: "" })); return "=" + typeof q + " " + JSON.stringify(q) + " " + ["context", "withContext", "exclude", "insert", "update", "delete"].map((k) => k + ":" + typeof q[k]).join(",")'],
  ['model() of values that are not struct pointers', 'const out = []; const vals = { object: {}, null: null, undefined: undefined, number: 5, string: "x", array: [], date: new Date(0), func: () => 1, hashExp: $dbx.hashExp({ a: 1 }), arrayOf: arrayOf(new DynamicModel({ a: "" })), nullString: nullString(), nullObject: nullObject(), dateTime: new DateTime() }; for (const [k, v] of Object.entries(vals)) { const q = $app.db().model(v); for (const op of ["insert", "update", "delete"]) { try { q[op](); out.push(k + " " + op + " ok") } catch (err) { out.push(k + " " + op + " " + err) } } } return out'],
  ['model() of expressions', 'const out = []; for (const [k, v] of Object.entries({ exp: $dbx.exp("a"), not: $dbx.not($dbx.exp("a")), and: $dbx.and($dbx.exp("a")), in: $dbx.in("a", 1), like: $dbx.like("a", "b"), exists: $dbx.exists($dbx.exp("a")), between: $dbx.between("a", 1, 2) })) { const q = $app.db().model(v); for (const op of ["insert", "update", "delete"]) { try { q[op](); out.push(k + " " + op + " ok") } catch (err) { out.push(k + " " + op + " " + err) } } } return out'],
  ['model() of a DynamicModel before its table exists', 'const out = []; const q = $app.db().model(new DynamicModel({ id: "m1", s: "x" })); for (const op of ["insert", "update", "delete"]) { try { q[op](); out.push(op + " ok") } catch (err) { out.push(op + " " + err) } } return out'],
  ['model() without a primary key', 'const out = []; const q = $app.db().model(new DynamicModel({ s: "x" })); for (const op of ["update", "delete"]) { try { q[op](); out.push(op + " ok") } catch (err) { out.push(op + " " + err) } } return out'],
  ['model() of a DynamicModel with a record field', 'const out = []; for (const f of [() => $app.db().model(new DynamicModel({ id: "m0", r: new Record() })).insert(), () => $app.db().model(new DynamicModel({ id: "m0", d: new DynamicModel({ x: "" }) })).update()]) { try { f(); out.push("ok") } catch (err) { out.push(String(err)) } } return out'],
  ['make the table with the empty name', 'return $app.db().createTable("", { id: "TEXT PRIMARY KEY", s: "TEXT", n: "REAL", pk: "TEXT" }).execute().rowsAffected()'],
  ['model() insert', dumpEmpty + 'const r = $app.db().model(new DynamicModel({ id: "m1", s: "x", n: 5 })).insert(); return "=" + show(r) + " " + dump()'],
  ['model() insert some fields', dumpEmpty + '$app.db().model(new DynamicModel({ id: "m2", s: "y", n: 6 })).insert("Id", "S", "s", "Nope"); return "=" + dump()'],
  ['model() insert with exclude', dumpEmpty + '$app.db().model(new DynamicModel({ id: "m3", s: "z", n: 7 })).exclude("N", "s").insert(); return "=" + dump()'],
  ['model() exclude replaces the list', dumpEmpty + 'const q = $app.db().model(new DynamicModel({ id: "m4", s: "w", n: 8 })); q.exclude("S").exclude("N").insert(); return "=" + dump()'],
  ['model() insert an existing row', 'return $app.db().model(new DynamicModel({ id: "m1" })).insert()'],
  ['model() update', dumpEmpty + 'const r = $app.db().model(new DynamicModel({ id: "m1", s: "changed", n: 9 })).update(); return "=" + show(r) + " " + dump()'],
  ['model() update some fields', dumpEmpty + '$app.db().model(new DynamicModel({ id: "m2", s: "no", n: 10 })).update("N", "Id"); return "=" + dump()'],
  ['model() update with exclude', dumpEmpty + '$app.db().model(new DynamicModel({ id: "m3", s: "yes", n: 11 })).exclude("N").update(); return "=" + dump()'],
  ['model() update with every field excluded', dumpEmpty + 'try { $app.db().model(new DynamicModel({ id: "m3", s: "a" })).exclude("S").update() } catch (err) { return "=" + err + " " + dump() } return "=" + dump()'],
  ['model() update a missing row', dumpEmpty + 'const r = $app.db().model(new DynamicModel({ id: "none", s: "x" })).update(); return "=" + show(r) + " " + dump()'],
  ['model() delete', dumpEmpty + 'const r = $app.db().model(new DynamicModel({ id: "m2" })).delete(); return "=" + show(r) + " " + dump()'],
  ['model() with a pk field', dumpEmpty + 'const db = $app.db(); db.model(new DynamicModel({ pk: "k1", id: "m5", s: "p" })).insert(); db.model(new DynamicModel({ pk: "k1", id: "m6", s: "q" })).update(); const a = dump(); db.model(new DynamicModel({ pk: "k1" })).delete(); return "=" + a + " " + dump()'],
  ['model() with an ID field', dumpEmpty + '$app.db().model(new DynamicModel({ ID: "m1", s: "by ID" })).update(); return "=" + dump()'],
  ['model() values of each type', dumpEmpty + 'const db = $app.db(); db.model(new DynamicModel({ id: "m7", s: true, n: nullFloat(), pk: [1, "x"] })).insert(); db.model(new DynamicModel({ id: "m8", s: { b: 1, a: [2] }, pk: new DateTime("2024-01-02 03:04:05.678Z") })).insert(); db.model(new DynamicModel({ id: "m9", s: new Date(Date.UTC(2024, 0, 2, 3, 4, 5, 678)), n: -0.5 })).insert(); return "=" + dump()'],
  ['model() auto-increment', 'const db = $app.db(); db.dropTable("").execute(); db.createTable("", { id: "INTEGER PRIMARY KEY", s: "TEXT", n: "REAL", pk: "TEXT" }).execute(); const a = new DynamicModel({ id: 0, s: "a" }); db.model(a).insert(); const b = new DynamicModel({ id: nullInt(), s: "b" }); db.model(b).insert(); const c = new DynamicModel({ id: 10, s: "c" }); db.model(c).insert(); const d = new DynamicModel({ id: -0, s: "d" }); db.model(d).insert(); const f = new DynamicModel({ id: 0, s: "f" }); db.model(f).insert("S"); return [JSON.stringify(a), JSON.stringify(b), b.id, JSON.stringify(c), JSON.stringify(d), JSON.stringify(f)]'],
  ['drop the table with the empty name', 'return $app.db().dropTable("").execute().rowsAffected()'],
  ['model() of a record', 'const db = $app.db(); const out = []; const rec = $app.findFirstRecordByData("dbx_posts", "title", "a"); for (const op of ["insert", "update"]) { try { db.model(rec)[op](); out.push(op + " ok") } catch (err) { out.push(op + " " + err) } } db.model(rec).delete(); const recs = arrayOf(new Record); $app.recordQuery("dbx_posts").orderBy("title").all(recs); out.push(recs.map((r) => r.get("title")).join(",")); return out'],
  ['model() insert a new record', 'const c = $app.findCollectionByNameOrId("dbx_posts"); const r = new Record(c); r.set("id", "modelrec00001"); r.set("title", "ignored"); $app.db().model(r).insert(); const got = $app.findRecordById("dbx_posts", "modelrec00001"); return "=" + JSON.stringify([got.get("title"), got.get("n"), got.get("tags"), String(got.get("created"))])'],
  ['model() of a record without a collection', 'return $app.db().model(new Record())'],
  ['model() of a collection', 'const db = $app.db(); const c = $app.findCollectionByNameOrId("dbx_posts"); const out = []; for (const [label, f] of [["insert", () => db.model(c).insert()], ["update", () => db.model(c).update()], ["insert Name", () => db.model(c).insert("Name")], ["insert Id", () => db.model(c).insert("Id")], ["update Nope", () => db.model(c).update("Nope")], ["update AuthRule", () => db.model(c).update("AuthRule")], ["update ViewQuery", () => db.model(c).update("ViewQuery")], ["update AuthAlert.Enabled", () => db.model(c).update("AuthAlert.Enabled")], ["update OAuth2.Providers", () => db.model(c).update("OAuth2.Providers")], ["update PasswordAuth.IdentityFields", () => db.model(c).update("PasswordAuth.IdentityFields")], ["update with exclude", () => db.model(c).exclude("OAuth2.Providers").update()], ["update with two excluded", () => db.model(c).exclude("OAuth2.Providers", "PasswordAuth.IdentityFields").update()]]) { try { f(); out.push(label + " ok") } catch (err) { out.push(label + " " + err) } } return out'],
  ['model() of a collection: a rule and the stored columns', 'const db = $app.db(); const c = $app.findCollectionByNameOrId("dbx_posts"); c.listRule = "id != \'\'"; db.model(c).update("ListRule"); db.model(c).update("Fields", "Indexes", "RawOptions", "Created", "System", "Type"); const m = new DynamicModel({ listRule: nullString(), fields: "", indexes: "", options: nullString(), created: "", system: false, type: "" }); db.newQuery("SELECT listRule, fields, indexes, options, created, system, type FROM _collections WHERE name = \'dbx_posts\'").one(m); return "=" + JSON.stringify([m.listRule, m.indexes, m.options, m.created === String(c.created), m.system, m.type, m.fields])'],
  ['model() of a new collection', 'const out = []; const c = new Collection({ name: "dbx_model_new", type: "base" }); for (const attrs of [["Name", "Id", "RawOptions", "Fields", "Created"], ["Name", "Id", "Fields", "Created", "Updated"]]) { try { $app.db().model(c).insert(...attrs); out.push("ok") } catch (err) { out.push(String(err)) } } const m = new DynamicModel({ id: "", options: nullString(), fields: "", created: "", updated: "" }); try { $app.db().newQuery("SELECT id, options, fields, created, updated FROM _collections WHERE name = \'dbx_model_new\'").one(m); out.push(JSON.stringify([m.id === c.id, m.options, m.fields, m.created, m.updated])) } catch (err) { out.push(String(err)) } $app.db().delete("_collections", $dbx.hashExp({ name: "dbx_model_new" })).execute(); return out'],

  // ---- a select query's model(), and one() and all() without FROM (the table is the target's, as dbx's TableMapper
  // names it: a record's collection, an unnamed struct's empty name, a Go type's name in snake case)
  ['select model()', 'const m = new DynamicModel({ id: "", s: nullString() }); $app.db().select("id", "s").from("dbx_t").model("r1", m); return m'],
  ['select model() with other targets', 'const out = []; for (const [k, m] of Object.entries({ pkKey: new DynamicModel({ pk: "", s: "" }), noKey: new DynamicModel({ s: "" }), idKey: new DynamicModel({ ID: "", s: "" }), exp: $dbx.exp("x"), like: $dbx.like("a"), dateTime: new DateTime(), date: new Date(0), object: {}, string: "x", nullString: nullString(), arrayOf: arrayOf(new DynamicModel({ s: "" })), hashExp: $dbx.hashExp({}) })) { try { $app.db().select().from("dbx_t").model("r1", m); out.push(k + " ok " + JSON.stringify(m)) } catch (err) { out.push(k + " " + err) } } return out'],
  ['select model() into a record', 'const r = new Record($app.findCollectionByNameOrId("dbx_posts")); $app.db().select().from("dbx_posts").model($app.findFirstRecordByData("dbx_posts", "title", "b").id, r); return r.get("title")'],
  ['select model() into null', 'return $app.db().select().from("dbx_t").model("r1", null)'],
  ['one and all without FROM', 'const out = []; for (const [k, f] of Object.entries({ exp: () => $app.db().select().one($dbx.exp("x")), strings: () => $app.db().select().all(arrayOf("")), ints: () => $app.db().select().all(arrayOf(0)), floats: () => $app.db().select().all(arrayOf(0.5)), nullStrings: () => $app.db().select().all(arrayOf(nullString())), models: () => $app.db().select().all(arrayOf(new DynamicModel({ a: "" }))), model: () => $app.db().select().one(new DynamicModel({ a: "" })), maps: () => $app.db().select().all(arrayOf({})), dateTimes: () => $app.db().select().all(arrayOf(new DateTime())), dates: () => $app.db().select().all(arrayOf(new Date())), dateTime: () => $app.db().select().one(new DateTime()), objects: () => $app.db().select().all(arrayOf(nullObject())), bools: () => $app.db().select().all(arrayOf(true)), collections: () => $app.db().select().all(arrayOf(new Collection())), record: () => $app.db().select().one(new Record($app.findCollectionByNameOrId("dbx_posts"))), slices: () => $app.db().select().all(arrayOf(arrayOf(""))) })) { try { f(); out.push(k + " ok") } catch (err) { out.push(k + " " + err) } } return out'],
  ['all without FROM into records of no collection', 'return $app.db().select().all(arrayOf(new Record))'],
  ['one without FROM into a record of no collection', 'return $app.db().select().one(new Record())'],
  ['all without FROM into arrays', 'return $app.db().select().all(arrayOf([]))'],
  ['one without FROM into null', 'return $app.db().select().one(null)'],

  // ---- clean up
  ['drop the tables', 'const db = $app.db(); db.dropTable("dbx_t").execute(); db.dropTable("dbx_rowid").execute(); $app.delete($app.findCollectionByNameOrId("dbx_posts")); return "done"'],
];

// ---- dev mode: what each script query prints ("[N.NNms] sql" with the values written in, the {{ }} and [[ ]]
// marks as backticks, nil as NULL; the data database only). Only lines with "dbx_dev" are kept, as the servers' own
// queries differ.
const devCases = [
  ['dev create a table', 'return $app.db().createTable("dbx_dev", { id: "TEXT PRIMARY KEY", n: "REAL", s: "TEXT", b: "BLOB" }).execute().rowsAffected() >= 0'],
  ['dev insert', 'return $app.db().insert("dbx_dev", { id: "a", n: 1.5, s: "it\'s", b: null }).execute().rowsAffected()'],
  ['dev insert numbers and bools', 'return $app.db().insert("dbx_dev", { id: "b", n: 1e21, s: true }).execute().rowsAffected()'],
  ['dev insert a big and a small number', 'return $app.db().insert("dbx_dev", { id: "c", n: 1234567, s: 0.000012 }).execute().rowsAffected()'],
  ['dev insert a DateTime', 'return $app.db().insert("dbx_dev", { id: "d", s: new DateTime("2024-01-02 03:04:05.678Z") }).execute().rowsAffected()'],
  ['dev insert a Date', 'return $app.db().insert("dbx_dev", { id: "e", s: new Date(Date.UTC(2024, 0, 2, 3, 4, 5, 678)) }).execute().rowsAffected()'],
  ['dev select', 'const m = new DynamicModel({ id: "" }); $app.db().select("id").from("dbx_dev").where($dbx.hashExp({ id: "a", s: ["x", null, true] })).orderBy("id DESC").limit(1).one(m); return m.id'],
  ['dev quoting marks', 'const m = new DynamicModel({ id: "" }); $app.db().newQuery("SELECT [[dbx_dev.id]], {{dbx_dev}}.[[n]] FROM {{dbx_dev}} WHERE [[id]] = {:id} AND \'[[x]]\' <> {:z}").bind({ id: "a", z: "{{y}}" }).one(m); return m.id'],
  ['dev a failing query', 'try { $app.db().newQuery("SELEC 1 FROM dbx_dev").execute() } catch (err) { return String(err) }'],
  ['dev a list and a map value', 'const out = []; for (const v of [[1, "x", null, true], { b: "x", a: 1 }]) { try { $app.db().newQuery("SELECT {:v} AS v FROM dbx_dev").bind({ v }).one(new DynamicModel({ v: "" })) } catch (err) { out.push(String(err)) } } return out'],
  ['dev a missing param', 'try { $app.db().newQuery("SELECT {:nope} FROM dbx_dev").execute() } catch (err) { return String(err) }'],
  ['dev rows and column', 'const ids = arrayOf(""); $app.db().select("id").from("dbx_dev").column(ids); const rows = $app.db().select("id").from("dbx_dev").rows(); rows.close(); return ids.length'],
  ['dev recordQuery and collectionQuery', 'try { $app.recordQuery("dbx_dev").one(new Record()) } catch (err) {} const cols = arrayOf(new Collection); $app.collectionQuery().andWhere($dbx.hashExp({ name: "dbx_dev" })).all(cols); return cols.length'],
  ['dev aux queries print nothing', 'const m = new DynamicModel({ n: 0 }); $app.auxDB().newQuery("SELECT 1 AS n, \'dbx_dev\' AS x").one(m); return m.n'],
  ['dev a transaction', 'return $app.runInTransaction((tx) => { tx.db().update("dbx_dev", { s: "tx" }, $dbx.hashExp({ id: "a" })).execute() })'],
  ['dev model statements', 'const db = $app.db(); db.createTable("", { id: "TEXT PRIMARY KEY", s: "TEXT", n: "REAL", j: "JSON" }).execute(); db.model(new DynamicModel({ id: "dbx_dev_m1", s: "x", n: 1.5, j: { a: [1] } })).insert(); db.model(new DynamicModel({ id: "dbx_dev_m1", s: "y", n: nullFloat() })).update("S", "N"); db.model(new DynamicModel({ id: "dbx_dev_m1" })).delete(); db.dropTable("").execute(); return "ok"'],
  ['dev model auto-increment', 'const db = $app.db(); db.createTable("", { id: "INTEGER PRIMARY KEY", s: "TEXT" }).execute(); const m = new DynamicModel({ id: 0, s: "dbx_dev_auto" }); db.model(m).insert(); db.dropTable("").execute(); return m.id'],
  ['dev drop the table', 'return $app.db().dropTable("dbx_dev").execute().rowsAffected() >= 0'],
];

const dir = mkdtempSync(join(tmpdir(), `dbx-probe-${kind}-`));
writeFileSync(join(dir, 'dbx.pb.js'), hooks);

// Runs the cases against a server; after each, what it printed meanwhile (filtered by printed()).
const runCases = async (server, list, printed) => {
  const su = new PocketBase(server.url);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  for (const [label, code] of list) {
    const before = server.stdout().length;
    const res = await fetch(server.url + '/dbx', {
      method: 'POST',
      headers: { 'content-type': 'application/json', authorization: su.authStore.token },
      body: JSON.stringify({ code }),
    });
    const text = await res.text();
    let line;
    try {
      const j = JSON.parse(text);
      line = 'error' in j ? `error ${j.error}` : j.value;
    } catch {
      line = `${res.status} ${text}`;
    }
    console.log(`${label}: ${res.status === 200 ? line : `${res.status} ${text}`}`);
    if (printed) {
      await new Promise((r) => setTimeout(r, 200));
      for (const l of printed(server.stdout().slice(before))) console.log(`  ${l}`);
    }
  }
};

try {
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
  try {
    await runCases(server, cases);
  } finally {
    await server.stop();
  }
  const dev = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--dev'] });
  try {
    await runCases(dev, devCases, (text) => text.replace(/\x1b\[[0-9;]*m/g, '').replace(/\r/g, '').split('\n')
      .filter((l) => l.includes('dbx_dev')).map((l) => l.replace(/^\[\d+\.\d\dms\] /, '[N.NNms] ')));
  } finally {
    await dev.stop();
  }
} finally {
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
