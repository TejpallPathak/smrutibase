// Hooks for tests/bench/bench.cs (--hooks=tests/bench/hooks): the same file on PocketBase and SmrutiBase.
// Four JS routes, and one no-op hook on viewing a user record (the "view own user record" scenario).
routerAdd("GET", "/bench/js/string", (e) => e.string(200, "ok"))
routerAdd("GET", "/bench/js/json", (e) => e.json(200, { ok: true, n: 42, list: [1, 2, 3], name: "bench" }))
// The record API: read one record and answer it; find, change and save one (no rules: $app works as a superuser).
routerAdd("GET", "/bench/js/find/{id}", (e) => e.json(200, $app.findRecordById("posts", e.request.pathValue("id"))))
routerAdd("POST", "/bench/js/save/{id}/{n}", (e) => {
  const record = $app.findRecordById("notes", e.request.pathValue("id"))
  record.set("priority", parseInt(e.request.pathValue("n")))
  $app.save(record)
  return e.json(200, { priority: record.get("priority") })
})
onRecordViewRequest((e) => e.next(), "users")
