# SmrutiBase

**An open-source alternative to [PocketBase](https://pocketbase.io), built with .NET 11 and C#.**

SmrutiBase is a complete backend for your app in one program: a database (SQLite), a REST API, realtime events, user accounts and sign-in, file storage, logs, backups and an admin UI. Start the program, and your app has a backend. There is nothing else to install.

- **For .NET developers:** add your own hooks, routes, migrations and cron jobs in C#, and publish your server as one native executable. PocketBase offers this in Go.
- **For PocketBase users:** it has the same API, so apps use the official PocketBase JS SDK without code changes, from plain HTML, Angular, React, Vue or Svelte. JavaScript hooks (`pb_hooks`) work too.
- **Fast and light:** in the benchmark below, creates and updates are 3.8x faster than PocketBase's, and peak memory is 262 MB against 3,265 MB.
- **Free:** MIT licensed.

> [!WARNING]
> **SmrutiBase is not production ready yet.** It is version 0.2.5, a young project, and no real app has run on it in production so far. Use it to try things out, for development, for prototypes, and for projects whose data you can afford to lose.
>
> Before you use it for anything more:
> - **Test it with your own app.** Every API route of PocketBase 0.44 is there and compared with the real PocketBase, but a few other things are missing (see [What is missing](#what-is-missing)), and there will be bugs nobody has found yet.
> - **Keep backups outside the server, and try restoring one.**
> - **Expect changes.** Until version 1.0, a new version can change how something behaves, or the C# API. Read the release notes before you update.
> - It comes without any warranty (see the [LICENSE](LICENSE)). If something breaks, please [open an issue](https://github.com/TejpallPathak/smrutibase/issues): that is what makes it better.

> SmrutiBase is an independent project. It is not affiliated with or endorsed by PocketBase. The name "PocketBase" is used here only to say what SmrutiBase is an alternative to and compatible with.

## Measured results

Every number below comes from a script in this repo, and you can reproduce it ([docs/TESTING.md](docs/TESTING.md)). The full report, with methods and raw tables, is [docs/RESULTS.md](docs/RESULTS.md). The comparison target is PocketBase 0.44.0 (0.43.3 for the speed and memory numbers), the official binary with its published checksum verified. The JavaScript hook speeds were measured against 0.43.0; the versions since then changed access rules, a file security fix, one daily job and Go libraries.

| Question | Result | How it was measured |
|---|---|---|
| Does an app using the PocketBase SDK get the same answers? | **493 of 493** SDK steps give identical responses and the same status codes (Windows x64, 2027-01-01) | `tests/compat`, official PocketBase JS SDK |
| Do real frontends work? | Plain HTML, Angular 22, React 19, Vue 3 and Svelte 5 each pass all 16 steps, same-origin and cross-origin (CORS) | `tests/frontends`, headless Chrome/Edge |
| Is it fast? | As fast as or faster than PocketBase on **12 of 13** request paths: creates and updates **3.8x**, single records 1.6x to 2.2x, lists 3.8x to 28x and file downloads 1.3x faster, with less CPU per request on all of them (up to 7.1x). The bare health check is about the same, and bcrypt sign-in is slower (1.22x) | `tests/bench`, Windows 11, 28 logical CPUs, 5 interleaved rounds, medians (2026-12-23) |
| What if many users update one record at once? | Nothing is lost: 500 simultaneous `likes+` count 500, and 20 simultaneous uploads keep 20 files. PocketBase 0.43.3 counted 18 and kept 1 in the same test | `tests/probe/concurrent-updates-probe.mjs` (2026-12-23) |
| Memory? | Peak working set under the same load: **262 MB** vs PocketBase's 3,265 MB. Idle working set a little higher (31.0 vs 24.4 MB), idle private bytes 2.1x lower | same benchmark |
| JavaScript hooks? | The same `pb_hooks` files give the same answers, errors and logs in **197 of 198** steps (1 known difference; 2027-01-01). With them loaded, JS routes run 1.15x to 1.61x faster than on PocketBase with 1.8–2.6x less CPU, and peak memory is 214 MB against 1,270 MB | `tests/jshooks`; `tests/bench --hooks`, same machine, 5 interleaved rounds (2026-12-13) |
| Admin UI? | Cold load 68–93 ms vs 89–149 ms; **98 KB** sent vs 592 KB. All 49 steps of the walk-through pass, each checked against the API | `tests/admin` |
| Which operating systems? | Linux, macOS and Windows, each on x64 and ARM64: all six give **487 of 487** identical SDK answers (2026-12-24). A Linux build with SQLite linked in runs on Ubuntu 20.04–24.04, Debian 11–13, RHEL 8–10 family, Fedora, Amazon Linux 2023, openSUSE 15.6, and on Alpine (musl build) | [Public GitHub Actions run](https://github.com/TejpallPathak/smrutibase/actions/runs/51486879868) and minimal container images ([RESULTS §7](docs/RESULTS.md)) |
| Is SQLite the right database? | Yes. More than 20 embedded engines were reviewed and 5 benchmarked; SQLite's single writer handles about 20,000 commits/s, and queued writes share a commit, so the HTTP API stores 16,000 to 23,000 new records a second, depending on the run | `tests/dbbench` |

**All the numbers side by side:** [the full comparison with PocketBase](docs/RESULTS.md#3-performance-http-median-of-5-interleaved-rounds), 23 rows of speed, memory and disk, also those where PocketBase is better.

Shared CI runners (2–4 vCPUs) show direction only. The speed numbers that matter come from one machine, comparing both servers in the same run.

## Requirements

| To run SmrutiBase | |
|---|---|
| CPU | x64 with **x86-64-v2** (Intel from 2008, AMD from 2011), or ARM64: armv8.0 on Linux (a Raspberry Pi 3 or 4 with a 64-bit OS is enough), armv8.0 with LSE atomics on Windows, any Apple silicon Mac |
| Linux | glibc 2.28+ on x64 and ARM64 (built in AlmaLinux 8 with SQLite linked in), or musl (Alpine) on x64. No OpenSSL needed, but for built-in HTTPS and for calls to other servers over TLS |
| macOS, Windows | Tested on macOS 26 (Apple silicon), macOS 15 (Intel), Windows Server 2025 (x64) and Windows 11 (ARM64). On Windows `smrutibase.exe` is one file, with SQLite 3.53 linked in (faster there than 3.54 and later) |
| HTTPS | Built in for a server that runs only this app: `serve example.com` gets a free certificate from Let's Encrypt and renews it. On Linux it needs the system's OpenSSL 3. With several apps on one server, put a reverse proxy (nginx, Caddy) in front |

| To build it | |
|---|---|
| .NET SDK | The latest .NET 11 SDK |
| Native AOT toolchain | Windows: Visual Studio or Build Tools with "Desktop development with C++". Linux: `clang` and `zlib` headers. macOS: Xcode command line tools |
| Node.js | The current LTS (admin UI and tests) |
| Browser tests | Chrome or Edge installed |

## Quick start

Ready-made programs for Linux (x64, ARM64, and Alpine x64), Windows (x64, ARM64) and macOS (Apple silicon) come with each release, on the [Releases page](https://github.com/TejpallPathak/smrutibase/releases), with a `checksums.txt`. Unpack one, then:

```sh
./smrutibase superuser create admin@example.com "<a strong password>"
./smrutibase serve --http=127.0.0.1:8090
```

Then open the admin UI at `http://127.0.0.1:8090/_/`, and point the PocketBase JS SDK at `http://127.0.0.1:8090`. The data goes into `sb_data` beside the program; `--dir=<folder>` chooses another place. The `README.txt` in each archive has the first-run step for macOS and Windows, because the programs aren't signed.

JavaScript hooks go into `sb_hooks/*.pb.js`, and migrations into `sb_migrations`. To use a PocketBase project's folders as they are, pass `--hooksDir=pb_hooks --migrationsDir=pb_migrations`.

**Moving from PocketBase** (0.23 or newer) to SmrutiBase 0.2.2 or newer: upload a backup that PocketBase made in the admin UI, under Backups, and restore it. Collections, rules, records, files, settings and users come along, and the users keep their passwords and stay signed in. A copy of the stopped server's data folder works too: `./smrutibase serve --dir=pb_data`. Try it with a copy first, and keep the original.

**Updating:** `./smrutibase update` replaces the program with the newest release: it checks the download, makes a backup of the data first, and changes nothing when a step fails. Restart the server afterwards. It is there since 0.2.4; before, replace the program by hand.

On a server with a domain of its own, `./smrutibase serve example.com` serves the app at `https://example.com`, with a certificate from Let's Encrypt that renews itself. The ports 80 and 443 must be free and reachable. How to run it as a service is in [the skill's page about servers](skills/smrutibase/references/deploy.md).

To keep the stored settings encrypted (they hold the SMTP password and S3 secrets), put a random key of 32 characters in an environment variable and name it: `serve --encryptionEnv=SB_ENCRYPTION_KEY`. Keep the key: without it the server can't read its settings, and neither can a restored backup.

## Build it from source

```sh
# 1. Build the admin UI and embed it
cd src/admin-ui && npm ci && node node_modules/@angular/cli/bin/ng.js build && node ../../tools/embed-admin.mjs && cd ../..

# 2. Build the JavaScript engine (QuickJS-ng, pinned source) and publish the single executable
#    (use your own runtime id: win-x64, linux-x64, osx-arm64, ...)
node tools/build-quickjs.mjs --rid=win-x64
dotnet publish src/SmrutiBase.Server -c Release -r win-x64 -o artifacts/smrutibase-win-x64

# 3. Create the first superuser, then start the server
artifacts/smrutibase-win-x64/smrutibase superuser create admin@example.com "<a strong password>" --dir=./sb_data
artifacts/smrutibase-win-x64/smrutibase serve --http=127.0.0.1:8090 --dir=./sb_data
```

On Windows, run `node tools/build-sqlite.mjs --rid=win-x64` before the publish: it links SQLite into the program. To build everything and run every local test in one go:

```sh
node tools/check.mjs
```

## Build your app with an AI coding agent

[`skills/smrutibase`](skills/smrutibase/SKILL.md) teaches a coding agent (and you) to build an app on SmrutiBase: collections and rules as migrations, the SDK, JavaScript hooks, a C# server, every command and flag, and putting it on a server. It is plain Markdown, and it is in every release archive too.

- **Claude Code:** copy the folder `skills/smrutibase` into your project's `.claude/skills/`.
- **Other agents:** copy it into the folder your agent reads skills from, or tell it to read `SKILL.md` first.

Then ask for what you want, for example "Use SmrutiBase as the backend: users sign in and keep private notes". The skill is updated with SmrutiBase: a test runs its examples and compares its commands and flags with the program ([tests/skill](tests/skill/skill.mjs)). When you update SmrutiBase, copy the folder again.

## Your own server, with your code

SmrutiBase is also a .NET library, the `SmrutiBase` NuGet package. Build a server of your own on it, with hooks, routes, migrations and cron jobs in C#, published as one native executable. It is like PocketBase's Go framework, with the same names. Each release carries the package. [docs/EXTENDING.md](docs/EXTENDING.md) is the guide, and [samples/custom-server](samples/custom-server) is a complete, tested example.

## Check it yourself

[docs/TESTING.md](docs/TESTING.md) explains each test: what it proves, the exact command, what a pass looks like, and the last measured result. The main ones:

| Test | Command |
|---|---|
| Everything, as before every push | `node tools/check.mjs --pr` |
| Unit tests, with PocketBase's own test tables | `dotnet test --project tests/unit -c Release` |
| Every feature, line by line vs PocketBase | `node tests/probe/run.mjs` |
| SDK compatibility vs PocketBase | `node tests/compat/compat.mjs` |
| Custom routes and hooks vs PocketBase's `pb_hooks` | `node tests/hooks/hooks.mjs` |
| JavaScript hooks: the same `pb_hooks` files on both servers | `node tests/jshooks/jshooks.mjs` |
| The skill for app builders and their agents: its examples run | `node tests/skill/skill.mjs` |
| Migrations and the `migrate` command vs PocketBase's `pb_migrations` | `node tests/migrations/migrations.mjs` |
| Automatic HTTPS, against Let's Encrypt's own test server and against PocketBase | `node tests/https/https.mjs` |
| A server of your own from the NuGet package | `node tests/sample/sample.mjs` |
| Five frontend frameworks | `cd tests/frontends && npm ci && node build.mjs && node run.mjs` |
| Admin UI | `node tests/admin/admin.mjs` |
| HTTP benchmark vs PocketBase | `dotnet run -c Release tests/bench/bench.cs -- --pb=<pocketbase> --sb=<smrutibase>` |
| Embedded database benchmark | `dotnet run -c Release tests/dbbench/dbbench.cs` |

Every test starts its own throwaway servers on free local ports with temporary data folders, and stops them at the end. Nothing touches an existing database.

## What is missing

Compared with PocketBase 0.44:
- a few rare methods of PocketBase's JavaScript API for hooks. The `smrutibase` program loads `sb_hooks/*.pb.js` files and JavaScript migrations: routes, middlewares, the hook functions, cron jobs, `require`, the watcher, `$app`, records, collections, settings, the request and its answers, `$security`, `$app.db()`, `$dbx`, `$mails`, `$http`, `$filesystem`, `$os` (with `$os.cmd`), `$filepath`, `$template`, `$inflector`, the forms, `Buffer` and console commands work as in PocketBase. `--automigrate`, `migrate collections` and the `types.d.ts` file for editors work too. In C#, hooks, routes, migrations and cron jobs work through the library ([docs/EXTENDING.md](docs/EXTENDING.md))
- in the admin UI: UI extensions, and the search for addresses in the map picker

The full list is in [RESULTS §8](docs/RESULTS.md#8-what-pocketbase-has-that-smrutibase-doesnt-yet). What is planned is in [docs/TASKS.md](docs/TASKS.md).

## Repository layout

| Path | What |
|---|---|
| `src/SmrutiBase/` | The server as a library and NuGet package (ASP.NET Core minimal API, Native AOT compatible) |
| `samples/custom-server/` | A developer's own server on the package: a migration, hooks, a route and a cron job |
| `src/SmrutiBase.Server/` | The `smrutibase` executable built from it (publish this project) |
| `src/SmrutiBase.Jsvm/` | JavaScript hooks (`sb_hooks`) on QuickJS-ng, PocketBase's `jsvm` plugin ported; the executable registers it |
| `skills/smrutibase/` | The skill for people who build an app on SmrutiBase, and for their AI coding agents |
| `src/admin-ui/` | The admin UI (Angular), embedded into the server at build time |
| `tests/` | Unit tests, probes, and the compatibility, hooks, frontend, admin UI, smoke and benchmark tests |
| `tools/` | Download and build helpers (pinned PocketBase for comparisons, SQLite and QuickJS-ng sources, admin UI embedding, `check.mjs`) |
| `docs/` | [RESULTS.md](docs/RESULTS.md) (measurements), [TESTING.md](docs/TESTING.md) (how to reproduce them), [EXTENDING.md](docs/EXTENDING.md) (building on the library), [TASKS.md](docs/TASKS.md) (open work and decisions), [RELEASING.md](docs/RELEASING.md) |
| `.github/workflows/` | `ci.yml` (Linux, every pull request), `matrix.yml` (all OS/CPU targets and Linux distros, started by hand) and `release.yml` |
| `CLAUDE.md`, `AGENTS.md`, `.claude/skills/` | Instructions and skills for AI coding agents working on this repo |

## Questions, bugs and ideas

Please [open an issue](https://github.com/TejpallPathak/smrutibase/issues). Pull requests aren't accepted yet ([CONTRIBUTING.md](CONTRIBUTING.md)). Security problems are reported privately ([SECURITY.md](SECURITY.md)).

SmrutiBase is written by Tejpal Pathak with Claude, Anthropic's AI model, as pair programmer.

## License

MIT, see [LICENSE](LICENSE). The third-party components inside the binary and their licenses are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
