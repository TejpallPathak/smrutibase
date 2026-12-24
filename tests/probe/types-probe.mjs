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
import { exePath, root, startServer } from '../lib/servers.mjs';

const ts = createRequire(join(root, 'src', 'admin-ui', 'package.json'))('typescript');
const own = process.argv.includes('--own');
const writeTo = process.argv.find((a) => a.startsWith('--write='))?.slice(8);
const work = mkdtempSync(join(tmpdir(), 'types-probe-'));

// ---- the values, by declared type: evaluated in a route handler with a signed-in user ----
const values = `
  ["pocketbase.PocketBase", () => $app], ["core.App", () => $app], ["core.Settings", () => $app.settings()],
  ["core.SMTPConfig", () => $app.settings().smtp], ["core.S3Config", () => $app.settings().s3], ["core.BatchConfig", () => $app.settings().batch],
  ["core.BackupsConfig", () => $app.settings().backups], ["core.MetaConfig", () => $app.settings().meta], ["core.LogsConfig", () => $app.settings().logs],
  ["core.TrustedProxyConfig", () => $app.settings().trustedProxy], ["core.RateLimitsConfig", () => $app.settings().rateLimits], ["core.RateLimitRule", () => $app.settings().rateLimits.rules[0]],
  ["core.Record", () => rec], ["core.Collection", () => rec.collection()], ["core.Collection", () => users], ["core.FieldsList", () => users.fields],
  ["core.OAuth2Config", () => users.oauth2], ["core.OAuth2KnownFields", () => users.oauth2.mappedFields], ["core.PasswordAuthConfig", () => users.passwordAuth],
  ["core.MFAConfig", () => users.mfa], ["core.OTPConfig", () => users.otp], ["core.TokenConfig", () => users.authToken], ["core.AuthAlertConfig", () => users.authAlert],
  ["core.EmailTemplate", () => users.verificationTemplate],
  ["core.TextField", () => new TextField()], ["core.NumberField", () => new NumberField()], ["core.BoolField", () => new BoolField()], ["core.EmailField", () => new EmailField()],
  ["core.URLField", () => new URLField()], ["core.EditorField", () => new EditorField()], ["core.DateField", () => new DateField()], ["core.AutodateField", () => new AutodateField()],
  ["core.JSONField", () => new JSONField()], ["core.SelectField", () => new SelectField()], ["core.FileField", () => new FileField()], ["core.RelationField", () => new RelationField()],
  ["core.PasswordField", () => new PasswordField()], ["core.GeoPointField", () => new GeoPointField()], ["core.Field", () => users.fields.getByName("name")],
  ["core.RequestEvent", () => e], ["core.RequestInfo", () => e.requestInfo()], ["http.Request", () => e.request], ["http.ResponseWriter", () => e.response],
  ["http.Header", () => e.request.header], ["url.URL", () => e.request.url], ["url.Values", () => e.request.url.query()], ["http.Cookie", () => new Cookie({ name: "a", value: "b" })],
  ["core.TxAppInfo", () => { let info; $app.runInTransaction((tx) => { info = tx.txInfo() }); return info }],
  ["core.Log", () => { const log = new DynamicModel({ id: "" }); $app.logger().error("types probe"); sleep(3500); $app.db; return $app.logQuery ? $app.findLogById((() => { $app.logQuery().select("id").limit(1).one(log); return log.id })()) : null }],
  ["core.LogsStatsItem", () => $app.logsStats(null)[0]], ["core.TableInfoRow", () => $app.tableInfo("posts")[0]], ["core.DryRunViewResult", () => $app.dryRunView("SELECT id FROM posts", 1)],
  ["core.OTP", () => $app.findAllOTPsByCollection(users)[0]], ["core.AuthOrigin", () => $app.findAllAuthOriginsByCollection(users)[0]],
  ["store.Store", () => $app.store()], ["cron.Cron", () => $app.cron()], ["cron.Job", () => $app.cron().jobs()[0]], ["slog.Logger", () => $app.logger()], ["slog.Handler", () => $app.logger().handler()],
  ["subscriptions.Broker", () => $app.subscriptionsBroker()], ["subscriptions.Client", () => Object.values($app.subscriptionsBroker().clients())[0]],
  ["subscriptions.Message", () => new SubscriptionMessage({ name: "a" })],
  ["dbx.Builder", () => $app.db()], ["dbx.SelectQuery", () => $app.db().select("id")], ["dbx.Query", () => $app.db().newQuery("SELECT 1")], ["dbx.ModelQuery", () => $app.db().model(rec)],
  ["dbx.QueryBuilder", () => $app.db().queryBuilder()], ["dbx.QueryInfo", () => $app.db().select("id").info()], ["dbx.Rows", () => $app.db().newQuery("SELECT 1").rows()],
  ["dbx.Expression", () => $dbx.exp("1=1")], ["dbx.LikeExp", () => $dbx.like("a", "b")],
  ["mailer.Message", () => new MailerMessage()], ["mailer.Mailer", () => $app.newMailClient()],
  ["filesystem.System", () => fsys()], ["filesystem.File", () => $filesystem.fileFromBytes("abc", "a.txt")], ["blob.Attributes", () => { const f = fsys(); f.upload("abc", "types/a.txt"); return f.attributes("types/a.txt") }],
  ["blob.ListObject", () => fsys().list("types/")[0]], ["blob.Reader", () => { const r = fsys().getReader("types/a.txt"); r.close(); return r }],
  ["cobra.Command", () => $app.rootCmd], ["cobra.Command", () => new Command({ use: "x" })],
  ["dbx.DB", () => $app.db().unwrap()], ["sql.ColumnType", () => { const r = $app.db().newQuery("SELECT 1 AS a").rows(); const t = r.columnTypes()[0]; r.close(); return t }],
  ["hook.Hook", () => $app.onBootstrap()], ["hook.TaggedHook", () => $app.onRecordCreate("x")], ["hook.Handler", () => $apis.requireAuth()],
  ["types.DateTime", () => new DateTime("2024-01-02 03:04:05Z")], ["time.Time", () => new DateTime("2024-01-02 03:04:05Z").time()], ["time.Location", () => new Timezone("UTC")],
  ["time.Month", () => new DateTime("2024-01-02 03:04:05Z").time().month()], ["time.Weekday", () => new DateTime("2024-01-02 03:04:05Z").time().weekday()],
  ["types.JSONRaw", () => rec.get("data")], ["types.GeoPoint", () => rec.get("point")],
  ["context.Context", () => new Context(null, "a", 1)], ["router.ApiError", () => new BadRequestError("x")], ["ozzo_validation.Error", () => new ValidationError("a", "b")],
  ["template.Registry", () => $template], ["template.Renderer", () => $template.loadString("x")],
  ["forms.RecordUpsert", () => new RecordUpsertForm($app, rec)], ["forms.TestEmailSend", () => new TestEmailSendForm($app)], ["forms.TestS3Filesystem", () => new TestS3FilesystemForm($app)],
  ["forms.AppleClientSecretCreate", () => new AppleClientSecretCreateForm($app)],
  ["exec.Cmd", () => $os.cmd("x")], ["os.Root", () => $os.openRoot(__hooks)], ["os.File", () => { const f = $os.openRoot(__hooks).open("types.pb.js"); f.close(); return f }],
  ["fs.FileInfo", () => $os.stat(__hooks)], ["fs.FileMode", () => $os.stat(__hooks).mode()], ["fs.DirEntry", () => $os.readDir(__hooks)[0]], ["fs.FS", () => $os.dirFS(__hooks)],
  ["FormData", () => new FormData()], ["Middleware", () => new Middleware((e) => e.next())]
`;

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
    const call = async (method, path, body, token) => {
      const res = await fetch(server.url + path, { method, headers: { ...(body && !(body instanceof FormData) ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) },
        body: body instanceof FormData ? body : body ? JSON.stringify(body) : undefined });
      const text = await res.text();
      try { return { status: res.status, body: JSON.parse(text) }; } catch { return { status: res.status, body: text }; }
    };
    const st = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password })).body.token;
    const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
    await call('PATCH', '/api/settings', { batch: { enabled: true }, meta: { appName: 'types' }, logs: { minLevel: 0, maxDays: 5 }, rateLimits: { enabled: false, rules: [{ label: '/x', maxRequests: 1, duration: 1 }] } }, st);
    await call('GET', '/api/settings', null, st);
    await call('POST', '/api/collections', { name: 'posts', type: 'base', ...open, fields: [{ name: 'title', type: 'text' }, { name: 'data', type: 'json' }, { name: 'point', type: 'geoPoint' }, { name: 'doc', type: 'file', maxSelect: 1 }] }, st);
    await call('POST', '/api/collections', { name: 'gone', type: 'base' }, st);
    await call('PATCH', '/api/collections/gone', { listRule: '' }, st);
    await call('GET', '/api/collections', null, st);
    await call('GET', '/api/collections/gone', null, st);
    await call('DELETE', '/api/collections/gone', null, st);
    await call('PUT', '/api/collections/import', { collections: [{ name: 'imported', type: 'base', fields: [] }], deleteMissing: false }, st);
    await call('PATCH', '/api/collections/users', { otp: { enabled: true } }, st);
    const password = 'p' + randomBytes(18).toString('base64url');
    const user = (await call('POST', '/api/collections/users/records', { email: 'types@example.test', password, passwordConfirm: password })).body;
    const ut = (await call('POST', '/api/collections/users/auth-with-password', { identity: 'types@example.test', password })).body.token;
    await call('POST', '/api/collections/users/auth-refresh', {}, ut);
    const otp = (await call('POST', '/api/collections/users/request-otp', { email: 'types@example.test' })).body;
    await call('POST', '/api/collections/users/auth-with-otp', { otpId: otp.otpId, password: '000000' });
    await call('POST', '/api/collections/users/request-password-reset', { email: 'types@example.test' });
    await call('POST', '/api/collections/users/request-verification', { email: 'types@example.test' });
    await call('POST', '/api/collections/users/request-email-change', { newEmail: 'new@example.test' }, ut);
    const form = new FormData();
    form.append('title', 'one');
    form.append('data', '{"a":1}');
    form.append('doc', new Blob(['hello']), 'a.txt');
    const post = (await call('POST', '/api/collections/posts/records', form)).body;
    await call('PATCH', `/api/collections/posts/records/${post.id}`, { data: { a: 2 } });
    await call('GET', `/api/collections/posts/records/${post.id}`);
    await call('GET', '/api/collections/posts/records');
    await call('GET', `/api/files/posts/${post.id}/${post.doc}`);
    await call('POST', '/api/files/token', {}, ut);
    const extra = (await call('POST', '/api/collections/posts/records', { title: 'two' })).body;
    await call('POST', '/api/batch', { requests: [{ method: 'DELETE', url: `/api/collections/posts/records/${extra.id}` }] });
    await call('POST', '/api/backups', { name: 'types.zip' }, st);
    // a realtime client that stays connected
    const sse = await fetch(server.url + '/api/realtime', { signal: controller.signal });
    const reader = sse.body.getReader();
    const first = new TextDecoder().decode((await reader.read()).value);
    const clientId = first.match(/"clientId":"([^"]+)"/)?.[1];
    await call('POST', '/api/realtime', { clientId, subscriptions: ['posts/*'] });
    await call('PATCH', `/api/collections/posts/records/${post.id}`, { data: { a: 3 } });
    await reader.read();
    const r = await call('POST', '/types', { a: 1 }, ut);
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
} finally {
  for (let i = 0; i < 20; i++) {
    try { rmSync(work, { recursive: true, force: true }); break; } catch { await new Promise((r) => setTimeout(r, 100)); }
  }
}
