# Contributing

Thank you for looking at SmrutiBase. For now, the best way to help is an **issue**: a bug, something that behaves differently from PocketBase, a result from your own machine, or an idea.

**Pull requests aren't accepted yet.** The project is young and has one maintainer, and every change is checked against the real PocketBase on several systems. This will change; until then, please open an issue instead, even when you already have a fix. A short description of the fix is very welcome there.

## Reporting a bug

[Open an issue](https://github.com/TejpallPathak/smrutibase/issues/new/choose) and include:

- the SmrutiBase version (`smrutibase --version`), your operating system and CPU (x64 or ARM64);
- the smallest request, SDK call or hook that shows the problem;
- what you got, and what you expected. If you can, say what PocketBase answers to the same request: SmrutiBase copies PocketBase's behaviour, so a difference is almost always a bug here;
- the server's output, if it printed something. `serve --dev` prints more.

**Leave out secrets and personal data:** passwords, tokens, keys, email addresses of real people, your database. Data that shows the problem can be made up.

Check first whether it is one of the [known differences](docs/RESULTS.md#8-what-pocketbase-has-that-smrutibase-doesnt-yet) or an open item in [docs/TASKS.md](docs/TASKS.md).

## How every change is tested

The same steps hold for the maintainer, for coding agents, and for every pull request once they are open:

1. **Write a test that fails without your change.** [docs/TESTING.md](docs/TESTING.md#which-test-for-which-change) says where it goes. The real PocketBase is the specification: most tests run the same thing on both servers and compare.
2. **Run everything:** `node tools/check.mjs --pr` must end with "Ready for a pull request".
3. **GitHub runs the same tests** on the pull request. Its check "Tests passed" must be green, or nothing is merged.
4. A change without a test needs its reason in the pull request's text, on a line of its own: `No test needed: <reason>`.

## Reporting a security problem

Not in an issue, please: see [SECURITY.md](SECURITY.md).

## Building and testing it yourself

The [README](README.md#build-it-from-source) has the build steps, and [docs/TESTING.md](docs/TESTING.md) explains every test and how to compare SmrutiBase with PocketBase on your own machine. If your numbers differ from [docs/RESULTS.md](docs/RESULTS.md), an issue with your machine, operating system and the command you ran is useful.

You can of course fork the project and change it as you like: it is MIT licensed.
