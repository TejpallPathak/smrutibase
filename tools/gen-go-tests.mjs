// Copies the tables of PocketBase's own Go tests into tests/unit/vectors/pocketbase.json, where the unit tests run them
// on the ports of the same code (tests/unit/PocketBase/). The source is PocketBase's Go module at the version in
// tools/POCKETBASE_VERSION, from Go's module proxy, checked against Go's public checksum log (sum.golang.org).
// Run it after raising the PocketBase version: new cases of PocketBase then fail here until the port follows.
// Only literals are copied. A cell that is Go code (a function, a call) becomes {"$go": "<source>"}, and the test that
// reads the table says what it does with such a row; a constant becomes {"$name": "pkg.Name"}, a conversion such as
// int64(5) {"$type": "int64", "value": 5}, a text that isn't UTF-8 {"$bytes": "<base64>"}.
//
// It also copies the parser tests of golang.org/x/net/html, at the version PocketBase's go.mod names, into
// tests/unit/vectors/html.json: the html5lib project's documents with the tree each must give, and the Go project's own
// (tests/unit/Mail/HtmlParserTests.cs).
// Usage: node tools/gen-go-tests.mjs [--dir=<folder with PocketBase's source>]
import { createHash } from 'node:crypto';
import { readFileSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';
import { inflateRawSync } from 'node:zlib';
import { root } from '../tests/lib/servers.mjs';

const MODULE = 'ganigeorgiev.com/pocketbase/pocketbase';
const version = 'v' + readFileSync(join(root, 'tools', 'POCKETBASE_VERSION'), 'utf8').trim();
// file: the test functions whose `scenarios` are copied
const TABLES = {
  'tools/cron/schedule_test.go': ['TestNewSchedule', 'TestScheduleIsDue'],
  'tools/dbutils/index_test.go': ['TestParseIndex', 'TestIndexIsValid', 'TestIndexBuild', 'TestFindSingleColumnUniqueIndex'],
  'tools/dbutils/json_test.go': ['TestJSONExtract'],
  'tools/inflector/inflector_test.go': ['TestColumnify', 'TestSentenize', 'TestSnakecase'],
  'tools/list/list_test.go': ['TestExistInSliceWithRegex', 'TestToUniqueStringSlice'],
  'tools/mailer/html2text_test.go': ['TestHTML2Text'],
  'tools/picker/excerpt_modifier_test.go': ['TestNewExcerptModifier'],
  'tools/picker/pick_test.go': ['TestPickFields'],
  'tools/search/filter_test.go': ['TestFilterDataBuildExpr', 'TestFilterDataBuildExprWithLimit'],
  'tools/search/simple_field_resolver_test.go': ['TestSimpleFieldResolverResolve'],
  'tools/search/sort_test.go': ['TestSortFieldBuildExpr', 'TestParseSortFromString'],
  'tools/search/token_functions_test.go': ['TestTokenFunctionsGeoDistance', 'TestTokenFunctionsGeoDistanceExec', 'TestTokenFunctionsStrftime'],
  'tools/security/crypto_test.go': ['TestS256Challenge', 'TestMD5', 'TestSHA256', 'TestSHA512', 'TestHS256', 'TestHS512'],
  'tools/security/encrypt_test.go': ['TestEncrypt', 'TestDecrypt'],
  'tools/security/jwt_test.go': ['TestParseJWT', 'TestNewJWT'],
  'tools/tokenizer/tokenizer_test.go': ['TestScanAll'],
  'tools/types/datetime_test.go': ['TestParseDateTime', 'TestDateTimeMarshalJSON', 'TestDateTimeUnmarshalJSON', 'TestDateTimeScan'],
  'tools/types/geo_point_test.go': ['TestGeoPointStringAndValue'],
};

// ---------------------------------------------------------------- the source
const dir = process.argv.find((a) => a.startsWith('--dir='))?.slice(6);
// A module's files by their path in it.
async function moduleFiles(name, version) {
  const get = async (url) => { const res = await fetch(url); if (!res.ok) throw new Error(`${url}: HTTP ${res.status}`); return Buffer.from(await res.arrayBuffer()); };
  const zip = await get(`https://proxy.golang.org/${name}/@v/${version}.zip`);
  const files = unzip(zip), sha = (b) => createHash('sha256').update(b).digest();
  // Go's h1 hash: the SHA-256 of a list of every file's SHA-256 and name, sorted by name
  const list = [...files].sort(([a], [b]) => (a < b ? -1 : 1)).map(([file, data]) => `${sha(data).toString('hex')}  ${file}\n`).join('');
  const h1 = 'h1:' + sha(Buffer.from(list)).toString('base64');
  const log = (await get(`https://sum.golang.org/lookup/${name}@${version}`)).toString('utf8');
  if (!log.split('\n').includes(`${name} ${version} ${h1}`)) throw new Error(`${name} ${version}: its hash ${h1} isn't the one in Go's checksum log`);
  console.log(`${name} ${version}: ${h1}, as in Go's checksum log`);
  return new Map([...files].map(([file, data]) => [file.slice(`${name}@${version}/`.length), data]));
}
async function source() {
  if (dir) return (file) => readFileSync(join(dir, file), 'utf8');
  const files = await moduleFiles(MODULE, version);
  return (file) => files.get(file).toString('utf8');
}

// A small zip reader: walks the central directory.
function unzip(zip) {
  const files = new Map(), eocd = zip.lastIndexOf(Buffer.from([0x50, 0x4b, 0x05, 0x06]));
  let p = zip.readUInt32LE(eocd + 16);
  for (let i = zip.readUInt16LE(eocd + 10); i > 0; i--) {
    const method = zip.readUInt16LE(p + 10), size = zip.readUInt32LE(p + 20), nameLen = zip.readUInt16LE(p + 28);
    const local = zip.readUInt32LE(p + 42), name = zip.toString('utf8', p + 46, p + 46 + nameLen);
    const at = local + 30 + zip.readUInt16LE(local + 26) + zip.readUInt16LE(local + 28), data = zip.subarray(at, at + size);
    if (!name.endsWith('/')) files.set(name, method === 0 ? data : inflateRawSync(data));
    p += 46 + nameLen + zip.readUInt16LE(p + 30) + zip.readUInt16LE(p + 32);
  }
  return files;
}

// ---------------------------------------------------------------- Go's literals
function tokenize(text) {
  const tokens = [];
  const re = /\s+|\/\/[^\n]*|\/\*[\s\S]*?\*\/|(`[^`]*`)|("(?:\\.|[^"\\\n])*")|('(?:\\.|[^'\\\n])+')|(0[xX][\da-fA-F_]+|\d[\d_]*(?:\.\d+)?(?:[eE][+-]?\d+)?|\.\d+)|([\p{L}_][\p{L}\p{N}_]*)|(:=|&&|\|\||[<>=!]=|<-|\.\.\.|[^\s])/uy;
  for (let m; re.lastIndex < text.length && (m = re.exec(text));) {
    const kind = m[1] ? 'raw' : m[2] ? 'string' : m[3] ? 'rune' : m[4] ? 'number' : m[5] ? 'name' : m[6] ? 'op' : null;
    if (kind) tokens.push({ kind, text: m[0], at: m.index, end: re.lastIndex });
  }
  return tokens;
}

function unquote(text) {
  const bytes = [];
  const push = (cp) => bytes.push(...Buffer.from(String.fromCodePoint(cp), 'utf8'));
  for (let i = 1; i < text.length - 1;) {
    if (text[i] !== '\\') { const cp = text.codePointAt(i); push(cp); i += cp > 0xffff ? 2 : 1; continue; }
    const c = text[i + 1], simple = { a: 7, b: 8, f: 12, n: 10, r: 13, t: 9, v: 11, '\\': 92, '"': 34, "'": 39 }[c];
    if (simple !== undefined) { bytes.push(simple); i += 2; }
    else if (c === 'x') { bytes.push(parseInt(text.slice(i + 2, i + 4), 16)); i += 4; }
    else if (c === 'u' || c === 'U') { const n = c === 'u' ? 4 : 8; push(parseInt(text.slice(i + 2, i + 2 + n), 16)); i += 2 + n; }
    else { bytes.push(parseInt(text.slice(i + 1, i + 4), 8)); i += 4; }
  }
  const b = Buffer.from(bytes), s = b.toString('utf8');
  return Buffer.from(s, 'utf8').equals(b) ? s : { $bytes: b.toString('base64') };
}

class Num { constructor(text) { this.text = text.replace(/_/g, ''); } }

class Parser {
  constructor(text) { this.text = text; this.tokens = tokenize(text); this.i = 0; }
  get t() { return this.tokens[this.i] ?? { kind: 'end', text: '', at: this.text.length, end: this.text.length }; }
  is(text) { return this.t.text === text && this.t.kind !== 'string' && this.t.kind !== 'raw'; }
  take(text) { if (!this.is(text)) throw new Error(`expected ${text} at "${this.text.slice(this.t.at, this.t.at + 60)}"`); this.i++; }
  // the index just past the bracket that closes the one at this.i
  close() {
    let depth = 0;
    for (let i = this.i; ; i++) {
      const t = this.tokens[i];
      if (t.kind !== 'op') continue;
      if ('([{'.includes(t.text)) depth++;
      else if (')]}'.includes(t.text) && --depth === 0) return i + 1;
    }
  }
  // one cell: a value, or its source text when it isn't made of literals only
  cell() {
    const start = this.i;
    try {
      const v = this.sum();
      if (this.is(',') || this.is('}') || this.is(':') || this.is(')')) return v;
    } catch { /* Go code */ }
    this.i = start;
    const from = this.t.at;
    while (!this.is(',') && !this.is('}') && !this.is(')')) this.i = this.t.kind === 'op' && '([{'.includes(this.t.text) ? this.close() : this.i + 1;
    return { $go: this.text.slice(from, this.tokens[this.i - 1].end) };
  }
  sum() {
    let v = this.value();
    while (this.is('+')) { this.i++; const w = this.value(); if (typeof v !== 'string' || typeof w !== 'string') throw new Error('not two texts'); v += w; }
    return v;
  }
  value() {
    const t = this.t;
    if (t.kind === 'raw') { this.i++; return t.text.slice(1, -1).replace(/\r/g, ''); }
    if (t.kind === 'string') { this.i++; return unquote(t.text); }
    if (t.kind === 'rune') { this.i++; return unquote(t.text); }
    if (t.kind === 'number') { this.i++; return new Num(t.text); }
    if (t.text === '-') { this.i++; const v = this.value(); if (!(v instanceof Num)) throw new Error('not a number'); return new Num('-' + v.text); }
    if (t.text === '&') { this.i++; return this.value(); }
    if (t.text === '{') return this.list();
    if (t.text === '[' || t.text === 'map') { this.type(); return this.is('(') ? this.conversion() : this.list(t.text === 'map'); }
    if (t.kind === 'name') {
      if (t.text === 'nil') { this.i++; return null; }
      if (t.text === 'true' || t.text === 'false') { this.i++; return t.text === 'true'; }
      if (t.text === 'func') throw new Error('a function');
      this.type();
      if (this.is('{')) return this.list();
      if (this.is('(')) {
        const name = this.text.slice(t.at, this.tokens[this.i - 1].end);
        if (name === 'strings.Repeat') { this.i++; const s = this.sum(); this.take(','); const n = this.value(); this.take(')'); return s.repeat(Number(n.text)); }
        if (/^(u?int\d*|float\d+|string)$/.test(name)) return this.conversion(name);
      }
      else if (this.text[this.tokens[this.i - 1].at - 1] === '.') return { $name: this.text.slice(t.at, this.tokens[this.i - 1].end) }; // pkg.Constant
    }
    throw new Error('Go code');
  }
  conversion(name) { this.take('('); const v = this.sum(); this.take(')'); return name && name !== 'string' ? { $type: name, value: v } : v; }
  type() {
    if (this.is('[')) { this.i = this.close(); return this.type(); }
    if (this.is('*')) { this.i++; return this.type(); }
    if (this.is('map')) { this.i++; this.i = this.close(); return this.type(); }
    if (this.is('struct') || this.is('interface')) { this.i++; this.i = this.close(); return undefined; }
    if (this.t.kind !== 'name') throw new Error('no type');
    this.i++;
    while (this.is('.')) this.i += 2;
    return undefined;
  }
  // {a, b} as an array, {k: v} as an object ("entries" when a map's keys aren't texts)
  list(map = false) {
    this.take('{');
    const values = [], keys = [];
    while (!this.is('}')) {
      const name = this.t.kind === 'name' && this.tokens[this.i + 1]?.text === ':' ? this.t.text : null;
      let v = name ? (this.i++, name) : this.strict();
      if (this.is(':')) { this.i++; keys.push(v); v = this.strict(); }
      values.push(v);
      if (!this.is('}')) this.take(',');
    }
    this.take('}');
    if (map && !keys.length) return {};
    if (!keys.length) return values;
    return keys.every((k) => typeof k === 'string') ? Object.fromEntries(keys.map((k, i) => [k, values[i]])) : { $entries: keys.map((k, i) => [k, values[i]]) };
  }
  strict() { const v = this.sum(); if (!this.is(',') && !this.is('}') && !this.is(':')) throw new Error('Go code'); return v; }
}

function table(text, func) {
  const from = text.indexOf(`\nfunc ${func}(`), until = text.indexOf('\n}\n', from), at = text.indexOf('scenarios := []struct {', from);
  if (from < 0 || at < 0 || at > until) throw new Error(`${func}: no scenarios`);
  const p = new Parser(text.slice(at, until + 2));
  const open = p.tokens.findIndex((t) => t.text === '{');
  p.i = open;
  const end = p.close(), fields = [];
  // the struct's fields, one declaration on each line (gofmt)
  for (const line of p.text.slice(p.tokens[open].end, p.tokens[end - 1].at).split('\n')) {
    const m = /^\s*(\w+(?:\s*,\s*\w+)*)\s+\S/.exec(line);
    if (m && !line.trim().startsWith('//')) fields.push(...m[1].split(/\s*,\s*/));
  }
  p.i = end;
  p.take('{');
  const rows = [];
  while (!p.is('}')) {
    p.take('{');
    const row = {};
    for (let n = 0; !p.is('}'); n++) {
      let field = fields[n];
      if (p.t.kind === 'name' && fields.includes(p.t.text) && p.tokens[p.i + 1].text === ':') { field = p.t.text; p.i += 2; }
      if (!field) throw new Error(`${func}: row ${rows.length} has more cells than the struct has fields`);
      row[field] = p.cell();
      if (!p.is('}')) p.take(',');
    }
    p.take('}');
    if (!p.is('}')) p.take(',');
    rows.push(row);
  }
  return rows;
}

const json = (v) => v instanceof Num ? (/^0[xX]/.test(v.text) ? String(Number(v.text)) : v.text.replace(/^(-?)\./, '$10.'))
  : Array.isArray(v) ? `[${v.map(json).join(',')}]`
    : v && typeof v === 'object' ? `{${Object.entries(v).map(([k, x]) => `${JSON.stringify(k)}:${json(x)}`).join(',')}}` : JSON.stringify(v);

const read = await source(), out = [];
let rows = 0, code = 0;
for (const [file, funcs] of Object.entries(TABLES)) {
  const text = read(file).replace(/\r\n/g, '\n');
  for (const func of funcs) {
    const t = table(text, func), lines = t.map(json);
    rows += t.length;
    code += lines.filter((l) => l.includes('"$go"')).length;
    out.push(`  ${JSON.stringify(`${file}:${func}`)}: [\n${lines.map((l) => '    ' + l).join(',\n')}\n  ]`);
  }
}
const path = join(root, 'tests', 'unit', 'vectors', 'pocketbase.json');
writeFileSync(path, `{\n  "$source": ${JSON.stringify(`PocketBase ${version}, MIT License, Copyright (c) 2022 - present, Gani Georgiev. Generated by tools/gen-go-tests.mjs; don't edit.`)},\n${out.join(',\n')}\n}\n`);
console.log(`pocketbase.json: ${rows} cases of ${out.length} tests (${code} with Go code in a cell)`);

// ---------------------------------------------------------------- golang.org/x/net/html
// A file of the html5lib format, read as parse_test.go's readParseTest reads it.
function readTrees(text) {
  const lines = text.split('\n'), cases = [];
  let i = 0;
  const until = () => { const from = i; while (i < lines.length && !lines[i].startsWith('#')) i++; return lines.slice(from, i); };
  while (i < lines.length && lines[i] === '#data') {
    i++;
    const c = { data: until().join('\n') };
    for (; i < lines.length && lines[i] !== '#document'; until()) {
      const section = lines[i++];
      if (section === '#script-off') c.scripting = false;
      if (section === '#document-fragment') c.context = lines[i].trim();
    }
    i++;
    const tree = [];
    for (let quoted = false; i < lines.length && (lines[i] !== '' || quoted); i++) {
      const trimmed = lines[i].replace(/^[| ]+|[| ]+$/g, '');
      if (trimmed && lines[i][0] === '|' && trimmed[0] === '"') quoted = true;
      if (trimmed && trimmed.at(-1) === '"' && !(lines[i][0] === '|' && trimmed.length === 1)) quoted = false;
      tree.push(lines[i]);
    }
    cases.push({ ...c, tree: tree.join('\n') });
    while (lines[i] === '') i++;
  }
  if (i < lines.length) throw new Error(`line ${i + 1}: "${lines[i]}" where a test should start`);
  return cases;
}

const NET = 'golang.org/x/net', netVersion = new RegExp(`^\\s*${NET} (v\\S+)`, 'm').exec(read('go.mod'))[1];
const net = await moduleFiles(NET, netVersion);
// the documents that Go's own test leaves out: its parser doesn't give the tree they ask for
const skipped = new Set([.../parseTestBlacklist = map\[string\]bool\{([\s\S]*?)\n\}/.exec(net.get('html/parse_test.go').toString('utf8'))[1].matchAll(/^\s*`([^`]*)`:/gm)].map((m) => m[1]));
const trees = [];
for (const [file, data] of [...net].sort(([a], [b]) => (a < b ? -1 : 1))) {
  if (!/^html\/testdata\/(html5lib-tests\/tree-construction|go)\/[^/]+\.dat$/.test(file)) continue;
  const name = file.split('/').at(-1);
  readTrees(data.toString('utf8')).forEach((c, n) => { if (!skipped.has(c.data)) trees.push({ name: `${name} ${n}`, ...c }); });
}
writeFileSync(join(root, 'tests', 'unit', 'vectors', 'html.json'), `{\n  "$source": ${JSON.stringify(`${NET} ${netVersion}, BSD 3-Clause License, Copyright 2009 The Go Authors, with the html5lib test suite, MIT License, Copyright (c) 2006-2013 James Graham, Geoffrey Sneddon, and other contributors. Generated by tools/gen-go-tests.mjs; don't edit.`)},\n  "cases": [\n${trees.map((c) => '    ' + JSON.stringify(c)).join(',\n')}\n  ]\n}\n`);
console.log(`html.json: ${trees.length} documents (${skipped.size} that Go leaves out)`);
