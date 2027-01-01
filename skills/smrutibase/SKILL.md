---
name: smrutibase
description: Build an app's backend with SmrutiBase, an open-source alternative to PocketBase in one program (SQLite database, REST API, realtime, sign-in, files, admin UI), called through the PocketBase JavaScript SDK. Use when a project has smrutibase, sb_migrations, sb_hooks or sb_data, when someone asks for a backend with SmrutiBase or wants to run a PocketBase app on it, and for its collections, API rules, JavaScript hooks, migrations, a C# server on the SmrutiBase package, or putting it on a server.
license: MIT
---

# SmrutiBase: a backend in one program

Written for SmrutiBase 0.2.5, which has the API of PocketBase 0.44. Check yours with `./smrutibase --version`.

**SmrutiBase is not production ready yet.** Say so to the person you work for before they build on it: use it for development, prototypes and data they can afford to lose, keep backups, and test before every update.

## What you need to know first

- It behaves like PocketBase: the same routes, JSON, rules, filters and errors. PocketBase's documentation (https://pocketbase.io/docs/) applies, for the version above. Use the official `pocketbase` npm package; there is no SDK of its own.
- Only the names on disk differ: `sb_data`, `sb_hooks`, `sb_migrations` and `sb_public` instead of `pb_...`.
- **Write today's PocketBase API, not the one from before v0.23.** The old names don't exist here:

| Old, never write it | Now |
|---|---|
| `$app.dao().findRecordById(...)` | `$app.findRecordById(...)` |
| `onRecordBeforeCreateRequest`, `onRecordAfterCreateRequest` | `onRecordCreateRequest((e) => { ...before...; e.next(); ...after... })` |
| `c.httpContext`, `$apis.requestInfo(c)` | `e.requestInfo()`, `e.request`, `e.auth` |
| `pb.admins.authWithPassword(...)` | `pb.collection("_superusers").authWithPassword(...)` |
| a field's `options: { maxSelect: 1 }` | `maxSelect: 1` on the field itself |

## Choose the way

| The app needs | Take |
|---|---|
| Data, sign-in, files, realtime | The program alone, with collections and rules (this page) |
| A few checks, routes or scheduled jobs on the server | The program with JavaScript files in `sb_hooks` ([references/hooks.md](references/hooks.md)) |
| Server code in C# | Your own server on the `SmrutiBase` NuGet package ([references/csharp.md](references/csharp.md)) |

## 1. Get the program

Download the archive for the system from https://github.com/TejpallPathak/smrutibase/releases, compare its SHA-256 with `checksums.txt`, and unpack it into the project. Its `README.txt` has the first-run step for macOS and Windows. Use `.\smrutibase.exe` on Windows where this page says `./smrutibase`.

```
my-app/
  smrutibase         the program            (don't commit)
  sb_data/           database and uploads   (don't commit)
  sb_migrations/     collections as code    (commit)
  sb_hooks/          server code            (commit)
  sb_public/         the built frontend, served at /
```

## 2. Describe the collections in a migration

Write collections as migration files, not by hand in the admin UI, so every machine gets the same ones. `serve` applies the new files when it starts, in the order of their names (`<unix time>_<name>.js`). Never change a file that has already run: add another one.

```js file=sb_migrations/1766500000_create_notes.js
migrate((app) => {
  const users = app.findCollectionByNameOrId("users")   // exists from the start, for sign-in
  app.save(new Collection({
    type: "base",
    name: "notes",
    // Every rule asks who is signed in. Each user sees and changes only their own notes.
    listRule: "@request.auth.id != '' && owner = @request.auth.id",
    viewRule: "@request.auth.id != '' && owner = @request.auth.id",
    createRule: "@request.auth.id != '' && owner = @request.auth.id",
    updateRule: "@request.auth.id != '' && owner = @request.auth.id && @request.body.owner:changed = false",
    deleteRule: "@request.auth.id != '' && owner = @request.auth.id",
    fields: [
      { name: "title", type: "text", required: true, max: 200 },
      { name: "body", type: "text" },
      { name: "words", type: "number", onlyInt: true },
      { name: "done", type: "bool" },
      { name: "owner", type: "relation", collectionId: users.id, maxSelect: 1, required: true, cascadeDelete: true },
      { name: "created", type: "autodate", onCreate: true },
      { name: "updated", type: "autodate", onCreate: true, onUpdate: true },
    ],
    indexes: ["CREATE INDEX idx_notes_owner ON notes (owner, created)"],
  }))
}, (app) => {
  app.delete(app.findCollectionByNameOrId("notes"))     // for `migrate down`
})
```

Read [references/rules-and-data.md](references/rules-and-data.md) before you write other rules, or use relations, files, realtime or sign-in options.

## 3. Start it

Make the superuser before the first `serve`; without one, `serve` opens a set-up page in the browser. The person chooses the password: never write it into code, a file in the repository or a log.

```sh run
./smrutibase superuser create admin@example.com "<a password of 8 or more characters>"
./smrutibase serve --http=127.0.0.1:8090
```

- The admin UI is at http://127.0.0.1:8090/_/ and the API at http://127.0.0.1:8090/api/.
- Keep it on `127.0.0.1` while you develop. When you started it yourself, run it in the background, wait until `GET /api/health` answers 200, and stop it when you are done.
- A change made in the admin UI is written to `sb_migrations` as a new file. Commit it, or start with `--automigrate=false`.
- Every command and flag: [references/commands.md](references/commands.md).

## 4. Call it from the app

`npm install pocketbase`, then the same code in a browser or in Node.js:

```js file=app.mjs
import PocketBase from "pocketbase"

const pb = new PocketBase("http://127.0.0.1:8090")

await pb.collection("users").create({
  email: "ann@example.com", password: "correct horse", passwordConfirm: "correct horse",
})
await pb.collection("users").authWithPassword("ann@example.com", "correct horse")   // kept in pb.authStore

const note = await pb.collection("notes").create({ title: "First note", owner: pb.authStore.record.id })
await pb.collection("notes").update(note.id, { done: true })

const page = await pb.collection("notes").getList(1, 20, {
  filter: pb.filter("done = {:done}", { done: true }),   // never put user input into the filter text yourself
  sort: "-created",
})
console.log(page.items.map((n) => n.title).join())

pb.authStore.clear()   // only for a script: the SDK keeps it running to refresh the sign-in in time
```

For any other call, open the collection in the admin UI and press "API preview": it shows each one with this collection's fields and rules, in JavaScript, Dart and curl, and what the server answers.

A failed call throws a `ClientResponseError` with `status` and `response.data`, which names each wrong field: `{ title: { code, message } }`. Show those messages in the form.

## 5. Check it

Before you say it works, try the rules as the wrong person: with no sign-in, and as a second user who asks for the first one's records. Raw requests show it best, because a frontend hides what it doesn't ask for. The admin UI's "Collections overview" has a "Rules" tab that shows one rule across all collections: anything in red is open to everybody.

## Keep it safe

- A rule of `""` means everybody, and `null` (or no rule) means superusers only. Never leave `""` on private data.
- The frontend never signs in as a superuser and never holds a superuser's token.
- A user can send any field of their own record. Lock what they must not choose (`role`, `plan`, `approved`) in the create and update rules: `@request.body.role:isset = false`.
- Mark fields nobody should read back as `hidden: true`.
- An `editor` field holds HTML that a user typed. The server doesn't clean it: sanitize it before your page shows it (`setHTML()`, or DOMPurify where a browser lacks it).
- Checks that only the frontend makes are not checks. Put them into rules, field options or hooks.

## When something is wrong

| What you see | Why |
|---|---|
| 400 "Failed to create record." with empty `data` | The create rule refused it |
| 404 for a record that exists | Its view, update or delete rule refused it |
| 200 with an empty list | The list rule filters: records that fail it are left out |
| A `json` field that was set to a plain number reads as `null` | A mistake of SmrutiBase up to 0.2.0, corrected in 0.2.1. The stored value was always right: after the update it reads as the number |
| Batches fail, or long lists answer 500, once there is an `onRecordEnrich` hook | A mistake of SmrutiBase up to 0.2.2, corrected in 0.2.3: update |
| A realtime event can't be parsed: its JSON ends early | The same: a `json` field with line breaks in its text broke the event up to 0.2.2. Update, or send the field as an object instead of a text |
| 403 "Only superusers can perform this action." | The rule is `null` |
| 401 on every call, even sign-in | The request carries an expired or wrong token: `pb.authStore.clear()`, then sign in again |
| 429 | A rate limit (admin UI, Settings) |
| "... is not defined" in a hook | Each handler runs alone: load shared code inside it with `require` |
| A changed hook does nothing | On Windows, restart the program; elsewhere it restarts by itself |
| "... not supported by SmrutiBase yet" | One of the few missing members ([references/hooks.md](references/hooks.md)) |

The admin UI's Logs page has the reason behind each failed request, and `serve --dev` prints every SQL statement and log to the console.

If SmrutiBase answers differently from PocketBase 0.44, that is a bug: report it at https://github.com/TejpallPathak/smrutibase/issues with the request and both answers, and no private data. Security problems go through the repository's "Report a vulnerability" page instead.

## More

| Read | For |
|---|---|
| [references/rules-and-data.md](references/rules-and-data.md) | Field types, rules, filters, relations, files, realtime, sign-in |
| [references/hooks.md](references/hooks.md) | Server code in JavaScript: hooks, routes, scheduled jobs, what is missing |
| [references/csharp.md](references/csharp.md) | A server of your own in C# |
| [references/commands.md](references/commands.md) | Every command and flag |
| [references/deploy.md](references/deploy.md) | A server on the internet: HTTPS, service, reverse proxy, settings, backups, updates, moving from PocketBase |
