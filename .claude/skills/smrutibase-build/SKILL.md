---
name: smrutibase-build
description: Build SmrutiBase - the Angular admin UI, the Native AOT server for any runtime id, and the Linux single-file build with SQLite linked in. Use before running tests, after changing server or admin UI code, or when asked to build, publish or package SmrutiBase.
---

# Build SmrutiBase

Rules in `CLAUDE.md` apply. Above all: zero trim/AOT warnings, and don't commit or push (the maintainer does that).

## Fast path

```sh
node tools/check.mjs --only=pocketbase,admin-ui,publish
```

- It downloads the reference PocketBase into `tools/bin/`.
- It builds the admin UI and embeds it into `src/SmrutiBase/AdminUi/`.
- It publishes SmrutiBase for this machine's runtime id into `artifacts/smrutibase-<rid>/`.
- It fails if publish prints any `ILxxxx` or `AOTxxxx` warning.

## Step by step

1. Admin UI, only if `src/admin-ui/` changed or `src/SmrutiBase/AdminUi/` is missing:

   ```sh
   cd src/admin-ui
   npm ci                                    # only if node_modules is missing
   node node_modules/@angular/cli/bin/ng.js build
   node ../../tools/embed-admin.mjs          # writes brotli files into src/SmrutiBase/AdminUi/
   ```

2. Server (it links QuickJS-ng for JS hooks, and on Windows SQLite, so build those first; an unchanged build is skipped):

   ```sh
   node tools/build-quickjs.mjs --rid=<rid>
   node tools/build-sqlite.mjs --rid=<rid>       # Windows only (win-x64, win-arm64): SQLite 3.53.x with MSVC
   dotnet publish src/SmrutiBase.Server -c Release -r <rid> -o artifacts/smrutibase-<rid>
   ```

   - Publish `src/SmrutiBase.Server`, the executable project (Web SDK: Server GC with DATAS). `src/SmrutiBase` is the library it references: assembly `SmrutiBase.Core`, because assembly names ignore case and `SmrutiBase` would collide with `smrutibase`; NuGet package `SmrutiBase`.
   - Runtime ids: `win-x64`, `win-arm64`, `linux-x64`, `linux-arm64`, `linux-musl-x64`, `osx-arm64`, `osx-x64`. Native AOT can't cross-compile between operating systems; build each OS on that OS (CI does this).
   - Check the output for warnings: `grep -E "warning (IL|AOT)[0-9]+"` must find nothing.
   - Windows: one file, `smrutibase.exe`, with SQLite 3.53.x linked in from `tools/bin/sqlite/<rid>/e_sqlite3.lib` (D1, A2). Without that library the publish stops with an error naming the command above; `-p:SmrutiBaseStaticSqlite=false` publishes with the NuGet `e_sqlite3.dll` beside the exe instead (for comparing the two).
   - Linux and macOS: `smrutibase` plus the NuGet SQLite library beside it (`libe_sqlite3.so` / `.dylib`), unless `-p:SqliteStaticLib=<lib>` is given (the Linux release build below).
   - A publish into an existing folder leaves files it no longer writes (an old `e_sqlite3.dll`); empty the folder first when that matters (`tools/check.mjs` does).

3. Quick compile without AOT, while editing: `dotnet build SmrutiBase.slnx -c Release`. It is much faster than publish, but it does not prove AOT safety.

## NuGet package and the sample

```sh
dotnet pack src/SmrutiBase -c Release -o <dir>                              # SmrutiBase.<version>.nupkg
dotnet pack src/SmrutiBase -c Release -o <dir> -p:SqliteStaticLibs=<dir>    # with <dir>/<rid>/libe_sqlite3.a (or e_sqlite3.lib for Windows) for each runtime id, as a release must
node tests/sample/sample.mjs                                                # pack, publish samples/custom-server from the package, check it
```

- `dotnet pack` refuses to run until the admin UI is embedded (`src/SmrutiBase/AdminUi/index.html.br`).
- The package's build file, `src/SmrutiBase/buildTransitive/SmrutiBase.targets`, links SQLite in and adds the osx-x64 linker flag. `src/SmrutiBase.Server` imports the same file, so change linking there, never in the server project.
- The public API is recorded in `src/SmrutiBase/PublicAPI.*.txt`. A new public member fails the build (RS0016) until it is listed. Prefer `internal`. If a program really needs the member, run `dotnet format analyzers src/SmrutiBase/SmrutiBase.csproj --diagnostics RS0016 --severity warn` and review the diff.
- The sample uses its own NuGet cache (`artifacts/sample-packages`) and never the global one, so a re-packed 0.x version is always picked up.
- The version is `<Version>` in `src/Directory.Build.props`, for the library, the package and `smrutibase --version`. `samples/custom-server/CustomServer.csproj` must reference the same version; `sample.mjs` checks it.

## SQLite (linked in on Windows, and in Linux releases)

```sh
node tools/build-sqlite.mjs                       # this machine's runtime id: Windows from tools/sqlite/VERSION.windows (3.53.x), elsewhere tools/sqlite/VERSION
node tools/build-sqlite.mjs --rid=win-arm64       # Windows ARM64 (needs MSVC's ARM64 build tools; CI builds it too)
node tools/get-sqlite.mjs [--windows]             # the source alone, SHA3-256 checked, into tools/bin/sqlite (or tools/bin/sqlite/windows)
```

- The library lands in `tools/bin/sqlite/<rid>/` (`e_sqlite3.lib` on Windows, `libe_sqlite3.a` elsewhere); the last line printed is its path. An unchanged build is skipped (a `.stamp` beside it); `--force` downloads and builds again.
- Compile options come from `tools/sqlite/options.txt` on every OS. On Windows they give the same `PRAGMA compile_options` as the NuGet `e_sqlite3.dll`, line for line (only the compiler version differs).
- Why Windows has its own pin: RESULTS §7.2 (SQLite 3.54+ uses SRW locks on Windows, about 25% fewer concurrent writes). To try a newer SQLite on Windows, build it with `tools/sqlite/build-static.cmd <src> <out.lib> x64`, publish with `-p:SqliteStaticLib=<out.lib>` into another folder, and compare it with the 3.53 build in one `tests/bench/bench.cs --names=` run.
- Linux release builds don't use `build-sqlite.mjs`: they run `tools/sqlite/build-static.sh` inside AlmaLinux 8 (glibc 2.28) and Alpine (musl), as below.

## QuickJS-ng (the JavaScript engine, B9 phase 2)

```sh
node tools/build-quickjs.mjs                      # pinned source (tools/quickjs/VERSION, SHA-256 checked), built for this machine's runtime id
node tools/build-quickjs.mjs --rid=osx-x64        # another target where the compiler allows it (macOS both ways, Windows x64/ARM64 with MSVC's tools for it)
node tests/jsvm/jsvm.mjs                          # build it, publish tests/jsvm with Native AOT and run the 179 binding checks
```

- The library lands in `tools/bin/quickjs/<rid>/` (`quickjs.lib` on Windows, `libquickjs.a` elsewhere); the last line printed is its path. An unchanged build is skipped (a `.stamp` beside the library holds the hash of the version, `glue.c`, the scripts and the flags); `--force` downloads and builds again.
- Windows uses MSVC through `tools/quickjs/build-static.cmd` (found with vswhere; ARM64 needs the "MSVC ARM64 build tools" component; without it, build win-arm64 in the matrix). Linux builds only for the machine's own runtime id: build inside the AlmaLinux 8 container (glibc 2.28, `CC=clang`) and Alpine (musl) as `matrix.yml`'s `linux-distros` job does, then pass `-p:QuickJsStaticLib=<lib>`.
- A program that publishes `src/SmrutiBase.Jsvm` imports `src/SmrutiBase.Jsvm/build/SmrutiBase.Jsvm.targets` (as `src/SmrutiBase.Server` and `tests/jsvm/JsvmCheck.csproj` do); the publish stops with a clear error if the library for its runtime id is missing.
- The same file gives every thread of the program a 16 MB stack (on Windows the executable's default, `IlcDefaultStackSize`; on Linux and macOS `System.Threading.DefaultStackSize`. Never the knob on Windows: .NET commits the whole stack of its GC threads with it, 576 MB on a 28-CPU PC), because QuickJS-ng recurses on the thread's stack: about 3,680 levels of JS recursion on Windows, against 286 with .NET's default 1.5 MB. `-p:JsThreadStackSize=<bytes>` changes it, `0` keeps .NET's default. `node tests/probe/js-depth-probe.mjs` measures the depth on both servers.
- To change the QuickJS-ng version: edit `tools/quickjs/VERSION` (tag, asset and the SHA-256 that GitHub lists for `quickjs-amalgam.zip` on the release page), run `node tests/jsvm/jsvm.mjs` (it checks the engine reports that version) and compare the stack table it prints with the depths in `docs/TESTING.md` §4e.

## Linux release build (one file, glibc 2.28+)

Use this for any Linux binary that others will run. `tools/release/build-linux.sh` does every step inside the container: it installs the tools, builds SQLite and QuickJS-ng from their pinned sources, and publishes. It fails on any IL/AOT warning, and the publish log lands beside the output as `<out>-publish.log`. `release.yml` and `matrix.yml`'s distro jobs both call it, so a fix made there reaches both:

```sh
node tools/get-sqlite.mjs                                         # pinned SQLite source, SHA3-256 verified
node tools/get-quickjs.mjs                                        # pinned QuickJS-ng source, SHA-256 verified
docker run --rm -v "$PWD:/src" almalinux:8 sh /src/tools/release/build-linux.sh server linux-x64 out/linux-x64 \
  [--sqlite-out=out/static-sqlite] [--jsvm=out/jsvm] [--version=0.1.0]
docker run --rm -v "$PWD:/src" mcr.microsoft.com/dotnet/sdk:11.0-alpine-aot sh /src/tools/release/build-linux.sh server linux-musl-x64 out/musl
docker run --rm -v "$PWD:/src" almalinux:8 sh /src/tools/release/build-linux.sh sample linux-x64 artifacts/custom-server-linux-x64
```

- Use `almalinux:8` for glibc 2.28: linux-x64, and linux-arm64 on an arm64 host such as `ubuntu-24.04-arm`. Use the .NET SDK's Alpine AOT image for musl.
- Options:
  - `--sqlite-out=<dir>` keeps the static SQLite as `<dir>/<rid>/libe_sqlite3.a`, for packing the NuGet package;
  - `--jsvm=<dir>` also publishes the QuickJS-ng binding checks;
  - `--version=` sets the program's version.
- `sample` publishes `samples/custom-server` from its `packages/` folder, so pack the library there first (`tests/sample/sample.mjs` does).
- Without Docker on your machine, let CI run it: the matrix targets `distros` and `distros-arm64`, or a release dry run.
- The steps it runs, for reference:
  1. `tools/sqlite/build-static.sh`;
  2. `CC=clang tools/quickjs/build-static.sh`;
  3. `dotnet publish src/SmrutiBase.Server -c Release -r <rid> -p:LinkerFlavor=lld -p:SqliteStaticLib=... -p:QuickJsStaticLib=...` (Alpine: no lld flag).
- Windows also links SQLite in: 3.53.x from `tools/sqlite/VERSION.windows` with MSVC (A2). macOS keeps the NuGet `libe_sqlite3.dylib` beside the program (D18).
- To change the SQLite version:
  - edit `tools/sqlite/VERSION` (version, path and SHA3-256 from https://sqlite.org/download.html)
  - keep `tools/sqlite/options.txt` in step with the NuGet build's `PRAGMA compile_options`

## When it fails

| Symptom | Cause and fix |
|---|---|
| `IL2026`/`IL3050` warnings | Reflection or `JsonSerializer` on unknown types. Write JSON with `Utf8JsonWriter` and read it with `JsonDocument`/`JsonElement`, as the rest of the code does |
| Link error `undefined symbol sqlite3_*` (static build) | Add the missing `SQLITE_ENABLE_*` to `options.txt`. Add a stub to `cipher-stubs.c` only if plain SQLite never has it |
| Admin UI is missing at `/_/` | `src/SmrutiBase/AdminUi/` was empty at publish. Run the admin UI step, then publish again |
| `npm` fails on Windows from a script | Call it through a shell (`shell: true`), because `npm` is a `.cmd` file |
| `QuickJS-ng isn't built for <rid>` at publish | Run `node tools/build-quickjs.mjs --rid=<rid>`, or pass `-p:QuickJsStaticLib=<lib>` |
| `No Visual Studio with ... VC.Tools.ARM64 found` | The machine has no MSVC ARM64 tools; build win-arm64 in the matrix instead |
