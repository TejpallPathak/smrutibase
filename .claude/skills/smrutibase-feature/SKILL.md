---
name: smrutibase-feature
description: Add or change a PocketBase-compatible feature in SmrutiBase (an API endpoint, rule or filter syntax, setting, auth flow, admin UI page) so it behaves exactly like PocketBase. Use when working on any item in docs/TASKS.md section B, or when a compat test shows a difference.
---

# Add a PocketBase feature to SmrutiBase

The goal is identical behaviour for apps using the official PocketBase JS SDK. PocketBase itself is the specification: test against the real binary, not against assumptions.

## 1. Learn the exact behaviour from PocketBase

1. Read the feature in the PocketBase docs (https://pocketbase.io/docs/) and in the JS SDK (`tests/node_modules/pocketbase/dist/pocketbase.es.mjs`, the `*Service` classes).
   PocketBase's Go source for the pinned version is on Go's module proxy: `https://proxy.golang.org/ganigeorgiev.com/pocketbase/pocketbase/@v/v<version>.zip` (check it against sum.golang.org). The GitHub repository was archived at v0.40.6. Its `*_test.go` files list the expected responses. Use the source as a guide; the probe against the pinned binary decides.
2. Capture the real responses with a probe script, like `tests/probe/settings-probe.mjs`:

   ```js
   import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
   import { startServer } from '../lib/servers.mjs';
   const srv = await startServer('pb');   // or 'sb'
   try {
     const pb = new PocketBase(srv.url);
     await pb.collection('_superusers').authWithPassword(srv.email, srv.password);
     // call the feature; print JSON.stringify(result or e.response, null, 2)
   } finally { await srv.stop(); }
   ```

   Probe the success path, every validation error, a guest, a normal user and a superuser. Error shapes, status codes, messages and field order all matter.
3. For a wide feature, write a probe that prints one line per case (`tests/probe/rules-probe.mjs`, `views-probe.mjs`), save PocketBase's output once, and diff SmrutiBase's after each change. Objects that PocketBase picks with `?fields=` come out in Go's random key order; that is the one difference to ignore.
4. Probe the edges too: `null`, wrong types, duplicate keys, empty and form bodies, very large numbers, odd but valid inputs. `tests/probe/settings-edge-probe.mjs` is the example: it prints one line per case, so running it with `pb` and `sb` and diffing the two outputs shows every difference at once.
5. When the feature calls an outside service, run a fake of it in the test and log every request both servers send: `tests/lib/s3.mjs` (S3), `tests/lib/smtp.mjs` (SMTP: read a token from an email with `mailToken`) and `tests/lib/oauth2.mjs` (OAuth2/OpenID providers) are the examples. Make every value in the output deterministic (number tokens instead of random ones) or mask it in the probe (`oauth2-probe.mjs` masks random codes, the SDK's `state` and the server port; `mail-probe.mjs` masks tokens, codes and MIME boundaries at the same length, and lets a mask run across quoted-printable soft line breaks `=\r\n`, which can fall inside a token), so a byte-for-byte diff stays clean. `PROBE_SERVER_LOG=1` on `oauth2-probe.mjs` prints the server's own output, which shows the stack of a 400 "Something went wrong".

## 2. Write the tests first

The probe from step 1 stays in `tests/probe/` as the feature's test: `node tests/probe/run.mjs --only=<name>` compares both servers, and it runs with every pull request from then on. For a port of a Go function that PocketBase tests with a table, add that table to the unit tests too (`tools/gen-go-tests.mjs`, `tests/unit/PocketBase/`).

Add steps to `tests/compat/compat.mjs` that use the SDK. Each runs against both servers and is compared field by field. Run `node tests/compat/compat.mjs`: the new steps must fail on SmrutiBase before you build the feature.

## 3. Implement in `src/SmrutiBase`

Follow the existing patterns:

| Need | Use |
|---|---|
| Route | A new `Api/<Feature>Api.cs` with `internal static void Map(RouterGroup api, AppState s)`, called from `App.NewRouter`: `var g = api.Group("/thing"); g.Get("", e => List(e.HttpContext, s))`. Paths are Go ServeMux patterns (`{id}`, `{path...}`, `{$}`), read with `e.PathValue("id")`. Bind PocketBase's middlewares exactly as its route does (`.Bind(Apis.RequireAuth())`, `Apis.RequireSuperuserAuth()`, `Apis.BodyLimit(n)`, `Apis.SkipSuccessActivityLog()`): their ids and priorities are PocketBase's |
| Superuser only | `.Bind(Apis.RequireSuperuserAuth())` on the route or group, as PocketBase binds it; `Req.RequireSuperuser(ctx)` inside a handler only where PocketBase checks there |
| Request hook (PocketBase's `On*Request`) | A `Hook<TEvent>` in `SmrutiApp.RequestHooks.cs` with a public `Tagged`/plain accessor, triggered from the handler after the same checks PocketBase makes before `e.App.On...Request().Trigger`, with the default action as the finalizer. Add the step to `tests/hooks/` (both the `pb_hooks` file and the C# host) |
| JSON out | `Respond.Json(ctx, status, w => { ... })` with `Utf8JsonWriter`. **No reflection serialization**, because of Native AOT |
| JSON in | PocketBase's `BindBody`, read once per request. For a form struct, describe PocketBase's Go form type as a `GoShape` with Go's type name (`GoShape.Struct("apis.myForm", ("name", GoShape.String), ("count", GoShape.Int64))`; nested structs, slices, maps and `Custom` for a type with its own UnmarshalJSON), then `using var payload = await RecordsApi.BindFormAsync(ctx, Form)` and read fields with `payload.String("name")`/`payload.Int("count")` (Go's rules: a repeated form key gives its first value, an int form value goes through `strconv.ParseInt`). A wrong-typed member answers 400 with the route's load message and Go's error text in the log details. Pass the route's message as `loadError`, and `wrapApiErrors: true` where PocketBase also wraps an unsupported Content-Type in it. For a map destination (records, `@request.body`): `Payload.ReadAsync(ctx)` and `BindMap()`. Probe PocketBase's answer and its request log entry (`tests/probe/body-probe.mjs`, `request-log-probe.mjs`) |
| Answer, then fail | PocketBase's handlers that write 204 (or a dummy 200) against email enumeration and then return an error: `RequestEvent.WriteStatus(ctx, 204)` then `throw new AnsweredException(goErrorText)`. The client gets the answer, the request log gets the error. Never set `ctx.Response.StatusCode` directly: the request log reads the written status, and a status set that way logs as 0 |
| Errors | `throw new ApiException(status, message, fields)` / `ApiException.BadRequest/NotFound/Forbidden/Unauthorized`. PocketBase's error JSON is written for you. Nested errors (`{"meta":{"appName":{...}}}`, list items as `"0"`): build an `ErrorTree` and pass it as `tree:` |
| Input checks | `Validators.IsUrl/IsEmail/IsHost/IsIpOrSubnet` and `CronSchedule.TryParse`: ported from PocketBase's Go validators. Don't use `Uri`, `MailAddress` or `IPAddress.TryParse` for PocketBase-facing validation |
| Client IP | `s.Settings.RealIp(ctx)` (honours `trustedProxy`), never `RemoteIpAddress` directly |
| Saving or deleting a record | The model layer, as PocketBase's `app.Save`: `var rec = stored.Clone()` (or `Rec.New(c)`), `rec.Set(...)`, `rec.SetPassword(field, plain)`, then `await s.App.SaveAsync(rec)` (`SaveNoValidateAsync`, `DeleteAsync`; several in one transaction: `s.App.RunInTransactionAsync`). It validates, sets ids, autodates and hashes, stores uploads, refreshes the tokenKey, cascades deletes and sends realtime events. A failed check throws `ValidationException`; a request handler answers with `throw RecordsApi.SaveError("Failed to ...", ex)` (PocketBase's `firstApiError`). Never write records with `s.Records.*Async` or raw SQL |
| Saving or deleting a collection, saving the settings | Also the model layer: `await s.App.SaveAsync(collection)` / `DeleteAsync(collection)` (defaults, PocketBase's validator in `Core/CollectionValidation.cs`, the table and dependent views, the cache reload), and `s.Settings.UpdateAsync(patch, s.App.SaveAsync)` or `s.App.SaveAsync(settings)` (a saved copy is reloaded through `OnSettingsReload`). Never write `_collections` or `_params` with SQL (the one exception is a data-format upgrade, such as `CollectionStore.SaveConverted` for auth options stored before B6) |
| Behaviour around a record, collection or settings write (what PocketBase does in a hook) | A hook handler in `SmrutiApp.RecordHooks.cs`, `SmrutiApp.CollectionHooks.cs` or `SmrutiApp.Settings.cs` with PocketBase's id and priority (`-99` before developer handlers, `99` after; an after-success handler for side effects, which waits for the transaction). Check the order with `tests/probe/hook-order-probe.mjs` (add a step there) |
| Other database writes (logs, request data) | `await s.Data.WriteAsync((c, tx) => ...)`: one writer, never open your own write connection. Inside a transaction (`Db.TransactionAsync`) it joins it. Side effects of such writes: `s.Data.AfterCommit(...)`/`AfterCommitAsync`/`OnRollback`, which wait for the transaction. Never start parallel database work inside one |
| Sign-in flows | Answer through `RecordsApi.AuthResponse` with their method (`"password"`, `"otp"`, `"oauth2"`; `""` for impersonate and refresh), which runs MFA and sign-in origins |
| Database reads | `using var r = s.Data.Read();` then `Db.Command(r.Connection, null, sql)` |
| Logs and request data | `s.Aux` (`auxiliary.db`), as PocketBase does |
| Settings | Read `s.Settings.Current` (from `Core/Settings.cs`). Something that must follow a settings change binds `OnSettingsReload` (as the log clean-up and the rate-limiter reset do), not the settings API |
| A rule or filter on records | `RequestInfo.From(ctx, body)` (PocketBase's `core.RequestInfo`), a `RecordResolver` over a `SqlQuery`, then `FilterBuilder.BuildExpr(rule, resolver)` and `resolver.UpdateQuery(query)`. For one stored record: `s.Records.CanAccess(rec, rule, scope, s.Collections)`. Validate a rule with an empty `new RequestInfo()`, as PocketBase does |
| `filter`/`sort` on a system table (logs, collections) | `SimpleFieldResolver(p, allowedFields)` with `FilterBuilder.ApplyListQuery(...)`; a `FilterException` or `SqliteException` becomes a plain 400 |
| Behaviour PocketBase has in Go | Port the Go function step by step (as `RecordResolver.cs` and `Views.cs` do), keeping its order of checks, its error texts and Go's number formatting (`GoFloat`) |
| Crypto | `Crypto.cs` only, never `HMACSHA256`, `SHA256` or `RandomNumberGenerator`: the Linux build must not need OpenSSL |

## 4. Admin UI (if the feature has a page in PocketBase)

- Angular standalone components live in `src/admin-ui/src/app/`; add a route in `routes.ts`.
- Use `pb.ts` (the SDK client).
- Dialogs are native `<dialog>` elements opened with `showModal()`. Something that can't be undone for many records asks for the name with `sb-confirm-name` (`confirm-name.ts`). A field type's new option is one line in `field-options.ts`. Put a large form or dialog in `@defer (on immediate)` inside its `@if`, so the page that opens it stays small (`records.ts`).
- When a call's parameters, answers or errors change, change what the API preview says about it: `src/admin-ui/src/app/api-docs.ts`, plain data that `tests/probe/api-preview-probe.mjs` runs and compares.
- Check a new page at a phone's width too (390 px, with a larger font): no part of it may be wider than the screen. Add it to the step "on a phone" of `tests/admin/admin.mjs`. In a grid, write `minmax(0, 1fr)`, not `1fr`.
- Open a page in a test with `visit(path)`, not with `page.goto` on a page that is just starting.
- Add a step to `tests/admin/admin.mjs` that does the action in the UI and checks the result through the API.
- After a click that adds an element (a field row, a table row), wait for it before using `.last()` or `.nth()`: the UI renders a moment later, and `.last()` would still find the old element.
- An input with a bound `[name]` and `ngModel` has no `name` attribute in the DOM (the binding goes to `ngModel`), so a test can't find it with `input[name=...]`. Give it `[attr.aria-label]` and find it by that.
- An expected 400 shows up as a browser console error. Filter it out in the test right after the step, as the settings and auth options steps do.

## 5. Verify, then document

1. Run `node tools/check.mjs --pr`: it must end with "Ready for a pull request" (see the `smrutibase-test` skill).
2. Update the docs:
   - `docs/RESULTS.md` §8 (the feature row) and §2 (new compat counts)
   - `docs/TASKS.md`: mark the item done, or describe what is left
   - the expected compat line in `CLAUDE.md` §4, `docs/TESTING.md` and the `smrutibase-test` skill
3. Update the skill for app builders, `skills/smrutibase/` (D27), when an app builder would notice the change:
   - a new command, flag or default: `references/commands.md`
   - a hook, a `$` member, or something on its "missing or different" list: `references/hooks.md`
   - collections, rules, files, realtime or sign-in: `references/rules-and-data.md`
   - settings, backups, updates or running behind a proxy: `references/deploy.md`
   - the C# API that the sample shows: `references/csharp.md`
   - a mistake people make: the table "When something is wrong" in `SKILL.md`

   Keep it short: it is for people who use the feature, not a list of everything. Give an example a file name in its code block, check it in `tests/skill/skill.mjs`, and run that.
4. Don't commit. Say which files changed and which checks only run in CI.
