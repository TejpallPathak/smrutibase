# custom-server: a server of your own on SmrutiBase

A small, complete example of a server built on the SmrutiBase library. It has all of SmrutiBase (the API, realtime, auth, files, the admin UI at `/_/`) plus a memos app:

| File | What it shows |
|---|---|
| `migrations/1765300000_create_memos.cs` | A migration that creates the `memos` collection: fields, owner-only API rules, a cascade delete |
| `Program.cs` | A request hook that trims a memo's title; two model hooks that count its words on every save; a route, `GET /api/memos/stats`, for signed-in users; a cron job that logs a digest every hour |
| `CustomServer.csproj`, `nuget.config`, `packages/` | The project set up to take the SmrutiBase package from `packages/` |
| `.github/workflows/build.yml` | A GitHub Actions workflow that builds it for Linux, Windows and macOS |

## Use it as a starting point

1. Copy this folder.
2. Put `SmrutiBase.<version>.nupkg` from your SmrutiBase release into `packages/`.
3. Set the same version in `CustomServer.csproj`.
4. Run it:

   ```sh
   dotnet run -- superuser create admin@example.com <a password> --dir=sb_data
   dotnet run -- serve --http=127.0.0.1:8090 --dir=sb_data
   ```

5. Publish it as one native executable:

   ```sh
   dotnet publish -c Release -r <runtime id> -o out
   ```

The guide, [`docs/EXTENDING.md`](../../docs/EXTENDING.md), explains hooks, routes, migrations, cron jobs and the build for each OS.

## In the SmrutiBase repository

`node tests/sample/sample.mjs` does three things:
1. Packs the library into `packages/`.
2. Publishes this sample with Native AOT from that package.
3. Checks the result through the API: the migration, the hooks, the rules, the route, the cron job and the admin UI.

`tools/check.mjs`, pull request CI and the cross-platform matrix run it.
