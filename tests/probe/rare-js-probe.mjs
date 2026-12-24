// The rare members of PocketBase's JavaScript API (B9): cobra's Command and pflag's FlagSet and Flag beyond the common ones
// (completions, templates, flag groups, every flag type), hooks on queries and their log functions, column types,
// trigger() of a hook, the router of onServe, hooks on a file system and a mail client, a field's intercept, XML bodies,
// multipart readers, the slog handler, scan() and unmarshalJSON() of the value types, the OAuth2 provider client; and
// what a script changes in place: lists (collection.indexes.push(...)), the app store's objects, errors that keep their
// class, JSON.stringify of the settings' sections.
// One line per value; run it with pb and sb and diff the two outputs. Name groups to run only those:
//
//   node tests/probe/rare-js-probe.mjs pb|sb [group,group]
//
// A Go panic ends a request, so the cases that panic have a group each ("p-..." and others that answer 500).
//
// Left out: Object.keys of host objects (keys-js-probe.mjs); and, as known differences, === between two objects for one Go value
// (B31), a nil Go slice's JSON (null, where SmrutiBase gives []), and what SmrutiBase refuses with "not supported yet": the IP
// and text flags, the provider's client(), the response's hijack(), the router's buildMux(), transactions on
// $app.db().unwrap(), trigger() of a request event a script made.
//
// Masked: script positions, ports, tokens, the program's name, the temporary folder.
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const only = process.argv[3]?.split(',');

// ---- the hooks file ----
// t(label, fn) writes one line: the value fn returns, or what it throws. A Go map's keys come in a random order, so
// ts sorts them.
const helpers = String.raw`
  const show = (v, sorted) => {
    if (v === undefined) return "undefined"
    if (v === null) return "null"
    if (typeof v === "string") return JSON.stringify(v)
    if (typeof v === "number" || typeof v === "boolean") return String(v)
    if (typeof v === "function") return "function/" + v.length
    const sort = (k, x) => x && typeof x === "object" && !Array.isArray(x) ? Object.fromEntries(Object.entries(x).sort()) : x
    try { return typeof v + " " + JSON.stringify(sorted ? JSON.parse(JSON.stringify(v)) : v, sorted ? sort : undefined) } catch (err) { return typeof v + " (json: " + err + ")" }
  }
`;
const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  ${helpers}
  const out = []
  const keep = () => $app.store().set("partial", out.join("\n"))
  const line = (label, fn, sorted) => { let text; try { text = show(fn(), sorted) } catch (err) { text = "throws " + String(err) } out.push(label + ": " + text); keep() }
  const t = (label, fn) => line(label, fn, false), ts = (label, fn) => line(label, fn, true)
  keep()
  try { new Function("t", "ts", "show", "e", "out", e.requestInfo().body.code)(t, ts, show, e, out) } catch (err) { out.push("case failed: " + String(err)) }
  return e.json(200, { out })
}, $apis.requireSuperuserAuth())
routerAdd("GET", "/partial", (e) => e.string(200, String($app.store().get("partial"))))
routerAdd("GET", "/clients", (e) => {
  const c = Object.values($app.subscriptionsBroker().clients())[0]
  return e.string(200, [typeof c.channel, c.channel.length, JSON.stringify(c.channel()), String(c.channel())].join(" "))
})
onRecordAuthWithOAuth2Request((e) => {
  ${helpers}
  const t = (label, fn) => { let text; try { text = show(fn()) } catch (err) { text = "throws " + String(err) } console.log("| " + label + ": " + text) }
  const p = e.providerClient
  t("typeof", () => typeof p); t("json", () => p)
  for (const n of ["logo", "order", "context", "pkce", "displayName", "scopes", "clientId", "clientSecret", "redirectURL", "authURL", "tokenURL", "userInfoURL", "extra", "client", "buildAuthURL", "fetchToken", "fetchRawUserInfo", "fetchAuthUser"]) t(n + " type", () => typeof p[n] + "/" + (p[n] || "").length)
  for (const n of ["order", "pkce", "displayName", "scopes", "clientId", "clientSecret", "redirectURL", "authURL", "tokenURL", "userInfoURL", "extra"]) t(n, () => p[n]())
  t("logo", () => p.logo().slice(0, 20))
  t("buildAuthURL", () => p.buildAuthURL("st")); t("buildAuthURL none", () => p.buildAuthURL())
  t("buildAuthURL option", () => p.buildAuthURL("st", {}))
  t("fetchToken bad", () => p.fetchToken("bad"))
  t("token", () => { const k = p.fetchToken("tok-2"); globalThis.__k = k; return [typeof k, k.accessToken, k.tokenType, k.refreshToken, typeof k.expiry, k.expiresIn, k.valid(), k.type(), typeof k.withExtra, k.extra("custom"), k.extra("none")] })
  t("token json", () => { const j = JSON.parse(JSON.stringify(p.fetchToken("tok-2"))); j.expiry = typeof j.expiry; return j })
  t("raw", () => { const r = p.fetchRawUserInfo(p.fetchToken("tok-2")); return [Array.isArray(r), toString(r)] })
  t("user", () => { const u = p.fetchAuthUser(p.fetchToken("tok-2")); return [u.id, u.name, u.email, u.username, Object.keys(u.rawUser).sort().join(" "), u.avatarUrl] })
  t("raw null", () => p.fetchRawUserInfo(null))
  t("setters", () => { p.setDisplayName("Shown"); p.setScopes(["a", "b"]); p.setClientId("cid"); p.setClientSecret("sec"); p.setRedirectURL("http://r.example.test"); p.setPKCE(false); p.setExtra({ x: 1 }); return [p.displayName(), p.scopes(), p.clientId(), p.clientSecret(), p.redirectURL(), p.pkce(), p.extra(), p.buildAuthURL("z")] })
  t("setURLs", () => { p.setAuthURL("http://a.example.test/auth?x=1"); p.setTokenURL("http://t.example.test"); p.setUserInfoURL("http://u.example.test"); return [p.authURL(), p.tokenURL(), p.userInfoURL(), p.buildAuthURL("z")] })
  t("setContext", () => { p.setContext(new Context(null, "k", "v")); return p.context().value("k") })
  t("set providerClient null", () => { e.providerClient = null; return e.providerClient })
  return e.next()
})

// what some cases need bound before the server starts
onRecordCreate((e) => { $app.store().set("seen", String($app.store().get("seen")) + "|hook " + e.record.getString("name")); return e.next() }, "users")
$app.onServe().bindFunc((e) => {
  const r = e.router
  $app.store().set("router", ["", ""])
  const route = r.get("/x/get/{id}", (e) => e.string(200, "got " + e.request.pathValue("id")))
  $app.store().set("route", [typeof route, ""])
  route.bindFunc((e) => { e.response.header().set("x-mid", "1"); return e.next() })
  r.route("PUT", "/x/put", (e) => e.string(200, "put"))
  r.search("/x/search", (e) => e.string(200, "search"))
  const g = r.group("/g")
  $app.store().set("group", [""])
  g.bindFunc((e) => { e.response.header().set("x-group", "1"); return e.next() })
  g.get("/one", (e) => e.string(200, "one"))
  const s = g.group("/sub"); s.post("/two", (e) => e.string(200, "two")).unbind("nothing")
  g.get("/admin", (e) => e.string(200, "admin")).bind($apis.requireSuperuserAuth())
  $app.store().set("routes2", [r.hasRoute ? r.hasRoute("GET", "/x/any") : "none", typeof r.buildMux])
  return e.next()
})
onRecordCreate((e) => {
  const mark = $app.store().get("trig") || ""
  if (mark === "go") {
    $app.store().set("trig", "inner")
    try {
      const r = $app.onRecordCreate("users").trigger(e, (e2) => { $app.store().set("trigres", "oneoff " + typeof e2.record + " " + e2.type); return null })
      $app.store().set("trigret", String(r))
    } catch (err) { $app.store().set("trigret", "throws " + err) }
    return e.next()
  }
  if (mark === "inner") { $app.store().set("trigres2", "handler ran again"); return e.next() }
  return e.next()
}, "users")
onRecordViewRequest((e) => {
  const m = $app.store().get("trigv") || ""
  if (m === "go") {
    $app.store().set("trigv", "done")
    try { const r = $app.onRecordViewRequest("users").trigger(e, (x) => { $app.store().set("trigvres", x.record.id.length); return x.next() }); $app.store().set("trigvret", String(r)) } catch (err) { $app.store().set("trigvret", "throws " + err) }
  }
  return e.next()
}, "users")
routerAdd("POST", "/xml", (e) => { const m = new DynamicModel({ name: "", n: 0, ok: false }); try { e.bindBody(m); return e.json(200, m) } catch (err) { return e.string(400, String(err)) } })
routerAdd("POST", "/xmlobj", (e) => { const m = {}; try { e.bindBody(m); return e.json(200, m) } catch (err) { return e.string(400, String(err)) } })
routerAdd("POST", "/multi", (e) => { const out = []; try { const r = e.request.multipartReader(); out.push(""); for (let i = 0; i < 5; i++) { let p; try { p = r.nextPart() } catch (err) { out.push("end " + err); break } out.push(["", p.formName(), p.fileName(), toString(p).slice(0, 20), JSON.stringify(p.header)]) } } catch (err) { out.push("throws " + err) } return e.json(200, { out }) })
routerAdd("POST", "/bx", (e) => {
  const m = new DynamicModel({ name: "", n: 0, f: 1.5, ok: false, list: [], obj: {}, UserId: "", snake_case: "" })
  try { e.bindBody(m); return e.string(200, JSON.stringify({ m, again: toString(e.request.body).length })) } catch (err) { return e.string(400, JSON.stringify({ err: String(err), m })) }
})
`;

// ---- the cases ----
const cases = String.raw`
### lengths
const c = new Command({ use: "x" })
t("command lengths", () => Object.keys(c).filter((k) => typeof c[k] === "function").map((k) => k + "/" + c[k].length).join(" "))
t("command fields", () => Object.keys(c).filter((k) => typeof c[k] !== "function").map((k) => k + "=" + show(c[k])).join(" "))
const f = c.flags()
t("flagset lengths", () => Object.keys(f).filter((k) => typeof f[k] === "function").map((k) => k + "/" + f[k].length).join(" "))
t("flagset fields", () => Object.keys(f).filter((k) => typeof f[k] !== "function").map((k) => k + "=" + show(f[k])).join(" "))
### pointers
const c = new Command({ use: "x", run: (cmd, args) => {} })
let p
t("string()", () => { p = c.flags().string("a", "b", "c"); return [typeof p, String(p), p + "!", JSON.stringify(p), Object.keys(p)] })
t("parse", () => { c.parseFlags(["--a=zz", "rest"]); return [String(p), c.flags().args(), c.flags().getString("a")] })
let n
t("int()", () => { n = c.flags().int("n", 5, "c"); return [typeof n, n + 1, n == 5, JSON.stringify(n)] })
t("bool()", () => { const n = c.flags().bool("b", true, "c"); return [typeof n, !!n, n == true, JSON.stringify(n)] })
t("slice()", () => { const n = c.flags().stringSlice("s", ["q"], "c"); return [typeof n, Array.isArray(n), n.length, n] })
### output
const c = new Command({ use: "x", short: "short", run: (cmd, args) => { cmd.println("ran", args, 1, 2.5, null, {a:1}); cmd.print("a", "b", 1, 2, "c"); cmd.printf("%s-%d-%v\n", "x", 5, [1,2]); cmd.printErrln("err") } })
t("setArgs", () => c.setArgs(["one", "two"]))
t("execute", () => c.execute())
t("outOrStdout", () => { const o = c.outOrStdout(); return [typeof o, Object.keys(o).join(" ")] })
t("setOut bad", () => c.setOut("x"))
t("setOut object", () => c.setOut({ write: (b) => 1 }))
t("setOut null", () => { c.setOut(null); return Object.keys(c.outOrStdout()).length })
### resp
const c = new Command({ use: "x [a]", short: "short text", run: (cmd, args) => { cmd.println("ran", args) } })
c.addCommand(new Command({ use: "sub", short: "a sub", run: () => {} }))
c.setOut(e.response); c.setErr(e.response)
c.setArgs(["--help"])
c.execute()
c.setArgs(["nope"]); try { c.execute() } catch (err) { e.response.write("THROWN " + String(err) + "\n") }
c.setArgs(["sub", "--bad"]); try { c.execute() } catch (err) { e.response.write("THROWN " + String(err) + "\n") }
c.setArgs(["help", "sub"]); c.execute()
c.setArgs(["completion", "--help"]); c.execute()
c.setArgs(["__complete", ""]); c.execute()
### funcs
const c = new Command({ use: "x", run: (cmd, args) => { } })
t("helpFunc", () => [typeof c.helpFunc(), c.helpFunc().length, c.helpFunc().name])
t("usageFunc", () => [typeof c.usageFunc(), c.usageFunc().length])
t("flagErrorFunc", () => [typeof c.flagErrorFunc(), String(c.flagErrorFunc()(c, new BadRequestError("q")))])
t("setUsageFunc", () => { c.setUsageFunc((cmd) => { cmd.print("my usage") }); return [c.usageString(), c.usage()] })
t("setFlagErrorFunc", () => { c.setHelpFunc(null); c.setFlagErrorFunc((cmd, err) => { return new BadRequestError("flag: " + err) }); c.setArgs(["--zz"]); try { c.execute() } catch (err) { return String(err) } })
t("run field", () => [typeof c.run, c.run.name, c.run.length])
t("run field call", () => { const d = new Command({ use: "x", run: (cmd, args) => { cmd.print("ran " + args.length) } }); d.run(d, ["a"]); return d.run === d.run })
### templates
const c = new Command({ use: "x", short: "s", version: "1.2", run: (cmd, args) => { } })
t("usageTemplate", () => c.usageTemplate())
t("helpTemplate", () => c.helpTemplate())
t("versionTemplate", () => c.versionTemplate())
t("setUsageTemplate", () => { c.setUsageTemplate("U {{.Name}} {{.UseLine}} {{rpad .Name 5}}| {{gt 3 2}} {{eq .Short \"s\"}} {{trim \" a \"}}\n"); return [c.usageTemplate(), c.usageString()] })
t("same as default", () => { const d = new Command({ use: "x", short: "s", version: "1.2", aliases: ["y"], example: "ex", run: (cmd, args) => { } }); d.addCommand(new Command({use:"b", short: "bs", run: () => {}}), new Command({use:"topic", short: "ts"})); d.flags().string("q", "d", "usage"); d.initDefaultHelpFlag(); d.initDefaultVersionFlag(); const a = d.usageString(); d.setUsageTemplate(d.usageTemplate()); const b = d.usageString(); return [a === b, a] })
t("setHelpTemplate", () => { c.setHelpTemplate("H {{.Short}}"); c.setOut(e.response); c.help(); c.setOut(null); return c.helpTemplate() })
t("setVersionTemplate", () => { c.setVersionTemplate("V {{.Version}} {{.DisplayName}}"); c.setOut(e.response); c.setArgs(["--version"]); c.execute(); c.setOut(null); return c.versionTemplate() })
t("bad template", () => { c.setUsageTemplate("{{.Nope}}"); c.setErr(e.response); return c.usage() })
### badparse
const c = new Command({ use: "x", short: "s", version: "1.2", run: (cmd, args) => { } })
t("template parse error", () => { c.setUsageTemplate("{{"); return c.usage() })
### badus
const c = new Command({ use: "x", short: "s", version: "1.2", run: (cmd, args) => { } })
### find
const c = new Command({ use: "x", run: (cmd, args) => { } })
const s = new Command({ use: "sub", aliases: ["su"], suggestFor: ["other"], groupID: "g", run: () => {} })
c.addGroup({ id: "g", title: "Group:" })
c.addCommand(s)
t("find none", () => c.find(["nope"]))
t("groups", () => c.groups())
t("groups json", () => [Object.keys(c.groups()[0]), c.containsGroup("g"), c.containsGroup("q"), c.allChildCommandsHaveGroup()])
t("suggestionsFor", () => [c.suggestionsFor("su"), c.suggestionsFor("OTHER"), c.suggestionsFor("zzzzz")])
t("paddings", () => [s.usagePadding(), s.commandPathPadding(), s.namePadding()])
t("nameAndAliases", () => [s.nameAndAliases(), s.displayName(), s.hasExample(), s.isAdditionalHelpTopicCommand(), c.hasHelpSubCommands()])
t("addCommand self", () => c.addCommand(c))
t("group undefined", () => { const c = new Command({ use: "x" }); c.addCommand(new Command({ use: "y", groupID: "gg", run: () => {} })); c.setArgs([]); c.execute() })
t("context", () => { const c = new Command({ use: "x", run: (cmd) => { cmd.print(cmd.context().value("k")) } }); const a = c.context(); c.setContext(new Context(null, "k", "v")); const b = c.context().value("k"); c.setArgs([]); c.executeContext(new Context(null, "k", "w")); return [a, b, c.context().value("k"), c.executeContextC(new Context(null, "k", "z")) === c] })
t("argsLenAtDash", () => { const c = new Command({ use: "x", run: (cmd, args) => { cmd.print(cmd.argsLenAtDash(), args.length) } }); c.setArgs(["a", "--", "b"]); c.execute(); return c.argsLenAtDash() })
t("errPrefix", () => { const c = new Command({ use: "x", silenceUsage: true, run: () => {} }); const a = c.errPrefix(); c.setErrPrefix("Oops:"); c.setErr(e.response); c.setArgs(["--q"]); try { c.execute() } catch (err) {} return [a, c.errPrefix()] })
### flagtypes
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
const ks = { float64: 1.5, float32: 2.5, int64: 5, int32: 6, int16: 7, int8: 8, uint: 9, uint8: 10, uint16: 11, uint32: 12, uint64: 13, duration: 1500000000 }
for (const k in ks) t(k, () => { const p = f[k]("f" + k, ks[k], "u " + k); const g = "get" + k[0].toUpperCase() + k.slice(1); return [typeof p, String(p), JSON.stringify(p), f[g]("f" + k), typeof f[g]("f" + k), f.lookup("f" + k).value.type(), f.lookup("f" + k).value.string(), f.lookup("f" + k).defValue] })
t("count", () => { const p = f.countP("verbose", "v", "more"); f.parse(["-vvv"]); return [String(p), f.getCount("verbose"), f.lookup("verbose").noOptDefVal] })
const sl = { stringSlice: ["a", "b,c"], stringArray: ["a", "b,c"], intSlice: [1, 2], int32Slice: [1, 2], int64Slice: [1, 2], uintSlice: [1, 2], float32Slice: [1.5, 2], float64Slice: [1.5, 2], boolSlice: [true, false], durationSlice: [1000000000, 5] }
for (const k in sl) t(k, () => { const p = f[k]("s" + k, sl[k], "u " + k); const g = "get" + k[0].toUpperCase() + k.slice(1); const v = f[g]("s" + k); return [Array.isArray(p), p, Array.isArray(v), v, f.lookup("s" + k).value.type(), f.lookup("s" + k).value.string(), Object.keys(f.lookup("s" + k).value).join(" ")] })
const ms = { stringToString: { a: "1", b: "2" }, stringToInt: { a: 1 }, stringToInt64: { a: 1 } }
for (const k in ms) ts(k, () => { const p = f[k]("m" + k, ms[k], "u " + k); const g = "get" + k[0].toUpperCase() + k.slice(1); const v = f[g]("m" + k); return [p, v, f.lookup("m" + k).value.type(), f.lookup("m" + k).value.string().length] })
t("bytesHex", () => { const p = f.bytesHex("hex", [1, 255], "u"); return [p, f.getBytesHex("hex"), f.lookup("hex").value.string(), f.lookup("hex").value.type()] })
t("bytesBase64", () => { const p = f.bytesBase64("b64", toBytes("hi"), "u"); return [p, f.getBytesBase64("b64"), f.lookup("b64").value.string(), f.lookup("b64").value.type()] })
t("time", () => { const p = f.time("tm", new DateTime("2024-01-02 03:04:05Z").time(), ["2006-01-02"], "u"); f.parse(["--tm=2025-05-06"]); return [String(p), f.getTime("tm").year(), f.lookup("tm").value.type(), f.lookup("tm").value.string()] })
t("usages", () => f.flagUsages())
t("wrapped", () => f.flagUsagesWrapped(60))
### complete
const c = new Command({ use: "x", validArgs: ["one\tthe one", "two"], run: (cmd, args) => { } })
c.setOut(e.response); c.setErr(e.response)
c.flags().string("name", "", "the name"); c.flags().string("file", "", "the file"); c.flags().string("dir", "", "")
c.markFlagFilename("file", "json"); c.markFlagDirname("dir")
c.registerFlagCompletionFunc("name", (cmd, args, toComplete) => [["ann\tA", "bob"], 4])
const run = (...a) => { e.response.write("## " + JSON.stringify(a) + "\n"); c.setArgs(["__complete", ...a]); try { c.execute() } catch (err) { e.response.write("THROWN " + err + "\n") } }
run(""); run("o"); run("--name", ""); run("--name=a"); run("--file", ""); run("--dir", ""); run("--"); run("--f"); run("-"); run("--zz", ""); run("one", ""); run("--name=x", "--")
### completefn
const c = new Command({ use: "x", validArgsFunction: (cmd, args, toComplete) => { return [[toComplete + "1", "z" + args.length], 2 | 32] }, run: (cmd, args) => { } })
c.setOut(e.response); c.setErr(e.response)
const run = (...a) => { e.response.write("## " + JSON.stringify(a) + "\n"); c.setArgs(["__complete", ...a]); try { c.execute() } catch (err) { e.response.write("THROWN " + err + "\n") } }
run(""); run("a", "b")
c.completionOptions.defaultShellCompDirective
c.validArgsFunction = null
run("a", "b")
### completefns
const c = new Command({ use: "x", run: (cmd, args) => { } })
c.flags().string("name", "", "")
t("register", () => c.registerFlagCompletionFunc("name", (cmd, args, toComplete) => [["ann"], 4]))
t("register twice", () => c.registerFlagCompletionFunc("name", (cmd, args, toComplete) => [["ann"], 4]))
t("register missing", () => c.registerFlagCompletionFunc("nope", (cmd, args, toComplete) => [["ann"], 4]))
t("get", () => { const r = c.getFlagCompletionFunc("name"); return [r.length, typeof r[0], r[1], r[0](c, [], "")] })
t("get missing", () => { const r = c.getFlagCompletionFunc("nope"); return [r.length, r[0], r[1]] })
t("completionOptions", () => { c.completionOptions.hiddenDefaultCmd = true; return [c.completionOptions, Object.keys(c.completionOptions)] })
t("completionOptions set", () => { c.completionOptions = { disableDefaultCmd: true }; return c.completionOptions })
t("setDefaultShellCompDirective", () => { c.completionOptions.setDefaultShellCompDirective(4); return c.completionOptions })
t("fParse", () => { c.fParseErrWhitelist.unknownFlags = true; c.silenceErrors = true; c.setArgs(["--what", "z", "a"]); c.execute(); return [c.fParseErrWhitelist, c.flags().args(), c.flags().parseErrorsAllowlist] })
t("fParse pass", () => { c.fParseErrWhitelist = { unknownFlagsHandling: 2 }; c.setArgs(["--what", "z", "-ab", "a"]); c.execute(); return [c.fParseErrWhitelist, c.flags().args()] })
### gen
const c = new Command({ use: "my-x", short: "X", validArgs: ["one", "two"], run: (cmd, args) => { } })
c.flags().stringP("name", "n", "", "the name"); c.persistentFlags().bool("all", false, "all"); c.markFlagRequired("name")
c.addCommand(new Command({ use: "sub:a", aliases: ["s"], short: "a sub", run: () => {} }))
for (const [m, ...a] of [["genBashCompletion"], ["genBashCompletionV2", true], ["genBashCompletionV2", false], ["genZshCompletion"], ["genZshCompletionNoDesc"], ["genFishCompletion", true], ["genFishCompletion", false], ["genPowerShellCompletion"], ["genPowerShellCompletionWithDesc"]]) {
  const file = __hooks + "/out.txt"
  t(m + a, () => { const f = $os.create ? $os.create(file) : null; if (!f) return "no create"; c[m](f, ...a); f.close(); const s = toString($os.readFile(file)); return [s.length, $security.sha256(s)] })
}
t("file", () => { c.genFishCompletionFile(__hooks + "/f.txt", true); return toString($os.readFile(__hooks + "/f.txt")).length })
t("file bad", () => c.genFishCompletionFile(__hooks + "/nope/f.txt", true))
t("os keys", () => Object.keys($os).join(" "))
### print
const c = new Command({ use: "x" })
c.setOut(e.response); c.setErr(e.response)
c.print("a", "b", 1, 2, "c", null, undefined, true, 1.5, [1, "a"], { b: 1, a: "x" }, "\n")
c.println("a", 1, new DateTime("2024-01-02 03:04:05Z"), new BadRequestError("x"), $app.findCollectionByNameOrId("users").id)
c.printf("%d %s %q %v %5.2f %x %T %%|%z\n", 5, "s", "q", [1, 2], 1.234, 255, "s", 1)
c.printf("%d\n"); c.printf("no args", 1); c.printf("\n")
c.debugFlags()
c.flags().string("a", "b", "c"); c.persistentFlags().boolP("p", "p", true, "c"); c.debugFlags()
c.usage()
### stdin
const c = new Command({ use: "x" })
t("inOrStdin", () => Object.keys(c.inOrStdin()).length)
t("setIn text", () => c.setIn("abc"))
### p-self
const c = new Command({ use: "x" }); c.addCommand(c)
### p-group
const c = new Command({ use: "x" }); c.addCommand(new Command({ use: "y", groupID: "gg", run: () => {} })); c.setArgs([]); c.execute()
### flagsmisc
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
f.string("name", "none", "the \x60thing\x60 name")
f.boolP("loud", "l", false, "loud")
f.intP("n", "n", 3, "number")
t("getString wrong type", () => f.getString("n"))
t("getString missing", () => f.getString("nope"))
t("getInt missing", () => f.getInt("nope"))
t("set missing", () => f.set("nope", "1"))
t("set bad", () => f.set("n", "x"))
t("set ok", () => [f.set("n", "7"), f.changed("n"), f.getInt("n"), f.nFlag()])
t("parse bad", () => f.parse(["--zip"]))
t("parse bad short", () => f.parse(["-z"]))
t("parse needs", () => f.parse(["--name"]))
t("parse", () => [f.parse(["-l", "a", "--", "b", "-c"]), f.args(), f.arg(0), f.arg(9), f.nArg(), f.argsLenAtDash(), f.parsed(), f.name()])
t("setInterspersed", () => { f.setInterspersed(false); f.parse(["a", "-l"]); return f.args() })
t("lookup", () => [f.lookup("name").name, f.lookup("nope"), f.shorthandLookup("l").name, f.shorthandLookup("q"), f.shorthandLookup("")])
t("visitAll", () => { const l = []; f.visitAll((x) => { l.push(x.name + ":" + x.changed) }); return l })
t("visit", () => { const l = []; f.visit((x) => { l.push(x.name) }); return l })
t("sortFlags", () => { f.sortFlags = false; const l = []; f.visitAll((x) => { l.push(x.name) }); f.sortFlags = true; return l })
t("markHidden", () => [f.markHidden("n"), f.lookup("n").hidden, f.flagUsages()])
t("markHidden missing", () => f.markHidden("q"))
t("markDeprecated", () => [f.markDeprecated("name", "use other"), f.lookup("name").deprecated, f.lookup("name").hidden])
t("markDeprecated empty", () => f.markDeprecated("name", ""))
t("markShorthandDeprecated", () => [f.markShorthandDeprecated("loud", "use --loud"), f.lookup("loud").shorthandDeprecated])
t("set deprecated", () => f.set("name", "z"))
t("setAnnotation", () => { f.setAnnotation("name", "k", ["a", "b"]); return f.lookup("name").annotations })
t("setAnnotation missing", () => f.setAnnotation("nope", "k", ["a", "b"]))
t("parseAll", () => { const l = []; f.parseAll(["--name=5", "-l"], (flag, value) => { l.push(flag.name, value) }); return l })
t("addFlagSet", () => { const c2 = new Command({ use: "y" }); c2.flags().addFlagSet(f); const l = []; c2.flags().visitAll((x) => { l.push(x.name) }); return l })
t("var", () => { const c2 = new Command({ use: "y" }); c2.flags().varP(f.lookup("n").value, "nn", "q", "usage"); c2.parseFlags(["--nn=77"]); return [f.getInt("n"), c2.flags().getInt("nn")] })
t("varPF", () => { const c2 = new Command({ use: "y" }); const x = c2.flags().varPF(f.lookup("n").value, "nn", "q", "usage"); return x.name })
t("stringVar", () => { const c2 = new Command({ use: "y" }); const p = f.string("other", "1", ""); c2.flags().stringVar(p, "o", "2", "usage"); const a = String(p); c2.parseFlags(["--o=3"]); return [a, String(p), c2.flags().getString("o")] })
t("stringVar text", () => { const c2 = new Command({ use: "y" }); c2.flags().stringVar("x", "o", "2", "usage"); return c2.flags().getString("o") })
t("intVar null", () => { const c2 = new Command({ use: "y" }); c2.flags().intVar(null, "o", 2, "usage"); return c2.flags().getInt("o") })
t("setNormalizeFunc", () => { f.setNormalizeFunc((fs, name) => name.replaceAll("_", "-").toLowerCase()); f.string("A_B", "1", ""); return [f.lookup("a-b").name, f.lookup("a_b") === f.lookup("a-b"), typeof f.getNormalizeFunc()] })
t("output", () => { f.setOutput(e.response); f.printDefaults(); return f.output() === e.response })
t("persistent", () => { const p = new Command({ use: "p" }); p.persistentFlags().string("pp", "1", "u"); p.addCommand(c); const s = (x) => { const l = []; x.visitAll((y) => { l.push(y.name) }); return l }; return [s(c.inheritedFlags()), s(c.localFlags()).length, s(c.localNonPersistentFlags()).length, s(c.nonInheritedFlags()).length, c.hasInheritedFlags(), c.hasLocalFlags(), c.hasPersistentFlags(), c.hasFlags(), c.hasAvailableFlags(), c.hasAvailableInheritedFlags(), c.hasAvailableLocalFlags(), c.hasAvailablePersistentFlags(), c.flag("pp").name, c.flag("nope")] })
t("resetFlags", () => { c.resetFlags(); return c.hasFlags() })
t("flags same", () => [c.flags() === c.flags(), c.localFlags() === c.localFlags()])
### p-shorthandLookup-long
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
f.string("name", "none", "the \x60thing\x60 name")
f.boolP("loud", "l", false, "loud")
f.intP("n", "n", 3, "number")
t("shorthandLookup long", () => f.shorthandLookup("ab"))
### p-redefine
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
f.string("name", "none", "the \x60thing\x60 name")
f.boolP("loud", "l", false, "loud")
f.intP("n", "n", 3, "number")
t("redefine", () => f.string("name", "", ""))
### p-shorthand-long
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
f.string("name", "none", "the \x60thing\x60 name")
f.boolP("loud", "l", false, "loud")
f.intP("n", "n", 3, "number")
t("shorthand long", () => f.stringP("long1", "ab", "", ""))
### p-shorthand-used
const c = new Command({ use: "x", run: (cmd, args) => { } })
const f = c.flags()
f.string("name", "none", "the \x60thing\x60 name")
f.boolP("loud", "l", false, "loud")
f.intP("n", "n", 3, "number")
t("shorthand used", () => f.stringP("long2", "l", "", ""))
### required
const mk = () => { const c = new Command({ use: "x", silenceErrors: true, silenceUsage: true, run: (cmd, args) => { } }); for (const n of ["a", "b", "c"]) c.flags().string(n, "", ""); return c }
const run = (c, args) => { c.setArgs(args); c.execute(); return "ran" }
t("required", () => { const c = mk(); c.markFlagRequired("a"); c.markFlagRequired("b"); return run(c, []) })
t("required annotation", () => { const c = mk(); c.markFlagRequired("a"); return [c.flags().lookup("a").annotations, c.flags().lookup("b").annotations] })
t("together", () => { const c = mk(); c.markFlagsRequiredTogether("a", "b"); return run(c, ["--a=1"]) })
t("one required", () => { const c = mk(); c.markFlagsOneRequired("a", "b"); return run(c, []) })
t("exclusive", () => { const c = mk(); c.markFlagsMutuallyExclusive("a", "b"); return run(c, ["--a=1", "--b=1"]) })
t("exclusive ok", () => { const c = mk(); c.markFlagsMutuallyExclusive("a", "b"); return run(c, ["--a=1"]) })
t("validate", () => { const c = mk(); c.markFlagRequired("a"); return c.validateRequiredFlags() })
t("validate groups", () => { const c = mk(); c.markFlagsOneRequired("a", "b"); return c.validateFlagGroups() })
t("validateArgs", () => { const c = new Command({ use: "x", args: (cmd, args) => { if (args.length) throw new Error("no") } }); return [c.validateArgs([]), (() => { try { c.validateArgs(["a"]) } catch (err) { return String(err) } })()] })
t("markFlagRequired missing", () => mk().markFlagRequired("zz"))
t("filename", () => { const c = mk(); c.markFlagFilename("a", "json", "yaml"); c.markFlagDirname("b"); c.markFlagCustom("c", "__x"); return ["a", "b", "c"].map((n) => c.flags().lookup(n).annotations) })
t("markZsh", () => [mk().markZshCompPositionalArgumentFile(1, "*.x"), mk().markZshCompPositionalArgumentWords(1, "a")])
### p-exclusive
const c = new Command({ use: "x" }); c.markFlagsMutuallyExclusive("a", "q")
### p-one
const c = new Command({ use: "x" }); c.markFlagsOneRequired("a", "q")
### p-together
const c = new Command({ use: "x" }); c.markFlagsRequiredTogether("a", "q")
### router
t("routes2", () => $app.store().get("routes2"))
for (const [m, u] of [["GET", "/x/get/5"], ["PUT", "/x/put"], ["SEARCH", "/x/search"], ["GET", "/g/one"], ["POST", "/g/sub/two"], ["GET", "/g/admin"]]) t(m + u, () => { const r = $http.send({ method: m, url: "http://" + e.request.host + u }); return [r.statusCode, toString(r.body).slice(0, 90), r.headers["X-Mid"], r.headers["X-Group"]] })
### filesystem
const f = $app.newFilesystem()
const seen = []
t("refuse", () => { f.onDelete().bindFunc((e) => { throw new Error("no delete") }); f.delete("a/c.txt") })
t("still", () => f.exists("a/c.txt"))
### misc
t("rawOptions", () => { const c = $app.findCollectionByNameOrId("users"); const r = c.rawOptions; return [typeof r, Array.isArray(r), typeof r === "function" ? r.length : 0, String(typeof r === "function" ? c.rawOptions() : r).slice(0, 80)] })
t("rawOptions base", () => { const c = new Collection({ type: "base", name: "q" }); return String(c.rawOptions) })
t("oauth2 unmarshalJSON", () => { const o = $app.findCollectionByNameOrId("users").oauth2; o.unmarshalJSON(toBytes('{"enabled":true,"providers":[{"name":"google","clientId":"a"}]}')); return [o.enabled, o.providers.length, o.providers[0].name, o.providers[0].clientId] })
t("oauth2 unmarshalJSON bad", () => { const o = $app.findCollectionByNameOrId("users").oauth2; o.unmarshalJSON(toBytes('nope')) })
t("smtp marshalJSON", () => toString($app.settings().smtp.marshalJSON()))
t("DateTime scan", () => { const d = new DateTime(); d.scan("2024-01-02 03:04:05Z"); return d.string() })
t("DateTime scan bad", () => { const d = new DateTime(); d.scan("nope"); return d.string() })
t("DateTime scan number", () => { const d = new DateTime(); d.scan(1700000000); return d.string() })
t("DateTime scan null", () => { const d = new DateTime("2024-01-02 03:04:05Z"); d.scan(null); return d.string() })
t("DateTime scan date", () => { const d = new DateTime(); d.scan(new Date(1700000000123)); return d.string() })
t("DateTime unmarshalJSON", () => { const d = new DateTime(); d.unmarshalJSON(toBytes('"2024-01-02 03:04:05Z"')); return d.string() })
t("DateTime unmarshalJSON bad", () => { const d = new DateTime(); d.unmarshalJSON(toBytes('{')); return d.string() })
t("DateTime unmarshalJSON number", () => { const d = new DateTime(); d.unmarshalJSON(toBytes('5')); return d.string() })
t("url appendBinary", () => toString(e.request.url.appendBinary(toBytes("pre:"))))
t("url unmarshalBinary", () => { const u = e.request.url.clone(); u.unmarshalBinary(toBytes("https://a.test/b?c=1")); return [u.host, u.path, u.string()] })
t("url unmarshalBinary bad", () => { const u = e.request.url.clone(); u.unmarshalBinary(toBytes("http://[::1")); })
### context
const c = new Context(null, "k", "v")
t("done", () => { const d = c.done(); return [typeof d, d, String(d)] })
t("done timeout", () => { const x = new TimeoutContext(60); const d = x.done(); return [typeof d, String(d), Object.keys(d ?? {}), JSON.stringify(d)] })
t("background", () => new Context().done())
### dbx
$app.db().newQuery("CREATE TABLE zz (id TEXT PRIMARY KEY, n INTEGER NOT NULL, r REAL, b BLOB, v VARCHAR(20))").execute()
$app.db().newQuery("INSERT INTO zz VALUES ('a', 1, 1.5, x'01', 'v'), ('b', 2, NULL, NULL, NULL)").execute()
const seen = []
t("select fields", () => { const q = $app.db().select("id"); return ["fieldMapper", "tableMapper"].map((k) => typeof q[k] + show(q[k])) })
t("fieldMapper call", () => { const q = $app.db().select("id"); return [q.fieldMapper("UserName"), q.fieldMapper("ID")] })
t("tableMapper call", () => { const q = $app.db().select("id"); return typeof q.tableMapper === "function" ? q.tableMapper({}) : q.tableMapper })
t("query fieldMapper call", () => { const q = $app.db().newQuery("SELECT 1"); return [q.fieldMapper("UserName")] })
t("withExecHook", () => { const r = $app.db().newQuery("UPDATE zz SET n = n + 1").withExecHook((q, op) => { seen.push("exec " + q.sql() + " " + typeof op); return op() }).execute(); return [r.rowsAffected(), seen] })
t("withExecHook no op", () => { const r = $app.db().newQuery("UPDATE zz SET n = n + 1").withExecHook((q, op) => { seen.push("skipped") }).execute(); return [r === null, r, seen.length] })
t("withExecHook throws", () => $app.db().newQuery("UPDATE zz SET n = n + 1").withExecHook((q, op) => { throw new Error("no exec") }).execute())
t("withOneHook", () => { const m = new DynamicModel({ id: "", n: 0 }); $app.db().newQuery("SELECT id, n FROM zz").withOneHook((q, a, op) => { seen.push("one " + typeof a + " " + typeof op); return op(a) }).one(m); return [m.id, m.n, seen] })
t("withAllHook", () => { const m = arrayOf(new DynamicModel({ id: "", n: 0 })); $app.db().newQuery("SELECT id, n FROM zz").withAllHook((q, a, op) => { seen.push("all " + typeof a + " " + Array.isArray(a)); return op(a) }).all(m); return [m.length, m[0].id] })
t("select withBuildHook", () => { const m = arrayOf(new DynamicModel({ id: "", n: 0 })); $app.db().select("id", "n").from("zz").withBuildHook((q) => { seen.push("build " + q.sql() + " " + JSON.stringify(q.params())); }).all(m); return [m.length, seen[seen.length - 1]] })
t("withOneHook throws", () => { const m = new DynamicModel({ id: "" }); $app.db().newQuery("SELECT id FROM zz").withOneHook((q, a, op) => { throw new BadRequestError("no one") }).one(m) })
t("hooks and row", () => { const q = $app.db().newQuery("SELECT id FROM zz").withOneHook((q, a, op) => { seen.push("row hook"); return op(a) }); const x = nullString(); q.row(x); return [String(x), seen[seen.length - 1]] })
t("hooks and column", () => { const l = arrayOf(""); $app.db().newQuery("SELECT id FROM zz").withAllHook((q, a, op) => { seen.push("col hook"); return op(a) }).column(l); return [l, seen[seen.length - 1]] })
t("info keys", () => { const i = $app.db().select("id").from("zz").withBuildHook((q) => {}).info(); return [Object.keys(i).join(" "), typeof i.buildHook, typeof i.builder] })
t("info no hook", () => { const i = $app.db().select("id").from("zz").info(); return [typeof i.buildHook, show(i.buildHook)] })
t("info buildHook call", () => { const i = $app.db().select("id").from("zz").withBuildHook((q) => { seen.push("bh " + q.sql()) }).info(); i.buildHook($app.db().newQuery("SELECT 9")); return seen[seen.length - 1] })
t("columnTypes before next", () => { const r = $app.db().newQuery("SELECT id, n FROM zz").rows(); const c = r.columnTypes(); const o = c.map((x) => [x.name(), x.databaseTypeName(), String(x.scanType())]); r.close(); return o })
t("columnTypes closed", () => { const r = $app.db().newQuery("SELECT id FROM zz").rows(); r.close(); return r.columnTypes() })
### slog
const h = $app.logger().handler()
t("handle object", () => h.handle(null, { message: "handled one", level: 4 }))
t("withAttrs", () => { const g = h.withAttrs([{ key: "a", value: 1 }]); return typeof g })
t("withAttrs empty", () => h.withAttrs([]) === h)
t("enabled", () => [h.enabled(null, 0), h.enabled(null, -4), h.enabled(null, 8)])
t("setLevel", () => typeof h.setLevel)
### mailer
const m = $app.newMailClient()
t("keys", () => Object.keys(m).join(" "))
const seen = []
t("onSend throws", () => { m.onSend().bindFunc((e) => { throw new Error("no") }); m.send(new MailerMessage({ from: { address: "a@example.com" }, to: [{ address: "b@example.com" }], subject: "hi", html: "x" })) })
### request
t("header write", () => { e.response.header().set("X-A", "1"); e.request.header.write(e.response); })
e.response.write("--\n")
t("header writeSubset", () => { e.request.header.writeSubset(e.response, { "Host": true, "User-Agent": true, "Authorization": true }) })
e.response.write("--\n")
t("header writeSubset null", () => { const h = e.request.header.clone(); h.del("Authorization"); h.add("X-B", "1\r\n2"); h.add("X-B", " 3 "); h.writeSubset(e.response, null) })
e.response.write("--\n")
t("request write", () => { const r = e.request.clone(new Context()); r.header.del("Authorization"); r.write(e.response) })
e.response.write("--\n")
t("request writeProxy", () => { const r = e.request.clone(new Context()); r.header.del("Authorization"); r.writeProxy(e.response) })
### empties
const c = new Command({ use: "x" })
t("suggestions", () => typeof c.suggestionsFor("a") + " " + JSON.stringify(c.suggestionsFor("a")))
t("getSlice", () => { c.flags().stringSlice("s", [], ""); const v = c.flags().lookup("s").value; return [v.getSlice(), c.flags().getStringSlice("s"), String(v), String(c.flags().lookup("s"))] })
t("value json", () => { c.flags().int("i", 5, ""); const v = c.flags().lookup("i").value; return [JSON.stringify(v), String(v), v + 1] })
t("slice value json", () => JSON.stringify(c.flags().lookup("s").value))
t("push alias", () => { c.aliases.push("q"); c.aliases[0] = "z"; return c.aliases })
ts("annotations", () => { c.annotations.a = "1"; return c.annotations })
t("setArgs text", () => c.setArgs("abc"))
t("use number", () => { c.use = 5; return c.use })
t("use null", () => { c.use = null; return c.use })
t("run text", () => { c.run = "x"; return c.run })
t("unknown field", () => { c.zz = 1; return c.zz })
t("ctor bad", () => new Command({ use: "a", aliases: "x", run: 5, nope: 1 }))
t("ctor text", () => new Command("x"))
t("ctor options", () => new Command({ use: "a", completionOptions: { hiddenDefaultCmd: true }, annotations: { a: 1 } }))
t("plain object command", () => { const p = new Command({ use: "p" }); p.addCommand({ use: "kid", run: () => {} }); return [p.commands().length, p.commands()[0].name(), p.commands()[0].runnable()] })
t("group fields", () => { const p = new Command({ use: "p" }); p.addGroup({ id: "a" }); const g = p.groups()[0]; g.title = "T"; return p.groups() })
t("completion fn wrong", () => { const p = new Command({ use: "p", validArgsFunction: () => 5, run: () => {} }); p.setOut(e.response); p.setErr(e.response); p.setArgs(["__complete", ""]); p.execute() })
### nilargs
const c = new Command({ use: "x" })
t("addGoFlagSet null", () => c.flags().addGoFlagSet(null))
t("copyToGoFlagSet null", () => c.flags().copyToGoFlagSet(null))
t("normalize", () => { const f = c.flags().getNormalizeFunc(); return [f.name, f.length, f(c.flags(), "A b")] })
t("global normalize", () => [c.globalNormalizationFunc(), (() => { c.setGlobalNormalizationFunc((f, n) => n.toLowerCase()); return typeof c.globalNormalizationFunc() })()])
t("rootCmd flags", () => { const l = []; $app.rootCmd.persistentFlags().visitAll((f) => l.push(f.name)); return l })
### intercept
const users = $app.findCollectionByNameOrId("users"), posts = new Collection({ type: "base", name: "zz_int", fields: [{ name: "title", type: "text", autogeneratePattern: "[a-z]{5}" }, { name: "doc", type: "file", maxSelect: 1 }, { name: "created", type: "autodate", onCreate: true }, { name: "updated", type: "autodate", onCreate: true, onUpdate: true }] })
$app.save(posts)
const f = (n) => posts.fields.getByName(n)
t("lengths", () => [f("title").intercept.length, f("doc").intercept.length, f("created").intercept.length, users.fields.getByName("password").intercept.length, typeof f("title").intercept])
t("bool has none", () => typeof users.fields.getByName("verified").intercept)
t("text create", () => { const r = new Record(posts); let ran = 0; f("title").intercept($app, r, "create", () => { ran++; return null }); return [ran, /^[a-z]{5}$/.test(r.getString("title"))] })
t("text validate", () => { const r = new Record(posts); let ran = 0; f("title").intercept($app, r, "validate", () => { ran++; return null }); return [ran, r.getString("title").length] })
t("text other", () => { const r = new Record(posts); let ran = 0; f("title").intercept($app, r, "nope", () => { ran++ }); return [ran, r.getString("title")] })
t("autodate create", () => { const r = new Record(posts); f("created").intercept($app, r, "createExecute", () => null); return [r.getString("created").length, r.getString("updated").length] })
t("autodate create action", () => { const r = new Record(posts); f("created").intercept($app, r, "create", () => null); return [r.getString("created").length] })
t("autodate update", () => { const r = new Record(posts); f("updated").intercept($app, r, "update", () => null); return [r.getString("updated").length] })
t("password", () => { const r = new Record(users); r.setPassword("1234567890"); let seen; users.fields.getByName("password").intercept($app, r, "create", () => { seen = r.getString("password").length; return null }); return [seen, r.getString("password").length, r.validatePassword("1234567890")] })
t("password failing", () => { const r = new Record(users); r.setPassword("1234567890"); try { users.fields.getByName("password").intercept($app, r, "create", () => { throw new BadRequestError("no") }) } catch (err) { return [String(err), r.getString("password").length] } })
t("file create", () => { const r = new Record(posts); r.set("doc", $filesystem.fileFromBytes("hello", "a.txt")); r.set("id", "intercept000001"); f("doc").intercept($app, r, "createExecute", () => null); const fs = $app.newFilesystem(); try { return [fs.exists(r.baseFilesPath() + "/" + r.getString("doc")), r.getString("doc").length > 0] } finally { fs.close() } })
t("file delete", () => { const r = new Record(posts); r.set("id", "intercept000001"); f("doc").intercept($app, r, "afterDelete", () => null); return "done" })
t("throws", () => { const r = new Record(posts); f("title").intercept($app, r, "create", () => { throw new Error("stop") }) })
t("null func", () => { const r = new Record(posts); f("created").intercept($app, r, "nope", () => 5) })
### trigger
t("create", () => { $app.store().set("trig", "go"); const r = new Record($app.findCollectionByNameOrId("users"), { email: "tr@example.com", password: "1234567890" }); $app.save(r); $app.store().set("trig", ""); return [$app.store().get("trigret"), $app.store().get("trigres"), $app.store().get("trigres2")] })
t("trigger bad", () => $app.onTerminate().trigger("x"))
### http
const send = (path, type, body) => { const r = $http.send({ url: "http://" + e.request.host + path, method: "POST", headers: { "content-type": type }, body }); return [r.statusCode, toString(r.body)] }
t("xml", () => send("/xml", "application/xml", "<m><name>ann</name><n>5</n><ok>true</ok></m>"))
t("text xml", () => send("/xml", "text/xml; charset=utf-8", "<m><name>ann</name></m>"))
t("xml bad", () => send("/xml", "application/xml", "<m><name>ann"))
t("xml empty", () => send("/xml", "application/xml", ""))
t("xml obj", () => send("/xmlobj", "application/xml", "<m><name>ann</name></m>"))
t("other type", () => send("/xml", "text/plain", "x"))
const mp = "--B\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nhello\r\n--B\r\nContent-Disposition: form-data; name=\"f\"; filename=\"x.txt\"\r\nContent-Type: text/plain\r\n\r\nfile text\r\n--B--\r\n"
t("multipart", () => send("/multi", "multipart/form-data; boundary=B", mp))
t("multipart not", () => send("/multi", "text/plain", "x"))
t("multipart cut", () => send("/multi", "multipart/form-data; boundary=B", mp.slice(0, 80)))
### xml
const send = (body) => { const r = $http.send({ method: "POST", url: "http://" + e.request.host + "/bx", headers: { "content-type": "text/xml" }, body }); return r.statusCode + " " + r.raw }
const cases = ["<x><Name>ab</Name><N>5</N><F>2.5</F><Ok>true</Ok></x>", "<x><N> 7 </N></x>", "<x><N>x</N></x>", "<x><N></N><Name/><Ok/></x>", "<x><Ok>maybe</Ok></x>", "<x><F>q</F></x>", "<x><UserId>u</UserId><Snake_case>s</Snake_case></x>", "<x><Name>a<b>c</b>d</Name></x>", "<x><Name>a&amp;b&#65;&lt;<![CDATA[<z>]]></Name></x>", "<x><Name>1</Name><Name>2</Name></x>", "<x><a><Name>deep</Name></a></x>", "<x Name=\"attr\"/>", "<?xml version=\"1.0\"?><!-- c --><x><Name>p</Name></x> trailing", "<x><List>1</List><List>2</List></x>", "<x><Obj>1</Obj></x>", "text only", "<x><Name>a</name></x>", "<x>&nope;</x>", "<x", "<x></y>", "</x>", "<x a=b/>", "<x a='1' a='2'/>", "<x>\n\n<1></x>", "<x:y xmlns:x='u'><x:Name>ns</x:Name></x:y>", "<?xml version=\"1.0\" encoding=\"latin1\"?><x/>", "<?xml version=\"2.0\"?><x/>", "<x>\u0001</x>", "<x><!-- a -- b --></x>", "  ", "<x><N>9999999999999999999999</N></x>", "<x><N>1.5</N></x>", "<x>]]></x>", "<x><Name>\r\na\rb</Name></x>", "<!DOCTYPE x><x><Name>d</Name></x>", "<x><y></x></y>", "<x><Name>a</Name>"]
for (const c of cases) t(c, () => send(c))
### keys
t("resp unwrap", () => typeof e.response.unwrap + " " + typeof e.response.readFrom + typeof e.response.hijack + typeof e.response.push)
t("body read", () => { const b = [0, 0, 0, 0]; return [e.request.body.read(b), b] })
t("body read2", () => { const b = [0, 0, 0, 0]; return [e.request.body.read(b), b] })
### mail

### types
const col = new Collection({ type: "base", name: "tt", fields: [{ type: "geoPoint", name: "g" }, { type: "json", name: "j" }, { type: "date", name: "d" }] })
const rec = () => new Record(col, { g: { lon: 1.5, lat: 2 }, j: { a: 1 }, d: "2024-01-02 03:04:05Z" })
const gp = () => rec().get("g"), raw = () => rec().get("j")
t("g scan map", () => { const g = gp(); const r = g.scan({ lon: 7, lat: 8 }); return [r === undefined, g.lon, g.lat] })
t("g scan part", () => { const g = gp(); g.scan('{"lon":5}'); return [g.lon, g.lat] })
t("g scan null", () => { const g = gp(); g.scan(null); return [g.lon, g.lat] })
t("g scan empty", () => { const g = gp(); g.scan(""); return [g.lon, g.lat] })
t("g scan bad", () => { const g = gp(); g.scan("nope") })
t("g scan bad map", () => { const g = gp(); g.scan({ lon: "x" }) })
t("g scan number", () => { const g = gp(); g.scan(5) })
t("g scan other", () => { const g = gp(), o = rec().get("g"); o.lon = 9; g.scan(o); return [g.lon, g.lat] })
t("g scan raw", () => { const g = gp(), r = rec(); r.set("j", { lon: 3 }); g.scan(r.get("j")); return [g.lon, g.lat] })
t("g scan bytes", () => { const g = gp(); g.scan(toBytes('{"lat":4}')); return [g.lon, g.lat] })
t("g set", () => { const g = gp(); g.lon = 11; g.lat = "12.5"; return [g.lon, g.lat, g, g.string()] })
t("g set bad", () => { const g = gp(); g.lon = "x"; return g.lon })
t("g set in record", () => { const r = rec(); const g = r.get("g"); g.lon = 11; g.scan({ lat: 3 }); return [r.get("g"), r.getGeoPoint("g")] })
t("j scan map", () => { const j = raw(); const r = j.scan({ b: [1, "x<é"] }); return [r === undefined, j.string(), j.length, j[0], String(j)] })
t("j scan text", () => { const j = raw(); j.scan('{"a":2}'); return j.string() })
t("j scan null", () => { const j = raw(); j.scan(null); return [j.string(), j.length] })
t("j scan bytes", () => { const j = raw(); j.scan(toBytes("[1]")); return j.string() })
t("j scan raw", () => { const j = raw(); const r = rec(); r.set("j", [5]); j.scan(r.get("j")); return j.string() })
t("j scan number", () => { const j = raw(); j.scan(5); return j.string() })
t("j unmarshalJSON", () => { const j = raw(); j.unmarshalJSON(toBytes("[1,2]")); return [j.string(), j.length] })
t("j unmarshalJSON string", () => { const j = raw(); j.unmarshalJSON("[1,2]"); return [j.string(), j.length] })
t("j unmarshalJSON none", () => { const j = raw(); j.unmarshalJSON(); return [j.string(), j.length] })
t("d scan", () => { const d = rec().get("d"); return [typeof d.scan, d.scan.length, typeof d.unmarshalJSON, d.unmarshalJSON.length, d.scan("2025-01-02") === undefined, d.string()] })
t("d scan DateTime", () => { const d = new DateTime(); d.scan(new DateTime("2024-05-06 07:08:09.123Z")); return d.string() })
t("d scan time", () => { const d = new DateTime(); d.scan(new DateTime("2024-05-06 07:08:09.123Z").time()); return d.string() })
t("d scan float", () => { const d = new DateTime(); d.scan(1700000000.5); return d.string() })
t("d scan bool", () => { const d = new DateTime(); d.scan(true); return d.string() })
t("d scan obj", () => { const d = new DateTime(); d.scan({}); return d.string() })
t("d scan digits", () => { const d = new DateTime(); d.scan("1700000000"); return d.string() })
t("d scan RFC", () => { const d = new DateTime(); d.scan("2024-01-02T03:04:05+02:00"); return d.string() })
t("d in record", () => { const r = rec(); const d = r.get("d"); d.scan("2030-01-01 00:00:00Z"); return r.get("d").string() })
t("d json null", () => { const d = new DateTime("2024-01-02 03:04:05Z"); d.unmarshalJSON(toBytes("null")); return d.string() })
t("d json text arg", () => { const d = new DateTime(); d.unmarshalJSON('"2024-01-02 03:04:05Z"'); return d.string() })
t("d json bad date", () => { const d = new DateTime("2024-01-02 03:04:05Z"); d.unmarshalJSON(toBytes('"x"')); return d.string() })
t("d json trailing", () => { const d = new DateTime(); d.unmarshalJSON(toBytes('"2024-01-02" 5')); return d.string() })
### smtp
t("smtp secret", () => { const s = $app.settings().smtp; s.password = "pw<é"; const x = toString(s.marshalJSON()); s.password = ""; return [x, typeof s.marshalJSON, s.marshalJSON.length, Array.isArray(s.marshalJSON()), JSON.stringify(s)] })
t("s3 marshal", () => [typeof $app.settings().s3.marshalJSON, typeof $app.settings().meta.marshalJSON, typeof $app.settings().backups.marshalJSON])
### oauth2cfg
const cfg = () => $app.findCollectionByNameOrId("users").oauth2
t("o2 merge", () => { const o = cfg(); o.mappedFields.name = "nn"; o.unmarshalJSON(toBytes('{"enabled":true,"mappedFields":{"id":"x"}}')); return [o.enabled, o.mappedFields.name, o.mappedFields.id, o.providers] })
t("o2 text", () => { const o = cfg(); o.unmarshalJSON('{"enabled":true}'); return o.enabled })
t("o2 null", () => { const o = cfg(); o.enabled = true; o.unmarshalJSON(toBytes('null')); return [o.enabled] })
t("o2 type", () => { const o = cfg(); o.unmarshalJSON(toBytes('{"enabled":"x"}')) })
t("o2 array", () => { const o = cfg(); o.unmarshalJSON(toBytes('[]')) })
t("o2 empty", () => { const o = cfg(); o.unmarshalJSON(toBytes('')) })
t("o2 old names", () => { const o = cfg(); o.unmarshalJSON(toBytes('{"providers":[{"name":"google","clientId":"a","authUrl":"u"}]}')); return o.providers })
t("raw set", () => { const c = new Collection({ type: "auth", name: "q" }); const a = String(c.rawOptions); c.rawOptions = toBytes('{"x":1}'); return [a, String(c.rawOptions), c.rawOptions.length, typeof c.rawOptions.string] })
t("raw view", () => { const c = new Collection({ type: "view", name: "q", viewQuery: "select 1 as id" }); return [c.rawOptions, String(c.rawOptions)] })
t("raw stored", () => { const c = $app.findCollectionByNameOrId("users"); return [c.rawOptions.length === c.rawOptions.string().length, Object.keys(JSON.parse(String(c.rawOptions))).join(" ")] })
t("raw stored otp", () => { const c = $app.findCollectionByNameOrId("_otps"); return [String(c.rawOptions), c.rawOptions] })
### ctx
t("done", () => { const c = new Context(null, "a", 1); return [typeof c.done, c.done.length, c.done(), typeof c.done()] })
t("done timeout", () => { const c = new TimeoutContext(5); const d = c.done(); return [typeof d, d === null, d, String(d)] })
t("app execute", () => [typeof $app.execute, $app.execute.length, typeof $app.start, $app.start.length])
### execute
t("app execute", () => $app.execute())
### errors
t("tx same", () => { try { $app.runInTransaction((tx) => { throw new BadRequestError("x") }) } catch (err) { return [err instanceof BadRequestError, err instanceof ApiError, String(err), err.status] } })
t("tx forbidden", () => { try { $app.runInTransaction((tx) => { throw new ForbiddenError("x") }) } catch (err) { return [err instanceof ForbiddenError, err instanceof ApiError, String(err), err.status] } })
t("tx error", () => { class E2 extends Error {}; try { $app.runInTransaction((tx) => { const x = new E2("x"); x.more = 1; throw x }) } catch (err) { return [err instanceof E2, err.more, String(err)] } })
t("tx obj", () => { const o = { a: 1 }; try { $app.runInTransaction((tx) => { throw o }) } catch (err) { return [typeof err, err.a, err === o] } })
t("tx validation", () => { try { $app.runInTransaction((tx) => { throw new ValidationError("c", "msg") }) } catch (err) { return [err instanceof ValidationError, String(err)] } })
### sections
const s = $app.settings()
for (const k of ["smtp", "s3", "backups", "meta", "rateLimits", "trustedProxy", "batch", "logs"]) t("json " + k, () => JSON.parse(JSON.stringify(s[k]), (kk, v) => v))
t("text smtp", () => JSON.stringify(s.smtp)); t("text s3", () => JSON.stringify(s.s3)); t("text backups", () => JSON.stringify(s.backups)); t("text logs", () => JSON.stringify(s.logs)); t("text proxy", () => JSON.stringify(s.trustedProxy))
const u = $app.findCollectionByNameOrId("users")
for (const k of ["authAlert", "oauth2", "passwordAuth", "mfa", "otp", "authToken", "verificationTemplate"]) t("json " + k, () => { const x = JSON.stringify(u[k]); return x.replace(/"secret":"[^"]*"/, '"secret":""').slice(0, 300) })
t("json mapped", () => JSON.stringify(u.oauth2.mappedFields))
t("json provider", () => { const o = u.oauth2; o.unmarshalJSON('{"providers":[{"name":"google","clientId":"a","pkce":true,"extra":{"b":1}}]}'); return JSON.stringify(o.getProviderConfig("google")) + JSON.stringify(o.providers) })
t("json index", () => JSON.stringify(u.indexes))
t("json msg", () => JSON.stringify(new MailerMessage({ subject: "x" })).slice(0, 200))
### dates
t("rec date time", () => { const r = new Record(new Collection({ type: "base", name: "tt", fields: [{ type: "date", name: "d" }, { type: "text", name: "x" }] })); r.set("d", new DateTime("2024-05-06 07:08:09.123Z").time()); r.set("x", new DateTime("2024-05-06 07:08:09.123Z").time()); return [r.get("d").string(), r.get("x"), r.getDateTime("x").string()] })
### nullrow
t("row no hook", () => { const x = nullString(); $app.db().newQuery("SELECT 'a'").row(x); return [String(x), JSON.stringify(x), typeof x] })
t("row hook", () => { const x = nullString(); $app.db().newQuery("SELECT 'a'").withOneHook((q, a, op) => op(a)).row(x); return [String(x), JSON.stringify(x)] })
t("nullInt", () => { const x = nullInt(); const a = String(x); $app.db().newQuery("SELECT 5").row(x); return [a, String(x), x + 1, x == 5] })
### live
t("aliases", () => { const c = new Command({ use: "x", aliases: ["a"] }); c.aliases.push("z"); c.aliases[0] = "q"; return [c.aliases, c.hasAlias("z"), c.aliases.length] })
t("validArgs", () => { const c = new Command({ use: "x" }); c.validArgs.push("z"); return [c.validArgs, c.suggestFor, c.argAliases] })
t("annotations", () => { const c = new Command({ use: "x", annotations: { a: "1" } }); c.annotations.b = "2"; return c.annotations })
t("annotations nil", () => { const c = new Command({ use: "x" }); return [c.annotations, typeof c.annotations] })
t("scopes", () => { const s = $app.settings(); s.trustedProxy.headers.push("X-A"); return s.trustedProxy.headers })
### lists
const auth = () => new Collection({ type: "auth", name: "aa", indexes: ["CREATE INDEX a ON aa (id)"], fields: [{ type: "select", name: "s", values: ["a"], maxSelect: 1 }, { type: "file", name: "f", mimeTypes: ["image/png"], thumbs: ["1x1"] }, { type: "email", name: "m", onlyDomains: ["a.test"] }] })
t("indexes push", () => { const c = auth(); const n = c.indexes.length; c.indexes.push("CREATE INDEX b ON aa (created)"); return [c.indexes.length - n, c.indexes[c.indexes.length - 1], JSON.parse(JSON.stringify(c)).indexes.length - n] })
t("indexes set", () => { const c = auth(); c.indexes[0] = "x"; return c.indexes[0] })
t("indexes splice", () => { const c = auth(); c.indexes.splice(0, 1); return c.indexes.length })
t("indexes length", () => { const c = auth(); c.indexes.length = 1; return c.indexes })
t("indexes concat", () => { const c = auth(); c.indexes = c.indexes.concat(["zz"]); return c.indexes })
t("indexes for of", () => { const o = []; for (const i of auth().indexes) o.push(i.length > 0); return [o, Array.isArray(auth().indexes), auth().indexes.map((x) => x.length).length, auth().indexes.includes("CREATE INDEX a ON aa (id)"), auth().indexes instanceof Array] })
t("select values push", () => { const c = auth(); c.fields.getByName("s").values.push("b"); return c.fields.getByName("s").values })
t("select values set", () => { const c = auth(); c.fields.getByName("s").values[0] = "z"; return c.fields.getByName("s").values })
t("file thumbs push", () => { const c = auth(); const f = c.fields.getByName("f"); f.thumbs.push("2x2"); f.mimeTypes.push("x/y"); return [f.thumbs, f.mimeTypes] })
t("email domains push", () => { const c = auth(); const f = c.fields.getByName("m"); f.onlyDomains.push("b.test"); f.exceptDomains.push("c.test"); return [f.onlyDomains, f.exceptDomains] })
t("identity push", () => { const c = auth(); c.passwordAuth.identityFields.push("username"); return c.passwordAuth.identityFields })
t("providers push", () => { const c = auth(); c.oauth2.providers.push({ name: "google", clientId: "a" }); return [c.oauth2.providers.length, c.oauth2.providers[0]] })
t("providers item", () => { const c = auth(); c.oauth2.providers = [{ name: "google", clientId: "a" }]; c.oauth2.providers[0].clientId = "b"; return c.oauth2.providers[0].clientId })
t("providers filter", () => { const c = auth(); c.oauth2.providers = [{ name: "google" }, { name: "github" }]; c.oauth2.providers = c.oauth2.providers.filter((p) => p.name != "google"); return c.oauth2.providers.map((p) => p.name) })
t("fields push", () => { const c = auth(); const n = c.fields.length; c.fields.push(new TextField({ name: "t1" })); return [c.fields.length - n, c.fields.getByName("t1") !== null && c.fields.getByName("t1").name] })
t("fields push plain", () => { const c = auth(); const n = c.fields.length; c.fields.push({ type: "text", name: "t2" }); return [c.fields.length - n] })
t("fields splice", () => { const c = auth(); const n = c.fields.length; c.fields.splice(0, 1); return [c.fields.length - n] })
### settings
t("rules push", () => { const s = $app.settings().clone(); const n = s.rateLimits.rules.length; s.rateLimits.rules.push({ label: "/x", maxRequests: 5, duration: 6 }); return [s.rateLimits.rules.length - n, s.rateLimits.rules[n]] })
t("rules item", () => { const s = $app.settings().clone(); s.rateLimits.rules[0].maxRequests = 77; return s.rateLimits.rules[0].maxRequests })
t("rules ips", () => { const s = $app.settings().clone(); s.rateLimits.excludedIPs.push("1.2.3.4"); return s.rateLimits.excludedIPs })
t("headers push", () => { const s = $app.settings().clone(); s.trustedProxy.headers.push("X-A"); return s.trustedProxy.headers })
t("superuserIPs push", () => { const s = $app.settings().clone(); s.superuserIPs.push("1.2.3.4"); return s.superuserIPs })
t("push wrong type", () => { const s = $app.settings().clone(); s.trustedProxy.headers.push(5, null, { a: 1 }); return s.trustedProxy.headers })
t("push bad item", () => { const s = $app.settings().clone(); s.rateLimits.rules.push("x"); return s.rateLimits.rules.length })
t("held", () => { const s = $app.settings().clone(); const h = s.trustedProxy.headers; h.push("A"); h.push("B"); s.trustedProxy.headers.push("C"); return [h, s.trustedProxy.headers] })
### records
const col = new Collection({ type: "base", name: "tt", fields: [{ type: "select", name: "s", values: ["a", "b", "c"], maxSelect: 3 }, { type: "json", name: "j" }, { type: "relation", name: "r", collectionId: "_pb_users_auth_", maxSelect: 5 }] })
t("rec select push", () => { const r = new Record(col, { s: ["a"] }); r.get("s").push("b"); return r.get("s") })
t("rec relation push", () => { const r = new Record(col, { r: ["a"] }); const x = r.get("r"); x.push("b"); r.set("r", x); return [r.get("r"), x] })
t("rec slice push", () => { const r = new Record(col, { s: ["a"] }); const x = r.getStringSlice("s"); x.push("b"); return [x, r.get("s")] })
t("rec set concat", () => { const r = new Record(col, { s: ["a"] }); r.set("s", r.get("s").concat("b")); return r.get("s") })
t("store list", () => { $app.store().set("l", [1]); $app.store().get("l").push(2); return $app.store().get("l") })
ts("store obj", () => { $app.store().set("o", { a: 1 }); $app.store().get("o").b = 2; return $app.store().get("o") })
### events
t("exclude", () => { let n; $app.onBackupCreate().trigger({ app: $app, name: "x", exclude: ["a"] }, (e2) => { e2.exclude.push("z"); n = e2.exclude; return e2.next() }); return n })
t("aliases", () => { const c = new Command({ use: "x", aliases: ["a"] }); c.aliases.push("z"); return [c.aliases, c.hasAlias("z")] })
t("message", () => { const m = new MailerMessage({ to: [{ address: "a@example.test" }] }); m.to.push({ address: "b@example.test" }); m.headers["X"] = "1"; return [m.to.length, m.headers] })
### store
$app.store().set("o", { a: 1, n: { x: 1 }, l: [1, 2] })
const s = $app.store()
ts("nested", () => { s.get("o").n.x = 5; s.get("o").c = 3; delete s.get("o").a; return s.get("o") })
t("nested list", () => { s.get("o").l.push(3); return s.get("o").l })
t("nested list set", () => { s.get("o").l[0] = 9; return s.get("o").l })
ts("getAll", () => { const a = s.getAll(); a.o.z = 1; return [s.get("o").z, typeof a] })
ts("getOk", () => { const a = s.getOk("o"); return a })
ts("getOrSet", () => { const a = s.getOrSet("p", () => ({ q: 1 })); a.r = 2; return s.get("p") })
ts("list top", () => { s.set("l", [{ a: 1 }]); s.get("l")[0].b = 2; return s.get("l") })
t("list set", () => { s.set("l2", [1, 2]); s.get("l2")[0] = 7; return s.get("l2") })
t("values", () => { const v = s.values(); return Array.isArray(v) })
ts("spread", () => { s.set("sp", { a: 1, b: { c: 2 } }); return [{ ...s.get("sp") }, Object.keys(s.get("sp")).sort(), Object.entries(s.get("sp")).sort(), "a" in s.get("sp")] })
ts("same", () => { const x = { a: 1 }; s.set("sm", x); x.b = 2; return s.get("sm") })
### handlers
const f = $app.newFilesystem()
const seen = []
t("lengths", () => [f.onDelete().length(), f.onNewWriter().length(), $app.newMailClient().onSend().length()])
t("bind", () => [typeof f.onDelete().bindFunc((e) => { seen.push("delete " + e.fileKey); return e.next() }), f.onNewWriter().bind({ id: "w", func: (e) => { seen.push("write " + e.fileKey + " " + JSON.stringify(e.options)); return e.next() } })])
t("upload", () => { f.upload("abc", "a/b.txt"); f.uploadFile($filesystem.fileFromBytes("abc", "q.txt"), "a/c.txt"); f.delete("a/b.txt"); return seen })
t("refuse", () => { f.onDelete().bindFunc((e) => { throw new Error("no delete") }); f.delete("a/c.txt") })
t("still", () => f.exists("a/c.txt"))
t("deletePrefix", () => f.deletePrefix("a/").map((err) => String(err).split("\n")[0]))
t("mail", () => { const c = $app.newMailClient(); const seen = []; const id = c.onSend().bindFunc((e) => { seen.push(e.message.subject); e.message.subject = "x"; return null }); const r = c.send(new MailerMessage({ from: { address: "a@example.test" }, to: [{ address: "b@example.test" }], subject: "s" })); return [typeof id, r === undefined, seen, c.onSend().length()] })
### column types
const db = $app.db()
db.newQuery("CREATE TABLE ct (b BOOLEAN, d DATETIME, dd DATE, tt TIMESTAMP, ti TIME, n INTEGER, x TEXT)").execute()
const types = (sql, steps) => { const r = db.newQuery(sql).rows(); for (let i = 0; i < steps; i++) r.next(); const o = r.columnTypes().map((x) => [x.name(), x.databaseTypeName(), x.length(), x.nullable(), x.decimalSize(), x.scanType() === null ? null : [x.scanType().name(), x.scanType().string()]]); r.close(); return o }
t("empty", () => types("SELECT * FROM ct", 0))
db.newQuery("INSERT INTO ct VALUES (1, '2024-01-02 03:04:05Z', '2024-01-02', 5, 6, NULL, NULL), ('t', 7, 8, 'x', 'y', 1.5, x'00')").execute()
t("before", () => types("SELECT * FROM ct", 0)); t("first", () => types("SELECT * FROM ct", 1)); t("second", () => types("SELECT * FROM ct", 2))
t("expressions", () => types("SELECT 1 + 1 AS e, 'a' || 'b' AS s, NULL AS z", 1))
### build hooks
const db = $app.db()
t("record query", () => { const seen = []; const l = arrayOf(new DynamicModel({ id: "" })); $app.recordQuery("users").withBuildHook((q) => { seen.push(q.sql()) }).all(l); return [l.length, seen, typeof $app.recordQuery("users").info().buildHook] })
t("throws", () => { db.select("id").from("users").withBuildHook((q) => { throw new Error("bh") }).build() })
### query logs
const db = $app.db(), seen = []
t("all", () => { const q = db.newQuery("SELECT {:a} AS a").bind({ a: "x'y" }); q.logFunc = (f, ...a) => { seen.push(["log", f, a.length, a[a.length - 1]]) }; q.perfFunc = (ns, sql, ex) => { seen.push(["perf", typeof ns, sql, ex]) }; q.queryLogFunc = (ctx, d, sql, rows, err) => { seen.push(["query", ctx === null, typeof d, sql, typeof rows, err]) }; q.execLogFunc = (ctx, d, sql, res, err) => { seen.push(["exec", ctx === null, sql, typeof res, String(err)]) }; const m = new DynamicModel({ a: "" }); q.one(m); q.execute(); return [m.a, seen, typeof q.logFunc] })
t("error", () => { seen.length = 0; const q = db.newQuery("SELECT nope"); q.queryLogFunc = (ctx, d, sql, rows, err) => { seen.push([sql, rows === null, String(err)]) }; try { q.one(new DynamicModel({ a: "" })) } catch (err) { seen.push(String(err)) } return seen })
t("bad", () => { const q = db.newQuery("SELECT 1"); q.logFunc = "x"; return q.logFunc })
### trigger
const col = $app.findCollectionByNameOrId("users")
const fire = (label, hook, ...event) => {
  t(label, () => { const seen = []; const r = hook().trigger(...event, (e2) => { seen.push(typeof e2.app); return e2.next() }); return [r === undefined, seen] })
  t(label + " throws", () => hook().trigger(...event, (e2) => { throw new BadRequestError("tt") }))
}
fire("bootstrap", () => $app.onBootstrap(), { app: $app })
fire("settings", () => $app.onSettingsReload(), { app: $app })
fire("enrich", () => $app.onRecordEnrich(), { app: $app, record: new Record(col) })
fire("mailer", () => $app.onMailerSend(), { app: $app, message: new MailerMessage() })
fire("model", () => $app.onModelCreate(), {})
fire("backup", () => $app.onBackupCreate(), { app: $app, name: "x" })
fire("number", () => $app.onBootstrap(), 5)
### wrong arguments
const users = $app.findCollectionByNameOrId("users"), rec = new Record(users)
t("intercept app", () => users.fields.getByName("name").intercept("x", rec, "create", () => { }))
t("intercept fn", () => users.fields.getByName("name").intercept($app, rec, "create", "x"))
t("completion", () => { const p = new Command({ use: "p", run: () => {} }); p.setArgs("x"); return p.execute() })
t("list item sloppy", () => { const s = $app.settings().clone(); s.rateLimits.rules[0] = "x"; return s.rateLimits.rules[0].label })
t("list item strict", () => { "use strict"; const s = $app.settings().clone(); s.rateLimits.rules[0] = "x"; return s.rateLimits.rules[0].label })
t("log func strict", () => { "use strict"; const q = $app.db().newQuery("SELECT 1"); q.logFunc = "x"; return q.logFunc })
`;

const mask = (s) => s
  .replaceAll(dir.replaceAll('\\', '\\\\'), '<dir>').replaceAll(dir, '<dir>')
  .replace(/(pocketbase|smrutibase)(\.exe)?(?=["\\ :]|$)/g, '<exe>')
  .replace(/127\.0\.0\.1:\d+/g, '<addr>').replace(/eyJ[\w.-]+/g, '<jwt>')
  .replace(/ at (?:[\w.<>:\\/-]+ \()?(?:<eval>|<input>|[^\s"]*pb\.js):\d+:\d+(?:\(\d+\))?\)?/g, ' at <pos>')
  .replaceAll('json: unable to', 'json: cannot');

const dir = mkdtempSync(join(tmpdir(), 'rare-js-'));
let server, fake;
try {
  const hooksDir = join(dir, 'hooks');
  mkdirSync(hooksDir);
  writeFileSync(join(hooksDir, 'a.pb.js'), hooks);
  writeFileSync(join(hooksDir, 'a.txt'), 'hello');
  server = await startServer(kind, { extraArgs: ['--hooksDir=' + hooksDir, '--hooksWatch=false'], env: { TZ: 'UTC' } });
  const su = new PocketBase(server.url);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  const run = async (block) => {
    const end = block.indexOf('\n');
    const name = block.slice(0, end).trim();
    if (only && !only.includes(name)) return;
    const [out, err] = [server.stdout().length, server.stderr().length];
    const res = await fetch(server.url + '/run', {
      method: 'POST', headers: { 'content-type': 'application/json', authorization: su.authStore.token }, body: JSON.stringify({ code: block.slice(end + 1) }),
      signal: AbortSignal.timeout(20000),
    });
    const text = await res.text();
    let lines;
    try { lines = JSON.parse(text).out; } catch { /* a case wrote to the response itself */ }
    if (lines) for (const l of lines) console.log(mask(name + ' / ' + l));
    else {
      console.log(mask(name + ': ' + res.status + ' ' + text.trimEnd()));
      if (res.status === 500) console.log(mask((await (await fetch(server.url + '/partial')).text()).split('\n').filter(Boolean).map((l) => name + ' / ' + l).join('\n')));
    }
    await new Promise((r) => setTimeout(r, 25));
    if (server.stdout().length > out) console.log(mask(name + ' stdout ' + JSON.stringify(server.stdout().slice(out))));
    if (server.stderr().length > err) console.log(mask(name + ' stderr ' + JSON.stringify(server.stderr().slice(err))));
  };
  const blocks = cases.split(/^### /m).slice(1);
  // $app.execute() ends the app, so it comes last
  const last = blocks.filter((b) => b.startsWith('execute'));
  for (const b of blocks) if (!last.includes(b)) await run(b);

  if (!only || only.includes('realtime')) {
    const abort = new AbortController();
    const stream = (await fetch(server.url + '/api/realtime', { signal: abort.signal })).body.getReader();
    await stream.read();
    console.log('realtime / ' + (await (await fetch(server.url + '/clients')).text()));
    abort.abort();
  }

  if (!only || only.includes('oauth2')) {
    fake = await startOAuth2();
    await su.collections.update('users', { oauth2: { enabled: true, providers: [{ name: 'github', clientId: 'id-1', clientSecret: 'secret-1', authURL: fake.url + '/github/authorize', tokenURL: fake.url + '/github/token', userInfoURL: fake.url + '/github/userinfo' }] } });
    const userinfo = { status: 200, body: { id: 701, login: 'octo', name: 'Octo', email: 'octo@example.test', avatar_url: '' } };
    for (const c of ['c-1', 'tok-2']) fake.code(c, { userinfo, token: { body: { access_token: 'at-' + c, token_type: 'bearer', refresh_token: 'rt', expires_in: 3600, custom: 'cu' } } });
    const mark = server.stdout().length;
    const res = await fetch(server.url + '/api/collections/users/auth-with-oauth2', {
      method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ provider: 'github', code: 'c-1', codeVerifier: 'v', redirectURL: 'http://localhost/cb' }),
    });
    await new Promise((r) => setTimeout(r, 50));
    for (const l of server.stdout().slice(mark).split('\n')) if (l.includes('| ')) console.log(mask('oauth2 ' + l.slice(l.indexOf('| ')).replaceAll(fake.url, '<fake>')));
    console.log('oauth2 => ' + res.status);
  }
  for (const b of last) await run(b);
} finally {
  await server?.stop();
  await fake?.stop?.();
  await fake?.close?.();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit(0);
