// The JavaScript hooks suite (tests/jshooks/jshooks.mjs): PocketBase and SmrutiBase both load this folder with
// --hooksDir and answer the same requests. Only what B9 phase 2 step 2 binds is used here: routes and middlewares,
// the request event's answers and store, the error classes, $apis' middlewares, hooks with tags, cron jobs, require,
// console, process.env and sleep. The record API, e.request and e.auth come with step 3.

// ---- what the loader VM has ----
console.log("load:", typeof $app, typeof __hooks, __hooks.replaceAll("\\", "/").endsWith("/tests/jshooks/hooks"),
  typeof require, typeof sleep, typeof routerAdd, typeof cronAdd, typeof onBootstrap, typeof onServe)

// A handler can't see this: handlers run in other VMs, from their own source text.
const fileLevel = "only in the loader"

// ---- answers ----
routerAdd("GET", "/js/json", (e) => e.json(200, {
  b: "x", a: 1, c: [1, 2.5, null, true, "s"], d: { z: 1, y: "w" }, f: undefined, g: null,
  big: 12345678901234567890, frac: 0.1 + 0.2, neg: -7, exp: 1e21, small: 1e-7, uni: "é<>&",
}))
// A value JSON can't hold fails after the status is written. PocketBase's
// streaming encoder may already have sent part of the JSON by then: it flushes
// when its pooled buffer is 3/4 full, so how much depends on earlier answers.
// These cases fail within the first 8 bytes, which no buffer size flushes.
routerAdd("GET", "/js/json-nan", (e) => e.json(200, { x: NaN }))
routerAdd("GET", "/js/json-inf", (e) => e.json(201, { a: [-Infinity] }))
routerAdd("GET", "/js/json-top-nan", (e) => e.json(200, NaN))
routerAdd("GET", "/js/json-slash", (e) => e.json(200, { "a/b~c": Infinity }))
routerAdd("GET", "/js/json-func", (e) => e.json(200, { f: () => 1 }))
routerAdd("GET", "/js/json-date", (e) => e.json(200, { d: new Date(0), invalid: new Date(NaN) }))
routerAdd("GET", "/js/json-undefined", (e) => e.json(200, undefined))
routerAdd("GET", "/js/json-bigint", (e) => e.json(200, { n: 10n }))
routerAdd("GET", "/js/json-status", (e) => e.json(418, [1, "two"]))
routerAdd("GET", "/js/json-fields", (e) => e.json(200, { a: 1, b: { c: 2, d: 3 } }))
routerAdd("get", "/js/lower", (e) => e.string(200, "lowercase method"))
routerAdd("GET", "/js/string", (e) => e.string(201, "héllo <b>"))
routerAdd("GET", "/js/html", (e) => e.html(200, "<p>hi</p>"))
routerAdd("GET", "/js/blob", (e) => e.blob(200, "application/octet-stream", [104, 105, 33]))
routerAdd("GET", "/js/blob-string", (e) => e.blob(200, "text/plain", "from a string"))
routerAdd("GET", "/js/blob-typed", (e) => e.blob(200, "text/plain", new Uint8Array([111, 107])))
routerAdd("GET", "/js/blob-buffer", (e) => e.blob(200, "text/plain", new Uint8Array([98, 117, 102]).buffer))
routerAdd("GET", "/js/blob-big", (e) => e.blob(200, "text/plain", [104, 361, -1]))
routerAdd("GET", "/js/nocontent", (e) => e.noContent(204))
routerAdd("GET", "/js/redirect", (e) => e.redirect(307, "/js/string"))
routerAdd("GET", "/js/nothing", (e) => {})
routerAdd("GET", "/js/string-handler", "(e) => e.string(200, 'from a string')")
routerAdd("GET", "/js/written", (e) => {
  const before = e.written()
  e.string(202, "x")
  return e.json(200, { before, after: e.written(), status: e.status() })
})
routerAdd("GET", "/js/ip", (e) => e.json(200, { real: e.realIP(), remote: e.remoteIP(), tls: e.isTLS(), su: e.hasSuperuserAuth() }))
routerAdd("POST", "/js/store", (e) => {
  $app.store().set("k", { n: 1, list: [1, "a"] })
  return e.json(200, { has: $app.store().has("k"), v: $app.store().get("k"), missing: $app.store().get("nope"), boot: $app.store().get("bootstrapped") })
})
routerAdd("GET", "/js/app", (e) => e.json(200, { same: e.app.dataDir() === $app.dataDir(), boot: $app.isBootstrapped(), dev: $app.isDev() }))
routerAdd("GET", "/js/getall", (e) => {
  e.setAll({ x: 1, y: "two" })
  e.set("z", [true])
  return e.json(200, e.getAll())
})

// ---- errors ----
routerAdd("GET", "/js/err/bad", () => { throw new BadRequestError("bad input", { title: new ValidationError("too_short", "too short") }) })
routerAdd("GET", "/js/err/notfound", () => { throw new NotFoundError() })
routerAdd("GET", "/js/err/forbidden", () => { throw new ForbiddenError("nope ") })
routerAdd("GET", "/js/err/unauthorized", () => { throw new UnauthorizedError() })
routerAdd("GET", "/js/err/toomany", () => { throw new TooManyRequestsError("slow down") })
routerAdd("GET", "/js/err/internal", () => { throw new InternalServerError("") })
routerAdd("GET", "/js/err/api", () => { throw new ApiError(418, "teapot", { a: "b", n: { c: new ValidationError("x", "y") } }) })
routerAdd("GET", "/js/err/api-empty", () => { throw new ApiError(409) })
routerAdd("GET", "/js/err/plain", () => { throw new Error("plain error") })
routerAdd("GET", "/js/err/string", () => { throw "a string" })
routerAdd("GET", "/js/err/returned", () => new BadRequestError("returned, not thrown"))
routerAdd("GET", "/js/err/helper", (e) => e.notFoundError("via the event", null))
routerAdd("GET", "/js/err/helper-thrown", (e) => { throw e.error(422, "custom status", { f: new ValidationError("c", "m") }) })
routerAdd("GET", "/js/err/props", (e) => {
  const err = new BadRequestError("props", { f: new ValidationError("c", "m"), g: "plain" })
  const v = new ValidationError("code_x", "message x")
  return e.json(200, {
    status: err.status, message: err.message, data: err.data, error: err.error(), isError: err instanceof Error,
    isApiError: err instanceof BadRequestError, vcode: v.code(), vmessage: v.message(), verror: v.error(),
  })
})
routerAdd("GET", "/js/err/caught", (e) => {
  try {
    throw new NotFoundError("caught")
  } catch (err) {
    return e.json(200, { status: err.status, message: err.message })
  }
})
routerAdd("GET", "/js/err/isolated", () => fileLevel)
routerAdd("GET", "/js/err/after-write", (e) => {
  e.string(200, "written first")
  throw new BadRequestError("after the answer")
})
routerAdd("GET", "/js/err/type", (e) => e.json(200, null.x))

// ---- middlewares ----
routerUse((e) => {
  e.set("trace", (e.get("trace") ?? "") + "U")
  return e.next()
})
routerUse(new Middleware((e) => {
  e.set("trace", (e.get("trace") ?? "") + "E")
  return e.next()
}, -5, "early"))
routerUse(new Middleware("(e) => { e.set('trace', (e.get('trace') ?? '') + 'L'); return e.next() }", 3))
routerAdd("GET", "/js/mw", (e) => e.json(200, { trace: e.get("trace") }), (e) => {
  e.set("trace", e.get("trace") + "R")
  return e.next()
})
routerAdd("GET", "/js/mw-stop", (e) => e.string(200, "not reached"), (e) => e.json(202, { stopped: true }))
routerAdd("GET", "/js/mw-throw", (e) => e.string(200, "not reached"), () => { throw new ForbiddenError("stopped by a middleware") })

// ---- $apis ----
routerAdd("GET", "/js/auth", (e) => e.json(200, { ok: true, su: e.hasSuperuserAuth() }), $apis.requireAuth())
routerAdd("GET", "/js/auth-users", (e) => e.json(200, { ok: true }), $apis.requireAuth("users"))
routerAdd("GET", "/js/superuser", (e) => e.json(200, { ok: true }), $apis.requireSuperuserAuth())
routerAdd("GET", "/js/guest", (e) => e.json(200, { ok: true }), $apis.requireGuestOnly())
routerAdd("POST", "/js/limit", (e) => e.json(200, { ok: true }), $apis.bodyLimit(5))
routerAdd("GET", "/js/skiplog", (e) => e.string(200, "not logged"), $apis.skipSuccessActivityLog())

// ---- hooks ----
onBootstrap((e) => {
  console.log("bootstrap before next:", e.app.isBootstrapped())
  e.next()
  console.log("bootstrap after next:", e.app.isBootstrapped())
  $app.store().set("bootstrapped", true)
})
onRecordCreateRequest(() => { throw new BadRequestError("blocked by a hook") }, "jsblocked")
onRecordViewRequest((e) => e.json(200, { intercepted: true }), "jsposts")
onRecordsListRequest((e) => {
  e.set("trace", e.get("trace") + "H")
  return e.next()
})
onRecordsListRequest((e) => e.json(200, { listIntercepted: e.get("trace") }), "jsposts", "jsother")
onRecordDeleteRequest(async (e) => { throw new BadRequestError("async hook") }, "jsposts")

// ---- promises ----
routerAdd("GET", "/js/async", async (e) => e.json(200, { async: true }))
routerAdd("GET", "/js/async-error", async () => { throw new BadRequestError("async error") })

// ---- cron ----
// a time that doesn't come during a run: at each half hour, it once ran by itself and its line landed in another step
cronAdd("js_job", "*/30 5 1 1 *", () => { console.log("js_job ran") })
cronAdd("js_removed", "0 0 1 1 *", () => {})
cronRemove("js_removed")
routerAdd("POST", "/js/cron-add", (e) => {
  cronAdd("js_dyn", "@daily", () => { console.log("js_dyn ran") })
  return e.json(200, { ok: true })
})
routerAdd("POST", "/js/cron-remove", (e) => {
  cronRemove("js_dyn")
  return e.noContent(204)
})
routerAdd("POST", "/js/cron-bad", (e) => {
  cronAdd("js_bad", "not a cron", () => {})
  return e.noContent(204)
})

// ---- the rest ----
routerAdd("GET", "/js/env", (e) => e.json(200, { v: process.env.JSHOOKS_VAR ?? null, missing: process.env.JSHOOKS_NOT_SET ?? null }))
routerAdd("GET", "/js/sleep", (e) => {
  sleep(30)
  return e.string(200, "slept")
})
routerAdd("GET", "/js/slow", (e) => {
  sleep(300)
  return e.string(200, "slow")
})
routerAdd("GET", "/js/console", (e) => {
  console.log("%s is %d years and %j", "Bob", 42.5, { a: [1] }, "extra", 7)
  console.info("100%", "done")
  console.debug("%% literal %x %", 5)
  console.warn("warn", { a: 1 }, [1, 2], null, undefined, true)
  console.error("error %s")
  console.log()
  console.log("%d %d", "12abc", 3.9)
  return e.noContent(204)
})
