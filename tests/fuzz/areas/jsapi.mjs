// The JavaScript API of hooks: every method of every value a script can reach, called with arguments of every kind; what
// it gives or throws, and what the value looks like afterwards. Left out: what ends the server or the test's own data,
// what answers the request (the hooks suite has it), and what depends on chance.
// Only by hand (--areas=jsapi), to look for mistakes: SmrutiBase takes some odd arguments that Go's conversions refuse (D23).
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { brotliDecompressSync } from 'node:zlib';
import { moreValues, values } from '../../lib/js-values.mjs';
import { makeApp } from '../lib.mjs';

export const byHand = true;

const constructors = `Collection FieldsList Field NumberField BoolField TextField URLField EmailField EditorField PasswordField DateField AutodateField JSONField RelationField SelectField FileField GeoPointField
  MailerMessage Command Timezone DateTime ValidationError Cookie SubscriptionMessage DynamicModel Record RequestInfo ApiError NotFoundError BadRequestError ForbiddenError UnauthorizedError TooManyRequestsError InternalServerError FormData Middleware Context`.split(/\s+/);
const functions = 'toString toBytes unmarshal arrayOf nullString nullInt nullFloat nullBool nullArray nullObject readerToString'.split(' ');

const hooks = String.raw`
routerAdd("POST", "/call", (e) => {
  const rec = $app.findFirstRecordByFilter("posts", "title = 'one'"), users = $app.findCollectionByNameOrId("users")
  const fsys = () => $app.newFilesystem()
  const all = [${values}, ${moreValues}, ["ozzo_validation.Error", () => new ValidationError("a", "at most {{.max}}").setParams({ max: 5, a: [1] })], ...Object.entries({ $apis, $dbx, $filesystem, $filepath, $mails, $security }).map(([k, v]) => [k, () => v]),
    ["new", () => ({ ${constructors.map((c) => `${c}: (...a) => new ${c}(...a)`).join(', ')} })], ["global", () => ({ ${functions.join(', ')} })]].filter(Boolean)
  const sorted = (x, depth) => {
    if (depth > 12 || x === null || typeof x !== "object") return x
    if (Array.isArray(x)) return Array.from(x, (y) => sorted(y, depth + 1))
    return Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k], depth + 1)]))
  }
  const S = (v) => {
    if (v === undefined) return "undefined"
    if (typeof v === "function") return "function"
    if (typeof v === "symbol" || typeof v === "bigint") return typeof v + " " + String(v)
    if (typeof v === "number") return Object.is(v, -0) ? "-0" : String(v)
    try { const t = JSON.stringify(v); return t === undefined ? "no JSON " + String(v) : typeof v === "object" ? JSON.stringify(sorted(JSON.parse(t), 0)).slice(0, 4000) : t } catch (err) { return typeof v + " " + String(v) }
  }
  const q = e.request.url.query()
  if (q.get("list")) return e.json(200, all.map(([label, make]) => {
    try { const v = make(); return [label, v === null || v === undefined || typeof v !== "object" ? [] : Object.keys(v).filter((k) => typeof v[k] === "function").sort().map((k) => [k, v[k].length])] } catch (err) { return [label, []] }
  }))
  if (q.get("inside")) { $app.store().set("inside", JSON.parse(e.requestInfo().body.inside)); return e.noContent(204) }
  const [index, name, args, then] = JSON.parse(q.get("call")), out = [], known = $app.store().get("inside")
  // what the result's own getters give: a mistake inside it shows only there
  const inside = (r) => {
    if (r === null || typeof r !== "object" || Array.isArray(r) || r instanceof Error) return
    for (const k of Object.keys(r).sort().filter((k) => typeof r[k] === "function" && known[k] === 0).slice(0, 25)) { let x; try { x = S(r[k]()) } catch (err) { x = "throws " + String(err) } out.push(" ." + k + "() " + x.slice(0, 400)) }
  }
  let value
  try { value = all[index][1]() } catch (err) { return e.string(200, "no value: " + String(err)) }
  try {
    const list = new Function("rec", "users", "e", "fsys", "return [" + args + "]")(rec, users, e, fsys), r = value[name](...list)
    out.push(S(r))
    if (r && typeof r === "object" && !Array.isArray(r)) { const t = String(r); if (t !== "[object Object]" && t.length < 500) out.push("text " + t); out.push("keys " + Object.keys(r).sort().slice(0, 60).join(" ")) }
    if (Array.isArray(r)) out.push("list of " + r.length)
    inside(r)
    // and a second call, of one of the result's methods
    const more = r !== null && typeof r === "object" ? Object.keys(r).sort().filter((k) => typeof r[k] === "function" && known[k] > 0) : []
    if (then && more.length) {
      const k = more[then[0] % more.length], second = new Function("rec", "users", "e", "fsys", "return [" + then[1] + "]")(rec, users, e, fsys).slice(0, known[k])
      out.push("then ." + k); const x = r[k](...second); out.push(S(x)); inside(x)
    }
  } catch (err) { out.push("throws " + String(err)); if (err && err.value !== undefined) out.push("value " + S(err.value)) }
  if (!["$", "n", "g"].includes(all[index][0][0]) && !/App|PocketBase|Event|Request|Response|Broker|Client/.test(all[index][0])) out.push("then " + S(value))
  if (value && all[index][0] === "dbx.Rows") value.close()
  $app.reloadCachedCollections() // PocketBase keeps what a script changes in rec.collection()
  return e.string(200, out.join("\n"))
}, $apis.requireAuth())
`;
const dir = mkdtempSync(join(tmpdir(), 'fuzz-jsapi-'));
writeFileSync(join(dir, 'main.pb.js'), hooks);
writeFileSync(join(dir, 'types.pb.js'), '');
export const options = { extraArgs: [`--hooksDir=${dir}`, '--hooksWatch=false'] };
export const cleanup = () => rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });

// [value, method]
const never = [
  [/^store|core\.Log$|TokenConfig|blob\.Reader|context/, /./], [/./, /^(columnType|dbExport|build|preValidate|postValidate|validateSettings|\w*Context|handle|enabled|durationTime|modTime|ignoreUnchangedFields)$/], // plumbing, and what is new each time
  [/^(reflect|sql|cobra|dbx\.DB|url\.URL$|core\.BaseApp in|uploaded file|http\.Request$|router|cron)/, /./], [/./, /^(run\w*Migrations|sync\w*|expandRecords?|\w*[lL]ock|marshalJSON|unmarshalJSON|scan|driverValue)$/], // Go's own plumbing
  [/./, /^(restart|start|stop|execute\w*|bootstrap|resetBootstrapState|clearBootstrap|createBackup|restoreBackup|\w*[vV]acuum|delete|deleteTable|deleteView|deleteAll\w*|deleteOldLogs|truncateCollection|importCollections\w*|save\w*|unsafe\w*|reload\w*|removeAll|reset|setAll|sendMessage|discard|removeSubscriptions?|unregister)$/],
  [/RequestEvent|http\.ResponseWriter|^\$apis$|TestEmail|TestS3/, /^(json|string|html|xml|blob|stream|redirect|noContent|fileFS|flush|write\w*|error|next|bindBody|multipartReader|unmarshalRequestBody|hijack|.*[eE]rror|submit|setCookie|recordAuthResponse|enrich\w*|gzip|static|bodyLimit|requireAuth|require\w*|skip\w*|activityLogger|toApiError)$/],
  [/core\.Settings/, /^merge$/], [/cobra/, /^(execute\w*|help\w*|usage\w*|print\w*|gen\w*|debugFlags)$/], [/^(exec|os)\.|fs\.FS/, /./], [/security/, /random|encrypt|JWT/i], [/filepath/, /^(walk|walkDir|glob|abs|evalSymlinks)$/], [/slog|context|TxApp/, /^(handler|with|withGroup|done|deadline)$/],
  [/core\.Record|OTP|MFA|AuthOrigin|ExternalAuth|users|Forms?|forms/, /(new\w*Token|setRandomPassword|refreshTokenKey|setPassword)$/], [/Mailer|mails/, /^send/], [/App|PocketBase/, /^(rootCmd|logger|db|auxDB|\w*DB|\w*Query|cron|settings|store|subscriptionsBroker|newMailClient|new\w*Filesystem|on\w*|runIn\w*|auxRunIn\w*|dataDir|logsStats|findLogById)$/],
];
// A result's type isn't known here, so of its methods only those are called that take the same number of arguments in
// every type that has them, and that aren't left out for any value.
const inside = (types) => {
  const counts = {}, left = [/^(close|begin\w*|commit|rollback|kill|signal|wait|bind\w*|trigger|length|updated|created|rows?|one|all|column|insert|update|merge|unwrap)$/, ...never.map(([, m]) => m).filter((m) => m.source !== '.')];
  for (const [key, list] of Object.entries(types)) { const name = key.split('.').pop(), n = list.some((t) => t.startsWith('...')) ? -1 : list.length; counts[name] = name in counts && counts[name] !== n ? -1 : n; }
  return Object.fromEntries(Object.entries(counts).filter(([name, n]) => n >= 0 && !left.some((m) => m.test(name))));
};
const args = ['"text"', '"{{.a}} {{len .title}}"', '""', '"5"', '"id"', '"title"', '"posts"', '"users"', '"docs"', '"é✓"', '"a/b.txt"', '"title = \'one\'"', '"id:length > 2"', '"2024-02-29 10:00:00.000Z"', '"{\\"a\\":1}"', '5', '0', '-1', '1.5', '1e20', 'NaN', 'true', 'false', 'null', 'undefined',
  '[]', '["a", "title"]', '[1, 2, 300]', '[null]', '{}', '{ a: 1 }', '{ name: "x", id: "y", title: "t" }', 'new Date(0)', '(x) => x', '(...a) => a.length', '() => { throw new Error("mine") }', 'rec', 'users', 'users.fields', 'rec.get("data")', 'new DateTime("2024-01-02 03:04:05Z")', 'new DateTime("2024-01-02 03:04:05Z").time()',
  'new Uint8Array([65, 66])', 'new Set(["a"])', 'new Map([["a", 1]])', '10n', '/a/', '$dbx.exp("1=1")', '$dbx.hashExp({ title: "one" })', 'new Record(users)', 'new TextField({ name: "f" })', 'new DynamicModel({ id: "", title: "" })', 'arrayOf(new DynamicModel({ id: "" }))', 'nullString()', 'new BadRequestError("x")', 'e', '$app', '...["a", "b"]'];

// The declared parameters: "core.Record.getString" -> ["string"], "$dbx.exp" -> ["string", "Params"], from the types.d.ts that editors get.
function declared() {
  const ts = createRequire(new URL('../../package.json', import.meta.url))('typescript'), file = join(dir, 'types.d.ts');
  writeFileSync(file, brotliDecompressSync(readFileSync(new URL('../../../src/SmrutiBase.Jsvm/types.d.ts.br', import.meta.url))));
  const program = ts.createProgram([file], { target: ts.ScriptTarget.ES2022, lib: ['lib.es2022.d.ts'], skipLibCheck: true }), checker = program.getTypeChecker(), out = {};
  const take = (key, type, node) => { const s = checker.getSignaturesOfType(type, ts.SignatureKind.Call)[0] ?? checker.getSignaturesOfType(type, ts.SignatureKind.Construct)[0]; if (s) out[key] = s.parameters.map((x) => (x.valueDeclaration?.dotDotDotToken ? '...' : '') + checker.typeToString(checker.getTypeOfSymbolAtLocation(x, node), undefined, ts.TypeFormatFlags.NoTruncation)); };
  const visit = (node, ns) => {
    if (ts.isModuleDeclaration(node)) {
      if (ns.length === 0 && node.name.text.startsWith('$')) for (const x of checker.getExportsOfModule(checker.getSymbolAtLocation(node.name))) take(`${node.name.text}.${x.name.replace(/^_/, '')}`, checker.getTypeOfSymbolAtLocation(x, node), node);
      else node.body?.statements?.forEach((x) => visit(x, [...ns, node.name.text]));
    } else if (ts.isInterfaceDeclaration(node) || ts.isClassDeclaration(node)) {
      const symbol = checker.getSymbolAtLocation(node.name), name = [...ns, node.name.text].join('.');
      for (const x of checker.getPropertiesOfType(checker.getDeclaredTypeOfSymbol(symbol))) take(`${name}.${x.name}`, checker.getTypeOfSymbolAtLocation(x, node), node);
      if (ns.length === 0 && ts.isClassDeclaration(node)) take(`new.${node.name.text}`, checker.getTypeOfSymbolAtLocation(symbol, node), node);
    } else if (ns.length === 0 && ts.isFunctionDeclaration(node)) take(`global.${node.name.text}`, checker.getTypeAtLocation(node), node);
  };
  program.getSourceFile(file).statements.forEach((x) => visit(x, []));
  return out;
}

// Arguments that fit a declared type.
const fitting = [
  [/^string$/, ['"text"', '""', '"5"', '"id"', '"title"', '"title"', '"posts"', '"users"', '"docs"', '"data"', '"é✓"', '"a/b.txt"', '"title = \'one\'"', '"id:length > 2"', '"-title,id"', '"2024-02-29 10:00:00.000Z"', '"{\\"a\\":1}"', '"[1,2]"', '"own"', 'rec.id', 'e.auth.id', '"ann@example.test"', '"password"', '"SELECT id, title FROM posts"', '"2006-01-02"', '"title:lower"', '"data.a"']],
  [/^(number|time\.Duration|.*Duration|byte)$/, ['5', '0', '1', '2', '-1', '1.5', '100', '3600000000000']], [/^boolean$/, ['true', 'false']],
  [/\(.*=>/, ['(x) => x', '(...a) => a.length', '() => { throw new Error("mine") }', '() => {}', '() => true', '(q) => { q.andWhere($dbx.exp("1=1")); return null }']],
  [/Collection/, ['users', 'rec.collection()', '"posts"', '"users"', 'new Collection({ name: "x" })', '"nope"']], [/Record/, ['rec', 'rec', 'e.auth', 'new Record(users)', '[rec]', '[rec, rec]', '$app.findRecordsByFilter("docs", "id != \'\'", "id", 3)']],
  [/Expression/, ['$dbx.exp("1=1")', '$dbx.exp("title = {:t}", { t: "one" })', '$dbx.hashExp({ title: "one", id: null })', '$dbx.in("title", "one", 5)', '$dbx.like("title", "o")', '$dbx.not($dbx.exp("1=0"))', '$dbx.exp("nope = 1")']],
  [/string\[\]|Array<string|\.\.\.string/, ['"title"', '["a", "title"]', '[]', '"id"', '["id"]', '"title", "id"']], [/Field\b/, ['new TextField({ name: "f" })', 'users.fields[0]', 'new BoolField({ name: "b", id: "bb" })']],
  [/Date|Time/, ['new DateTime("2024-01-02 03:04:05Z")', 'new DateTime()', 'new Date(0)', '"2024-01-02"', 'new DateTime("2024-01-02 03:04:05Z").time()']], [/Dict|Params|\{|Map|any$/, ['{}', '{ a: 1 }', '{ name: "x", id: "y", title: "t" }', '{ title: "one", "data+": 5 }', '{ title: null, data: [1, { b: true }] }']],
  [/^any$|any\b/, ['5', '"text"', 'null', 'true', '[1, "a"]', 'rec', 'new Date(0)', 'undefined', '1.5', '{ a: [1] }', 'new DateTime("2024-01-02 03:04:05Z")', 'rec.get("data")', '"5"', 'new Uint8Array([65, 66])']],
];

export async function prepare(p, r) {
  const types = declared();
  await makeApp(p, r);
  const su = async (method, path, body) => { const x = await p.send({ method, path, body, as: 'su' }); if (x.pb.status >= 300) throw new Error(`${method} ${path}: ${x.pb.text}`); };
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  await su('POST', '/api/collections', { id: 'fuzzposts000001', name: 'posts', type: 'base', ...open, fields: [{ id: 'f_title', name: 'title', type: 'text' }, { id: 'f_data', name: 'data', type: 'json' }, { id: 'f_point', name: 'point', type: 'geoPoint' }, { id: 'f_doc', name: 'doc', type: 'file', maxSelect: 1 }, { id: 'f_own', name: 'own', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 1 }] });
  await su('POST', '/api/collections/posts/records', { id: 'fuzzpost0000001', title: 'one', data: { a: 3 }, point: { lon: 1, lat: 2 }, own: p.users[0].id });
  p.fixed.add('fuzzposts000001').add('fuzzpost0000001');
  await su('POST', '/call?inside=1', { inside: JSON.stringify(inside(types)) });
  const list = await p.send({ method: 'POST', path: '/call?list=1', as: 'ann' }, { check: false });
  p.methods = JSON.parse(list.pb.text).flatMap(([label, names], i) => (names ?? []).filter(([name]) => !never.some(([v, m]) => v.test(label) && m.test(name))).map(([name, n]) => ({ i, label, name, n, types: types[`${label}.${name}`] })));
  p.typed = p.methods.filter((m) => m.types);
}

export async function step(p, r) {
  const m = r.chance(0.97) ? r.pick(p.typed) : r.pick(p.methods);
  const one = (type) => { const fits = type && r.chance(0.98) ? fitting.filter(([t]) => t.test(type)).flatMap(([, a]) => a) : []; return r.pick(fits.length ? fits : args); };
  const list = m.types ? m.types.flatMap((t) => (t.startsWith('...') ? Array.from({ length: r.int(3) }, () => one(t.slice(3))) : [one(t)])) : Array.from({ length: m.n }, () => one());
  if (r.chance(0.04)) list.pop();
  const given = list.join(', ');
  await p.send({ method: 'POST', path: `/call?${new URLSearchParams({ call: JSON.stringify([m.i, m.name, given, r.chance(0.5) ? [r.int(100), Array.from({ length: 3 }, () => r.pick(args)).join(', ')] : null]) })}`, as: 'ann', timeout: 5000 }, { note: `${m.label} .${m.name}(${given})`, normal: (t) => t.replace(/0x[0-9a-f]{6,}/g, '<pointer>').replace(/"__execStart":"[^"]*"/g, '"__execStart":"<time>"')
    // what the insides of a context and a builder look like as JSON, and in which words goja refuses an argument
    .replaceAll('{"context":{}}', '{}').replaceAll('{"baseBuilder":{}}', '{}').replace(/throws TypeError: .*/g, 'throws TypeError'),
    // what matters first: a value that differs; then a call that PocketBase refuses, or refuses in other words
    group: (a, b) => { const kind = (t) => (/^(0|500|400) /.test(t) ? 'fails' : t.startsWith('200 throws') ? 'throws' : 'gives'); return `${kind(a)}/${kind(b)} ${m.label} ${m.name}`; } });
}
