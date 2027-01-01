# Server code in JavaScript

Put files named `*.pb.js` into `sb_hooks`. They load in the order of their names when the program starts. On Linux and macOS it restarts by itself when one changes; on Windows, restart it. For completion in an editor, start a file with:

```js
/// <reference path="../sb_data/types.d.ts" />
```

It is ECMAScript on a small engine (QuickJS-ng), not Node.js: no npm packages that need Node's modules, no `fetch`, and `$http.send`, `$os` and `$filesystem` instead. The calls wait; there is nothing to `await`.

## The rules for every handler

- **Call `e.next()` to go on.** Without it the record isn't saved and the request gets an empty answer. In a route, return the answer.
- **Each handler runs alone.** It can't see variables or functions of its file, only what it loads itself with `require`.
- **The client waits for the whole hook**, also for what comes after `e.next()`. Keep slow work short, or give `$http.send` a `timeout`. Other requests go on meanwhile.
- **Throw to refuse:** `BadRequestError`, `UnauthorizedError`, `ForbiddenError`, `NotFoundError`. Any other error answers 400 with a general text, and the log keeps the real one.
- **Rules are checked before request hooks**, so a hook can't open what a rule refuses. Your own routes have no rules: check `e.auth` and the owner yourself.
- `onRecord...Request` hooks run for API calls only. `onRecordCreate`, `onRecordUpdate` and `onRecordDelete` run for every save, also from hooks and the admin UI. `onRecordAfterCreateSuccess` and its relatives run once the data is stored: use them for emails and other calls.
- End the hook with the collection's name. Without one it runs for every collection.

## Examples

```js file=sb_hooks/lib/text.js
module.exports = {
  words: (text) => text.split(/\s+/).filter(Boolean).length,
}
```

```js file=sb_hooks/notes.pb.js
/// <reference path="../sb_data/types.d.ts" />

// Every save of a note, wherever it comes from.
onRecordCreate((e) => {
  const text = require(`${__hooks}/lib/text.js`)
  e.record.set("words", text.words(e.record.getString("body")))
  e.next()
}, "notes")

onRecordUpdate((e) => {
  const text = require(`${__hooks}/lib/text.js`)
  e.record.set("words", text.words(e.record.getString("body")))
  e.next()
}, "notes")

// A limit, for API calls.
onRecordCreateRequest((e) => {
  const count = $app.countRecords("notes", $dbx.hashExp({ owner: e.record.getString("owner") }))
  if (count >= 100) throw new BadRequestError("You can keep 100 notes at most.")
  e.next()
}, "notes")

// GET /api/notes/stats for signed-in users; everybody else gets a 401.
routerAdd("GET", "/api/notes/stats", (e) => {
  const notes = $app.findRecordsByFilter("notes", "owner = {:owner}", "-created", 0, 0, { owner: e.auth.id })
  return e.json(200, { notes: notes.length, words: notes.reduce((sum, n) => sum + n.getInt("words"), 0) })
}, $apis.requireAuth("users"))

// POST /api/notes/finish with { ids: [...] }: all of them, or none when one fails.
routerAdd("POST", "/api/notes/finish", (e) => {
  const ids = e.requestInfo().body.ids || []
  $app.runInTransaction((txApp) => {
    for (const id of ids) {
      const note = txApp.findRecordById("notes", id)
      if (note.getString("owner") !== e.auth.id) throw new ForbiddenError("That isn't your note.")
      note.set("done", true)
      txApp.save(note)       // txApp, never $app, inside a transaction
    }
  })
  return e.json(200, { finished: ids.length })
}, $apis.requireAuth("users"))

// Every night at 3:00 UTC. The admin UI's Crons page lists it and can run it at once.
cronAdd("deleteFinishedNotes", "0 3 * * *", () => {
  const before = new DateTime().addDate(0, 0, -30)
  const old = $app.findRecordsByFilter("notes", "done = true && updated < {:before}", "", 1000, 0, { before: before.string() })
  for (const note of old) $app.delete(note)
  $app.logger().info("finished notes deleted", "count", old.length)
})
```

## Often used

| Call | What it does |
|---|---|
| `$app.findRecordById("notes", id)` | One record; throws when there is none |
| `$app.findFirstRecordByFilter("notes", "title = {:t}", { t: "x" })` | The first match; throws when there is none |
| `$app.findRecordsByFilter(name, filter, sort, limit, offset, params)` | A list. Values go in as `{:name}`, never into the filter text |
| `new Record($app.findCollectionByNameOrId("notes"))`, `record.set(...)`, `$app.save(record)` | A new record |
| `$app.delete(record)` | Deletes it, with its files and the records that cascade |
| `$app.expandRecord(record, ["owner"])`, `record.expandedOne("owner")` | A record's relations |
| `$app.db().newQuery("SELECT ... {:id}").bind({ id }).one(model)` | Plain SQL into a `new DynamicModel({ total: 0 })` |
| `const rows = arrayOf(new DynamicModel({ id: "", total: 0 }))`, then `$app.db().newQuery("SELECT ...").all(rows)` | Many rows. Sort, cut or add to them like an array, and send them with `e.json(200, rows)` |
| `$app.newMailClient().send(new MailerMessage({ ... }))` | An email through the settings' SMTP server |
| `$http.send({ url, method, headers, body, timeout })` | An HTTP call: the answer has `statusCode`, `json`, `headers` |
| `$os.getenv("API_KEY")` | A secret from the environment. Never write one into a hooks file |
| `$security.randomString(32)`, `$security.hs256(text, key)`, `$security.equal(a, b)` | Tokens and signatures |
| `catch (err) { err.message = "..."; err.data.title = { code: "taken", message: "..." }; throw err }` | Another answer for an API error, such as one from `e.next()` in a request hook: `status`, `message` and `data` can be changed |
| `$inflector.slugify("Hello, World!", "-")` | `hello-world`, for addresses and names. Also `ucFirst`, `sentenize`, `snakecase`, `camelize` and `singularize` |
| `$template.loadFiles(...)`, `.render({ ... })` | HTML with safe escaping |
| `$template.addFuncs({ sha256: $security.sha256 })` | A function of the `$` objects or a method of `$app` for templates: `{{sha256 .email}}`. A function of your own can't be called there: compute the value in the hook |
| `$app.store().set(key, value)`, `$app.store().get(key)` | Shared values in memory, lost at a restart. Data only, no functions |

## What is missing or different

- Not there yet, and each says so when you call it: `$app.db().unwrap()`'s transactions and log functions (use `$app.runInTransaction`), `client(token)` of an OAuth2 provider (use `$http.send` with the token), `e.response.hijack()`, a router's `buildMux()`, and IP and text flags of a console command.
- Deep recursion ends with a RangeError after a few thousand calls.
- In version 0.2.1 and older, `e.json(200, rows)` sent the rows of `arrayOf(...)` as they came from the database, whatever the hook had sorted, cut or added, and `model.tags.push("x")` on a `DynamicModel` was lost. Make a plain array there first: `const list = [...rows]`. And `model.title = undefined` stored the text "undefined": write `body.title || ""`.
- In version 0.1.1 and older, a `Set`, a `Map` or a typed array reached `e.json`, a JSON field and the store as an empty or an odd object. Give them an array there: `[...set]`, `Object.fromEntries(map)`.
- In version 0.1.1 and older, `unmarshal(data, model)` left a `DynamicModel` and an `arrayOf(...)` empty, and an object given to a part of a collection or of the settings (`collection.passwordAuth = { enabled: false }`) was ignored. Set the values one by one there: `collection.passwordAuth.enabled = false`.
- In version 0.1.1 and older, on a Windows computer with summer time, JavaScript's local dates (`new Date(2026, 6, 1)`, `getHours()`) can be an hour off for days in the other half of the year. Use UTC there: `Date.UTC(...)`, `getUTCHours()`, or `new DateTime(...)`.
- `$app.findRecordsByIds("posts", ids)` takes a list. One id without the brackets is an error; version 0.1.1 and older found nothing and said nothing. There, `a.sub(b)` of two `DateTime` values is a plain number of nanoseconds too, without `hours()` and `seconds()`.
- The full list is in section 8 of https://github.com/TejpallPathak/smrutibase/blob/main/docs/RESULTS.md.
