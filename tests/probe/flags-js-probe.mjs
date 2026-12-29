// The flags of a script's own command (pflag's FlagSet, Value and Flag as goja shows them), one line per case:
// every flag type set to every kind of text, twice, because the second text adds to a list or a map; the list values'
// append, replace and getSlice; default values of every JavaScript kind; the help's words; arguments in every form, with
// unknown, deprecated and renamed flags; a Flag's and a Command's own fields; and the shell completion scripts of a tree
// of commands, cobra's first bash script included. rare-js-probe.mjs has each member once; this one has the odd values.
// Usage: node tests/probe/flags-js-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const hooks = String.raw`
routerAdd("POST", "/run", (e) => {
  const sorted = (x, depth) => {
    if (depth > 10 || x === null || typeof x !== "object") return x
    if (Array.isArray(x)) return Array.from(x, (y) => sorted(y, depth + 1))
    return Object.fromEntries(Object.keys(x).sort().map((k) => [k, sorted(x[k], depth + 1)]))
  }
  const S = (v) => {
    if (v === undefined) return "undefined"
    if (typeof v === "function") return "function/" + v.length
    if (typeof v === "number") return Object.is(v, -0) ? "-0" : String(v)
    try { return typeof v === "string" ? JSON.stringify(v) : JSON.stringify(sorted(JSON.parse(JSON.stringify(v)), 0)) } catch (err) { return typeof v + " " + String(v) }
  }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "ok" : S(v) } catch (err) { return "throws " + String(err) } }
  // Go prints a map of numbers in any order
  const text = (v) => { const s = v.string(); return s[0] === "[" && /^stringToInt/.test(v.type()) ? "[" + s.slice(1, -1).split(",").sort().join(",") + "]" : s }
  // a flag that may not be there: the engines word their own errors differently
  const look = (f, name) => f.lookup(name) || { value: { string: () => "none", type: () => "none" }, defValue: "none" }
  const make = (options) => new Command({ use: "x", silenceErrors: true, silenceUsage: true, run: () => {}, ...options })
  const out = []
  try { new Function("e", "S", "T", "text", "make", "look", "line", e.requestInfo().body.code)(e, S, T, text, make, look, (...a) => { out.push(a.join(" ")) }) } catch (err) { out.push("stopped: " + String(err)) }
  return e.string(200, out.join("\n"))
}, $apis.requireSuperuserAuth())
`;

const q = JSON.stringify;
const whole = ['0', '-0', '+5', '5', '007', '08', '0x1F', '0X1f', '0b101', '0o17', '1_000', '_1', '1__0', '1e3', '1.5', ' 5', '5 ', '', '-', '+', 'abc', '127', '128', '-128', '-129', '255', '256', '32767', '32768', '65535', '65536', '2147483647', '2147483648', '-2147483649', '4294967295', '4294967296', '9223372036854775807', '9223372036854775808', '-9223372036854775808', '-9223372036854775809', '18446744073709551615', '18446744073709551616', '-1', '٣', '5\n'];
const floats = ['0', '-0', '+1.5', '1e3', '1E-3', '.5', '5.', '.', 'NaN', 'nan', 'Inf', '-inf', '+Infinity', 'infinit', '1e400', '-1e400', '1e-400', '1e39', '3.4e38', '16777217', '0.1', '0x1p4', '0x1.8p1', '0x10', '1_0.5', '1e', ' 1', '1 ', '', '123456789', '1e21', '1e20', '0.000001', '0.0000001', '1,5'];
const durations = ['0', '1s', '1h2m3.5s', '-1.5h', '+5s', '1', '', '1d', '1ms', '1us', '1µs', '1μs', '1ns', '1s 2s', '9223372036854775807ns', '9223372036854775808ns', '-9223372036854775808ns', '1.s', '.5s', '.s', '1e3s', '3h-2m', '100h', '0.1ns', '1m60s', 's', ' 1s'];
const csv = ['a,b', 'a, b ', '"a,b",c', '"a""b"', 'a"b', '"a"b', '"a" ,b', '"a', 'a,', ',', '', '""', '"",""', 'a\nb', '"a\nb",c', '\n\na,b', 'a\r\n', '"x\r\ny"', 'é,✓', '" a "', "'a','b'", 'a,"b\nc"d', 'a,b"', '  ', '"a"\r\n"b"', '"a"\r', 'a\rb', '"a\n\nb', '\n', '`a`', 'a,"é"x', '\t', '"a",', '"a"\n"b'];
const pairs = ['a=1', 'a=1,b=2', 'a', 'a=', '=1', '=', 'a=b=c', '"a=1,2",b=3', 'a="1"', '"a=1"', 'a=1,a=2', '', 'a=1,b', 'a=1\nb=2', 'a=x,b=1', 'a=1.5', ' a = 1 ', 'a=1,', ',a=1', '"a=1","b=2"', '"a=1,b=2', 'a=9223372036854775808', 'a=0x10', 'é=5', '"a""b=1",c=2', 'a=1,b=2\n', "'a=1'"];
const numberLists = ['1,2', '1, 2', '1,,2', '', ',', '1,x', '1.5,2', '0x10,7', '-1,1', '1\n2', '"1",2', '1_0', '99999999999999999999', '2147483648', '1e3', 'NaN,Inf', '1s,2s', '1s, 2s', '1h,x', '0.1,0.25'];
const texts = {
  bool: ['true', 'TRUE', 'True', 'tRUE', 't', 'T', '1', '0', 'f', 'F', 'false', 'FALSE', 'yes', '', '2', ' true', 'on'], string: ['', ' a ', '"x"', 'é✓', 'a\nb', '\u0000'],
  int: whole, int8: whole, int16: whole, int32: whole, int64: whole, uint: whole, uint8: whole, uint16: whole, uint32: whole, uint64: whole, float32: floats, float64: floats, duration: durations,
  bytesHex: ['00ff', '0F', '0', 'zz', '', ' 0a ', '0g', 'é0', 'a b', '\u00adaa', '0x10'], bytesBase64: ['aGk=', 'aGk', 'a===', '', 'aGk=\n', 'aG k=', ' aGk= ', '-_==', 'aGk=x', '====', 'YQ==YQ=='],
  stringSlice: csv, stringArray: ['a,b', '', '"a"', 'a\nb'], intSlice: numberLists, int32Slice: numberLists, int64Slice: numberLists, uintSlice: numberLists, float32Slice: numberLists, float64Slice: numberLists,
  boolSlice: ['true,false', 't , f', '"true","0"', "'1','0'", '`true`', 'true,x', '', ',', 'true,', 'true\nfalse', ' true '], durationSlice: numberLists, stringToString: pairs, stringToInt: pairs, stringToInt64: pairs,
};
const defaults = { bool: 'false', string: '"d"', bytesHex: '[1]', bytesBase64: '[1]', stringSlice: '["d"]', stringArray: '["d"]', boolSlice: '[true]', stringToString: '{ d: "0" }', stringToInt: '{ d: 9 }', stringToInt64: '{ d: 9 }' };
const defaultOf = (type) => defaults[type] ?? (type.endsWith('Slice') ? '[9]' : '9');
const getter = (type) => `get${type[0].toUpperCase()}${type.slice(1)}`;
const good = { bool: 'true', string: 'z', duration: '7s', bytesHex: '07', bytesBase64: 'Bw==', boolSlice: 'false', durationSlice: '7s', stringToString: 'z=7', stringToInt: 'z=7', stringToInt64: 'z=7' };

const cases = {};
for (const [type, list] of Object.entries(texts))
  cases[`${type}: every text, then one more`] = `for (const s of ${q(list)}) { const f = make().flags(); f.${type}("v", ${defaultOf(type)}, "u"); const v = f.lookup("v").value; const a = T(() => f.set("v", s)), b = T(() => f.${getter(type)}("v")), c = JSON.stringify(text(v)), d = f.changed("v"); line(JSON.stringify(s), a, b, c, d, "|", T(() => f.set("v", ${q(good[type] ?? '7')})), T(() => f.${getter(type)}("v")), JSON.stringify(text(v)), v.type()) }`;
cases['time: every text'] = `for (const formats of [["2006-01-02"], ["02/01/2006 15:04", "2006-01-02T15:04:05Z07:00"], [], null, "2006", [5]]) for (const s of ["2024-01-02", "31/12/2024 23:59", "2024-01-02T03:04:05+02:00", " 2024-01-02 ", "x", "", "5"]) { const f = make().flags(); line(S(formats), JSON.stringify(s), T(() => { f.time("v", new DateTime("2020-01-01 00:00:00Z").time(), formats, "u"); return f.lookup("v").defValue }), T(() => f.set("v", s)), T(() => String(f.getTime("v"))), T(() => look(f, "v").value.string())) }`;
cases['count'] = `for (const args of [["-v"], ["-vvv"], ["--verbose"], ["--verbose=5"], ["-v=2"], ["-v", "-v", "--verbose=+1"], ["--verbose=x"], ["-vv", "3"], ["--verbose="]]) { const f = make().flags(); f.countP("verbose", "v", "u"); line(S(args), T(() => f.parse(args)), f.getCount("verbose"), S(f.args()), f.lookup("verbose").value.string(), f.lookup("verbose").defValue) }`;
cases['func and boolFunc'] = `for (const type of ["func", "boolFunc"]) for (const args of [["--v=1"], ["--v", "2"], ["--v"], ["-w", "3"], ["-w3"], ["--v=bad"], ["--v="], ["--w=1"]]) { const got = [], f = make().flags(); const call = (s) => { got.push(s); if (s === "bad") throw new Error("refused") }; f[type]("v", "u", call); f[type + "P"]("w", "w", "u", call); line(type, S(args), T(() => f.parse(args)), S(got), S(f.args()), typeof f.lookup("v").value, S(f.lookup("v").value)) }`;
cases['getters of another type'] = `const f = make().flags(); f.int("n", 1, "u"); f.string("s", "x", "u"); f.stringSlice("l", ["a"], "u"); for (const name of ["n", "s", "l", "none", ""]) for (const get of ["getInt", "getInt64", "getString", "getBool", "getStringSlice", "getStringArray", "getIntSlice", "getCount", "getDuration", "getStringToString", "getBytesHex", "getTime", "getFloat32", "getUint8"]) line(get, JSON.stringify(name), T(() => f[get](name)))`;

const lists = ['stringSlice', 'stringArray', 'intSlice', 'int32Slice', 'int64Slice', 'uintSlice', 'float32Slice', 'float64Slice', 'boolSlice', 'durationSlice'];
cases['append, replace and getSlice'] = `for (const type of ${q(lists)}) for (const [how, arg] of [["append", "3"], ["append", "a,b"], ["append", "true"], ["append", "2s"], ["append", ""], ["replace", ["1", "2"]], ["replace", ["true", "0"]], ["replace", ["1s"]], ["replace", ["1", "x"]], ["replace", []], ["replace", null], ["replace", "1"], ["replace", [1, null]], ["replace", new Set(["1"])]]) { const f = make().flags(); f[type]("v", type === "boolSlice" ? [true] : type.startsWith("string") ? ["d"] : [9], "u"); const v = f.lookup("v").value; line(type, how, S(arg), T(() => v[how](arg)), T(() => v.getSlice()), v.string(), T(() => f["get" + type[0].toUpperCase() + type.slice(1)]("v")), f.changed("v")) }`;
cases['what a flag gives back'] = `for (const type of ${q(Object.keys(texts))}) { const f = make().flags(); const p = f[type]("v", ${q(defaults)}[type] ? new Function("return " + ${q(defaults)}[type])() : type.endsWith("Slice") ? [9] : 9, "u"); line(type, typeof p, S(p), JSON.stringify(String(p)), T(() => f.set("v", ${q(good)}[type] || "7")), S(p), JSON.stringify(String(p)), T(() => p == f.lookup("v").value), Array.isArray(p)) }`;
const odd = ['null', 'undefined', '"5"', '"x"', '""', '1.9', '-1', '1e20', '18446744073709555712', '-18446744073709555712', 'NaN', 'true', '[]', '["1", 2, null]', '[1.5, "x"]', '{}', '{ a: 1, b: "x", c: null }', 'new Date(0)', 'new Set(["1", "2"])', 'new Map([["a", 1]])', '() => 1', 'Symbol("s")', 'new Uint8Array([1, 2])', '10n', 'new DateTime("2024-01-02 03:04:05Z")', 'new DateTime("2024-01-02 03:04:05Z").time()'];
// the engines show a date's zone and their own functions differently
const shownAlike = (type) => odd.filter((v) => !(type === 'string' && v === 'new Date(0)') && !(type.startsWith('stringTo') && v.includes('DateTime')));
for (const type of Object.keys(texts))
  cases[`${type}: every default`] = `for (const [shown, make1] of [${shownAlike(type).map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]) { const f = make().flags(); line(shown, T(() => { f.${type}("v", make1(), "u") }), T(() => f.${getter(type)}("v")), T(() => text(look(f, "v").value)), look(f, "v").defValue.length) }`;

cases['the words of the help'] = `const f = make().flags(); ${Object.keys(texts).map((t) => `f.${t}("${t}-a", ${defaultOf(t)}, "with a default"); f.${t}("${t}-b", ${{ stringToString: '{}', stringToInt: '{}', stringToInt64: '{}' }[t] ?? 'null'}, "without")`).join('; ')}
f.stringP("named", "n", "", "a \`file\` to read"); f.string("odd", "", "one \`tick"); f.stringP("quotes", "q", 'a"b', "in quotes"); f.string("lines", "", "first\\nsecond"); f.bool("on", true, "a switch that is on"); f.count("more", "count me")
f.string("maybe", "x", "without a value"); f.lookup("maybe").noOptDefVal = "y"; f.bool("maybe2", false, "a switch"); f.lookup("maybe2").noOptDefVal = "false"; f.int("maybe3", 1, "a number"); f.lookup("maybe3").noOptDefVal = "7"; f.count("maybe4", "a count"); f.lookup("maybe4").noOptDefVal = "+2"
f.stringP("old", "o", "", "an old one"); f.markDeprecated("old", "use --new"); f.stringP("letter", "l", "", "an old letter"); f.markShorthandDeprecated("letter", "write it out"); f.string("secret", "", "hidden"); f.markHidden("secret")
line(f.flagUsages()); for (const width of [0, 1, 20, 40, 60, 80, 200, -5]) { line("== " + width); line(f.flagUsagesWrapped(width)) }`;

const argumentLists = [[], ['-v'], ['-vn5'], ['-n5v'], ['-n=5'], ['-n', '5'], ['-nv'], ['-n'], ['-n='], ['--num'], ['--num='], ['--num', '-5'], ['--num=-5'], ['--num', '5', '--num', '6'], ['--', '-v'], ['-v', '--', '-v', '--'], ['-'], ['---x'], ['--=x'], ['--'], ['-h'], ['--help'], ['-vh'], ['-x'], ['-vx'], ['-xv'], ['-x=5', 'a'], ['-x', 'a', 'b'], ['--nope'], ['--nope=1', 'a'], ['--nope', 'a', '-v'], ['a', '-v', 'b'], ['--name', '--num=5'], ['--name='], ['-s', ''], ['-sé'], ['--name=é✓'], ['-é'], ['--é'], ['--verbose=x'], ['-v=false'], ['-v=x'], ['--verbose', 'false'], ['--old=1'], ['-o1'], ['-l1'], ['--letter=1'], ['-v5'], ['--NUM=5'], ['--num 5'], ['-n 5'], ['--opt'], ['--opt=z'], ['--opt', 'z'], ['-p'], ['-pz'], ['-p=z']];
const flags = `f.boolP("verbose", "v", false, "u"); f.intP("num", "n", 1, "u"); f.stringP("name", "s", "", "u"); f.stringP("old", "o", "", "u"); f.markDeprecated("old", "use --new"); f.stringP("letter", "l", "", "u"); f.markShorthandDeprecated("letter", "write it out"); f.stringP("opt", "p", "", "u"); f.lookup("opt").noOptDefVal = "given"`;
const state = `S(f.args()), f.nArg(), S(f.arg(0)), S(f.arg(5)), f.nFlag(), f.argsLenAtDash(), f.getBool("verbose"), f.getInt("num"), S(f.getString("name")), S(f.getString("opt"))`;
for (const [name, before] of Object.entries({ 'as they are': '', 'the first argument ends them': 'f.setInterspersed(false);', 'unknown ones dropped': 'f.parseErrorsAllowlist.unknownFlags = true;', 'unknown ones: 1': 'f.parseErrorsAllowlist = { unknownFlagsHandling: 1 };', 'unknown ones: 2': 'f.parseErrorsAllowlist = { unknownFlagsHandling: 2 };', 'unknown ones: 3': 'f.parseErrorsWhitelist = { unknownFlagsHandling: 3 };', 'in small letters': 'f.setNormalizeFunc((s, name) => name.toLowerCase());' }))
  cases[`arguments, ${name}`] = `const quiet = { out: [] }; for (const args of ${q(argumentLists)}) { const c = make(), f = c.flags(); ${flags}; ${before} f.setOutput(e.response); f.usage = () => {}; line(S(args), T(() => f.parse(args)), ${state}) }`;
cases['names made the same'] = `const f = make().flags(); f.string("One-Two", "a", "u"); f.stringP("three", "t", "b", "u"); f.set("three", "c"); f.markDeprecated("three", "old"); line(T(() => f.setNormalizeFunc((s, name) => name.replaceAll("-", "").toLowerCase()))); const names = []; f.visitAll((x) => { names.push(x.name) }); line(S(names), T(() => f.lookup("ONE-two").value.string()), T(() => f.set("ONETWO", "z")), T(() => f.getString("one-two")), T(() => f.normalizeFunc)); f.string("A-B", "", "u"); line(T(() => f.string("ab", "", "u")), T(() => f.getNormalizeFunc()(f, "X-Y"))); const made = []; f.visit((x) => { made.push(x.name) }); line(S(made)); line(T(() => f.setNormalizeFunc(() => "same")), T(() => f.setNormalizeFunc(null)), T(() => f.getNormalizeFunc()(f, "X-Y")), T(() => f.setNormalizeFunc(5)), T(() => { f.setNormalizeFunc((s, n) => null); return f.lookup("x") === null }))`;
cases['wrong definitions'] = `for (const define of [(f) => f.string("a", "", "u") && f.string("a", "", "u"), (f) => f.stringP("a", "ab", "", "u"), (f) => f.stringP("a", "é", "", "u"), (f) => { f.stringP("a", "x", "", "u"); f.stringP("b", "x", "", "u") }, (f) => f.string("", "", "u"), (f) => f.string("a b", "", "u"), (f) => f.string("-a", "", "u"), (f) => f.string("a=b", "", "u"), (f) => f.string(), (f) => f.string(5, 6, 7), (f) => f.markDeprecated("none", "x"), (f) => f.markHidden("none"), (f) => { f.string("a", "", "u"); f.markDeprecated("a", "") }, (f) => f.markShorthandDeprecated("none", "x"), (f) => { f.string("a", "", "u"); f.markShorthandDeprecated("a", "") }, (f) => f.set("none", "1"), (f) => f.setAnnotation("none", "k", ["v"]), (f) => f.changed("none"), (f) => f.addFlag(null), (f) => f.addFlag({}), (f) => f.addFlag("x"), (f) => f.addFlagSet(null), (f) => f.addFlagSet({}), (f) => f.lookup("none"), (f) => f.shorthandLookup(""), (f) => f.shorthandLookup("ab"), (f) => f.shorthandLookup("z"), (f) => f.parse(null), (f) => f.parse("x"), (f) => f.var(null, "a", "u"), (f) => f.var({}, "a", "u"), (f) => f.stringVar(null, "a", "", "u"), (f) => f.stringSliceVar([1], "a", ["b"], "u"), (f) => f.stringToStringVar({ a: 1 }, "a", { b: "c" }, "u"), (f) => f.visitAll(null), (f) => f.visitAll(5)]) { const f = make().flags(); line(String(define).replace(/\\s+/g, " "), T(() => define(f)), S(f.hasFlags()), f.flagUsages().length) }`;
const fields = { name: 1, shorthand: 1, usage: 1, value: 1, defValue: 1, changed: 1, noOptDefVal: 1, deprecated: 1, hidden: 1, shorthandDeprecated: 1, annotations: 1 };
for (const strict of [false, true])
  cases[`a flag's fields${strict ? ' in strict code' : ''}`] = `${strict ? '"use strict"; ' : ''}for (const field of ${q(Object.keys(fields))}) for (const [shown, make1] of [${['undefined', '"text"', '5', 'true', '{ a: ["1"] }', '{ a: "1", b: null, c: [1, null], d: 5 }', '["x"]', '() => 1'].map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]) { const f = make().flags(); f.stringP("v", "v", "d", "u"); const x = f.lookup("v"); line(field, shown, T(() => { x[field] = make1() }), T(() => field === "value" ? (x.value ? x.value.string() : "none") : x[field]), f.hasAvailableFlags()) }`;
cases['the settings of unknown flags'] = `for (const field of ["parseErrorsAllowlist", "parseErrorsWhitelist"]) for (const [shown, make1] of [["null", () => null], ["true", () => true], ["{}", () => ({})], ["both", () => ({ unknownFlags: 1, unknownFlagsHandling: "2" })], ["others", () => ({ unknownFlags: "", nope: 1 })], ["a list", () => [1]], ["its own", (f) => f[field]]]) { const f = make().flags(); f[field].unknownFlags = true; line(field, shown, T(() => { f[field] = make1(f) }), S(f.parseErrorsAllowlist), S(f.parseErrorsWhitelist)) }`;
cases['the output of a set'] = `const f = make().flags(); f.string("a", "b", "u"); f.setOutput(e.response); f.printDefaults(); line(T(() => f.output() === e.response), T(() => f.name()), T(() => f.init("named", 0)), T(() => f.name()), T(() => f.parse(["--zz"])), T(() => f.parsed()), T(() => f.sortFlags))`;

const commandFields = ['use', 'aliases', 'suggestFor', 'short', 'groupID', 'long', 'example', 'validArgs', 'validArgsFunction', 'args', 'argAliases', 'bashCompletionFunction', 'deprecated', 'annotations', 'version', 'persistentPreRun', 'preRun', 'run', 'runE', 'fParseErrWhitelist', 'completionOptions', 'traverseChildren', 'hidden', 'silenceErrors', 'silenceUsage', 'disableFlagParsing', 'disableAutoGenTag', 'disableFlagsInUseLine', 'disableSuggestions', 'suggestionsMinimumDistance'];
for (const strict of [false, true])
  cases[`a command's fields${strict ? ' in strict code' : ''}`] = `${strict ? '"use strict"; ' : ''}for (const field of ${q(commandFields)}) for (const [shown, make1] of [${['null', '"text"', '5', 'true', '{ a: "1", b: null }', '["x", 1, null]', '() => {}', 'new Set(["s"])'].map((v) => `[${q(v)}, () => (${v})]`).join(', ')}]) { const c = new Command({ use: "x" }); line(field, shown, T(() => { c[field] = make1() }), T(() => c[field])) }`;

// ---- completion scripts ----

const tree = `const root = new Command({ use: "my:app [args]", aliases: ["ma"], run: () => {}, bashCompletionFunction: "__own() { true; }", version: "1.0" })
root.persistentFlags().stringP("config", "c", "", "the config"); root.markPersistentFlagFilename("config", "json", "yaml"); root.persistentFlags().bool("quiet", false, "less"); root.flags().boolP("toggle", "t", false, "a switch"); root.flags().string("dir", "", "a folder"); root.markFlagDirname("dir"); root.flags().string("file", "", "a file"); root.markFlagFilename("file")
const serve = new Command({ use: "serve", short: "Serves \`it\`", aliases: ["start", "s"], validArgs: ["two\\tthe second", "one", "it's"], argAliases: ["uno", "due"], run: () => {} }); serve.flags().intP("port", "p", 80, "the port"); serve.markFlagRequired("port"); serve.flags().bool("force", false, "do it"); serve.markFlagRequired("force"); serve.flags().string("custom", "", "own words"); serve.markFlagCustom("custom", "__own custom")
serve.flags().string("sub", "", "a folder of folders"); serve.flags().setAnnotation("sub", "cobra_annotation_bash_completion_subdirs_in_dir", ["themes"]); serve.flags().string("sub2", "", "any folder"); serve.flags().setAnnotation("sub2", "cobra_annotation_bash_completion_subdirs_in_dir", []); serve.flags().string("hidden", "", "x"); serve.flags().markHidden("hidden"); serve.flags().string("gone", "", "x"); serve.flags().markDeprecated("gone", "no"); serve.flags().stringSlice("tags", [], "tags"); serve.flags().string("opt", "", "maybe"); serve.flags().lookup("opt").noOptDefVal = "x"
const db = new Command({ use: "db:tool", short: "Data" }); const dump = new Command({ use: "dump", hidden: false, validArgsFunction: () => [["a"], 4], run: () => {} }); dump.flags().string("name", "", "a name"); dump.registerFlagCompletionFunc("name", () => [["n1"], 4]); db.addCommand(dump, new Command({ use: "load", deprecated: "no longer", run: () => {} }), new Command({ use: "raw", disableFlagParsing: true, run: () => {} }), new Command({ use: "never", hidden: true, run: () => {} })); root.addCommand(serve, db, new Command({ use: "empty", short: "nothing to run" }))`;
for (const [name, call] of Object.entries({ 'bash, the first script': 'genBashCompletion(e.response)', 'bash, the second script': 'genBashCompletionV2(e.response, true)', 'bash, the second script without descriptions': 'genBashCompletionV2(e.response, false)', 'zsh': 'genZshCompletion(e.response)', 'fish': 'genFishCompletion(e.response, true)', 'PowerShell': 'genPowerShellCompletionWithDesc(e.response)' }))
  cases[`completion: ${name}`] = `${tree}\nroot.${call}`;
cases['completion: the first script of a command below'] = `${tree}\nserve.genBashCompletion(e.response)`;
cases['completion: the first script, all flags read where they stand'] = `${tree}\nroot.traverseChildren = true; root.genBashCompletion(e.response)`;
cases['completion: wrong annotations'] = `const c = make(); line(T(() => c.markFlagRequired("none")), T(() => c.markFlagFilename("none")), T(() => c.markFlagDirname("none")), T(() => c.markFlagCustom("none", "f")), T(() => c.markPersistentFlagRequired("none")), T(() => c.markPersistentFlagDirname("none")), T(() => c.markPersistentFlagFilename("none")), T(() => c.genBashCompletion(null)))`;

const dir = mkdtempSync(join(tmpdir(), `flags-probe-${kind}-`));
writeFileSync(join(dir, 'main.pb.js'), hooks);
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`] });
try {
  const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
  for (const [name, code] of Object.entries(cases)) {
    const res = await fetch(srv.url + '/run', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ code }), signal: AbortSignal.timeout(120_000) });
    console.log(`=== ${name}\n${(await res.text()).replace(/(GMT[+-]\d{4}) \([^)]*\)/g, '$1').replace(/\(<(?:eval|input)>:[\d:]+(?:\(\d+\))?\)/g, '(POSITION)')}`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
