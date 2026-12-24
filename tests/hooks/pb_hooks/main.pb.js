// The hooks suite's scenario for PocketBase (tests/hooks/hooks.mjs). tests/hooks/host/Program.cs binds the same hooks
// on SmrutiBase in C#; keep the two files in step. PocketBase runs each handler in its own JS context, so handlers
// can't share variables.

// ---- global middlewares ----
routerUse((e) => {
  e.response.header().set("X-Hooks", "on");
  return e.next();
});
routerUse(new Middleware((e) => {
  e.response.header().set("X-Early", e.auth ? "auth" : "none");
  return e.next();
}, -1050, "hooksEarly"));

// ---- routes ----
routerAdd("GET", "/x/hello/{name}", (e) => e.json(200, { name: e.request.pathValue("name"), q: e.request.url.query().get("q") }));
routerAdd("GET", "/x/auth", (e) => e.json(200, { collection: e.auth.collection().name }), $apis.requireAuth());
routerAdd("GET", "/x/users-only", (e) => e.json(200, { ok: true }), $apis.requireAuth("users"));
routerAdd("GET", "/x/superuser", (e) => e.json(200, { ok: e.hasSuperuserAuth() }), $apis.requireSuperuserAuth());
routerAdd("GET", "/x/owner/{id}", (e) => e.json(200, { ok: e.request.pathValue("id").length }), $apis.requireSuperuserOrOwnerAuth());
routerAdd("GET", "/x/owner/{id}/{member}", (e) => e.json(200, { ok: e.request.pathValue("member").length }), $apis.requireSuperuserOrOwnerAuth("member"));
routerAdd("GET", "/x/guest", (e) => e.string(200, "guest"), $apis.requireGuestOnly());
routerAdd("POST", "/x/echo", (e) => {
  const info = e.requestInfo();
  return e.json(200, {
    body: info.body,
    method: info.method,
    context: info.context,
    q: info.query["q"] || "",
    probe: info.headers["x_probe"] || "",
    auth: info.auth ? info.auth.collection().name : "",
  });
});
routerAdd("GET", "/x/err/bad", (e) => {
  throw new BadRequestError("Custom bad request.", { title: new ValidationError("custom_code", "Custom message.") });
});
routerAdd("GET", "/x/err/api", (e) => {
  throw new ApiError(418, "teapot here");
});
routerAdd("GET", "/x/err/forbidden", (e) => {
  throw new ForbiddenError();
});
routerAdd("GET", "/x/text", (e) => e.string(201, "plain text"));
routerAdd("GET", "/x/bootstrap", (e) => e.json(200, JSON.parse($app.store().get("hooksBootstrap") || "null")));
routerAdd("GET", "/x/html", (e) => e.html(200, "<p>hi</p>"));
routerAdd("GET", "/x/fields", (e) => e.json(200, { a: 1, b: { c: 2, d: 3 }, list: [{ x: 1, y: 2 }] }));
routerAdd("GET", "/x/wild/{path...}", (e) => e.string(200, "path=" + e.request.pathValue("path")));
routerAdd("GET", "/x/exact/{$}", (e) => e.string(200, "exact"));
routerAdd("GET", "/x/sub/", (e) => e.string(200, "subtree " + e.request.url.path));
routerAdd("GET", "/x/order", (e) => e.json(200, { order: e.get("order") }),
  new Middleware((e) => { e.set("order", (e.get("order") || "") + "b"); return e.next(); }, 10),
  new Middleware((e) => { e.set("order", (e.get("order") || "") + "a"); return e.next(); }, -10),
  (e) => { e.set("order", (e.get("order") || "") + "c"); return e.next(); });
routerAdd("GET", "/x/nonext", (e) => e.string(200, "action"), (e) => { e.response.header().set("X-Stop", "1"); });
routerAdd("GET", "/x/redirect", (e) => e.redirect(307, "/x/hello/r"));
routerAdd("GET", "/x/redirect-bad", (e) => e.redirect(200, "/x"));
routerAdd("POST", "/x/audit", (e) => {
  const body = e.requestInfo().body;
  const r = new Record($app.findCollectionByNameOrId("audit"));
  r.set("action", "route " + body["action"]);
  $app.save(r);
  return e.json(200, { saved: r.id.length });
}, $apis.requireAuth());

// ---- record request hooks ("hooked" only) ----
onRecordCreateRequest((e) => {
  const title = e.record.get("title");
  if (title === "block") {
    throw new BadRequestError("Blocked by hook.", { title: new ValidationError("blocked", "Blocked title.") });
  }
  const tag = e.requestInfo().body["tag"];
  if (tag) e.record.set("note", "tag " + tag);
  e.record.set("title", title + " (hooked)");
  e.next();
}, "hooked");
onRecordsListRequest((e) => {
  for (let i = 0; i < e.records.length; i++) e.records[i].set("note", "listed");
  e.next();
}, "hooked");
onRecordViewRequest((e) => {
  e.record.set("note", "viewed");
  e.next();
}, "hooked");
onRecordUpdateRequest((e) => {
  e.record.set("note", "updated by hook");
  e.next();
}, "hooked");
onRecordDeleteRequest((e) => {
  if (e.record.get("title").indexOf("keep") >= 0) throw new ForbiddenError("Kept by hook.");
  e.next();
}, "hooked");

// ---- model hooks that change records and save others ----
onRecordCreate((e) => {
  if (e.record.get("note") === "") e.record.set("note", "from model hook");
  e.next();
}, "hooked");
onRecordAfterCreateSuccess((e) => {
  const r = new Record($app.findCollectionByNameOrId("audit"));
  r.set("action", "created " + e.record.get("title"));
  $app.save(r);
  e.next();
}, "hooked");
onRecordAfterDeleteSuccess((e) => {
  const r = new Record($app.findCollectionByNameOrId("audit"));
  r.set("action", "deleted " + e.record.get("title"));
  $app.save(r);
  e.next();
}, "hooked");

// ---- auth request hooks ("members" only) ----
// Each one adds its name to the X-Auth-Hook header, so a step shows which hooks ran and in which order. In these
// events PocketBase's JS VM reaches the request and response only through e.requestEvent.
onRecordAuthWithPasswordRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "password");
  if (e.identity === "alias") e.record = $app.findAuthRecordByEmail("members", "m1@members.test");
  if (e.password === "blocked-pass-1") throw new BadRequestError("Blocked by password hook.");
  e.next();
}, "members");
onRecordAuthRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "auth:" + (e.authMethod || "-"));
  if (e.record.get("name") === "deny") throw new ForbiddenError("Denied by auth hook.");
  e.record.set("note", "auth " + (e.authMethod || "-"));
  if (e.authMethod === "password") e.meta = { hooked: true, method: e.authMethod };
  if (e.requestEvent.request.url.query().get("custom") === "1") e.json(200, { custom: e.record.get("name") });
  e.next();
}, "members");
onRecordAuthRefreshRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "refresh");
  e.next();
}, "members");
onRecordRequestOTPRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "request-otp:" + (e.record ? "found" : "none"));
  e.password = "135790";
  e.next();
}, "members");
onRecordAuthWithOTPRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "otp:" + (e.otp.recordRef() === e.record.id ? "own" : "other"));
  e.next();
}, "members");
onRecordAuthWithOAuth2Request((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "oauth2:" + e.providerName + ":" + (e.isNewRecord ? "new" : "existing"));
  if (e.isNewRecord) {
    e.oAuth2User.name = "Hooked " + e.oAuth2User.name;
    e.createData = { note: "from oauth2 hook" };
  }
  e.next();
}, "members");
onRecordRequestVerificationRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "request-verification");
  e.next();
}, "members");
onRecordConfirmVerificationRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "confirm-verification");
  if (e.record.get("name") === "noverify") throw new BadRequestError("Verification refused by hook.");
  e.next();
}, "members");
onRecordRequestPasswordResetRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "request-password-reset");
  e.next();
}, "members");
onRecordConfirmPasswordResetRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "confirm-password-reset");
  e.next();
}, "members");
onRecordRequestEmailChangeRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "request-email-change");
  if (e.newEmail.indexOf("blocked") === 0) throw new BadRequestError("Blocked email change.");
  e.next();
}, "members");
onRecordConfirmEmailChangeRequest((e) => {
  e.requestEvent.response.header().add("X-Auth-Hook", "confirm-email-change:" + e.newEmail);
  e.next();
}, "members");

// ---- collection, settings, file, realtime and batch request hooks ----
// Each one adds its name to the X-Req-Hook header. They change things only for the hooks suite's own names ("hooked_*"
// collections, the "hooked_files" collection) or when the request asks with ?hook=1, so the set-up requests stay plain.
onCollectionsListRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "collections-list:" + e.collections.length);
  if (e.requestEvent.request.url.query().get("hook") === "1") {
    for (let i = 0; i < e.collections.length; i++) e.collections[i].name = e.collections[i].name + "-listed";
  }
  e.next();
});
onCollectionViewRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "collection-view:" + e.collection.name);
  e.next();
});
onCollectionCreateRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "collection-create:" + e.collection.name);
  if (e.collection.name === "hooked_blocked") throw new BadRequestError("Blocked collection.");
  if (e.collection.name.indexOf("hooked_") === 0) e.collection.listRule = "id != ''";
  e.next();
});
onCollectionUpdateRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "collection-update:" + e.collection.name);
  if (e.collection.name.indexOf("hooked_") === 0) e.collection.viewRule = "id != 'x'";
  e.next();
});
onCollectionDeleteRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "collection-delete:" + e.collection.name);
  if (e.collection.name === "hooked_keep") throw new ForbiddenError("Kept collection.");
  e.next();
});
onSettingsListRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "settings-list");
  if (e.requestEvent.request.url.query().get("hook") === "1") e.settings.meta.appName = "Listed " + e.settings.meta.appName;
  e.next();
});
onSettingsUpdateRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "settings-update:" + e.oldSettings.meta.appName);
  if (e.newSettings.meta.appName === "Blocked") throw new BadRequestError("Blocked settings.");
  if (e.requestEvent.request.url.query().get("hook") === "1") e.newSettings.meta.appName = e.newSettings.meta.appName + " (hooked)";
  e.next();
});
onFileTokenRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "file-token:" + e.record.collection().name);
  if (e.requestEvent.request.url.query().get("hook") === "1") e.token = "hooked-token";
  e.next();
}, "users");
onFileDownloadRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "download:" + e.fileField.name + ":" + (e.thumbError ? e.thumbError.error() : "-"));
  const q = e.requestEvent.request.url.query();
  if (q.get("deny") === "1") throw new ForbiddenError("No download.");
  if (q.get("rename") === "1") {
    e.servedName = "renamed.txt";
    e.requestEvent.response.header().set("X-Frame-Options", "DENY");
  }
  e.next();
}, "hooked_files");
onRealtimeConnectRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "realtime-connect");
  e.next();
});
onRealtimeMessageSend((e) => {
  if (e.message.name === "PB_CONNECT") e.requestEvent.response.header().add("X-Req-Hook", "message:PB_CONNECT");
  if (e.message.name === "hooked/*") {
    if (toString(e.message.data).indexOf("drop me") >= 0) return;
    e.message.name = "hooked-renamed";
  }
  e.next();
});
onRealtimeSubscribeRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "realtime-subscribe:" + e.subscriptions.length);
  if (e.subscriptions.indexOf("refuse") >= 0) throw new BadRequestError("Refused subscription.");
  e.subscriptions = e.subscriptions.filter((s) => s.indexOf("audit") !== 0);
  e.next();
});
// ---- cron jobs ----
// Added here, before the bootstrap (pb_hooks run when the plugin registers). Over 20 jobs, so GET /api/crons sorts with
// Go's merge steps too: ids around the "__pb" prefix, upper and lower case, a character between U+E000 and U+FFFF and
// one beyond U+FFFF, a replaced job (it moves to the end) and a removed one. "store_job" notes each run in the app
// store (read back through /x/cron-store).
for (const id of ["job10", "job03", "Job07", "job01", "_under", "__pbCustom__", "job15", "zeta", "Ａ", "job02", "😀",
  "job12", "alpha", "job05", "job20", "job08", "replaced", "job11", "removed", "job04", "Beta", "job06"]) {
  cronAdd(id, "0 0 1 1 *", () => {});
}
cronAdd("replaced", "@monthly", () => {});
cronRemove("removed");
cronAdd("store_job", "@yearly", () => {
  $app.store().set("hooksCron", ($app.store().get("hooksCron") || "") + "ran;");
});
routerAdd("GET", "/x/crons", (e) => e.json(200, { total: $app.cron().total(), ids: $app.cron().jobs().map((j) => j.id()) }));
routerAdd("GET", "/x/cron-store", (e) => e.json(200, { runs: $app.store().get("hooksCron") || "" }));

// ---- app hooks: bootstrap and terminate ----
// OnBootstrap records what it saw before and after the default action (read back through /x/bootstrap). OnTerminate
// and OnBootstrapClear note their order in the app store; once the terminate chain is done, the notes go to the file
// named by HOOKS_TERMINATE_FILE (the hooks suite reads it after stopping the server with SIGTERM).
onBootstrap((e) => {
  const before = e.app.isBootstrapped();
  e.next();
  let users = false;
  try { users = !!e.app.findCollectionByNameOrId("users"); } catch (_) { /* not found */ }
  e.app.store().set("hooksBootstrap", JSON.stringify({ before: before, after: e.app.isBootstrapped(), users: users }));
});
onBootstrapClear((e) => {
  e.app.store().set("hooksEvents", (e.app.store().get("hooksEvents") || "") + "bootstrap-clear(" + e.app.isBootstrapped() + ");");
  e.next();
  e.app.store().set("hooksEvents", e.app.store().get("hooksEvents") + "cleared(" + e.app.isBootstrapped() + ");");
});
onTerminate((e) => {
  e.app.store().set("hooksEvents", (e.app.store().get("hooksEvents") || "") + "terminate(restart=" + e.isRestart + ");");
  e.next();
  const file = $os.getenv("HOOKS_TERMINATE_FILE");
  if (file) $os.writeFile(file, e.app.store().get("hooksEvents") + "done", 0o644);
});

// ---- record enrich hooks ----
// Custom data with the request's context and viewer, "note" hidden and the hidden "secret" shown; the records titled
// "fail" (an API error) and "crash" (a plain error) are refused unless the request asks with ?safe=1.
onRecordEnrich((e) => {
  const title = e.record.get("title");
  const safe = e.requestInfo.query["safe"] === "1";
  if (title === "fail" && !safe) throw new BadRequestError("Enrich refused.");
  if (title === "crash" && !safe) throw new Error("enrich crash");
  e.record.withCustomData(true);
  e.record.set("ctx", e.requestInfo.context);
  e.record.set("viewer", e.requestInfo.auth ? e.requestInfo.auth.collection().name : "guest");
  e.record.hide("note");
  e.record.unhide("secret");
  e.next();
}, "enriched");
onRecordEnrich((e) => {
  if (e.record.get("name") === "fail" && e.requestInfo.query["safe"] !== "1") throw new BadRequestError("Auth enrich refused.");
  e.record.withCustomData(true);
  e.record.set("ctx", e.requestInfo.context);
  e.record.set("self", !!e.requestInfo.auth && e.requestInfo.auth.id === e.record.id);
  e.next();
}, "enriched_users");

onBatchRequest((e) => {
  e.requestEvent.response.header().add("X-Req-Hook", "batch:" + e.batch.length);
  for (let i = 0; i < e.batch.length; i++) {
    if (e.batch[i].url.indexOf("refuse") >= 0) throw new BadRequestError("Batch refused.");
    if (e.batch[i].body && e.batch[i].body["title"] === "bb") e.batch[i].body["title"] = "bb (batch hook)";
  }
  e.next();
});

// ---- the app and record API (B9 step 8) ----
// Each route works on the "rv" collection (every field type) or the "rvu" auth collection and answers a list of
// [label, value] pairs: what the setters stored and the getters give, as tests/hooks/host/Program.cs does in C#.
routerAdd("GET", "/x/rv/set", (e) => {
  const rec = new Record($app.findCollectionByNameOrId("rv"));
  const out = [];
  const put = (label, v) => out.push([label, v === undefined ? "undefined" : v]);
  rec.set("title", 12); put("title=12", rec.get("title"));
  rec.set("title", 1.5); put("title=1.5", rec.get("title"));
  rec.set("title", true); put("title=true", rec.get("title"));
  rec.set("title", null); put("title=null", rec.get("title"));
  rec.set("title", ["a", "b"]); put("title=list", rec.get("title"));
  rec.set("code:autogenerate", "x-"); put("code:autogenerate", [rec.getString("code").slice(0, 2), rec.getString("code").length]);
  rec.set("count", "12.5"); put("count=12.5", rec.get("count"));
  rec.set("count+", 2); put("count+2", rec.get("count"));
  rec.set("count-", "1"); put("count-1", rec.get("count"));
  put("getInt(count)", rec.getInt("count"));
  put("getFloat(count)", rec.getFloat("count"));
  put("getString(count)", rec.getString("count"));
  put("getBool(count)", rec.getBool("count"));
  rec.set("count", "abc"); put("count=abc", rec.get("count"));
  rec.set("count", true); put("count=true", rec.get("count"));
  rec.set("count", "-1e3"); put("count=-1e3", rec.get("count"));
  rec.set("flag", "t"); put("flag=t", rec.get("flag"));
  rec.set("flag", "yes"); put("flag=yes", rec.get("flag"));
  rec.set("flag", 2); put("flag=2", rec.get("flag"));
  put("getString(flag)", rec.getString("flag"));
  put("getInt(flag)", rec.getInt("flag"));
  rec.set("when", "2024-01-02 03:04:05.678Z"); put("when", rec.getString("when"));
  rec.set("when", "2024-01-02"); put("when=date only", rec.getString("when"));
  rec.set("when", 1700000000); put("when=unix", rec.getString("when"));
  rec.set("when", "2024-01-02T03:04:05+02:00"); put("when=offset", rec.getString("when"));
  rec.set("when", "2024-01-02T03:04:05.123456789Z"); put("when=nanos", rec.getString("when"));
  rec.set("when", "not a date"); put("when=bad", rec.getString("when"));
  put("getDateTime(empty)", rec.getDateTime("when").string());
  rec.set("when", "2024-05-06 07:08:09.123Z"); put("getDateTime", rec.getDateTime("when").string());
  put("getString(title) of a date", rec.getDateTime("title").string());
  rec.set("tags", "a"); put("tags=a", rec.get("tags"));
  rec.set("tags+", ["b", "a"]); put("tags+", rec.get("tags"));
  rec.set("+tags", "c"); put("+tags", rec.get("tags"));
  rec.set("tags-", "a"); put("tags-", rec.get("tags"));
  rec.set("tags", '["a","x"]'); put("tags=json text", rec.get("tags"));
  rec.set("tags", ""); put("tags=empty", rec.get("tags"));
  rec.set("tags", ["a", "", "a", 5]); put("tags=mixed list", rec.get("tags"));
  rec.set("one", ["a", "b"]); put("one=list", rec.get("one"));
  rec.set("one+", "c"); put("one+", rec.get("one"));
  rec.set("one-", "c"); put("one-", rec.get("one"));
  put("getStringSlice(one)", rec.getStringSlice("one"));
  rec.set("data", { a: [1, "x", true, null, 2.5] }); put("data=object", rec.getString("data"));
  rec.set("data", "abc"); put("data=abc", rec.getString("data"));
  rec.set("data", "123"); put("data=123", rec.getString("data"));
  rec.set("data", ""); put("data=empty", rec.getString("data"));
  rec.set("data", null); put("data=null", rec.getString("data"));
  rec.set("data", 1.5); put("data=1.5", rec.getString("data"));
  rec.set("data", 7); put("data=7", rec.getString("data"));
  rec.set("data", '{"b":1}'); put("data=json text", rec.getString("data"));
  rec.set("data", "<a&b>"); put("data=html text", rec.getString("data"));
  rec.set("data", ["<a&b>", "\u0001\t", "é"]); put("data=list", rec.getString("data"));
  rec.set("data", true); put("data=true", rec.getString("data"));
  put("getStringSlice(data)", rec.getStringSlice("data"));
  rec.set("data", '["p","q"]'); put("getStringSlice(data list)", rec.getStringSlice("data"));
  rec.set("loc", { lon: 1.5, lat: 2 }); put("loc=object", rec.getGeoPoint("loc"));
  rec.set("loc", '{"lon":3,"lat":"x"}'); put("loc=bad lat", rec.getGeoPoint("loc"));
  rec.set("loc", '{"lat":4}'); put("loc=lat only", rec.getGeoPoint("loc"));
  rec.set("loc", "nope"); put("loc=text", rec.getGeoPoint("loc"));
  rec.set("loc", null); put("loc=null", rec.getGeoPoint("loc"));
  rec.set("rel", ["r1", "r2", "r3"]); rec.set("rel-", ["r1", "r3"]); put("rel", rec.get("rel"));
  rec.set("note", 5); put("note=5", rec.get("note"));
  rec.set("site", 0.25); put("site=0.25", rec.get("site"));
  rec.set("mail", false); put("mail=false", rec.get("mail"));
  rec.set("extra", 5); put("extra (custom)", rec.get("extra"));
  put("getInt(extra)", rec.getInt("extra"));
  rec.set("extra2", "7.9"); put("getInt(extra2)", rec.getInt("extra2"));
  put("getFloat(extra2)", rec.getFloat("extra2"));
  put("expand", rec.get("expand"));
  put("missing", rec.get("nope"));
  put("getString(missing)", rec.getString("nope"));
  put("getStringSlice(title)", rec.getStringSlice("title"));
  rec.load({ title: "loaded", count: 3 }); put("load", [rec.get("title"), rec.get("count")]);
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("POST", "/x/rv/save", (e) => {
  const rec = new Record($app.findCollectionByNameOrId("rv"));
  rec.set("title", "saved");
  rec.set("docs", [$filesystem.fileFromBytes("hello one", "First File.txt")]);
  rec.set("docs+", $filesystem.fileFromBytes("hello two", "second.txt"));
  const out = [];
  out.push(["unsaved", rec.getUnsavedFiles("docs").map((f) => [f.name, f.originalName, f.size])]);
  out.push(["unsaved (with :unsaved)", rec.getUnsavedFiles("docs:unsaved").length]);
  out.push(["get docs before save", rec.get("docs").length]);
  out.push(["names before save", rec.getStringSlice("docs")]);
  $app.save(rec);
  const fresh = $app.findRecordById("rv", rec.id);
  out.push(["names after save", fresh.getStringSlice("docs")]);
  out.push(["unsaved after save", fresh.getUnsavedFiles("docs").length]);
  fresh.set("docs-", fresh.getStringSlice("docs")[0]);
  $app.save(fresh);
  out.push(["after remove", $app.findRecordById("rv", rec.id).getStringSlice("docs")]);
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("POST", "/x/rv/auth", (e) => {
  const rec = new Record($app.findCollectionByNameOrId("rvu"));
  const out = [];
  rec.setEmail("rv@example.test");
  rec.setPassword("secret123");
  out.push(["email", rec.email()]);
  out.push(["plain", rec.get("password")]);
  out.push(["hash prefix", rec.getString("password:hash").slice(0, 4)]);
  out.push(["validate right", rec.validatePassword("secret123")]);
  out.push(["validate wrong", rec.validatePassword("secret124")]);
  out.push(["verified", rec.verified()]);
  rec.setVerified(true);
  out.push(["verified after set", rec.verified()]);
  out.push(["emailVisibility", rec.emailVisibility()]);
  rec.setEmailVisibility(true);
  out.push(["emailVisibility after set", rec.emailVisibility()]);
  out.push(["isSuperuser", rec.isSuperuser()]);
  out.push(["tokenKey before save", rec.tokenKey().length]);
  $app.save(rec);
  const fresh = $app.findRecordById("rvu", rec.id);
  out.push(["tokenKey length", fresh.tokenKey().length]);
  out.push(["plain after load", fresh.get("password")]);
  out.push(["validate after load", fresh.validatePassword("secret123")]);
  const oldKey = fresh.tokenKey();
  fresh.refreshTokenKey();
  out.push(["refreshTokenKey changes it", fresh.tokenKey() !== oldKey && fresh.tokenKey().length === 50]);
  const pass = fresh.setRandomPassword();
  out.push(["random password length", pass.length]);
  out.push(["plain after random", fresh.get("password")]);
  out.push(["validate random", fresh.validatePassword(pass)]);
  out.push(["validate old after random", fresh.validatePassword("secret123")]);
  $app.save(fresh);
  out.push(["validate random after save", $app.findRecordById("rvu", rec.id).validatePassword(pass)]);
  fresh.setPassword("");
  out.push(["empty password clears the hash", fresh.getString("password:hash")]);
  out.push(["superuser", e.auth.isSuperuser()]);
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("GET", "/x/rv/find", (e) => {
  const out = [];
  const titles = (list) => list.map((r) => r.getString("title"));
  out.push(["filter, sort, params", titles($app.findRecordsByFilter("rv", "count > {:min} && title != {:t}", "-count", 10, 0, { min: 1, t: "c" }))]);
  out.push(["limit and offset", titles($app.findRecordsByFilter("rv", "count > 0", "title", 2, 1))]);
  out.push(["no limit", titles($app.findRecordsByFilter("rv", "count > 0", "title", 0, 0))]);
  out.push(["quotes in a param", titles($app.findRecordsByFilter("rv", "title = {:t}", "", 0, 0, { t: "it's \"q\"" }))]);
  out.push(["a list param is JSON", titles($app.findRecordsByFilter("rv", "title = {:t}", "", 0, 0, { t: ["a"] }))]);
  out.push(["a null param", titles($app.findRecordsByFilter("rv", "count > 0 && note = {:n}", "title", 0, 0, { n: null }))]);
  out.push(["a bool param", titles($app.findRecordsByFilter("rv", "flag = {:f}", "title", 0, 0, { f: true }))]);
  out.push(["an unused param", titles($app.findRecordsByFilter("rv", "title = 'a'", "", 0, 0, { other: 1 }))]);
  out.push(["sort by two", titles($app.findRecordsByFilter("rv", "count > 0", "-flag,title", 0, 0))]);
  out.push(["first", $app.findFirstRecordByFilter("rv", "count = {:c}", { c: 3 }).getString("title")]);
  const a = $app.findFirstRecordByData("rv", "title", "a");
  const b = $app.findFirstRecordByData("rv", "title", "b");
  out.push(["by data", [a.getInt("count"), b.getInt("count")]]);
  out.push(["by ids", titles($app.findRecordsByIds("rv", [b.id, a.id, "missing"])).sort()]);
  out.push(["by ids, none", $app.findRecordsByIds("rv", []).length]);
  out.push(["auth collections", $app.findAllCollections("auth").map((c) => c.name)]);
  out.push(["base and view collections", $app.findAllCollections("base", "view").map((c) => c.name)]);
  out.push(["all collections", $app.findAllCollections().length]);
  const octo = $app.findFirstRecordByFilter("members", "email = 'octo@members.test'");
  out.push(["external auths", $app.findAllExternalAuthsByRecord(octo).map((x) => [x.provider(), x.providerId()])]);
  out.push(["external auths, none", $app.findAllExternalAuthsByRecord($app.findAuthRecordByEmail("rvu", "rv@example.test")).length]);
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("GET", "/x/rv/errors", (e) => {
  const out = [];
  const msg = (label, fn) => {
    try {
      const v = fn();
      out.push([label, "ok", v === null || v === undefined ? null : "value"]);
    } catch (err) {
      out.push([label, "error", String(err)]);
    }
  };
  msg("bad filter", () => $app.findRecordsByFilter("rv", "title ~~ 1", "", 0, 0));
  msg("unknown field in filter", () => $app.findRecordsByFilter("rv", "nope = 1", "", 0, 0));
  msg("bad sort", () => $app.findRecordsByFilter("rv", "", "nope", 0, 0));
  msg("unknown collection", () => $app.findRecordsByFilter("nope", "", "", 0, 0));
  msg("first, no match", () => $app.findFirstRecordByFilter("rv", "title = 'zzz'"));
  msg("by data, unknown field", () => $app.findFirstRecordByData("rv", "nope", 1));
  msg("by data, no match", () => $app.findFirstRecordByData("rv", "title", "zzz"));
  msg("by id, no match", () => $app.findRecordById("rv", "zzz"));
  msg("db, missing param", () => $app.db().newQuery("SELECT {:x}").execute());
  msg("db, bad SQL", () => $app.db().newQuery("SELEC 1").execute());
  msg("db, taken id", () => $app.db().newQuery("INSERT INTO {{rv}} ([[id]]) SELECT [[id]] FROM {{rv}} LIMIT 1").execute());
  msg("db, unknown table", () => $app.db().newQuery("SELECT * FROM {{nope}}").one(new DynamicModel({ x: "" })));
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("GET", "/x/rv/db", (e) => {
  const out = [];
  const rows = arrayOf(new DynamicModel({ title: "", n: 0 }));
  $app.db().newQuery("SELECT [[title]], CAST([[rv.count]] AS INTEGER) AS n FROM {{rv}} WHERE [[count]] > {:min} AND [[title]] != {:skip} ORDER BY [[title]]")
    .bind({ min: 1 }).bind({ skip: "zzz" }).all(rows);
  out.push(["all", rows.map((r) => [r.title, r.n])]);
  const one = new DynamicModel({ total: 0 });
  $app.db().newQuery("SELECT COUNT(*) AS total FROM {{rv}} WHERE [[count]] > 0").one(one);
  out.push(["one", one.total]);
  const res = $app.db().newQuery("UPDATE {{rv}} SET [[note]] = {:n} WHERE [[title]] = {:t}").bind({ n: "via db", t: "b" }).execute();
  out.push(["execute", res.rowsAffected()]);
  out.push(["read back", $app.findFirstRecordByData("rv", "title", "b").getString("note")]);
  const bound = arrayOf(new DynamicModel({ x: "" }));
  $app.db().newQuery("SELECT {:a} AS x UNION ALL SELECT {:a}").bind({ a: "first" }).bind({ a: "second" }).all(bound);
  out.push(["bind again", bound.map((r) => r.x)]);
  const flags = arrayOf(new DynamicModel({ n: 0 }));
  $app.db().newQuery("SELECT {:t} AS n UNION ALL SELECT {:f}").bind({ t: true, f: false }).all(flags);
  out.push(["bools bind as numbers", flags.map((r) => r.n)]);
  e.json(200, out);
}, $apis.requireSuperuserAuth());

routerAdd("GET", "/x/rv/settings", (e) => {
  const s = $app.settings();
  const logger = $app.logger();
  logger.info("hooks-logger info", "a", 1, "b", "two", "c", true, "d", 1.5, "e", null);
  logger.with("w", "with", "a", "from with").info("hooks-logger with", "a", 1);
  logger.withGroup("g").info("hooks-logger group", "a", 1, "b", { x: "y" });
  logger.withGroup("g").with("h", 2).info("hooks-logger group and with", "a", 1);
  logger.error("hooks-logger error", "odd");
  logger.debug("hooks-logger debug (below logs.minLevel)", "a", 1);
  e.json(200, { appName: s.meta.appName, batch: s.batch.enabled, smtp: s.smtp.enabled, minLevel: s.logs.minLevel, maxDays: s.logs.maxDays });
}, $apis.requireSuperuserAuth());

routerAdd("POST", "/x/rv/mail", (e) => {
  const message = new MailerMessage({
    from: { address: "sender@example.test", name: "Sénder Name" },
    to: [{ address: "to1@example.test" }, { address: "to2@example.test", name: "To Two" }],
    cc: [{ address: "cc@example.test", name: "Cc, Person" }],
    bcc: [{ address: "bcc@example.test" }],
    subject: "Hooks mail ü",
    html: "<p>Hello <b>there</b></p>",
    headers: { "X-Hooks-Mail": "yes ü" },
  });
  message.attachments = { "a b.txt": $filesystem.fileFromBytes("attached text ".repeat(10), "x.txt").reader.open() };
  message.inlineAttachments = { "pic.gif": $filesystem.fileFromBytes("GIF89a1234", "y.gif").reader.open() };
  $app.newMailClient().send(message);
  e.json(200, { sent: true });
}, $apis.requireSuperuserAuth());
