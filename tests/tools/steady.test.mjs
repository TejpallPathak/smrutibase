// tools/steady.mjs: which tests it tries again for a change, and where it puts the rounds.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { affected, finish, places, start } from '../../tools/steady.mjs';

test('a changed probe, or its known differences, is tried again; so is a suite', () => {
  assert.deepEqual(affected(['tests/probe/dev-probe.mjs', 'tests/probe/known/os-js.windows.txt', 'tests/probe/known/dev.txt', 'docs/TASKS.md', 'tests/probe/run.mjs']), { probes: ['dev', 'os-js'], suites: [], unit: [] });
  assert.deepEqual(affected(['src/admin-ui/src/app/records.ts', 'tests/compat/compat.mjs']), { probes: [], suites: ['admin', 'compat'], unit: [] });
  assert.deepEqual(affected(['tests/fuzz/areas/writes.mjs']).suites, ['fuzz']);
  assert.deepEqual(affected(['tests/fuzz/storm.mjs', 'tests/fuzz/monkey.mjs']).suites, ['storm']);
  assert.deepEqual(affected(['src/SmrutiBase/App.cs']), { probes: [], suites: [], unit: [] });
  assert.deepEqual(affected(['tests/unit/Files/GoOsTests.cs', 'tests/unit/TempDir.cs', 'tests/unit/vectors/regexp.json']), { probes: [], suites: [], unit: ['GoOsTests'] });
});

test('a failure is noticed: the exit code and the output of what it runs come back', async () => {
  const dir = mkdtempSync(join(tmpdir(), 'steady test ')), script = join(dir, 'exit.mjs');
  try {
    writeFileSync(script, "console.log('said ' + process.argv[2]); process.exit(Number(process.argv[2]));");
    for (const code of [0, 1, 3]) assert.deepEqual(await finish(start([script, String(code)], [0])).then((r) => [r.code, r.text.trim()]), [code, `said ${code}`]);
  } finally {
    rmSync(dir, { recursive: true, force: true, maxRetries: 10 });
  }
});

test('the places do not overlap, and leave some CPUs free', () => {
  assert.deepEqual(places(28, 4).length, 6);
  assert.equal(new Set(places(28, 4).flat()).size, 24);
  assert.deepEqual(places(4, 4), [[0, 1, 2, 3]]);
  assert.deepEqual(places(2, 2), [[0, 1]]);
});
