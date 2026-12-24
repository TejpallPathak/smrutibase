// The server's memory while more JavaScript handlers run at once than the pool has VMs (--hooksPool): each call that
// finds every VM busy gets a one-off VM, which must be let go when the call ends. The memory has to level off, not grow
// with the requests. Prints the server's private memory after each round (its resident memory on Linux and macOS).
// Usage: node tests/probe/vm-memory-probe.mjs [pb|sb] [requests a round]   (default sb, 4,000; 4 rounds, 8 at a time)
// SMRUTIBASE_EXE measures another build. Run it on a machine that is otherwise idle.
import { execFileSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { startServer } from '../lib/servers.mjs';

const kind = process.argv[2] ?? 'sb', round = Number(process.argv[3] ?? 4000);
const dir = mkdtempSync(join(tmpdir(), 'vm-memory-'));
// sleep keeps each VM busy long enough for the next request to need another one
writeFileSync(join(dir, 'main.pb.js'), 'routerAdd("GET", "/slow", (e) => { sleep(1); return e.string(200, "ok") })\n');
const srv = await startServer(kind, { extraArgs: [`--hooksDir=${dir}`, '--hooksPool=2', '--hooksWatch=false'] });

function memoryMB() {
  const pid = String(srv.proc.pid);
  const bytes = process.platform === 'win32'
    ? Number(execFileSync('powershell', ['-NoProfile', '-Command', `(Get-Process -Id ${pid}).PrivateMemorySize64`]))
    : Number(execFileSync('ps', ['-o', 'rss=', '-p', pid])) * 1024;
  return Math.round(bytes / 1048576);
}

try {
  console.log(`start: ${memoryMB()} MB`);
  for (let i = 1; i <= 4; i++) {
    let left = round;
    await Promise.all(Array.from({ length: 8 }, async () => {
      while (left-- > 0) {
        const res = await fetch(srv.url + '/slow');
        const text = await res.text();
        if (res.status !== 200) throw new Error(`${res.status} ${text}`);
      }
    }));
    console.log(`after ${i * round} requests: ${memoryMB()} MB`);
  }
} finally {
  await srv.stop();
  rmSync(dir, { recursive: true, force: true });
}
process.exit(0);
