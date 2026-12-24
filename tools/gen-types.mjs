// Makes src/SmrutiBase.Jsvm/types.d.ts.br, the TypeScript declarations the server writes to sb_data/types.d.ts for
// editors, from the pinned PocketBase: its program writes its own types.d.ts into a throwaway data folder, and this
// tool takes out what SmrutiBase doesn't support (tools/types-unsupported.json, made by tests/probe/types-probe.mjs)
// and names SmrutiBase's folders. Run it after raising the PocketBase version or when a missing member is added:
//
//   node tests/probe/types-probe.mjs --write=tools/types-unsupported.json     (needs a published server)
//   node tools/gen-types.mjs
//   (publish again) node tests/probe/types-probe.mjs --own                    declares nothing SmrutiBase lacks
//
// The first line holds a hash of the content: the server replaces a file whose first line differs, as PocketBase
// compares its generation time. Needs the TypeScript package of src/admin-ui (npm ci there).
import { spawnSync } from 'node:child_process';
import { createHash, randomBytes } from 'node:crypto';
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { brotliCompressSync, constants } from 'node:zlib';
import { exePath, root } from '../tests/lib/servers.mjs';

const ts = createRequire(join(root, 'src', 'admin-ui', 'package.json'))('typescript');
const unsupported = JSON.parse(readFileSync(join(root, 'tools', 'types-unsupported.json'), 'utf8'));
// What no ordinary request shows the probe: seen in the bindings' own lists.
const routes = ['get', 'post', 'put', 'patch', 'delete', 'head', 'options', 'any', 'search', 'route', 'group', 'bind', 'bindFunc', 'unbind', 'buildMux'];
const more = { 'core.RecordAuthWithOAuth2RequestEvent': ['providerClient'], 'router.Router': routes, 'router.RouterGroup': routes };
for (const [type, names] of Object.entries(more)) unsupported[type] = [...new Set([...(unsupported[type] ?? []), ...names])];

const work = mkdtempSync(join(tmpdir(), 'gen-types-'));
try {
  const r = spawnSync(exePath('pb'), ['superuser', 'create', 'types@example.test', 'p' + randomBytes(18).toString('base64url'), `--dir=${join(work, 'data')}`,
    `--hooksDir=${join(work, 'none')}`, `--migrationsDir=${join(work, 'none')}`], { encoding: 'utf8', timeout: 60_000 });
  const file = join(work, 'data', 'types.d.ts');
  if (!existsSync(file)) throw new Error(`PocketBase wrote no types.d.ts (exit code ${r.status}): ${r.stderr}`);
  const text = readFileSync(file, 'utf8');

  const program = ts.createProgram([file], { target: ts.ScriptTarget.ES2022, lib: ['lib.es2022.d.ts'], skipLibCheck: true });
  const checker = program.getTypeChecker(), source = program.getSourceFile(file);
  const types = new Map();
  const visit = (node, ns) => {
    if (ts.isModuleDeclaration(node)) node.body?.statements?.forEach((s) => visit(s, [...ns, node.name.text]));
    else if (ts.isInterfaceDeclaration(node) || ts.isClassDeclaration(node)) types.set([...ns, node.name.text].join('.'), checker.getDeclaredTypeOfSymbol(checker.getSymbolAtLocation(node.name)));
  };
  source.statements.forEach((s) => visit(s, []));

  // Each member's declarations; one shared with a type that does have the member (an embedded struct's) stays.
  const cut = new Set(), keep = new Set();
  for (const [name, type] of types) {
    if (!Object.hasOwn(unsupported, name)) continue;
    const gone = new Set(unsupported[name]);
    for (const p of checker.getPropertiesOfType(type)) for (const d of p.declarations ?? []) (gone.has(p.name) ? cut : keep).add(d);
  }
  for (const name of Object.keys(unsupported)) if (!types.has(name)) console.log(`not declared: ${name}`);
  let shared = 0, empty = 0;
  const ranges = [];
  for (const d of cut) {
    if (keep.has(d)) { shared++; continue; }
    // tygoja declares each method in an interface of its own: with its one member gone the whole interface goes
    const alone = ts.isInterfaceDeclaration(d.parent) && d.parent.members.every((m) => cut.has(m) && !keep.has(m)) && !d.parent.heritageClauses;
    if (alone) empty++;
    const node = alone ? d.parent : d;
    ranges.push([node.getFullStart(), node.getEnd()]);
  }
  ranges.sort((a, b) => a[0] - b[0]);
  let out = '', at = 0;
  for (const [start, end] of ranges) {
    if (start < at) { at = Math.max(at, end); continue; }
    out += text.slice(at, start);
    at = end;
  }
  out += text.slice(at);

  // SmrutiBase's folder names, and where the file comes from
  out = out.replaceAll('pb_hooks', 'sb_hooks').replaceAll('pb_migrations', 'sb_migrations').replaceAll('pb_data', 'sb_data').replaceAll('pb_public', 'sb_public');
  const version = readFileSync(join(root, 'tools', 'POCKETBASE_VERSION'), 'utf8').trim();
  const body = out.replace(/^\/\/ \d+\r?\n/, '')
    .replace('// GENERATED CODE - DO NOT MODIFY BY HAND\n', `// GENERATED CODE - DO NOT MODIFY BY HAND\n//\n// The JavaScript API of SmrutiBase's hooks and migrations, from the declarations of PocketBase ${version}\n// (https://pocketbase.io, MIT License, Copyright (c) 2022 - present, Gani Georgiev) without the few members\n// SmrutiBase doesn't support yet. The comments of Go's standard library: Copyright 2009 The Go Authors (BSD-3-Clause).\n`);
  if (!body.includes('SmrutiBase')) throw new Error('the heading of PocketBase\'s types.d.ts has changed');
  const result = `// ${createHash('sha256').update(body).digest('hex').slice(0, 10)}\n${body}`;

  // it must still be sound TypeScript: no error that PocketBase's own file doesn't have
  const errors = (name, content) => {
    const path = join(work, name);
    writeFileSync(path, content);
    const p = ts.createProgram([path], { target: ts.ScriptTarget.ES2022, lib: ['lib.es2022.d.ts'], skipLibCheck: false });
    return ts.getPreEmitDiagnostics(p).map((d) => ts.flattenDiagnosticMessageText(d.messageText, ' '));
  };
  const before = new Set(errors('before.d.ts', text));
  const fresh = errors('after.d.ts', result).filter((e) => !before.has(e));
  if (fresh.length) throw new Error(`the cut file has new TypeScript errors:\n${[...new Set(fresh)].slice(0, 20).join('\n')}`);

  const compressed = brotliCompressSync(result, { params: { [constants.BROTLI_PARAM_QUALITY]: 11, [constants.BROTLI_PARAM_LGWIN]: 24, [constants.BROTLI_PARAM_SIZE_HINT]: result.length } });
  writeFileSync(join(root, 'src', 'SmrutiBase.Jsvm', 'types.d.ts.br'), compressed);
  console.log(`types.d.ts from PocketBase ${version}: ${ranges.length} members taken out (${empty} interfaces with them), ${shared} shared ones kept; ${result.length} characters, ${compressed.length} bytes compressed`);
} finally {
  rmSync(work, { recursive: true, force: true });
}
