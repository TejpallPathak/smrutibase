// What the probes of the JavaScript API look at (tests/probe/types-probe.mjs, keys-js-probe.mjs and equality-js-probe.mjs): a way to reach a value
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
  ["core.OTP", () => { const o = new Record($app.findCollectionByNameOrId("_otps")); o.set("collectionRef", users.id); o.set("recordRef", e.auth.id); o.set("password", "123456"); $app.save(o); return $app.findOTPById(o.id) }], ["core.AuthOrigin", () => $app.findAllAuthOriginsByCollection(users)[0]],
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

// More of them, for the probes that compare what the values themselves show (keys-js-probe.mjs, equality-js-probe.mjs): `e` is
// the route's event, with an uploaded file.
export const moreValues = String.raw`
  ["core.BaseApp in a transaction", () => { let keys; $app.runInTransaction((tx) => { keys = Object.fromEntries(Object.keys(tx).map((k) => [k, () => 0])) }); return keys }],
  ["url.Userinfo", () => e.request.url.parse("http://a:b@example.test/").user], ["sql.Result", () => $app.db().newQuery("UPDATE posts SET title = title").execute()],
  ["dbx.HashExp", () => $dbx.hashExp({ a: 1 })], ["dbx.Exp", () => $dbx.exp("a = {:a}", { a: 1 })], ["dbx.In", () => $dbx.in("a", 1, 2)], ["dbx.NotExp", () => $dbx.not($dbx.exp("1=1"))],
  ["dbx.AndOrExp", () => $dbx.and($dbx.exp("1=1"))], ["dbx.ExistsExp", () => $dbx.exists($dbx.exp("1=1"))], ["dbx.BetweenExp", () => $dbx.between("a", 1, 2)], ["dbx.OrLike", () => $dbx.orLike("a", "b")],
  ["DynamicModel", () => new DynamicModel({ b: "", a: 0 })], ["arrayOf", () => arrayOf(new DynamicModel({ a: 0 }))], ["nullString", () => nullString()],
  ["reflect.Type", () => { const r = $app.db().newQuery("SELECT 1 AS a").rows(), t = r.columnTypes()[0].scanType(); r.close(); return t }],
  ["context.timeout", () => { const c = new TimeoutContext(60); c.cancel(); return c }],
  ["core.OAuth2ProviderConfig", () => users.oauth2.providers[0]], ["core.ExternalAuth", () => { const first = () => $app.findAllExternalAuthsByCollection(users)[0]; if (!first()) { const x = new Record($app.findCollectionByNameOrId("_externalAuths")); x.load({ collectionRef: users.id, recordRef: e.auth.id, provider: "google", providerId: "1" }); $app.save(x) } return first() }],
  ["core.MFA", () => { const m = new Record($app.findCollectionByNameOrId("_mfas")); m.set("collectionRef", users.id); m.set("recordRef", e.auth.id); m.set("method", "x"); $app.save(m); return $app.findMFAById(m.id) }],
  ["types.JSONMap", () => rec.expand()], ["raw options", () => rec.collection().rawOptions], ["uploaded file", () => e.findUploadedFiles("doc")[0]],
  ["hidden", () => { const r = $app.findFirstRecordByFilter("posts", "title = 'one'"); r.hide("title"); return r.publicExport() }], ["fieldsData", () => rec.fieldsData()],
  ["GoError", () => { try { $app.findRecordById("posts", "none") } catch (err) { return err } }], ["GoError value", () => { try { $app.findRecordById("posts", "none") } catch (err) { return err.value } }],
  ["validation errors", () => { const r = new Record(users); r.set("email", "bad"); try { $app.save(r) } catch (err) { return err.value } }],
  ["ApiError thrown", () => { try { throw new BadRequestError("x", { a: new ValidationError("c", "m") }) } catch (err) { return err } }],
  ["ForbiddenError", () => new ForbiddenError("x")], ["e.error", () => e.error(400, "x", null)], ["Record of a new collection", () => new Record(new Collection({ name: "x" }))],
  ["Collection", () => new Collection({ name: "x" })], ["Collection view", () => new Collection({ name: "x", type: "view" })], ["Record", () => new Record()], ["empty DateTime", () => new DateTime()], ["RequestInfo", () => new RequestInfo({ query: { a: "b" } })],
  ["RequestInfo of a request", () => e.requestInfo()], ["GeoPoint field value", () => rec.get("point")], ["autodate value", () => users.created], ["cookie of the request", () => e.request.cookies()],
`;

// The hooks those probes listen to.
export const hookNames = `onBackupCreate onBatchRequest onBootstrap onServe onSettingsListRequest onSettingsReload onSettingsUpdateRequest
  onCollectionAfterCreateError onCollectionAfterCreateSuccess onCollectionAfterDeleteError onCollectionAfterDeleteSuccess
  onCollectionAfterUpdateError onCollectionAfterUpdateSuccess onCollectionCreate onCollectionCreateExecute onCollectionCreateRequest
  onCollectionDelete onCollectionDeleteExecute onCollectionDeleteRequest onCollectionUpdate onCollectionUpdateExecute
  onCollectionUpdateRequest onCollectionValidate onCollectionViewRequest onCollectionsImportRequest onCollectionsListRequest
  onFileDownloadRequest onFileTokenRequest onMailerRecordAuthAlertSend onMailerRecordEmailChangeSend onMailerRecordOTPSend
  onMailerRecordPasswordResetSend onMailerRecordVerificationSend onMailerSend onModelAfterCreateError onModelAfterCreateSuccess
  onModelAfterDeleteError onModelAfterDeleteSuccess onModelAfterUpdateError onModelAfterUpdateSuccess onModelCreate
  onModelCreateExecute onModelDelete onModelDeleteExecute onModelUpdate onModelUpdateExecute onModelValidate onRealtimeConnectRequest
  onRealtimeMessageSend onRealtimeSubscribeRequest onRecordAfterCreateError onRecordAfterCreateSuccess onRecordAfterDeleteError
  onRecordAfterDeleteSuccess onRecordAfterUpdateError onRecordAfterUpdateSuccess onRecordAuthRefreshRequest onRecordAuthRequest
  onRecordAuthWithOAuth2Request onRecordAuthWithOTPRequest onRecordAuthWithPasswordRequest onRecordConfirmEmailChangeRequest
  onRecordConfirmPasswordResetRequest onRecordConfirmVerificationRequest onRecordCreate onRecordCreateExecute onRecordCreateRequest
  onRecordDelete onRecordDeleteExecute onRecordDeleteRequest onRecordEnrich onRecordRequestEmailChangeRequest onRecordRequestOTPRequest
  onRecordRequestPasswordResetRequest onRecordRequestVerificationRequest onRecordUpdate onRecordUpdateExecute onRecordUpdateRequest
  onRecordValidate onRecordViewRequest onRecordsListRequest`.split(/\s+/);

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
