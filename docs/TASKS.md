# Tasks and decisions

What is built, what is open, and the technical decisions behind the code. Comments in the source refer to these numbers (`B9`, `C7`, `D1`), so numbers are never reused.

- Measured evidence: [RESULTS.md](RESULTS.md). How to reproduce it: [TESTING.md](TESTING.md).
- What PocketBase has and SmrutiBase doesn't: [RESULTS §8](RESULTS.md#8-what-pocketbase-has-that-smrutibase-doesnt-yet).
- "Identical" below means: the same requests or scripts ran against the real PocketBase and against SmrutiBase, and the outputs matched. The probes are in `tests/probe/`, and each one lists its known differences in its header.

## Open

| # | Task | Notes |
|---|---|---|
| E1 | Admin UI: what PocketBase's still has and ours lacks | UI extensions. The API preview (B46), the relations diagram (B47), the rich text editor (B48) and the map picker (B50) are done |
| E2 | The `update` command | PocketBase replaces its own program with a newer release. The other half of this task, automatic HTTPS, is done (B52) |
| E3 | The library on nuget.org | Each release carries the `.nupkg`, used from a local folder ([EXTENDING.md](EXTENDING.md)) |
| T6 | Tests for what `tools/coverage.mjs` lists first | 90.1% of the lines were reached on 2026-12-27 (Windows x64), after 83.8% the day it was first measured. Done so far: B42 to B45, B54 to B59, B61 and B62, seventeen new probes, 1,564 of the HTML parser's own test documents, and Go's own test data for templates, formats and media types. Next: Go's regular expressions, `addFuncs` of `$template`, the rare parts of `$dbx`'s scans. Code for Linux and macOS counts as not reached on Windows |

## Decisions

Change one of these only with new measurements. More detail, with the evidence, is in `CLAUDE.md` section 5.

| # | Decision | Why |
|---|---|---|
| D1 | Windows ships as one file with **SQLite 3.53.x** linked in; Linux takes the latest SQLite | SQLite 3.54 switched its Windows mutexes to SRW locks, which made concurrent writes slower there (RESULTS §7.2). Linux isn't affected. The pin is `tools/sqlite/VERSION.windows`; measure again when SQLite changes its locks |
| D2 | MIT license | `LICENSE`, and the notices of everything shipped or ported in `THIRD-PARTY-NOTICES.md` |
| D5, D10 | Extensions: a C# library first, then JavaScript hooks on the same hook points | C# hooks are compiled in and cost nothing extra. JavaScript hooks then only bind what the library already has |
| D6 | The name is SmrutiBase, the program `smrutibase`, the prefix `sb` | `sb_data`, `sb_public`, `sb_hooks`, `sb_backup_...`, as PocketBase uses `pb`. "Smruti" means memory or recollection in Hindi and Sanskrit |
| D7 | Opening a PocketBase `pb_data` folder is not supported | Out of scope for now. Moving an app means importing its collections and copying its records through the API |
| D9 | Outgoing TLS (S3, OAuth2, SMTP, `$http`) uses .NET's, loaded only when such a connection is made | The server itself needs no OpenSSL. On a Linux system without OpenSSL 3 only those features fail, with a clear error, and the server keeps running |
| D11 | The JavaScript engine is **QuickJS-ng**, built from pinned, checksummed source and linked in | No AOT warnings, 1.37 MB, and a hook call 1.75x faster than Jint, which gave 101 warnings and added 7.64 MB (`tests/jsengine/`) |
| D12 | Developers get the C# library as a `.nupkg` in each release | It works offline and needs no account. nuget.org is E3 |
| D13 | The folders are `sb_hooks` and `sb_migrations` | PocketBase's folders work through `--hooksDir` and `--migrationsDir` |
| D18 | A release has 6 platforms: linux-x64, linux-musl-x64, linux-arm64, win-x64, win-arm64, osx-arm64 | macOS carries `libe_sqlite3.dylib` beside the program. Intel Macs (`osx-x64`) are tested in the matrix and not shipped; there is no `linux-musl-arm64` build |
| D20 | The request log's table is PocketBase's, with its three indexes | Measured first (RESULTS §3.2): writes cost little, and the admin UI's logs page is 13x faster |
| D21 | The request log never drops an entry, and its memory is capped | When 64 MB of entries wait to be written, a request waits for room. PocketBase lets its memory grow instead |
| D22 | While building a part: publish with no AOT warnings, and run the unit tests and that feature's own probe | Everything runs before a push (D24) and in CI |
| D23 | The JavaScript API is exact where apps see it | Results, errors and texts match PocketBase. Introspection details (`===` between Go values, strict-mode texts, rare members of Go's own types) are listed, not chased. `Object.keys`, spreads and `for...in` match since B28, because scripts use them. `html/template`'s escaping is always exact, because it is security |
| D24 | `node tools/check.mjs --pr` must pass before every push | It builds every C# project and runs every test that CI runs, in parallel, in a few minutes |
| D25 | Updates of one record at the same time are exact, which PocketBase's aren't | An update writes only the fields that were set, on top of what is stored now, so counters, files and other fields aren't lost. Answers, errors and hooks stay PocketBase's (C7) |
| D26 | Every change has a test that fails without it, and nothing is pushed or merged while a test fails (2026-12-24) | The leak and the lost list changes in 0.1.0 were in code that no test checked. `tools/test-guard.mjs` refuses a change of the product without a test or a stated reason; CI's one verdict is the job "Tests passed" (TESTING, "The rule") |
| D27 | People who build on SmrutiBase, and their coding agents, get a skill of their own: `skills/smrutibase/` (2026-12-24) | It holds what is easy to get wrong: rules, handlers that run alone, flags, old PocketBase names. `tests/skill/skill.mjs` runs its examples and compares its commands and flags with the program, so a change of the program that the skill doesn't follow fails. It ships in every release archive |
| D28 | SmrutiBase is called "not production ready yet" wherever somebody first meets it (2026-12-24) | The README, the package's page, the developer guide, the skill, each archive's `README.txt` and the release notes say it. Only the maintainer decides when that changes |
| D29 | New and changed tests run up to ten times in the pull request's own CI (2026-12-26) | Three times, `main` failed after the pull request had passed with the same code, by chance: twice because of a test that needed luck, once because of an older bug (B45). Such luck belongs to a machine: the last of these tests passed 12 of 12 times with 4 CPUs of a developer's PC, and failed with 2 and with 1. So the rounds change the number of CPUs, and the pull request repeats them on GitHub's machine, before the merge (`tools/steady.mjs`) |
| D30 | The map picker has no search for addresses, which PocketBase's has (2026-12-26) | OpenStreetMap's search service (Nominatim) allows one request a second for all installations of a program together, and wants it to be switchable without a software update. A program that anybody installs can't promise either. A link or coordinates from any map site can be pasted instead. The map's pictures are allowed: what a person looks at, with the credit in sight |
| D31 | Automatic HTTPS uses the system's TLS (on Linux OpenSSL 3), loaded only when `serve` gets a domain or `--https` (2026-12-26) | Linked in, OpenSSL would run everywhere, but each of its security holes would need a new release and an update by everybody; the system's own updates correct it otherwise. Without OpenSSL 3, `serve example.com` stops with a clear error, and a plain `serve` needs none of it, as before (D9). A server with several apps keeps its reverse proxy: only one program can have ports 80 and 443. Different from PocketBase on purpose: the certificates of the typed domains are made at the start and not at the first visit; the pauses after a failure grow (1, 5, 30, then 60 minutes; PocketBase always 1) and respect the authority's `Retry-After`; the reason of a failure is told; a broken connection costs another try and not the whole attempt; every certificate has a new key; a damaged file is replaced; a name that can't have a certificate is refused at the start; `SB_ACME_DIRECTORY` names another authority, whose certificates are kept apart |

## Done: platforms (A)

| # | Task | Result |
|---|---|---|
| A1 | Linux ARM64 as one file | Built in AlmaLinux 8 arm64 with SQLite and QuickJS-ng linked in; needs glibc 2.28. Tested on 12 arm64 images (RESULTS §7.2) |
| A2 | Windows as one file (D1) | `tools/build-sqlite.mjs` builds SQLite 3.53.x with MSVC, for x64 and ARM64; the server project links it by default |
| A3 | The oldest ARM CPUs | ARMv8.0 on Linux (Raspberry Pi 3 and 4 class). The matrix runs the smoke test and a JS route on an emulated Cortex-A53 (RESULTS §7.3) |
| A4 | The release workflow, and the first public release | A tag builds and checks the 6 platforms, the NuGet package and the sample, and makes a draft release with checksums. A manual run is a dry run. [Version 0.1.0](https://github.com/TejpallPathak/smrutibase/releases/tag/v0.1.0) came out on 2026-12-24 |

## Done: PocketBase features (B)

| # | Feature | Where to look |
|---|---|---|
| B1 | Settings API with PocketBase's shape, defaults, merge rules, validation and errors | `Core/Settings.cs`, `settings-probe.mjs` |
| B2 | Backups: create, upload, download, delete, schedule, and a restore that works on every OS without a restart | `Core/Backups.cs`, `backups-probe.mjs`, `backups-cron-probe.mjs` |
| B3 | Batch API: create, upsert, update and delete in one transaction | `Api/BatchApi.cs`, `batch-probe.mjs` |
| B4 | View collections, `@collection.*` joins, `_via_` back-relations, `:changed`, `geoPoint`, `geoDistance()`, `strftime()` | `Core/RecordResolver.cs`, `Core/Views.cs`, `rules-probe.mjs`, `views-probe.mjs`, `geopoint-probe.mjs` |
| B5 | Files: upload names, type detection, thumbnails, Range requests, protected files, S3 storage | `Core/Files.cs`, `Core/Thumbs.cs`, `Core/S3/`, `files-probe.mjs`, `s3-probe.mjs` |
| B6 | Auth collection options and the `superuser` commands | `Core/AuthOptions.cs`, `auth-options-probe.mjs` |
| B7 | One-time passwords, multi-factor sign-in, sign-in origins, and OAuth2 with PocketBase's 32 providers | `Core/AuthRecords.cs`, `Core/OAuth2/`, `otp-mfa-probe.mjs`, `oauth2-probe.mjs` |
| B8 | Emails: verification, password reset, email change, one-time passwords, new-device alerts, over SMTP or sendmail | `Core/Mail/`, `Core/Mailer.cs`, `mail-probe.mjs` |
| B9 | Extensions: the C# library, JavaScript hooks and migrations | See [the steps of B9](#the-steps-of-b9) |
| B10 | Rate limits by rule, and the collections import | `Api/RateLimits.cs`, `SmrutiApp.Import.cs`, `ratelimit-probe.mjs`, `collections-import-probe.mjs` |
| B11 | Settings encrypted with a key from an environment variable (`--encryptionEnv`), in PocketBase's format | `Core/SettingsCipher.cs`, `encryption-probe.mjs` |
| B12 | PocketBase's checks for each kind of record field | `Core/RecordValidation.cs`, `field-checks-probe.mjs` |
| B13 | Collection editing: fields and collections renamed, fields removed, every option checked, Go's regular expressions | `Core/CollectionValidation.cs`, `Core/FieldValidation.cs`, `Core/GoRegexp/`, `collections-edit-probe.mjs`, `regex-probe.mjs` |
| B14, B38 | `?fields=` on every JSON answer; since 2026-12-24 a port of PocketBase's picker (nested paths in JSON fields, `:excerpt` of HTML, its errors) | `Core/Picker.cs`, `fields-probe.mjs` |
| B28 | `Object.keys`, `for...in`, spreads and destructuring of host objects in JS hooks | A Go value's fields and methods are the object's own properties, in goja's order (`QuickJs/`, `Runtime/JsClass.cs`, `Binds/GoKeys.cs`, `tools/quickjs/engine.c`); `const { findRecordById } = $app` works, and about 60 members that nobody had missed were added on the way. `keys-js-probe.mjs`: 370 lines, 12 known differences |
| B31 | `===` between two objects for the same Go value in JS hooks | Equal, as in PocketBase, with every way to compare; a `Map` or a `Set` still finds the object itself (2026-12-25). The engine asks the binding only when two different host objects or Go lists meet (`tools/quickjs/engine.c`, `JsClass.SameValue`). `equality-js-probe.mjs`: 276 lines, 48 known differences; three other probes lost a known difference each |
| B39 | JSON nested up to 10,000 levels in every program on the library | Every walk over JSON is a loop, and `Json.Parse` limits what one text may cost (`Core/Json.cs`, `tests/unit/Json`, the hooks suite) |
| B40 | `$os`, `$http` and time zones on Linux and macOS as PocketBase has them there | The first run of every probe on Linux (2026-12-24) found what no test had compared there: `rename`, `removeAll`, `truncate` and `openRoot` with Go's errors, a rename that never replaces an empty folder, a folder's size, the name server in a failed lookup, and the local zone's name when `TZ` is set. The first run on macOS and ARM64 (the same day) found the rest: thumbnails with the pixels PocketBase gives them on ARM64, a folder's real size, and `$os.getwd()` with a short Windows name or a linked folder as given (`Core/GoOsFiles.cs`, `Core/GoUnixStat.cs`, `Core/GoHttp/GoNetErrors.cs`, `Core/GoZoneInfo.cs`, `Core/Thumbs.cs`, `tests/unit/Files`) |
| B41 | Form parts sent as quoted-printable | Decoded as Go's `mime/multipart` does, in values, files, batches and backup uploads (`Core/Router/GoQuotedPrintable.cs`). Before (also in 0.1.1), the text was stored as it was sent, a file too. `tools/coverage.mjs` showed that no test had ever run the decoder. `quoted-printable-probe.mjs`: 151 lines, identical |
| B42 | Multipart forms read as Go's `mime/multipart` reads them | A port of `ReadForm` with its limits (`Core/Router/GoMultipart.cs`) replaces ASP.NET Core's form reader (2026-12-25). Before (also in 0.1.1), one part without a usable `Content-Disposition` failed the whole form, a part's name in capitals was lost, and errors had .NET's texts. `quoted-printable-probe.mjs` (267 lines) and the headers part of `go-texts-js-probe.mjs` |
| B43 | Numbers and values that hooks hand to the database and to templates | A whole number past 32 bits (`Date.now()`) stays an integer, as in goja: in an SQL parameter it was a decimal (`1709168523000.0` in a text column), and `record.getInt` cut it to 32 bits (both also in 0.1.1). In `$template`, a record's number is a float64 (`printf "%.2f"` failed for whole ones), query rows work with `range`, and JSON fields print as JSON. `values-js-probe.mjs`: 409 lines, identical |
| B44 | File types, time zone archives, BMP thumbnails and text from broken bytes as in Go | An Office file with only a document summary is recognised (C# read `"\x05D"` as one character), a `ZONEINFO` archive is read as Go reads it, BMP files go through a port of Go's reader (`Core/BmpDecoder.cs`), and bytes that aren't valid text give one U+FFFD each. `file-types-probe.mjs` (2,214 files), `zones-js-probe.mjs` (2,297 lines) and `bytes-js-probe.mjs` (370 lines), identical |
| B45 | A failed login alert never refuses a sign-in | As in PocketBase, whatever goes wrong while the device of a sign-in is stored or its email is sent is logged, and the user is signed in (`RecordsApi`, `concurrent-sign-ins-probe.mjs`). Before (also in 0.1.1), one user's first sign-ins at the same moment could get a 400 (28 of 288 in the probe), and so did every sign-in when a hook on `_authOrigins` threw. Found by CI: the memory probe signs one user in several times at once |
| B15 | WebP thumbnails | `Core/WebP/`, `webp-thumbs-probe.mjs` |
| B16 | JSON text escaped as Go's json v2 escapes it | `Core/GoJsonEncoder.cs`, `json-text-probe.mjs` |
| B17, B19 | Request bodies read as PocketBase's `BindBody` reads them: JSON, forms, `@jsonPayload`, and Go's error texts in the log | `Core/GoShape.cs`, `body-probe.mjs`, `json-body-probe.mjs`, `form-body-probe.mjs`. One difference on purpose: a form never opens a collection rule it doesn't send (PocketBase turns a locked rule into a public one there) |
| B18 | Backups hold the whole data folder | `backups-folder-probe.mjs` |
| B20 | Validation errors worded in the request log as PocketBase words them | `Core/GoErrorText.cs`, `request-log-probe.mjs` |
| B21 | Collection names matched ignoring case | `CollectionStore.Find`, `collection-case-probe.mjs` |
| B22 | `--dev`, `--queryTimeout`, the first-run installer page, shell completion | `Api/Installer.cs`, `dev-probe.mjs`, `installer-probe.mjs`, `complete-probe.mjs` |
| B23 | Collections: truncate and scaffolds | `truncate-scaffolds-probe.mjs` |
| B24 | A thumbnail's original read from S3 with the same requests as PocketBase | `s3-probe.mjs` |
| B25 | JSON nested up to Go's limit of 10,000 levels | `Json.MaxDepth`, `json-body-probe.mjs` |
| B26 | PocketBase 0.43.1: only superusers expand a hidden relation | `Core/Expand.cs`, `expand-probe.mjs` |
| B27 | The request log's table as PocketBase makes it (D20) | `Core/SystemTables.cs`, `system-tables-probe.mjs` |
| B29 | No request-log entry lost under overload (D21) | `Core/Logs.cs`, `Core/LogQueue.cs`, `log-queue-probe.mjs` |
| B30 | SQLite page caches of 32 MB for each connection, 512 MB in all | `Core/ReaderPool.cs`, RESULTS §3.5 |
| B32 | PocketBase 0.43.3, with 0.43.2's security fix: a refused create could delete another record's file through a crafted id | `CheckIdForFiles`, `file-ids-probe.mjs` |
| B33 | Public files: 206, 304, 412 and 416 as PocketBase answers them | `Core/ServeContent.cs`, `public-files-probe.mjs` |
| B34 | Body limits on chunked requests, and URL-encoded forms parsed as Go parses them | `Apis.LimitBody`, `Core/Router/GoRequestForm.cs`, `body-probe.mjs` |
| B35 | Admin UI: rate limits and the backup schedule | `src/admin-ui/src/app/settings.ts` |
| B36 | The SQL console, emptying the log, the OAuth2 provider list, a view query's dry run | `Api/SqlApi.cs`, `superuser-tools-probe.mjs` |
| B37 | Admin UI: every field option, indexes, a record picker, bulk delete, account actions, the SQL console page | `src/admin-ui/src/app/` |
| B46 | Admin UI: the API preview | For each collection: how an app lists, views, creates, updates, deletes, watches and batches its records, gets its files and signs its users in, with examples in JavaScript, Dart and curl, the collection's own fields and rules, and sample answers (2026-12-26). `api-preview-probe.mjs` runs every JavaScript and curl example on both servers and compares each sample answer with the real one; the Dart examples are written by the same rules but not run |
| B47 | Admin UI: the collections overview | A diagram of the collections with a line for each relation, and one rule at a time across all collections (2026-12-26). Tables stand left of the ones they point to, so arrows run to the right; PocketBase puts them into five columns by name. It scrolls with touch, wheel and keyboard, and each relation is also written in its field's row (`src/admin-ui/src/app/overview.ts`, `relations-layout.ts`) |
| B48 | Admin UI: a rich text editor for editor fields | Styles, colours, alignment, lists, links, tables, pictures from the computer or a collection, right-to-left text, HTML and full screen (2026-12-26, `src/admin-ui/src/app/rich-text.ts`). It is the browser's own editing, 8 KB and no library: most editor libraries drop markup they don't know, and TinyMCE's licence no longer fits. A text nobody changed is saved as it was. A stored script can't run: the text is in a frame without scripts, and the admin UI now sends a Content-Security-Policy, as PocketBase's does (`Api/AdminUi.cs`) |
| B49 | Admin UI: a saved or deleted collection took you back to its page | Whoever opens another page while the list of collections loads stays there (2026-12-26). `tools/steady.mjs` found it: one of nine rounds of the admin UI test failed on 1 CPU. Whoever is still on the way to another page isn't taken back either: the matrix found that on macOS the same day |
| B50 | Admin UI: a map for geoPoint fields | A click, dragging, the arrow keys, or a pasted link from any map site set the point (2026-12-26, `src/admin-ui/src/app/map-point.ts`, 4 KB, no library). Its pictures come from OpenStreetMap's servers, only once somebody opens the map. No search for addresses, on purpose (D30) |
| B51 | Admin UI: pages and dialogs that were too wide for a phone | The record dialog, the settings, the backups and the SQL console, some of them only with the wider letters of other systems. The test now looks at 15 pages and dialogs with a larger font (2026-12-26) |
| B52 | Automatic HTTPS: `serve example.com` | Ports of Go's `acme` and `autocert` (`Core/Acme/`, D31): a certificate from Let's Encrypt by either of its two checks, renewal when a third of its life is left, an RSA certificate for visitors that know nothing newer, `www.` led to the domain (also without https), the redirect from http, HTTP/2. PocketBase and SmrutiBase take over each other's certificate folder. Checked against Pebble, Let's Encrypt's own test server, and against PocketBase with the same server (`tests/https/`, 2026-12-26), on every system of the releases. No certificate of the real Let's Encrypt was made yet |
| B53 | What a script saw of a request over HTTP/2 | `e.request.proto` is "HTTP/2.0", as Go writes it, and `contentLength` is -1 for a body that came without a length (2026-12-26). Without automatic HTTPS nobody could send such a request to the server itself |
| B54 | Mail servers and programs that behave oddly | Errors of a broken connection name both addresses, a broken start of TLS and a wrong AUTH challenge read as in PocketBase (`smtp-answers-probe.mjs`, 2026-12-26). `$os.cmd` runs with a closed file as its input, and an exit code past 2^31 on Windows is no negative number any more (`os-cmd-js-probe.mjs`) |
| B55 | Values and buffers between hooks and Go | A `Set`, a `Map` and every typed array reach Go as lists, a BigInt with all its digits, a boxed value as what is inside, and a date as text in the server's time zone; `e.json(400, err)` answers with an `ApiError`'s own JSON, and a Go time (`$os.stat(...).modTime()`) can be part of an answer (2026-12-26). Reading into a typed array fills it: `file.read(new Uint8Array(1024))`, also for the request's body, a form's part, the storage and a program's output. Before (also in 0.1.1), a `Set` in a JSON field was stored as `{}`, a BigInt past 64 bits as 0, and the buffer stayed empty. `exports-js-probe.mjs`, `buffers-js-probe.mjs` |
| B56 | Files, folders and programs on Linux and macOS, and numbers on ARM64 | `$os.openRoot` makes the same system calls as Go there (`Core/GoUnixAt.cs`, 2026-12-26), so a link to a folder can be renamed, `link` works, and the errors are the system's own. `$os.cmd` tells a program that a signal ended from one that ended by itself, and finds a program by a path relative to its `dir`. An open file knows its own size and mode on Linux and macOS after it was renamed or removed, a shorter file keeps its position, and a closed file gives Go's errors (`os-file-js-probe.mjs`, 2026-12-26). A number too large for 64 bits becomes what Go makes of it on that CPU: the smallest one on x64, the nearest one on ARM64 |
| B57 | `$http.send`'s rare answers | A body whose checksum is wrong keeps its text, a server that closes early or answers with odd headers is read as Go reads it, and a certificate's error has Go's words on each system (`Core/GoHttp/GoTls.cs`, `GoGzip.cs`, 2026-12-27). On Windows, `http://0.0.0.0:...` reaches this machine, as in Go, and `NO_PROXY` ignores letter case. An answer sent just before the server resets the connection (an early 413, for example) gets lost less easily on Windows: the client listens before it sends (`tests/unit/Http`). The mailer shares the TLS errors. `http-answers-js-probe.mjs`: 2,256 lines, identical |
| B58 | Flags of a hook's commands | Lists, byte strings, durations, functions and annotations as pflag keeps them, and a number too large for a small flag as goja cuts it, on every CPU (2026-12-27). The PowerShell completion script that `cmd.genPowerShellCompletion()` writes had lost its last 261 lines, also in 0.1.1. `flags-js-probe.mjs`: 7,218 lines, identical |
| B59 | What a hook puts into a model | Found by `models-js-probe.mjs` (2026-12-27, identical), all also in 0.1.1: `unmarshal(data, model)` left a `DynamicModel`, an `arrayOf(...)`, `nullString()` and the parts of the settings and of a collection as they were; assigning an object to such a part (`collection.passwordAuth = { enabled: false }`) did nothing; `new FieldsList([...])` looked empty; `new Field({ type: "number" })` had none of a number field's options; and a text put into a boolean was read as text (`"false"` is true in JavaScript). Errors have Go's words |
| B60 | JavaScript's dates on Windows computers with summer time | The engine took today's difference to UTC for every date, so in a hook `new Date(2026, 6, 1)` or `getHours()` was an hour off for a day in the other half of the year (also in 0.1.1, Windows only). It now asks for the difference on that day, by Go's rule (`sb_js_zone_offset` in `tools/quickjs/glue.c`, 2026-12-27). Found by the matrix: GitHub's Windows ARM64 machines have US Pacific time. 8 binding checks with the rules of four places, and `zones-js-probe.mjs` |
| B61 | Go's numbers with a name of their own | Found by the tests of Go's own templates (2026-12-27), also in 0.1.1: `a.sub(b)` of two dates was a plain number, so `a.sub(b).hours()` failed with "not a function"; and a span of time, a month, a weekday or a file's mode was lost in a record, an SQL parameter, `toString()` and JSON. They are numbers there now, as in Go. `len` of nothing in a template, and the type names in its errors, read as Go's. `go-templates-js-probe.mjs` renders every template of the tests of Go's `html/template` and `text/template`, 977 values in 41 places of a page and 409 formats: 8,400 lines, identical. The escaping had no mistake |
| B62 | Objects that a hook makes for Go | Found by `structs-js-probe.mjs` (2026-12-27, 1,760 lines, identical), all also in 0.1.1. A list, a map or a set given to `new Cookie`, `new RequestInfo`, `new MailerMessage` (another message's `to`, too) or to a file writer's options was lost, and the text `"false"` read as false there; `e.options = {...}` in a writer's hook threw the other options away; a wrong header of an upload was accepted. `$app.findRecordsByIds("users", id)` with one id instead of a list found nothing, without an error. An error message of more than 255 letters was cut on its way to a script. A Go object's method can't be overwritten by accident any more (`client.send = ...`) |

### The steps of B9

| Step | What | Where to look |
|---|---|---|
| Phase 1, step 1 | The server split into a library (`src/SmrutiBase`) and the executable (`src/SmrutiBase.Server`) | |
| Phase 1, step 2 | PocketBase's hook system | `Core/Hooks/`, `tests/unit/Hooks` |
| Phase 1, steps 3–4 | The model layer: records, collections and settings saved through hooks, as PocketBase's `core/db.go` | `SmrutiApp.Models.cs`, `hook-order-probe.mjs` |
| Phase 1, step 5 | PocketBase's router and middlewares, and its 30 request hooks | `Core/Router/`, `Api/Apis.cs`, `tests/hooks` |
| Phase 1, step 6 | C# migrations, and the command line (ports of cobra and pflag) | `Migrations.cs`, `Core/GoCli.cs`, `tests/migrations`, `cli-flags-probe.mjs` |
| Phase 1, step 7 | The cron scheduler, the system jobs and the crons API | `Core/Cron.cs`, `crons-probe.mjs` |
| Phase 1, step 8 | The record and app API for programs, the public API record, the NuGet package, the sample and the guide | `Core/RecordValues.cs`, `samples/custom-server`, [EXTENDING.md](EXTENDING.md) |
| Phase 2, step 1 | QuickJS-ng and the binding layer | `src/SmrutiBase.Jsvm/QuickJs/`, `tests/jsvm` |
| Phase 2, step 2 | The hooks loader, the executors pool, `require`, the watcher | `src/SmrutiBase.Jsvm/`, `tests/jshooks` |
| Phase 2, step 3 | The core of the JS API (`$app`, records, collections, the request) and JS migrations | `Binds/`, `tests/migrations` |
| Phase 2, step 4 | The rest of the JS API, in parts: 1 `$security`, 2 `$app.db()` and `$dbx`, 3 `$mails`, 4 `$http`, 5 `$filesystem`, 6 `$os`, `$filepath` and `$os.cmd`, 7 `$template`, 8 the forms, 9 the request helpers, 10 the rest of `$app`, 11 `Buffer`, `Command` and hooks bound on `$app` | `Binds/`, the `*-js-probe.mjs` files |
| Phase 2, step 5 | `types.d.ts`, `--automigrate`, `migrate collections` | `MigrationTemplates.cs`, `tests/migrations` |
| Phase 2, step 6 (2026-12-24) | The rare members: the whole of cobra's `Command` and pflag's flag sets, hooks on queries and their log functions, column types, a hook's `trigger`, `e.router` in `onServe`, `onDelete` and `onNewWriter` of a file system, a mail client's `onSend`, a field's `intercept`, XML bodies, `multipartReader`, `scan` and `unmarshalJSON`, `e.providerClient`; and lists, store objects and errors that behave as Go's do when a script changes or catches them | `rare-js-probe.mjs` (708 lines, identical), `ScriptCalls.cs`, `FlagBinds.cs`, `DbxHookBinds.cs`, `XmlBinds.cs`, `OAuth2Binds.cs`, `LiveViews.cs`. Still not supported, each with a clear error: IP and text flags, a provider's `client()`, a response's `hijack()`, a router's `buildMux()`, transactions and log functions on `$app.db().unwrap()` (`tools/types-unsupported.json`), and `trigger()` of a request event a script made |

## Done: performance (C)

The numbers and methods are in [RESULTS §3](RESULTS.md).

| # | Task | Result |
|---|---|---|
| C1 | Queued writes share a transaction | Creates 1.61x and updates 2.06x faster; a single writer loses nothing (`Core/WriteGate.cs`, §3.6) |
| C2 | Realtime delivery time that changed from run to run | Access checks for an event run in chunks, one for each CPU (§3.7) |
| C3 | Peak memory | As many reads at a time as CPUs: on 4 CPUs the peak went from 739 to 212 MB and the filtered list became 1.35x faster (`Core/ReaderPool.cs`, §3.5) |
| C4 | The rate limiter's cost for each request | 1–3%, only with rate limits on (§3.9) |
| C5 | The cost of request logging | At full speed 1.9x the requests with half the memory, and a tenth or less of the disk writes (§3.4) |
| C6 | File downloads slower than PocketBase | The stored type is remembered while the file keeps its time and size: 1.5x faster than before, faster than PocketBase (§3.8) |
| C7 | Updates of one record at the same time lost changes | Exact now, and nothing measurable slower (D25, `concurrent-updates-probe.mjs`, §3.10) |
| C8 | The full comparison with PocketBase on a quiet machine | 2026-12-23 (§3) |
| C9 | JavaScript VMs made for calls that found the pool busy were never freed (also in 0.1.0) | Freed when the call ends; the server's memory levels off (`vm-memory-probe.mjs`, §3.11). Found on 2026-12-24 |
| C10 | Memory under every kind of steady work | Levels off for all seven kinds (`memory-probe.mjs`); it runs with every pull request |

## Done: tests (T)

| # | Task | Result |
|---|---|---|
| T1 | One suite of every probe, with a verdict | 91 probes, about 58,700 lines compared with PocketBase, known differences kept as exact lines (`tests/probe/run.mjs`). Before, only one probe ran in CI and the others were compared by eye |
| T2 | Unit tests | 348 tests in one xUnit project (`tests/unit`), with 317 cases from PocketBase's own Go tests and 1,564 documents of the HTML parser's; it replaced three check programs |
| T3 | One process for every change | `tools/check.mjs --pr` locally, the same tests in CI in parallel jobs with one verdict, and a guard that a change has a test (D26) |
| T4 | A script that shows which code no test reaches | `node tools/coverage.mjs` (Windows x64, about five minutes): the suites on builds that count the lines they run, then the files and methods with the most lines left (2026-12-25). It found B41 on its first day |
| T5 | Probes that pass on slow machines too | They wait for the event itself, not for a fixed time (`tests/lib/logs.mjs`, `sent` in `tests/lib/smtp.mjs`), and downloads try again (`tools/download.mjs`). All 70 passed twice in a row on 4 of 28 CPUs (2026-12-24, Windows x64) |
| T7 | Tests that pass only with luck are found before the merge | `tools/steady.mjs` runs tests many times on few CPUs: the new and changed ones in `check.mjs --pr` and in each pull request's CI, every probe when CI is started by hand (D29). On its first day (2026-12-26, Windows x64) it found ten tests that needed luck, all fixed, and one bug in the admin UI (B49). The same day it found one more in the admin UI's test and five in the new HTTPS suite before its first commit, among them two programs with the same port: `freePort` in `tests/lib/servers.mjs` now claims ports for as long as the program runs |
