// A monkey in the admin UI: random clicks, typing and page changes from a seed, in several windows at once, on a server with
// an app in it. What must hold: no script error, no request that the server answers with a 5xx, no page that stays empty.
// By hand, before a release: what it does depends on how fast the pages are.
// Usage: node tests/fuzz/monkey.mjs [--seed=1] [--seconds=40] [--windows=4]
import { chromium } from 'playwright-core';
import { startServer } from '../lib/servers.mjs';
import { random, record } from './lib.mjs';

const arg = (name, other) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? other;
const seed = arg('seed', '1'), seconds = Number(arg('seconds', '40')), windows = Number(arg('windows', '4'));
const wrong = new Map(), note = (text, did) => { const key = text.replace(/[a-z0-9]{15}|\d{3,}/g, '#').slice(0, 300); if (!wrong.has(key)) wrong.set(key, did.slice(-8)); };
let actions = 0;

async function window(n) {
  const server = await startServer('sb'), r = random(`monkey:${seed}:${n}`), browser = await chromium.launch({ channel: process.env.BROWSER_CHANNEL ?? 'chrome' }), did = [];
  try {
    const call = async (method, path, body, token) => { const res = await fetch(server.url + path, { method, headers: { 'content-type': 'application/json', ...(token && { authorization: token }) }, body: body && JSON.stringify(body) }); try { return await res.json(); } catch { return {}; } };
    const su = (await call('POST', '/api/collections/_superusers/auth-with-password', { identity: server.email, password: server.password })).token;
    await call('POST', '/api/collections', { id: 'monkeytags00001', name: 'tags', type: 'base', listRule: '', fields: [{ name: 'name', type: 'text' }, { name: 'n', type: 'number' }] }, su);
    await call('POST', '/api/collections', { name: 'docs', type: 'base', listRule: '', viewRule: null, fields: [{ name: 't', type: 'text' }, { name: 'ed', type: 'editor' }, { name: 'n', type: 'number' }, { name: 'b', type: 'bool' }, { name: 'em', type: 'email' }, { name: 'u', type: 'url' }, { name: 'd', type: 'date' }, { name: 's1', type: 'select', values: ['a', 'b'], maxSelect: 1 }, { name: 's2', type: 'select', values: ['a', 'b', 'c'], maxSelect: 3 }, { name: 'f1', type: 'file', maxSelect: 1 }, { name: 'r1', type: 'relation', collectionId: 'monkeytags00001', maxSelect: 1 }, { name: 'r2', type: 'relation', collectionId: 'monkeytags00001', maxSelect: 5 }, { name: 'j', type: 'json' }, { name: 'g', type: 'geoPoint' }] }, su);
    const tags = Array.from({ length: 8 }, () => r.id()); for (const [i, id] of tags.entries()) await call('POST', '/api/collections/tags/records', { id, name: `tag ${i}`, n: i }, su);
    for (let i = 0; i < 45; i++) await call('POST', '/api/collections/docs/records', { ...record({ tags, docs: ['x'], users: [{ id: '' }] }, r, 0), own: undefined, self: undefined, kids: undefined, i: undefined, em: '', u: '' }, su);
    const page = await browser.newPage({ viewport: r.pick([{ width: 1300, height: 850 }, { width: 390, height: 800 }]) });
    page.on('pageerror', (e) => note(`script error: ${e.message}`, did)); page.on('console', (m) => { if (m.type() === 'error' && !/status of 4\d\d|net::ERR_(ABORTED|FAILED)|tile\.openstreetmap/.test(m.text())) note(`console: ${m.text()}`, did); });
    page.on('response', (x) => { if (x.status() >= 500) note(`${x.status()} ${x.request().method()} ${new URL(x.url()).pathname}`, did); }); page.on('dialog', (d) => d.accept().catch(() => {}));
    await page.route(/openstreetmap/, (x) => x.abort());
    const signIn = async () => { await page.goto(server.url + '/_/'); if (await page.locator('input[type=password]').count()) { await page.fill('input[type=email], input[name=email], input[type=text]', server.email); await page.fill('input[type=password]', server.password); await page.keyboard.press('Enter'); await page.waitForTimeout(600); } };
    await signIn();
    const end = performance.now() + seconds * 1000, pages = ['collections', 'settings', 'logs', 'backups', 'sql', 'crons', 'overview', 'import-export', 'collections/_superusers', 'collections/docs', 'collections/tags', 'collections/users'];
    while (performance.now() < end) {
      actions++;
      try {
        const open = page.locator('dialog[open]').last(), scope = (await open.count()) ? open : page.locator('body');
        await r.of(
          [12, async () => { const all = scope.locator('button:visible:not(:disabled), a:visible, summary:visible, [role=tab]:visible, tbody tr:visible, input[type=checkbox]:visible'), k = await all.count(); if (!k) return; const one = all.nth(r.int(k)), text = ((await one.innerText({ timeout: 300 })) || (await one.getAttribute('aria-label')) || '').trim().slice(0, 40); if (/sign out|log ?out/i.test(text)) return; did.push(`click "${text}"`); await one.click({ timeout: 500 }); }],
          [6, async () => { const all = scope.locator('input:visible:not([type=checkbox]):not([type=file]):not([type=radio]), textarea:visible'), k = await all.count(); if (!k) return; const text = r.pick(['x', '', '5', '-1', 'id != ""', 'a@b.test', '<b>', '((', '{"a":1}', 'é😀', '2024-01-01', 'SELECT * FROM docs', 'very '.repeat(50)]); did.push(`type ${JSON.stringify(text.slice(0, 20))}`); await all.nth(r.int(k)).fill(text, { timeout: 500 }); }],
          [2, async () => { const all = scope.locator('select:visible'), k = await all.count(); if (!k) return; const one = all.nth(r.int(k)), options = await one.locator('option').count(); did.push('select'); await one.selectOption({ index: r.int(options) }, { timeout: 500 }); }],
          [3, async () => { const key = r.pick(['Escape', 'Enter', 'Tab', 'ArrowDown', 'Escape']); did.push(key); await page.keyboard.press(key); }], [0.7, async () => { did.push('back'); await page.goBack({ timeout: 1500 }); }],
          [1, async () => { const to = r.pick(pages); did.push(`go to ${to}`); await page.goto(`${server.url}/_/#/${to}`, { timeout: 5000 }); }], [0.3, async () => { did.push('reload'); await page.reload({ timeout: 5000 }); }]);
        if (r.chance(0.15)) await page.waitForTimeout(r.int(250));
        if (!page.url().startsWith(server.url)) await signIn();
        if (actions % 40 === 0 && (await page.locator('body').innerText()).trim().length < 10) { await page.waitForTimeout(1500); if ((await page.locator('body').innerText()).trim().length < 10) { note(`an empty page at ${page.url().split('#')[1]}`, did); await signIn(); } }
      } catch (e) { if (!/Timeout|intercepts|detached|Cannot type text|not (visible|stable|enabled)|Execution context|closed|navigat|Element is not/i.test(e.message)) note(`the monkey: ${e.message.split('\n')[0]}`, did); }
      if (await page.locator('input[type=password]').count() && /login|signin/.test(page.url())) await signIn();
    }
    const said = server.stderr().split('\n').filter((l) => /nhandled|Exception/.test(l)); for (const l of said.slice(0, 5)) note(`the server said: ${l}`, did);
  } finally { await browser.close(); await server.stop(); }
}
await Promise.all(Array.from({ length: windows }, (_, n) => window(n)));
for (const [text, did] of wrong) console.log(`${text}\n   after: ${did.join(' > ')}`);
console.log(`Monkey: ${actions} actions in ${windows} windows, ${wrong.size ? `${wrong.size} kinds of mistakes` : 'nothing wrong'} (seed ${seed})`);
process.exit(wrong.size ? 1 : 0);
