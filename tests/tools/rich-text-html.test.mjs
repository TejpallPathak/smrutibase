// The addresses that the admin UI's rich text editor takes for a link or a picture (src/admin-ui/src/app/rich-text-html.ts).
// What needs a browser (pasting, the stored HTML) is in tests/admin/admin.mjs.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { escapeHtml, plainText, safeAddress } from '../../src/admin-ui/src/app/rich-text-html.ts';

test('an address without https gets it, and others stay as typed', () => {
  for (const [typed, address] of [
    ['example.com', 'https://example.com'], [' www.example.com/a?b=1#c ', 'https://www.example.com/a?b=1#c'], ['example.com:8080/x', 'https://example.com:8080/x'],
    ['localhost:8090/a', 'http://localhost:8090/a'], ['127.0.0.1:8090', 'http://127.0.0.1:8090'], ['http://example.com', 'http://example.com'],
    ['/files/a.png', '/files/a.png'], ['#part', '#part'], ['?page=2', '?page=2'], ['mailto:ann@example.com', 'mailto:ann@example.com'], ['tel:+15550100', 'tel:+15550100'],
    ['data:image/png;base64,AAAA', 'data:image/png;base64,AAAA'], ['', ''],
  ]) assert.equal(safeAddress(typed), address, typed);
});

test('an address that would run code is refused, however it is written', () => {
  for (const typed of ['javascript:alert(1)', 'JaVaScRiPt:alert(1)', ' javascript:alert(1)', 'java\nscript:alert(1)', 'java\tscript:alert(1)', '\u0001javascript:alert(1)',
    'vbscript:x', 'data:text/html,<script>alert(1)</script>', 'data:text/html;base64,AAAA', 'file:///etc/passwd']) assert.equal(safeAddress(typed), '', JSON.stringify(typed));
});

test('text in attributes is escaped, and text without markup is left alone', () => {
  assert.equal(escapeHtml('"><img onerror=x>&'), '&quot;&gt;&lt;img onerror=x&gt;&amp;');
  assert.equal(plainText('just words'), 'just words');
});
