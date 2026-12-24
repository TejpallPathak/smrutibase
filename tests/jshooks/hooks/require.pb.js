// require() in handlers, as PocketBase's docs recommend: from the hooks folder (`${__hooks}/...`), relative to the
// working directory (a handler's own script is "pb.js" there), JSON files, folders with package.json or index.js,
// node_modules, cycles, the core modules, and the errors.
routerAdd("GET", "/js/require", (e) => {
  const lib = require(`${__hooks}/lib/util.js`)
  const util = require("util")
  return e.json(200, {
    greet: lib.greet("x"),
    viaPkg: lib.fromNodeModules(),
    cycle: lib.cycle(),
    data: require(`${__hooks}/lib/data.json`),
    pkgdir: require(`${__hooks}/lib/pkgdir`).name,
    withindex: require(`${__hooks}/lib/withindex`).name,
    format: util.format("%s=%d", "a", 1),
    nodePrefix: require("node:util") === util,
    cached: require(`${__hooks}/lib/util.js`) === lib,
    filename: lib.filename.replaceAll("\\", "/").split("/tests/jshooks/")[1],
    dirname: lib.dirname.replaceAll("\\", "/").split("/tests/jshooks/")[1],
    consoleModule: require("console") === console,
  })
})
routerAdd("GET", "/js/require-relative", (e) => e.string(200, require("./tests/jshooks/hooks/lib/util.js").greet("relative")))
routerAdd("GET", "/js/require-missing", () => require(`${__hooks}/lib/missing.js`))
routerAdd("GET", "/js/require-builtin-missing", () => require("node:fs"))
routerAdd("GET", "/js/require-module-missing", () => require("not-a-module"))
routerAdd("GET", "/js/require-bad-json", () => require(`${__hooks}/lib/bad.json`))
routerAdd("GET", "/js/require-throws", () => require(`${__hooks}/lib/throws.js`))
routerAdd("GET", "/js/require-syntax", () => require(`${__hooks}/lib/syntax.js`))
// The same errors as JavaScript sees them: a module that doesn't compile is a GoError (goja_nodejs's compiler error
// isn't a JavaScript exception), the others are the module's own errors.
routerAdd("GET", "/js/require-caught", (e) => {
  for (const name of ["syntax.js", "bad.json", "throws.js", "missing.js"]) {
    try { require(`${__hooks}/lib/${name}`) } catch (err) { console.log(name, err.name, err instanceof Error, String(err)) }
  }
  return e.string(200, "ok")
})
console.log("require file loaded")
