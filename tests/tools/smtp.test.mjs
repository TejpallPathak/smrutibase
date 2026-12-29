// The mail reader of the tests (tests/lib/smtp.mjs).
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { mailParts, mailToken } from '../lib/smtp.mjs';

const boundary = 'a1'.repeat(30);
/** A message as mailyak writes it, with these encoded parts. */
const message = (text, html) => ['Subject: x', `Content-Type: multipart/alternative; boundary=${boundary}`, '', `--${boundary}`,
  'Content-Transfer-Encoding: quoted-printable', 'Content-Type: text/plain; charset=UTF-8', '', text, `--${boundary}`,
  'Content-Transfer-Encoding: quoted-printable', 'Content-Type: text/html; charset=UTF-8', '', html, `--${boundary}--`, ''].join('\r\n');

test('both parts are read, and decoded', () => {
  assert.deepEqual(mailParts(message('caf=C3=A9 =3D 1', '<p>one =\r\ntwo</p>')), { 'text/plain': 'caf\u00e9 = 1', 'text/html': '<p>one two</p>' });
});

test('a token is read whole when its line breaks in front of a "--" of its own', () => {
  // About one in 4,096 tokens has "--" there: a probe failed on macOS, because the server refused the first half.
  const token = 'eyJhbGciOiJIUzI1NiJ9.eyJpZCI6IngifQ.OLsJ--9uNq';
  const html = `<a href=3D"http://localhost/_/#/auth/confirm-verification/${token.replace('--', '=\r\n--')}">x</a>`;
  assert.equal(mailToken(message('x', html)), token);
  assert.equal(mailParts(message(`see ${token.replace('--', '=\r\n--')}`, html))['text/plain'], `see ${token}`);
});
