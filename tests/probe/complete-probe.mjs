// Probe: cobra's hidden __complete and __completeNoDesc commands (B22), which shell completion scripts call: the
// completions for the words typed so far, one per line (with a tab and the description unless NoDesc), then
// ":<directive>", and "Completion ended with directive: ..." on stderr. Prints one line per case; run it with pb and
// sb and diff the outputs.
// Usage: node tests/probe/complete-probe.mjs [pb|sb]
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { basename, join } from 'node:path';
import { exePath } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'pb';
const exe = exePath(kind);
const work = mkdtempSync(join(tmpdir(), `${kind}-complete-`));
const name = basename(exe).replace(/\.exe$/, '');
// The descriptions are each program's own help texts (SmrutiBase's name its own data folder and engine), and
// PocketBase's self-update command has no counterpart (releases are private), so both are masked: the probe compares
// the names, the flags, their order and the directives.
const flagLine = /^(\s+(?:-\w, )?--[\w-]+(?:\[=true\|false\])?(?: \w+)?)\s.*$/;
const maskUsage = (s) => s.replace(/(Global Flags:\n)([\s\S]*?)\n\n/, (_, head, block) =>
  head + block.split('\n').map((l) => l.match(flagLine)?.[1]).filter(Boolean).join('\n') + '\n\n');
const mask = (s) => maskUsage(s.split(exe).join('<exe>').split(work).join('<work>').split(name).join('<name>')
  .replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d/g, '<time>'))
  .replace(/^([^\s:][^\t\n]*)\t[^\n]*$/gm, '$1\t<desc>');

const cases = [
  ['root, empty word', ['__complete', '']],
  ['root, no word', ['__complete']],
  ['root, "s"', ['__complete', 's']],
  ['root, "su"', ['__complete', 'su']],
  ['root, "x"', ['__complete', 'x']],
  ['root, "-"', ['__complete', '-']],
  ['root, "--"', ['__complete', '--']],
  ['root, "--d"', ['__complete', '--d']],
  ['root, "--dir="', ['__complete', '--dir=']],
  ['root, after --dir', ['__complete', '--dir', '']],
  ['root, after --dev', ['__complete', '--dev', '']],
  ['serve, empty word', ['__complete', 'serve', '']],
  ['serve, "-"', ['__complete', 'serve', '-']],
  ['serve, "--h"', ['__complete', 'serve', '--h']],
  ['serve, "--http="', ['__complete', 'serve', '--http=']],
  ['serve, after --http', ['__complete', 'serve', '--http', '']],
  ['serve, after --origins', ['__complete', 'serve', '--origins', '']],
  ['serve, a domain', ['__complete', 'serve', 'example.com', '']],
  ['migrate, empty word', ['__complete', 'migrate', '']],
  ['migrate, "u"', ['__complete', 'migrate', 'u']],
  ['migrate up, empty word', ['__complete', 'migrate', 'up', '']],
  ['migrate, "-"', ['__complete', 'migrate', '-']],
  ['superuser, empty word', ['__complete', 'superuser', '']],
  ['superuser, "c"', ['__complete', 'superuser', 'c']],
  ['superuser, "-"', ['__complete', 'superuser', '-']],
  ['superuser create, empty word', ['__complete', 'superuser', 'create', '']],
  ['superuser create, two words', ['__complete', 'superuser', 'create', 'a@b.c', '']],
  ['superuser create, "--"', ['__complete', 'superuser', 'create', '--']],
  ['help, empty word', ['__complete', 'help', '']],
  ['help, "se"', ['__complete', 'help', 'se']],
  ['help superuser, empty word', ['__complete', 'help', 'superuser', '']],
  ['unknown command', ['__complete', 'nope', '']],
  ['completion command', ['__complete', 'completion', '']],
  ['no descriptions, root', ['__completeNoDesc', '']],
  ['no descriptions, serve flags', ['__completeNoDesc', 'serve', '--']],
  ['a flag before the command', ['__complete', '--dev', 'serve', '']],
  ['the -h flag', ['__complete', '-h']],
  ['after --', ['__complete', 'serve', '--', '']],
  ['the __complete command itself', ['__complete', '__complete', '']],
  ['run with --help', ['__complete', '--help']],
];

try {
  for (const [label, args] of cases) {
    const r = spawnSync(exe, args, { encoding: 'utf8', cwd: work, timeout: 30_000 });
    console.log(`${label}: exit ${r.status}`);
    // The root's own commands (the lists with migrate in them): PocketBase's update command is left out.
    const stdout = /^migrate(\t|$)/m.test(r.stdout) ? r.stdout.replace(/^update(\t[^\n]*)?\n/m, '') : r.stdout;
    console.log(`${label}: stdout ${JSON.stringify(mask(stdout))}`);
    console.log(`${label}: stderr ${JSON.stringify(mask(r.stderr))}`);
  }
  // The data folder: __complete runs no bootstrap (cobra runs it before PocketBase's command).
  const r = spawnSync(exe, ['__complete', 'serve', '', `--dir=${join(work, 'data')}`], { encoding: 'utf8', cwd: work, timeout: 30_000 });
  console.log(`with --dir: exit ${r.status}, data folder made: ${(await import('node:fs')).existsSync(join(work, 'data'))}`);
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
