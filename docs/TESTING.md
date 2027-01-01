# Testing SmrutiBase yourself

SmrutiBase is an open-source alternative to PocketBase, built with .NET. These tests show how close the two are, and how fast each one is.

This page lists every test in the repo. For each one it gives what the test proves, the exact command, what a pass looks like, and the last measured result. The full numbers and methods are in [RESULTS.md](RESULTS.md).

All tests compare SmrutiBase with **real PocketBase**, the official release pinned in `tools/POCKETBASE_VERSION`. `node tools/get-pocketbase.mjs` downloads it and checks it against the `checksums.txt` published beside the release.

## Safety

- Every test starts its own throwaway servers on free `127.0.0.1` ports, with temporary data folders, and stops them when it ends.
- The superuser password is random and never printed.
- No test touches an existing database, and nothing listens on a public interface.

## Before you start

1. Install the tools listed under "To build it" in the [README](../README.md#requirements): .NET 11 SDK, the Native AOT toolchain, Node.js LTS, and Chrome or Edge for the browser tests.
2. Build and fetch everything once:

   ```sh
   node tools/check.mjs --only=pocketbase,admin-ui,quickjs,sqlite,publish
   ```

   This downloads PocketBase into `tools/bin/`, builds the admin UI, QuickJS-ng and (on Windows) SQLite from their pinned sources, and publishes SmrutiBase into an emptied `artifacts/smrutibase-<rid>/`. The publish step fails if there is any trim/AOT warning. On Windows the result is one file, `smrutibase.exe`, with SQLite 3.53.x linked in.

## One command for all local tests

```sh
node tools/check.mjs --pr             # before every push: the build, then everything a pull request's CI runs, in parallel (about 7 minutes)
node tools/check.mjs                  # the same tests one after another, stopping at the first failure
node tools/check.mjs --no-build       # tests only, using the existing build
node tools/check.mjs --only=compat    # one step: pocketbase, admin-ui, quickjs, sqlite, publish, unit, tools, jsvm, compat, routes, jshooks, migrations, https, skill, probes, sample, admin, frontends
```

`--pr` runs everything, even after a failure, keeps each step's output in `artifacts/check/`, and ends with "Ready for a pull request" or with the names of what failed.

To test a different SmrutiBase binary, set `SMRUTIBASE_EXE=<path to smrutibase>`. To test a different PocketBase, set `POCKETBASE_EXE=<path>`.

## The rule: every change has a test, and every test passes

1. **A change comes with a test** that fails without it. `tools/test-guard.mjs` refuses a change of the server, the admin UI or the engine's glue when nothing in `tests/` changed. When no test is possible, the pull request says why, on a line of its own: `No test needed: <reason>`.
2. **Every test passes before the push:** `node tools/check.mjs --pr` ends with "Ready for a pull request".
3. **The same tests run again on GitHub** for the pull request (`.github/workflows/ci.yml`), and once more on `main` after the merge. The job "Tests passed" is the one verdict. Nothing is merged while it is red.
4. **What passes here reaches GitHub:** `tools/test-guard.mjs` also refuses a source file that git ignores, and `check.mjs --pr` builds every C# project and runs the unit tests once more in a copy with only the files git would send. What is only on your machine fails there, before CI does.
5. **A failing test is never skipped, loosened or listed as a known difference to make it pass.** A known difference is one somebody decided on, with its reason written beside it.
6. **A flaky test is a bug.** Fix what is random in it (sort it, mask it, wait for it); don't run it again until it passes. Wait for the event itself, not for a fixed time: `logsStored` (`tests/lib/logs.mjs`) for the request log, `sent` (`tests/lib/smtp.mjs`) for an email, the server's answer to this click in the browser (`saveSettings` in `tests/admin/admin.mjs`), not a text that an earlier click may have left there.

7. **Nothing printed or checked may depend on chance**, such as two requests that happen to meet: make it happen on purpose (a hook that stores the same record first), or leave it out. The job "New and changed tests, many times" runs every new and changed probe, and the admin UI, compat and JS hooks suites when they changed, up to ten times on GitHub's machine (`tools/steady.mjs`). `check.mjs --pr` does the same here with six rounds, on 4, 2 and 1 CPUs in turn. A pass here isn't enough: what never happens on one machine happens on another.
   What it found on its first day (2026-12-26), as examples: two sign-ins that had to meet, a random password that sometimes began with `-` and became a flag, 500 connections at once where Windows lets 200 wait (use `atOnce` in `tests/lib/servers.mjs`), log entries that a setting deleted, if they were stored by then, files read while the server was still deleting them, and the first of two events that may come in either order. One was a bug in the admin UI (B49).

This holds for the maintainer, for agents, and for every contributor.

### Which test for which change

| You change | The test goes into |
|---|---|
| What an API call answers | A line in the feature's probe (`tests/probe/<feature>-probe.mjs`), and a step in `tests/compat/compat.mjs` when apps reach it through the SDK |
| A function without a server around it: a parser, a format, a check, a hash | `tests/unit/`. When PocketBase has a Go test for it, add its table to `tools/gen-go-tests.mjs`; the tables of Go's standard library come with `tools/gen-go-std-tests.mjs` |
| The C# API for programs: hooks, routes, records | `tests/hooks/` (the same step as a `pb_hooks` file and in the C# host) |
| The JavaScript API | `tests/jshooks/`, and the probe of that part (`*-js-probe.mjs`) |
| The engine's binding layer | `tests/jsvm/` |
| Automatic HTTPS: certificates, TLS, the redirects | `tests/https/https.mjs`, and `tests/unit/Acme/` for what takes days |
| Migrations or the command line | `tests/migrations/`, `cli-flags-probe.mjs` |
| A mistake that the random tests found | The probe of its feature, with the shortest request that shows it: the random tests alone don't keep it |
| Something that keeps memory, files or connections | `memory-probe.mjs` or `vm-memory-probe.mjs` |
| Writes that meet at the same time | `concurrent-updates-probe.mjs`, `concurrent-sign-ins-probe.mjs`, `write-group-probe.mjs` |
| The admin UI | A walk-through step in `tests/admin/admin.mjs` |
| The package, or how a program is built | `tests/sample/` |
| A command, a flag, or anything the skill for app builders tells its reader | `skills/smrutibase/` itself, whose examples `tests/skill/skill.mjs` runs |
| A script in `tools/`, or a function of the admin UI that needs no browser | `tests/tools/` |
| A number or a script that documents and skills name | `tests/unit/Repository/` checks that they agree |
| How it runs on another system or CPU | `matrix.yml` |

To see that a new test catches the change, run it once against a build without it (`SMRUTIBASE_EXE=<old build>`): it must fail there.

## The tests

### 1. SDK compatibility: `tests/compat/compat.mjs`

- **Proves:** an app using the official `pocketbase` JS SDK gets the same answers from SmrutiBase as from PocketBase.
- **What it does:** 493 steps run against both servers, and the JSON responses are compared field by field. Ids, dates, tokens and file names are normalised first, because they differ by design.
- **Covers:**
  - sign-up, sign-in, refresh and impersonation
  - one-time passwords, MFA, external auths and sign-in origins
  - OAuth2 against a fake provider (`tests/lib/oauth2.mjs`) started for each server: provider settings, `listAuthMethods()`, `authWithOAuth2Code()` and the SDK's realtime popup flow
  - rules: owner-only, superuser-only, `@request.body` locks
  - filters, sort, paging, `expand`, `fields`
  - `@collection` joins, `_via_` back-relations, multi-relation any-of/all-of, `strftime()`, `geoDistance()`, `:changed` and body modifiers in rules, realtime subscription options
  - `geoPoint` fields and view collections
  - file uploads, serving, thumbnails and protected files
  - S3 storage for record files and backups, against a fake S3 server (`tests/lib/s3.mjs`) started for each server
  - emails through a fake SMTP server (`tests/lib/smtp.mjs`) started for each server: the test email, verification, password reset and email change with the tokens read from the emails, the OTP email, and the OTP attempt limit
  - validation errors
  - realtime events
  - logs, backups, collection management
  - request bodies as PocketBase's `BindBody` reads them: unreadable bodies, text after the JSON value, repeated names, Content-Type checks, form values typed for rules and joined by the query string, sign-in names matched case-insensitively, and each route's own message
  - the model layer: what deleting a record does to the records that refer to it (cascade, unset, a required reference blocks it), superusers always verified, the last superuser kept, auth ids unique across auth collections, autodates still empty when a create rule runs
  - `?fields=` on every JSON answer (health, logs, collections, settings, backups; a repeated key gives its first value) and hidden fields in a user's create and update (dropped) and a superuser's (kept)
  - rate limits (B10): rules by path, method and collection tag, audiences, excluded IPs, one counter per client, the 429 answer and its request log, the clean-up job, and the limiters thrown away when the settings change
  - record field checks (B12): URL and email values and their domain lists, the text field's default limit, the editor's and JSON field's sizes, a date field's limits, a changed id and a custom id pattern's checks
  - collections import (B10): who may call it, an empty list, new collections that refer to each other with a view saved after its source, records through them, a failed check that keeps nothing, an update by name, and every collection exported and imported back with `deleteMissing`
- **Run:** `node tests/compat/compat.mjs` (add `--json=out.json` to save the details)
- **Pass:** the last line reads `Identical: 493/493; known gaps: 0; same status code: 493/493`. Any difference is a bug.
- **Last result:** 493/493 identical on Windows x64 against PocketBase 0.44.0 (2027-01-01), with both servers keeping their settings encrypted (`--encryptionEnv`).

### 2. Frontend frameworks: `tests/frontends/`

- **Proves:** real frontend apps work against SmrutiBase exactly as against PocketBase.
- **What it does:** plain HTML (an ES module, no build step), Angular, React, Vue and Svelte apps run one shared 16-step scenario through the SDK in a headless browser. Each app runs twice: served by the backend itself (same-origin), and from another port (cross-origin, so CORS is exercised).
- **Run:**

  ```sh
  cd tests/frontends
  npm ci
  node build.mjs
  node run.mjs                        # BROWSER_CHANNEL=msedge to use Edge
  ```

- **Pass:** SmrutiBase passes 16/16 in every one of the 10 runs. The command exits non-zero only if a SmrutiBase run fails.
- **Last result:** SmrutiBase 10/10 on every OS tested; again 10/10 on Windows x64 on 2027-01-02 (Angular 22.3.4, React 19.3.1, Vue 3.5.49, Svelte 5.64.0, Vite 8.4.6, Playwright 1.66.1, on Node.js 26.15.1 with Chrome 159).
  - PocketBase also passes 10/10 on Linux and macOS.
  - On Windows, PocketBase fails the plain-HTML same-origin run. Go reads MIME types from the Windows registry, which maps `.mjs` to `text/plain`, so the browser refuses the module. That is a PocketBase-on-Windows issue.

### 3. Admin UI: `tests/admin/admin.mjs`

- **Proves:** the embedded admin UI works, and how its load cost compares with PocketBase's.
- **What it does:**
  1. **Load cost:** cold loads in new browser contexts, interleaved between the two servers, median of N runs. It measures time to the sign-in form, bytes transferred, and time from sign-in to the collections list.
  2. **Walk-through:** 49 steps, each checked against the REST API:
     - sign in
     - open a collection
     - filter
     - the API preview (B46): it shows the collection's own rule and fields, the arrow keys change the language, the example is copied as shown, "Batch" is marked as off, Escape gives the focus back, and no topic is wider than a phone's screen
     - the collections overview (B47): a table for each collection and a line for each relation, `notes` left of `users`, the focus brings out a collection's relations, and seven rules read as the API has them
     - create a record
     - delete a record
     - logs
     - create a backup
     - crons: the jobs listed match `GET /api/crons`, and Run on `__pbLogsCleanup__` shows its message and leaves a 204 in the request log
     - create a collection
     - add a geoPoint field, then save a point from the record dialog
     - create a view collection from a SQL query: its rows match the API and open read-only
     - import/export: the export lists every collection without timestamps, the review names what `deleteMissing` would delete, a failed import shows the server's errors and keeps nothing, then an import adds a collection and changes another
     - edit a collection: rename it and one of its fields (the record keeps its value under the new name), then remove the field
     - auth options on `users`: an identity field without a UNIQUE index is refused, then a `manageRule` and an auth token lifetime save
     - OAuth2 on `users`: a new provider without a client secret is refused, then GitHub saves and `auth-methods` lists it
     - Apple's client secret generator: the server's validation error is shown, then a generated secret fills the secret box and its ES256 signature verifies; Apple saves and `auth-methods` lists it
     - a saved collection doesn't take you back when you have opened another page meanwhile (B49)
     - settings: an invalid URL is refused, then new values save
     - settings: the batch API is refused while off, enabled on the page, then a batch create works
     - settings: S3 for files and for backups filled in, both test buttons pass, a record file and a backup reach the fake S3 buckets, then S3 is switched off again
     - mail settings: SMTP saved against a fake SMTP server (`tests/lib/smtp.mjs`), then the test-email button sends a password-reset email
     - email templates on `users`: a new verification subject saves and the next verification email uses it
     - email links: the links in the emails open the public confirm pages, which verify the user, set a new password and change the email (each checked through the API); a token without claims is refused on the page
     - superuser "Forgotten password": the recovery email's link opens the new-password form (not submitted, so the test's superuser session stays valid)
     - restore a backup: a note added after the backup is gone
     - upload a backup, download it from its link, delete it
     - restore a backup made by PocketBase, and sign in with its superuser
     - a late answer to an earlier question is dropped (another collection opened, a log filter, a search in the relation picker)
     - truncate a collection (B23): the Truncate button empties a collection of 3 records
     - settings: a rate limit rule limits guests, and automatic backups are scheduled (B35)
     - field options (B37): a new collection with a select, a relation and limits, then a changed option and a new field order
     - indexes (B37): a unique one is added, follows a renamed field, and another goes with a removed field
     - "Try the query" on a view (B37): the server's reason, then the fields and sample rows
     - auth options (B37): one-time password, multi-factor sign-in with a rule, and tokens made invalid (the old one gives 401)
     - the record dialog (B37): a relation picked from a searched list, then the record duplicated
     - the records table (B37): a hidden column stays hidden after a reload, and the ticked records are deleted
     - account actions (B37): a token for a user signs in as that user
     - the SQL console (B37): rows, an error, a change that the API shows, and the earlier queries
     - logs (B37): an entry opens with its data, then every entry is deleted
     - delete a collection (B37): only once its name is typed; one that another collection points to shows the reason
     - rich text (B48): text typed with styles, a list, a link, a picture and a table is stored as clean HTML; a text nobody changed stays the same to the last character, its scripts don't run, and pasted text is cleaned
     - the map (B50): a pasted link, a click, dragging and the keyboard give the point that is stored. The browser gets made-up pictures: a test never contacts OpenStreetMap
     - on a phone (B51): 15 pages and dialogs at 390 px with a larger font, because letters are wider on other systems than on yours
     - the installer page (B22), in a signed-out browser: a bad token shows "The installer token is invalid or has expired.", then a static superuser token (from `impersonate`, standing in for the installer's) creates a new superuser and signs in
     - a superuser's own new password (B100), in a browser of its own: the page leads to the sign-in, says why, and takes the new password

     It also checks that the browser console has no errors.
- **Run:** `node tests/admin/admin.mjs --runs=5`
- **Pass:** every walk-through step shows `pass`, and there are no console errors.
- **Last result:** 39/39 on Windows x64, no console errors (2026-12-24, 1 run). Cold load 68–81 ms vs PocketBase's 89–149 ms, and 96 KB transferred vs 592 KB (Windows 11, 5 runs, RESULTS §4).

### 4. Unit tests: `tests/unit/`

- **Proves:** the library's own parts are right, each on its own, without a server. A failure names the part that broke.
- **What it does** (xUnit v3, `dotnet test`):
  - **The HTML parser's own documents** (`Mail/HtmlParserTests.cs`): 1,564 documents of golang.org/x/net/html's tests with the tree Go makes of each (the plain text of an email comes from this parser). `tools/gen-go-tests.mjs` copies them, at the version PocketBase uses, into `vectors/html.json`.
  - **PocketBase's own test tables** (`PocketBase/`, 398 cases of 43 of its Go tests) run on the ports of the same code: filters, sorting and functions, indexes, the field picker, dates, tokens, encryption, the tokenizer, cron expressions, names and lists. `tools/gen-go-tests.mjs` copies the tables from PocketBase's source at the pinned version, checked against Go's public checksum log. After raising the PocketBase version, run it: PocketBase's new cases then fail here until the port follows.
  - **Hooks and cron** (`Hooks/`): the cases of PocketBase's `tools/hook` and `tools/cron` tests, translated to C#. The start and stop test runs in real time.
  - **Crypto without OpenSSL** (`Crypto/`): SHA-256/384/512, HMAC and MD5 against the FIPS 180-4, RFC 4231 and RFC 1321 vectors and, on 5,000 random inputs, the platform; AES-GCM against the test cases of its specification and the platform; RSA, Ed25519 (RFC 8032) and ES256 signatures and PEM keys against the platform's; bcrypt salts; random strings (chi-square); Go's base64. SmrutiBase uses its own code here so that Linux needs no OpenSSL (RESULTS §7.2).
  - **File types** (`MimeTypes/`): the 278 cases of the Go library's own test table.
  - **HTTP** (`Http/`): Go's own tables for media types (`vectors/mediatype.json`), compressed bodies with a mistake in them, a server that refuses TLS, a wrong certificate as each system judges it, and that the client listens before it sends.
  - **JSON** (`Json/`): values nested 10,000 levels deep, as Go allows, read and written on a thread with a very small stack; how Go sorts, merges and formats values; what parsing one text may cost.
  - **Rate limits** (`Api/`): the window of each client, the clean-up, addresses and subnets.
  - **Files, name lookups and time zones** (`Files/`): Go's `os.Rename`, `RemoveAll`, `Truncate` and `OpenRoot` with the error texts of each system, what Go's resolver reads from `/etc/resolv.conf`, and what `TZ` makes of the local zone.
  - **Certificates** (`Acme/`): the signed requests with the keys and expected texts of Go's own tests; pauses, renewals and stored files on a clock that the test moves by hand, so 60 days take no time; a visitor's first TLS message, also broken in 20,000 ways; which names can have a certificate.
  - **The database layer** (`Database/`): writes that share a transaction, also with a full disk; the read connections and their limit; the request log's queue.
  - **The repository** (`Repository/`): one version number everywhere; the scripts that documents and skills name exist, their links work, and the test skill expects the same results as `CLAUDE.md`.
- **Run:** `dotnet test --project tests/unit -c Release` (one class: add `--filter-class "*PickerTests"`)
- **Pass:** `failed: 0`.
- **Last result:** 535 tests on Windows x64 (2027-01-01), two of them for Linux and macOS only.
- On macOS the curve constants are checked against their published values only: Apple's crypto can't export a named curve ("Only named curves are supported on this platform").

### 4b. Custom routes and request hooks: `tests/hooks/`

- **Proves:** a program on the library can add routes, middlewares and hooks the way a `pb_hooks` file does in PocketBase, and gets the same answers: PocketBase's router (Go's ServeMux patterns), its built-in middlewares with their ids and priorities, the request event's helpers (`RequestInfo`, `BindBody`, errors, redirects, strings, HTML), every request hook (records, auth, collections, settings, files, realtime, batch), `OnRecordEnrich`, `OnBootstrap`, `OnTerminate`, the app's `Store()`, cron jobs (`cronAdd`/`cronRemove` against `app.Cron().Add`/`Remove`: the order kept, `GET /api/crons` sorting 22 ids, including one outside the Basic Multilingual Plane, and a job run through the API), the App and record API (B9 step 8: `Rec.Set`/`Get` and the typed getters on every field type, files set by a program, the auth helpers and passwords, the finders with `{:name}` values and their errors, `DB()` queries and SQLite's errors, `Settings()`, `Logger()` and the entries it writes, a mail with Cc, Bcc, a header and attachments through `NewMailClient()`, compared as MIME on the fake SMTP server), and the request log.
- **What it does:** PocketBase loads `tests/hooks/pb_hooks/main.pb.js`. SmrutiBase runs as `tests/hooks/host`, a C# program on the library that binds the same scenario (the script builds it first). Each step's status, a few headers (`content-type`, `location`, the scenario's `x-*` headers, `x-frame-options`, CORS) and the body are compared field by field after masking ids and dates. The steps cover custom routes with path values, `{path...}` and `{$}`, subtree redirects, middleware order and priorities, a middleware that stops the chain, `RequireAuth` and the other auth middlewares, request bodies (JSON, forms, multipart with `@jsonPayload`, the query string), errors and their logs, the record request hooks (changing a record, blocking a create with field errors, refusing a delete), the auth request hooks (password, OAuth2 against the fake provider, OTP, refresh, the auth answer, the email flows through the fake SMTP server), the collection, settings, file, realtime (connect, subscribe, the messages sent) and batch hooks, `OnRecordEnrich` (custom data, hidden and shown fields, an API error and a plain error refusing a record, expanded relations, realtime messages and the auth answer, with the warning logs), `OnBootstrap` (read back through `Store()` by a route), and the request log entries with their level, status, error and details. The last step stops the server with SIGTERM and compares what `OnTerminate` and `OnBootstrapClear` wrote to the file named by `HOOKS_TERMINATE_FILE`, prints both, and fails the suite unless both read `terminate(restart=false);bootstrap-clear(true);cleared(false);done` (two servers that wrote nothing would otherwise compare as the same); on Windows the test can only kill the server, so both sides report it as skipped there (`tests/probe/terminate-probe.mjs` sends Ctrl+C and Ctrl+Break instead). In the log details, a JSON syntax error's text is masked (each parser words it its own way), and "unable to" is read as "cannot": Go's json v2 picks one of the two for its type errors at random once per process, and SmrutiBase always writes "cannot".
- **Run:** `node tests/hooks/hooks.mjs` (add `--json=out.json` to save the details)
- **Pass:** the last line reads `Identical: 186/186; same status code: 186/186`.
- **Last result:** 186/186 identical on Windows x64 (2026-12-24). The terminate step stops the server with SIGTERM, so it is skipped on Windows and runs in CI on Linux.

### 4c. Migrations: `tests/migrations/`

- **Proves:** a program on the library can ship migrations the way `pb_migrations` does in PocketBase, the `smrutibase` program runs the same `pb_migrations` JavaScript files (B9 phase 2 step 3), and the `migrate` command and `serve` treat them the same: which ones run, in what order, in one transaction, what gets printed, what the exit code is, and what ends up in the database.
- **What it does:** PocketBase gets `tests/migrations/pb_migrations/*.js` copied into its migrations folder. SmrutiBase runs twice. First as `tests/migrations/host`, a C# program on the library whose `migrations/*.cs` do the same (the script builds it first); the `MIG_CASES` variable switches each one on, so every step uses the same set on both. Then as the published `smrutibase` server with the same `.js` files in its migrations folder (publish it first; `SMRUTIBASE_EXE` overrides the path). Each step compares the exit code, stdout and stderr (dates, folders and file extensions masked), then `data.db`: the app's rows in `_migrations`, the `mig_*` collections and their records. The 40 steps cover `superuser create` (the bootstrap applies no app migration), `migrate` with no argument, `up` with nothing new, `down` with each prompt answer (n, empty, no input, an unknown answer then Y), `down N` with 13 odd counts (`2.0`, `0x1`, `02`, `+1`, `1e1`, `abc`, an empty one and more, read as Go's `strconv.Atoi` reads them), `down 2`, `history-sync`, an unknown subcommand, failures in `up` (a duplicate collection, an invalid record, an invalid view, a bad collection name; a good migration before the failing one is rolled back too), a failing `down`, `serve` stopping before it listens when a migration fails and applying a pending one before it listens, `migrate create` without a name and with each prompt answer (the file name it writes and its line endings), and `migrate --help` opening no data folder.
- **The third run** starts PocketBase and the `smrutibase` server with `--automigrate` on and makes 13 collection changes through the API (fields added, removed, renamed and changed, rules, indexes, auth options, a view, a delete, changes that must write nothing). It compares the whole text of every migration file written, then applies the files to a new data folder and reverts them, and does the same with a `migrate collections` snapshot. It also checks that `types.d.ts` is written and refreshed, and that an empty hooks file gets its reference line.
- **Run:** `node tests/migrations/migrations.mjs` (`--only=host`, `--only=js` or `--only=auto` for one of the three runs; `--json=out.json` to save the details)
- **Pass:** `Identical: 42/42` for the C# migrations, `42/42` for the `.js` files on the `smrutibase` server and `21/21` for `--automigrate`.
- **Last result:** 42/42, 42/42 and 21/21 on Windows x64 (2026-12-24). By design SmrutiBase has no rows for PocketBase's 8 built-in `.go` migrations, so the suite compares only the app's rows, and `create` writes a `.cs` template where PocketBase writes a `.js` one (the extension is masked; only the file name and its line endings are compared).
- **To add a case:** write a `.js` file in `pb_migrations` and a `.cs` file in `host/migrations` with the same base name, add it to `CASES` in `migrations.mjs`, then use it in a step.

### 4h. Automatic HTTPS: `tests/https/`

- **Proves:** `serve example.com` gets its certificate from a certificate authority, serves the app with it over HTTP/1.1 and HTTP/2, renews it, and says what is wrong when it can't; and visitors, the authority and the disk see the same as with PocketBase.
- **What it does:** `https.mjs` starts Pebble, Let's Encrypt's own test server (`tools/get-pebble.mjs` downloads the version in `tools/pebble/VERSION` and checks its SHA-256; it is never shipped), with a name server that sends every name to this computer and a proxy that keeps a log of the requests (`tests/lib/acme.mjs`). Six parts run at the same time, each with its own authority:
  - `start`: the certificate without a visitor, the chain, TLS versions, the redirects, unknown names, `www.`, the stored files and who can read them, the next start without a word to the authority, damaged files.
  - `visitors`: the same answers over HTTP/1.1 and HTTP/2, realtime, an upload and a download, a visitor that only knows RSA, 60 first visitors at once.
  - `http`: the check over TLS fails, and the one over HTTP takes over.
  - `failures`: a domain that leads nowhere, a broken connection, a refused nonce, an authority that asks for two hours of patience, a taken port, names that can't have a certificate.
  - `renewal`: a certificate that lasts 30 seconds.
  - `pocketbase`: both servers with the same authority and the same visitors, 60 lines compared; then each starts with the other's certificate folder. PocketBase takes Pebble for Let's Encrypt, because its Go reads `HTTPS_PROXY` and `SSL_CERT_FILE` on every system.
- On Linux the server speaks https with the test authority (`SSL_CERT_FILE`). Windows and macOS have no such variable for .NET, so there the proxy speaks http, checks the server's signatures, and signs again for Pebble, which wants https addresses.
- `containers.mjs` runs the server in Linux images with and without OpenSSL 3 (the matrix's distro jobs): with it https must work, without it the error must be clear and a plain `serve` must run.
- **Run:** `node tests/https/https.mjs` (`--only=start,renewal` for some parts)
- **Pass:** `HTTPS: all 57 checks passed` (58 on Linux and macOS, where the files' modes are checked too).
- **Last result:** 57/57 on Windows x64 (2027-01-01), and 58/58 on Linux and macOS in the [matrix of 2026-12-31](https://github.com/TejpallPathak/smrutibase/actions/runs/52896958451).
- **Not covered:** the real Let's Encrypt. [`skills/smrutibase/references/deploy.md`](../skills/smrutibase/references/deploy.md) says how to try its practice server on a public server.

### 4d. A developer's own server: `tests/sample/sample.mjs`

- **Proves:** a developer can build a server of their own from the NuGet package, as [EXTENDING.md](EXTENDING.md) describes, and it works. The package restores, the package's build file links what each OS needs, the program publishes with Native AOT and zero warnings, and its migration, hooks, route and cron job behave as written.
- **What it does:**
  1. Packs `src/SmrutiBase` into `samples/custom-server/packages/`.
  2. Publishes `samples/custom-server` from that package with its own NuGet cache (`artifacts/sample-packages`), so the package just packed is the one used.
  3. Starts the binary on a throwaway data folder and checks 12 steps with the SDK:
     - the publish (any IL/AOT warning fails it) and the files it wrote
     - the migration's collection and rules
     - the request hook trimming a title, and a title of spaces refused as blank
     - the model hooks counting words on create and update (whatever the client sends)
     - the owner-only rules (another user sees nothing and can't create in someone else's name)
     - the route for signed-in users (a 401 for guests)
     - the cron job, listed and run through the API, with its log entry
     - the admin UI from the package
- **Options:**
  - `--static-sqlite=<dir holding <rid>/libe_sqlite3.a or <rid>/e_sqlite3.lib>` packs static SQLite, as a release must, and checks the one-file build (PR CI on Linux; `tools/check.mjs` and the matrix on Windows, with `tools/bin/sqlite`).
  - `--jit` publishes without Native AOT (the guide's simpler path).
  - `--no-build` tests the binary already in `artifacts/`.
- **Run:** `node tests/sample/sample.mjs`
- **Pass:** `Sample: 12/12 steps passed (<rid>)`.
- **Last result:** 12/12 on Windows x64 with `--static-sqlite=tools/bin/sqlite` (2026-12-24): one file, with SQLite 3.53.4 linked in from the package. 12/12 on Linux x64 in CI, one file of 22.3 MB. The build made in AlmaLinux 8 passes on Ubuntu 20.04, Debian 11 and AlmaLinux 8. With `--jit` (2026-12-10): 12/12, about 340 files and 116 MB.

### 5. HTTP benchmark: `tests/bench/bench.cs`

- **Proves:** how fast SmrutiBase is compared with PocketBase under identical traffic.
- **What it does:**
  - Each round starts each server fresh, seeds 20,000 notes over 10 users, then runs each scenario for a fixed time.
  - The scenarios: create, view, list with filter and sort, expand, update, file download, bcrypt sign-in, and realtime with 1,000 SSE clients.
  - Rounds alternate between the two servers (ABBA order), and the results are medians.
- **Run:**

  ```sh
  dotnet run -c Release tests/bench/bench.cs -- --pb=tools/bin/pocketbase.exe --sb=artifacts/smrutibase-win-x64/smrutibase.exe
  ```

  Options:

  | Option | What it sets |
  |---|---|
  | `--rounds=5` | rounds |
  | `--seconds=4` | seconds per scenario |
  | `--notes=20000` | seeded notes |
  | `--rtClients=1000` | realtime clients |
  | `--names=A,B` | column labels, to compare two SmrutiBase builds |
  | `--only=text` | only the scenarios whose name contains the text, for example `--only=realtime` or `--only="auth list"` (creating the notes always runs) |
  | `--hooks=<dir>` | a JS hooks folder for both servers (`tests/bench/hooks`): adds four JS routes ("e.string", "e.json", "`$app.findRecordById` + e.json", and "find, set and `$app.save` a record"), and "view own user record" with a no-op `onRecordViewRequest`. `--only=c8` runs just these |
  | `--hooksA=<dir>`, `--hooksB=<dir>` | the hooks folder for one column only, for example the same build twice with `--hooksB` and `--names="no hooks,no-op hook"`: "view own user record" then shows the cost of one bound no-op hook |
  | `--rateLimits=A`, `B` or `both` | turns PocketBase's 4 default rate-limit rules on in that column, each allowing 1,000,000,000 requests, so the limiter runs on every request and never refuses one; compare the same build twice with `--names=off,on --rateLimits=B` |
  | `--memory` | adds each scenario's own peak working set (and private bytes on Windows), to see which one sets the peak |
  | `--cpus=4` | runs the servers on the first 4 logical CPUs only, as on a small server, and the load on the others (Windows and Linux) |
  | `--envA=NAME=value`, `--envB=...` | environment variables for one column's server, separated by `;` |
  | `--out=file.json` | save the results |

- **Read it:** the final table shows each metric for both servers and the ratio. Use a quiet machine on mains power, and compare only numbers from the same run.
  - A line `only N/1000 realtime clients subscribed` means some realtime clients never subscribed, and that round's realtime numbers don't count. The lines under it give the reasons: a server refusal, or the client running out of local ports ("Only one usage of each socket address ...").
  - Closed connections keep their local port in TIME_WAIT for about 2 minutes on Windows, which has 16,384 such ports. Each realtime run uses about 2,000. So before each one, the benchmark waits until enough are free and says so (`waiting for closed connections to free their ports`). Without that wait, `--only=realtime` rounds, which come seconds apart, ran out of ports (2026-12-08).
- **Last result:** 2026-12-23, 5 rounds of 3 s with `--memory` (about 11 minutes) on a quiet PC, PocketBase 0.43.3 (RESULTS §3): creates 3.82x, updates 3.81x, single records 1.59x to 2.22x, lists 3.83x to 27.77x and file downloads 1.26x faster, health about the same, bcrypt sign-in 1.22x slower, realtime p50 1.42x (auth rule) and 1.10x (public) better; peak memory 262 MB vs 3,265 MB.

### 5.1 Request-log table benchmark: `tests/bench/logsbench.cs`

- **Proves:** what auxiliary.db's `_logs` table costs, comparing two SmrutiBase builds that differ in it (task B27, decision D20).
- **What it does:**
  - Gives each build a data folder whose log holds the same entries (`--rows`, made with a fixed seed and spread over the 4.5 days before the run).
  - Each round works on a fresh copy, rounds alternate between the builds, and the results are medians. It measures:
    - start-up, also on a copy of the other build's folder;
    - the admin UI's logs page (stats and the first 50 entries) with no filter, errors only and the last hour;
    - request-log writes: at full speed (the entries the writer stores per second), then paced at `--rate` (CPU per 1,000 requests, and the share of requests logged);
    - a settings save that deletes the entries older than 3 days;
    - the paced load with logging off.
  - Each part sends its own URL, so its entries are counted exactly. On Windows the CPU is the server's cycle count (`QueryProcessCycleTime`).
- **Run:**

  ```sh
  dotnet run -c Release tests/bench/logsbench.cs -- --a=<one build> --b=<another build> --names=A,B
  ```

  Options: `--rounds=3`, `--seconds=4` (per write part), `--rate=10000` (requests per second when paced), `--rows=300000`, `--reads=15` (timed reads per logs-page request), `--only=paced` (only the paced writes and the load with logging off), `--out=file.json`. The paced parts also give the KB written to disk per request, which doesn't depend on whether a fast or a slow CPU core did the work, as cycles do. The default run of two builds takes about 6 minutes on the development PC (28 logical CPUs); 5 rounds took 9.
- **Last result (2026-12-22, 3 rounds, RESULTS §3.4):** the log writer of C5 against B29's: 1.9x the requests at full speed with half the memory, all of them logged, and a tenth or less of the disk writes per request. **The table itself (2026-12-16, 5 rounds, RESULTS §3.2):** PocketBase's table makes the admin UI's logs page 13x faster and errors-only lists 198x faster, makes `created` filters 66–279x slower (80–90 ms on 300,000 entries), and costs little on writes (CPU per logged request within the noise, the writer's top rate −2% to −13%).

### 6. Embedded database benchmark: `tests/dbbench/dbbench.cs`

- **Proves:** whether another embeddable database would beat SQLite for this workload.
- **What it does:**
  - Runs a PocketBase-style workload: one transaction per request, 300-byte rows, an index on (owner, created).
  - Engines: SQLite (4 configurations), Turso (3), Firebird embedded, LiteDB and DuckDB.
  - Each engine runs in its own process. There are 3 rounds with the engine order rotated, and the results are medians.
  - After every run it checks that no rows were lost.
- **Run:**

  ```sh
  dotnet run -c Release tests/dbbench/dbbench.cs
  ```

  Options:
  - `--only=sqlite-wal-normal-1writer,turso-mvcc-concurrent-cap8` limits the engines (names are listed in the script).
  - `--rounds=3` and `--seconds=3` set the rounds and the seconds per workload.
  - Firebird is skipped unless you pass `--firebird=<folder with fbclient>`, pointing to the Firebird 5 embedded kit from firebirdsql.org.
- **Last result:** SQLite with one writer handles about 19–20k commits/s at any writer count. Turso with MVCC is faster at concurrent writes only when capped at 8 writers, at the cost of heavy retries and 2–3x slower reads. Firebird, LiteDB and DuckDB were slower. Details and the decision are in RESULTS §6.

### 7. Smoke test on Linux distros: `tests/smoke/smoke.mjs`

- **Proves:** the binary runs on minimal Linux images with nothing installed. That covers OpenSSL-free crypto, SQLite, file storage and thumbnails, realtime, logs and zip backups. It also checks S3 storage and SMTP: over plain http or SMTP they must work; over https or SMTP with TLS, which load OpenSSL 3 on Linux, they must fail with a 400 while the server keeps running (D9). The fake S3 and SMTP servers run inside the test, so the server must share its network (`docker run --network host`, as `matrix.yml` does).
- **What it does:** 15 SDK steps against a server that is already running. The distro jobs also start each server with `--hooksDir=tests/smoke/hooks` and ask its route `/smoke-js`, which tries what depends on the platform (since 2026-12-23; a two-value route before).
- **Run:** start a server, then run:

  ```sh
  SMOKE_EMAIL=<superuser email> SMOKE_PASSWORD=<password> node tests/smoke/smoke.mjs --url=http://127.0.0.1:8090
  ```

- **Where it runs:** in CI, inside 12 glibc images and 2 Alpine images, for each Linux build and for PocketBase. Run it by hand from Actions > "Cross-platform matrix" with `targets=distros`.
- **Last result ([run of 2026-12-24](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868)):** 15/15 and the JavaScript route on every image: the glibc build made in AlmaLinux 8 on Ubuntu 20.04, 22.04 and 24.04, Debian 11, 12 and 13, AlmaLinux 8 and 9, Rocky Linux 10, Fedora, Amazon Linux 2023 and openSUSE Leap 15.6, and the musl build on two Alpine versions. PocketBase passes on all 14 too.

  A build made on Ubuntu 24.04 with the NuGet SQLite library fails on the three oldest distros, because it needs glibc 2.34 (RESULTS §7.2).

### 4e. The JavaScript engine and its binding: `tests/jsvm/`

- **Proves:** QuickJS-ng, built by us from the pinned source with each OS's own compiler, links into a Native AOT program with zero warnings, and the binding layer that JavaScript hooks run on (`src/SmrutiBase.Jsvm`, B9 phase 2) is correct and safe: what crosses between .NET and JavaScript arrives unchanged, errors cross both ways, limits stop runaway scripts without crashing the process, and nothing leaks.
- **What it does:**
  1. Downloads `quickjs-amalgam.zip` for the tag in `tools/quickjs/VERSION` and checks its SHA-256 (`tools/get-quickjs.mjs`), then builds the static library for the runtime id (`tools/build-quickjs.mjs`: MSVC on Windows, cc elsewhere; an unchanged build is skipped).
  2. Publishes `tests/jsvm` (`jsvm-check`) with Native AOT and that library; any IL/AOT warning fails it.
  3. Runs it with the expected engine version. Its 179 checks:
     - values from JS (numbers, bools, null, undefined, BigInt, dates, typed arrays, lists, objects in order) and from .NET (strings, numbers, dates, byte arrays, lists, dictionaries, other objects as host objects); JSON both ways; values 10,000 levels deep both ways, and cyclic objects, which cross as cycles (goja's `Export` keeps a cycle), without a stack overflow
     - strings: non-ASCII, emoji, NUL, lone surrogates, 100,000 characters, both ways
     - host functions (arguments, `this`, 100,000 calls) and host objects, whose handles are freed when JS lets go of them, cycles included
     - exceptions both ways: a JS error becomes `JsException` with name, message and stack; a .NET exception thrown in a host function becomes a JS error that JS can catch (goja's GoError, with `value` as a plain property, so `JSON.stringify` shows it), and comes back as the same .NET object if it doesn't; a JS error that passes through .NET stays the same JS value, and comes back to .NET as the same `JsException` the host function saw; each JS error kind thrown from .NET
     - errors from another VM (a hook handler runs in a VM of its own): a JS error comes back as the same error, made again with its name, message and own properties; a thrown object or string from its exported copy; if not caught, as the original `JsException` with the other VM's position
     - Go struct objects: a known property set through its accessor, an unknown one ignored in sloppy code and refused with goja's TypeError in strict code and by `Object.assign`, `Reflect.set` giving false; and `CallerThrows` from sloppy code, strict code and a built-in function
     - deep recursion: a RangeError, never a crash, on the main thread, a thread-pool thread, new threads with 16 MB, 1.5 MB, 1 MB and 512 KB stacks, the main thread and a thread-pool thread with the JS hooks plugin's own setting (the whole stack but the reserve, so the table shows the stack a hook really gets), a VM inside a host function, recursion through a host function and two VMs calling each other; a 256 KB thread is refused with a clear message
     - the time limit (an endless loop, one that catches every error, one inside a host function, endless promise jobs) and `Interrupt()` from another thread, both uncatchable in JS, and the memory limit (QuickJS-ng throws InternalError "out of memory", or `null` when even that error object can't be allocated: Windows' allocator gives the first, glibc's and macOS's gave the second); the VM is usable afterwards, and one that was interrupted is marked for replacing (`ShouldDiscard`)
     - promise jobs, use from many threads one after another, use from a second thread refused, 8 VMs in parallel, and a leak check over 3,000 rounds (objects, strings, atoms, allocations and handles)
  4. Prints the stack table (the JS stack each kind of thread gets and the recursion depth it reaches) and a timing table.
- **Run:** `node tests/jsvm/jsvm.mjs` (`--rid=<rid>` to build for another target where the compiler allows it; `--quickjs-lib=<path>` to use a library built elsewhere, as the distro containers do; `--no-build` to run the last build again)
- **Pass:** the last line reads `jsvm: all checks passed (277 checks)`.
- **Last result:** 233/233 on Windows x64 (2026-12-25), with 0 IL/AOT warnings. In CI it passes on Linux x64 and ARM64, Windows ARM64 and macOS, and the distro builds pass on Ubuntu 20.04 and 24.04, Debian 11, AlmaLinux 8, Fedora and two Alpine versions. With the server's 16 MB thread stacks, JavaScript recursed 15,634 levels on Fedora, 22,929 on Alpine and 3,710 on Windows, where MSVC gives the interpreter loop larger stack frames.

### 4f. JavaScript hooks: `tests/jshooks/`

- **Proves:** the `smrutibase` program runs a `pb_hooks` folder as PocketBase does (B9 phase 2 step 2): the loader, the executors pool, the hook functions with tags, `routerAdd` and `routerUse`, `Middleware` and `$apis`, the error classes, cron jobs, `require` with goja_nodejs's rules, `console`, `process.env`, `sleep`, the watcher, and the errors, printed lines and request logs that come out of all of them. Since step 3 also PocketBase's core JS API (`$app`, records, collections and fields, settings, the request and the events' fields, `unmarshal`, `$os`) with goja's values and errors, and JS migration files loading. Since step 4 also `$security`, `$app.db()` and `$dbx`, mail, and `$http.send` with `FormData` (sent back to the server itself), since part 5 `$filesystem` on the app's storage, file values, `toString`, `toBytes`, `readerToString` and `e.findUploadedFiles`, and since part 6 `$os` and `$filepath` in a folder of their own and `$os.cmd` running node, in two steps whose results read the same on every OS. Since 2026-12-24 also the rare members: lists and store objects changed in place, error classes after a transaction, a hook on a query, a file system hook, XML bodies, routes and a group added in `onServe`, and the OAuth2 `providerClient`; and `Object.keys`, spreads and destructured methods of a record, `$app` and an event (B28).
- **What it does:** both servers start with `--hooksDir=tests/jshooks/hooks`, `--hooksPool=2` and `--hooksWatch=false` (the watcher has a test of its own: on a fresh checkout it can report a change that lands in the compared output). `main.pb.js`, `require.pb.js` and `api.pb.js` (step 3; `lib/describe.js` prints a value's type, Go string and JSON) bind the routes, middlewares and hooks; `lib/` holds the modules `require` loads (a file, JSON, a folder with `package.json`, one with `index.js`, a `node_modules` package, a cycle, and broken ones: bad JSON, a syntax error, a module that throws). 151 steps send raw requests and compare the status, `content-type` and `location`, the body, and what the server printed to stdout and stderr during the step (Go's log prefix removed). The answers cover `e.json` (number formats, `?fields=`, values JSON can't hold, functions, dates, BigInt), `e.string`, `e.html`, `e.blob` (number arrays, strings, typed arrays, buffers), `e.noContent`, `e.redirect`, a handler that answers nothing, a handler given as a string, the request store, thrown errors (`ApiError` and its subclasses with data, plain errors, strings, Go errors, a Go panic answered by `pbPanicRecover`), middleware order and priorities, `$apis` middlewares, record and other hooks with tags, promises, `cronAdd`/`cronRemove` with the crons API, `require` and its errors (also caught in JS), and the pool under 5 requests at once. Step 3's 31 steps call the JS API: the request (`url`, headers, path values, `e.response.header()`), `e.requestInfo()` with JSON and form bodies, `e.auth` for a guest, a user and a superuser, every field type through `get`, the typed getters and `JSON.stringify` (filled and empty), record helpers, `new Record`, `load`, saves, `saveNoValidate`, `validate` and their errors, the finders and their errors, a new collection with field lists saved and deleted, an auth collection's options changed and `unmarshal`, the settings read, changed, saved and refused, `DateTime` and `$os.getenv`, the record request hooks (create, update with a model hook, a 409 refusal with data, view, list, delete), OAuth2 sign-up and sign-in through the fake provider (`e.oAuth2User`, `e.createData`, `e.isNewRecord`), and `refreshTokenKey()` with the old token refused. Step 4's step calls `$security`: every hash, HMAC and random-string function, `equal`, a JWT made, parsed and refused, and `encrypt`/`decrypt` (random values compared by length and alphabet; `tests/probe/security-probe.mjs` covers the edges). Its later steps call `$app.db()` and `$dbx` (`tests/probe/dbx-probe.mjs` covers the edges), then `MailerMessage`, `$app.newMailClient().send()` and `$mails` through a mailer hook that sends nothing, with the errors it throws caught by the script (an Error, a TypeError, a renamed error, a RangeError, an object, a string, an `ApiError`) and one not caught (`tests/probe/mails-js-probe.mjs` covers the edges). Then the request logs of those steps (a panic's Go stack and a thrown string's position masked) and the other log entries. Then 20 load cases through `superuser create`, each with its own small hooks folder, run with `--hooksWatch=true` (the error is printed and loading goes on) and `false` (PocketBase's panic text, exit code 2): a file that throws, a syntax error, Go panics from native functions, a Go error caught in JS, a bad and a duplicate cron job, bad `routerAdd`/`routerUse` arguments, two files, the file name pattern, console output, JS migration files (the globals a migration has: `migrate` and the models but no `$app` or `$apis`; a file that throws, a syntax error, `$app` used at load), and (Windows only) a hooks folder given in lower case. Where PocketBase's random load order decides the output (two files, one failing, without `--hooksWatch`), that output is left out. Last, the watcher: a hooks file changes under a running server (Linux and macOS restart the process and serve the new handler; Windows prints that a restart isn't supported).
- **Waiting for the output:** before and after each step the suite waits until the server has printed nothing for 40 ms (at most 2 s), so each printed line stays with its own request. Without it, a request's line could arrive in the next step on a slow runner (found on the linux-arm64 runner, 2026-12-13).
- **Masked:** ids and dates, also inside longer texts (URLs, headers, JSON a hook wrote). Each engine words its own error messages, so the text after "TypeError: " or "SyntaxError: " is masked and the position kept (what follows " at "); columns are dropped. Go's json v2 writes "unable to" or "cannot" at random, read as "cannot".
- **Known difference:** a second answer in one request: Go buffers a small answer and sets its length at the end, so it appends the second; SmrutiBase sends the first with its Content-Length and drops the rest.
- **Run:** `node tests/jshooks/jshooks.mjs` (`--scenario-only` skips the load cases and the watcher, `--load-only` runs only those, `--kinds=pb` one server; `--json=out.json` saves the details)
- **Pass:** the last line reads `Identical: 197/198; known differences: 1; same status code: 198/198` (198 rows on Windows, where the lower-case and 8.3 short-name cases add four; 194 elsewhere).
- **Last result:** 197/198 identical with the 1 known difference on Windows x64 (2026-12-24). `Content-Length` is compared too, up to 2 KB, where Go starts sending in chunks.

### 4g. The skill for app builders: `tests/skill/`

- **Proves:** the skill for people who build on SmrutiBase, and for their coding agents (`skills/smrutibase/`, D27), says what the program does today.
- **What it does:**
  - Its files: the name and description, the links between its pages and into this repository, and the versions it names.
  - Its commands and flags against the program's `--help`, both ways: a new flag that the skill doesn't mention fails, and so does a flag the program no longer has.
  - Every member of `$app`, `$apis`, `$security` and the others it names exists in a hook, and the old names it warns about don't.
  - Its examples run: every code block with `file=` is written into a project in a temporary folder, the lines of the `sh run` block make the superuser and start the program there, and then its scripts run through the SDK. Raw requests check its table of refused requests, its hooks, routes, transaction and scheduled job, and its settings with the flags of its service file.
  - Its C# lines are those of `samples/custom-server`, which test 4d builds.
- **Run:** `node tests/skill/skill.mjs` (`SMRUTIBASE_EXE` for another build)
- **Pass:** the last line reads `Skill: all 44 checks passed`. It takes about 2 seconds.
- **Last result:** 44/44 on Windows x64 (2026-12-24).
- **To add an example:** give its code block a name after the language, as in ```` ```js file=sb_hooks/x.pb.js ````, and check what it does in `skill.mjs`.

### 8. Operating systems and CPUs: `.github/workflows/matrix.yml`

- **Proves:** each OS/CPU target builds with zero AOT warnings, passes the unit tests, the probes, compat and the HTTPS suite, builds QuickJS-ng with its own compiler and passes the binding checks (test 4e), builds and passes the sample from the NuGet package (test 4d; on osx-x64 this checks the package's linker flag), and passes the frontends and admin UI where a browser exists. It also runs a short benchmark. `distros` also builds the sample in AlmaLinux 8 with the package's static SQLite and runs it on Ubuntu 20.04, Debian 11 and AlmaLinux 8, and builds the binding checks in AlmaLinux 8 (clang, glibc 2.28) and Alpine (musl) and runs them on Ubuntu 20.04 and 24.04, Debian 11, AlmaLinux 8, Fedora and Alpine 3.20 and latest.
- **Targets:** `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`, `win-x64`, `win-arm64`, plus `distros` (test 7, plus old x64 CPUs under QEMU).
- **Run:** GitHub Actions > "Cross-platform matrix" > Run workflow, with `targets` set to `all` or a comma list.
- **Last result:** every target, [run of 2026-12-24](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868): compat 487/487, the JS hooks suite with its 1 known difference, the sample 12/12, the frontends and the admin UI (39/39) where a browser exists, SmrutiBase 15/15 on the emulated Cortex-A53, and every distro row of the release builds. Both Windows targets passed the JS hooks suite in a [second run](https://github.com/TejpallPathak/smrutibase/actions/runs/51489127547), after a fix to that suite (RESULTS §7.1). The code of version 0.1.1 passed on every target too ([run](https://github.com/TejpallPathak/smrutibase/actions/runs/51532946055)), except that the binding checks' program didn't link on osx-x64 (fixed since; the server and the sample passed there). Neither run had the unit tests and the probes yet.
  - Under QEMU, SmrutiBase refuses to start on a Core 2 Duo: .NET 11 needs an x86-64-v2 CPU, while PocketBase runs there.
  - Nehalem and Haswell CPUs run both servers.
  - The `linux-arm64` job runs both servers under `qemu-aarch64` on Cortex-A53 (armv8.0 without LSE, .NET 11's Linux minimum), Cortex-A55 and Neoverse-N1 (`--help`), and on Cortex-A53 also `serve` with the smoke test and a JavaScript route (TASKS A3). Its table is `oldcpu` in the job summary. Pass: no `fails` or `FAIL` cell. Both servers get `--automigrate=false`, because they share a migrations folder.

### 8b. Releases: `.github/workflows/release.yml`

- **Proves:** the files a release ships work.
  - Each of the 6 release builds publishes with zero IL/AOT warnings.
  - Each prints the release's version (`--version`).
  - Each passes the 15-step smoke test and a JavaScript hooks route (`tools/release/smoke-binary.mjs`; `tests/smoke/hooks/smoke.pb.js`: the engine and its recursion, the database, files, a folder opened with `$os.openRoot`, child processes, HTTP, crypto and a template). The glibc builds run inside `almalinux:8-minimal` (glibc 2.28), the musl build inside `alpine:latest`, the Windows and macOS builds on their runners.
  - The NuGet package holds the 5 static SQLite libraries, and the sample published from it in AlmaLinux 8 passes its 12 checks (`tests/sample/sample.mjs --no-build`).
  - Linux and Windows archives must be one file (`tools/release/pack-archive.mjs` refuses a shared library beside the program).
- **Run:** a dry run at Actions > Release > Run workflow (no release is made), or a tag `vX.Y.Z` on `main` (`docs/RELEASING.md`). About 15 minutes either way.
- **Last result:** a complete build of version 0.2.5 ([dry run of 2026-12-31](https://github.com/TejpallPathak/smrutibase/actions/runs/52922493222)): all 6 platforms, the package, the sample and the checksums passed.
- **Locally (Windows):**
  - `node tools/release/smoke-binary.mjs --exe=artifacts/smrutibase-win-x64/smrutibase.exe --expect-version=<v>`;
  - `node tools/release/pack-archive.mjs --rid=win-x64 --version=<v> --from=artifacts/smrutibase-win-x64 --out=<folder>`.

  The Linux build script needs Docker, so it runs only in CI.
- **Last local result (Windows x64):** the smoke helper passed 15/15 and refused a wrong version; the hooks route gave 8 of 8 parts `ok` on both servers, and a 500 that names the part when one was broken on purpose; the win-x64 zip held one folder with the 4 files and the skill for app builders.

### 9. Feature probes: `tests/probe/`

- **Proves:** every feature matches PocketBase in more cases than the compat suite holds, including errors and edge cases. This is the largest suite: 124 probes, about 116,600 lines compared.
- **Run them all:** `node tests/probe/run.mjs` (about 4 minutes; `--only=dbx,views` for some, `--list` to see them). It is part of `check.mjs --pr` and of every pull request's CI.
- **How it judges:** most probes print one line for each case. The runner starts each one on PocketBase and on SmrutiBase, and every line must be the same. The others check SmrutiBase alone (memory, speed under load, updates at the same time) and fail by themselves. A new `*-probe.mjs` file is picked up by its name.
- **Known differences** are exact lines in `tests/probe/known/`, with the reason in `tests/probe/expected.mjs`. A known difference that changes, or that is gone, fails too. `--accept` writes these files from a run: read their diff, and keep it only when the difference is meant.
- **Pass:** the last line starts with `Probes: all 124 passed`. When a probe fails, both outputs are in `artifacts/probes/`.
- **Last result:** all 124 on Windows x64 (2027-01-01). It fails on release 0.1.0, as it should: its memory leak and its missing members show up in 4 probes.
- **JS recursion depth:** `node tests/probe/js-depth-probe.mjs [pb] [sb]` loads a hooks file that finds the deepest JS recursion at load (main thread) and in a route (3 requests, thread pool), and prints one table row per server. Windows x64, 2026-12-11: PocketBase more than 131,072 levels (goja's stack is on the heap); SmrutiBase 3,682 at load and 3,679–3,680 in the route with 16 MB thread stacks (286 with .NET's default 1.5 MB, 1,807 with 8 MB).
- **One probe by hand:** it starts one throwaway server and prints one line per case. Ids, dates and random names are normalised.

  ```sh
  node tests/probe/views-probe.mjs pb > pb.txt
  node tests/probe/views-probe.mjs sb > sb.txt
  diff pb.txt sb.txt
  ```

- **Probes:**
  - `fields-probe.mjs` (B38, 2026-12-24: `?fields=` in every kind of answer, nested paths, `:excerpt` and the expressions it refuses, and that a field shows the same with it as without; 137 lines, identical)
  - `memory-probe.mjs` (C10, 2026-12-24: the memory of seven servers under seven kinds of steady work must level off: records, sign-ins, files, realtime clients that come and go, batches and refused requests, JavaScript hooks, a superuser's work. It sees a leak of about 1 KB for each request)
  - `concurrent-updates-probe.mjs` (C7, 2026-12-23: hundreds of updates of one record at once: counters, a stock with a minimum, files, select values, relations, a counter in a JS hook, copies of a record, a rollback, realtime events; each on a plain collection and on one with a validate hook of its own. Against SmrutiBase each of the 36 lines must say `ok`; against PocketBase most say `lost`, because it loses updates. About 10 s; it also runs in PR CI and as the `concurrency` step of `check.mjs`)
  - `superuser-tools-probe.mjs` (B36, 2026-12-23: the SQL console, emptying the log, the OAuth2 provider list and a view query's dry run, for guests, users and superusers, with broken bodies and queries; 163 lines, 1 difference on purpose)
  - `write-group-probe.mjs` (C1, 2026-12-22: record writes that share a transaction. 200 requests at a time on one `UNIQUE` value, refused writes among good ones, creates, updates, deletes and batches that must add up, and the server killed in the middle of a load: every write that was answered must still be there. Each line must say `ok`, on both servers)
  - `slow-reads-probe.mjs` (C3, 2026-12-22: how long single-record views take while 8 slow lists run on 2 CPUs; it prints timings, so nothing to compare line by line)
  - `json-body-probe.mjs` (B25 and B19, 2026-12-22: broken bodies with Go's error texts, and values nested up to 10,001 levels, rules that read a JSON value of the body, 512 lines)
  - `quoted-printable-probe.mjs` (B41 and B42, 2026-12-25: form parts sent as quoted-printable, and odd or broken forms, 267 lines)
  - `go-texts-js-probe.mjs` (T6, 2026-12-25: the texts of Go's `fmt`, `strconv`, `time` and `mime`, 609 lines; a third argument runs some groups only, for example `printf,dates`)
  - `values-js-probe.mjs` (B43, 2026-12-25: large whole numbers, and the values of records and query rows in templates, 409 lines)
  - `file-types-probe.mjs` (B44, 2026-12-25: the detected type of 2,214 files made by the probe)
  - `api-preview-probe.mjs` (B46, 2026-12-26: the examples and sample answers of the admin UI's API preview, for 12 kinds of collection. It needs `curl`. A third argument names one collection, and a line with `WRONG` says what isn't true)
  - `zones-js-probe.mjs` (B44, 2026-12-25: time zones from an archive and a folder made by the probe, and JavaScript's dates in the computer's own zone, 2,345 lines)
  - `bytes-js-probe.mjs` (B44, 2026-12-25: bytes that aren't valid text, and BMP thumbnails, 370 lines)
  - `exports-js-probe.mjs` (B55, 2026-12-26: 94 kinds of JavaScript values given to 16 places that take any value: an answer, text, each kind of field, the store, the log, a query, a template)
  - `buffers-js-probe.mjs` (B55, 2026-12-26: 24 kinds of buffers given to every method that reads into one or writes one, 408 lines)
  - `os-file-js-probe.mjs` (B56, 2026-12-26: every method of an open file, opened in 10 ways, closed, renamed or removed under way, 2,230 lines)
  - `os-root-js-probe.mjs` (T6, 2026-12-26: every method of `$os.openRoot` with about 50 kinds of paths and links, and what is on the disk afterwards, inside and outside, 1,480 lines)
  - `os-cmd-js-probe.mjs` (B54, 2026-12-26: `$os.cmd` with pipes, files, killed programs, odd exit codes, wrong order, environments and names, 244 lines)
  - `http-answers-js-probe.mjs` (B57, 2026-12-27: `$http.send` with servers that answer oddly, and TLS errors, 2,256 lines)
  - `flags-js-probe.mjs` (B58, 2026-12-27: every flag type of a hook's console commands, and the completion scripts, 7,218 lines)
  - `models-js-probe.mjs` (B59, 2026-12-27: values of every kind put into fields, collections, settings and records, and `unmarshal` into each of them, 8,559 lines)
  - `go-templates-js-probe.mjs` (B61, 2026-12-27: `$template` with the templates, values and formats of Go's own tests, 8,400 lines)
  - `structs-js-probe.mjs` (B62, 2026-12-27: values of every kind put into the Go objects a script makes, and the methods it can't replace, 1,771 lines)
  - `scans-js-probe.mjs` (B63, 2026-12-28: every kind of value that SQLite gives, into every kind of place a script has for it, in columns of 13 types, and as the stored value of each field type, read in a hook and through the API, 33,565 lines)
  - `template-values-js-probe.mjs` (B64, 2026-12-28: `$template`'s own functions with values of every kind, and with the bindings' functions, 11,430 lines)
  - `go-regexps-js-probe.mjs` (B65, 2026-12-28: the patterns of Go's own tests as patterns of a text field, with their texts and 40 others, 908 lines)
  - `smtp-answers-probe.mjs` (B54, 2026-12-26: about 230 answers of mail servers: odd, refused, cut short, with broken encryption, 1,413 lines)
  - `concurrent-sign-ins-probe.mjs` (B45, 2026-12-25: first sign-ins of one user at the same moment, and a hook that throws while the device is stored, 8 lines)
  - `form-body-probe.mjs` (B19, 2026-12-22: form bodies on the settings, collections and batch routes, 143 lines)
  - `encryption-probe.mjs` (B11, 2026-12-22: `--encryptionEnv` with right, wrong and missing keys and broken stored values, each server on the other's data; `--restore` adds SmrutiBase's restore checks)
  - `json-text-probe.mjs` (B16, 2026-12-22: the exact bytes of JSON answers, 58 lines)
  - `webp-thumbs-probe.mjs` (B15, 2026-12-22: thumbs of WebP files, 543 lines; a folder as the third argument runs your own files)
  - `file-ids-probe.mjs` (B32, 2026-12-22: creates with ids that point into other records' folders, by a guest, in a batch and from a hook without checks; it prints each answer and every stored file that changed, and exits with 1 when one was lost; 58 lines, identical to PocketBase 0.43.3)
  - `log-queue-probe.mjs` (B29, 2026-12-22: a failed log write must not stop the ones after it, and a burst of 60,000 requests must all be logged)
  - `types-probe.mjs` (B9 phase 2 step 5, 2026-12-22: PocketBase's TypeScript declarations against what a hook really gets: about 3,400 members of 106 types, the globals and namespaces, and the events of 65 hooks, looked up in both servers; it prints what SmrutiBase lacks, and `--own` checks that SmrutiBase's `types.d.ts` declares nothing it lacks)
  - `equality-js-probe.mjs` (B31, 2026-12-25: whether two objects for one Go value are equal, with `===`, `==`, Object.is, `switch`, `includes`, `indexOf` and `lastIndexOf`: every value a hook can reach read twice, its fields, the event of each hook that ordinary requests fire, and 60 cases such as records in lists, the store, transactions, file modes, months and `Map` keys; 276 lines, 48 known differences. It shares its values with `keys-js-probe.mjs`)
  - `keys-js-probe.mjs` (B28, 2026-12-24: `Object.keys` of every value a hook can reach, of its fields' values and of the event of each of the hooks that ordinary requests fire, then `for...in`, spreads, destructured and detached methods, property descriptors, and a script that adds, replaces or deletes a property; 370 lines, 12 known differences. It shares its values and its requests with `types-probe.mjs`: `tests/lib/js-values.mjs`)
  - `rare-js-probe.mjs` (B9 phase 2 step 6, 2026-12-24: the rare members of the JS API, 708 lines, identical: every kind of flag and flag group, completions and help templates of a hooks file's commands, query hooks and log functions, column types, `trigger`, `e.router`, file system and mail hooks, `intercept`, XML bodies, `multipartReader`, `scan` and `unmarshalJSON`, the OAuth2 `providerClient`, and lists, store objects and errors changed or caught by a script; group names as a third argument run only those)
  - `vm-memory-probe.mjs` (C9, 2026-12-24: the server's memory while more JS handlers run at once than the pool has VMs; it must level off. `SMRUTIBASE_EXE` measures another build)
  - `extras-js-probe.mjs` (B9 phase 2 step 4 part 11, 2026-12-22: `$apis.gzip`, `static`, `recordAuthResponse` and `enrichRecord(s)`, hooks bound on `$app`, `Buffer`, the logger, field, collection and settings methods, query contexts, `drySubmit`, 29 command lines on commands a hooks file adds, and the members the types probe found; 305 lines, identical; group names as a third argument run only those)
  - `app-js-probe.mjs` (B9 phase 2 step 4 part 10, 2026-12-22: the rest of `$app` and of a record in JS hooks, 396 lines in 25 groups, each script sent to a route that runs it: counting, filter functions, tokens, expands with a fetch function, `RequestInfo` and access rules, the auth-support finders, logs, tables, views, imports, transactions with `txInfo().onComplete`, contexts, time zones, the cron scheduler, a real SSE client that reads what the script sends, raw record values and backups; name groups to run only those; set `ZONEINFO` to Go's `zoneinfo.zip` to compare named zones on Windows; identical to PocketBase but for 1 known difference, which `expected.mjs` explains)
  - `request-js-probe.mjs` (B9 phase 2 step 4 part 9, 2026-12-22: 82 requests to routes that use `Cookie`, `e.setCookie`, `e.request`'s cookies, form values, multipart form, basic auth, `protoAtLeast` and body, `e.bindBody` with good and bad bodies, `e.xml`, `e.stream`, `e.flush` and `e.fileFS` with ranges and conditions, and `$apis.bodyLimit` met while a chunked body is read; status, chosen headers and body; 81 identical, the other is a JSON syntax error's text)
  - `public-files-probe.mjs` (B33, 2026-12-22: the public folder's content types, folders, missing files, ranges, conditional requests and HEAD, 34 cases; 33 identical, the other is Windows' registry type for `.js`, which Go reads)
  - `forms-js-probe.mjs` (B9 phase 2 step 4 part 8, 2026-12-21: the four forms in JS hooks, each case a line of values run in one route: their fields and JSON, `validate()` errors (ozzo's `Length` counted in bytes), `TestEmailSendForm.submit()` to the fake SMTP server (the subject and recipient of each email), `TestS3FilesystemForm` with S3 off, on the fake S3 server (each request it got) and on a closed port, `AppleClientSecretCreateForm` with P-256, P-384, RSA, SEC 1 and broken keys (each secret decoded and checked with the public key, its times shown as `exp - iat`), `RecordUpsertForm` on a base collection (hidden fields, modifiers, access levels, the save's errors) and on `users` and `_superusers` (email, verified and password checks), `setApp` and `setRecord` with their goja errors, five Go panics (500), then the settings routes that use the same forms and the identity length of `auth-with-password`; the S3 test's random prefix masked and the routes' JSON parsed and written again (B16); 38 lines, identical)
  - `template-js-probe.mjs` (B9 phase 2 step 4 part 7, 2026-12-21: `$template` in 32 cases run in one route on one shared registry, each a line of values: escaping in text, attributes and attribute names, URLs, `srcset`, script values, JS strings, template literals and regexps, script and HTML comments, CSS values, strings and URLs, RCDATA and meta refresh URLs; the `raw` func and the predefined escapers; `printf` and the builtins with their errors; actions, variables, `define`, `template` and `block`; parse, escape and execution errors; renderers reused and their cached errors; dates and Go's time values, a record and its collection, Unicode; `loadFiles` and `loadFS` with `$os.dirFS` on a work folder, `loadFiles()` with no names before and after `loadString("")` is cached, and `addFuncs`; the work folder and a func's address masked; 221 values, identical)
  - `os-js-probe.mjs` (B9 phase 2 step 4 part 6, 2026-12-20: `$os` and `$filepath` with the values they give, in 100 cases run in order on one work folder: the path functions with Windows' rules, `walk` and `walkDir` with what the callback returns or throws, `stat` and the FileInfo, FileMode and DirEntry values, the file functions and their errors, `dirFS`, `openRoot` and `openInRoot` with `os.Root` and `*os.File`, `$os.cmd` running node (output, exit codes, folder, environment, input, pipes, the process state), and Go's `time.Time` and `time.Duration` from a modification time; the work folder, node's path and a file's creation and access times masked, and `sub/c.md` given a fixed modification time; the expected output is for Windows; identical)
  - `dbx-probe.mjs` (B9 phase 2 step 4: `$dbx`'s expressions and the SQL they build, the builders and where their queries run, `newQuery` with `{{table}}`, `[[column]]` and `{:name}`, `one`, `all`, `column`, `row` and `rows` into `DynamicModel`, `arrayOf`, the null helpers and records, every SQLite value into every kind of target with database/sql's errors, `recordQuery`, `collectionQuery`, `logQuery`, transactions, goja's field names and Go's panics, a builder's `model()` (DynamicModels, expressions, records and collections) and `queryBuilder()` with goja's argument errors, `select().model()`, queries without FROM and `execute()`'s result as JSON; then a second server with `--dev` and the SQL lines it prints for 18 queries, times masked; identical, 291 lines)
  - `system-tables-probe.mjs` (2026-12-16: `_collections` and `_params` in `sqlite_master`, auxiliary.db's `_logs` with its indexes, and a collection's stored `fields`, `indexes` and `options`, byte for byte against a fresh PocketBase; then a data folder with an older build's tables and three log entries, opened by the server and restored from a backup into a fresh one, every row, view, setting and log entry kept; prints `system tables: all 25 checks passed`; run it with no argument)
  - `security-probe.mjs` (B9 phase 2 step 4: every `$security` function with odd arguments, goja's conversions and Go's panics; random values printed by length and alphabet, `encrypt`'s output decrypted with Node's AES-GCM, a ciphertext made in Node decrypted by the server, the server's JWTs checked with Node's HMAC; then the request log of the calls that panicked; identical, 416 lines)
  - `filesystem-js-probe.mjs` (B9 phase 2 step 4 part 5, 2026-12-20: `$filesystem` (the local filesystem, `s3`'s argument errors, the file constructors with `fileFromURL` against a local server), the readers and what they open (Go's `bytes.Reader`, `os.File`, `io.SectionReader`), `toString`, `toBytes` and `readerToString`, `$app.newFilesystem()` and `newBackupsFilesystem()`, `e.findUploadedFiles`, files in `FormData` and mail attachments, record file values and Go `[]byte` values, 122 cases in one route; the work folder, random name parts, temporary names and the eTag's time masked; identical but the two known differences its header lists, a FormData file's identity and a changed element of a struct's `[]byte` field)
  - `http-js-probe.mjs` (B9 phase 2 step 4, 2026-12-19: `FormData` and `$http.send`, about 130 cases run inside one route against a local server that logs every request, so the request each case sent is printed with its headers in the order they arrived; answers of every kind (JSON, binary, gzip, chunked, cookies, status codes, redirects, timeouts), request bodies, headers and URLs with Go's errors and their JSON, and proxies from `HTTP_PROXY`, `HTTPS_PROXY` and `NO_PROXY` on a second server; ports, dates and multipart boundaries masked, Go's map order sorted; identical, 855 lines, but the strict-mode delete message its header lists)
  - `mails-js-probe.mjs` (B9 phase 2 step 4, 2026-12-16: `MailerMessage` and its views in sloppy and strict code, `newMailClient()`, `$mails`, the mailer hooks and the messages the fake SMTP server received; identical, 2,766 lines, but the same message)
  - `js-nesting-probe.mjs` (B9 phase 2 step 4: values 100 to 10,002 levels deep and cyclic ones, from Go to JS (a request body) and from JS to Go (`createJWT`, `unmarshal`, `e.json`), with the request log; identical, 44 lines on PocketBase, apart from B25's request bodies past 1,000 levels and the by-design partial `e.json` of a cyclic or NaN value, which PocketBase sends in part or not at all)
  - `truncate-scaffolds-probe.mjs` (B23: the truncate and scaffolds routes, with cascades, file clean-ups, realtime events, rollbacks and the request log; identical, 44 lines)
  - `installer-probe.mjs` (B22: `serve` with no superuser; a fake `rundll32`, `xdg-open` or `open` first on the PATH records the URL instead of a browser opening, so it is safe to run on a desktop; identical, 34 lines)
  - `dev-probe.mjs [pb|sb] [timeout]` (B22: what `--dev` prints, request by request, then `--queryTimeout=1` on a slow filter and the request log details of failed lists; `timeout` runs only the second part; identical, 161 lines)
  - `complete-probe.mjs` (B22: cobra's `__complete` for 40 command lines; identical, 121 lines, with each program's descriptions masked)
  - `collection-case-probe.mjs` (B21: collection names in another letter case on every route, in filters, rules and expands, batch items and realtime topics; identical)
  - `pocketbase-data-probe.mjs` (B67: an app from PocketBase 0.43.3, 0.36.0 and 0.23.0 moved to SmrutiBase, restored from its backup and opened as a folder; every answer compared with PocketBase's own on the same data. The older versions' backups are in `tests/lib/pocketbase-data/`, made by `tools/gen-pocketbase-backups.mjs`)
  - `command-js-probe.mjs` (T6: every method and field of a console command that a hooks file makes, asked in a request: texts, flags, groups, help and usage, contexts, argument checks, completion scripts; identical, 187 lines)
  - `request-paths-probe.mjs` (B72: requests that the SDK never sends: odd paths and page numbers, other body types; identical, 129 lines)
  - `record-bodies-probe.mjs` (B73: record bodies with odd values, and rules that read the body after the write; identical, 237 lines)
  - `hook-answers-js-probe.mjs` (B74: what hooks do to answers, batches and long lists with an enrich hook; identical, 181 lines)
  - `collections-odd-probe.mjs` (B75: collections with odd definitions, texts in double quotes, a realtime client while collections change; identical, 69 lines)
  - `png-files-js-probe.mjs` (B76: 2,672 good and broken PNG files; identical)
  - `json-values-js-probe.mjs` (B77: JSON texts in json fields, realtime events with them, half of a surrogate pair everywhere; 415 lines, 6 known differences)
  - `dynamic-model-js-probe.mjs` (B70: every kind of field of a `DynamicModel` with values of every kind, its lists and maps changed in place, a query's rows that a script changes and sends, and `e.bindBody` from forms, JSON and XML, 1,831 lines, 1 known difference)
  - `token-key-js-probe.mjs` (B100: `tokenKeyChanged` in the JSON of an auth record, in answers, batches, realtime events and hooks; identical, 51 lines)
  - `inflector-js-probe.mjs` (B101: `$inflector` with texts of many alphabets and every kind of value; identical, 861 lines)
  - `error-values-js-probe.mjs` (B102: an API error's status, message and data changed by a hook, and a sign-in provider's `extra`; identical, 42 lines. Release 0.2.5 fails it)
  - `realtime-idle-js-probe.mjs` (B100: which realtime connections a message keeps open; identical)
  - `members-js-probe.mjs` (B95 to B98: about 200 members of the JavaScript API that few hooks use, validation errors with params, what a function throws, wrong S3 addresses, broken JSON of a collection)
  - `dates-js-probe.mjs` (B71: every text that becomes a date with one character changed at each place, layouts, a time's own readers, arithmetic, a JavaScript `Date` as text, date fields; identical, 1,599 lines)
  - `look-path-js-probe.mjs` (T6: how `$os.cmd` finds a program by its name when the server runs with another PATH: relative folders, quotes, gaps, the same program twice, on Windows other lists of endings; Linux and macOS have cases of their own; identical, 288 lines on Windows)
  - `storage-js-probe.mjs` (B69: the storage on disk at its edges: odd file names, copies, damaged side files, folders, thumb sizes, very long paths; identical)
  - `backups-safety-probe.mjs` (B66: SmrutiBase alone; files deleted while a backup is made, 18 good and damaged backups restored or refused, a data folder that can't be moved, a restore inside a transaction, migrations newer than the backup. A large file in the data folder makes the requests meet the backup on purpose. Release 0.2.1 fails it)
  - `backups-folder-probe.mjs` (B18: what a backup holds and what a restore replaces, with extra files and folders and a link in the data folder, and handlers that change the exclude lists; the zips are identical, the restore section compares only on Linux and macOS because PocketBase refuses restores on Windows)
  - `collections-edit-probe.mjs` (B13: a PATCH with a new field list, collection renames and the views that follow, system collections and fields, every field type's settings checks, indexes, bodies that can't be decoded; identical)
  - `regex-probe.mjs` (B13: Go's regexp syntax errors, matching with Go's meaning, autogenerate patterns; identical)
  - `field-checks-probe.mjs` (B12: URL and email values and domain lists, text, editor, date and JSON limits, primary key checks, field options as stored; identical since B13)
  - `ratelimit-probe.mjs` (B10: rules by path, method, prefix and collection tag, audiences, superusers and excluded IPs skipped, trusted proxy headers, the 429 answer and its log, the clean-up job, the OTP attempt limit and the limiters dropped on a settings save; identical since B13)
  - `collections-import-probe.mjs` (B10: the form and its errors, new collections, failures with PocketBase's indented error text, updates by id and by name, renames in letter case, `deleteMissing` for collections and fields, an index that loses its column, the request log; identical since B13)
  - `hook-order-probe.mjs` (the hooks that 18 record saves and deletes, 11 collection creates, updates and deletes, 2 settings saves, 2 backups and 5 auth emails fire, in order, with the backup exclude lists and the email meta keys: PocketBase gets a generated `pb_hooks` file that logs every hook, SmrutiBase runs as `tests/hookorder`, a small program on the library that binds the same hooks; the probe builds it first)
  - `rules-probe.mjs` (filters, rules, `@collection`, `_via_`, `:changed`, realtime options)
  - `field-values-probe.mjs` (odd JSON values in every field type and the date field's cases: PocketBase's field setters on the request path)
  - `geopoint-probe.mjs`
  - `views-probe.mjs`
  - `batch-probe.mjs`
  - `backups-probe.mjs`
  - `backups-cron-probe.mjs`
  - `crons-probe.mjs` (the crons API and who may call it, the system jobs and their order, the backup job following `backups.cron`, scheduled backups run by hand with their names and `cronMaxKeep`, a failing backup with its error log and the alert email to every superuser, the OTP and MFA clean-ups with their realtime delete events, the logs clean-up and database optimize jobs, and the request log of the crons routes; `--tick` waits for a minute tick of `* * * * *` to see when a scheduled backup starts)
  - `settings-probe.mjs`
  - `settings-edge-probe.mjs`
  - `files-probe.mjs`
  - `s3-probe.mjs` (uses the fake S3 in `tests/lib/s3.mjs` and also prints every request each server sends to S3)
  - `png-thumbs-probe.mjs` (pixel hashes and byte sizes of PNG thumbs; set `SMRUTIBASE_EXE` to compare two builds)
  - `auth-options-probe.mjs` (auth collection options, `auth-methods`, identity fields, token lifetimes, `manageRule`, and the superuser CLI run on a fresh data folder)
  - `otp-mfa-probe.mjs` (the auth-support system collections, OTP, MFA, clean-ups, sign-in origins and `superuser otp`; it waits 11.5 s for an OTP and an MFA session to expire)
  - `oauth2-probe.mjs` (all 32 providers against the fake provider in `tests/lib/oauth2.mjs`, id_tokens, `auth-with-oauth2`, the redirect pages and the realtime `@oauth2` flow; it also lists every request each server sends to the provider; `PROBE_SERVER_LOG=1` prints the server's own output at the end)
  - `apple-secret-probe.mjs` (Apple's client secret: body binding, validation, key formats and Go's error texts; each secret decoded and its signature verified)
  - `body-probe.mjs` (request bodies as PocketBase's `BindBody` reads them: unreadable bodies on each of 11 routes, JSON edge cases and Content-Type checks, form values typed for rules and joined by the query string, `@jsonPayload` over form values, member names matched ignoring case, `_` and `-` in a JSON body but only exactly in `@jsonPayload` and in a collection's own decode, realtime form checks and each route's own message; JSON answers are parsed and printed again, so .NET's different escaping (TASKS B16) doesn't show)
  - `request-log-probe.mjs` (the request log entries, with level, status, error and details, for bodies that can't be bound into each route's Go form type, form values bound into struct fields, collection members of the wrong type, the answers PocketBase writes before it returns an error (the 204 and the dummy OTP answer against email enumeration) and answers without a body (204, 304, 412, HEAD), and failed checks on records, collections, settings, sign-in, emails and backups, where the answer makes each message a sentence and the log keeps the validator's own text ("cannot be blank"); Go's json v2 writes "cannot" or "unable to" in its type errors, chosen at random once per process, so the probe prints both as "cannot")
  - `mail-probe.mjs` (every email as the fake SMTP server in `tests/lib/smtp.mjs` receives it, with the SMTP exchange: the test email and its errors, SMTP options and refusals, TLS against a plain server, STARTTLS refused, sendmail, a custom template, the verification, password reset, email change, OTP and new-device alert emails; random parts are masked at the same length)
  - `expand-probe.mjs` (`?expand` as PocketBase's `expandRecords` does it: path clean-up, nesting to 6 levels, back relations old and new, view rules, a failed nested path, repeated keys, the auth answer, realtime, and the warning logs)
  - `realtime-auth-probe.mjs` (a realtime client's auth between subscription requests, cleared when its auth collection changes, gets a new token secret or is deleted; the client IP behind a trusted proxy; the request log)
  - `terminate-probe.mjs` (`OnTerminate` and `OnBootstrapClear` with the hooks suite's handlers: a command that ends, a failing and an unknown command, no command, the help and version flags (exit code, whether the data folder was created, the version line with the program name and version masked, cobra's errors), and a server stopped with Ctrl+C and Ctrl+Break on Windows (`tests/lib/ctrl-c.cs` starts it in a hidden console and sends the event) or SIGINT and SIGTERM elsewhere; it builds `tests/hooks/host` first)
  - `cli-flags-probe.mjs` (the command line as PocketBase's cobra and pflag read it: `--name value` and `--name=value`, bool flags, `--`, unknown flags and shorthands, a negative `migrate down` count, a flag without its value, bad bool, int and `--origins` list values, the help and version flags, unknown commands and their "Did you mean this?" suggestions, usage texts on stderr, and `serve --http` addresses refused before listening; each case runs from a copy of the program in a new temporary folder and prints the exit code, the output and which data folders exist afterwards; help and usage texts differ by design, so only where they appear is compared)
  - `cors-probe.mjs` (CORS answers with `serve --origins`: every origin by default, then a list with an exact origin, a wildcard host part, `*` and `?` patterns and a scheme that must match; a GET and a preflight for 14 origins, after each server's start banner)
  - `collection-name-probe.mjs` (the collection names PocketBase's validator refuses, on create and on rename; identical since B21)
- **Pass:** no differences, apart from the known ones each probe's task lists in `docs/TASKS.md` or the probe's header lists. PocketBase writes objects picked with `?fields=` in Go's random key order, so those lines can differ in order only.
- **Last result (Windows x64, December 2026):** every probe is identical to PocketBase, apart from the differences its header or `docs/TASKS.md` lists. A few lines depend on chance in PocketBase itself: Go's random key order with `?fields=`, and request logs written in the same millisecond.

### 9a. Random requests, a storm and a monkey: `tests/fuzz/`

- **Proves:** what nobody thought of. `fuzz.mjs` makes requests up from a seed (26 areas: records, filters, rules, files, collections, settings, system records, realtime, odd methods, paths and headers; expressions in hooks, raw requests to hooks, `$http.send`, emails, OAuth2, the request log, S3, command lines, automigrate, a data folder that changes hands; whole programs in hooks, the hooks around sign-ins, emails, collections, settings, files, realtime and batches, connections with large and split requests, rate limits, a backup restored in the running server), sends each one to PocketBase and to SmrutiBase, and compares every answer. `storm.mjs` runs on SmrutiBase alone: 24 clients at once, while a superuser changes fields and settings and makes backups. Hooks move money between accounts in transactions, some of which fail halfway. Then every record, stored file and counted number must be there, and nothing else.
- **Run:** `node tests/fuzz/fuzz.mjs` (one to two minutes; its line `Seconds:` says how long each area took) and `node tests/fuzz/storm.mjs` (25 seconds). Both are part of `check.mjs --pr`, of every pull request's CI and of the matrix, always with seed 1.
- **Look for mistakes:** `node tests/fuzz/fuzz.mjs --seed=7 --count=1000`, one area with `--areas=filters`, the JavaScript engine's own functions with `--areas=engine` (its known differences are in RESULTS §8), every method of every object a hook can reach with `--areas=jsapi` (odd arguments differ, so read what it lists), a longer storm with `--seed=2 --seconds=60 --clients=48`. The same seed sends the same requests again, so a difference comes back.
- **Read a difference:** the step, the request, and both answers from where they part. The first one of an area may cause the others. When it is a mistake of SmrutiBase, put the shortest request that shows it into the probe of its feature, then correct the program. When both servers only made up something else (an id, a time), hide that in `lib.mjs`.
- **The admin UI:** `node tests/fuzz/monkey.mjs --seed=3` clicks and types in four windows and fails on a script error, a 5xx answer or an empty page. By hand, before a release: what it does depends on how fast the pages are.
- **Pass:** `Fuzz: 0 kinds of differences in ... requests`, `Storm: all held` and `Monkey: ... nothing wrong`.
- **Last result:** the first two on Windows x64 (2027-01-01), the monkey on 2026-12-30 with 0.2.4. Releases 0.2.2 to 0.2.4 fail the first, and 0.2.2 fails the second in three of four runs.

### 9b. Code that no test reaches: `tools/coverage.mjs`

- **Shows:** which lines and methods of the server and the JavaScript binding no test runs. Use it to choose what to test next, not as a goal: a line that ran may still give a wrong answer that nobody compares.
- **Run:** `node tools/coverage.mjs` on Windows x64 with Visual Studio's C++ tools (about five minutes). `--report --file=Backups` reads the last run again for one file, `--only=compat,unit` runs some suites.
- **How:** it builds the server, the C# test hosts and the unit tests without Native AOT, lets Microsoft's `dotnet-coverage` count their lines, and runs the probes, compat, the hooks suites, migrations, the random requests, the skill, the admin UI and the unit tests on them. The probe `cli-flags` always fails there: it copies the program alone, and these builds are more than one file.
- **Last result:** 62,881 of 68,461 lines (91.8%), 2026-12-31. Code for Linux and macOS counts as not reached. The whole list is in `artifacts/coverage/untested.txt`.

### 10. JavaScript engine check: `tests/jsengine/`

- **Proves:** which embeddable JavaScript engine can run PocketBase-style hooks inside the Native AOT binary (task B9, decision D11 in [TASKS.md](TASKS.md)).
- **What it does:**
  - Builds QuickJS-ng from the pinned source (`tools/build-quickjs.mjs`, as test 4e does).
  - Publishes a Jint program and a QuickJS-ng program with Native AOT, and counts their IL/AOT warnings.
  - Compares their sizes with an empty AOT program.
  - Runs 21 language checks (`features.js`).
  - Runs interleaved rounds of: engine start, loading a hooks file, one hook call like a real app's (`hooks.js`), and four pure-JS loops. It also measures memory for 15 engines.
  - `--server-size` publishes a temporary copy of the server (`src/SmrutiBase` and `src/SmrutiBase.Server`) with and without Jint, and lists the extra warnings.
- **Run:** on any OS (QuickJS-ng is built with MSVC on Windows and cc elsewhere; checked on Windows only).

  ```sh
  node tests/jsengine/run.mjs --rounds=3 --server-size
  ```

- **Last result (2026-12-07, Windows x64, 3 rounds, the machine running about 5–10x slower than normal, so ratios only):**
  - Jint 4.18.2: 101 warnings (5 in the server build), +7.64 MB to the server.
  - QuickJS-ng 0.18.0: 0 warnings, +1.37 MB.
  - Both pass 21/21 checks.
  - One hook call: 46.8 µs with Jint, 26.7 µs with QuickJS-ng.
  - Engine start: 114 µs with Jint, 601 µs with QuickJS-ng.
  - 2026-12-10, after the build moved to `tools/build-quickjs.mjs` (1 round, to check the script): QuickJS-ng still 0 warnings, 21/21 checks and +1.37 MB.

## Reading the results honestly

- Shared CI runners have 2–4 vCPUs and are noisy. Their speed numbers show direction, not capacity.
- Compare speed only within one run, where the rounds interleave between the two servers.
- Each result above says which machine and how many rounds it used. If you get different numbers, please open an issue with your machine, OS and the command you ran.
