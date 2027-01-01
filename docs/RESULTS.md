# SmrutiBase (.NET 11) vs PocketBase 0.44.0: measured results

SmrutiBase is an open-source alternative to PocketBase, built with .NET 11 and C#. This report compares the two.

December 2026. Every number here was measured, with the scripts in this repo, against PocketBase (the official binary, sha256-verified) and SmrutiBase, the .NET 11 Native AOT server in `src/SmrutiBase`. The reference is PocketBase 0.44.0 since 2027-01-01. Before that it was 0.43.3 from 2026-12-22, 0.43.1, and 0.43.0 until 2026-12-15, so older tables, the ones of speed and memory among them, compare with those versions. Between 0.43.0 and 0.43.3, PocketBase changed who may expand a hidden relation, a file security fix, one daily job and the Go libraries it is built with; 0.44.0 brought what TASKS B100 and B101 list. How to re-run each measurement is at the end.

**Development PC:** Windows 11, 28 logical CPUs, x64, on mains power; every speed number that matters comes from it. **CI:** GitHub-hosted runners (see section 7). The latest results for every system are from the public [run of 2026-12-24](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868). Older CI results were measured before this repository was public, so those runs can't be opened. Anyone can start the matrix again in a fork (section 9).

## 1. Summary

| Question | Answer |
|---|---|
| Does the .NET version behave like PocketBase for an app using the official JS SDK? | Yes, for everything built so far. All 493 SDK steps give identical responses and status codes (Windows x64, against PocketBase 0.44.0), emails included. The 186 steps of the custom routes and hooks suite match PocketBase running the same scenario as a `pb_hooks` file, and the migrations suite matches in all its 42, 42 and 21 steps. The `smrutibase` program runs the same `pb_hooks` JavaScript files as PocketBase in 197 of 198 steps, with 1 known difference (section 2). The missing features are in section 8. |
| Is it faster? | On 11 of the 13 measured request paths, yes: 1.3x to 28x (medians of 5 interleaved rounds, 2026-12-23), with 1.9–7.1x less CPU per request. Creates and updates are 3.8x faster. The bare health check is about the same, and bcrypt sign-in is slower (1.22x). Realtime uses 4.7x less CPU, with a median delivery 1.1x to 1.4x faster. With the same JavaScript hooks on both servers (2026-12-13), JS routes run 1.15x to 1.61x faster with 1.8–2.6x less CPU, and a record view with a no-op JS hook 1.99x faster (section 3.1). |
| Memory? | Idle working set is a little higher (31.0 vs 24.4 MB), idle private bytes 2.1x lower (27.0 vs 56.5 MB). Under load PocketBase peaked at 3,265 MB, the .NET server at 262 MB (2026-12-23). |
| Binary size? | Windows x64: one file of 29.1 MB (30,545,408 bytes, 2026-12-24) with the admin UI, the JavaScript engine and SQLite inside. PocketBase 0.43: one file of 34.1 MB. Linux builds are one file too; on macOS the SQLite library (1.5–2 MB) lies beside the program. |
| Admin UI? | Built (Angular, compiled and embedded). Every step of the walk-through passes, each checked against the API. It loads faster than PocketBase's and sends about 6x fewer bytes. It has fewer features (see section 8). |
| Works with HTML, Angular, React, Vue, Svelte? | Yes. 5 frameworks, each same-origin and cross-origin (CORS), make 10 runs of 16 steps per server. .NET passes 10 of 10 on every OS tested. PocketBase passes 10 of 10 on Linux and macOS but 9 of 10 on Windows, because of a PocketBase-on-Windows quirk (section 5). |
| A better embedded database than SQLite? | See section 6. Short answer: stay on SQLite. Turso (the Rust rewrite of SQLite) is the only real multi-writer option, and is worth tracking. |
| Every OS and CPU? | Yes, with two limits (section 7). All 6 OS/CPU targets (Linux, macOS and Windows, each on x64 and ARM64) gave 487 of 487 identical SDK responses on 2026-12-24, and pass the JavaScript hooks suite (1 known difference), the frontends and the admin UI wherever a browser exists (section 7.1). The Linux build made in AlmaLinux 8, with SQLite linked in, runs on every glibc distro tested: Ubuntu 20.04–24.04, Debian 11–13, RHEL 8–10 family, Fedora, Amazon Linux 2023 and openSUSE 15.6. The musl build runs on Alpine. PocketBase runs on all of these too. The limits: .NET 11 needs an x86-64-v2 CPU (Intel from 2008, AMD from 2011), where PocketBase also runs on older ones; and SQLite 3.54 and later are slower on Windows (3.55.0: 5% fewer creates, §7.2), so Windows stays on SQLite 3.53.4, linked into one file since A2. |

## 2. API compatibility (official PocketBase JS SDK)

`tests/compat/compat.mjs` runs the same 493 steps through the official `pocketbase` JS SDK against both servers, then compares the JSON responses after normalising ids, dates, tokens and file names. The steps cover:

- auth: sign-up (a password too short, and one of 72 characters, over the password field's limit), sign-in, auth refresh and impersonation
- auth collection options: creating an auth collection with options, option validation (lengths, ranges, an identity field without a UNIQUE index, a wrong type), merging on update, the system rule of `_superusers`, `listAuthMethods()`, sign-in by any identity field (case-insensitive with `COLLATE NOCASE`) or a chosen `identityField`, `authRule` refusing the unverified, token lifetimes for auth, file and impersonate tokens, refresh keeping an impersonate token, `manageRule` (emails shown to managers; `verified`, email and password changes allowed only for them), password sign-in switched off, and an `authRule` change signing everyone out
- one-time passwords, MFA and the auth-support collections: `requestOTP()` (known and unknown email, errors), `authWithOTP()` (wrong password, single use, the verified upgrade when the OTP was sent to the record's email), MFA (the 401 with `mfaId`, the same method twice, finishing with an OTP, a used-up session, impersonate skipping it), `listExternalAuths()` and `unlinkExternalAuth()`, sign-in origins and their owner-only rules
- OAuth2, each server against its own fake provider (`tests/lib/oauth2.mjs`): providers on an auth collection (and a new one without a secret refused), `listAuthMethods()` with PKCE values and auth URLs, `authWithOAuth2Code()` signing up and signing in again, the linked external auth, a provider refusing the code, a provider that isn't set up, and the SDK's popup flow `authWithOAuth2()` over realtime and `/api/oauth2-redirect`
- Apple's client secret (`settings.generateAppleClientSecret()`): refused for a user, the validation errors, an RSA key refused with Go's message, and a signed secret (header and claims compared, the ES256 signature verified with the key's public half)
- rules: owner-only, null (superuser-only) and `@request.body` locks
- filters: operators, `:each`, `:length`, `:lower`, JSON paths and relation paths
- filter and rule parity: `@collection.*` joins, `_via_` back-relations (filter and `expand`), multi-relation any-of and all-of, `strftime()`, `geoDistance()`, `:changed` and body modifiers in rules, the 403 for `@collection`/`@request` in a user's filter or sort, realtime subscriptions with `filter` and `fields`
- `geoPoint` fields: stored value, paths in filters and sort, range errors
- view collections: fields inferred from the query, list and view with rules, writes refused, query errors, files served through a view, deleting a collection a view or relation still uses
- sort, paging, `skipTotal`, `expand`, `fields` and `:excerpt`; since PocketBase 0.43.1, a hidden relation field and a back-relation whose field is hidden, which only superusers may expand
- files: upload names, MIME checks, serving (Range, 304), thumbnails and protected files with file tokens
- S3 storage, each server against its own fake S3 (`tests/lib/s3.mjs`, signatures checked): `POST /api/settings/test/s3` and its errors, record files (one multipart upload), serving, thumbs, replaced and deleted files leaving the bucket, S3 down, backups on S3, and the bucket's contents after each step
- validation errors, unique indexes, number `+`/`-` modifiers
- realtime: subscribe, create, update and delete events
- logs: list, view, stats and filter
- backups: create (names and their errors), list order, file tokens, download (headers, token rules), upload (MIME check, name clash), delete and restore
- crons (B9 step 7): the job list as a guest, a user and a superuser, with `?fields=`, and running a job as a user, an unknown job and a system job
- batch API: off by default, validation errors, non-API errors at the first and a later item, create/upsert/update/delete with `fields` and `expand`, rollback of every item on a failure or a timeout, rules with the caller's auth, `@request.context` and per-item headers, files, realtime events only after the commit, the body limit
- collection CRUD, and the collections list with `filter` and `sort`
- emails, each server through its own fake SMTP server (`tests/lib/smtp.mjs`), with the tokens read from the emails: SMTP settings, `settings.testEmail()` (sent, unknown template, bad address and collection, guest, the SMTP server refusing the recipient), `requestVerification()` and `confirmVerification()`, `requestPasswordReset()` and `confirmPasswordReset()`, `requestEmailChange()` and `confirmEmailChange()` (unknown and invalid emails, the 2-minute resend guard, bad and used tokens, a token of another type, mismatched or short passwords, password sign-in off, a guest, a taken email, a wrong password, the old session ending), and `requestOTP()` sending the code (`sentTo` set, then MFA asks for a second factor); the OTP attempt limit (5 per record and IP in 180 s) and its reset on a settings save
- settings: read and update, every validation error, secrets never returned, PocketBase's merge rules (`null`, arrays), effects on request logs (IP, auth id, trusted proxy headers, `maxDays` 0), and the superuser IP allow-list
- the model layer (B9 step 3): deleting a record cascades to single and multi relations with `cascadeDelete` (a multi relation only when its last id goes), removes its id from other relations, and is refused while a required relation still points at it; new superusers are always verified; the only superuser can't be deleted; an auth record's id must be unique across auth collections; autodates are still empty when a create rule runs
- collections on the model layer (B9 step 4): an empty `type` makes a base collection, and a new collection with an id that is already taken is refused (and the other collection is left unchanged)
- request bodies as PocketBase's `BindBody` reads them (B9 step 5): an unreadable body, a JSON array, text after the JSON value (ignored), a repeated name, an unsupported Content-Type, form values typed for rules and joined by the query string, a JSON string that isn't a number for a rule, the body read before a null rule's 403, sign-in names matched case-insensitively (and two names for one field refused), and the messages of the settings, collections, batch, realtime and backups routes
- `?fields=` on every JSON answer (B9 step 5 part 2): health, logs, collections, settings and backups, a repeated `fields` key (its first value counts)
- hidden fields (B9 step 5 part 2): a user's create and update drop hidden values and their modifiers, a superuser's keep them
- rate limits and the collections import (B10): rules by path, method, collection tag and audience, the 429 answer, the limiters reset by a settings save; imports that create, change and delete collections and fields, their failures with PocketBase's indented error text, an export imported back with `deleteMissing`
- record field checks (B12): URL and email values and domain lists, the text field's default limit, the editor's and JSON field's sizes, a date field's `min` and `max`, a custom id pattern's checks
- collection editing (B13): fields renamed and removed with the data kept, refused changes (system fields, types, ids), a collection rename that its views follow, duplicate field names, every field type's settings checks, index checks, and text patterns read as Go regular expressions (syntax errors, code points, ASCII classes, `$` at the end only, case folding, Unicode classes)
- collection names in another letter case (B21): the collection, its records, an `@collection` filter, a `_via_` expand, auth methods and a rename, each reached through a name such as `CCASE` for `ccase`
- field setters on the request path (B9 step 8): body values go through PocketBase's field setters, shortest key first (as its `ReplaceModifiers` sorts them), so a value a setter can't read becomes the field's zero value ("not a date" leaves a date empty, an object leaves a text empty), a plain value is set before its `+`/`-` modifiers, and a number that isn't finite is refused

| Result | Count |
|---|---|
| Identical response | 493 / 493 |
| Known gap | 0 |
| Same HTTP status code | 493 / 493 |

Measured on Windows 11 x64 (28 logical CPUs) on 2027-01-01, against PocketBase 0.44.0 and its SDK 0.30.0, both servers with encrypted settings (`--encryptionEnv`, B11). CI on Linux x64 runs the same suite on every pull request. New steps are written before the feature, so each of them failed on the build before it. The per-OS results in section 7.1 come from smaller, earlier versions of the suite.

`tests/hooks/hooks.mjs` (B9 step 5) runs one scenario of custom routes, middlewares and hooks on both servers: PocketBase loads it as a `pb_hooks` file, SmrutiBase runs it as a C# program on the library (`tests/hooks/host`). Its steps cover Go's route patterns and the subtree redirect, middleware order and priorities, the auth middlewares, request bodies (forms, multipart with `@jsonPayload`, the query string), errors, the request hooks of records, auth (password, OAuth2, OTP, refresh, the email flows), collections, settings, files, realtime and batch, `OnRecordEnrich` (hidden and shown fields, custom data, refusals, expanded relations, realtime and the auth answer), `OnBootstrap`, cron jobs (step 7), the App and record API a program calls (step 8: record setters and getters on every field type, files, auth helpers, finders and their errors, `DB()` queries, settings, the logger, a mail with Cc, Bcc, a header and attachments) and the request log (level, status, error and details): **186 / 186 identical**, same status codes (Windows x64, 2026-12-24). Its last step stops the server with SIGTERM and reads what `OnTerminate` and `OnBootstrapClear` wrote; it is skipped on Windows, where `tests/probe/terminate-probe.mjs` covers Ctrl+C and Ctrl+Break.

`tests/https/https.mjs` (B52, 2026-12-26) checks automatic HTTPS against Pebble, Let's Encrypt's own test server: 57 checks on Windows x64, all passed. One of them runs PocketBase and SmrutiBase with the same authority and the same visitors and compares 60 lines: what is printed, what is asked of the authority, 12 kinds of TLS visitors, 19 plain HTTP requests, 4 https ones, what a JavaScript hook sees over HTTP/1.1 and HTTP/2, and what is stored. All 60 are identical. Then each server starts with the other's certificate folder and serves its certificate without a word to the authority. The [run with every target](https://github.com/TejpallPathak/smrutibase/actions/runs/51921493942) of the same day passed it on Linux (x64 and ARM64), macOS ARM64 and Windows ARM64 too, and in the Linux images with and without OpenSSL 3. On GitHub's Intel Mac 8 of 41 checks failed: macOS's key store needed 6 to 13 seconds for each certificate there, with six parts asking at once, and refused one ("An internal error has occurred"). The server now asks it again, and the suite runs its parts one after the other on Intel Macs: 57 of 58 checks passed in the [second run](https://github.com/TejpallPathak/smrutibase/actions/runs/51932073664), and the last one failed on the test's own time limit, which is longer now. All 58 passed there in the [third run](https://github.com/TejpallPathak/smrutibase/actions/runs/51938983589). Releases have no Intel Mac program (D18).

`tests/jshooks/jshooks.mjs` (B9 phase 2 step 2) starts both servers with the same `pb_hooks` folder (`tests/jshooks/hooks/`: `main.pb.js`, `require.pb.js` and the modules in `lib/`) and compares, step by step, the status, chosen headers and body, and what each server printed. Its 151 scenario steps cover the answers (`e.json` with Go's number formats, `?fields=` and the values JSON can't hold, `e.string`, `e.html`, `e.blob`, `e.noContent`, `e.redirect`), thrown errors and their request logs (API errors with data, plain errors, strings, Go errors, a Go panic answered by `pbPanicRecover`), middlewares and `$apis`, hooks with tags, promises, cron jobs with the crons API, `require` (files, JSON, folders, `node_modules`, cycles, broken modules, also caught in JS), `console` and the executors pool under 5 requests at once; since step 3 the JS API (`$app`, records, collections and fields, settings, the request and every event's fields), and since step 4 `$security`, `$app.db()` and `$dbx` (with a builder's `model()` and `queryBuilder()`), and `MailerMessage`, `$app.newMailClient()` and `$mails`, with the errors a mailer hook throws back to the script, and `$http.send` and `FormData`, sent back to the server itself, and since part 5 `$filesystem` on the app's storage (uploads, readers, attributes, a file uploaded again, copies, lists, deletes), file values, `toString`, `toBytes` and `readerToString`, and `e.findUploadedFiles` stored and read back, and since then `$os`, `$template`, the request helpers, the rest of `$app`, `Buffer`, hooks bound on `$app` and `$apis.gzip`, and since 2026-12-24 lists and store objects changed in place, error classes after a transaction, a hook on a query, XML bodies, routes added in `onServe` and the OAuth2 `providerClient`, and what `Object.keys`, a spread, a destructured method and `for...in` give for a record, `$app` and an event; then 23 load cases, each with `--hooksWatch` on and off (load errors, Go panics, file patterns, JS migration files, a hooks folder given in lower case or by its 8.3 short name on Windows), and the watcher (a restart on Linux and macOS, a message on Windows): **197 / 198 identical, 1 known difference** (Windows x64, 2026-12-24; elsewhere 194 rows, without the Windows-only load cases). Each engine's own error message is masked, its position kept. The known difference is a second answer in one request: Go buffers a small answer and appends the second, SmrutiBase sends the first with its length. By design: hooks files load in name order (PocketBase's Go map order is random), and a failed `e.json` sends none of the JSON (PocketBase may send the start of it, depending on its encoder pool; the suite's cases fail within the first 8 bytes, which it never sends). The suite's routes close every file reader they open: PocketBase prints "A blob.Reader reading from ... was never closed" to stderr when Go's garbage collector finds an open one, at a moment of its own, and SmrutiBase prints nothing (found on the first run of the uploads step, 2026-12-20).

`tests/fuzz/fuzz.mjs` (T8) makes random requests from a seed and sends each one to both servers: since 2026-12-30 26 areas with their own servers, about 22,500 requests, command lines and expressions in one to two minutes on Windows x64. Seed 1, which every pull request runs, has no difference. The five areas that came last found B86 to B88 in 0.2.4. Of twelve other seeds, one showed a mistake (an OAuth2 avatar that is no address), which is corrected. Six more on 2026-12-31 (about 135,000 requests) found B91, which is corrected too; two harmless differences stay, both after a hook left a record or a collection changed and unsaved. `tests/fuzz/storm.mjs` runs 24 clients for 25 seconds on SmrutiBase alone (some thousand requests) and then finds every record, file, counted number and the money of all accounts as it should be; with release 0.2.2, files without a record were left in three of four runs.

`tests/migrations/migrations.mjs` (B9 step 6) runs the `migrate` command and `serve` on both servers with the same migrations: PocketBase loads them as `pb_migrations/*.js`, SmrutiBase runs `tests/migrations/host`, a C# program on the library whose `migrations/*.cs` do the same. Its 42 steps compare the exit code, the output and the database (the app's `_migrations` rows, the collections and records the migrations made) after `migrate` with no argument, `up`, `down` with each prompt answer and 13 odd counts, `history-sync`, an unknown subcommand, failing migrations in `up` (all pending ones are rolled back together) and in `down`, `serve` with a failing and with a pending migration, `migrate create` and `migrate --help`: **42 / 42 identical** (Windows x64, 2026-12-24), and the same with the `.js` files on the published `smrutibase` program. A third part compares `--automigrate`, `migrate collections` and `types.d.ts`: **21 / 21 identical**. By design SmrutiBase has no rows for PocketBase's 8 built-in `.go` migrations (its own schema is made when the data folder opens), and `create` writes a `.cs` template.

The probes in `tests/probe/` compare more cases than the suites, one line per case, against the real PocketBase. Their outputs are identical apart from the order of keys when `?fields=` is used (PocketBase writes picked objects in Go's random map order) and the known gaps a row names:

| Probe | Cases | What it covers |
|---|---|---|
| `hook-order-probe.mjs` | 318 lines | the hooks (all 26 `onModel*`/`onRecord*`, the 13 `onCollection*`, `onSettingsReload`, `onBackupCreate`, `onMailerSend` and the 5 `onMailerRecord*Send`) that 38 API calls fire, in order. Records: creates, updates and deletes that pass and fail validation, a batch rolled back by its third item and one that commits, a delete that cascades to one record and unsets another, a delete refused by a required reference, sign-up, a first sign-in (its sign-in origin), a password change (removing the origins), deleting a user (and its origins), deleting the only superuser. Collections: creates and updates that pass and fail validation, a view, a change that makes the view be saved again, deletes refused by a view and by the system flag, deleting an auth collection (and its sign-in origins). Settings saves, two backups (with the default exclude list) and the five auth emails (with their meta keys). PocketBase runs a generated `pb_hooks` file; SmrutiBase runs `tests/hookorder`, a program on the library binding the same hooks. Identical |
| `rules-probe.mjs` | about 200 | filter syntax and errors, every rule kind, `@collection`, `_via_`, `:changed`, `@request.*`, realtime with options |
| `geopoint-probe.mjs` | 45 | accepted inputs, stored value, validation, filters, multipart, rules on `@request.body` |
| `fields-probe.mjs` | 137 | `?fields=` (B38) in every kind of answer (records, lists, sign-in, realtime, collections, settings, logs, a batch): nested paths, also inside JSON and geoPoint fields, `*`, `:excerpt` of HTML and long texts, the expressions it refuses |
| `auth-options-probe.mjs` | about 210 | auth collection JSON and defaults, every option check and its order, merging (`null`, arrays, OAuth2 providers by name), secrets hidden, `_superusers` rules and forced settings, `authRule` changes renewing the token secret, `auth-methods` (with `?fields=`), identity fields, `authRule` variants, token lifetimes, impersonate durations, `manageRule` and email visibility (lists, expand), and the superuser CLI's messages and exit codes. Token lifetimes are rounded to 5 s, so a slow run can show one line 5 s apart |
| `otp-mfa-probe.mjs` | 108 | the 4 system collections (JSON, rules, list order, locked name and rules), their records API and checks, `request-otp` and `auth-with-otp` (every error, the attempt limit, the verified upgrade), MFA (rules on the record and on `@request.body`, expiry, `mfaId` in body or query), clean-ups on password, tokenKey, verified, record and collection changes, sign-in origins, `superuser otp`. Identical |
| `oauth2-probe.mjs` | 1,025 lines | every one of the 32 providers against a fake provider (`tests/lib/oauth2.mjs`): auth URLs, the token request (credentials in the header, then in the form), token answers (JSON, form, text, errors, expiry), each provider's user mapping and its odd cases (unverified or missing emails, extra calls, id_token claims for Microsoft, OIDC and Apple), id_token signatures (RS256/384/512, PS256, EdDSA, wrong keys, issuers, audience, expiry, leeway), provider settings (`extra` merging), `auth-with-oauth2` (sign-up, linking, `createData`, mapped fields, avatar download refused for local addresses, rules, MFA, a signed-in user linking an identity), `/api/oauth2-redirect` (GET, POST, HEAD, every page, the `@oauth2` realtime message, the IP confirmation) and the SDK's popup flow. Byte-identical; random codes, the SDK's `state` and the server port are masked, and JSON errors are compared decoded |
| `apple-secret-probe.mjs` | 65 | `POST /api/settings/apple/generate-client-secret`: guest, user and GET; JSON, form and multipart bodies with PocketBase's binding rules (only the first JSON value is read, field names without case, duplicates, wrong types, integer literals, `null`); every validation rule (lengths count bytes); keys in PKCS #8 and SEC 1, P-224/256/384/521 and secp256k1, RSA, Ed25519, broken PEM and DER with Go's error texts; Go's JSON escaping in the JWT header and claims. The signature is random, so each secret is shown decoded and its signature verified with the key's public half: identical |
| `mail-probe.mjs` | 2,466 lines | every email as received by a fake SMTP server (headers, MIME structure, quoted-printable lines) and the SMTP exchange: the 5 templates through `POST /api/settings/test/email` and its errors (validation, AUTH PLAIN and LOGIN, a wrong or missing SMTP password, a refused recipient, EHLO refused so HELO is used, with and without 8BITMIME and SMTPUTF8, a closed port, TLS against a plain server, STARTTLS offered and then refused, SMTP off so sendmail is tried), a custom template with Unicode names, placeholders and markup that tests the plain-text part (comments, lists, links, tables, style and script, entities, long lines), the verification, password reset and email change flows (every error, the resend guard, tokens), the OTP and new-device alert emails. Identical: tokens, OTP codes, ids, dates, `Message-ID` and MIME boundaries are masked at the same length, so line breaks still compare |
| `json-text-probe.mjs` | 58 | the exact bytes of JSON answers (B16, 2026-12-22): letters, quotes, control characters, separators, emoji and Hindi text in records, lists, errors, batch, collections, settings, JS routes, realtime events, the log and stored JSON |
| `json-body-probe.mjs` | 512 | what Go's JSON decoder says about a body (B19, B25, 2026-12-22): about 150 broken or wrongly typed bodies bound in a hook into a map and into a struct, the same on 10 API routes with their request log details, and values nested up to 10,001 levels created, read, listed, filtered, updated, batched and sent to realtime clients. A rule that reads a JSON value of the body compares it as Go writes it. Known: a body of `null` in `e.requestInfo()`, and lists PocketBase's encoder leaves empty past 9,997 levels |
| `form-body-probe.mjs` | 143 | form bodies on the settings, collections and batch routes (B19, 2026-12-22). On purpose: a form doesn't open a collection's locked rules, as it does in PocketBase |
| `quoted-printable-probe.mjs` | 267 | form parts sent as quoted-printable (B41, 2026-12-25): 35 contents as a record's text and file, through `formValue`, `requestInfo` and `multipartReader`, and in `@jsonPayload`, a batch and a backup's upload; then 28 odd forms (B42): cut short, wrong boundaries, broken headers, 1,001 parts, 10,001 headers |
| `go-texts-js-probe.mjs` | 609 | the texts Go's `fmt`, `strconv`, `time` and `mime` read and write (T6, 2026-12-25): `printf` with every verb and flag, quoting, dates in the accepted formats, time layouts, durations, and the headers of a form's parts. 2 known differences: a number that gives a year past 9999 in a date field |
| `values-js-probe.mjs` | 409 | whole numbers past 32 bits in SQL parameters, record fields, filters, tokens and the store, and the values of records, query rows and JSON fields in templates (B43, 2026-12-25) |
| `file-types-probe.mjs` | 2,214 | the type detected for an uploaded file (B44, 2026-12-25): old Office files made for the test, whole and broken, MP3 frames, JSON kinds, the character set of HTML and XML, zip and media kinds, and 1,500 files with random changes (a fixed seed) |
| `zones-js-probe.mjs` | 2,345 | time zones in hooks (B44, 2026-12-25), read from an archive and a folder made for the test: past changes, every form of the rule for later years, broken files |
| `bytes-js-probe.mjs` | 370 | bytes that aren't valid text, read from files, commands, queries and answers, and thumbnails of 35 BMP files (B44, 2026-12-25) |
| `exports-js-probe.mjs` | 1,684 | what Go gets of a JavaScript value (B55 and B61): 99 kinds (sets, maps, typed arrays, BigInt, boxed values, symbols, errors, dates, Go times and spans, class instances, odd arrays) given to 16 places. 11 known differences (section 8) |
| `buffers-js-probe.mjs` | 408 | bytes between a hook and Go (B55, 2026-12-26): 24 kinds of buffers, read into by files, the storage, a request's body and a form's part, and written by 7 calls. 3 known differences |
| `os-file-js-probe.mjs` | 2,230 | open files (B56, 2026-12-26): every method on a file opened in 10 ways, and on one that is closed, renamed, removed or changed meanwhile |
| `os-root-js-probe.mjs` | 1,480 | `$os.openRoot` (T6, 2026-12-26): every method with about 50 kinds of paths and links; nothing outside the folder is ever changed |
| `os-cmd-js-probe.mjs` | 244 | `$os.cmd` (B54, 2026-12-26): pipes, files, killed programs, exit codes, long error output, wrong order, environments, how a name is found |
| `http-answers-js-probe.mjs` | 2,256 | `$http.send` with servers that answer oddly (B57, 2026-12-27): broken compression, early closes, headers at their limits, redirects, cookies, proxies, certificates and refused TLS |
| `flags-js-probe.mjs` | 7,218 | the flags of a hook's console commands (B58, 2026-12-27): every flag type with good and bad values, its functions, completions, and the completion scripts for bash, zsh, fish and PowerShell |
| `models-js-probe.mjs` | 8,559 | what a script puts into a model (B59, 2026-12-27): every property of the 14 field types, of a collection, its auth options and the settings, set to 31 kinds of values; the constructors, `unmarshal`, the list of fields, the indexes and records |
| `go-templates-js-probe.mjs` | 8,400 | `$template` with the test data of Go's own `html/template`, `text/template` and `fmt` (B61, 2026-12-27): 813 templates, 977 values in 41 places of a page (text, attributes, addresses, scripts, styles), and 409 formats with values of every kind |
| `structs-js-probe.mjs` | 1,771 | the Go objects a script makes or changes (B62, 2026-12-27): cookies, request infos, mails, messages, a file writer's options, an upload's header and a mail client, each field with 24 kinds of values, given to the constructor and set by sloppy and strict code; methods that can't be replaced; long error messages |
| `scans-js-probe.mjs` | 33,565 | values from SQLite (B63, 2026-12-28): 83 kinds of values into 28 kinds of places (a `DynamicModel`'s fields, `row()`, `column()`), the same in columns of 13 declared types, and as the stored value of 17 field types, read by a hook's getters, `getOne` and `getList` |
| `template-values-js-probe.mjs` | 11,430 | `$template`'s own functions (B64, 2026-12-28): each pair of 31 values in the ten functions that compare, index and cut, each value in 53 more expressions, and 176 uses of functions, the bindings' own and a script's |
| `go-regexps-js-probe.mjs` | 908 | patterns from the tests of Go's `regexp` and `regexp/syntax` and of RE2 (B65, 2026-12-28), as patterns of a text field: the error of each, and which of its own texts and 40 others it accepts |
| `smtp-answers-probe.mjs` | 1,413 | mail servers that answer oddly (B54, 2026-12-26): about 230 cases, over plain connections and TLS. 1 known difference: a server's extensions count in any letter case, so STARTTLS is used where Go would send without it |
| `concurrent-sign-ins-probe.mjs` | 8 | one user signing in 12 times at the same moment (B45, 2026-12-25), for 24 users, and a hook that throws while the device is stored: everybody is signed in, and the log says what failed |
| `equality-js-probe.mjs` | 275 | which JavaScript objects are equal in hooks (B31, 2026-12-25): two objects for one Go value, for every value a hook can reach. 44 known differences (section 8) |
| `encryption-probe.mjs` | 40 | encrypted settings (B11, 2026-12-22): keys of each length, a missing, wrong or changed key, plain settings encrypted at the next save, broken stored values, each server reading the other's row. Known: PocketBase's program panics on a stored value that is too short (2 lines) |
| `body-probe.mjs` | 200 | request bodies as PocketBase's `BindBody` reads them (Go's json v2): unreadable bodies (invalid, an array, a string, text after the value) on each of the 11 routes that read one, JSON edge cases (repeated names at any depth, BOM, invalid UTF-8, two values, comments, a number beyond float64) and Content-Type checks (case, charset, `+json`, none), member names matched ignoring case, `_` and `-` in a JSON body (sign-in, batch, settings, a collection's type and name) but only exactly in `@jsonPayload` and inside a collection's own decode (rules, `fields` and their items, whose type must be one of PocketBase's), form values typed for rules and joined by the query string, `@jsonPayload` over form values (a different kind is refused), null rules, each route's answer to `text/plain`, the realtime form checks (lengths, 1,000 topics, wrong types) and the collections, settings, batch and backups messages; since B34 the body limit met while a chunked body is read (the batch route's own, and 32 MB on 14 routes) and URL-encoded forms Go refuses (bad escapes, semicolons, too many values) |
| `request-log-probe.mjs` | 626 lines | the request log entries (level, status, error and details), and since B9 step 6 the failed checks of records, collections, settings, sign-in, emails and backups (the answer makes each message a sentence, the log keeps the validator's own text, B20). It also covers bodies that can't be bound (an array, a string, a member of the wrong kind) on each of the 22 routes that read one, typed binding errors with Go's text and JSON pointer, form values bound into struct fields (a repeated key gives the first value, `strconv.ParseInt` for an int field), 45 collection members of the wrong type, under another case or with an unknown field type, on create and update, the answers PocketBase writes before it returns an error (the 204 of the password-reset and verification requests, the dummy OTP answer), and answers without a body (204 on 13 routes, and a file's 304, 412, 206, 416 and HEAD answers). Go's json v2 writes "cannot" or "unable to" in its type errors, picked at random once per process, so the probe prints both as "cannot" |
| `api-preview-probe.mjs` | 111 | what the admin UI's API preview says (B46, 2026-12-26), for 12 kinds of collection: every JavaScript example run with the SDK, every curl example run with curl, and each sample answer compared with the real one |
| `views-probe.mjs` | 78 | field inference, every query error, records, rules, files and dependencies |
| `expand-probe.mjs` | 177 | `?expand` as PocketBase's `expandRecords` does it: path clean-up (spaces, dots, a path covered by a longer one), back relations (`x_via_y` and the old `x(y)`), 6 levels at most, a collection only superusers may view, a failed nested path leaving its outer relation out, repeated query keys, the auth answer, realtime, and the warnings PocketBase logs. Since PocketBase 0.43.1 (2026-12-15): hidden relation fields, single and multiple, direct, back and nested, which only superusers may expand (`only superusers can expand hidden field "hb"`), in lists, a view, the auth answer and realtime; and the deprecated `x(y)` format as a level-4 "Deprecated expand format" log entry with `current` and `recommended` (0.43.0 printed a line on stderr) |
| `realtime-auth-probe.mjs` | 36 | a realtime client's auth between subscription requests (kept, refused with 403 for another user or a guest), cleared when its auth collection changes, gets a new token secret or is deleted; the client IP behind a trusted proxy; the request log |
| `terminate-probe.mjs` | 63 (Windows) | `OnTerminate` and `OnBootstrapClear` with the hooks suite's handlers: a command that ends, a failing and an unknown command (cobra's error, printed after `OnTerminate`), no command, the help and version flags (`-h`, `--help`, `-v`, `--version` in several places: the exit code, whether the data folder was created, the version line and cobra's errors), and a server stopped with Ctrl+C and Ctrl+Break (SIGINT and SIGTERM on Linux and macOS) |
| `cli-flags-probe.mjs` | 58 | the command line as PocketBase's cobra and pflag read it: `--name value` and `--name=value`, bool flags, `--`, unknown flags and shorthands (a negative `migrate down` count is one), a flag without its value, bad bool, int and `--origins` list values (Go's CSV errors), the help and version flags, unknown commands with "Did you mean this?", usage texts on stderr, and `serve --http` addresses refused before listening (Go's `net.Listen` errors). Each case runs from a copy of the program in a new temporary folder and also shows which data folders exist afterwards. Identical; help and usage texts differ by design (other descriptions, no `update` command), so only where they appear is compared |
| `cors-probe.mjs` | 60 | CORS with `serve --origins`: every origin by default, a list with an exact origin, a wildcard host part (`https://*.b.example`), `*` and `?` patterns and a scheme that must match, the list given twice, an empty list; a GET and a preflight for 14 origins, after each server's start banner. Identical |
| `www-probe.mjs` | 10 | a host named by `serve --http` with "www." in front leads to the host without it, also without https (B52): paths, queries, POST and HEAD, a port in the Host header, other names, capitals. Identical |
| `collection-name-probe.mjs` | 26 | the collection names PocketBase refuses, on create and on rename: required, 1–255 characters, no `_via_`, word characters only, unique ignoring case, not an existing table, a system collection's name locked. Identical (since B21; before it, the 2 lines after a rename in another letter case differed) |
| `collection-case-probe.mjs` | 65 | collection names in another letter case (B21): the collections API, records (list, view, create, update, delete, expand), auth routes, files, `@collection` filters and rules, `_via_` expands, a view's query, batch items, realtime topics (exact, as in PocketBase), and names that clash with another collection's id. Identical |
| `field-checks-probe.mjs` | 184 | record field checks (B12): 32 URL values, URL domain lists, 49 email values (quoted local parts, address literals, domains), email domain lists, the text field's default limit and its own limits, the editor's and JSON field's sizes, a date field's limits, a changed id and a custom id pattern (case-insensitive duplicates, forbidden characters, reserved names), and how each field's options are stored. Identical (since B13; before it, 8 lines on the field options themselves differed) |
| `collections-edit-probe.mjs` | 82 | collection editing (B13): a PATCH with a new field list (renames with and without an index, removals, a field an index uses, a list without ids, new fields, type changes, fields not sent), collection renames and the views that follow them (and a view on a removed field), taken names, letter-case renames, system collections and fields, every field type's settings checks, indexes, and bodies that can't be decoded. Identical |
| `regex-probe.mjs` | 172 | text field patterns as Go regular expressions (B13): about 100 patterns and Go's syntax errors, about 50 patterns against values (code points, ASCII `\d \w \s \b`, `$` at the end only, `(?m)`, `(?i)` with Go's case folding, Unicode classes and scripts, surrogate pairs), and autogenerate patterns (the generator's errors, values that break the field's own limits, generated values and the `:autogenerate` modifier). Identical |
| `ratelimit-probe.mjs` | 96 | rate limits (B10): rules by path, method, prefix and collection tag, audiences, superusers and excluded IPs skipped, trusted proxy headers, the 429 answer and its log, the clean-up job, the OTP attempt limit, the limiters dropped on a settings save and after a collection rename. Identical |
| `pocketbase-data-probe.mjs` | 14 checks | moving from PocketBase (B67, 2026-12-28): an app with every kind of collection, field, rule and setting from PocketBase 0.43.3, 0.36.0 and 0.23.0, restored from its backup and opened as a folder; 188 answers for each version (reads, sign-ins with old passwords and tokens, files, updates, changed collections) and the database schema are what PocketBase gives with the same data; PocketBase opens the folder again; data of 0.22 is refused and stays as it was |
| `command-js-probe.mjs` | 187 lines | the console commands of a hooks file (T6, 2026-12-28): a tree of commands with every method and field, their help and usage functions and templates, groups, contexts, the order of their functions, and seven kinds of completion scripts written into files |
| `dynamic-model-js-probe.mjs` | 1,850 lines | a `DynamicModel` and the rows of `arrayOf()` (B70, 2026-12-28): 25 kinds of fields with 23 kinds of values, assigned in sloppy and strict code, from JSON and from a query; lists and maps changed in place; 32 ways to change a query's rows before `e.json`; `e.bindBody` from forms, JSON and XML. One known difference (section 8) |
| `dates-js-probe.mjs` | 1,599 lines | dates (B71, 2026-12-28): 26 texts with one character changed at each place, about 100 odd texts and values, 63 layouts with 6 times each and 14 ways to read each back, a time's own readers, arithmetic, a JavaScript `Date` as text, date fields with limits and filters |
| `request-paths-probe.mjs` | 129 lines | requests that the SDK never sends (B72, 2026-12-28): paths with double slashes, dots and escapes, page numbers that aren't numbers, bodies of other types, the health check of a superuser, the members of the lists of logs and backups |
| `record-bodies-probe.mjs` | 237 lines | record bodies with odd values (B73, 2026-12-28): long passwords, token keys, texts and lists in file fields, one value for a list, limits with many digits, and rules that read the body after the write |
| `hook-answers-js-probe.mjs` | 181 lines | what hooks do to answers (B74, 2026-12-28): 20 kinds of values in `expand` and custom data, enrich hooks that go on or not, batches and lists of 1,000 records with one, changed lists, hidden fields of records that a hook added |
| `collections-odd-probe.mjs` | 73 lines | collections with odd definitions (B75, 2026-12-28): texts in double quotes in views, indexes and SQL, unknown types, names that SQLite keeps for itself, imports that fail, a realtime client while collections change |
| `locale-compare-js-probe.mjs` | 1,453 lines | `localeCompare` in hooks (B78, 2026-12-29): letters, accents, scripts, punctuation, digits, emoji, combining marks and Chinese characters in pairs, and lists sorted with it |
| `record-values-js-probe.mjs` | 257 lines | values that hooks put into records (B79, 2026-12-29): dates in five zones, records found by a date, control characters and numbers without JSON in four field types, objects inside themselves, deep ones, and what the API answers afterwards |
| `hook-requests-js-probe.mjs` | 97 lines, 5 known differences | requests sent byte for byte to hooks, and answers of every kind (B80, 2026-12-29): queries, patterns, statuses without a body, headers, `e.bindBody` into lists, values, settings and collections |
| `update-probe.mjs` | 41 checks | `smrutibase update` (B83, 2026-12-29) against a server that answers as GitHub does: an update with a running server, the backup, the rights of the file, and 14 ways to fail, after which the old program is there byte for byte |
| `automigrate-fast-probe.mjs` | 5 checks | collections made and changed quickly with `--automigrate` (B84, 2026-12-29): a file for each change, in their order, and a new server made from them. PocketBase loses the second of two changes within a second |
| `connections-probe.mjs` | 72 | what the server takes from a client before a route runs (B86, 2026-12-30): long addresses, large and many headers, headers in other encodings, a whole URL as the address, an upload that pauses, five requests at once on a connection, and rules that read the body of a GET and a DELETE |
| `hook-events-js-probe.mjs` | 137, 2 known differences | what hooks see and change around everything but records (B87, B88, B91, 2026-12-31): the texts of every kind of error, answers that wait for the code after `e.next()`, a batch, an import and a sign-in's meta changed in place, and what the routes answer when a hook throws, also one that runs when a transaction or a batch ends |
| `waiting-hooks-probe.mjs` | 6 checks | 150 hooks that wait for a slow service at the same time on 2 CPUs, while other requests are answered (B89, 2026-12-30) |
| `concurrent-collections-probe.mjs` | 5 checks | collections that several requests change at the same time (B92, 2026-12-31): inside a transaction while another request fails, and 16 clients that make, use, change and delete 320 collections. SmrutiBase alone: PocketBase has the mistake |
| `rule-bodies-probe.mjs` | 222 | what rules see in a request's body (B93, 2026-12-31): 16 types of fields with ten kinds of values under twelve conditions, paths into JSON values, `strftime()` with odd arguments, the ids of a batch's upserts |
| `tokens-devices-probe.mjs` | 54 | tokens with odd contents on six routes (B93, 2026-12-31), and the devices of a user, of which five are kept |
| `mail-values-probe.mjs` | 256 | `{RECORD:<field>}` in an email template for every type of field (B94, 2026-12-31) |
| `members-js-probe.mjs` | 349 | about 200 members of the JavaScript API that few hooks use (B95 to B98, 2027-01-01): records, collections, the list of fields, each field type, the app, the request; validation errors with every kind of param; what a function throws; routes of a group; wrong S3 addresses; collections with two fields named `id`; broken JSON on the collection routes with its log details |
| `token-key-js-probe.mjs` | 51 | `tokenKeyChanged` (B100, 2027-01-01): every change that ends an auth record's tokens, by the user, a superuser and a hook, in answers, `?fields=`, a batch, realtime events and `publicExport()`, hidden or set by an `onRecordEnrich` hook; the reserved field name. On release 0.2.5, 27 lines differ |
| `inflector-js-probe.mjs` | 861 | `$inflector` (B101, 2027-01-01): 75 texts of many alphabets and 53 words through its six functions, every kind of JavaScript value, in a migration and in a template |
| `error-values-js-probe.mjs` | 42 | an API error's status, message and data changed by a hook (B102, 2027-01-01), as its JSON, as the answer and in `onRecordCreateRequest`, and a sign-in provider's `extra`. On release 0.2.5, 35 lines differ |
| `realtime-idle-js-probe.mjs` | 4 | how long realtime connections stay open while messages come (B100, 2027-01-01): a client that waits for an OAuth2 sign-in ends at its idle time, others stay |
| `json-values-js-probe.mjs` | 415 lines | the value of a json field (B77, 2026-12-28): 39 JSON texts sent as text, in a form and by another program, read back in seven ways and as a realtime event, and half of a surrogate pair in every place that takes JSON. 6 known differences: numbers in `JSON.stringify(record)` |
| `png-files-js-probe.mjs` | 2,672 lines | PNG files (B76, 2026-12-28): every colour type and depth, interlaced or not, with transparency, and 2,142 files with a mistake: every byte changed, cut off at every length, chunks in another order, wrong compressed data |
| `look-path-js-probe.mjs` | 288 lines | how `$os.cmd` finds a program by its name (T6, 2026-12-28): servers with relative folders, quotes, gaps and the same program twice in PATH, on Windows other lists of endings and no current folder; what is found, the error, and what the program prints |
| `storage-js-probe.mjs` | 339 lines | the storage on disk at its edges, through `$filesystem.local` (B69, 2026-12-28): 42 file names that a disk can't hold as they are, copies from and to odd places, 33 contents of a side file, folders and prefixes, thumb sizes, paths of more than 260 characters, a closed storage |
| `backups-safety-probe.mjs` | 41 checks | SmrutiBase alone (B66, 2026-12-28): record files deleted and replaced while a backup reads the data folder are in it, with their type and original name; 18 backups, 12 of them damaged, are restored or refused with the running data untouched; a restore that can't move the data folder puts everything back; a restore inside a transaction is refused; migrations that are newer than the backup run after the restore |
| `backups-folder-probe.mjs` | 69 (74 on PocketBase) | what a backup holds (B18): a data folder with extra files and folders (hidden ones, `lost+found`, `.notify`, `.autocert_cache`, names that share a prefix with excluded ones, an empty file, non-ASCII names), the zip's entries in order with their contents, a zip whose `onBackupCreate` handler changed the exclude list, a link to a folder (both servers fail the backup, with the same error in the log), then two restores (one whose `onBackupRestore` handler keeps a folder). The zips are identical; the restore section compares only on Linux and macOS, because PocketBase refuses restores on Windows |
| `collections-import-probe.mjs` | 64 | the collections import (B10): the form and its errors, new collections, failures with PocketBase's indented error text, updates by id and by name, renames in letter case, `deleteMissing` for collections and fields, an index that loses its column, a field without a name and a relation to a missing collection, the request log. Identical |
| `field-values-probe.mjs` | 288 | what a record create stores for 21 odd JSON values (objects, lists, numbers, bools, null, "Inf", "0x10", " 5 ", ...) in each of 13 field types, PocketBase's field setters on the request path (B9 step 8), and the date field's cases (required, `min` and `max`, update, a form body). Identical since B12 |
| `installer-probe.mjs` | 34 | the installer (B22): `serve` with no superuser makes `__pbinstaller@example.com` and opens `/_/#/pbinstall/<token>` through a fake browser launcher on the PATH (the printed text, the launcher's arguments, the token's claims: auth, not refreshable, 30 minutes), the token on the superusers API and auth-refresh, the same record on a second start, the password reset refused for it ("cannot reset the password for the installer superuser" in the log), a superuser created with the token replacing it, no installer once one exists, the CLI's upsert and create, and the last superuser's delete guard. Identical |
| `dev-probe.mjs` | 163 | `--dev` (B22): what each request prints (the SQL statements with their values, the request logs with their error and details, the app logs, the email sent, the backup's debug logs) with and without it, the admin UI's Cache-Control, the OTP request limit off; `--queryTimeout=1` on a slow `@collection` filter (list and count: 400, "context deadline exceeded; failed query: ..." in the log), and the request log details of failed lists and a missing collection. Identical |
| `complete-probe.mjs` | 127 | cobra's hidden `__complete` and `__completeNoDesc` commands (B22): 40 command lines (commands, flags, flag values, `--`, the hidden help command, an unknown command, no word) and that no data folder is opened. Identical, with the descriptions masked (each program has its own help texts) and PocketBase's `update` command left out |
| `truncate-scaffolds-probe.mjs` | 44 | the collections truncate and scaffolds routes (B23): the scaffolds (each type, the random id of the auth index names, guests, users, `?fields=`, a collection named `meta`), truncate's refusals (guest, user, a missing collection, a view, GET), a truncate with cascades, file clean-ups and realtime delete events, a required reference that rolls the whole truncate back, `_superusers` (the last-superuser guard), `users`, a system collection, and the request log entries with their details. Identical |
| `dbx-probe.mjs` | 291 lines | `$app.db()` and `$dbx` (B9 phase 2 step 4): the expressions and their SQL, the builders and where their queries run, scans into every kind of target with database/sql's errors, `recordQuery` and the other queries, transactions, a builder's `model()` and `queryBuilder()`, then a `--dev` server's SQL lines |
| `system-tables-probe.mjs` | 25 checks | `_collections` and `_params` (data.db) and `_logs` (auxiliary.db) as PocketBase makes them, and a collection's stored JSON, byte for byte; an older build's tables upgraded at start and on restore, every row and log entry kept (2026-12-16) |

PocketBase splits `sort` on commas, so `geoDistance(...)` can't be used in a sort on either server (both answer 400).

Restore is compared by its answer only. PocketBase answers 204 and then restarts its process to load the backup; on Windows it logs `restore is not supported on Windows` instead, so the data stays as it was (checked with `tests/probe/backups-probe.mjs`). SmrutiBase restores in-process on every OS, and `tests/admin` checks that the old data really comes back.

Four more probes cover files. Each lists its known differences in its header:

| Probe | Cases | What it covers | Known differences |
|---|---|---|---|
| `files-probe.mjs` | about 200 | upload names, validation messages, serving (Range, 304/412, HEAD), thumbs of every size and format, protected files | thumb byte sizes |
| `s3-probe.mjs` | about 60, plus every request each server sends to S3 | `POST /api/settings/test/s3` and its errors, record files and thumbs on S3, S3 down, backups on S3 | multipart parts go up in parallel, so their order varies. Until 2026-12-19 PocketBase read an original twice to make a thumb and SmrutiBase once (B24) |
| `webp-thumbs-probe.mjs` | 543 lines | thumbs of WebP files (B15, 2026-12-22): Go's own test images (lossy, lossy with alpha, lossless) at 7 sizes, 33 cut or odd files with the warning each one logs, 240 files with bytes changed at random; every thumb decoded and its pixels hashed | none |
| `png-thumbs-probe.mjs` | 24 thumbs | PNG thumbs of four images at six sizes, decoded and hashed | none in the pixels; byte sizes below |

**PNG thumbnails** (`png-thumbs-probe.mjs`, Windows x64, 2026-12-06). The resize is a port of PocketBase's, so the pixels are identical; only the PNG encoder differs. SmrutiBase used StbImageWriteSharp; it now uses a port of Go's `image/png` writer (the same filter choice per row) with .NET's zlib:

| Encoder | Bytes, 24 thumbs | 24 first requests, each making a thumb |
|---|---|---|
| PocketBase 0.43.0 (Go) | 238,786 | 128–251 ms (3 runs, not interleaved) |
| SmrutiBase, StbImageWriteSharp (before) | 376,673 | 249 ms (median of 5) |
| SmrutiBase, port of Go's encoder (now) | 233,530 | 173 ms (median of 5) |

The two SmrutiBase builds ran alternately, 5 times each. Small thumbs come out a few dozen bytes larger than PocketBase's, large ones a little smaller.

## 3. Performance: HTTP (median of 5 interleaved rounds)

`tests/bench/bench.cs`: each round starts each server fresh, seeds 20,000 notes over 10 users, then runs each scenario for 3 s. Every request goes through the same rules a real app would use: owner-only list/view rules, relations and auth tokens. Rounds alternate PocketBase and .NET (ABBA order). This run: 2026-12-23, PocketBase 0.43.3 against the build with everything in sections 3.4 to 3.10, Windows 11 x64, 28 logical CPUs, on mains power, with only a background updater running beside it (under 1 of the 28 CPUs). It replaces the run of 2026-12-22.

| Metric | PocketBase | .NET | .NET vs PB |
|---|---|---|---|
| Startup to first healthy response | 67.8 ms | 69.2 ms | 1.02x worse |
| Idle working set (fresh) | 24.4 MB | 31.0 MB | 1.27x worse |
| Idle private bytes (fresh) | 56.5 MB | 27.0 MB | 2.09x better |
| Create note (auth, rule, relation): req/s | 4,249 | 16,228 | 3.82x better |
| Create note: p99 latency | 32.3 ms | 11.5 ms | 2.81x better |
| Disk after 20,000 notes + their logs | 21.1 MB | 23.8 MB | 1.13x worse |
| Health: req/s | 160,097 | 140,177 | 1.14x worse (noise: the note below) |
| Public view (guest): req/s | 59,874 | 94,994 | 1.59x better |
| Health with a user token: req/s | 56,631 | 102,843 | 1.82x better |
| Public view with a user token: req/s | 35,315 | 74,408 | 2.11x better |
| Public list 20 (guest): req/s | 10,625 | 50,364 | 4.74x better |
| Auth view own note: req/s | 28,902 | 64,285 | 2.22x better |
| Auth list, filter + sort, 20 of ~2,000: req/s | 396 | 10,993 | 27.77x better |
| Auth list, `skipTotal`: req/s | 8,960 | 34,281 | 3.83x better |
| Auth list, `expand=owner`: req/s | 4,567 | 21,906 | 4.80x better |
| Auth update own note: req/s | 5,570 | 21,232 | 3.81x better |
| File download (64x48 PNG): req/s | 7,915 | 9,966 | 1.26x better |
| Password sign-in (bcrypt cost 10): req/s | 317 | 261 | 1.22x worse |
| Realtime, 1,000 SSE clients, auth rule: p50 / p99 | 5.3 / 14.1 ms | 3.8 / 18.4 ms | 1.42x better / 1.31x worse |
| Realtime, 1,000 SSE clients, public: p50 / p99 | 3.0 / 11.6 ms | 2.7 / 11.5 ms | 1.10x better / 1.01x better |
| Realtime: events delivered | 100% | 100% | same |
| Realtime: server CPU, both runs | 17.8 s | 3.8 s | 4.73x better |
| Peak working set during the whole run | 3,265 MB | 262 MB | 12.45x better |

Server CPU per request is 1.2x to 7.1x lower on every path but the sign-in (1.23x higher).

Notes:
- **The health check is about the same on both.** Its single rounds go from 117,000 to 205,000 requests a second on PocketBase and from 134,000 to 184,000 on SmrutiBase. A run of health alone (`--only=health`, 8 rounds, the same night) gave 142,093 against 149,122 (1.05x better), with 1.40x less CPU.
- **Against the run of 2026-12-22**, both servers were slower (the sign-in, which is only CPU, by about 10%), so compare the ratios: creates were 3.31x then, updates 3.48x, single records 1.73x to 2.32x, lists 3.80x to 22.64x, peak memory 13.66x. File downloads were 1.20x slower then and are faster now (section 3.8), and so is the realtime median (section 3.7: 1.16x and 1.51x worse then). The realtime p99 with the auth rule stays unclear: SmrutiBase's rounds go from 10 to 44 ms, PocketBase's from 13 to 23.
- **B9 had made record updates slower** (2026-12-07; section 3.6 more than made up for it): steps 3–4 run each write through the hook chain, and in a run of the B8 build against step 4 (`--rounds=5`, interleaved) every step-4 round of "auth update own note" was below every B8 round (4–5%; server CPU per update +2.6%). Against PocketBase, updates were then 1.40x faster, where the run of 2026-12-04 gave 1.51x. Step 5 part 1 (the router, 2026-12-08) changed no path beyond noise: every path within 10% of step 4, with overlapping rounds, over runs of 5 and 10 rounds.
- **File download** was 1.36x faster in the run of 2026-12-08 (12,952 against 9,541 req/s, 2.49x less CPU per request). On 2026-12-06, right after the file-serving port (TASKS B5), a run of file downloads alone gave 1.62x; PocketBase's own figure moves a lot between runs (5,310 req/s then, 9,279 on 2026-12-04, 9,541 on 2026-12-08), so only the same-run ratio counts. Two SmrutiBase builds compared the same way (`--names=before,after`, 2,000 notes): the port made downloads 1.38x faster (6,278 → 8,663 req/s, p99 7.0 → 5.9 ms, CPU per 1k requests 645 → 520 ms). Peak working set rose 1.10x (62.2 → 68.5 MB): every request now reads the first 4 KB to detect the type. Renting the read and copy buffers from a pool cut that rise from 1.37x. JSON update in the same comparison: 9,572 vs 9,880 req/s (no change).
- **Realtime p50 depends on the run** (2026-12-08; see section 3.7). In that day's full run SmrutiBase's median delivery was slower than PocketBase's in every round (auth rule 8.6 against 5.2 ms, public 6.9 against 2.9 ms), while its p99 was better with the auth rule (16.7 against 25.8 ms) and it used 3.8x less CPU. A realtime-only run of 10 rounds the same day (`--only=realtime`) gave the opposite: SmrutiBase faster at p50 in nearly every round (auth rule 5.0 against 6.1 ms, public 3.6 against 4.2 ms), p99 15.0 against 17.2 ms with the auth rule and about equal for public (15.0 against 14.3 ms), and half the CPU. In two full runs of two SmrutiBase builds without PocketBase, its p50 was 4.8–5.0 ms. So something in the full run with PocketBase (whose rounds peak at 5 GB and use 3–4x the CPU) slows SmrutiBase's realtime fan-out (section 3.7 has what was found since). Every event was delivered in every run.
- **Startup and idle memory grew since 2026-12-04:** startup 64 ms against PocketBase's 52 (56 against 59 then), idle working set 27.9 against 23.5 MB (25.0 against 23.5 then). The step-5 router didn't cause it (startup 107 → 76 ms against step 4, idle 27.2 → 27.9 MB); probably the features added since (B5–B9) do more at launch, but that is not measured. Idle private bytes stay 2.2x lower than PocketBase's.
- **Why `auth list, filter + sort` differs most (21x to 28x):** PocketBase counts the total under the rule for every page. With 2,000 notes per user that dominates. With `skipTotal` the gap drops to 4x.
- **bcrypt** is the managed BCrypt.Net-Next. PocketBase uses Go's `x/crypto/bcrypt`. Sign-in is CPU-bound by design.
- **A SQLite setting mattered most.** The bundled SQLite is compiled thread-safe with memory statistics on, which takes a process-wide lock on every allocation. Before the fix, concurrent authenticated reads were 8.5x slower. The fix switches SQLite to multi-thread mode and turns memory statistics off before the first connection opens (`Core/Db.cs`). That is safe because each connection is used by one thread at a time.

### 3.1 The benchmark batch of 2026-12-13 and 2026-12-14

Four runs of `tests/bench/bench.cs` on the development PC: Windows 11 x64, 28 logical CPUs, mains power. Each run has 5 interleaved rounds of 4 s per scenario, and the tables show medians. Every run measured the build of 2026-12-13: A2 and the musl fix, before B9 step 4's `$security`, 26,128,896 bytes.

**Run 1: the build of 2026-12-13 against the build of 2026-12-10.** The older build is B9 phase 2 step 1, with the NuGet SQLite DLL beside it. Every scenario ran. In between came:
- B9 phase 2 steps 2–3: the JS plugin, registered, with no hooks folder in this run;
- B10's rate limiters, off by default;
- B12, B13, B18 and B21–B23, including B22's query-timeout progress handler, armed on every read (30 s by default);
- A2: SQLite linked in.

| Metric | 2026-12-10 | 2026-12-13 | Change |
|---|---|---|---|
| Startup | 158.7 ms | 61.3 ms | 2.59x faster |
| Create note: req/s | 11,692 | 12,099 | +3% |
| Create note: server CPU per 1,000 requests | 328.1 ms | 300.8 ms | −8% |
| Auth view own note: req/s | 68,288 | 66,774 | −2% |
| Auth list, filter + sort: req/s | 10,903 | 10,830 | −1% |
| Auth list with `expand=owner`: req/s | 24,443 | 24,489 | same |
| Auth update own note: req/s | 8,929 | 9,365 | +5% |
| Auth update own note: p99 | 7.9 ms | 6.7 ms | 1.17x better |
| File download: req/s | 11,578 | 11,783 | +2% |
| Realtime, auth rule: p99 | 17.2 ms | 13.7 ms | 1.25x better |
| Realtime, public: p50 / p99 | 3.2 / 12.0 ms | 3.6 / 15.1 ms | 1.11x / 1.26x worse |
| Idle working set, fresh / after seeding | 29.2 / 75.2 MB | 29.1 / 78.0 MB | same / +4% |
| Peak working set | 352.6 MB | 410.0 MB | **+16%** |

- **Request paths:** every other path (health, public view and list, the token check, `skipTotal`, bcrypt sign-in) is within 2%, with server CPU within 3%. B22's progress handler shows no cost on the read paths.
- **Realtime:** public delivery moved as in earlier runs. A single run can't show a realtime difference of this size (C2).
- **Peak working set:** higher in 4 of 5 rounds (396–419 MB against 352–395 MB), with the same idle memory. The cause is not known; that is task C3.
- **Startup:** the older build loaded SQLite from `e_sqlite3.dll` and started more slowly. Why it was 97 ms slower was not measured.

**Run 2: the same JavaScript hooks on both servers** (`--hooks=tests/bench/hooks --only=c8`, 8 connections). Both servers load the same `bench.pb.js`, with four JS routes and a no-op `onRecordViewRequest`:

| Scenario | PocketBase 0.43.0 | SmrutiBase | SmrutiBase vs PocketBase |
|---|---|---|---|
| View own user record, with a no-op `onRecordViewRequest`: req/s | 18,082 | 35,917 | 1.99x better, CPU 2.61x less |
| JS route `e.string`: req/s | 63,363 | 72,570 | 1.15x better, CPU 1.84x less |
| JS route `e.json`: req/s | 58,591 | 67,187 | 1.15x better, CPU 1.82x less |
| JS route `$app.findRecordById` + `e.json`: req/s | 29,400 | 47,224 | 1.61x better, CPU 2.29x less |
| JS route: find, set and `$app.save` a record: req/s | 7,226 | 10,883 | 1.51x better, CPU 2.55x less |
| Create note (no hook on it): req/s | 7,285 | 11,738 | 1.61x better |
| Startup | 59.6 ms | 71.8 ms | 1.20x worse |
| Idle working set / private bytes, fresh | 29.6 / 60.3 MB | 37.9 / 33.0 MB | 1.28x worse / 1.83x better |
| Peak working set | 1,269.7 MB | 213.5 MB | 5.95x better |

p99 latency is lower on every JS scenario (1.30x to 3.46x). Startup and the idle working set include loading the hooks and filling the executors pool (15 VMs, made at start as PocketBase makes them).

**Run 3: the cost of one no-op JS hook.** The same build ran twice, with the hooks folder in one column only (`--hooksB=tests/bench/hooks --names=no-hook,hook --only=c8`):

| Metric | No hook | No-op hook | Change |
|---|---|---|---|
| View own user record: req/s | 40,922 | 37,096 | −9% |
| View own user record: server CPU per 1,000 requests | 194.4 ms | 214.1 ms | about 20 µs more per request |
| View own user record: p99 | 0.3 ms | 0.4 ms | +0.1 ms |
| Create note (no hook on it): req/s | 12,185 | 12,122 | same |
| Startup | 55.2 ms | 76.6 ms | +21 ms |
| Idle private bytes, fresh | 25.1 MB | 33.0 MB | +7.9 MB |
| Peak working set | 157.4 MB | 166.9 MB | +6% |

A bound JS hook costs about 20 µs of CPU on each request that fires it: a pooled VM, the event object and `e.next()`. Requests that don't fire it pay nothing. The startup and memory costs are the hooks folder loading and the 15 pooled VMs.

**Run 4: rate limits off against on.** The same build ran twice, with PocketBase's 4 default rate-limit rules on in one column (`--rateLimits=B --names=off,on`). Each rule allows 1,000,000,000 requests, so the limiter runs on every request and never refuses one.
- **The full run** (every scenario, 2026-12-14) ran 4 of its 5 rounds in the PC's slow state: creates about 2,000 req/s instead of 12,000, the same in both columns. There, every request path was within 6% and writes within 3%.
- **The cheap paths ran again** in the fast state (`--only=health` and `--only=view`, 5 rounds each), because a cost per request shows most there:

| Path | Off | On | Change | Server CPU per 1,000 requests |
|---|---|---|---|---|
| Health: req/s | 206,247 | 197,433 | −4% | 67.2 → 68.4 ms (+2%) |
| Health with a user token: req/s | 118,092 | 115,775 | −2% | 138.1 → 140.0 ms (+1%) |
| Public view (guest): req/s | 137,976 | 131,535 | −5% | 119.1 → 126.0 ms (+6%) |
| Public view with a user token: req/s | 92,720 | 89,658 | −3% | 202.5 → 207.0 ms (+2%) |
| Auth view own note: req/s | 73,515 | 72,359 | −2% | 278.2 → 286.5 ms (+3%) |
| Create note (seeding, both runs): req/s | 13,259 and 12,992 | 13,085 and 12,777 | −1% and −2% | +3% and +2% |

With rate limits on, the limiter costs up to about 7 µs of CPU per request and 2–5% of throughput on the cheapest paths. On the guest view, every "on" round was below every "off" round. Writes show no cost. With rate limits off (the default), the limiter returns at its first check, as PocketBase's does (B10). PocketBase's own limiter cost was not measured. Making it cheaper is optional: task C4.

### 3.2 The request-log table: PocketBase's against SmrutiBase's old one (B27, D20, 2026-12-16)

`tests/bench/logsbench.cs` on the development PC (Windows 11 x64, 28 logical CPUs), 5 interleaved rounds of 4 s, medians. Two builds differ only in auxiliary.db's `_logs`:
- **One index:** SmrutiBase's old table, with an index on `created`.
- **PocketBase's table:** its id and date defaults and three indexes, on `level`, on `message` and on the hour of `created` (which the logs stats group by).

Each build's data folder holds the same 300,000 log entries, spread over 4.5 days. auxiliary.db is 148.1 MB with one index and 168.3 MB with PocketBase's table (+14%).

| Metric (median of 5) | One index | PocketBase's table | Change |
|---|---|---|---|
| Logs page, no filter (as the admin UI opens it): stats | 149.0 ms | 11.2 ms | 13.3x faster |
| Logs page, no filter: first 50 entries | 0.38 ms | 0.39 ms | same |
| Errors only (`level > 0`): stats | 87.1 ms | 86.3 ms | same |
| Errors only: first 50 entries | 80.9 ms | 0.41 ms | 198x faster |
| Last hour (`created >= ...`): stats | 1.37 ms | 90.4 ms | 66x slower |
| Last hour: first 50 entries | 0.29 ms | 79.8 ms | 279x slower |
| Settings save that deletes the entries older than 3 days (about 100,200) | 688 ms | 1,211 ms | 1.76x slower |
| 10,000 req/s, one message: server CPU per 1,000 requests | 201.5 Mcycles | 164.6 Mcycles | −18% |
| 10,000 req/s, every message different: server CPU per 1,000 requests | 173.1 Mcycles | 189.3 Mcycles | +9% |
| 10,000 req/s, logging off: server CPU per 1,000 requests | 76.9 Mcycles | 77.3 Mcycles | same |
| Full speed (about 200,000 req/s), one message: entries stored per second | 16,190 | 15,839 | −2% |
| Full speed, every message different: entries stored per second | 14,836 | 12,932 | −13% |
| Start-up on a copy of the other build's folder | 522 ms | 2,048 ms | +1.5 s, once |

At 10,000 requests a second both builds logged every request (100.0%). The CPU figure is the server's cycle count (`QueryProcessCycleTime`): Windows charges CPU time in whole 15.6 ms timer ticks, which missed the short bursts of a paced load in a trial run. The requests are spread evenly by one thread.

- **Writes cost little.** The CPU per logged request moves in both directions, by less than it varies between rounds, and the writer's top rate drops 2–13%. By D20, SmrutiBase now makes PocketBase's table.
- **Reads:** the logs page as the admin UI opens it (the stats with no filter) is 13x faster, and its errors-only list 198x faster. A filter on `created` now reads the whole table, as in PocketBase: 80–90 ms on 300,000 entries. So does the clean-up of old entries, every 6 hours and on a settings save.
- **Upgrade:** an older build's log table is rebuilt once at start, or after an older backup is restored: about 1.5 s per 300,000 entries.

Found on the way, the same in both builds:
- **Logging costs more CPU than a cheap request.** At 10,000 health requests a second, the log entries add 87–125 million cycles per 1,000 requests to the 77 million the requests cost without them. Where it goes is task C5.
- **Entries were dropped under overload** (fixed on 2026-12-22, B29, below). The writer stores 13,000–16,000 entries a second into a log of this size (about 60,000 into a small one). While 20,000 entries waited, SmrutiBase dropped new ones: at full speed only about 8% of the requests reached the table. PocketBase never drops an entry: each batch of 200 waits for the writer in its own goroutine, so its memory grows instead (task B29).
- **Page cache:** SmrutiBase gives each SQLite connection a 16 MB page cache; PocketBase 0.43.1 gives 32 MB (task B30).

**Since B29 (2026-12-22, D21) no entry is dropped.** Up to 100,000 could wait; past that a request waited for room. While the writer was behind, one transaction took up to 20,000 entries. Section 3.4 has the writer that replaced this one the same day, which is about twice as fast with half the memory. The same benchmark, the build before against this one, 3 interleaved rounds of 3 s, medians:

| Metric (median of 3) | Before | Now | Change |
|---|---|---|---|
| Full speed, one message: requests logged | 7.9% | 100.0% | none lost |
| Full speed, every message different: requests logged | 6.6% | 100.0% | none lost |
| Full speed, one message: entries stored per second | 18,198 | 107,736 | 5.9x |
| Full speed, every message different: entries stored per second | 15,892 | 73,156 | 4.6x |
| Full speed, one message: requests per second | 231,479 | 107,736 | 2.1x slower |
| Full speed, every message different: requests per second | 239,089 | 73,156 | 3.3x slower |
| Peak memory at full speed | 141–184 MB | 312–350 MB | +170 MB |
| 10,000 req/s, one message: CPU per 1,000 requests | 142.6M cycles | 147.4M cycles | +3% |
| 10,000 req/s, every message different: CPU per 1,000 requests | 156.9M cycles | 164.6M cycles | +5% |

- **The price is speed under overload:** when requests come faster than the disk takes their entries, they slow down to the writer's pace. The figures include the 100,000 entries that fit in the queue, so a longer overload is slower than these 3 seconds.
- **At a normal load nothing changes beyond the noise** (the load with logging off moved by 4% between the two builds).
- **Batch size** (2 rounds each): 200 per transaction, as PocketBase, stored 48,000–51,000 entries a second in this test, 5,000 stored 58,000–71,000 and 20,000 stored 70,000–95,000.

### 3.3 JSON text as UTF-8 (B16, 2026-12-22)

SmrutiBase now writes JSON text as PocketBase does: only quotes, backslashes and control characters are escaped. Before, .NET's default encoder wrote every non-English letter, `'`, `+`, `<`, `>` and `&` as a 6-byte `\uXXXX`. Text in Hindi takes half the bytes it did.

`tests/bench/bench.cs` compared the builds before and after in one run on the development PC (Windows x64, 28 logical CPUs). All scenarios with 3 rounds of 2 seconds showed no clear change but for the single-record views, so those ran again with 8 rounds:

| Scenario (median of 8) | Before | After | Change |
|---|---|---|---|
| Public view, guest: requests a second | 104,768 | 104,231 | 1% fewer |
| Public view, signed in: requests a second | 57,425 | 56,461 | 2% fewer |
| View own note, signed in: requests a second | 46,405 | 46,583 | same |
| Server CPU per 1,000 requests, the same three | 106 / 181 / 257 ms | 107 / 195 / 261 ms | 1% / 8% / 2% more |

The benchmark's records hold short English text, the case that gains nothing from the change.

### 3.4 The request-log writer (C5, 2026-12-22)

B29 had a price that its own table showed only in part: at full speed the health check fell from about 193,000 to 94,000 requests a second, and up to 100,000 waiting entries took 100 MB or more. Most of the cost was the disk, not the CPU: SQLite's WAL writes whole pages, and each entry's random id and random message landed on pages of their own. What changed (`Core/Logs.cs`, `Core/LogQueue.cs`):
- **Ids in time order.** A log id is still 15 characters, but its first 9 are the time, so new rows go to the end of the id index instead of all over it.
- **Bigger transactions.** PocketBase starts one for every 200 entries, or after 3 seconds; so did SmrutiBase. Now at least 1 second lies between two of them, unless 4 MB of entries wait.
- **Waiting entries are compact UTF-8** in memory outside .NET's heap, and are bound to SQLite without a string in between. The limit is now 64 MB of entries (about 250,000 plain requests) instead of 100,000 entries. A request still waits for room past it, and no entry is dropped (D21).

`tests/bench/logsbench.cs` on the development PC (Windows 11 x64, 28 logical CPUs), interleaved rounds, medians of 3. The writer paused 200 ms in this run; the pause of 1 second came after it:

| Metric | Before (B29) | Now | Change |
|---|---|---|---|
| Full speed, one message: requests per second | 83,789 | 155,832 | 1.86x better |
| Full speed, every message different: requests per second | 68,040 | 127,942 | 1.88x better |
| Requests logged, both | 100% | 100% | same |
| Peak memory at full speed | 303 MB | 142 MB | 2.1x better |

Disk written for each logged request, with the 1-second pause:

| Load | Before | Now |
|---|---|---|
| 1,000 requests a second, one message | 9.81 KB | 0.45 KB |
| 1,000 requests a second, every message different | 10.46 KB | 1.19 KB |
| 10,000 requests a second, one message | 9.33 KB | 0.73 KB |
| 10,000 requests a second, every message different | 13.85 KB | 1.00 KB |

At 10,000 requests a second, logging uses about a third of the CPU it used. An entry is still in the log within 3 seconds, as in PocketBase.

### 3.5 Read connections and their page cache (B30, C3, 2026-12-22)

**Why the peak memory had grown (C3).** `bench.cs --memory` gives the peak of each scenario. The build of 2026-12-22 peaked at 557 MB, the build of 2026-12-10 at 350 MB. Two things made the difference: B29's log queue (the health check alone peaked at 256 against 150 MB; section 3.4 ends that), and the number of read connections. Each connection has a page cache of its own, and a new one was opened whenever all were busy.

**What changed** (`Core/ReaderPool.cs`, `Core/Db.cs`): at most as many quick reads run at the same time as the machine has CPUs (at least 4), the connection used last is used next, no more than that number are kept, and one that nobody has needed for 60 seconds is closed. A query that takes longer than 50 ms stops counting, so slow queries don't hold up the others. The cache is 32 MB for each connection, as PocketBase's, but the kept ones together stay at 512 MB or less.

Fewer readers are faster on a small machine. The filtered list on 4 CPUs (`--cpus=4`, the load on the other CPUs; two short runs of 2 interleaved rounds: the first and third row, then the other two):

| Read connections and cache | Requests a second | p99 | Peak memory |
|---|---|---|---|
| No limit, 16 MB each (before) | 272 | 1,079 ms | 629 MB |
| 16 with 32 MB | 421 | 823 ms | 457 MB |
| 8 with 32 MB | 497 | 427 ms | 289 MB |
| **4 with 32 MB (now)** | 476 | 443 ms | 209 MB |

The whole change against the build before it (2 rounds each):

| Machine | Peak memory | Filtered list |
|---|---|---|
| 4 CPUs | 739 → 212 MB | 388 → 524 requests a second (+35%) |
| All 28 CPUs | 475 → 257 MB | +7% |

- **The final version** (slow queries don't count) was measured again on 4 CPUs with 100,000 notes, 3 rounds, while another program was rendering video: peak memory 657 → 225 MB, the filtered list 543 → 636 requests a second (+17%), its p99 507 → 177 ms.
- **Memory comes back.** After 8 s of heavy lists by 100 clients on 60,000 records, the server had 919 MB; within two minutes it was at 120 MB. The build before went to 1,293 MB and stayed there.
- **The bigger cache alone** (B30; 100,000 notes, no reader limit): the filtered list went from 2,036 to 3,000 requests a second (1.47x, 3 rounds), and memory from 707 to 856 MB.
- **Slow queries beside fast ones** (`tests/probe/slow-reads-probe.mjs`: 8 lists that each run for 30 s, on 2 CPUs, and single-record views in the meantime). The median view takes 0.8 ms (0.7 ms with nothing beside it); PocketBase's takes 25 ms. The pool's first version gave a waiting read an extra connection after 100 ms, and this check showed 113 ms for each view, so the rule above replaced it.
- **Memory-mapped reads were measured and refused.** `mmap_size` made the list 1.78x faster than the 16 MB cache with far less private memory, but updates 1.65x slower.

### 3.6 Record writes that share a transaction (C1, 2026-12-22)

One create held the writing connection for about 115 µs, and about 70% of that was beginning and committing its transaction. Now, when creates, updates and deletes wait behind each other, the first one runs those behind it too, up to 64, each in a savepoint, and commits once (`Core/WriteGate.cs`). A write that finds the connection free commits alone, as before, so nothing waits to be collected.

`tests/bench/bench.cs`, writes one by one against grouped, on the development PC (medians; 3 interleaved rounds on all CPUs, 2 with `--cpus=4`):

| Scenario | One by one | Grouped | Change |
|---|---|---|---|
| Create note: req/s | 10,359 | 16,663 | 1.61x better |
| Update own note: req/s | 11,616 | 23,926 | 2.06x better |
| Create note on 4 CPUs: req/s | 8,957 | 10,705 | 1.20x better |
| Update own note on 4 CPUs: req/s | 8,297 | 9,295 | 1.12x better |

The median latency halved. After this run the SQL text also moved out of the lock; the table in section 3 has that build (22,919 creates and 22,987 updates a second, 3.3x and 3.5x PocketBase's).

**What must stay true, and is checked** (`tests/probe/write-group-probe.mjs`, `tests/unit/Database/WriteGateTests.cs`): an error undoes only its own write; with a full disk exactly the writes that were answered are stored; a killed server keeps every create it had answered (13,926 in the last run, 0 missing).

### 3.7 Realtime delivery (C2, 2026-12-22)

With an auth rule, each of 1,000 clients costs a query before an event goes out. PocketBase checks its clients in chunks of 300 at a time, and so did SmrutiBase, so most of the median delay was the queries of one chunk in a row. Now the chunks are as small as the CPUs allow (30 to 300 clients). Public rules need no query and keep chunks of 300.

`--only=realtime`, 8 interleaved rounds, medians:

| Metric | Before | Now | Change |
|---|---|---|---|
| Auth rule, 1,000 clients: p50 | 5.8 ms | 4.3 ms | 1.36x better |
| Auth rule, 1,000 clients: p99 | 17.9 ms | 17.5 ms | same |
| Public, 1,000 clients: p50 | 3.5 ms | 3.7 ms | same (the rounds overlap) |

- **Why p50 depends on the run:** the same build gives 5.7 ms (auth rule) and 4.8 ms (public) at the end of a full run, and 5.8 and 3.5 ms in a run of realtime alone, where the server has just started. Single rounds went from 2.7 to 10.7 ms. So compare realtime only within one run, with 8 rounds or more.
- In this run the public chunks were small too, and the server used 19% more CPU. The final build keeps them at 300.

### 3.8 File downloads (2026-12-22)

The full run in section 3 showed a slowdown nobody had measured: downloads had gone from about 12,950 requests a second on 2026-12-08 to 7,729. The cause was the storage port of 2026-12-19: like PocketBase, each download opened the file's `.attrs` file to read its content type, and asked the disk for the same facts several times. Now the type is remembered while the file keeps its time and size, and a download opens one file (`Core/Blob/FileBlob.cs`, `Core/GoOs.cs`).

| Run (5 interleaved rounds, medians) | Left | Right | Change |
|---|---|---|---|
| Before against now: req/s | 5,088 | 7,801 | 1.53x better, faster in every round |
| PocketBase 0.43.3 against now: req/s | 2,901 | 5,008 | 1.73x better, faster in 4 of 5 rounds |

**These two runs are not clean:** another program was rendering video on the PC, so both columns are slower than in section 3. The ratios count, not the absolute numbers. The quiet run of 2026-12-23 (section 3) gives 7,915 against 9,966 (1.26x better, with 1.89x less CPU). If someone edits an `.attrs` file by hand, the server keeps the old type until the file itself changes or the server restarts.

### 3.9 The rate limiter's cost (C4, 2026-12-22)

The limiter made three objects and one address lookup per request that it didn't need; they are gone (`Api/RateLimits.cs`), with the same answers (`ratelimit-probe.mjs`, 96 lines identical). The first runs for it were disturbed by the video rendering. Measured again on the quiet PC on 2026-12-23 (`--only=view --rateLimits=B`, the same build with the limits off and on, 6 rounds): the guest view does 112,894 against 110,941 requests a second, the view with a token 79,610 against 80,049, and the view of an own note 64,738 against 62,721. That is 1 to 3%, with overlapping rounds, where section 3.1 had up to 5%.

### 3.10 Updates of one record at the same time (C7, 2026-12-23)

PocketBase reads a record, changes it and writes every column back. When two updates of one record overlap, the later one puts back the old value of everything it didn't change, so counters, added files and even fields the other request never named are lost. SmrutiBase did the same until now. The answers still say 200, so an app doesn't notice.

Now an update writes only the fields that were set, and only if the row still holds what the record was read with. If it doesn't, the record takes the stored values, its modifiers (`count+`, `docs-`) are applied to them again, the field's limits are checked again, and it is written, all while the one writer is held (`Core/RecordChanges.cs`, `RecordStore.UpdateAsync`).

`node tests/probe/concurrent-updates-probe.mjs pb|sb`, Windows x64, one run of each server:

| All requests at once, on one record | PocketBase 0.43.3 | SmrutiBase |
|---|---|---|
| 500 `likes+: 1`, starting at 5 | 23 | 505 |
| 60 orders of `stock-: 1` with a stock of 10 and `min: 0` | all 60 accepted, the stock says 3 | 10 accepted, 50 refused, the stock says 0 |
| 20 uploads with `docs+`, one file each | 1 file on the record | 20 |
| 40 select values with `tags+` | 3 | 40 |
| 30 relations with `+topics` | 2 | 30 |
| 200 likes counted by an `onRecordAfterCreateSuccess` hook | 6 | 200 |
| 3 requests that each set another field | 1 of 3 kept | 3 of 3 |

PocketBase's numbers change from run to run; it lost updates in each of these lines in every run. All 18 checks pass on SmrutiBase twice: on a plain collection, and on one with an `onRecordValidate` hook of its own, which then sees the stored values.

**What it costs:** nothing that can be measured. `bench.cs --only=update`, the build before against this one, 8 rounds on the quiet PC (2026-12-23): 20,390 against 21,446 updates a second, p99 4.9 against 4.3 ms, 690 against 673 ms of CPU per 1,000 updates, with overlapping rounds. Two earlier runs beside another program showed 10 to 22% more CPU; that was the other program.

**What stays as in PocketBase:** hooks before the write (`onRecordUpdate`, `onRecordUpdateRequest`) and API rules see the values as they were read, and `record.set("count", record.get("count") + 1)` still loses updates. Use `count+`. A check that must hold belongs in the field's own limits or in `onRecordValidate`.

### 3.11 Memory when more JavaScript handlers run than the pool has VMs (C9, 2026-12-24)

A handler that finds every pooled VM busy (`--hooksPool`, 15 by default) runs in a one-off VM, which ends with the call. In 0.1.0 the modules that `require` had loaded (`console`, `process`) were never freed, and one value left keeps a whole VM's memory, so the server grew with each such call. `tests/probe/vm-memory-probe.mjs` sends 8 requests at a time to a handler that sleeps 1 ms, with a pool of 2 (Windows 11, x64, one run, private memory):

| Requests so far | SmrutiBase now | SmrutiBase 0.1.0 | PocketBase 0.43.3 |
|---|---|---|---|
| start | 30 MB | 29 MB | 56 MB |
| 4,000 | 44 MB | 257 MB | 72 MB |
| 8,000 | 45 MB | 429 MB | 75 MB |
| 12,000 | 45 MB | 600 MB | 80 MB |
| 16,000 | 46 MB | 805 MB | 83 MB |

A server whose handlers never fill the pool wasn't affected. The binding checks now make hooks VMs with the whole JavaScript API, run scripts in them and require that nothing is left when they end.

## 4. Admin UI

The admin UI is an Angular 22 app in `src/admin-ui/`, brotli-compressed and embedded in the binary, served at `/_/`. It has:

- superuser sign-in
- a collections list, and a collection editor for fields (each type's options, their order), indexes and rules; view collections with a SQL query box and "Try the query"; for auth collections, `authRule`, `manageRule`, password sign-in with its identity fields, token lifetimes, multi-factor sign-in, the one-time password's lifetime and length, OAuth2 providers (with Apple's client-secret generator) and mapped fields
- a records table with filter, sort, paging, a column chooser and delete for the ticked records, and a create/edit/duplicate dialog that generates inputs per field type, including a record picker for relations, file uploads with thumbnails, geoPoint with a map (2026-12-26, B50) and, for editor fields, a rich text editor (B48); for accounts, the verification and password-reset emails and a sign-in token; view records open read-only
- an API preview for each collection (2026-12-26, B46): how an app calls it, in JavaScript, Dart and curl, with the collection's own fields, rules and sample answers. Every JavaScript and curl example is run by a probe
- a collections overview (2026-12-26, B47): a diagram with a line for each relation, and one rule at a time across all collections
- request logs with filter, errors-only, an hourly chart, each entry's data, and Delete all entries
- a SQL console (2026-12-23, B37)
- backups and crons
- collections import and export: the export as JSON (copy or download, without timestamps), and an import from pasted text or a file, with a review of what it creates, changes and deletes (`deleteMissing`) before it runs
- settings, including mail (sender, SMTP with a test-email button), rate limits, the backup schedule and S3; for auth collections, the email templates and the OTP and new-device alert switches
- the public pages the default email templates link to: confirm verification (with Resend), set a new password, confirm an email change; and "Forgotten password" on the sign-in page

**Size cost:** the binary grew from 14,567,936 to 14,676,480 bytes (+106 KB) on win-x64.

**Load cost, headless Chrome 158** (`tests/admin/admin.mjs`, 5 cold-cache loads per server, interleaved, median):

| Admin UI `/_/` | PocketBase | .NET |
|---|---|---|
| Cold load to sign-in form | 89–149 ms | 68–93 ms |
| Sign-in to collections list | 78–86 ms | 73–88 ms |
| Bytes transferred to sign-in form | 592 KB | 98 KB |
| Requests to sign-in form | 14 | 5 |
| Bytes including the collections list | 646 KB | 130 KB |

(Ranges are the medians of five separate runs on a quiet PC. The last, 5 loads per server on 2026-12-26 after B48, gave 149 against 93 ms for the cold load, and 78 against 88 ms from sign-in to the collections list. The bytes are from that run too; before B37 they were 93 and 110 KB. The collection editor, the record dialog, the record picker, the API preview, the collections overview and the rich text editor load when they are first opened.)

**Functional walk-through of the .NET admin UI.** Every action is confirmed through the REST API:

| Step | Result |
|---|---|
| Sign in | pass |
| Open a collection: rows shown = API count | pass |
| Filter | pass |
| API preview (B46): the collection's rule and fields, the three languages with the arrow keys, the example copied, "Batch" marked as off until it is on, and nothing wider than a phone's screen | pass |
| Collections overview (B47): a table for each collection and a line for each relation, with and without the system's; seven rules as the API has them | pass |
| Create a record in the dialog | pass |
| Delete a record | pass |
| Logs page lists requests | pass |
| Create a backup | pass |
| Create a collection with a field | pass |
| Auth options: an identity field without a UNIQUE index is refused with PocketBase's message, then a `manageRule` and an auth token lifetime save | pass |
| OAuth2: a new provider without a client secret is refused with PocketBase's message, then GitHub saves and `auth-methods` lists it | pass |
| OAuth2: Apple's client secret generator shows the server's validation error, then fills in a secret whose ES256 signature verifies; Apple saves and `auth-methods` lists it | pass |
| A saved collection (B49): whoever opens another page while the list loads stays there | pass |
| Settings: an invalid URL is refused with PocketBase's message, then valid values save | pass |
| Backups: restore in the UI; a note added after the backup is gone | pass |
| Backups: upload, download link, delete | pass |
| A superuser's own new password: the page leads to the sign-in with the reason, and takes the new password (B100) | pass |
| Backups: one made by PocketBase is restored; the page leads to the sign-in, where PocketBase's superuser gets in (B67) | pass |
| Lists: a late answer to an earlier question is dropped: another collection opened, a log filter, a search in the relation picker (B68) | pass |
| Settings: batch refused while off; enabled in the UI; a batch create then works | pass |
| Settings: rate limits (B35): an empty rule is refused with PocketBase's message; with 2 requests a minute for guests, the third gets a 429; removed and off again, no limit | pass |
| Settings: automatic backups (B35): a weekly and a custom schedule reach the API and the cron jobs, the Backups page shows them, then off again | pass |
| Settings: S3 for files and for backups saved, both test buttons pass, a record file and a backup reach the fake S3 buckets, then S3 is switched off | pass |
| Mail settings: SMTP saved against a fake SMTP server (the password never comes back), then the test-email button sends a password-reset email | pass |
| Email templates: a new verification subject saved on the users collection is used by the next verification email; the other templates stay as they were | pass |
| Email links: a token without claims is refused on the page; the links in the emails verify the user, set a new password (the user then signs in with it) and change the email after the password is typed | pass |
| Superuser "Forgotten password": the recovery email arrives and its link opens the new-password form | pass |
| Edit a collection (B13): rename it and a field, the record keeps its value under the new name; then remove the field | pass |
| Field options (B37): a new collection with a select, a relation and limits; then an option and the order of the fields changed | pass |
| Indexes (B37): a unique index is added and enforced, follows a renamed field; another goes with a removed field | pass |
| "Try the query" on a view (B37): the server's reason, then the fields and sample rows | pass |
| Auth options (B37): one-time password, multi-factor sign-in with a rule, all tokens made invalid (the old one gives 401) | pass |
| Record dialog (B37): a relation picked from a searched list, then the record duplicated | pass |
| Records table (B37): a hidden column stays hidden after a reload; the ticked records are deleted | pass |
| Account actions (B37): a token for a user signs in as that user and can't be renewed | pass |
| SQL console (B37): rows, an error, a change that the API shows, the earlier queries | pass |
| Logs (B37): an entry opens with its data, then every entry is deleted | pass |
| Delete a collection (B37): only once its name is typed; one in use shows the reason | pass |
| Rich text (B48): a heading, bold text, a list in a list, a link, a picture from a collection and a table typed in the editor are stored as clean HTML; an address that would run code is refused | pass |
| Rich text (B48): a text with unknown markup and scripts is the same to the last character after saving another field, and none of its scripts ran; pasted text loses its styles and scripts; the dialog fits a phone | pass |
| Map (B50): a pasted link, a click, dragging the map and the pin, and the keyboard give the point that is stored; nothing is loaded before the map is open, and the credit stays in sight | pass |
| On a phone with a larger font (B51): 15 pages and dialogs, none is too wide | pass |
| Browser console errors | none |

The test found and fixed two real bugs:

1. `/_/` redirected to itself forever. ASP.NET Core routing ignores a trailing slash, so the `/_` redirect route also matched `/_/`.
2. The record dialog closed before saving. A `<form method="dialog">` closes on submit, which destroyed the component before the save finished. The list didn't refresh, and validation errors could never be shown.

## 5. Frontends: HTML, Angular, React, Vue, Svelte

`tests/frontends/` holds one small app per framework, each built with its own current toolchain:

| Framework | Version | Build tool |
|---|---|---|
| Angular | 22.3 | Angular CLI |
| React | 19.3 | Vite 8 |
| Vue | 3.5 | Vite 8 |
| Svelte | 5.60 | Vite 8 |
| Plain HTML | — | ES module, no build |

Every app runs the same 16 steps through the official PocketBase JS SDK in headless Chrome:

1. Health check
2. Sign up (the email is hidden from guests)
3. Sign in
4. Realtime subscribe
5. Create a record with a PNG drawn on a canvas and uploaded
6. Realtime create event arrives
7. List with a filter on a JSON path
8. View with `expand` (owner's email shown)
9. Update with `priority+`
10. Realtime update event arrives
11. Load a 100x100 thumbnail through `<img>`
12. Auth refresh
13. Delete
14. Realtime delete event arrives
15. Unsubscribe
16. Signed out, the user sees 0 records

Each app runs same-origin (served from the backend's public folder) and cross-origin (served from another port, so CORS applies).

| Frontend | Bundle (brotli) | PocketBase same-origin | PocketBase CORS | .NET same-origin | .NET CORS |
|---|---|---|---|---|---|
| HTML (no build) | 12.0 KB | FAIL* | 16/16 | 16/16 | 16/16 |
| Angular 22 | 41.4 KB | 16/16 | 16/16 | 16/16 | 16/16 |
| React 19 | 67.2 KB | 16/16 | 16/16 | 16/16 | 16/16 |
| Vue 3 | 32.7 KB | 16/16 | 16/16 | 16/16 | 16/16 |
| Svelte 5 | 23.7 KB | 16/16 | 16/16 | 16/16 | 16/16 |

\* PocketBase served `pocketbase.es.mjs` as `text/plain`, and browsers refuse to run module scripts with that type. Go reads MIME types from the Windows registry, and on this machine another program had registered `.mjs` as `text/plain`. So PocketBase's behaviour depends on what else is installed on the machine. The .NET server has its own built-in MIME table, so it doesn't.

**Verdict:** any frontend that can use PocketBase's JS SDK works unchanged with the .NET server: plain HTML, Angular, React, Vue and Svelte were all tested, and the SDK is the same one.

## 6. Embedded database: is there something better than SQLite?

SQLite in WAL mode lets many readers run alongside **one writer at a time**. PocketBase works the same way. The question was whether an embeddable engine (in-process, shipped inside the app, no separate server, no hosted service) does better.

### 6.1 Candidates considered

| Engine | Kind | Licence | Usable from .NET | Several writers at once | Ships inside the app | Verdict |
|---|---|---|---|---|---|---|
| **SQLite** (Microsoft.Data.Sqlite, bundled `e_sqlite3`) | SQL, single file | public domain | yes, official | no (WAL: many readers, 1 writer) | 1.9 MB, 29 OS/CPU targets incl. Alpine and 32-bit ARM | **keep** |
| **Turso** (Rust rewrite of SQLite, MVCC) | SQL, SQLite file format | MIT | yes (`Turso.Data.Sqlite.Provider` 0.8.3, Native AOT static link) | **yes**: `BEGIN CONCURRENT`, conflicts detected per row | 15 MB, 11 targets (no Alpine/musl, no 32-bit ARM) | **watch**: benchmarked below; not ready for this use yet |
| **Firebird 5.0.4 embedded** | SQL, single file | IDPL/IPL (MPL-style) | yes (FirebirdClient 10.3.4) | yes (classic MVCC) | about 44 MB of native files incl. 27 MB ICU data; no Windows ARM64, no Alpine; macOS only as an installer | **no**: benchmarked below, and its embedded mode **cannot run under Native AOT** (driver uses Reflection.Emit) |
| **DuckDB** 1.5 | SQL, column store (analytics) | MIT | yes (DuckDB.NET) | optimistic | 36.7 MB, 5 targets | **no**: benchmarked below; built for analytics, slow at single-row writes |
| **LiteDB** 5 | documents, single file | MIT | yes (managed C#) | no (one lock) | 0.5 MB, everywhere | **no**: benchmarked below; slower, no SQL |
| libSQL (Turso's C fork of SQLite) | SQL | MIT | no official local .NET driver | no (same writer model as SQLite) | — | no: Turso says its effort has moved to the Rust engine above |
| SQLite `BEGIN CONCURRENT` / `hctree` branches | SQL | public domain | only with a custom native build | yes (experimental) | — | no: not in any SQLite release |
| SQLCipher | SQLite + encryption | BSD | yes | no | — | possible add-on later; same writer model |
| RocksDB, LMDB, FASTER, redb/sled | key-value only | various | partly | RocksDB yes, LMDB no | — | no: no SQL, indexes or query engine; we would be writing a database |
| Embedded PostgreSQL binaries / PGlite | SQL | PostgreSQL / Apache | as a child process / JS only | yes | 30+ MB and a separate process (PGlite: one connection, WASM) | no: not in-process; a second process to manage on every server |
| MySQL embedded (`libmysqld`) | SQL | GPL | — | — | — | no: removed in MySQL 8.0 |
| Berkeley DB | key-value / SQL | AGPL | — | yes | — | no: AGPL doesn't fit an MIT program that others build on |
| SurrealDB embedded | multi-model | BSL 1.1 | no .NET embedding | yes | — | no: BSL licence restrictions, no .NET |
| SQL Server LocalDB, ESENT | SQL / ISAM | Microsoft | yes | yes | Windows only | no: Windows only |
| RavenDB embedded, Realm, ObjectBox | documents/objects | commercial or mixed | partly | — | — | no: licence or platform limits; Realm Device Sync is deprecated |

### 6.2 Measured: the same OLTP workload on every engine

`tests/dbbench/dbbench.cs` runs a PocketBase-style workload: one transaction per request, a 300-byte row, and an index on (owner, created).

- **Engines:** each runs in its own process, 3 rounds with the engine order rotated each round, median of 3, on a fresh database each round. Durability matches across engines: SQLite and Turso use `synchronous=NORMAL` (Turso defaults every connection to FULL, which I switched off), and Firebird uses its default forced writes.
- **Workloads:** each runs for 3 s. They cover 1, 8, 32 and 64 concurrent writers, random-row updates, reads by id, "newest 20 for an owner" lists, and a mix of 90% lists and 10% inserts.
- **Correctness:** after every run the row count is checked: no engine lost a row.

Medians of 3 rounds. Single-row commits or reads per second (higher is better), with p99 latency where it matters:

| Engine / setup | Insert, 1 writer | 8 writers | 32 writers | 64 writers (p99) | Update, 32 writers | Read by id, 32 readers | List 20, 32 readers | Mixed 90/10, 32 threads (p99) | 20k rows on disk |
|---|---|---|---|---|---|---|---|---|---|
| **SQLite WAL, NORMAL, one writer behind a lock** (the prototype and PocketBase) | 20,476 | 19,496 | 19,202 | 19,056 (6.7 ms) | 34,121 | 429,944 | 397,152 | 44,236 (13.1 ms) | 9.5 MB |
| SQLite WAL, FULL (fsync every commit) | 4,280 | 4,277 | 4,298 | 4,338 (541 ms) | 4,840 | 474,373 | 372,755 | 33,566 (15.8 ms) | 9.5 MB |
| **SQLite WAL, NORMAL, group commit** (one writer thread batches waiting writes, savepoint per request) | 11,317 | 25,976 | 32,601 | **34,563** (12.1 ms) | 36,912 | 473,131 | 485,778 | 37,864 (3.4 ms) | 9.5 MB |
| SQLite WAL, NORMAL, every thread its own connection + busy_timeout | 20,614 | 18,588 | 17,299 | 14,547 (3.3 ms) | 33,232 | 464,518 | 476,590 | 46,320 (0.4 ms) | 9.5 MB |
| Turso 0.8.3, WAL, one writer | 14,403 | 13,549 | 13,395 | 13,531 (7.4 ms) | 20,557 | 465,670 | 302,735 | 30,093 (15.9 ms) | 9.5 MB |
| Turso 0.8.3, MVCC, `BEGIN CONCURRENT` | 21,429 | 35,774 | 2,378 | 1,086 (198 ms) | 2,726 | 238,557 | 123,201 | 54,362 (3.7 ms) | 9.5 MB |
| **Turso 0.8.3, MVCC, at most 8 writers at once** | 21,103 | **38,018** | 29,510 | 30,997 (21.4 ms) | **57,205** | 249,160 | 125,511 | **63,860** (2.7 ms) | 9.5 MB |
| Firebird 5.0.4 embedded (multi-writer) | 3,856 | 11,370 | 11,428 | 10,560 (10.8 ms) | 11,922 | 73,646 | 7,117 | 7,719 (10.4 ms) | 14.2 MB |
| LiteDB 5.0.21 | 7,339 | 8,515 | 8,794 | 8,524 (63.2 ms) | 20,381 | 263,805 | 1,670 | 1,059 (57.3 ms) | 14.5 MB |
| DuckDB 1.5.6 | 1,492 | 2,699 | 2,675 | 2,616 (55 ms) | 3,337 | 7,780 | 1,722 | 1,079 (57 ms) | 2.8 MB |

Turso's MVCC numbers come with costs the throughput column hides:
- It **retried constantly**. At 8 writers it needed 519,000–642,000 retries for about 110,000 committed inserts, roughly 5 retries per commit, even though every insert wrote a different row.
- **Some transactions starved.** Under the cap, 13–49 inserts per workload got "database is locked" 10,000 times in a row and gave up.
- **Without a cap it collapses** once writers outnumber CPU cores: 1–2k commits/s while burning every core. A separate probe showed 145k commits/s at 8 threads and 2.5k at 32, on a 28-thread CPU.

### 6.3 Decision

**SQLite stays.** The reasons:

1. **The single writer is not the limit here.** One writer commits about 19,000–20,000 single-row transactions per second here, whether 1 or 64 clients are writing. That's over 1.6 billion writes a day. The HTTP create path, with auth, rules, validation and the response, reaches 22,900 req/s since writes that queue share a transaction (section 3.6), and one transaction for each would be the limit then.
2. **Group commit raises the ceiling when it's needed.** It's measured above: 1.7–1.8x more commits under 32–64 concurrent writers, with p99 of 10–12 ms against 6–7 ms for the plain lock. It costs latency and throughput when there's no contention (11k vs 20k commits/s with 1 writer), so the server batches only when writes are queuing (`Core/WriteGate.cs` since 2026-12-22, section 3.6).
3. **Turso is the one to watch, not to adopt yet.**
   - It's the only engine that beat SQLite on concurrent writes, and only with a concurrency cap.
   - It reads 2–3x slower.
   - Its .NET provider is 0.x.
   - Its own manual lists no views (PocketBase's view collections need them), no triggers, no savepoints, no VACUUM and no multi-process access.
   - It has no Alpine (musl) or 32-bit ARM builds.

   Its file format is SQLite's, so switching later stays possible.
4. **Firebird** handles concurrent writers but was slower than SQLite even at 64 writers, and 3–55x slower at reads. It adds 44 MB of native files, and its .NET embedded mode can't run in a Native AOT binary.
5. **`synchronous=NORMAL` in WAL mode** (PocketBase's setting too) survives an app crash. It can lose only the last commits on a power cut or OS crash. FULL costs 4.7x in write throughput. It should become a documented setting, not a code change.



## 7. Cross-platform

All of this runs on GitHub-hosted runners through `.github/workflows/matrix.yml`:

- Each target builds the Angular admin UI, publishes the Native AOT binary on its own OS and CPU (zero trim/AOT warnings required), and runs the unit tests, the probes (both since 2026-12-24; before, the crypto checks) and the SDK compatibility suite.
- On targets with a browser, it also runs the 5 frontends and the admin UI.
- Finally, a short benchmark: 1 round, 1.5 s per scenario, 2,000 notes, 100 realtime clients.

Runners are small, shared machines (2–4 vCPUs), so the benchmark only shows direction, not capacity.

### 7.1 Six OS/CPU targets

**Latest run with every target: 2026-12-24** (the code of version 0.1.0, [run of 2026-12-24](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868)). Every target passed the SDK suite 487/487, the crypto checks, the 179 engine checks and the sample 12/12. The JavaScript hooks suite gave its 1 known difference and no other (188/189, and 192/193 on Windows).

| Target | Runner image | Binary | SDK compat | Frontends, .NET (10 runs) | Admin UI (39 steps) | Create note, req/s (PocketBase → .NET) | Auth list filter+sort, req/s | bcrypt sign-in | Peak memory (PocketBase → .NET) | Startup |
|---|---|---|---|---|---|---|---|---|---|---|
| Linux x64 | `ubuntu-24.04` | 25.8 MB | 487/487 | 10/10 | 39/39 | 4,110 → 11,549 (2.8x) | 2,848 → 9,912 (3.5x) | 1.07x faster | 593 → 143 MB | 32 → 39 ms |
| Linux ARM64 | `ubuntu-24.04-arm` | 26.2 MB | 487/487 | not run (no Chrome build for Linux ARM64) | not run | 3,001 → 7,411 (2.5x) | 2,663 → 7,527 (2.8x) | 1.05x faster | 321 → 138 MB | 44 → 42 ms |
| macOS ARM64 | `macos-26-arm64` | 24.2 MB | 487/487 | 10/10 | 39/39 | 2,135 → 3,924 (1.8x) | 1,408 → 5,864 (4.2x) | 1.70x faster | 232 → 127 MB | 42 → 82 ms |
| macOS Intel | `macos-15` | 25.6 MB | 487/487 | 10/10 | 39/39 | 755 → 2,244 (3.0x) | 682 → 1,779 (2.6x) | 1.87x faster | 107 → 114 MB | 476 → 387 ms |
| Windows x64 | `windows-2025-vs2026` | 28.2 MB, SQLite inside | 487/487 | 10/10 | 39/39 | 118 → 1,811 (noise, see below) | 1,626 → 7,094 (4.4x) | 1.19x slower | 423 → 109 MB | 75 → 61 ms |
| Windows ARM64 | `windows-11-vs2026-arm64` | 28.4 MB, SQLite inside | 487/487 | 10/10 (Edge) | 39/39 | 2,003 → 4,654 (2.3x) | 3,969 → 13,385 (3.4x) | 1.14x slower | 1,063 → 134 MB | 49 → 55 ms |

- **Speed:** no request path was slower than PocketBase's on any target, except bcrypt sign-in on Windows. This is one short round on shared machines, so it shows direction only. On Windows x64 the create figure is noise: PocketBase's slowest requests took 6 seconds there.
- **Not better:** SmrutiBase started more slowly on Linux x64, macOS ARM64 and Windows ARM64, and used slightly more peak memory on macOS Intel.
- **Both Windows jobs needed a [second run](https://github.com/TejpallPathak/smrutibase/actions/runs/51489127547) for the JavaScript hooks suite.** In the first one PocketBase's file watcher reported a change in the freshly checked-out hooks folder, and that message landed in the compared output. SmrutiBase's answers were right. The suite now runs its scenario without the watcher, which has a test of its own, and both targets then passed.
- PocketBase failed the plain-HTML same-origin frontend on both Windows targets, as always (section 5).
- **The code of version 0.1.1** had a [run with every target](https://github.com/TejpallPathak/smrutibase/actions/runs/51532946055) the same day. Every target passed, except for one step on macOS Intel: the binding checks' own program didn't link ("ld: unaligned pointer(s)", the known problem below). The server and the sample passed there, because the library's build file carries the linker flag; the check program now imports that file too.
- **Every probe on every system:** the 70 probes (one for each feature, compared with PocketBase) pass on all six targets, macOS and Windows in the [run of 2026-12-24 with the final code of 0.1.1](https://github.com/TejpallPathak/smrutibase/actions/runs/51608735953), Linux x64 in the CI of `main`, Linux ARM64 in the run before it, one commit earlier. The final run had one failure, in the admin UI test on macOS Intel: the test took the "Saved." of an earlier save for the answer to its click, and asked the API before the save had arrived. The page was right; the test now waits for the server's answer.
- **The code with automatic HTTPS** (B52) had a [run with every target](https://github.com/TejpallPathak/smrutibase/actions/runs/51921493942) on 2026-12-26. Both Linux distro jobs, Linux x64 and Windows x64 passed everything. The others showed four things, and a [second run](https://github.com/TejpallPathak/smrutibase/actions/runs/51932073664) the same day, with the three ARM64 targets and macOS Intel, tried the corrections:
  - one of the 80 probes failed on the three ARM64 targets: a number too large for 64 bits becomes another one there, in PocketBase too (B56). It passed in the second run;
  - one step of the admin UI test failed on macOS ARM64: a click on "+ New" was lost while a saved collection's page was loading (B49). It passed in the second run;
  - automatic HTTPS failed on macOS Intel, whose key store took 6 to 13 seconds for each certificate (section 2). In the second run 57 of 58 checks passed: one of 60 visitors at the same moment waited more than the 20 seconds that the test allowed. It now waits longer than the server does;
  - PocketBase failed the plain-HTML same-origin frontend on Windows, as always (section 5).
- **The second run also had six new probes**, 86 in all. Windows ARM64 passed all of them. Linux and macOS passed 82: the other four showed how files, folders and programs differ there, and what a mail server's unknown name is called (B54, B56). That is corrected, with unit tests. In a [third run](https://github.com/TejpallPathak/smrutibase/actions/runs/51938983589) the same day, all 86 probes and every other suite passed on Linux ARM64, macOS ARM64 and macOS Intel, and in the pull request's CI on Linux x64. The Linux distro images [passed with it](https://github.com/TejpallPathak/smrutibase/actions/runs/51997192032) too, on x64 and ARM64; their JavaScript route did not try `$os.openRoot` yet.
- **The code of B57 to B59, with 89 probes,** had [two](https://github.com/TejpallPathak/smrutibase/actions/runs/52010579981) [runs](https://github.com/TejpallPathak/smrutibase/actions/runs/52015014309) on 2026-12-27. The first one passed everything on the Linux distro images, x64 and ARM64, and found two differences on ARM64 and macOS: a number too large for a small flag (B58), and which mistake of a certificate is named first (B57). In the second one Linux ARM64, macOS ARM64 and macOS Intel passed everything; on Windows ARM64 one probe failed, because JavaScript's dates were an hour off there (B60). With that corrected, Windows ARM64 and macOS ARM64 passed everything in a [third run](https://github.com/TejpallPathak/smrutibase/actions/runs/52020020285).
- **The code of version 0.2.0, with 91 probes,** had a [run with every target](https://github.com/TejpallPathak/smrutibase/actions/runs/52069579480) on 2026-12-27. Windows x64, macOS Intel and the Linux distro images, x64 and ARM64, passed everything. On Linux, macOS and Windows ARM64 one line of one probe differed, a byte made of a number that is too large (B62), and on Linux x64 two lines that depended on chance in the tests (T7). All other suites passed everywhere. With these corrected, Linux x64 and the three ARM64 systems passed everything in a [second run](https://github.com/TejpallPathak/smrutibase/actions/runs/52073212448).
- **The code of version 0.2.1, with 94 probes,** passed everything on 2026-12-28: Linux ARM64, macOS ARM64, Windows ARM64 and the Linux distro images, x64 and ARM64, in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/52171289498), and Linux x64 in the pull request's CI.
- **The code of version 0.2.2, with 100 probes,** passed everything on 2026-12-28: Linux ARM64, macOS ARM64 and Windows ARM64 in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/52259451409), the Linux distro images, x64 and ARM64, in [another](https://github.com/TejpallPathak/smrutibase/actions/runs/52353924920), and Linux x64 in the [pull request's CI](https://github.com/TejpallPathak/smrutibase/actions/runs/52257509576).
- **The code of version 0.2.4, with 112 probes and 21 kinds of random requests,** ran on 2026-12-29 in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/52512571656): Linux ARM64, Windows ARM64 and the Linux distro images, x64 and ARM64, passed everything, and so did Linux x64 in the [pull request's CI](https://github.com/TejpallPathak/smrutibase/actions/runs/52450314177). On macOS ARM64 one of the 112 probes failed, on PocketBase's side: the test cut a token in an email short, where a long line broke in front of a `--` (`tests/tools/smtp.test.mjs` holds the case). Everything else passed there. With the corrected test, macOS ARM64 passed all 112 probes and every other suite on 2026-12-30, in a [run of its own](https://github.com/TejpallPathak/smrutibase/actions/runs/52622081523).
- **The code of version 0.2.3, with 107 probes and the random requests,** passed everything on 2026-12-29: Linux ARM64, macOS ARM64, Windows ARM64 and the Linux distro images, x64 and ARM64, in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/52397959414), and Linux x64 in the [pull request's CI](https://github.com/TejpallPathak/smrutibase/actions/runs/52395987665).
- **The code of version 0.2.5, with 119 probes and 26 kinds of random requests,** passed everything on 2026-12-31: Linux ARM64, macOS ARM64, Windows ARM64 and the Linux distro images, x64 and ARM64, in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/52896958451), and Linux x64 in the [CI of `main`](https://github.com/TejpallPathak/smrutibase/actions/runs/52921560489).
- **The code of version 0.3.0, with 124 probes and 26 kinds of random requests, compared with PocketBase 0.44.0,** ran on 2027-01-01 in a [run of the matrix](https://github.com/TejpallPathak/smrutibase/actions/runs/53119276536): Linux ARM64, Windows ARM64 and the Linux distro images, x64 and ARM64, passed everything, and so did Linux x64 in the [pull request's CI](https://github.com/TejpallPathak/smrutibase/actions/runs/53123468772). On macOS ARM64 one line of one probe differed, because the test needed luck: two requests that it meant for one second fell into two, and a rate limit counts by the second. The test now repeats them until both are in one second; the server's code didn't change. With it, macOS ARM64 passed all 124 probes and every other suite in a [run of its own](https://github.com/TejpallPathak/smrutibase/actions/runs/53201240914).

**The run of 2026-12-08**, the code of B9 step 5 part 2 with the 408-step suite (macOS after the two fixes below):

| Target | Runner image | Binary (plus a 1.5–2 MB SQLite library) | SDK compat | Frontends, .NET (10 runs) | Admin UI (22 steps) | Create note, req/s (PocketBase → .NET) | Auth list filter+sort, req/s | bcrypt sign-in | Peak memory (PocketBase → .NET) | Startup |
|---|---|---|---|---|---|---|---|---|---|---|
| Linux x64 | `ubuntu-24.04` | 21.4 MB | 408/408 | 10/10 | 22/22 | 1,039 → 3,449 (3.3x) | 921 → 2,884 (3.1x) | 1.28x slower | 115 → 87 MB | 83 → 49 ms |
| Linux ARM64 | `ubuntu-24.04-arm` | 21.7 MB | 408/408 | not run (no Chrome build for Linux ARM64) | not run | 1,229 → 3,329 (2.7x) | 1,256 → 3,702 (2.9x) | 1.18x slower | 122 → 89 MB | 52 → 36 ms |
| macOS ARM64 | `macos-26-arm64` | 20.0 MB | 408/408 | 10/10 | 22/22 | 5,121 → 12,267 (2.4x) | 3,073 → 10,149 (3.3x) | 1.22x slower | 777 → 167 MB | 43 → 45 ms |
| macOS Intel | `macos-15` | 21.2 MB | 408/408 | 10/10 | 22/22 | 1,054 → 2,123 (2.0x) | 843 → 1,976 (2.3x) | 1.35x slower | 122 → 102 MB | 237 → 83 ms |
| Windows x64 | `windows-2025-vs2026` | 21.7 MB | 408/408 | 10/10 | 22/22 | 832 → 1,829 (2.2x) | 852 → 2,593 (3.0x) | 1.27x slower | 202 → 128 MB | 532 → 82 ms |
| Windows ARM64 | `windows-11-vs2026-arm64` | 22.0 MB | 408/408 | 10/10 (Edge) | 22/22 | 931 → 2,010 (2.2x) | 1,293 → 3,410 (2.6x) | 1.21x slower | 216 → 132 MB | 102 → 68 ms |

On all six targets, .NET was faster than PocketBase on every request path except bcrypt sign-in (1.18–1.35x slower) and used less peak memory. It started faster on five; on macOS ARM64 it took 45 ms against PocketBase's 43 ms. The admin UI showed no console errors. On Windows x64, PocketBase failed the plain-HTML same-origin frontend, as always (Go serves `.mjs` as `text/plain` there; section 5).

**macOS failed in the first of those runs, for two reasons.** Both are fixed, and both macOS targets then passed:
- **macOS ARM64: the crypto checks stopped.** The ES256 check (B7) compared `Signatures.cs`'s P-256 constants with `ECDsa.ExportExplicitParameters`, and Apple's crypto throws "Only named curves are supported on this platform". Fix: the crypto checks (now `tests/unit/Crypto`) compare the P-256 constants, and the P-256, P-384 and P-521 orders, with the published values (FIPS 186-4, SEC 2), and with the platform's explicit curves only where it can export them: on Windows, not on macOS, where all checks now pass.
- **macOS Intel: the publish didn't link** ("ld: unaligned pointer(s) for architecture x86_64"). .NET's own GSSAPI glue (`pal_gssapi.c.o`, from the HTTP stack that came with S3 in B5) holds a pointer that isn't 8-byte aligned, because Apple's GSS headers pack their structs to 2 bytes on x86_64 only, and the chained fixups that the linker uses by default can't encode that. Fix: `-Wl,-no_fixup_chains` is passed to the linker for `osx-x64` only. The NuGet package's build file carries it, so a developer's own server gets it too.

The earlier run (all six targets, the 109-step suite): Linux x64 108/109, create 1,212 → 8,052 req/s; Linux ARM64 942 → 3,572; macOS ARM64 2,001 → 5,405, bcrypt 1.88x faster (noisy); macOS Intel 1,025 → 3,077, bcrypt 1.35x slower; Windows x64 446 → 2,006; Windows ARM64 859 → 1,943. All six passed the frontends and the admin UI of that time (8 steps), and .NET used less peak memory on every target.

### 7.2 Linux distributions (minimal container images, nothing installed)

The smoke test (`tests/smoke/smoke.mjs`, official SDK; 11 steps in the run below) runs inside each image, against each Linux build and against PocketBase as the reference. The steps cover sign-in (JWT + bcrypt), sign-up, a file upload with MIME sniffing, a 100x100 thumbnail, list with filter, realtime events over SSE, logs and a zip backup. Since 2026-12-06 it has S3 steps, and since 2026-12-07 SMTP steps (15 in all): S3 over plain http and SMTP without TLS must work, and S3 over https or SMTP with TLS (where .NET loads TLS, which is OpenSSL 3 on Linux) must fail with a 400 while the server keeps running (D9).

**With 15 smoke steps (2026-12-08, two runs)** the results are the same as in the table below. The release builds passed again on 2026-12-24, on every image ([run of 2026-12-24](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868)):
- Build B passed 15/15 on all 12 glibc images, and build C 15/15 on both Alpine images. PocketBase passed 15/15 on all 14.
- Build A failed only where glibc is older than 2.34, as before (Ubuntu 20.04, Debian 11, AlmaLinux 8).
- Since the JavaScript engine is linked in, build A needs glibc 2.38: on 2026-12-24 it started on 5 of the 12 glibc images (Ubuntu 24.04, Debian 13, Rocky Linux 10, Fedora, openSUSE 15.6). A program you build on Ubuntu 24.04 has the same limit; the releases are build B.
- D9 holds:
  - Images without OpenSSL 3 (Ubuntu 20.04, Debian 11, `debian:12-slim`, AlmaLinux 8, Fedora) answered the https S3 and TLS SMTP steps with a 400. The answer was "TLS is not available: OpenSSL 3 (libssl.so.3) was not found on this system…", and the server kept running.
  - Images with OpenSSL 3 loaded it, then failed the TLS handshake against the plain test server, also with a 400.
- Build B against build A (1 run, 3 interleaved rounds each) agrees with the numbers below:
  - startup 62.4 → 49.8 ms and 44.0 → 39.2 ms;
  - every request path the same to 11% faster in the first run (the bare health check 1% slower), 2–12% faster in the second (bcrypt sign-in 6% slower: 22.5 against 21.3 req/s);
  - peak memory 87.7 → 88.5 MB and 144.4 → 140.3 MB.
- The old-CPU step found a bug: `smrutibase --help` opened the data folder before printing the usage, which failed in a folder owned by root. PocketBase skips its bootstrap for `-h`, `--help`, `-v` and `--version`; SmrutiBase now does too, and `tests/probe/terminate-probe.mjs` covers these flags (§2).

The first full run (all on GitHub's Ubuntu 24.04 x64 runner) tested three builds:

| Build | Built in | SQLite | Highest glibc it needs | Files to ship |
|---|---|---|---|---|
| A (the default build) | the Ubuntu 24.04 runner | NuGet library 3.53.4, beside the binary | 2.34 (the binary and `libe_sqlite3.so` alike) | `smrutibase` (13.4 MB) + `libe_sqlite3.so` |
| B | an AlmaLinux 8 container | 3.54.1, linked into the binary | 2.28 | `smrutibase` only (15.1 MB) |
| C | an Alpine container (musl) | 3.54.1, linked into the binary | none (musl) | `smrutibase` only |

| Image | glibc | Build A | Build B | Build C (musl) | PocketBase 0.43.0 |
|---|---|---|---|---|---|
| `ubuntu:20.04` | 2.31 | **fails**: needs glibc 2.34 | pass | – | pass |
| `ubuntu:22.04` | 2.35 | pass | pass | – | pass |
| `ubuntu:24.04` | 2.39 | pass | pass | – | pass |
| `debian:11-slim` | 2.31 | **fails**: needs glibc 2.34 | pass | – | pass |
| `debian:12-slim` | 2.36 | pass | pass | – | pass |
| `debian:13-slim` | 2.41 | pass | pass | – | pass |
| `almalinux:8-minimal` (RHEL 8 family) | 2.28 | **fails**: needs glibc 2.34 | pass | – | pass |
| `almalinux:9-minimal` (RHEL 9 family) | 2.34 | pass | pass | – | pass |
| `rockylinux:10-minimal` (RHEL 10 family) | 2.39 | pass | pass | – | pass |
| `fedora:latest` | newest | pass | pass | – | pass |
| `amazonlinux:2023` | 2.34 | pass | pass | – | pass |
| `opensuse/leap:15.6` | 2.38 | pass | pass | – | pass |
| `alpine:3.20` | musl | – | – | pass | pass |
| `alpine:latest` | musl | – | – | pass | pass |

Each "pass" is 11 of 11 smoke steps in that run, and 15 of 15 in the 2026-12-08 run. **Build B runs on every glibc distro tested, and build C on Alpine, like PocketBase.**

It took three CI runs and two fixes to get here:

1. **OpenSSL.** .NET's HMAC, SHA-256 and random numbers load the system's OpenSSL library at run time. Minimal images such as `debian:12-slim` have no OpenSSL ("No usable version of libssl was found"). Distros with OpenSSL 1.1 (Ubuntu 20.04, Debian 11, AlmaLinux 8) made the server abort. Fix: `src/SmrutiBase/Core/Crypto.cs` does SHA-256 and HMAC-SHA256 in C# and reads `/dev/urandom` on Linux. `tests/crypto` checks it against the FIPS 180-4 and RFC 4231 test vectors and against 5,000 random inputs through the platform implementation, on every CI target. It costs nothing measurable: "health with a user token" ran at 127k req/s (125k before), and "public view with a user token" at 100k (95k before).
2. **SQLite's glibc.** Even the AlmaLinux 8 build still failed on the three oldest distros, because the NuGet package's `libe_sqlite3.so` needs glibc 2.33/2.34 ("version `GLIBC_2.33' not found (required by /app/libe_sqlite3.so)"). Fix: link SQLite into the binary, built from the official amalgamation:
   - `tools/get-sqlite.mjs` downloads it and verifies the SHA3-256 hash that sqlite.org publishes (version pinned in `tools/sqlite/VERSION`).
   - `tools/sqlite/build-static.sh` compiles it with the same options the NuGet build reports (`tools/sqlite/options.txt`).
   - Publishing with `-p:SqliteStaticLib=<the .a>` links it in.

   The result is one file, like PocketBase. Without the switch, the build is unchanged.

**Speed with SQLite linked in** (Linux, same runner, 3 interleaved rounds, build A vs build B):
- Every request path was within ±12%, mostly in build B's favour. For example: create note 4,479 → 4,753 req/s; auth list with filter and sort 5,190 → 5,621; auth update 4,156 → 4,435.
- Server CPU per request was lower on every request path (by 1–16%).
- Realtime p99 moved both ways (2.2x better with an auth rule, 1.8x worse without), which is noise at this size (100 clients, 2 vCPUs).
- Startup: 45.6 → 33.3 ms.
- Peak memory: 124 → 137 MB.

So linking SQLite in has no measurable speed cost on Linux.

**Windows is different.** Linking SQLite in works on Windows too: one 16.3 MB `smrutibase.exe`, compat 108/109. But SQLite **3.54** itself is slower on Windows under concurrent load. Measured locally (28 logical CPUs, 3 interleaved rounds each, against the NuGet 3.53.4 DLL):
- Static 3.54.1 handled 25% fewer updates (7.5k vs 10.0k req/s) and 22% fewer file downloads (6.1k vs 7.8k).
- Static 3.53.4 matched the DLL (9.3k vs 9.7k, 7.9k vs 8.0k).

The 3.54.0 release notes say SQLite on Windows now uses Slim Reader/Writer locks instead of critical sections for its non-recursive mutexes. A scratch copy of 3.54.1 with critical sections restored (7 lines, never shipped) matched the DLL again: 10.0k vs 9.8k updates, 8.3k vs 8.3k downloads. So that change is the cause. Linux and macOS are not affected, according to the same notes. When the NuGet package moves to 3.54 or later, it will bring the same slowdown to every .NET app on Windows.

**Since A2 (2026-12-13) `smrutibase.exe` links SQLite 3.53.4 in** (decision D1): one file, built with MSVC from its own pin (`tools/sqlite/VERSION.windows`; the zip's `sqlite3.c` matches the SHA3-256 in sqlite.org's 3.53.4 release notes) by `node tools/build-sqlite.mjs`, which the server project links by default for win-* runtime ids. Measured on the development PC (Windows x64, MSVC 14.52):
- `PRAGMA compile_options` of the static build and of the NuGet `e_sqlite3.dll` are the same 50 lines but the compiler version (msvc-1952 vs msvc-1951).
- Size: `smrutibase.exe` 26,128,896 bytes, one file, against 24,534,528 bytes plus a 1,972,224-byte `e_sqlite3.dll` (26,506,752 in all): 377,856 bytes less to ship, because `/Gy /Gw` let the linker drop the SQLite functions the server never calls.
- Compat 460/460 on the one-file build; the sample packed with the static library is one 23.0 MB file, 12/12.
- **Win-arm64:** the matrix (2026-12-13) built SQLite 3.53.4 for ARM64 with MSVC on GitHub's `windows-11-arm` runner and linked it in. Publish 0 warnings, compat 460/460, sample one file 12/12 (23.3 MB), frontends and admin UI (Edge) pass.
- **Speed**, measured on mains power on the development PC (Windows 11 x64, 28 logical CPUs, `tests/bench/bench.cs` defaults: 5 interleaved rounds of 4 s, medians; about 13 minutes per comparison; 2026-12-13):

  | Request path | NuGet DLL 3.53.4 | static 3.53.4 | | static 3.53.4 | static 3.55.0 |
  |---|---|---|---|---|---|
  | create note: req/s | 12,384 | 12,457 (+1%) | | 12,889 | 12,244 (−5%) |
  | create note: p99 ms | 7.2 | 7.2 | | 7.0 | 8.2 |
  | auth update own note: req/s | 9,630 | 9,627 (same) | | 9,873 | 9,625 (−3%) |
  | file download: req/s | 12,710 | 12,700 (same) | | 12,779 | 12,569 (−2%) |
  | public view (guest): req/s | 148,747 | 140,314 (−6%) | | 148,576 | 144,721 (−3%) |
  | auth list, filter and sort: req/s | 11,640 | 11,668 (same) | | 11,997 | 12,204 (+2%) |
  | bcrypt sign-in: req/s | 295 | 296 | | 298 | 296 |
  | startup ms | 56 | 57 | | 53 | 59 |

  The two columns on the left are one comparison, the two on the right another. Linking SQLite in costs nothing: writes are equal, and the read paths move within the run-to-run noise (the same static 3.53.4 build gave 140k guest views/s in the first run and 149k in the second). SQLite 3.55.0 is still slower on Windows, mostly on writes (5% fewer creates, 3% fewer updates, a 17% higher create p99), so Windows keeps the 3.53 pin (D1). The gap is smaller than the 25% fewer updates measured with 3.54.1 above, which came from 3 rounds against the DLL in another session; this run compares the two static builds directly. An earlier attempt on battery was void (the same build's guest views went from 10.6k to 1.3k req/s between rounds).

**SQLite 3.55.0** (2026-12-07) still uses SRW locks on Windows (`InitializeSRWLock`, `AcquireSRWLockExclusive` in its `sqlite3.c`), so Windows keeps the 3.53 pin: the run above measured 3.55.0 at 5% fewer creates and 3% fewer updates than 3.53.4. Linux and macOS builds take the latest release: `tools/sqlite/VERSION` moved from 3.54.1 to 3.55.0 the same day (the tables above were measured with 3.54.1).

**So the releases are built like this:**
- **Linux x64:** build B (made in AlmaLinux 8, SQLite linked in), and build C for Alpine. Both are single files and run on glibc 2.28+ and on musl.
- **Linux ARM64:** the same build B, made in AlmaLinux 8 arm64 (A1). It needs only glibc 2.28.
- **Windows:** one file, with SQLite 3.53.x linked in (below). **macOS:** the SQLite library lies beside the program (D18). Both systems have stable system libraries, so there it is a packaging choice, not a compatibility problem.

**Linux ARM64 (A1, 2026-12-13, `ubuntu-24.04-arm`).** The server, the JS engine checks and the sample were built in AlmaLinux 8 arm64 with SQLite and QuickJS-ng linked in (`tools/release/build-linux.sh`). They were then run on 12 arm64 images beside the runner's own build (NuGet SQLite) and PocketBase:

| Build (arm64) | Needs | Smoke test (15 steps) |
|---|---|---|
| AlmaLinux 8 build (SQLite linked in) | glibc 2.28 | pass on all 12 images (Ubuntu 20.04–24.04, Debian 11–13, AlmaLinux 8 and 9, Rocky 10, Fedora, Amazon Linux 2023, openSUSE Leap 15.6) |
| The runner's own build (NuGet `libe_sqlite3.so`) | glibc 2.38 (its SQLite library 2.34) | fails on 7 of them (Ubuntu 20.04 and 22.04, Debian 11 and 12, AlmaLinux 8 and 9, Amazon Linux 2023): "GLIBC_2.38 not found" |
| PocketBase | – | pass on all 12 |
| The sample (a developer's server from the package) | glibc 2.28, one file | pass on Ubuntu 20.04, Debian 11, AlmaLinux 8 |

The JS engine checks (157) pass on Ubuntu 20.04 and 24.04, Debian 11, AlmaLinux 8 and Fedora. Speed, the two builds on the same runner (2 shared CPUs, 3 interleaved rounds, direction only): within 5% on every request path, updates 11% faster with SQLite linked in (2,981 → 3,303 req/s), startup 51 → 43 ms. So the ARM64 release build is the AlmaLinux 8 one, as on x64.

**JavaScript on musl (found 2026-12-13, fixed 2026-12-14).** The same run gave the JS engine checks their first musl run. The glibc build passed on all 5 images; the Alpine build stopped at the first JavaScript call into .NET on both Alpine versions ("RangeError: Maximum call stack size exceeded"). The cause:
- Every call from JavaScript into .NET checked the stack with .NET's `RuntimeHelpers.TryEnsureSufficientExecutionStack`.
- On musl that reads the main thread's stack with `pthread_getattr_np`, which reports only the part mapped so far, so the stack pointer is always near the reported bottom.
- The server loads `sb_hooks` on the main thread, and `routerAdd` is such a call, so on Alpine any hooks file would have failed to load.

The binding now checks against the bound its C glue reads (which on musl's main thread uses `RLIMIT_STACK`, as glibc does). On Windows nothing changed: the same recursion depths in `tests/jsvm`. The distro smoke tests now load a hooks file and call its route on every image, so a JavaScript engine that can't run there fails the row. After the fix the JS engine checks passed on both Alpine images and the 5 glibc images. Both servers answered the JS route on every image where they start: the AlmaLinux 8 build on all 12 glibc images, the musl build on both Alpine images, PocketBase on all 14. With the server's 16 MB stacks, a JS function recursed 15,634 levels in the AlmaLinux 8 build on Fedora and 22,929 in the musl build on Alpine.

### 7.3 Old CPUs (QEMU user-mode emulation of older CPU models)

| CPU model | Level | .NET (SmrutiBase) | PocketBase |
|---|---|---|---|
| Intel Core 2 Duo | x86-64-v1 | **does not start**: ".NET 11: the current CPU is missing SSE4.1, SSE4.2, POPCNT…" | runs |
| Intel Nehalem (2008) | x86-64-v2 | runs | runs |
| Intel Haswell (2013) | x86-64-v3 | runs | runs |
| ARM Cortex-A53 (Raspberry Pi 3/4 class, ARMv8.0 without LSE atomics: .NET 11's Linux minimum) | ARM64 | **runs**: smoke test 15/15 and a JS route (A3) | runs: smoke test 15/15 and the JS route |
| ARM Cortex-A55 (ARMv8.2) | ARM64 | starts | starts |
| ARM Neoverse-N1 (ARMv8.2, cloud ARM) | ARM64 | starts | starts |

.NET 11 needs an x86-64-v2 CPU (any Intel from 2008 or AMD from 2011 onwards). PocketBase also runs on older ones. It is a system requirement of .NET 11, listed in the README, and nothing this project can change. The x64 rows are `--help` only.

On ARM64, .NET 11's minimum is armv8.0-a on Linux, armv8.0-a with LSE atomics (an armv8.1 feature) on Windows, and unchanged on macOS, where every Apple silicon Mac qualifies (Microsoft's .NET 11 breaking change "Minimum hardware requirements", https://learn.microsoft.com/en-us/dotnet/core/compatibility/jit/11/minimum-hardware-requirements). A CPU below the minimum stops at startup with "The current CPU is missing one or more of the baseline instruction sets". So 64-bit Linux on a Raspberry Pi 3 or 4 (Cortex-A53 or A72, armv8.0) is enough; 32-bit ARM isn't built. QEMU user mode can only emulate Linux, so the Windows LSE rule isn't tested here.

Until A3 the ARM rows only proved start-up (`--help`). Since A3 (2026-12-13) the matrix's linux-arm64 job also runs the 15-step smoke test (`serve` with SQLite, bcrypt, files and thumbnails, realtime, backups, the S3 and SMTP fakes) and a JavaScript route (QuickJS-ng) under `qemu-aarch64 -cpu cortex-a53`, for both servers, and still `--help` on all three cores. QuickJS-ng and SQLite are compiled for plain armv8-a there, like the .NET code. The newer cores only add instructions, so the cortex-a53 run covers them. On 2026-12-13, on the emulated Cortex-A53 both servers passed the 15 smoke steps and answered the JS route (`{"sum":12,"text":"ababab"}`), and both start on all three cores. So SmrutiBase runs on a Raspberry Pi 3 or 4 class CPU, as PocketBase does. Both servers passed again on 2026-12-24.



### 7.4 Automatic HTTPS: what it costs those who don't use it (B52, 2026-12-26)

The build before it against the build with it, on Windows 11 x64 (28 logical CPUs), the same run, 5 interleaved rounds of 4 seconds, medians (`tests/bench/bench.cs --names=before,after --only=health`, then `--only="public view"`):

| | Before | After |
|---|---|---|
| The program (`smrutibase.exe`) | 30.61 MB | 31.95 MB |
| Health check, requests a second | 205,526 | 204,953 |
| Health check, server CPU per 1,000 requests | 59.8 ms | 59.6 ms |
| A public record, requests a second | 150,208 | 151,524 |
| A public record with a user's token, requests a second | 91,582 | 91,532 |
| Working set after the start | 31.9 MB | 32.5 MB |

Plain HTTP is as fast as before: no code of it runs there. The speed of HTTPS itself, its memory with many visitors, and the sizes on Linux and macOS haven't been measured.

## 8. What PocketBase has that SmrutiBase doesn't (yet)

| Area | PocketBase 0.44 | SmrutiBase |
|---|---|---|
| Collection types | base, auth, view (SQL views) | base, auth, view: fields inferred from the query with PocketBase's rules and errors (`tests/probe/views-probe.mjs`) |
| Field types | 14 | 14 |
| Collections API: list with `filter`, `sort`, paging | yes | yes |
| Collections API: rename or remove fields, rename collections | yes | yes (2026-12-12, B13): a PATCH takes the whole field list as PocketBase does (renames by field id, removals drop their columns, the name changeable); the table, its indexes and the views that use it follow. `tests/probe/collections-edit-probe.mjs`: 82 lines identical. The admin UI's editor renames collections and fields and removes fields |
| Collection field option checks (for example a select's `maxSelect` above its number of values) | yes | yes (2026-12-12, B13): PocketBase's whole `collectionValidator`, each field type's `ValidateSettings` and `checkIndexes`, with its codes, texts and order. Patterns are Go regular expressions (a port of Go's `regexp/syntax` and Unicode 17 tables, run on .NET's NonBacktracking engine) and autogenerate patterns use PocketBase's `RandomStringByRegex`: `regex-probe.mjs` 172 lines identical. 8 compat steps |
| `?fields=` on every JSON response (settings, collections, logs) | yes | yes (2026-12-08, B9 step 5 part 2, TASKS B14): every 2xx JSON answer, as PocketBase's `e.JSON` does; a repeated query key gives its first value, as in Go |
| Records API: list, view, create, update, delete | yes | yes |
| Updates of one record at the same time | the later one overwrites the other: counters, files and fields are lost | better on purpose (2026-12-23, C7): only the fields that were set are written, and modifiers are applied to the stored value (section 3.10, `tests/probe/concurrent-updates-probe.mjs`) |
| Deleting a referenced record: `cascadeDelete`, removing its id from other relations, refusing while a required relation points at it | yes | yes (2026-12-07, B9 step 3): PocketBase's cascade code, run inside the delete's transaction, in batches of 8,000 ids, views skipped. Before, references were left pointing at the deleted record |
| `expand`, `fields`, `:excerpt`, `skipTotal`, `filter`, `sort` | yes | yes (a hidden relation only for superusers, as since PocketBase 0.43.1; `fields` and `:excerpt` are a port of PocketBase's picker since 2026-12-24, `fields-probe.mjs`) |
| JSON values nested up to 10,000 levels | yes | yes (B25, B39): read and written with loops, so any program on the library does it with .NET's default stacks. One difference: a text that nests that deep more than once (two values of 9,000 levels in one body) is refused with a 400, because .NET's parser would need too long for it |
| Filter modifiers `:isset`, `:length`, `:each`, `:lower` | yes | yes |
| `@request.*` and `@now` macros | yes | yes |
| `@collection.*` joins, `_via_` back-relations, `:changed`, `geoDistance()`, `strftime()` | yes | yes (`tests/probe/rules-probe.mjs`, `geopoint-probe.mjs`) |
| Password sign-in, auth refresh, impersonate | yes | yes |
| OTP, MFA, sign-in origins (new-device alerts), the `_mfas`/`_otps`/`_externalAuths`/`_authOrigins` collections, `superuser otp` | yes | yes (2026-12-06), identical in `tests/probe/otp-mfa-probe.mjs`. The OTP and new-device alert emails are sent since B8 (2026-12-07); when sending fails, as on a server without SMTP or sendmail, the OTP is deleted again and a new device's origin isn't saved, as in PocketBase. Since B9 step 3 (2026-12-07) the clean-ups are hook handlers on the model layer, so the records they remove send realtime events, as PocketBase's do |
| OAuth2 (32 providers) | yes | yes (2026-12-06): all 32 providers, `auth-with-oauth2` (sign-up, linking, `createData`, mapped fields and avatar), PKCE, id_token checks (RS256/384/512, PS256/384/512, EdDSA, managed code without OpenSSL), the `/api/oauth2-redirect` pages and realtime `@oauth2` flow (with a confirmation when another IP address or a page of another site started it, B100), Apple's client secret (`POST /api/settings/apple/generate-client-secret`, ES256 signed in managed code), provider settings in the admin UI. Identical in `tests/probe/oauth2-probe.mjs` and `apple-secret-probe.mjs`. Outgoing HTTPS to providers loads OpenSSL 3 on Linux only when used (D9) |
| Email verification, password reset, email change (SMTP + templates) | yes | yes (2026-12-07): the 6 routes and `POST /api/settings/test/email`, SMTP (a port of Go's `net/smtp`: STARTTLS, AUTH PLAIN and LOGIN, only over TLS or to localhost) or `sendmail -i -t`, mailyak's MIME message with a plain-text part made by a port of Go's HTML parser, the templates and layout. Every email byte for byte as PocketBase's, apart from the random parts (`tests/probe/mail-probe.mjs`). The admin UI has the confirm pages the default templates link to. SMTP over TLS loads OpenSSL 3 on Linux only when used (D9); a server that doesn't answer with TLS gets Go's error text, other TLS failures .NET's wording |
| Auth collection options (identity fields, token durations, `manageRule`, `authRule`) | yes | yes (2026-12-06): PocketBase's option model, defaults, validation and merge rules, a secret per token type, identity fields through their UNIQUE index, `authRule`, `manageRule` with its email visibility, `auth-methods` (`tests/probe/auth-options-probe.mjs`). OAuth2, OTP, MFA, alert options and the email templates are used by their flows (B7, B8) |
| Realtime (SSE) with per-record rules | yes | yes |
| Realtime subscription options (`filter`, `fields`, `expand`, headers) | yes | yes |
| Files: local storage, thumbnails, MIME/size checks | yes | yes, WebP thumbs included since 2026-12-22 (B15; `webp-thumbs-probe.mjs`). Since 2026-12-22 (B32) with PocketBase 0.43.2's security fix: a refused create could delete another record's file through a crafted id (`file-ids-probe.mjs`, 58 lines, identical). Since 2026-12-19 every file goes through a port of PocketBase's `tools/filesystem` (`Core/Filesystem.cs`) on gocloud's blob layer (`Core/Blob/`: fileblob and s3blob): record files, thumbs, serving, backups and the S3 test. A local file keeps its attributes (type, original name, MD5) in an `.attrs` file beside it, as PocketBase's does (`backups-folder-probe.mjs`: the same files and `.attrs` files in the zips) |
| Served file `Content-Type` | the type detected from the bytes at upload | yes: detected at upload with the same library (ported) and stored with the file (`.attrs` locally, the object's Content-Type on S3), as PocketBase does since 2026-12-19; a local file from an older SmrutiBase build gets the type detected when served, as those builds did (2026-12-05) |
| File tokens (`POST /api/files/token`) | yes | yes (used for backup downloads) |
| Protected record files opened with a file token | yes | yes (2026-12-05) |
| S3-compatible storage (files and backups) | yes | yes (2026-12-06; since 2026-12-19 on the same port, s3blob, so a thumb reads its original twice as PocketBase does, B24): record files, thumbs and backups, `POST /api/settings/test/s3`, settings and test buttons in the admin UI (`tests/probe/s3-probe.mjs`) |
| Record field checks (URL, email, text, editor, date, JSON, primary keys) | yes | yes (2026-12-12, B12): PocketBase's validators and texts: govalidator's URL and email patterns, URL and email domain lists compared exactly (a URL's host with its port), the text field's default 5,000-character limit, the editor's `maxSize` (5 MB by default) and `convertURLs`, a date field's `min` and `max` (stored, checked, in JS), a JSON field's `maxSize` (1 MB by default), and the primary key checks (a changed id, a custom pattern's case-insensitive duplicates, forbidden characters, reserved names). `tests/probe/field-checks-probe.mjs`: 184 lines identical (since B13 also the field options). 10 compat steps |
| Batch API (`/api/batch`) | yes | yes: create, upsert, update and delete in one transaction, `batch.*` limits, same errors (checked with `tests/probe/batch-probe.mjs`) |
| Settings API (`GET`/`PATCH /api/settings`) | yes | yes: same shape, defaults, merge rules, validation and errors; secrets never returned |
| Settings that take effect | all | all: logs, trusted proxy, superuser IPs, app name/URL, sender and SMTP, scheduled backups, batch, S3, and rate limits since B10 (2026-12-12) |
| Settings pages in the admin UI | app, SMTP, S3, backups, rate limits, logs, and more | one page: app name/URL, hide controls, mail (sender, SMTP, test email), batch API, logs, trusted proxy, superuser IPs, rate limits and the backup schedule (2026-12-22, B35), S3 for files and for backups (with test buttons) |
| Logs: list, view, stats, delete all | yes | yes (delete all, `DELETE /api/logs`, since 2026-12-23, B36) |
| SQL console (`POST /api/sql`) | yes | yes (2026-12-23, B36): superusers only, a write in one transaction, up to 1,000 rows, PocketBase's errors and limits, SQLite's defensive mode. A transaction left open is rolled back, where PocketBase's stays on a pooled connection (`tests/probe/superuser-tools-probe.mjs`, 163 lines, identical but for that) |
| OAuth2 provider list and a view query's dry run (`/api/collections/meta/...`) | yes | yes (2026-12-23, B36): what the admin UI's collection editor uses |
| Log settings: retention (`maxDays`, 0 = off), minimum level, IP and auth id logging | yes | yes |
| Trusted proxy headers (real client IP) and superuser IP allow-list | yes | yes |
| Backups: create, list, download, upload, delete | yes | yes |
| What a backup holds | the whole data folder but the exclude list (`backups`, the temporary folder, `.notify`, `.autocert_cache`, `lost+found`, and what an `onBackupCreate` handler adds) | yes (2026-12-13, B18): the same walk, order and exclude rules (paths matched as prefixes), the databases always in, new record files left out. Record files that are deleted or replaced while the backup is made are kept until the zip is complete (B66; PocketBase keeps them only until `data.db` is copied, and a later delete makes its backup fail). The database is copied while writes go on. A restore replaces everything but the restore's exclude list (top-level names). `tests/probe/backups-folder-probe.mjs`: the zips identical to PocketBase's (31 lines) |
| Backups: restore | yes, by restarting the process; not supported on Windows | yes, in-process on every OS. The backup is checked first, so a damaged one is refused and the running data stays (B66, `tests/probe/backups-safety-probe.mjs`). The app's migrations that are newer than the backup run after it (B67) |
| Data of older PocketBase versions | converted when it starts | since 0.23 (B67, `tests/probe/pocketbase-data-probe.mjs`): its backups and its data folder. Data of 0.22 and older is refused until a current PocketBase has converted it. SQLite's `soundex()` is missing, which a view could call |
| Backups: scheduled (`backups.cron`, `cronMaxKeep`) | yes | yes: since B9 step 7 (2026-12-09) the `__pbAutoBackup__` job on the cron scheduler, with PocketBase's names (`@auto_sb_backup_...`), `cronMaxKeep` clean-up, error logs and the alert email to every superuser when a backup fails (`tests/probe/crons-probe.mjs`, `backups-cron-probe.mjs`) |
| Backups stored on S3 | yes | yes (2026-12-06) |
| Cron jobs (`app.Cron()`) and the system jobs (database optimize, logs, OTP and MFA clean-ups, backups) | yes | yes (2026-12-09, B9 step 7): a port of PocketBase's `tools/cron` (its own tests pass in `tests/unit`), the same job ids, schedules and log messages; the OTP and MFA clean-ups delete through the model layer, so their hooks and realtime events fire as in PocketBase (`tests/probe/crons-probe.mjs`, identical) |
| Crons API (`GET /api/crons`, `POST /api/crons/{id}`) and its admin page | yes | yes (2026-12-09, B9 step 7): 7 compat steps, 5 hooks-suite steps, an admin UI page with a Run button |
| Collection names matched ignoring case (`/api/collections/POSTS/records` reaches `posts`) | yes | yes (2026-12-13, B21): PocketBase's `FindCachedCollectionByNameOrId` on every route, in `@collection` filters and rules and in `_via_` expands; `collection-case-probe.mjs` 65 lines identical, 1 compat step |
| Collections import (`PUT /api/collections/import`, `app.ImportCollections`) and export | yes | yes (2026-12-12, B10): PocketBase's `ImportCollections` (collections found by id or by name ignoring case, decoded onto the stored ones, fields kept or deleted with `deleteMissing`, views last, saved then checked in one transaction, PocketBase's error texts), `OnCollectionsImportRequest` in C# and JS, and an admin page for export and import. `tests/probe/collections-import-probe.mjs`: 64 lines identical (the last 2 since B13's validator). 9 compat steps |
| Collections: truncate, scaffolds | yes | yes (2026-12-13, B23): `DELETE /api/collections/{collection}/truncate` deletes every record through the model layer in one transaction (`SmrutiApp.TruncateCollectionAsync`, PocketBase's `TruncateCollection`, also `$app.truncateCollection` in JS), so cascades, file clean-ups, hooks and realtime events run and a failed delete keeps every record; `GET /api/collections/meta/scaffolds` gives the new collection of each type, whose auth indexes are now made as PocketBase makes them (its `fieldIndexName`). The admin UI has a Truncate button. `tests/probe/truncate-scaffolds-probe.mjs` (44 lines) is identical; 3 compat steps |
| Database schema (the system tables as PocketBase makes them) | yes | yes (2026-12-16): `_collections`, `_params`, the record tables and auxiliary.db's `_logs` (with its three indexes, B27) have PocketBase's statements, column order and defaults, and a collection's stored JSON is written as Go writes it (`tests/probe/system-tables-probe.mjs`); an older build's tables are rebuilt once. The log table was measured first (§3.2) |
| Rate limits | per-rule (path, method, collection tags, audience) | yes (2026-12-12, B10): PocketBase's `pbRateLimit` and the collection routes' tag checks, excluded IPs, a fixed window per client IP, the 429 answer and its log entry, the hourly clean-up job, the limiters thrown away on every settings save and restore; the OTP attempt limit and the list timing throttle share them. `tests/probe/ratelimit-probe.mjs`: 96 lines identical (the last 3, after a collection rename, since B13). 7 compat steps |
| Server-side code | JavaScript hooks (`pb_hooks`) or a Go framework | both, with JavaScript and C#. **JavaScript hooks** (B9 phase 2): the `smrutibase` program loads `sb_hooks/*.pb.js` files, or a `pb_hooks` folder with `--hooksDir`: routes, middlewares, the hook functions, cron jobs, console commands, `require`, the watcher, `$app`, records, collections, settings, the request and its answers, `$security`, `$app.db()`, `$dbx`, `$mails`, `$http`, `$filesystem`, `$os`, `$filepath`, `$template`, the forms and `Buffer`, with goja's names, values and errors. Since 2026-12-24 also the rare members: all of cobra's commands and pflag's flags, query hooks, `trigger`, `e.router`, file system and mail hooks, XML bodies, `providerClient` (`tests/probe/rare-js-probe.mjs`, 708 lines, identical). What is still missing and the known differences are listed below. **C#** (B9 phase 1): the `SmrutiBase` NuGet package, like PocketBase's Go framework, with all 84 of PocketBase 0.43's hooks, the router and its middlewares, the record and app API, migrations and cron jobs; the guide is [EXTENDING.md](EXTENDING.md) and `samples/custom-server` is a tested example |
| Migrations | JS/Go migrations, automigrate, `migrate` CLI | C# migrations (2026-12-08, B9 step 6): `Migrations.Register(up, down)` from a `[ModuleInitializer]`, named after the source file and run in file-name order; the `_migrations` table; `serve` applies the pending ones before it listens; `migrate up`, `down [n]` (with its prompt), `create <name>` (a C# template) and `history-sync`, with PocketBase's messages, prompts and errors. All pending migrations run in one transaction, as in PocketBase, so a failure applies none (`tests/migrations/migrations.mjs`, 42 steps identical). JavaScript migrations (2026-12-12, B9 phase 2 step 3): the `smrutibase` program runs `pb_migrations`-style files from `--migrationsDir` (default `sb_migrations` beside the data folder) with `migrate(up, down)`, and `migrate create` writes PocketBase's JS template; the same 42 steps with the same `.js` files are identical to PocketBase, and the 14 migrations of a real PocketBase app ran unchanged. Since B9 phase 2 step 5 (2026-12-22) `migrate collections` writes a snapshot (C# or JavaScript), and `--automigrate` (on by default) writes a JavaScript migration for each collection change made through the API or the admin UI: the files are PocketBase's byte for byte but for the types reference's folder (21 steps identical, the files applied and reverted included). A C# program has no automatic migrations |
| Command line: commands, flags, help, errors | cobra and pflag | the same command tree and flags (2026-12-08, B9 step 6, ports of cobra and pflag): flag forms, unknown flags, bad values with Go's errors, usage on stderr, "Did you mean this?" suggestions, the help and version flags, `serve --origins` for CORS, `serve --http` read as Go's `net.Listen` reads it, PocketBase 0.43's start banner (`tests/probe/cli-flags-probe.mjs`, 54 cases, and `cors-probe.mjs`, 60 lines, identical). The hooks flags work since B9 phase 2 step 2. Since B22 (2026-12-13): `--dev` prints the SQL statements on the main database, the logs, the request logs and every email sent to the console and sends the admin UI without Cache-Control (`dev-probe.mjs`, 161 lines, identical); `--queryTimeout` limits the SELECT queries as PocketBase's does (up to the first row; a 400 with "context deadline exceeded; failed query: ..." in the log); `serve` with no superuser opens the admin UI's installer page in the browser, with a 30-minute token of an installer superuser, or prints the command to make one (`installer-probe.mjs`, 34 lines, identical; the admin UI has the page); and cobra's hidden `__complete` command answers shell completion scripts (`complete-probe.mjs`, 121 lines, identical). `--encryptionEnv` encrypts the stored settings as PocketBase does (2026-12-22, B11; `encryption-probe.mjs`) |
| Automatic HTTPS (Let's Encrypt) | yes (`serve domain.com`) | yes (2026-12-26, B52, `Core/Acme/`, ports of Go's `acme` and `autocert`): both checks of the authority, renewal, the certificate folder (each server takes over the other's), `www.`, the redirects, HTTP/2, an RSA certificate for old visitors. Certificates are made at the start and not at the first visit, and the pauses after a failure grow (D31). On Linux it needs the system's OpenSSL 3. Checked against Let's Encrypt's own test server, not yet against the real one. `e.certManager` in `onServe` isn't there |
| Superuser CLI | create, upsert, update, delete, OTP | create, upsert, update, delete, otp, ips, with PocketBase's messages and exit codes |
| Self-update command (`update`) | yes | yes (2026-12-29, B83): the download is compared with the release's checksums, the new program is tried, and the backup is made before anything is replaced (D33, `tests/probe/update-probe.mjs`) |
| Admin UI | full (all of the above) | everything above (section 4; since 2026-12-26 with the API preview, B46, the relations diagram, B47, the rich text editor, B48, and a map for geoPoint fields, B50) but PocketBase's UI extensions and the map's search for addresses (D30: paste a link instead) |

**Known differences of the JavaScript hooks:**

- A handler that answers twice: Go buffers a small answer and appends the second; SmrutiBase sends the first with its length and drops the rest.
- Hooks files load in name order. PocketBase's order is Go's random map order.
- An `e.json` that fails sends none of the JSON. PocketBase may send the start of it.
- `JSON.stringify(record, null, 2)` indents a Go value and uses the function or the list of names it is given. PocketBase writes a record, a collection or an error in one line and ignores both.
- A text with control characters that another program stored in a json field is a JSON text here. PocketBase writes it with Go's escapes (`"\x00"`), which isn't JSON, and answers with nothing.
- **Recursion depth:** PocketBase's engine keeps its stack on the heap (more than 131,072 levels). QuickJS-ng uses the thread's stack, 16 MB here: about 3,680 levels on Windows, 15,634 on Fedora and 22,929 on Alpine. Deeper recursion throws a RangeError and never stops the server.
- Two objects for the same Go value are equal since 2026-12-25 (B31): `e.auth === e.auth`, `collection.fields.indexOf(field)`, a record read back from `$app.store()`, `info.mode() === info.mode()`, and since 2027-01-01 a map (`info.query === info.query`), as in PocketBase 0.44.0. `tests/probe/equality-js-probe.mjs` compares every value a hook can reach (275 lines, 44 known differences). What still differs: a date, and a few lists and rare parts, read twice from one object are two objects where goja keeps the first; a list is the same one through two objects for its owner (`rec.collection().fields === rec.collection().fields`), where goja says no; and comparing two objects for a Go map type with methods (`e.request.header === e.request.header`) is false, where PocketBase ends the request with a 500.
- `Object.keys`, spreads and `for...in` of a host object give the Go value's fields and methods in goja's order since 2026-12-24 (B28; `tests/probe/keys-js-probe.mjs`, 370 lines, 12 known differences). What still differs: a list's own methods (`collection.fields.add`) work but aren't among its keys; a rule is a string, where goja shows a pointer to one; `Object.getPrototypeOf(record)` isn't `Object.prototype`; and a few rare members of Go's own types aren't there (the TLS settings and the listener of `onServe`, most of `reflect.Type`, a raw connection's methods).
- `$http` speaks HTTP/1.1 over HTTPS where Go asks for HTTP/2, has no socks5 proxies, and shows `{}` as a TLS error's value.
- `delete` of a Go struct object's field in strict-mode code throws the engine's own text; both keep the field.
- A whole number set in a date field is read as seconds, as in PocketBase. One that gives a year past 9999 (`Date.now()` counts milliseconds) shows as no date at once; PocketBase shows such a year until the record is read again, and then no date either.
- A struct's `[]byte` field is a copy, so changing one element doesn't change the field; assigning the whole field does.
- A stored file's reader left open prints nothing, where PocketBase prints a warning when Go's garbage collector finds it.
- What Go gets of a script's value is goja's own export since 2026-12-26 (B55), but for these: a `Date` that is none gives null, where PocketBase's request fails with a 500; an `ArrayBuffer` gives its bytes, a promise and a proxy what is in them, where PocketBase has only goja's own types; and `toString` of a value that can't be JSON (NaN) gives nothing instead of the part before it.
- `rows.reverse()` on the rows of `arrayOf(new DynamicModel(...))` reverses them. PocketBase gives one row twice and loses another. `Date()` called without `new` gives its text without the time zone's name.
- On Linux and macOS a file info's `sys()` is null, and a process's `sysUsage()` has only the user and system times.
- A rule or another pointer field read before a change keeps the value read, and `findCachedCollectionByNameOrId` returns a copy.
- A restore of a backup runs in the running process, so it fires no `onTerminate`, which PocketBase's restart does.
- When `createThumb` in a hook gets a damaged picture, the error names the mistake in the words of SmrutiBase's own decoder, but for PNG, BMP and WebP files, whose errors are PocketBase's.
- Not supported, with an error that says so: IP and text flags of a command, the OAuth2 provider's `client(token)` (send the token with `$http.send` instead), a response's `hijack()`, a router's `buildMux()`, transactions and log functions on `$app.db().unwrap()` (use `$app.runInTransaction`), and `trigger()` of a request event the script made itself.
- A function given to .NET for later (a query's hook, a command's action) can be called until the handler that gave it ends, and only on its thread. goja would run it beside whatever its VM does by then.
- A function kept in `$app.store()` can't be called when it is read back: each handler may run in another VM.
- An empty Go list that was never set is `[]` in JSON, where Go writes `null` for some of them.
- A hook that puts a record inside itself (`r.setExpand({ x: r })`) gets a 400. PocketBase's whole program ends.
- `JSON.stringify(record)` in a hook writes the numbers of a json field as JavaScript does (`1.0` is `1`); `e.json` keeps them, as in PocketBase.
- The engines themselves differ in a few things that a hook seldom meets (`node tests/fuzz/fuzz.mjs --areas=engine` lists them): the last digits of some numbers (`(1e21).toString(36)`, `Math.cbrt(2**31)`), and the order that `sort` gives with a function that doesn't compare. QuickJS-ng has functions that goja lacks (`atob`).

**Other known differences:** a sign-in with a one-time password confirms the address, and when that can't be stored (a field that is required now and empty, say) PocketBase answers with the unstored changes and a token that it then refuses, where SmrutiBase answers with what is stored and a token that works; an upload that takes more than 5 minutes goes on while it brings 240 bytes a second, where PocketBase ends it (B86); PocketBase limits an address and the headers together to 1 MB, SmrutiBase each of them; an address that a proxy writes as `::ffff:10.0.0.1` is the same client as `10.0.0.1` for rate limits and for the superusers' addresses, where PocketBase takes it for another; what a hook changes in the collection of a view request is for that answer only, while PocketBase keeps it for every later request (B87); an error that a script threw has the place where it was thrown in its text, where PocketBase's has the whole stack; `--automigrate` writes a file for every change, also for the second one within a second, which PocketBase loses (D34); a body that is only `null` changes nothing in a collection or the settings, where PocketBase first empties them and then refuses the result, or fails with a 500; a path with `%00` is an empty 400, and so is one with a letter that isn't ASCII and wasn't escaped (browsers and the SDK escape them); well-formed XML bodies are refused by the API's routes; HTTP allows no body with a 205, and PocketBase sends one.

API endpoints: every route of PocketBase 0.44.0 is there (2027-01-01), except those of its admin UI's extensions (`/_/extensions...`), which only work in PocketBase's own UI.

## 9. How to re-run

```sh
node tools/get-pocketbase.mjs                         # pinned PocketBase, sha256-verified
(cd src/admin-ui && npm ci && node node_modules/@angular/cli/bin/ng.js build) && node tools/embed-admin.mjs
dotnet publish src/SmrutiBase.Server -c Release -r win-x64 -o artifacts/smrutibase-win-x64
(cd tests && npm ci)
node tests/compat/compat.mjs                          # section 2
dotnet run -c Release tests/bench/bench.cs -- --pb=tools/bin/pocketbase.exe --sb=artifacts/smrutibase-win-x64/smrutibase.exe   # section 3
node tests/admin/admin.mjs                            # section 4
(cd tests/frontends && npm ci && node build.mjs && node run.mjs)   # section 5
dotnet run -c Release tests/dbbench/dbbench.cs -- --firebird=<folder with fbclient>   # section 6
dotnet test --project tests/unit -c Release                                            # section 7.2 (OpenSSL-free crypto)
```

A Linux build with SQLite linked in (section 7.2), on Linux or macOS with a C compiler:

```sh
node tools/get-sqlite.mjs                             # pinned SQLite amalgamation, SHA3-256-verified
sh tools/sqlite/build-static.sh tools/bin/sqlite /tmp/sqlite/libe_sqlite3.a
dotnet publish src/SmrutiBase.Server -c Release -r linux-x64 -p:SqliteStaticLib=/tmp/sqlite/libe_sqlite3.a -o out/linux-x64
```

For glibc 2.28+ distros, run those steps inside an AlmaLinux 8 container (as `.github/workflows/matrix.yml` does).

The cross-platform matrix runs on GitHub: Actions > "Cross-platform matrix" > Run workflow.
