# Collections, rules and data

## Collection types

| Type | Use it for |
|---|---|
| `base` | Ordinary records |
| `auth` | Accounts that sign in. `users` exists from the start; add your own fields to it instead of a second profile table |
| `view` | A read-only collection made from a SELECT (`viewQuery`), for counts and joins |

## Field types

`text`, `editor` (HTML), `number`, `bool`, `email`, `url`, `date`, `autodate`, `select`, `file`, `relation`, `json`, `geoPoint`, `password`. Options sit on the field itself:

| Option | On | Meaning |
|---|---|---|
| `required` | most | Not empty. A required `number` can't be 0 and a required `bool` can't be false |
| `min`, `max`, `pattern` | `text` | Length and a Go regular expression. Without `max`, a text holds 5,000 characters |
| `min`, `max`, `onlyInt` | `number` | Range, whole numbers |
| `values`, `maxSelect` | `select` | The choices, and how many (more than 1 gives an array) |
| `collectionId`, `maxSelect`, `cascadeDelete` | `relation` | The other collection's id, how many, and whether this record goes when the other one does |
| `maxSelect`, `maxSize`, `mimeTypes`, `thumbs`, `protected` | `file` | How many, bytes (5 MB unless you say more), allowed types, image sizes, and whether opening it needs a file token |
| `onCreate`, `onUpdate` | `autodate` | When the date is set. A new collection has no `created` or `updated` unless you add them |
| `hidden` | all | Never sent to anyone but superusers |

Send a `date` as text (`new Date().toISOString()`). Over the API a number is not read as a date, and in a hook it counts seconds, not the milliseconds of `Date.now()`.

## Rules

Each collection has `listRule`, `viewRule`, `createRule`, `updateRule` and `deleteRule`. Superusers pass all of them.

| Rule | Who passes |
|---|---|
| `null` | Superusers only |
| `""` | Everybody, also without sign-in |
| `@request.auth.id != ''` | Anyone signed in |
| `@request.auth.id != '' && owner = @request.auth.id` | The owner |
| `@request.auth.id != '' && team.members.id ?= @request.auth.id` | A member of the record's team |
| `@request.auth.verified = true` | A signed-in user with a confirmed email |

What a request gets when it doesn't pass:

| Request | Answer |
|---|---|
| list | 200, without the records that fail |
| view, update, delete | 404 |
| create | 400 |
| any, with a `null` rule | 403 |

Things that go wrong:
- `=` on a relation with many values means "all of them". For "at least one", use the `?` forms: `?=`, `?!=`, `?~`.
- `@request.body.owner:changed = false` allows the field when it is sent unchanged; `@request.body.owner:isset = false` refuses it whenever it is sent.
- An update rule sees the record as it is stored; a create rule sees the new one.
- `@collection.members.user ?= @request.auth.id` looks into a collection with no relation to this one.

This migration adds teams whose members share tasks:

```js file=sb_migrations/1766500100_create_teams.js
migrate((app) => {
  const users = app.findCollectionByNameOrId("users")
  const teams = new Collection({
    type: "base",
    name: "teams",
    listRule: "@request.auth.id != '' && members.id ?= @request.auth.id",
    viewRule: "@request.auth.id != '' && members.id ?= @request.auth.id",
    createRule: "@request.auth.id != '' && members.id ?= @request.auth.id",
    // updateRule and deleteRule are left out: only superusers.
    fields: [
      { name: "name", type: "text", required: true },
      { name: "members", type: "relation", collectionId: users.id, maxSelect: 50, required: true },
    ],
  })
  app.save(teams)

  const member = "@request.auth.id != '' && team.members.id ?= @request.auth.id"
  app.save(new Collection({
    type: "base",
    name: "tasks",
    listRule: member,
    viewRule: member,
    createRule: member,
    updateRule: member + " && @request.body.team:changed = false",
    deleteRule: member,
    fields: [
      { name: "title", type: "text", required: true },
      { name: "team", type: "relation", collectionId: teams.id, maxSelect: 1, required: true, cascadeDelete: true },
      { name: "status", type: "select", values: ["open", "doing", "done"], maxSelect: 1, required: true },
      { name: "files", type: "file", maxSelect: 5, maxSize: 5242880, protected: true },
      { name: "created", type: "autodate", onCreate: true },
    ],
  }))
}, (app) => {
  app.delete(app.findCollectionByNameOrId("tasks"))
  app.delete(app.findCollectionByNameOrId("teams"))
})
```

To change a collection later, load it in a new migration:

```js file=sb_migrations/1766500200_add_priority.js
migrate((app) => {
  const tasks = app.findCollectionByNameOrId("tasks")
  tasks.fields.add(new NumberField({ name: "priority", onlyInt: true }))
  app.save(tasks)
}, (app) => {
  const tasks = app.findCollectionByNameOrId("tasks")
  tasks.fields.removeByName("priority")
  app.save(tasks)
})
```

## Reading and writing with the SDK

```js file=data.mjs
import PocketBase from "pocketbase"
import { EventSource } from "eventsource"
globalThis.EventSource = EventSource   // Node.js only, for realtime: browsers have it. npm install eventsource

const pb = new PocketBase("http://127.0.0.1:8090")
await pb.collection("users").create({ email: "bob@example.com", password: "correct horse", passwordConfirm: "correct horse" })
await pb.collection("users").authWithPassword("bob@example.com", "correct horse")

const team = await pb.collection("teams").create({ name: "Garden", members: [pb.authStore.record.id] })

// Realtime: the same rules decide who hears about which record.
let tell
const heard = new Promise((done) => (tell = done))
await pb.collection("tasks").subscribe("*", (e) => tell(`${e.action} ${e.record.title}`))

// Files go in with the other fields.
const task = await pb.collection("tasks").create({
  title: "Water the plants", team: team.id, status: "open",
  files: [new File(["Every second day"], "plan.txt", { type: "text/plain" })],
})
console.log(await heard)
await pb.collection("tasks").unsubscribe()

// A relation comes back as an id. expand brings the record itself, when the reader may see it.
const full = await pb.collection("tasks").getOne(task.id, { expand: "team" })
console.log(full.expand.team.name)

// A protected file needs a short-lived token. Without `protected`, anyone who has the address can open the file.
const token = await pb.files.getToken()
const file = await fetch(pb.files.getURL(full, full.files[0], { token }))
console.log(await file.text())

// "+" and "-" change a value without reading it first: files, relations, selects and numbers.
await pb.collection("tasks").update(task.id, { "priority+": 2, "files-": full.files[0] })
const after = await pb.collection("tasks").getFirstListItem(pb.filter("title ~ {:word}", { word: "plants" }))
console.log(after.priority, after.files.length)

pb.authStore.clear()   // only for a script: the SDK keeps it running to refresh the sign-in in time
```

- `getFullList()` loads everything: use `getList(page, perPage)` for data that grows.
- The SDK cancels an older call of the same kind when a new one starts (`ClientResponseError` with status 0). Pass `requestKey: null` to calls that run side by side.
- Leave out what a page doesn't need: `fields: "id,title"`.
- Realtime tells only what happens while it is connected. The SDK connects again after a lost connection and, since 0.30, after every sign-in and refresh: load the list again in `pb.realtime.subscribe("PB_CONNECT", reload)`, which runs each time it is connected.

## Sign-in

- `authWithPassword`, `authWithOAuth2({ provider: "google" })`, one-time passwords (`requestOTP`, `authWithOTP`) and two-step sign-in are switched on per auth collection: `users.oauth2`, `users.otp`, `users.mfa`.
- OAuth2 providers, confirmation emails and password resets need settings first: the provider's client id and secret, and SMTP (admin UI, Settings).
- Users can sign up because `users.createRule` is `""`. Set it to `null` when only you add accounts.
- `pb.authStore.onChange(...)` tells the app about sign-in and sign-out. `await pb.collection("users").authRefresh()` at start checks a stored token.
- A new password or email ends every sign-in of that user. The answer to the update then has `tokenKeyChanged: true`, and the SDK (0.30 or newer) clears `pb.authStore`: sign in again with the new password.
- The SDK (0.30 or newer) refreshes a sign-in by itself shortly before its token ends; `pb.autoAuthRefresh(false)` turns that off.
- When the page that starts `authWithOAuth2` is on another site than the server (`localhost` and `127.0.0.1` are two sites), the provider's window asks the user to confirm the sign-in at the end.
