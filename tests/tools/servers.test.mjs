// Tests of tests/lib/servers.mjs. Run them with: node --test "tests/tools/*.test.mjs"
import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import { mkdirSync, mkdtempSync, readdirSync, rmSync } from 'node:fs';
import { createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { freePort, startServer } from '../lib/servers.mjs';

test('a free port can be listened on, and no outgoing connection is ever given it', async () => {
  for (let i = 0; i < 200; i++) {
    const port = await freePort();
    assert.ok(port >= 20_000 && port < 32_000, String(port));
    const server = createServer();
    await new Promise((ok, fail) => server.once('error', fail).listen(port, '127.0.0.1', ok));
    await new Promise((ok) => server.close(ok));
  }
});

test('test programs that run at the same time never get the same port', async () => {
  // each takes 100 ports, ten at a time, and runs until it is told to end
  const code = `import { freePort } from ${JSON.stringify(new URL('../lib/servers.mjs', import.meta.url).href)};
    const ports = [];
    while (ports.length < 100) ports.push(...await Promise.all(Array.from({ length: 10 }, freePort)));
    console.log(ports.join());
    process.stdin.resume().on('end', () => process.exit(0));`;
  const programs = Array.from({ length: 8 }, () => spawn(process.execPath, ['--input-type=module', '-e', code], { stdio: ['pipe', 'pipe', 'inherit'] }));
  const lists = await Promise.all(programs.map((p) => new Promise((done, fail) => {
    let out = '';
    p.stdout.setEncoding('utf8').on('data', (d) => { out += d; if (out.includes('\n')) done(out.trim().split(',')); });
    p.once('error', fail).once('exit', (c) => fail(new Error(`ended with ${c}`)));
  })));
  await Promise.all(programs.map((p) => new Promise((r) => { p.once('exit', r); p.stdin.end(); })));
  const all = lists.flat();
  assert.equal(all.length, 800);
  assert.equal(new Set(all).size, 800);
});

test('a server that does not start leaves no folder behind', async () => {
  // Node.js in the place of the server: it knows neither "superuser" nor "serve", and ends with an error
  const own = mkdtempSync(join(tmpdir(), 'servers-')), before = {}, set = { SMRUTIBASE_EXE: process.execPath, TEMP: own, TMP: own, TMPDIR: own };
  for (const [k, v] of Object.entries(set)) { before[k] = process.env[k]; process.env[k] = v; }
  try {
    const left = () => readdirSync(own).filter((f) => f.startsWith('sb-test-'));
    await assert.rejects(startServer('sb'), /superuser create failed/);
    assert.deepEqual(left(), []);
    const dataDir = join(own, 'data'); mkdirSync(dataDir);
    await assert.rejects(startServer('sb', { from: { dataDir, password: 'x' } }), /exited \(1\) during startup/);
    assert.deepEqual(left(), []);
  } finally {
    for (const [k, v] of Object.entries(before)) if (v === undefined) delete process.env[k]; else process.env[k] = v;
    rmSync(own, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
  }
});
