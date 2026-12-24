# Instructions for agents

**The project:** SmrutiBase is an open-source alternative to PocketBase, built with .NET 11 and C#: a complete backend in one executable, with the same API as PocketBase.

This page is the way in for every coding agent (Codex, Copilot, Cursor, Gemini, Claude and others). The full instructions are in [CLAUDE.md](CLAUDE.md), and they apply to you whatever your name is.

## Before you change anything

1. Read [CLAUDE.md](CLAUDE.md) in full. It is long: read it in parts, to the end. It holds the goal, the rules, the map of the repository, the commands, and the decisions already made.
2. If a file `CLAUDE.local.md` exists beside it, read that too. It holds private instructions for this machine. Follow it, and never commit it, quote it or copy from it into another file.
3. Open [docs/TASKS.md](docs/TASKS.md). The "Open" table is the work list, and "Decisions" says what not to reopen without new measurements.
4. Read the skill for your kind of work. Skills are plain Markdown files, so any agent can follow them:

| Work | File |
|---|---|
| Build the admin UI, the server or a Linux release build | [.claude/skills/smrutibase-build/SKILL.md](.claude/skills/smrutibase-build/SKILL.md) |
| Run and read the tests, add test steps, clean up | [.claude/skills/smrutibase-test/SKILL.md](.claude/skills/smrutibase-test/SKILL.md) |
| Add or change a PocketBase feature | [.claude/skills/smrutibase-feature/SKILL.md](.claude/skills/smrutibase-feature/SKILL.md) |
| Measure speed or memory | [.claude/skills/smrutibase-benchmark/SKILL.md](.claude/skills/smrutibase-benchmark/SKILL.md) |
| Workflows and CI logs | [.claude/skills/smrutibase-ci/SKILL.md](.claude/skills/smrutibase-ci/SKILL.md) |

**Building an app on SmrutiBase instead of working on SmrutiBase?** Then you need only [skills/smrutibase/SKILL.md](skills/smrutibase/SKILL.md).

## Rules that are never skipped

- **The real PocketBase is the specification.** Compare with the pinned binary; don't guess, and don't write from memory.
- **Don't commit, push, tag, release, open pull requests or start workflow runs on your own.** The maintainer does. `main` is protected: every change needs a pull request and the maintainer's approval, so never work around that rule. Leave the changes in the working tree, list them, and suggest a commit message.
- **This repository is public.** No secrets, names, email addresses, private paths, or details of other projects in any file.
- **Native AOT:** a publish gives zero trim and AOT warnings.
- **Every change has a test that fails without it** ([docs/TESTING.md](docs/TESTING.md#which-test-for-which-change) says where it goes), and `node tools/check.mjs --pr` must end with "Ready for a pull request" before the work is called ready. Never skip, loosen or accept a failing test to make it pass: find the cause.
- **Tests** use throwaway servers on `127.0.0.1` with temporary data.
- **Every number** in a document comes from a script in this repository.
- **Update the documents** in the same change: `docs/TASKS.md`, `docs/RESULTS.md`, `docs/TESTING.md`, `CLAUDE.md`, and the skill for app builders in `skills/smrutibase/` when something it describes changes (CLAUDE.md, section 9).
- **Stop everything you started** before you report, and say what you stopped.
