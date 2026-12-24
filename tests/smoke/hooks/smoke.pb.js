// The JavaScript hooks part of the smoke tests: GET /smoke-js tries what depends on the OS, the CPU or the C library
// and answers 200 with "ok" for each part, or 500 with what went wrong. PocketBase gives the same answers.
// Used by tools/release/smoke-binary.mjs (every release binary) and by the matrix's distro jobs. routerAdd runs at load
// on the main thread, the handler on a request thread, so an engine that can't run on one of them shows too.
routerAdd("GET", "/smoke-js", (e) => {
  const results = {}
  const check = (name, fn) => {
    try { results[name] = fn() === true ? "ok" : "wrong result" } catch (err) { results[name] = String(err) }
  }
  check("engine", () => [1, 2, 3].map((x) => x * 2).reduce((a, b) => a + b, 0) === 12 && "ab".repeat(3) === "ababab")
  check("recursion", () => {
    const down = (n) => (n === 0 ? 0 : 1 + down(n - 1))
    return down(1000) === 1000
  })
  check("database", () => {
    const row = new DynamicModel({ n: 0 })
    $app.db().newQuery("SELECT 40 + 2 AS n").one(row)
    return row.n === 42 && $app.countRecords("_superusers") === 1
  })
  check("files", () => {
    const top = $filepath.join($app.dataDir(), "smoke-js"), dir = $filepath.join(top, "a", "b"), file = $filepath.join(dir, "c.txt")
    $os.mkdirAll(dir, 0o755)
    $os.writeFile(file, "smoke नमस्ते", 0o644)
    const text = toString($os.readFile(file)), names = $os.readDir(dir).map((x) => x.name()).join()
    $os.removeAll(top)
    let gone = false
    try { $os.stat(top) } catch (_) { gone = true }
    return text === "smoke नमस्ते" && names === "c.txt" && gone
  })
  check("process", () => toString($os.cmd($os.args[0], "--version").output()).includes(" version "))
  check("http", () => $http.send({ url: "http://" + e.request.host + "/api/health" }).json.code === 200)
  check("crypto", () => {
    const key = "k".repeat(32)
    return $security.decrypt($security.encrypt("smoke", key), key) === "smoke" && $security.sha256("abc").startsWith("ba7816bf")
  })
  check("template", () => $template.loadString("<p>{{.name}}</p>").render({ name: "<b>" }) === "<p>&lt;b&gt;</p>")
  return e.json(Object.values(results).every((x) => x === "ok") ? 200 : 500, results)
})
