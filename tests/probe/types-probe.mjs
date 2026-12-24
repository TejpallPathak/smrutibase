// What types.d.ts declares against what a hook really gets (B9 phase 2 step 5). The TypeScript compiler reads the
// declarations' members (inherited ones too) of about 150 types; the same hooks file then looks each member up on live
// values in PocketBase and in SmrutiBase: the globals and namespaces, $app and what it hands out, records, collections,
// fields, queries, files, and the event of every hook that ordinary requests fire.
//
//   node tests/probe/types-probe.mjs                  PocketBase's own declarations: the members PocketBase has and
//                                                     SmrutiBase lacks or refuses, one line per type
//   node tests/probe/types-probe.mjs --own            the same with SmrutiBase's types.d.ts (the file its server writes),
//                                                     which must declare nothing SmrutiBase lacks (else exit code 1)
//   --write=tools/types-unsupported.json              saves the first form's list for tools/gen-types.mjs
//
// PocketBase's declarations also name a few things its values don't have in a handler (e.request on a record event, the
// functions of a hooks file's own load). A member counts as missing when it is undefined in SmrutiBase only, or when it is one of the functions
// and fields that throw "not supported by SmrutiBase yet" (their functions are named "x (not supported yet)").
// Needs the TypeScript package of src/admin-ui (npm ci there).
import { spawnSync } from 'node:child_process';
import { randomBytes } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { ordinaryRequests, values } from '../lib/js-values.mjs';
import { exePath, root, startServer } from '../lib/servers.mjs';

const ts = createRequire(import.meta.url)('typescript');
const own = process.argv.includes('--own');
const writeTo = process.argv.find((a) => a.startsWith('--write='))?.slice(8);
const work = mkdtempSync(join(tmpdir(), 'types-probe-'));

const checkJs = `module.exports = {
  // each member: "ok", "undefined", "unsupported"
  look: (value, names) => {
    const out = {}
    if (value === undefined || value === null) return null
    for (const name of names) {
      try {
        const v = value[name]
        out[name] = v === undefined ? "undefined" : typeof v === "function" && String(v.name).endsWith("(not supported yet)") ? "unsupported" : "ok"
      } catch (err) {
        out[name] = String(err).includes("is not supported by SmrutiBase yet") ? "unsupported" : "ok"
      }
    }
    return out
  },
}
`;

const hooksJs = (hookNames, globals, namespaces) => `
routerAdd("POST", "/types", (e) => {
  const { look } = require(__hooks + "/check.js"), members = require(__hooks + "/members.json")
  const users = $app.findCollectionByNameOrId("users"), rec = $app.findFirstRecordByFilter("posts", "title = 'one'")
  const fsys = () => $app.newFilesystem()
  const out = {}, errors = {}
  for (const [type, make] of [${values}]) {
    if (!members[type]) { errors[type] = "not declared"; continue }
    try {
      const seen = look(make(), members[type])
      if (seen === null) errors[type] = "no value"
      else for (const [name, state] of Object.entries(seen)) out[type + "." + name] = out[type + "." + name] && out[type + "." + name] !== "ok" ? out[type + "." + name] : state
    } catch (err) { errors[type] = String(err) }
  }
  const globals = {}
  ${globals.map((g) => `globals[${JSON.stringify(g)}] = typeof ${g} === "undefined" ? "undefined" : typeof ${g} === "function" && String(${g}.name).endsWith("(not supported yet)") ? "unsupported" : "ok"`).join('\n  ')}
  ${Object.entries(namespaces).map(([n, names]) => `for (const [name, state] of Object.entries(look(typeof ${n} === "undefined" ? {} : ${n}, ${JSON.stringify(names)}))) globals["${n}." + name] = state`).join('\n  ')}
  return e.json(200, { out, errors, globals, events: Object.fromEntries(Object.entries($app.store().getAll()).filter(([k]) => k.startsWith("types:")).map(([k, v]) => [k.slice(6), v])) })
}, $apis.requireAuth())

${hookNames.map(([hook, type]) => `if (typeof ${hook} !== "undefined") ${hook}((e) => {
  const { look } = require(__hooks + "/check.js"), members = require(__hooks + "/members.json")
  $app.store().set("types:${hook}|${type}", look(e, members["${type}"] || []))
  return e.next()
})`).join('\n')}
`;

// ---- the declarations ----
function declarations(kind) {
  const data = join(work, `dts-${kind}`);
  const r = spawnSync(exePath(kind), ['superuser', 'create', 'types@example.test', 'p' + randomBytes(18).toString('base64url'), `--dir=${data}`,
    `--hooksDir=${join(work, 'none')}`, `--migrationsDir=${join(work, 'none')}`], { encoding: 'utf8', timeout: 60_000 });
  const file = join(data, 'types.d.ts');
  if (!existsSync(file)) throw new Error(`${kind} wrote no types.d.ts (exit code ${r.status})\n${r.stderr}`);
  return file;
}

function read(file) {
  const program = ts.createProgram([file], { target: ts.ScriptTarget.ES2022, lib: ['lib.es2022.d.ts'], skipLibCheck: true });
  const checker = program.getTypeChecker(), source = program.getSourceFile(file);
  const members = {}, globals = [], namespaces = {}, hookNames = [];
  const names = (type) => checker.getPropertiesOfType(type).map((p) => p.name).filter((n) => /^[A-Za-z$_][\w$]*$/.test(n) && !n.startsWith('__'));
  const visit = (node, ns) => {
    if (ts.isModuleDeclaration(node)) {
      const path = [...ns, node.name.text];
      if (ns.length === 0 && node.name.text.startsWith('$')) {
        const symbol = checker.getSymbolAtLocation(node.name);
        namespaces[node.name.text] = checker.getExportsOfModule(symbol).filter((s) => s.flags & ts.SymbolFlags.Value).map((s) => s.name === '_in' ? 'in' : s.name);
      } else node.body?.statements?.forEach((s) => visit(s, path));
    } else if (ts.isInterfaceDeclaration(node) || ts.isClassDeclaration(node)) {
      const symbol = checker.getSymbolAtLocation(node.name);
      members[[...ns, node.name.text].join('.')] = names(checker.getDeclaredTypeOfSymbol(symbol));
      if (ns.length === 0 && ts.isClassDeclaration(node)) globals.push(node.name.text);
    } else if (ns.length === 0 && ts.isFunctionDeclaration(node)) {
      globals.push(node.name.text);
      if (/^on[A-Z]/.test(node.name.text)) {
        const type = node.parameters[0].type.getText().match(/\(e: *([\w.]+)/)?.[1];
        hookNames.push([node.name.text, type]);
      }
    } else if (ns.length === 0 && ts.isVariableStatement(node)) node.declarationList.declarations.forEach((d) => globals.push(d.name.getText()));
  };
  source.statements.forEach((s) => visit(s, []));
  return { members, globals: [...new Set(globals)], namespaces, hookNames };
}

// ---- one server: ordinary requests that fire the hooks, then the route ----
async function live(kind, decl) {
  const hooks = join(work, `hooks-${kind}`);
  mkdirSync(hooks, { recursive: true });
  writeFileSync(join(hooks, 'check.js'), checkJs);
  writeFileSync(join(hooks, 'members.json'), JSON.stringify(decl.members));
  writeFileSync(join(hooks, 'types.pb.js'), hooksJs(decl.hookNames, decl.globals.filter((g) => !['$app'].includes(g)), decl.namespaces));
  const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
  const controller = new AbortController();
  try {
    const { call, userToken } = await ordinaryRequests(server, controller.signal);
    const r = await call('POST', '/types', { a: 1 }, userToken);
    if (r.status !== 200) throw new Error(`${kind}: the types route answered ${r.status}: ${JSON.stringify(r.body)}\n${server.stdout().slice(-2000)}${server.stderr().slice(-2000)}`);
    return r.body;
  } finally {
    controller.abort();
    await server.stop();
  }
}

try {
  const decl = read(declarations(own ? 'sb' : 'pb'));
  const [pb, sb] = await Promise.all([live('pb', decl), live('sb', decl)]);
  const missing = {};
  let checked = 0;
  const compare = (type, name, p, s) => {
    checked++;
    if (s === 'ok' || (s === 'undefined' && p === 'undefined')) return;
    (missing[type] ??= new Set()).add(name);
  };
  for (const [key, state] of Object.entries(sb.out)) { const i = key.lastIndexOf('.'); compare(key.slice(0, i), key.slice(i + 1), pb.out[key], state); }
  for (const [key, state] of Object.entries(sb.globals)) { const i = key.lastIndexOf('.'); compare(i < 0 ? 'global' : key.slice(0, i), key.slice(i + 1), pb.globals[key], state); }
  for (const [key, seen] of Object.entries(sb.events ?? {})) for (const [name, state] of Object.entries(seen ?? {})) compare(key.split('|')[1], name, pb.events[key]?.[name], state);
  const types = Object.keys(missing).sort();
  console.log(`${checked} members of ${new Set(Object.keys(sb.out).map((k) => k.slice(0, k.lastIndexOf('.')))).size} types and ${Object.keys(sb.events ?? {}).length} hooks looked up`);
  for (const [name, r] of [['PocketBase', pb], ['SmrutiBase', sb]]) {
    for (const [type, error] of Object.entries(r.errors)) console.log(`${name}, no value of ${type}: ${error}`);
    const silent = decl.hookNames.map(([h]) => h).filter((h) => !Object.keys(r.events ?? {}).some((k) => k.startsWith(h + '|')));
    if (silent.length) console.log(`${name}, hooks that did not fire: ${silent.join(' ')}`);
  }
  for (const type of types) console.log(`${type}: ${[...missing[type]].sort().join(' ')}`);
  console.log(own ? `declared but missing: ${types.reduce((n, t) => n + missing[t].size, 0)}` : `missing in SmrutiBase: ${types.reduce((n, t) => n + missing[t].size, 0)}`);
  if (writeTo) writeFileSync(writeTo, JSON.stringify(Object.fromEntries(types.map((t) => [t, [...missing[t]].sort()])), null, 2) + '\n');
  if (own && types.length > 0) process.exitCode = 1;
  if (process.argv.includes('--listed')) {
    // what is missing must be exactly what tools/types-unsupported.json lists
    const listed = JSON.parse(readFileSync(join(root, 'tools', 'types-unsupported.json'), 'utf8'));
    const names = (o) => Object.entries(o).flatMap(([t, m]) => [...m].map((x) => `${t}.${x}`)).sort();
    const [now, before] = [names(missing), names(listed)];
    for (const n of now.filter((x) => !before.includes(x))) { console.log(`FAIL ${n} is missing and not listed in tools/types-unsupported.json`); process.exitCode = 1; }
    for (const n of before.filter((x) => !now.includes(x))) { console.log(`FAIL ${n} is listed in tools/types-unsupported.json and works now: run this with --write=tools/types-unsupported.json, then tools/gen-types.mjs`); process.exitCode = 1; }
  }
} finally {
  for (let i = 0; i < 20; i++) {
    try { rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); break; } catch { await new Promise((r) => setTimeout(r, 100)); }
  }
}
