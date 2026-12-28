---
name: smrutibase-ci
description: Work with SmrutiBase's GitHub Actions - the Linux CI on pull requests, the hand-started OS/CPU and Linux distro matrix, and the release workflow - including reading logs and extracting result tables. Use when editing workflows, when a CI run fails, or when results from other operating systems are needed.
---

# SmrutiBase CI

**Agents don't commit, push, or start workflow runs on their own.** The maintainer does. Prepare workflow changes in the working tree, then say which run to start.

## Workflows

| Workflow | When | What |
|---|---|---|
| `.github/workflows/ci.yml` | Every PR to `main`, every push to `main`, and by hand | Linux x64. `changes`: the test guard (`tools/test-guard.mjs`; a pull request with only documents skips the rest). `unit`: every C# project builds, the unit tests. `build`: the server with zero IL/AOT warnings, handed on as the artifact `build` (kept 1 day). `suites`: eight jobs at the same time (compat, hooks, migrations and HTTPS; JS hooks and the binding checks; the random requests and the storm; the sample; frontends and admin UI; the probes in three parts). `steady`: the new and changed probes and suites up to ten times (`tools/steady.mjs`), on pull requests only; started by hand, every probe, in six parts. `passed` ("Tests passed"): the one verdict |
| `.github/workflows/matrix.yml` | By hand only | `targets` input: `all`, or a comma list of `linux-x64, linux-arm64, osx-arm64, osx-x64, win-x64, win-arm64, distros, distros-arm64`. `distros-arm64` is the Linux ARM64 release build (AlmaLinux 8 arm64, SQLite linked in) on arm64 distro images (TASKS A1). Each OS job also runs the unit tests, the probes, the HTTPS suite, the random requests and the storm, the QuickJS-ng binding checks with that OS's compiler, the JS hooks suite and the sample (the sample is the only check of the package's osx-x64 linker flag). `distros` builds the sample in AlmaLinux 8 from the package and runs it on Ubuntu 20.04, Debian 11 and AlmaLinux 8, and builds the binding checks in AlmaLinux 8 (clang) and Alpine and runs them on 7 images (`jsvm.md` and `jsvm-stack.md` in the summary) |
| `.github/workflows/release.yml` | A tag `vX.Y.Z` pushed by the maintainer (a release), or by hand (a dry run, no release) | The 6 release platforms (linux-x64, linux-musl-x64 and linux-arm64 through `tools/release/build-linux.sh`, win-x64, win-arm64, osx-arm64), each checked with `--version`, the smoke test and a JavaScript hooks route (`tools/release/smoke-binary.mjs`) and packed by `tools/release/pack-archive.mjs`; the package with the 5 static SQLite libraries and the sample checked from it; a draft release with `checksums.txt`. The `check` job refuses a tag that isn't on `main`, doesn't match `<Version>`, or whose code CI hasn't passed. It only reads the matrix's QuickJS-ng and SQLite caches (`actions/cache/restore`). Steps: `docs/RELEASING.md` |
| `samples/custom-server/.github/workflows/build.yml` | Never in this repo | The ready workflow for developers (docs/EXTENDING.md). It runs only in a developer's repository; `distros` runs its Linux publish command |

## Cost

Standard GitHub-hosted runners are free for this public repository. Still pick only the matrix targets a change needs: a full run keeps many shared machines busy, and the macOS jobs wait in line. In a private fork, each job counts against the plan, rounded up to a whole minute: Linux 1x (ARM too), Windows 2x, macOS 10x. A release then counts about 75 minutes and the full matrix about 355.

## Workflow rules

- Pin actions to commit SHAs (`uses: owner/action@<sha> # vX.Y.Z`).
- Use Node `lts/*`.
- Every job needs `timeout-minutes`.
- `permissions: contents: read` at the top; a job that needs more says so itself. Never use `pull_request_target`: it would run a stranger's code with this repository's token.
- `ci.yml`: a new job goes into the `needs` of `passed` and into its check, or its failure would block nothing. A new suite is an entry of the `suites` matrix, with `|| failed=1` after each command so that the job's other suites still run.
- In `matrix.yml` every test step runs once the build is ready, even after an earlier test failed: give the last setup step an `id` (`packages` in the OS jobs, `ready` in the distros jobs) and each test `if: ${{ !cancelled() && steps.<id>.outcome == 'success' }}` (plus its own condition). Otherwise one failed check skips every later suite, and a run shows one failure at a time.
- Upload artifacts only on failure, `retention-days: 3`. The one exception is `ci.yml`'s `build`, which its other jobs download (`retention-days: 1`).
- Use Linux runners for everyday work. No larger runners and no paid Marketplace actions.
- QuickJS-ng and, on Windows, SQLite are built before the publish and kept in the Actions cache; the key is a hash of their versions and build scripts, so repeat runs skip the compile. The pinned PocketBase is kept there too: its server refuses connections when many jobs download at once. Tools download only through `tools/download.mjs`, which tries again when a server is busy.
- The Linux release build lives in `tools/release/build-linux.sh`, called by both the matrix's distro jobs and `release.yml`. Change the build there, not in a workflow, so the two can't drift apart. It writes each publish log as `<out>-publish.log`.
- Lint workflows before handing them over: `actionlint` (a single binary from rhysd/actionlint's releases, checked against its `checksums.txt`; keep it outside the repo).

## Starting a run (the maintainer, or an agent only if asked)

```sh
gh workflow run matrix.yml --ref <branch> -f targets=distros
gh run list --workflow matrix.yml --limit 1
```

## Reading results

```sh
gh run view <runId> --json jobs --jq '.jobs[] | .name + ": " + (.conclusion // .status)'
gh api --allow-escape-sequences repos/TejpallPathak/smrutibase/actions/jobs/<jobId>/logs \
  | sed 's/\x1b\[[0-9;]*m//g' | cut -c30- > job.log
grep -E '^\| ' job.log          # every result table (compat, bench, admin, distros, old CPUs)
```

- Job logs can be read while the job runs.
- A failed probe: `gh run download <runId> -n probes-<n> -D <folder>` has both servers' outputs, and `known/`, what `--accept` would write on that system.
- "A test for every change" failed: the pull request changes the product and no test. Add one, or write `No test needed: <reason>` on a line of its own in the pull request's text and start the job again.
- Each matrix job also writes a step summary.

Known platform facts (don't "fix" these):
- Linux ARM64 runners have no Chrome, so the browser tests are skipped there.
- Windows ARM64 uses Edge (`BROWSER_CHANNEL=msedge`).
- PocketBase fails the plain-HTML same-origin frontend run on Windows (`.mjs` MIME type).

Dependabot pull requests (author `app/dependabot`) run PR CI too. When one fails, read its log like any other. An `npm error ERESOLVE` on `typescript` means TypeScript went past the range Angular allows (`npm view @angular/build peerDependencies.typescript`). `.github/dependabot.yml` ignores TypeScript minor and major updates for that reason. Agents don't close or edit these pull requests: suggest the `gh pr close <n> --comment "<why>" --delete-branch` command.
