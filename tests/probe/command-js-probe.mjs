// The methods and fields of a console command that a hooks file makes (new Command), on both servers: a tree of commands with
// flags, a hidden, a deprecated and a topic command, asked for everything a command can do: texts, flags, find and traverse,
// suggestions, groups, help and usage functions and templates, contexts, argument checks, the order of its functions, and the
// completion scripts it writes into files. Commands typed on the program's own command line are in extras-js-probe.mjs.
// Left out: a usage template that names a field that isn't there, which ends PocketBase (SmrutiBase answers with a 500), and a
// command added below itself, whose root has no end: it ends both programs.
// Usage: node tests/probe/command-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';

const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const lines = [], out = []
  const line = (...a) => { lines.push(a.map((x) => typeof x === "string" ? x : JSON.stringify(x)).join(" ")) }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "undefined" : JSON.stringify(v) } catch (err) { return "throws " + String(err).replace("unable to", "cannot") } }
  const app = new Command({ use: "app [flags]", short: "An app", long: "A long text\nabout it", version: "1.2.3", example: "  app one", aliases: ["a", "ap"], suggestFor: ["application"] })
  const one = new Command({ use: "one <file>", short: "The first", aliases: ["uno"], run: (cmd, args) => { out.push("one ran " + JSON.stringify(args) + " " + cmd.calledAs()) } })
  const two = new Command({ use: "two", short: "The second", run: (cmd, args) => { out.push("two ran") } })
  const sub = new Command({ use: "sub", short: "Below two", deprecated: "use one", run: () => { out.push("sub ran") } })
  const hid = new Command({ use: "hid", hidden: true, run: () => { out.push("hid ran") } })
  const topic = new Command({ use: "topic", short: "Only a topic" })
  two.addCommand(sub); app.addCommand(one, two, hid, topic)
  app.persistentFlags().bool("verbose", false, "more words"); app.flags().string("name", "x", "a name"); one.flags().int("count", 1, "how many"); one.flags().boolP("force", "f", false, "do it"); two.persistentFlags().string("deep", "", "for two")
  try { new Function("T", "line", "out", "app", "one", "two", "sub", "hid", "topic", e.requestInfo().body.code)(T, line, out, app, one, two, sub, hid, topic) } catch (err) { line("stopped: " + err) }
  return e.string(200, lines.join("\n"))
}, $apis.requireSuperuserAuth())
`;

// a Go panic ends the whole request, so what may cause one is a case of its own
const cases = [
  ['what a command has', String.raw`
      [...["hasFlags","hasPersistentFlags","hasLocalFlags","hasInheritedFlags","hasAvailableFlags","hasAvailablePersistentFlags","hasAvailableLocalFlags","hasAvailableInheritedFlags","hasSubCommands","hasAvailableSubCommands","hasHelpSubCommands","hasParent","hasExample","hasAlias","isAvailableCommand","isAdditionalHelpTopicCommand","runnable"]].forEach((m) => line(m, T(() => [app, one, two, sub, hid, topic].map((c) => c[m](...(m === "hasAlias" ? ["uno"] : []))))))`],
  ['its texts', String.raw`
      [...["commandPath","name","nameAndAliases","useLine","usageString","calledAs","errPrefix","displayName","commandPathPadding","namePadding","usagePadding"]].forEach((m) => line(m, T(() => [app, one, two, sub].map((c) => c[m]()))))`],
  ['its flags', String.raw`
      [...["flags","persistentFlags","localFlags","inheritedFlags","nonInheritedFlags","localNonPersistentFlags"]].forEach((m) => line(m, T(() => [app, one, two, sub].map((c) => { const n = []; c[m]().visitAll((f) => { n.push(f.name) }); return n }))))`],
  ['one flag', String.raw`
      line(T(() => [one.flag("count").usage, one.flag("verbose").name, one.flag("nope"), app.flag("name").defValue, one.persistentFlags().lookup("x")]))`],
  ['find and traverse', String.raw`
      for (const a of [[], ["one"], ["uno", "x"], ["two", "sub"], ["nope"], ["two", "nope"], ["--verbose", "one"], ["one", "--count", "2"], ["one", "--nope"], ["ap"], ["hid"]]) { line("find", JSON.stringify(a), T(() => { const [c, rest] = app.find(a); return [c.name(), rest] }));
      line("traverse", JSON.stringify(a), T(() => { const [c, rest] = app.traverse(a); return [c.name(), rest] })) }`],
  ['suggestions', String.raw`
      for (const s of ["on", "tw", "application", "hod", "", "onee", "TWO"]) line("suggestionsFor", s, T(() => app.suggestionsFor(s)), T(() => { app.suggestionsMinimumDistance = 3; return app.suggestionsFor(s) }))`],
  ['its parents 1', String.raw`
      line(T(() => { const n = []; sub.visitParents((c) => { n.push(c.name()) }); return n }))`],
  ['its parents 2', String.raw`
      line(T(() => sub.visitParents(null)))`],
  ['its parents 3', String.raw`
      line(T(() => sub.visitParents(() => { throw new Error("stop") })))`],
  ['commands taken out', String.raw`
      line(T(() => { app.removeCommand(two); return [app.commands().map((c) => c.name()), two.hasParent(), two.parent()] }));
      line(T(() => { app.removeCommand(sub, one); return app.commands().map((c) => c.name()) }));
      line(T(() => { app.resetCommands(); return app.hasSubCommands() }))`],
  ['flags taken out', String.raw`
      line(T(() => { app.resetFlags(); const n = []; app.flags().visitAll((f) => { n.push(f.name) }); return [n, app.hasFlags(), app.hasPersistentFlags()] }))`],
  ['the commands and flags that cobra adds', String.raw`
      line(T(() => { app.initDefaultHelpCmd(); app.initDefaultCompletionCmd("one"); app.initDefaultHelpFlag(); app.initDefaultVersionFlag(); const n = []; app.flags().visitAll((f) => { n.push(f.name + "|" + f.usage + "|" + f.shorthand) }); return [app.commands().map((c) => c.name() + ": " + c.short), n] }))`],
  ['groups', String.raw`
      line(T(() => { app.addGroup({ id: "g", title: "Group G" }, { id: "h", title: "Group H" }); one.groupID = "g"; app.setHelpCommandGroupID("h"); app.setCompletionCommandGroupID("g"); return [app.groups(), app.containsGroup("g"), app.containsGroup("x"), app.allChildCommandsHaveGroup(), app.usageString()] }))`],
  ["a group that isn't there", String.raw`
      line(T(() => { one.groupID = "nope"; app.setArgs(["one"]); return app.execute() }))`],
  ['a help command of its own', String.raw`
      line(T(() => { app.setHelpCommand(new Command({ use: "assist", short: "My help", run: () => { out.push("assist") } })); app.setArgs(["assist"]); app.execute(); return [out, app.commands().map((c) => c.name())] }));
      line(T(() => { app.setHelpCommand(null); return 1 }))`],
  ['the prefix of errors', String.raw`
      line(T(() => { app.setErrPrefix("Oops:"); return [app.errPrefix(), one.errPrefix()] }))`],
  ['running it', String.raw`
      for (const a of [["one", "f", "-f", "--count", "3"], ["uno"], ["two", "sub"], ["hid"], ["topic"], [], ["nope"], ["one", "--nope"], ["one", "--count", "x"], ["--version"], ["one", "--", "-x"]]) line("execute", JSON.stringify(a), T(() => { app.silenceErrors = true; app.silenceUsage = true; app.setArgs(a); app.execute(); return [out, one.calledAs(), one.flags().getInt("count"), one.argsLenAtDash()] }), JSON.stringify(out))`],
  ['executeC', String.raw`
      line(T(() => { app.setArgs(["one", "z"]); app.silenceErrors = true; const c = app.executeC(); return [c.name(), out] }));
      line(T(() => { app.silenceErrors = true; app.silenceUsage = true; app.setArgs(["nope"]); return app.executeC() }))`],
  ['contexts', String.raw`
      line(T(() => { app.setArgs(["one"]); app.setContext(new Context(null, "k", "v")); app.execute(); return [app.context().value("k"), one.context() && one.context().value("k")] }));
      line(T(() => { app.setArgs(["one"]); app.executeContext(new Context(null, "k", "w")); return one.context().value("k") }));
      line(T(() => { app.setArgs(["two"]); return app.executeContextC(new Context(null, "k", "w")).name() }));
      line(T(() => app.executeContext(5)));
      line(T(() => new Command({ use: "q" }).context()))`],
  ['a usage function', String.raw`
      line(T(() => { app.setUsageFunc((c) => { out.push("usage of " + c.name()); return null }); app.usage(); one.usage(); return out }));
      line(T(() => { app.setUsageFunc((c) => { throw new Error("bad usage") }); return app.usage() }));
      line(T(() => { app.setUsageFunc(null); return app.usageString() }))`],
  ['a help function', String.raw`
      line(T(() => { app.setHelpFunc((c, args) => { out.push("help of " + c.name() + JSON.stringify(args)) }); app.help(); app.setArgs(["one", "--help"]); app.execute(); app.helpFunc()(two, ["a"]); return out }));
      line(T(() => { app.usageFunc(); app.setUsageFunc((c) => { out.push("u " + c.name()) }); app.usageFunc()(one); return out }))`],
  ['templates 1', String.raw`
      line(T(() => { app.setUsageTemplate("U {{.Name}} {{rpad .Use 12}}|{{trimRightSpace \"x  \"}}|{{appendIfNotPresent \"a b\" \"b\"}}|{{appendIfNotPresent \"a\" \"c\"}}|{{gt 3 2}}|{{gt \"4\" 5}}|{{eq .Name \"app\"}}{{range .Commands}} {{.Name}}{{end}}\n"); return [app.usageString(), app.usageTemplate()] }))`],
  ['templates 2', String.raw`
      line(T(() => { app.setHelpTemplate("H {{.Long | trimTrailingWhitespaces}} {{.HasParent}}"); return app.helpTemplate() }))`],
  ['templates 3', String.raw`
      line(T(() => { app.setVersionTemplate("V {{.Version}}"); return app.versionTemplate() }))`],
  ['templates 4', String.raw`
      line(T(() => { app.setUsageTemplate("{{"); return app.usageString() }))`],
  ['required flags and flag groups 1', String.raw`
      line(T(() => { one.flags().string("must", "", ""); one.markFlagRequired("must"); return one.validateRequiredFlags() }))`],
  ['required flags and flag groups 2', String.raw`
      line(T(() => { one.flags().string("a", "", ""); one.flags().string("b", "", ""); one.markFlagsMutuallyExclusive("a", "b"); one.parseFlags(["--a", "1", "--b", "2"]); return one.validateFlagGroups() }))`],
  ['required flags and flag groups 3', String.raw`
      line(T(() => { one.flags().string("a", "", ""); one.flags().string("b", "", ""); one.markFlagsRequiredTogether("a", "b"); one.parseFlags(["--a", "1"]); return one.validateFlagGroups() }))`],
  ['required flags and flag groups 4', String.raw`
      line(T(() => { one.flags().string("a", "", ""); one.flags().string("b", "", ""); one.markFlagsOneRequired("a", "b"); return one.validateFlagGroups() }))`],
  ['required flags and flag groups 5', String.raw`
      line(T(() => one.markFlagRequired("nope")))`],
  ['required flags and flag groups 6', String.raw`
      line(T(() => one.markFlagsMutuallyExclusive("nope", "count")))`],
  ['completion options and unknown flags', String.raw`
      line(T(() => { app.completionOptions = { disableDefaultCmd: true, hiddenDefaultCmd: true }; return [app.completionOptions.disableDefaultCmd, app.completionOptions.disableDescriptions, app.completionOptions.defaultShellCompDirective] }));
      line(T(() => { one.completionOptions = app.completionOptions; one.completionOptions.disableNoDescFlag = true; return [app.completionOptions.disableNoDescFlag, one.completionOptions] }));
      line(T(() => { app.completionOptions.setDefaultShellCompDirective(4); return app.completionOptions.defaultShellCompDirective }));
      line(T(() => { app.completionOptions = 5; return 1 }));
      line(T(() => { app.fParseErrWhitelist = { unknownFlags: true }; app.setArgs(["--zzz", "one"]); app.execute(); return [app.fParseErrWhitelist, out] }))`],
  ['checking arguments', String.raw`
      line(T(() => { one.args = (cmd, args) => { if (args.length != 1) throw new Error("one file, please") }; return one.validateArgs(["a", "b"]) }), T(() => one.validateArgs(["a"])), T(() => { one.args = null; return one.validateArgs(["a", "b"]) }));
      line(T(() => { app.silenceErrors = true; app.silenceUsage = true; one.args = () => new Error("returned"); app.setArgs(["one"]); return app.execute() }))`],
  ['functions that fail, and their order', String.raw`
      line(T(() => { one.runE = (cmd, args) => { throw new BadRequestError("bad", {}) }; app.silenceErrors = true; app.silenceUsage = true; app.setArgs(["one"]); app.execute() }));
      line(T(() => { for (const k of ["persistentPreRun", "preRun", "run", "postRun", "persistentPostRun"]) one[k] = () => { out.push(k) }; app.setArgs(["one"]); app.execute(); return out }));
      line(T(() => { one.preRunE = () => { throw new Error("pre") }; app.silenceErrors = true; app.silenceUsage = true; app.setArgs(["one"]); try { app.execute() } finally { out.push("end") } }), JSON.stringify(out))`],
  ['rarer fields', String.raw`
      line(T(() => { const b = new Command({ use: "b", annotations: { x: "y" }, validArgs: ["aa", "ab\tdesc"], argAliases: ["ac"], bashCompletionFunction: "f", disableAutoGenTag: true, disableFlagParsing: true, disableFlagsInUseLine: true, disableSuggestions: true, traverseChildren: true, suggestionsMinimumDistance: 2 }); return [b.annotations, b.validArgs, b.argAliases, b.bashCompletionFunction, b.disableAutoGenTag, b.disableFlagParsing, b.disableFlagsInUseLine, b.disableSuggestions, b.traverseChildren, b.suggestionsMinimumDistance, b.useLine()] }));
      line(T(() => { const b = new Command({ use: "b", disableFlagParsing: true, run: (c, a) => { out.push(a) } }); b.setArgs(["--x", "-y"]); b.execute(); return out }));
      line(T(() => { app.traverseChildren = true; app.setArgs(["--name", "q", "one"]); app.execute(); return [out, app.flags().getString("name")] }))`],
  ["commands that can't be added 1", String.raw`
      line(T(() => app.addCommand(app)))`],
  ["commands that can't be added 2", String.raw`
      line(T(() => app.addCommand(null)))`],
  ["commands that can't be added 3", String.raw`
      line(T(() => app.addCommand(5)))`],
  ["commands that can't be added 4", String.raw`
      line(T(() => [app.commands()[0] === one, one.parent() === app, sub.root() === app, app.parent()]))`],
  ['completion scripts in files', String.raw`
      for (const m of ["genBashCompletionFile", "genZshCompletionFile", "genZshCompletionFileNoDesc", "genPowerShellCompletionFile", "genPowerShellCompletionFileWithDesc", "genFishCompletionFile", "genBashCompletionFileV2"]) line(m, T(() => { const f = $os.tempDir() + "/try-" + $security.randomStringWithAlphabet(8, "abc") + ".txt"; app[m](f, ...(m.includes("Fish") || m.includes("V2") ? [true] : [])); const s = toString($os.readFile(f)); $os.remove(f); return [s.length, $security.md5(s)] }));
      line(T(() => app.genBashCompletionFile("/no/such/folder/x")).replace(/open .*: /, "open: "))`],
];

const dir = mkdtempSync(join(tmpdir(), `command-js-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const post = (path, body, token) => fetch(srv.url + path, { method: 'POST', headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
  const { token } = await (await post('/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json();
  for (const [name, code] of cases) {
    const res = await post('/run', { code }, token);
    console.log(`== ${name}${res.status === 200 ? '' : ` (${res.status})`}\n${await res.text()}`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
