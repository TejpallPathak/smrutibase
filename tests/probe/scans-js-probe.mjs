// What a query's values become (database/sql's Scan, modernc's driver, dbx and PocketBase's own types): every kind of
// value that SQLite can give, into every kind of place a script or a record has for it. Three parts: a value of a query
// into a DynamicModel, row() and column(); values stored in columns of each declared type; values stored in the columns
// of a collection, as another program could have written them, read as a record in a hook and through the API.
// One line for each value: node tests/probe/scans-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const values = ['NULL', '0', '1', '-1', '2', '10', '39', '65', '173', '8232', '55296', '128512', '9223372036854775807', '0.0', '1.0', '1.5', '-2.5', '1e21', '9e999', '-9e999', '1e-7', '123456789.125',
  "''", "'0'", "'1'", "'t'", "'TRUE'", "'yes'", "'false'", "'abc'", "' 5'", "'5 '", "'+7'", "'-7'", "'-'", "'+'", "'1.5'", "'1.'", "'1e'", "'1e3'", "'0x10'", "'1_000'", "'99999999999999999999'", "'-99999999999999999999'", "'9223372036854775808'", "'-9223372036854775808'",
  "'NaN'", "'inf'", "'-Infinity'", "'null'", "'nul'", "'{}'", "'[]'", "'{\"a\":1,\"b\":[1.0,2]}'", "'[1,\"a\",null]'", "'{\"a\":1'", "'{\"a\"'", "'[1,'", "'[\"a\"'", "'[\"a\",\"b\"]'", "'[\"a\",\"a\",\"\"]'", "'\"text\"'", "'\"te'", "'\"\\u12'", "'{\"lon\":1.5,\"lat\":2}'",
  "'2024-01-02'", "'2024-01-02 03:04:05.678Z'", "'2024-01-02 03:04:05'", "'2024-01-02T03:04:05+02:00'", "'2024-13-45'", "'03:04'", '1704164645', 'char(0)', 'char(7,8,9,10,11,12,13,39,34,92)', "'é日😀'", "X''", "X'61'", "X'31'", "X'ff00'", "X'7b7d'", "X'5b315d'", "X'74727565'", "X'323032342d30312d3032'"];

// As a number it is a time that Go's calendar can't hold: it goes on in the year 292277026596.
const smallest = "'-9223372036854775808'";

const hooks = String.raw`
routerAdd("POST", "/scan", (e) => {
  const { values, columns } = e.requestInfo().body, out = []
  const T = (fn) => { try { return JSON.stringify(fn()) } catch (err) { return "throws " + String(err) } }
  const places = { string: () => "", int: () => 0, float: () => -0, bool: () => false, nullString: () => nullString(), nullInt: () => nullInt(), nullFloat: () => nullFloat(), nullBool: () => nullBool(), nullArray: () => nullArray(), nullObject: () => nullObject(), object: () => ({}), array: () => [], date: () => new DateTime(), model: () => new DynamicModel({ x: 1 }), arrayOf: () => arrayOf("") }
  const into = (sql) => {
    const found = []
    for (const p in places) found.push(p + " " + T(() => { const m = new DynamicModel({ v: places[p]() }); $app.db().newQuery(sql).one(m); return [typeof m.v, m.v] }))
    for (const p of ["nullString", "nullInt", "nullFloat", "nullBool", "nullArray", "nullObject"]) found.push("row " + p + " " + T(() => { const v = places[p](); $app.db().newQuery(sql).row(v); return new DynamicModel({ v }) }))
    for (const p of ["string", "int", "float", "bool", "nullString", "nullFloat", "date"]) found.push("column " + p + " " + T(() => { const v = arrayOf(places[p]()); $app.db().newQuery(sql).column(v); return v }))
    return found
  }
  for (const v of values) {
    if (!columns) { out.push([v, ...into("SELECT " + v + " AS v")]); continue }
    $app.nonconcurrentDB().newQuery("DELETE FROM scans").execute()
    $app.nonconcurrentDB().newQuery("INSERT INTO scans VALUES (" + columns.map(() => v).join(", ") + ")").execute()
    columns.forEach((c, i) => out.push([v + " in " + c, ...into("SELECT c" + i + " AS v FROM scans")]))
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())

routerAdd("POST", "/stored", (e) => {
  const { value, fields } = e.requestInfo().body, out = []
  const T = (fn) => { try { return JSON.stringify(fn()) } catch (err) { return "throws " + String(err) } }
  for (const f of fields) {
    $app.nonconcurrentDB().newQuery("UPDATE stored SET [[" + f + "]] = " + value + " WHERE id = {:id}").bind({ id: ("r" + f + "0".repeat(15)).slice(0, 15) }).execute()
    out.push([f, T(() => { const r = $app.findRecordById("stored", ("r" + f + "0".repeat(15)).slice(0, 15)); return [r.get(f), r.getString(f), r.getInt(f), r.getFloat(f), r.getBool(f), r.getStringSlice(f), r.getDateTime(f), r.getGeoPoint(f)] })])
  }
  return e.json(200, out)
}, $apis.requireSuperuserAuth())
`;

const dir = mkdtempSync(join(tmpdir(), `scans-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  let token = '';
  const send = async (method, path, body) => {
    const res = await fetch(srv.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, ...(body && { body: JSON.stringify(body) }), signal: AbortSignal.timeout(120_000) });
    return { status: res.status, text: await res.text() };
  };
  token = JSON.parse((await send('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).text).token;
  const print = (res, name) => {
    if (res.status !== 200) return console.log(`${name}: ${res.status} ${res.text}`);
    for (const [value, ...found] of JSON.parse(res.text)) for (const f of found) console.log(`${name} ${JSON.stringify(value)} ${f}`);
  };
  print(await send('POST', '/scan', { values }), 'value');

  const columns = ['DATETIME', 'DATE', 'TIMESTAMP', 'TIME', 'BOOLEAN', 'BOOL', 'TEXT', 'INTEGER', 'REAL', 'NUMERIC', 'JSON', 'BLOB', 'VARCHAR(10)'];
  await send('POST', '/api/sql', { query: `CREATE TABLE scans (${columns.map((c, i) => `c${i} ${c}`).join(', ')})` });
  for (let i = 0; i < values.length; i += 20) print(await send('POST', '/scan', { values: values.filter((v) => v !== smallest).slice(i, i + 20), columns }), 'column');

  const types = { text: {}, editor: {}, number: {}, bool: {}, email: {}, url: {}, date: {}, autodate: { onCreate: true }, select: { values: ['a', 'b'] }, selects: { type: 'select', values: ['a', 'b'], maxSelect: 2 }, json: {}, geo: { type: 'geoPoint' }, file: {}, files: { type: 'file', maxSelect: 2 }, password: {} };
  const users = JSON.parse((await send('GET', '/api/collections/users')).text).id;
  types.rel = { type: 'relation', collectionId: users }; types.rels = { type: 'relation', collectionId: users, maxSelect: 2 };
  const fields = Object.keys(types);
  await send('POST', '/api/collections', { name: 'stored', type: 'base', fields: Object.entries(types).map(([name, o]) => ({ name, type: name, ...o })) });
  const idOf = (f) => `r${f}${'0'.repeat(15)}`.slice(0, 15);
  for (const f of fields) await send('POST', '/api/collections/stored/records', { id: idOf(f) });
  for (const value of values) {
    const res = await send('POST', '/stored', { value, fields });
    if (res.status !== 200) { console.log(`stored ${value}: ${res.status} ${res.text}`); continue; }
    for (const [f, found] of JSON.parse(res.text)) {
      // PocketBase quotes such a text as Go does ("\x00"), which isn't JSON, and then answers with nothing
      if (f === 'json' && /^char|ff00/.test(value)) continue;
      // the field's own text in both answers; a query's error names the query, which isn't the same
      const inAnswer = async (path) => {
        const { status, text } = await send('GET', `/api/collections/stored/records${path}`);
        // a record that can't be written, such as one with an infinite number, is a 400 or nothing at all
        if (status === 400 || text === '') return 'no answer';
        return `${status} ${status === 200 ? text.match(new RegExp(`"${f}":(.*?)(,"[a-zA-Z]+":|}]?(,|$))`, 's'))?.[1] ?? text : text}`;
      };
      const view = await inAnswer(`/${idOf(f)}`), list = await inAnswer(`?filter=(id='${idOf(f)}')&skipTotal=1`);
      const now = (text) => (f === 'autodate' ? text.replace(/20\d\d-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z/g, (t) => (t.startsWith('2024') ? t : 'now')) : text);
      console.log(now(`stored ${JSON.stringify(value)} as ${f}: ${found.replace(/; failed query: .*/s, '')} | ${view} | ${list}`));
    }
  }
} finally {
  await srv.stop();
  for (let i = 0; ; i++) try { rmSync(dir, { recursive: true, force: true }); break; } catch (e) { if (i === 20) throw e; await new Promise((r) => setTimeout(r, 50)); }
}
