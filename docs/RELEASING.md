# Releasing SmrutiBase

How a release is made (TASKS A4, decisions D12 and D18). The workflow is `.github/workflows/release.yml`. Only the maintainer pushes a tag and publishes a release.

## What a release contains

| File | What it is |
|---|---|
| `smrutibase-<version>-linux-x64.tar.gz` | Linux x64, glibc 2.28 or newer; one file (built in AlmaLinux 8) |
| `smrutibase-<version>-linux-musl-x64.tar.gz` | Alpine Linux x64; one file |
| `smrutibase-<version>-linux-arm64.tar.gz` | Linux ARM64, glibc 2.28 or newer; one file (built in AlmaLinux 8 arm64) |
| `smrutibase-<version>-osx-arm64.tar.gz` | macOS on Apple silicon, with `libe_sqlite3.dylib` beside the program |
| `smrutibase-<version>-win-x64.zip` | Windows x64; one file with SQLite 3.53 inside (D1) |
| `smrutibase-<version>-win-arm64.zip` | Windows on ARM64; one file |
| `SmrutiBase.<version>.nupkg` | The C# library for developers, with static SQLite for linux-x64, linux-musl-x64, linux-arm64, win-x64 and win-arm64 |
| `EXTENDING.md` | The developer guide |
| `smrutibase-sample-<version>.zip` | `samples/custom-server`, with its build workflow |
| `checksums.txt` | The SHA-256 of every file above |

Each archive holds one folder with the program, `LICENSE`, `THIRD-PARTY-NOTICES.md`, a `README.txt` that gives that platform's requirements, a quick start, and the first-run step for unsigned programs on macOS and Windows, and `skills/smrutibase/`, the skill for app builders and their coding agents (D27).

There is no `osx-x64` (Intel Mac) build (D18). The matrix still tests it, and it can be built from source.

## Before a release

1. **The matrix has passed** on every target since the last change to platform code: Actions > "Cross-platform matrix" > Run workflow, `targets=all`.
2. **A dry run has passed** for the commit you will tag, or one with the same code:
   - Start it at Actions > Release > Run workflow, on `main` or on the branch.
   - It builds and checks everything and makes no release.
   - The files stay on the run page for 1 day.
3. **The random tests found nothing new** (TESTING 9a): `node tests/fuzz/fuzz.mjs` with a few seeds nobody has used yet, `storm.mjs` and `monkey.mjs`.

## Steps

1. **A pull request** that does the following. It can be the one with the changes themselves (D32), which saves a run of CI:
   - raises `<Version>` in `src/Directory.Build.props` and the sample's `SmrutiBase` reference in `samples/custom-server/CustomServer.csproj`, together (`tests/sample/sample.mjs` and the release check both compare them), and the version that the README, `docs/EXTENDING.md`, `CLAUDE.md` and `skills/smrutibase/SKILL.md` name (`tests/unit/Repository` lists the ones that are missing);
   - moves every entry of `src/SmrutiBase/PublicAPI.Unshipped.txt` into `PublicAPI.Shipped.txt`.

   Versions are `MAJOR.MINOR.PATCH`. While the version is 0.x, a change to the public C# API raises the minor version and goes in the release notes.
2. **Merge it, and wait for CI on `main` to pass.**
3. **Tag that commit on `main` and push the tag** (0.1.0 is the example here):

   ```sh
   git checkout main
   git pull
   git tag v0.1.0
   git push origin v0.1.0
   ```

4. **The Release workflow runs** (Actions > Release), for about 15 minutes.
   - Its first job refuses, before anything is built, when:
     - the tag isn't `vMAJOR.MINOR.PATCH`;
     - the tag doesn't match `<Version>`;
     - the commit isn't on `main`;
     - CI on `main` hasn't passed for it (a docs-only change after the last CI run is allowed).
   - Then it builds the 6 platforms. Each binary must print the version, pass the 15-step smoke test and answer a JavaScript hooks route that tries the engine, the database, files, a child process, HTTP, crypto and a template on that platform.
   - It packs the NuGet package and checks the sample built from it.
5. **Review the draft:** the Releases page shows it, visible to maintainers only.
   - Edit the notes and add what changed. The "not production ready" lines stay until the maintainer decides otherwise (D28).
   - Download one archive and check it against `checksums.txt` (`Get-FileHash` on Windows).
   - Then publish the draft.
6. **Try `update`:** a published release is what `smrutibase update` takes from that moment on. Run it in a copy of the release before (0.2.4 or newer), with an empty data folder: it must end with "Update completed successfully!" and `--version` must print the new one.

## When something fails

- **The first job refuses:** it says why. Fix it, then delete the tag and push it again:

  ```sh
  git push --delete origin v0.1.0
  git tag -d v0.1.0
  ```

- **A build or a check fails:** no release is made. Fix it in a pull request, merge, delete the tag as above, and tag again.
- **The draft is wrong:** `gh release delete v0.1.0 --cleanup-tag` deletes the draft and the tag. Fix, then tag again.
- **A published release has a problem:** publish a new patch version (`v0.1.1`). Don't replace the files of a published release: people may have checked them against its `checksums.txt`.

## Cost

GitHub's standard runners are free for public repositories. In a private fork, one release or dry run counts about 75 of the plan's minutes, because macOS counts 10x and Windows 2x. macOS starts only when every Linux and Windows build has passed. Files passed between jobs are kept 1 day.
