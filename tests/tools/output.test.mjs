// The output of a program comes in pieces, and a cut can fall inside a character. `text += piece` decodes each piece
// alone and makes two or three broken characters of that one, now and then. A stream with an encoding waits for the rest.
import test from 'node:test';
import assert from 'node:assert/strict';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { root } from '../lib/servers.mjs';

const joins = /\.on\('data', \((\w+)\) => [({] ?[^\n]*?[\w.]+ \+= \1\b/;

test('no script joins the pieces of an output before they are decoded', () => {
  const wrong = [];
  for (const folder of ['tests', 'tools'])
    for (const file of readdirSync(join(root, folder), { recursive: true })) {
      if (!file.endsWith('.mjs') || /node_modules|[\\/](dist|bin)[\\/]/.test(file)) continue;
      readFileSync(join(root, folder, file), 'utf8').split('\n').forEach((line, i) => { if (joins.test(line) && !line.includes('setEncoding(')) wrong.push(`${folder}/${file.replaceAll('\\', '/')}:${i + 1}`); });
    }
  assert.deepEqual(wrong, []);
});
