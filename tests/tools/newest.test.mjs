// The admin UI's guard against late answers (src/admin-ui/src/app/newest.ts). The pages with it: tests/admin/admin.mjs.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { Newest } from '../../src/admin-ui/src/app/newest.ts';

test('only the newest question is still wanted', () => {
  const list = new Newest();
  const first = list.ask();
  assert.equal(first(), true);
  const second = list.ask();
  assert.equal(first(), false);
  assert.equal(second(), true);
  assert.equal(new Newest().ask()(), true); // another list has its own questions
  assert.equal(second(), true);
});
