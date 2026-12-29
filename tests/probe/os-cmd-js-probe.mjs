// $os.cmd in JS hooks beyond running a program: pipes to and from it, files as its input and output, a program that is
// killed, long error output (Go keeps the beginning and the end), odd exit codes, environments and arguments, how a
// program's name is looked up, and every use in the wrong order with Go's error for it (os/exec, os.Process,
// os.ProcessState, exec.Error, exec.ExitError). os-js-probe.mjs has the usual cases.
// The programs are this script itself with other arguments ("child"), and small scripts of the system's shell.
// Usage: node tests/probe/os-cmd-js-probe.mjs pb|sb
import { chmodSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

if (process.argv[2] === 'child') {
  const [what, ...args] = process.argv.slice(3), write = (stream, text) => new Promise((r) => stream.write(text, r));
  const input = async () => { const parts = []; for await (const d of process.stdin) parts.push(d); return Buffer.concat(parts).toString(); };
  if (what === 'exit') process.exit(Number(args[0]));
  if (what === 'args') await write(process.stdout, JSON.stringify([process.argv0 === process.execPath ? '<node>' : process.argv0, ...args]));
  if (what === 'env') await write(process.stdout, JSON.stringify(args.map((n) => process.env[n] ?? null)));
  if (what === 'upper') await write(process.stdout, (await input()).toUpperCase());
  if (what === 'both') { await write(process.stdout, 'one\n'); await write(process.stderr, 'two\n'); await write(process.stdout, 'three\n'); }
  if (what === 'bytes') await write(process.stdout, Buffer.from([0, 255, 10, 200]));
  if (what === 'long') { await write(process.stderr, args[1].repeat(Number(args[0])) + 'END'); process.exitCode = 4; }
  if (what === 'wait') { await write(process.stdout, 'ready\n'); setInterval(() => {}, 1000); }
  if (what === 'fd') { const { readFileSync } = await import('node:fs'); await write(process.stdout, readFileSync(Number(args[0]), 'utf8')); }
} else {
  const { startServer } = await import('../lib/servers.mjs');
  const win = process.platform === 'win32', me = fileURLToPath(import.meta.url);
  const W = realpathSync.native(mkdtempSync(join(tmpdir(), 'probe-cmd-')));
  const tool = (path, text, mode = 0o755) => { writeFileSync(join(W, path), win ? `@echo off\r\n${text}\r\n` : `#!/bin/sh\n${text}\n`); if (!win) chmodSync(join(W, path), mode); };
  for (const d of ['bin', 'bin/folder', 'sub', 'hooks']) mkdirSync(join(W, d));
  writeFileSync(join(W, 'a.txt'), 'from a file');
  const say = (text) => (win ? `echo ${text} %*` : `echo ${text} "$@"`);
  tool(win ? 'bin/ptool.cmd' : 'bin/ptool', say('ptool'));
  tool(win ? 'bin/two.bat' : 'bin/two', say('two bat'));
  if (win) { tool('bin/two.cmd', say('two cmd')); tool('bin/dot.name.cmd', say('dot')); writeFileSync(join(W, 'bin', 'noext'), 'x'); }
  tool(win ? 'here.cmd' : 'here', say('here'));
  tool(win ? 'sub/below.cmd' : 'sub/below', say('below'));
  writeFileSync(join(W, 'bin', 'plain.txt'), 'x');
  if (!win) { tool('bin/noright', say('no'), 0o644); writeFileSync(join(W, 'bin', 'nohead'), 'echo nohead\n'); chmodSync(join(W, 'bin', 'nohead'), 0o755); }

  writeFileSync(join(W, 'hooks', 'cmd.pb.js'), String.raw`
routerAdd("POST", "/cmd", (e) => {
  const { W, node, me, code } = e.requestInfo().body
  const child = (...args) => $os.cmd(node, me, "child", ...args)
  const S = (v) => { if (v === null || v === undefined) return String(v); try { return typeof v === "object" ? JSON.stringify(v) : String(v) } catch (err) { return "(json: " + err + ")" } }
  const T = (fn) => { try { const v = fn(); return v === undefined ? "ok" : S(v) } catch (err) { return "throws " + String(err) } }
  const state = (c) => c.processState === null ? "no state" : [String(c.processState), c.processState.exitCode(), c.processState.success(), c.processState.exited()].join(" / ")
  const all = (list) => list.join("\n    ")
  let out
  try { out = String(new Function("W", "node", "child", "S", "T", "state", "all", code)(W, node, child, S, T, state, all)) } catch (err) { out = "throws " + String(err) }
  return e.string(200, out)
}, $apis.requireSuperuserAuth())
`);

  const cases = {
    // pipes
    'stdinPipe': 'const c = child("upper"), p = c.stdinPipe(), o = c.stdoutPipe(); c.start(); const n = p.write([97, 98]); p.write("cd"); p.close(); const s = toString(o); c.wait(); return all([Object.keys(p).join(), n, s, state(c)])',
    'stdinPipe closed twice, written after': 'const c = child("upper"), p = c.stdinPipe(); c.start(); return all([T(() => p.close()), T(() => p.close()), T(() => p.write("x")), T(() => c.wait())])',
    'pipes asked for twice': 'const c = child("exit", "0"); return all([T(() => typeof c.stdinPipe()), T(() => c.stdinPipe()), T(() => typeof c.stdoutPipe()), T(() => c.stdoutPipe()), T(() => typeof c.stderrPipe()), T(() => c.stderrPipe())])',
    'pipes after the start': 'const c = child("exit", "0"); c.start(); const r = [T(() => c.stdinPipe()), T(() => c.stdoutPipe()), T(() => c.stderrPipe())]; c.wait(); return all(r)',
    'output and combinedOutput after a pipe': 'const r = []; for (const m of ["output", "combinedOutput"]) for (const p of ["stdoutPipe", "stderrPipe"]) { const c = child("both"); c[p](); r.push(m + " after " + p + ": " + T(() => toString(c[m]()))) } return all(r)',
    'both pipes': 'const c = child("both"), o = c.stdoutPipe(), x = c.stderrPipe(); c.start(); const r = [S(toString(o)), S(toString(x)), T(() => c.wait()), T(() => toString(o))]; return all(r)',
    // one text, written in one go: a program that still writes when the pipe closes would fail or not, by chance
    'a pipe read in parts': 'const c = child("args", "x"), o = c.stdoutPipe(); c.start(); const b = [0, 0, 0]; const r = [T(() => o.read(b)), T(() => o.close()), T(() => o.close()), T(() => o.read(b))]; c.wait(); return all(r)',
    'a pipe of a program that is not there': 'const c = $os.cmd("no-such-program"), o = c.stdoutPipe(); return all([T(() => c.start()), T(() => toString(o)), T(() => c.wait())])',
    // files
    'a file as input': 'const f = $os.openInRoot(W, "a.txt"); try { const c = child("upper"); c.stdin = f; return S(toString(c.output())) } finally { f.close() }',
    'a file as output': 'const r = $os.openRoot(W), f = r.create("out.txt"); try { const c = child("both"); c.stdout = f; c.stderr = f; return all([T(() => c.run()), T(() => c.stdout === null ? "null" : typeof c.stdout), S(toString(r.readFile("out.txt")))]) } finally { f.close(); r.close() }',
    'a closed file as input': 'const f = $os.openInRoot(W, "a.txt"); f.close(); const c = child("upper"); c.stdin = f; return T(() => c.run())',
    'output with stderr set': 'const r = $os.openRoot(W), f = r.create("err.txt"); try { const c = child("long", "3", "x"); c.stderr = f; return all([T(() => c.output()), S(toString(r.readFile("err.txt")))]) } finally { f.close(); r.close() }',
    'combinedOutput with one set': 'const r = $os.openRoot(W), f = r.create("one.txt"); try { const a = child("both"), b = child("both"); a.stdout = f; b.stderr = f; return all([T(() => a.combinedOutput()), T(() => b.combinedOutput())]) } finally { f.close(); r.close() }',
    'extra files': 'const f = $os.openInRoot(W, "a.txt"); try { const c = child("fd", "3"); c.extraFiles = [f]; return all([c.extraFiles.length, T(() => toString(c.output()))]) } finally { f.close() }',
    'extra files that are none': 'const c = child("exit", "0"); return all([T(() => { c.extraFiles = [1] }), T(() => { c.extraFiles = "x" }), T(() => { c.extraFiles = null }), T(() => c.run())])',
    'bytes': 'return S(child("bytes").output())',
    // the end
    'exit codes': 'return all([0, 1, 2, 255, 256, 257, 65535, 65536, 1000000, -1, -1073741819].map((n) => { const c = child("exit", String(n)); return n + ": " + T(() => c.run()) + " | " + state(c) }))',
    'a killed program': 'const c = child("wait"), o = c.stdoutPipe(); c.start(); const b = [0, 0, 0, 0, 0, 0]; o.read(b); const p = c.process; return all([p.pid === undefined, T(() => p.kill()), T(() => c.wait()), state(c), T(() => p.kill()), T(() => p.wait()), T(() => p.signal(null))])',
    'the state of a killed program': 'const c = child("wait"), o = c.stdoutPipe(); c.start(); o.read([0]); c.process.kill(); try { c.wait() } catch (err) { const s = c.processState, w = s.sys(); return all([Object.keys(s).join(), Object.keys(w).join(), w.exited(), w.signaled(), w.exitStatus(), String(w.signal()), w.stopped(), w.continued(), w.coreDump(), String(w.stopSignal()), w.trapCause(), Object.keys(err.value).join(), err.value.exitCode(), S(err.value.stderr)]) }',
    'process.wait instead of cmd.wait': 'const c = child("exit", "7"); c.start(); const s = c.process.wait(); return all([String(s), s.exitCode(), s.pid() === c.process.pid, c.processState === null, T(() => c.wait())])',
    'release': 'const c = child("exit", "0"); c.start(); const p = c.process; return all([T(() => p.release()), p.pid > 0, T(() => p.wait()), T(() => p.kill())])',
    'signals that are none': 'const c = child("wait"), o = c.stdoutPipe(); c.start(); o.read([0]); const r = [T(() => c.process.signal(9)), T(() => c.process.signal("kill")), T(() => c.process.signal({}))]; c.process.kill(); r.push(T(() => c.wait())); return all(r)',
    'times and usage': 'const c = child("exit", "0"); c.run(); const s = c.processState, u = s.sysUsage(); return all([typeof s.systemTime(), typeof s.userTime(), s.userTime() >= 0, Object.keys(u).join(), T(() => s.userTime().string() !== "")])',
    'long error output': 'return all([[10, "x"], [32765, "x"], [32766, "x"], [65533, "x"], [65534, "x"], [100000, "x"], [40000, "é"]].map(([n, t]) => { try { child("long", String(n), t).output(); return "no error" } catch (err) { const s = toString(err.value.stderr); return n + t + ": " + s.length + " " + S(s.replace(/x{20,}/g, (m) => "<" + m.length + " x>").replace(/é{20,}/g, (m) => "<" + m.length + " é>")) } }))',
    // the wrong order
    'start twice': 'const c = child("exit", "0"); return all([T(() => c.start()), T(() => c.start()), T(() => c.wait()), T(() => c.wait()), T(() => c.start()), T(() => c.output())])',
    'an error of its own': 'const c = child("exit", "0"), bad = $os.cmd("no-such-program"); c.err = bad.err; const r = [T(() => c.run()), String(c.err)]; c.err = null; r.push(T(() => c.run()), T(() => { c.err = "x" })); return all(r)',
    'fields of the wrong kind': 'const c = child("exit", "0"); return all([T(() => { c.path = 5; return c.path }), T(() => { c.args = "x"; return c.args }), T(() => { c.args = [1, null, "b"]; return c.args }), T(() => { c.env = 5; return c.env }), T(() => { c.dir = {}; return c.dir }), T(() => { c.waitDelay = "x"; return String(c.waitDelay) }), T(() => { c.waitDelay = 1500000000; return String(c.waitDelay) }), T(() => { c.process = 1 }), T(() => { c.processState = 1 }), T(() => { c.stdin = 1 }), T(() => { c.cancel = 1 })])',
    'cancel': 'const c = child("exit", "0"); c.cancel = () => {}; return all([T(() => c.start()), typeof c.cancel])',
    'no program at all': 'const c = $os.cmd(""); return all([T(() => c.run()), S(c.args), c.path])',
    // arguments and the environment
    'the name in args': 'const c = child("args", "x"); c.args = ["another name", ...c.args.slice(1)]; return toString(c.output())',
    'no args': 'const c = child("args", "x"); c.args = []; c.stdin = $filesystem.fileFromBytes("process.stdout.write(\\"from stdin\\")", "a.js").reader.open(); return toString(c.output())',
    'another path': 'const c = $os.cmd("no-such-program", ...child("args", "y").args.slice(1)); c.path = node; const r = [T(() => c.run())]; c.err = null; r.push(T(() => toString(c.output()))); return all(r)',
    'arguments': 'return toString(child("args", "a b", "", "\\"", "\\\\", "a\\\\\\"b", "c\\\\\\\\ d", "ä€😀", "*", "$HOME", "%PATH%", "a\\tb", "a\\nb").output())',
    'a zero in an argument': 'return T(() => child("args", "a\\u0000b").run())',
    'an environment': 'const c = child("env", "A", "a", "B", "EMPTY", "NOEQ", "SPACE"); c.env = ["A=1", "B=x=y", "A=3", "EMPTY=", "NOEQ", "SPACE= s ", "=odd", ""]; return all([toString(c.output()), S(c.environ().filter((x) => !/^systemroot=/i.test(x)))])',
    'an environment with other letters': 'const c = child("env", "Key", "KEY"); c.env = ["Key=1", "KEY=2", "key=3"]; return all([toString(c.output()), S(c.environ().filter((x) => !/^systemroot=/i.test(x)))])',
    'a zero in the environment': 'const c = child("env", "A"); c.env = ["A=1\\u0000B=2", "C=3"]; return T(() => toString(c.output()))',
    'an empty environment': 'const c = child("env", "PATH", "X"); c.env = []; return all([S(c.env), T(() => JSON.parse(toString(c.output())).map((v) => v === null))])',
    'the folder in the environment': 'const c = child("env", "PWD"); c.dir = "sub"; return S(c.environ().filter((x) => x.startsWith("PWD=")))',
    // names
    'looking up names': `return all(${JSON.stringify(['ptool', 'ptool.cmd', 'PTOOL', 'two', 'two.bat', 'dot.name', 'noext', 'plain.txt', 'plain', 'folder', 'here', 'here.cmd', './here', '.\\here', './here.cmd', 'sub/below', 'sub\\below', '../here', 'noright', 'nohead', 'bin/ptool', ' ptool', 'ptool ', '.', '..', '/', 'W/here', 'W/bin/ptool', 'W/bin/noext', 'W/bin/folder', 'W/none/x'])}.map((n) => { const c = $os.cmd(n.replace(/^W/, W), "arg"); return n + ": " + c.path + " | " + T(() => toString(c.output()).trim()) }))`,
    'names from another folder': 'return all(["below", "./below", "sub/below", "here", "./here"].map((n) => { const c = $os.cmd(n); c.dir = "sub"; return n + ": " + c.path + " | " + T(() => toString(c.output()).trim()) }))',
    'the errors': 'const out = []; for (const n of ["no-such-program", "here", W + "/none", "plain.txt"]) { const c = $os.cmd(n); if (c.err === null) { out.push(n + ": none"); continue } out.push(n + ": " + S(c.err) + " " + T(() => Object.keys(c.err).join()) + " " + T(() => c.err.name) + " " + T(() => String(c.err.err)) + " " + T(() => c.err.unwrap()) + " " + T(() => c.err.error())) } return all(out)',
    'as text': 'return all([String($os.cmd("ptool", "a b", "c")), String($os.cmd("no-such-program", "x")), $os.cmd(node).string() === node])',
  };

  const slashes = (s) => (win ? s.replaceAll('\\\\', '\\').replaceAll('\\', '/') : s);
  const mask = (s) => slashes(s).replaceAll(slashes(me), '<me>').replaceAll(slashes(W), '<W>').replaceAll(slashes(process.execPath), '<node>').replace(/<W>\/BIN\//g, '<W>/bin/');
  process.chdir(W); // the server works in this folder
  const srv = await startServer(process.argv[2] ?? 'pb', { extraArgs: [`--hooksDir=${join(W, 'hooks')}`], env: { PATH: [join(W, 'bin'), dirname(process.execPath), process.env.PATH].join(delimiter), Path: undefined } });
  try {
    const auth = await (await fetch(srv.url + '/api/collections/_superusers/auth-with-password', { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: srv.email, password: srv.password }) })).json();
    for (const [name, code] of Object.entries(cases)) {
      const res = await fetch(srv.url + '/cmd', { method: 'POST', headers: { 'content-type': 'application/json', authorization: auth.token }, body: JSON.stringify({ W, node: process.execPath, me, code }), signal: AbortSignal.timeout(120_000) });
      console.log(`${name}:\n    ${mask(await res.text())}`);
    }
  } finally {
    await srv.stop();
    process.chdir(tmpdir());
    rmSync(W, { recursive: true, force: true, maxRetries: 20, retryDelay: 50 });
  }
}
