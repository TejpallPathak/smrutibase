// Packs one platform's release archive: the program (and on macOS the SQLite library beside it), LICENSE,
// THIRD-PARTY-NOTICES.md, the skill for coding agents (skills/smrutibase) and a README.txt with that platform's
// requirements and a quick start. Linux and macOS get a
// .tar.gz (the executable bit kept), Windows a .zip; both hold one folder, smrutibase-<version>-<rid>/.
// Usage: node tools/release/pack-archive.mjs --rid=<rid> --version=<version> --from=<publish folder> --out=<folder>
// Prints the archive's path, size and SHA-256. Linux and Windows builds must be one file: any shared library in the
// publish folder fails the run.
import { spawnSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { chmodSync, copyFileSync, cpSync, mkdirSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import { join, resolve } from 'node:path';

const root = resolve(import.meta.dirname, '..', '..');
const arg = (name) => process.argv.find((a) => a.startsWith(`--${name}=`))?.slice(name.length + 3);
const rid = arg('rid'), version = arg('version');
if (!rid || !version || !arg('from') || !arg('out')) throw new Error('usage: pack-archive.mjs --rid=<rid> --version=<version> --from=<publish folder> --out=<folder>');
const from = resolve(arg('from')), out = resolve(arg('out'));

// Each platform's name and requirements (RESULTS section 7, README "Requirements").
const x64Cpu = 'CPU: x64 with x86-64-v2 (Intel from 2008, AMD from 2011 onwards). .NET 11 refuses to start on older CPUs.';
const platforms = {
  'linux-x64': {
    name: 'Linux x64 (glibc)',
    needs: ['Linux with glibc 2.28 or newer: Ubuntu 20.04+, Debian 11+, RHEL, AlmaLinux and Rocky 8+, Fedora,', 'Amazon Linux 2023, openSUSE 15.6. For Alpine, take the linux-musl-x64 archive.', x64Cpu, 'No other libraries needed: SQLite is inside the program. Built-in HTTPS, and calls to other servers over TLS,', 'use the system\'s OpenSSL 3.'],
  },
  'linux-musl-x64': {
    name: 'Linux x64 (musl: Alpine)',
    needs: ['Alpine Linux (musl), tested on Alpine 3.20 and the latest. For glibc distros, take the linux-x64 archive.', x64Cpu, 'No other libraries needed: SQLite is inside the program. Built-in HTTPS, and calls to other servers over TLS,', 'use the system\'s OpenSSL 3.'],
  },
  'linux-arm64': {
    name: 'Linux ARM64 (glibc)',
    needs: ['Linux on ARM64 with glibc 2.28 or newer (Ubuntu 20.04+, Debian 11+, RHEL, AlmaLinux and Rocky 8+, Fedora).', 'CPU: armv8.0 or newer; a Raspberry Pi 3 or 4 with a 64-bit OS is enough.', 'No other libraries needed: SQLite is inside the program. Built-in HTTPS, and calls to other servers over TLS,', 'use the system\'s OpenSSL 3.'],
  },
  'osx-arm64': {
    name: 'macOS on Apple silicon',
    needs: ['macOS on Apple silicon (M1 or newer), tested on macOS 26.', 'Keep libe_sqlite3.dylib (SQLite) in the same folder as smrutibase.'],
    firstRun: ['A file downloaded in a browser is quarantined, and macOS refuses to open it (the program isn\'t notarized).', 'Clear the flag once, in the folder you unpacked:', '  xattr -d com.apple.quarantine smrutibase libe_sqlite3.dylib'],
  },
  'win-x64': {
    name: 'Windows x64',
    needs: ['Windows on x64, tested on Windows 11 and Windows Server 2025.', x64Cpu, 'One file: SQLite is inside smrutibase.exe.'],
  },
  'win-arm64': {
    name: 'Windows on ARM64',
    needs: ['Windows 11 on ARM64.', 'CPU: armv8.0 with the LSE atomic instructions, which .NET 11 needs on Windows.', 'One file: SQLite is inside smrutibase.exe.'],
  },
};
const platform = platforms[rid];
if (!platform) throw new Error(`pack-archive: no release platform ${rid} (known: ${Object.keys(platforms).join(', ')})`);
const windows = rid.startsWith('win-');
if (windows) platform.firstRun = ['Windows may show "Windows protected your PC" (SmartScreen) the first time, because the program', 'isn\'t signed: choose "More info", then "Run anyway". To avoid it, unblock the zip before unpacking it:', '  Unblock-File smrutibase-' + version + '-' + rid + '.zip   (PowerShell), or Properties > Unblock.'];

// The files to ship from the publish folder: the program and any shared library beside it.
const program = windows ? 'smrutibase.exe' : 'smrutibase';
const libraries = readdirSync(from).filter((f) => /\.(so|dylib|dll)$/.test(f)).sort();
if (!readdirSync(from).includes(program)) throw new Error(`pack-archive: ${program} isn't in ${from}`);
if (!rid.startsWith('osx-') && libraries.length) throw new Error(`pack-archive: ${rid} must be one file, but ${from} also holds ${libraries.join(', ')}`);

const folder = `smrutibase-${version}-${rid}`;
const stage = join(out, '.stage', folder);
rmSync(join(out, '.stage'), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
mkdirSync(stage, { recursive: true });
for (const f of [program, ...libraries]) copyFileSync(join(from, f), join(stage, f));
if (!windows) chmodSync(join(stage, program), 0o755);
copyFileSync(join(root, 'LICENSE'), join(stage, 'LICENSE'));
copyFileSync(join(root, 'THIRD-PARTY-NOTICES.md'), join(stage, 'THIRD-PARTY-NOTICES.md'));
cpSync(join(root, 'skills'), join(stage, 'skills'), { recursive: true });

const cmd = windows ? '.\\smrutibase.exe' : './smrutibase';
const pad = (s) => s.padEnd(26);
const readme = [
  `SmrutiBase ${version} for ${platform.name} (${rid})`,
  '',
  'An open-source alternative to PocketBase, in one program: the REST API, realtime, auth, file storage, logs, backups,',
  'an embedded SQLite database and the admin UI at /_/. Call it from any frontend with the official PocketBase',
  'JavaScript SDK.',
  '',
  'NOT PRODUCTION READY YET',
  '  This is a young 0.x version that no real app has run in production so far. Use it for development, prototypes and',
  '  trying things out. Test it with your own app, keep backups, and read the release notes before you update.',
  '',
  'Files',
  `  ${pad(program)}the program`,
  ...libraries.map((l) => `  ${pad(l)}SQLite, loaded by the program: keep it beside ${program}`),
  `  ${pad('LICENSE')}MIT`,
  `  ${pad('THIRD-PARTY-NOTICES.md')}the licenses of the components inside the program`,
  `  ${pad('README.txt')}this file`,
  `  ${pad('skills/smrutibase/')}a guide to building an app on SmrutiBase, for you and for AI coding agents: read SKILL.md,`,
  `  ${pad('')}or copy the folder into your agent's skills folder (.claude/skills/ for Claude Code)`,
  '',
  'Requirements',
  ...platform.needs.map((l) => `  ${l}`),
  '',
  ...(platform.firstRun ? ['First run', ...platform.firstRun.map((l) => `  ${l}`), ''] : []),
  'Quick start',
  `  ${cmd} superuser create admin@example.com <a password of 8 or more characters>`,
  `  ${cmd} serve --http=127.0.0.1:8090`,
  '',
  '  Then open http://127.0.0.1:8090/_/ for the admin UI. The data goes into sb_data beside the program',
  `  (--dir=<folder> to choose another). ${cmd} --help lists every command and flag.`,
  `  On a server of its own, "${cmd} serve example.com" serves it at https://example.com, with a free certificate`,
  '  that renews itself. With several apps on one server, put a reverse proxy such as nginx or Caddy in front.',
  '',
  'Update',
  `  ${cmd} update   replaces the program with the newest release, after a backup of the data. Read the release`,
  '  notes first, and restart the server afterwards.',
  '',
  'Check the download',
  '  The release\'s checksums.txt lists the SHA-256 of every file:',
  windows ? `  Get-FileHash ${folder}.zip   (PowerShell; compare with checksums.txt)` : `  sha256sum -c checksums.txt --ignore-missing   (macOS: shasum -a 256 -c checksums.txt --ignore-missing)`,
  '',
];
writeFileSync(join(stage, 'README.txt'), readme.join(windows ? '\r\n' : '\n'));

mkdirSync(out, { recursive: true });
const archive = join(out, `${folder}${windows ? '.zip' : '.tar.gz'}`);
rmSync(archive, { force: true });
const tar = (args) => {
  // Windows' own tar.exe (bsdtar) writes zip files with -a; COPYFILE_DISABLE keeps macOS's ._ files out.
  const exe = windows ? join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'tar.exe') : 'tar';
  const r = spawnSync(exe, args, { cwd: join(out, '.stage'), encoding: 'utf8', env: { ...process.env, COPYFILE_DISABLE: '1' } });
  if (r.status !== 0) throw new Error(`pack-archive: ${exe} ${args.join(' ')} failed (${r.status}): ${r.stderr}${r.error?.message ?? ''}`);
};
if (windows) tar(['-a', '-c', '-f', archive, folder]);
else if (process.platform === 'darwin') tar(['--uid', '0', '--gid', '0', '-czf', archive, folder]);
else tar(['--owner=0', '--group=0', '--numeric-owner', '-czf', archive, folder]);
rmSync(join(out, '.stage'), { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });

const sha = createHash('sha256').update(readFileSync(archive)).digest('hex');
console.log(`${archive}  ${statSync(archive).size} bytes  sha256 ${sha}`);
