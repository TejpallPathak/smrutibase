---
name: smrutibase-test
description: Run SmrutiBase's test suites (unit tests, the probe of every feature, PocketBase SDK compatibility, custom routes and request hooks, migrations, admin UI, five frontend frameworks) against real PocketBase, read the results, and clean up. Use after any code change, before reporting work as done, or when asked to test, verify or check SmrutiBase.
---

# Test SmrutiBase

Every test starts its own throwaway servers on free `127.0.0.1` ports, with temporary data folders and a random superuser password, and stops them at the end. Never point a test at a real database.

## Run

```sh
node tools/check.mjs --pr                    # before every push (D24): the guard, the build, then everything CI runs, in parallel
node tools/check.mjs                         # build + the same tests one by one, stops at the first failure
node tools/check.mjs --no-build              # tests only, on the existing build
node tools/check.mjs --only=unit,compat      # chosen steps: pocketbase, admin-ui, quickjs, sqlite, publish, unit, tools, jsvm, compat, routes, jshooks, migrations, https, skill, probes, fuzz, storm, sample, admin, frontends
node tests/probe/run.mjs --only=dbx,views    # chosen probes (--list shows them all)
node tests/fuzz/fuzz.mjs --seed=7 --count=1000   # look for mistakes: random requests to both servers (--areas=filters,rules)
node tools/steady.mjs --probes=dbx --rounds=10   # many times, on 4, 2 and 1 CPUs in turn: does it need luck? (--changed, --probes=all, --suites=admin, --unit=GoOsTests)
```

To test another binary, set `SMRUTIBASE_EXE=<path>`. To test another PocketBase, set `POCKETBASE_EXE=<path>`.

## What "pass" means

| Step | Pass | Notes |
|---|---|---|
| unit | `failed: 0` | `tests/unit` (xUnit v3): PocketBase's own Go test tables on the ports, crypto against published vectors and the platform, hooks and cron, file types, the database layer, one version number, and that documents and skills name what exists. One class: `dotnet test --project tests/unit -c Release --filter-class "*PickerTests"` |
| tools | `fail 0` | `node --test "tests/tools/*.test.mjs"`: the tools' own tests, and the admin UI's functions that need no browser |
| fuzz | `Fuzz: 0 kinds of differences` | `tests/fuzz/fuzz.mjs`: about 7,000 random requests from seed 1 to both servers. A difference shows its step, the request and both answers. Put the shortest request that shows a mistake into the probe of its feature |
| storm | `Storm: all held` | `tests/fuzz/storm.mjs`: 24 clients at once while fields, settings and backups change; then records, files and counted numbers must be right. `STORM_WHY=1` explains files without a record |
| probes | `Probes: all 115 passed` | `tests/probe/run.mjs`: every probe on both servers, compared line by line. Both outputs of a failing one are in `artifacts/probes/` |
| compat | `Identical: 488/488; known gaps: 0; same status code: 488/488` | No known gaps. Any difference is a bug, unless you add it to `knownGaps` in `tests/compat/compat.mjs` with its reason |
| routes | `Identical: 186/186; same status code: 186/186` | `tests/hooks/hooks.mjs`: the same custom routes, middlewares, request hooks, `OnRecordEnrich`, bootstrap/terminate hooks, cron jobs and App/record API calls as a `pb_hooks` file on PocketBase and as a C# host (`tests/hooks/host`) on SmrutiBase. The terminate step runs only off Windows (SIGTERM); on Windows use `tests/probe/terminate-probe.mjs` |
| jsvm | `jsvm: all checks passed (277 checks)` | `tests/jsvm/jsvm.mjs`: builds QuickJS-ng from the pinned source (`tools/build-quickjs.mjs`), publishes `tests/jsvm` with Native AOT (any IL/AOT warning fails it) and runs the binding checks: values and strings both ways, host functions and objects, exceptions both ways, deep recursion on every kind of thread (a RangeError, never a crash), the time and memory limits, `Interrupt()`, threads, a 3,000-round leak check, and that a hooks VM with the whole JS API lets go of everything when it ends (a new binding that keeps a value must free it with the VM: `JsRuntime.Item`). It prints a stack table and timings; a changed recursion depth on a target needs a look before the numbers in the docs change |
| jshooks | `Identical: 197/198; known differences: 1; same status code: 198/198` (194 rows off Windows) | `tests/jshooks/jshooks.mjs`: the same `pb_hooks` files (`tests/jshooks/hooks/`) on both servers, then load cases (also JS migration files) and the watcher. `--scenario-only` or `--load-only` for a quicker run. Ids and dates are masked, also inside longer texts; where PocketBase's random load order (Go maps) decides the output, the case leaves it out. Each step compares the answer and what the server printed; then the request logs. The engines' own error messages are masked and their positions kept (a compile error's "file: Line 3:2", a runtime error's " at <frame>"). The known difference (a second answer in one request) is counted apart, with its reason in `KNOWN`. A test hook that opens a file reader must close it: PocketBase prints Go's "A blob.Reader ... was never closed" to stderr whenever its garbage collector finds one, so the line lands in some later step |
| migrations | `Identical: 42/42` twice (the C# host; the `.js` files on the published `smrutibase`), then `21/21` (`--automigrate`, `migrate collections`, `types.d.ts`) | `tests/migrations/migrations.mjs` (`--only=host|js|auto`): the `migrate` command (up, down with its prompt, history-sync, create) and `serve` with pending migrations, on PocketBase's `pb_migrations/*.js` and on a C# host (`tests/migrations/host`) whose `migrations/*.cs` do the same. Each migration is switched on per step by `MIG_CASES` (C#) or by copying its `.js` file. To add a case, write both files with the same base name, add it to `CASES` in `migrations.mjs`, then use it in a step |
| https | `HTTPS: all 57 checks passed` (58 on Linux and macOS) | `tests/https/https.mjs` (`--only=start,visitors,http,failures,renewal,pocketbase`): `serve example.com` against Pebble, Let's Encrypt's test server, and against PocketBase. A failed part prints what the server and the authority said. Never use `spawnSync` in it: the authority's proxy lives in the same process |
| skill | `Skill: all 44 checks passed` | `tests/skill/skill.mjs`: the skill for app builders (`skills/smrutibase/`). It runs the skill's examples in a project of their own and compares its commands, flags and `$` members with the program. A failure means that the skill or the program is wrong: correct the one that is, never the check |
| sample | `Sample: 12/12 steps passed (<rid>)` | `tests/sample/sample.mjs`: packs the library, publishes `samples/custom-server` from the package with Native AOT (any IL/AOT warning fails it), then checks its migration, hooks, rules, route, cron job and admin UI through the SDK. `--jit` checks the JIT path, `--static-sqlite=<dir>` the one-file Linux build, `--no-build` an existing binary |
| admin | Every walk-through row says `pass`, and console errors are `none` | Chrome headless; `BROWSER_CHANNEL=msedge` for Edge |
| frontends | Every `.NET` row is 16/16 | PocketBase's plain-HTML same-origin run fails on Windows (`.mjs` MIME from the registry); that is expected |

If a feature adds compat steps, the expected counts change. Update them in `CLAUDE.md` §4, `docs/TESTING.md`, `docs/RESULTS.md` §2 and this skill (`tests/unit/Repository` compares this skill with `CLAUDE.md`).

## Reading a probe failure

- The runner prints each differing line twice: what PocketBase printed, and below it what SmrutiBase printed.
- Run the probe by hand to see the whole output: `node tests/probe/<name>-probe.mjs pb` and `... sb`.
- Two servers can miss the same thing at the same time, and then the probe passes without testing it. Check that the output shows the case you meant to test.
- Nothing a test prints may depend on chance (D29), such as two requests that happen to meet: make them meet on purpose with a hook (`concurrent-sign-ins-probe.mjs`), or leave it out. `tools/steady.mjs` helps to find it, but GitHub's machine has other luck than yours: the job "New and changed tests, many times" decides.
- Collect a program's output with `stream.setEncoding('utf8').on('data', ...)`: without the encoding, a cut inside a character breaks it now and then. Hide which DNS server an error names with `anyDnsServer` (`tests/lib/dns.mjs`).
- Never wait with a fixed pause for something the server does later: it fails on a slow machine. After an email, `await smtp.sent()` (`tests/lib/smtp.mjs`; the server sets its "try again later" guard only once the send has ended). Before reading the request log, `await logsStored(url, token)`, and compare a list of its entries through `sortEntries` (both in `tests/lib/logs.mjs`).
- A wait in a unit test needs an end that always comes: also ask whether the other side has ended (`BackupZipTests.cs`), or the test hangs on a slow machine.
- A test with a fake server in it (`tests/lib/s3.mjs`, `smtp.mjs`, `oauth2.mjs`, a server of its own) never calls `spawnSync` or `execFileSync` while a request can be open: nothing in that program answers until the call ends. Don't print the hour or the day either: two servers can answer before and after a full hour. Print the distance from now.
- To see whether a probe is steady, run it on a few CPUs only, as slow as a CI machine (Linux: `taskset -c 0-3 node tests/probe/run.mjs`; on Windows set the process's `ProcessorAffinity`).
- PocketBase itself is random in places (Go's map order, goroutines that log). Sort or mask that in the probe, on both sides the same. Don't run the suite again and hope.
- `known/<name>.txt` holds the exact lines of the known differences. `--accept` rewrites it: use it only for a difference somebody decided on, read its diff, and write the reason in `expected.mjs`. A known difference that is gone fails too, so the file never holds old lines.
- A probe that passes on Windows has not passed on Linux: paths, error texts, folders without permissions, a server that answers before it has restarted. Pull request CI is the first place where it runs there. Read each line with Go's source for that system (`file_unix.go`, not `file_windows.go`) and correct the product; only then think of a known difference.
- Not sure what is tested? `node tools/coverage.mjs`, then `node tools/coverage.mjs --report --file=<part of a path>`, lists the methods no test reaches. Run it after a large change, and read the new code's entries.
- In the browser, wait for the server's answer to this click (`page.waitForResponse`, as `saveSettings` in `tests/admin/admin.mjs`), not for a text such as "Saved.": an earlier save may have left it there. To see whether a step waits for the right thing, delay every write with `page.route` (300 ms) in a copy of the test.
- Other tests run beside yours, also a second copy of your own. Take ports from `freePort` (no two programs get the same one), clean up only what this run made and never by a name that others use too, and don't open many connections a second: Windows runs out of outgoing ports.
- When you start a program for a test, wait for every port it opens, and stop it when anything goes wrong after that. A program left running keeps the test from ending: no failure, just a job that never finishes.
- A value that depends on the clock: ask again when the second changed meanwhile (`security-probe.mjs`), or wait for the thing itself instead of a fixed time (`backups-probe.mjs`).
- A difference that exists on one system only: take `artifacts/probes/known/` from the failed CI job and add the file as `known/<name>.<windows|linux|macos>.txt`, after the same reading.

## Reading a compat failure

- The output prints each differing step with paths, like `.items.0.title: "a" vs "b"`. The first value is PocketBase's.
- Reproduce one call against both servers with a small script that uses `tests/lib/servers.mjs` (`startServer('pb')` and `startServer('sb')`). `tests/probe/settings-probe.mjs` is an example.
- Match PocketBase's status code, JSON shape, field order, error `code` and `message` exactly. Error `data` is validation-shaped (`{field: {code, message}}`), and nested for nested objects.

## Adding tests

Every change needs one (D26). `docs/TESTING.md`, "Which test for which change", says where it goes. See it fail before the change, or against an older build (`SMRUTIBASE_EXE=<old smrutibase.exe>`).

- **Unit:** a class in `tests/unit/<Area>/`. A test that measures time joins the collection `Timing.Alone`. For a port of Go code that PocketBase tests with a table, add the test's name to `tools/gen-go-tests.mjs`, run it, and write the C# side in `tests/unit/PocketBase/`.
- **Probe:** `tests/probe/<feature>-probe.mjs <pb|sb>` prints one line per case, the same every time: mask ids, dates and ports, number random values in the order they appear. `run.mjs` finds it by its name. A probe that checks SmrutiBase alone exits with code 1 on a failure and gets `check: true` in `expected.mjs`.

- **Compat:** add steps to `tests/compat/compat.mjs` that call the official SDK. Each step runs against both servers automatically. A step whose difference is a not-yet-built feature goes into `knownGaps` with the reason, never hidden. Steps that need an outside service start a fake per server (`startS3`, `startOAuth2`) and stop it in a `finally`; replace its address with a placeholder before returning (the OAuth2 steps' `unfake`). Check that a new success-path step really returns 200 on both servers: a step that fails the same way on both still counts as identical. To see that new steps catch the change, run the suite once against the previous build (`SMRUTIBASE_EXE=<old smrutibase.exe> node tests/compat/compat.mjs`): they should differ there. Put setup calls that the change could break (a deleted superuser, a revoked token) before the steps, so that run finishes.
- **Timing:** PocketBase writes each request log from a goroutine, so two requests in a row can be logged in either order. A step that compares log order needs a short pause between the requests it compares.
- **Hook order:** `tests/probe/hook-order-probe.mjs pb|sb` prints the hooks each API call fires: model, record, collection, settings reload, backup and mailer hooks (PocketBase through a generated `pb_hooks` file, SmrutiBase through the `tests/hookorder` host). Add a call there when a change touches saves, deletes, settings, backups or emails, and diff the two outputs.
- **Routes and request hooks:** add the same step to `tests/hooks/pb_hooks/main.pb.js` (JavaScript, PocketBase's API) and `tests/hooks/host/Program.cs` (C#, SmrutiBase's), then a request in `tests/hooks/hooks.mjs`. The steps are raw `fetch` calls, so they also cover what the SDK never sends (forms, odd bodies, redirects). The last step compares the request log entries; a step that should be logged needs its URL to match that step's filter.
- **JavaScript hooks:** add a route or hook to `tests/jshooks/hooks/main.pb.js` (both servers load the same file), then a step in `tests/jshooks/jshooks.mjs`; a load-time case goes into `loadCases` (its own small hooks folder through `superuser create`). An answer that depends on something PocketBase does at random (Go's map order, its encoder pool) can't be compared: shape the case so it doesn't (the failing `e.json` cases fail within the first 8 bytes). Probe PocketBase's raw output first, as `tests/probe/js-depth-probe.mjs` does.
- **Request bodies:** `tests/probe/body-probe.mjs pb|sb` prints how every route that reads a body answers odd bodies (BindBody, json v2, the body limit on chunked bodies, malformed forms). Run it when a change touches `Payload` or a route's body reading.
- **Throwaway exploration:** put scripts in `tests/probe/`. They call the same server helpers.
- **Two rules for every server a test or scratch script starts:**
  - Listen on `127.0.0.1` only. Listening on every interface (`--http=:port`, `0.0.0.0:port`, `[::]:port`, `ListenAnyIP`) makes Windows Firewall ask to allow the program, and "Allow" adds inbound rules that stay. Checking that an address form works needs no outside access: try it once in CI on Linux, or say it wasn't checked.
  - Create a superuser before `serve` (`superuser create` on the same `--dir`, as `startServer` does), on both servers. Without one, PocketBase and (since B22) SmrutiBase open the installer page in the browser. A probe of the installer itself puts a fake `rundll32`/`xdg-open`/`open` first on the PATH, as `tests/probe/installer-probe.mjs` does.
- **Leftover data folders:** `startServer` makes `pb-test-*` and `sb-test-*` folders in the temp folder. A run killed while a server still held its files leaves them behind; look inside, then remove them.

## Cleanup (before you report)

The scripts stop their own servers. If a run was interrupted, check for leftovers and stop only those you started:
- PowerShell: `Get-Process smrutibase,pocketbase,chrome -ErrorAction SilentlyContinue`
- Ports: `Get-NetTCPConnection -State Listen`

Report what you stopped.

## Checks that only run in CI

Linux distros, macOS, ARM64 and old CPUs run in `.github/workflows/matrix.yml` (see the `smrutibase-ci` skill). List these in the report as checks that need CI.
