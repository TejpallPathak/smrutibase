// Probe: how $os.cmd finds a program by its name (Go's exec.LookPath), with the environment of the server in other ways than
// usual: relative folders, quotes and gaps in PATH, the same program in two places, and on Windows other lists of endings
// (PATHEXT) and no current folder. Each environment is a server of its own, asked for the same names: what is found, the
// error, and what the program prints when it runs.
// Usage: node tests/probe/look-path-js-probe.mjs [pb|sb]
import { chmodSync, mkdirSync, mkdtempSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { delimiter, join } from 'node:path';
import { exePath, startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb', win = process.platform === 'win32';
process.env[kind === 'pb' ? 'POCKETBASE_EXE' : 'SMRUTIBASE_EXE'] = exePath(kind); // the current folder changes below
const W = realpathSync.native(mkdtempSync(join(tmpdir(), 'probe-look-')));
const special = win ? 'quoted;dir' : 'with space';
for (const d of ['cur', 'cur/rel', 'bin', 'bin/isdir.exe', 'bin2', 'hooks', special]) mkdirSync(join(W, d));
const tool = (path, mode = 0o755) => {
  const text = path.replace(/[/; ]/g, '_');
  writeFileSync(join(W, path), win ? `@echo off\r\necho ${text}\r\n` : `#!/bin/sh\necho ${text}\n`);
  if (!win) chmodSync(join(W, path), mode);
};
for (const p of ['cur/here.cmd', 'cur/here', 'cur/both.cmd', 'cur/both', 'bin/both.cmd', 'bin/both', 'cur/rel/inrel.cmd', 'cur/rel/inrel', 'bin/tool.cmd', 'bin/tool.xyz', 'bin/tool', 'bin/two.bat', 'bin/two.cmd', 'bin/with.dot.cmd', 'bin/with.dot',
  'bin2/tool.bat', 'bin2/only.xyz', `${special}/q.cmd`, `${special}/q`]) if (!win || /\.\w+$/.test(p)) tool(p);
for (const p of ['cur/noext', 'bin/noext']) tool(p, 0o644); // no ending on Windows, no right to run it elsewhere

const names = ['here', 'here.cmd', 'both', 'inrel', 'rel/inrel', ...(win ? ['rel\\inrel.cmd', 'C:cmd', 'cmd', 'cmd.exe'] : ['sh', '/bin/sh']), './rel/inrel', 'tool', 'tool.xyz', 'tool.cmd', 'TOOL', 'two', 'noext', 'with.dot', 'only', 'only.xyz', 'isdir',
  'isdir.exe', 'q', 'q.cmd', 'none', '', '.', '..', 'bin', 'tool ', ' tool', 'tool.', '<W>/bin/tool', '<W>/bin/none', '<W>/bin/isdir.exe', '<W>/bin/noext'];
writeFileSync(join(W, 'hooks', 'main.pb.js'), `
routerAdd('GET', '/look', (e) => e.json(200, ${JSON.stringify(names)}.map((name) => {
  const cmd = $os.cmd(name.replace('<W>', ${JSON.stringify(W)}));
  let ran;
  try { ran = 'prints ' + JSON.stringify(toString(cmd.output()).trim().slice(0, 40)); } catch (err) { ran = 'throws ' + String(err); }
  // the errors quote the name, with \\\\ for each \\
  return [name, cmd.path, String(cmd.err), ran].join(' | ').replaceAll(${JSON.stringify(W)}, '<W>').replaceAll(${JSON.stringify(JSON.stringify(W).slice(1, -1))}, '<W>');
})));
`);

const system = win ? join(process.env.SystemRoot, 'System32') : '/usr/bin' + delimiter + '/bin';
const path = (...dirs) => ({ PATH: [...dirs, system].join(delimiter) }), at = (...p) => join(W, ...p);
const environments = {
  usual: path(at('bin'), at('bin2')),
  'relative folders': path('rel', '.', at('bin')),
  'the current folder': path(at('cur'), at('bin')),
  'quotes, a gap and a separator at the end': path(`"${at(special)}"`, '', at('bin') + (win ? '\\' : '/'), at(special)),
  ...(win ? {
    'no endings': { ...path(at('bin2'), at('bin')), PATHEXT: '' }, 'other endings': { ...path(at('bin')), PATHEXT: 'XYZ;.cmd;;.EXE' }, 'only a separator as endings': { ...path(at('bin')), PATHEXT: ';' },
    'not in the current folder': { ...path(at('cur'), at('bin')), NoDefaultCurrentDirectoryInExePath: '1' },
  } : { 'no PATH': { PATH: '' } }),
};
// Windows has these names in any letter case, and Node would pass both on
for (const name of Object.keys(process.env)) if (/^(path|pathext|nodefaultcurrentdirectoryinexepath)$/i.test(name)) delete process.env[name];
process.chdir(at('cur'));
try {
  for (const [name, env] of Object.entries(environments)) {
    const srv = await startServer(kind, { extraArgs: [`--hooksDir=${at('hooks')}`, '--hooksWatch=false'], env: { ...(win ? { PATHEXT: '.COM;.EXE;.BAT;.CMD' } : {}), ...env } });
    try {
      console.log(`== ${name}`);
      for (const line of await (await fetch(srv.url + '/look')).json()) console.log(line);
    } finally {
      await srv.stop();
    }
  }
} finally {
  process.chdir(tmpdir());
  rmSync(W, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
