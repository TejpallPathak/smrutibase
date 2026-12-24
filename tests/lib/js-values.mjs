// What the probes of the JavaScript API look at (tests/probe/types-probe.mjs and keys-js-probe.mjs): a way to reach a value
// of nearly every type a hook can get, and ordinary requests that fire nearly every hook.
import { randomBytes } from 'node:crypto';

// By PocketBase's declared type: evaluated in a route handler with a signed-in user, where `users` is that collection,
// `rec` the post "one" and fsys() opens the app's storage.
export const values = `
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
  ["core.Log", () => { const log = new DynamicModel({ id: "" }); $app.logger().error("types probe"); $app.db; return $app.logQuery ? $app.findLogById((() => { for (let i = 0; i < 300 && !log.id; i++) { sleep(100); try { $app.logQuery().select("id").limit(1).one(log) } catch (err) {} } return log.id })()) : null }],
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

/**
 * The requests, against a new server. Returns what a caller needs to go on: call(method, path, body, token), the tokens,
 * the user with their password and the post. A realtime client stays connected until `signal` aborts.
 */
export async function ordinaryRequests(server, signal) {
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
  const sse = await fetch(server.url + '/api/realtime', { signal });
  const reader = sse.body.getReader();
  const first = new TextDecoder().decode((await reader.read()).value);
  const clientId = first.match(/"clientId":"([^"]+)"/)?.[1];
  await call('POST', '/api/realtime', { clientId, subscriptions: ['posts/*'] });
  await call('PATCH', `/api/collections/posts/records/${post.id}`, { data: { a: 3 } });
  await reader.read();
  return { call, superuserToken: st, userToken: ut, user, password, post };
}
