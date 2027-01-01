// Admin UI test in headless Chrome.
//  1. Load cost of /_/ on PocketBase and the .NET prototype: cold-cache loads (new browser context each time),
//     interleaved, median of N: time to the sign-in form, bytes over the wire, time from submit to the collections list.
//  2. Functional walk-through of the .NET admin UI: browse, filter, create and delete a record, logs, backups,
//     crons, collections with their field options and indexes, the SQL console. Every UI action is checked against the
//     REST API.
// Usage: node tests/admin/admin.mjs [--runs=5] [--json=out.json]
import { generateKeyPairSync, verify } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { chromium } from 'playwright-core';
import { startS3 } from '../lib/s3.mjs';
import { label, makePng, setupSchema, startServer } from '../lib/servers.mjs';
import { mailParts, startSmtp } from '../lib/smtp.mjs';

const arg = (name, fallback) => process.argv.find((a) => a.startsWith(`--${name}=`))?.split('=')[1] ?? fallback;
const runs = Number(arg('runs', '5'));
const median = (xs) => [...xs].sort((a, b) => a - b)[Math.floor(xs.length / 2)];

let browser;
try {
  browser = await chromium.launch({
    headless: true,
    ...(process.env.CHROME_PATH ? { executablePath: process.env.CHROME_PATH } : { channel: process.env.BROWSER_CHANNEL ?? 'chrome' }),
    args: process.env.CI ? ['--no-sandbox'] : [],
  });
} catch (err) {
  console.error(`Chrome failed to launch (the browser's own output follows):\n${err.message}`);
  process.exit(2);
}

const servers = {};
const report = { chrome: browser.version(), load: {}, functional: [] };
try {
  for (const kind of ['pb', 'sb']) {
    const s = await startServer(kind);
    servers[kind] = s;
    const token = await setupSchema(s);
    s.token = token;
    // A user and three notes, so the records view has something to show.
    const api = (path, init = {}) => fetch(s.url + path, { ...init, headers: { 'content-type': 'application/json', authorization: token, ...(init.headers ?? {}) } });
    const user = await (await api('/api/collections/users/records', { method: 'POST', body: JSON.stringify({ email: 'ann@example.test', password: 'password123', passwordConfirm: 'password123' }) })).json();
    for (let i = 1; i <= 3; i++) await api('/api/collections/notes/records', { method: 'POST', body: JSON.stringify({ title: `seed note ${i}`, owner: user.id }) });
    s.userId = user.id;
    s.api = api;
  }

  // ---------- 1. Load cost, interleaved ----------
  const samples = { pb: [], sb: [] };
  for (let i = 0; i < runs; i++) {
    for (const kind of i % 2 === 0 ? ['pb', 'sb'] : ['sb', 'pb']) {
      const s = servers[kind];
      const context = await browser.newContext();
      const page = await context.newPage();
      const cdp = await context.newCDPSession(page);
      await cdp.send('Network.enable');
      let bytes = 0, requests = 0;
      cdp.on('Network.loadingFinished', (e) => { bytes += e.encodedDataLength; requests++; });
      const t0 = performance.now();
      await page.goto(`${s.url}/_/`, { waitUntil: 'commit' });
      const password = page.locator('input[type=password]').first();
      await password.waitFor({ state: 'visible', timeout: 20_000 });
      const toForm = performance.now() - t0;
      const loadBytes = bytes, loadRequests = requests;
      await page.locator('input[type=email], input[name=identity], input[autocomplete=username]').first().fill(s.email);
      await password.fill(s.password);
      const t1 = performance.now();
      await password.press('Enter');
      // Visible text only (innerText skips hidden menus): the sidebar shows the "notes" collection.
      await page.waitForFunction(() => document.body.innerText.split(/\r?\n/).some((l) => /^\s*notes\b/.test(l)), null, { timeout: 20_000 });
      const toList = performance.now() - t1;
      samples[kind].push({ toForm, toList, kb: loadBytes / 1024, requests: loadRequests, totalKb: bytes / 1024 });
      await context.close();
    }
  }
  for (const kind of ['pb', 'sb']) {
    const xs = samples[kind];
    report.load[label(kind)] = {
      'cold load to sign-in form ms': +median(xs.map((x) => x.toForm)).toFixed(1),
      'sign-in to collections list ms': +median(xs.map((x) => x.toList)).toFixed(1),
      'transferred to sign-in form KB': +median(xs.map((x) => x.kb)).toFixed(1),
      'requests to sign-in form': median(xs.map((x) => x.requests)),
      'transferred incl. collections list KB': +median(xs.map((x) => x.totalKb)).toFixed(1),
    };
  }

  // ---------- 2. Functional walk-through of the .NET admin UI ----------
  const s = servers.sb;
  const context = await browser.newContext({ permissions: ['clipboard-read', 'clipboard-write'] });
  const page = await context.newPage();
  page.setDefaultTimeout(15000);
  const consoleErrors = [];
  page.on('pageerror', (e) => consoleErrors.push(e.message));
  page.on('console', (m) => { if (m.type() === 'error') consoleErrors.push(m.text()); });
  page.on('dialog', (d) => d.accept());
  const step = async (name, fn) => {
    const t0 = performance.now();
    try {
      const detail = await fn();
      report.functional.push({ name, ok: true, ms: Math.round(performance.now() - t0), detail: detail ?? '' });
    } catch (err) {
      report.functional.push({ name, ok: false, ms: Math.round(performance.now() - t0), detail: err.message.split('\n')[0] });
    }
  };
  const count = async (collection, filter = '') =>
    (await (await s.api(`/api/collections/${collection}/records?perPage=1${filter ? `&filter=${encodeURIComponent(filter)}` : ''}`)).json()).totalItems;
  // Opens a page of the admin UI as a new visit, with the collections as they are now. Changing the address of a page that
  // is just starting doesn't do: the start then ends at the old address.
  const visit = async (path) => {
    await page.goto('about:blank');
    await page.goto(`${s.url}/_/#/${path}`);
    await page.locator('nav[aria-label=Collections] a', { hasText: 'users' }).first().waitFor();
  };
  // A phone's width, and a larger font: letters are wider on other systems than on this one, and something that just fits
  // here doesn't there.
  const onPhone = async (look) => {
    const size = page.viewportSize(), font = (px) => page.evaluate((f) => { document.documentElement.style.fontSize = f; }, px);
    await page.setViewportSize({ width: 390, height: 800 });
    await font('18px');
    try { await look(); } finally { await page.setViewportSize(size); await font(''); }
  };
  // How much wider than its box the page or the open dialog is.
  const tooWide = () => page.evaluate(() => { const e = document.querySelector('dialog[open]') ?? document.documentElement; return e.scrollWidth - e.clientWidth; });
  // Saves the settings page and waits for the server's answer to this click. The text "Saved." isn't enough: it stays
  // from an earlier save until the page is drawn again.
  const saveSettings = async (status = 200) => {
    const [answer] = await Promise.all([
      page.waitForResponse((r) => r.request().method() === 'PATCH' && new URL(r.url()).pathname === '/api/settings'),
      page.click('button:has-text("Save settings")'),
    ]);
    const got = answer.status();
    if (got !== status) throw new Error(`saving the settings answered ${got}, expected ${status}`);
    if (status === 200) await page.locator('[role=status]', { hasText: 'Saved.' }).waitFor({ timeout: 5000 });
  };

  await step('sign in', async () => {
    await page.goto(`${s.url}/_/`);
    await page.fill('input[name=email]', s.email);
    await page.fill('input[name=password]', s.password);
    await page.click('button[type=submit]');
    await page.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).waitFor();
    return `${await page.locator('nav[aria-label=Collections] a').count()} collection links`;
  });
  await step('open notes: rows match the API', async () => {
    await page.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).click();
    await page.locator('h1', { hasText: 'notes' }).waitFor();
    await page.waitForFunction(() => document.querySelectorAll('tbody tr').length >= 3);
    const rows = await page.locator('tbody tr').count();
    const api = await count('notes');
    if (rows !== api) throw new Error(`UI shows ${rows} rows, API has ${api}`);
    return `${rows} rows`;
  });
  await step('filter', async () => {
    await page.fill('input[name=filter]', "title = 'seed note 2'");
    await page.press('input[name=filter]', 'Enter');
    await page.waitForFunction(() => document.querySelectorAll('tbody tr').length === 1);
    return '1 row';
  });
  await step('API preview: the calls of a collection, in three languages, on a phone too', async () => {
    const opener = page.locator('button', { hasText: 'API preview' }), dialog = page.locator('dialog[open]');
    const topic = (name) => dialog.locator('nav button', { hasText: name });
    const example = (text) => dialog.locator('.example pre', { hasText: text }).waitFor({ timeout: 5000 });
    await opener.click();
    await dialog.locator('h3', { hasText: 'List and search' }).waitFor();
    // its texts are checked by tests/probe/api-preview-probe.mjs; here: that they are about this collection and server
    const notes = await (await s.api('/api/collections/notes')).json();
    await example("await pb.collection('notes').getList(1, 50, {");
    await example(`new PocketBase('${s.url}')`);
    const rule = await dialog.locator('.rule').first().innerText();
    if (rule !== notes.listRule) throw new Error(`the dialog shows the rule ${rule}, the API has ${notes.listRule}`);
    // the answer is coloured: texts, never the names or what stands between them
    const coloured = await dialog.locator('.answer pre').first().locator('.text').allInnerTexts();
    if (!coloured.includes('"notes"') || coloured.includes('"collectionName"') || coloured.some((t) => typeof JSON.parse(t) !== 'string')) throw new Error(`coloured in the answer: ${coloured.join(' ')}`);
    await topic('Create').click();
    await dialog.locator('h3', { hasText: 'Create' }).waitFor();
    const names = await dialog.locator('tbody th code').allInnerTexts();
    const missing = notes.fields.filter((f) => !f.hidden && f.type !== 'autodate' && !names.includes(f.name));
    if (missing.length) throw new Error(`"Create" doesn't name ${missing.map((f) => f.name).join(', ')}`);
    // the languages are one group: the arrow keys choose
    await dialog.locator('fieldset input:checked').focus();
    await page.keyboard.press('ArrowRight');
    await example("import 'package:pocketbase/pocketbase.dart';");
    await page.keyboard.press('ArrowRight');
    await example(`'${s.url}/api/collections/notes/records'`);
    await dialog.locator('button', { hasText: 'Copy the example' }).click();
    await dialog.locator('[role=status]', { hasText: 'Copied' }).waitFor({ timeout: 5000 });
    const copied = (await page.evaluate(() => navigator.clipboard.readText())).replaceAll('\r\n', '\n'); // Windows' own line ends
    if (copied !== await dialog.locator('.example pre').innerText()) throw new Error(`copied: ${copied.slice(0, 80)}`);
    if (!/off$/.test(await topic('Batch').innerText())) throw new Error('"Batch" is not marked as off');
    await page.keyboard.press('Escape');
    await dialog.waitFor({ state: 'detached', timeout: 5000 });
    if (!/API preview/.test(await page.evaluate(() => document.activeElement.innerText))) throw new Error('the focus did not go back to the button');
    // on a phone: neither the page nor any topic is wider than the screen, and the language stays chosen
    await onPhone(async () => {
      if (await tooWide()) throw new Error(`the page is ${await tooWide()} px too wide for a phone`);
      await opener.click();
      await example(`'${s.url}/api/collections/notes/records'`);
      for (const button of await dialog.locator('nav button').all()) {
        await button.click();
        await dialog.locator('nav button[aria-current=true]', { hasText: (await button.innerText()).split('\n')[0] }).waitFor({ timeout: 5000 });
        if (await dialog.locator('article').evaluate((a) => a.scrollWidth > a.clientWidth)) throw new Error(`"${await button.innerText()}" is wider than the screen`);
      }
      await dialog.locator('button', { hasText: 'Close' }).click();
      await dialog.waitFor({ state: 'detached', timeout: 5000 });
    });
    return `${names.length} fields in "Create", copied as shown`;
  });
  await step('collections overview: the diagram has every relation, the rules are the API\'s', async () => {
    const all = (await (await s.api('/api/collections?perPage=500')).json()).items;
    const box = page.locator('.canvas'), tables = box.locator('section'), lines = box.locator('svg:not(.front) > path');
    // what the diagram must show: a table for each collection, and a line for each relation between two of them
    const drawn = async (collections) => {
      const ids = new Set(collections.map((c) => c.id));
      const relations = collections.flatMap((c) => c.fields.filter((f) => f.type === 'relation' && ids.has(f.collectionId))).length;
      await page.waitForFunction((n) => document.querySelectorAll('.canvas section').length === n, collections.length, { timeout: 5000 });
      const names = (await tables.locator('h2 a').allInnerTexts()).sort().join(), expected = collections.map((c) => c.name).sort().join();
      if (names !== expected) throw new Error(`the diagram shows ${names}, the API has ${expected}`);
      if (!relations || await lines.count() !== relations) throw new Error(`${await lines.count()} lines for ${relations} relations`);
      return relations;
    };
    await page.click('nav[aria-label=System] a:has-text("Collections overview")');
    const relations = await drawn(all.filter((c) => !c.system));
    const table = (name) => tables.filter({ has: page.locator('h2 a', { hasText: name }) });
    // an arrow runs to the right: notes.owner points to users
    const [notes, users] = [await table('notes').boundingBox(), await table('users').boundingBox()];
    if (!(notes.x + notes.width < users.x)) throw new Error('"notes" is not left of "users"');
    if (!/→ users/.test(await table('notes').locator('li', { hasText: 'owner' }).innerText())) throw new Error('"owner" does not say that it points to "users"');
    // the focus on a collection brings out its relations, and its neighbours
    await table('notes').locator('h2 a').focus();
    await box.locator('svg.front > path').first().waitFor({ state: 'attached', timeout: 5000 });
    if (!(await table('users').getAttribute('class') ?? '').includes('near')) throw new Error('"users" is not brought out with "notes"');
    const size = () => page.locator('output').innerText();
    const before = await size();
    await page.click('button[aria-label=Smaller]');
    await page.waitForFunction((old) => document.querySelector('output').innerText !== old, before, { timeout: 5000 });
    await page.locator('label', { hasText: 'Every field' }).click();
    await page.waitForFunction(() => [...document.querySelectorAll('.canvas li')].every((li) => /^id\b|→/.test(li.innerText)), null, { timeout: 5000 });
    await page.locator('label', { hasText: 'System collections' }).click();
    await drawn(all);
    // the rules, one at a time across all collections
    await page.locator('nav[aria-label=Overview] a', { hasText: 'Rules' }).click();
    for (const [title, key] of [['List', 'listRule'], ['View', 'viewRule'], ['Create', 'createRule'], ['Update', 'updateRule'], ['Delete', 'deleteRule'], ['Sign in', 'authRule'], ['Manage accounts', 'manageRule']]) {
      await page.locator('.choices label', { hasText: title }).first().click();
      await page.locator('thead th', { hasText: title }).waitFor({ timeout: 5000 });
      const has = all.filter((c) => (key in c) && (c.type !== 'view' || key === 'listRule' || key === 'viewRule'));
      const rows = await page.locator('tbody tr').evaluateAll((trs) => trs.map((tr) => [tr.querySelector('th a').textContent, tr.querySelector('code')?.textContent ?? tr.querySelector('td').innerText]));
      const words = { null: key === 'authRule' ? 'Nobody' : 'Superusers only', '': key === 'authRule' ? 'Every account' : key === 'manageRule' ? 'Everybody who may update the record' : 'Everybody, without signing in' };
      const wrong = has.filter((c) => rows.find(([name]) => name === c.name)?.[1] !== (c[key] || words[c[key]]));
      if (rows.length !== has.length || wrong.length) throw new Error(`${title}: ${rows.length} rows for ${has.length} collections, wrong: ${wrong.map((c) => c.name).join()}`);
    }
    // on a phone, both parts fit the screen's width
    await onPhone(async () => {
      for (const part of ['Rules', 'Relations']) {
        await page.locator('nav[aria-label=Overview] a', { hasText: part }).click();
        await page.locator('nav[aria-label=Overview] a[aria-current=page]', { hasText: part }).waitFor({ timeout: 5000 });
        if (await tooWide()) throw new Error(`"${part}" is ${await tooWide()} px too wide for a phone`);
      }
    });
    // a table's name opens the collection
    await table('notes').locator('h2 a').click();
    await page.locator('h1', { hasText: 'notes' }).waitFor({ timeout: 5000 });
    await page.waitForFunction(() => document.querySelectorAll('tbody tr').length >= 3);
    return `${all.length} collections, ${relations} relations without the system's`;
  });
  await step('create a record in the dialog', async () => {
    await page.fill('input[name=filter]', '');
    await page.press('input[name=filter]', 'Enter');
    await page.click('button:has-text("New record")');
    const dialog = page.locator('dialog[open]');
    await dialog.waitFor();
    await dialog.locator('input[name=title]').fill('from the admin UI');
    await dialog.locator('input[name=owner]').fill(s.userId);
    await dialog.locator('button[type=submit]').click();
    await dialog.waitFor({ state: 'detached', timeout: 10_000 }).catch(() => dialog.waitFor({ state: 'hidden' }));
    for (let i = 0; i < 50 && (await count('notes', "title = 'from the admin UI'")) !== 1; i++) await page.waitForTimeout(100);
    if ((await count('notes', "title = 'from the admin UI'")) !== 1) throw new Error('record not found through the API');
    return 'API confirms the record';
  });
  await step('delete a record', async () => {
    const before = await count('notes');
    const row = page.locator('tbody tr', { hasText: 'from the admin UI' });
    await row.waitFor({ timeout: 5000 }).catch(async () => {
      throw new Error(`row not in the table; table shows: ${(await page.locator('table').innerText()).replace(/\s+/g, ' ').slice(0, 300)}`);
    });
    await row.locator('button:has-text("Delete")').click();
    for (let i = 0; i < 50 && (await count('notes')) !== before - 1; i++) await page.waitForTimeout(100);
    const after = await count('notes');
    if (after !== before - 1) throw new Error(`API count ${before} -> ${after}`);
    return `${before} -> ${after}`;
  });
  await step('logs page lists requests', async () => {
    await page.click('nav[aria-label=System] a:has-text("Logs")');
    await page.locator('h1', { hasText: 'Request logs' }).waitFor();
    await page.waitForFunction(() => document.querySelectorAll('tbody tr').length > 0);
    return `${await page.locator('tbody tr').count()} rows on page 1`;
  });
  await step('create a backup', async () => {
    await page.click('nav[aria-label=System] a:has-text("Backups")');
    await page.locator('h1', { hasText: 'Backups' }).waitFor();
    await page.click('button:has-text("Create backup")');
    await page.waitForFunction(() => document.body.innerText.includes('.zip'), null, { timeout: 30_000 });
    const list = await (await s.api('/api/backups')).json();
    if (!Array.isArray(list) || list.length !== 1) throw new Error(`API lists ${list.length} backups`);
    return `${list[0].key}, ${(list[0].size / 1024).toFixed(0)} KB`;
  });
  await step('crons: jobs match the API, Run starts one', async () => {
    await page.click('nav[aria-label=System] a:has-text("Crons")');
    await page.locator('h1', { hasText: 'Crons' }).waitFor();
    const jobs = (await (await s.api('/api/crons')).json()).map((j) => j.id);
    await page.waitForFunction((n) => document.querySelectorAll('tbody tr').length === n, jobs.length);
    const shown = await page.locator('tbody tr td:first-child').allInnerTexts();
    if (shown.join() !== jobs.join()) throw new Error(`UI shows ${shown.join()}, API lists ${jobs.join()}`);
    await page.locator('tbody tr', { hasText: '__pbLogsCleanup__' }).locator('button:has-text("Run")').click();
    await page.locator('p.ok', { hasText: 'Started __pbLogsCleanup__.' }).waitFor();
    const filter = encodeURIComponent("data.url = '/api/crons/__pbLogsCleanup__' && data.status = 204");
    let logged = 0;
    for (let i = 0; i < 50 && !logged; i++) {
      logged = (await (await s.api(`/api/logs?perPage=1&filter=${filter}`)).json()).totalItems;
      if (!logged) await page.waitForTimeout(100);
    }
    if (!logged) throw new Error('the request log has no 204 for the run');
    return `${jobs.length} jobs, run logged with 204`;
  });
  await step('create a collection', async () => {
    await page.click('nav[aria-label=Collections] a:has-text("+ New")');
    await page.fill('input[name=name]', 'tasks');
    await page.click('button:has-text("+ Add field")');
    // Wait for the new row: .last() would otherwise still find the default "title" row and rename it.
    await page.locator('input[aria-label="Field name"]').nth(1).waitFor();
    const fieldName = page.locator('input[aria-label="Field name"]').last();
    await fieldName.fill('label');
    await page.click('button:has-text("Save collection")');
    for (let i = 0; i < 50; i++) {
      const res = await s.api('/api/collections/tasks');
      if (res.ok) {
        const c = await res.json();
        if (!c.fields.some((f) => f.name === 'label') || !c.fields.some((f) => f.name === 'title')) throw new Error(`collection exists with fields ${c.fields.map((f) => f.name)}`);
        return `fields: ${c.fields.map((f) => f.name).join(', ')}`;
      }
      await page.waitForTimeout(100);
    }
    throw new Error('GET /api/collections/tasks never returned 200');
  });
  await step('geoPoint field: add it, then save a point in the dialog', async () => {
    await page.click('nav[aria-label=Collections] a:has-text("+ New")');
    await page.fill('input[name=name]', 'places');
    await page.click('button:has-text("+ Add field")');
    await page.locator('input[aria-label="Field name"]').nth(1).waitFor();
    await page.locator('input[aria-label="Field name"]').last().fill('loc');
    await page.locator('select[aria-label="Field type"]').last().selectOption('geoPoint');
    await page.click('button:has-text("Save collection")');
    await page.locator('h1', { hasText: 'places' }).waitFor();
    await page.click('button:has-text("New record")');
    const dialog = page.locator('dialog[open]');
    await dialog.waitFor();
    await dialog.locator('input[name=title]').fill('Sofia');
    await dialog.locator('input[name="loc.lon"]').fill('23.3219');
    await dialog.locator('input[name="loc.lat"]').fill('42.6977');
    await dialog.locator('button[type=submit]').click();
    await dialog.waitFor({ state: 'detached', timeout: 10_000 }).catch(() => dialog.waitFor({ state: 'hidden' }));
    const list = await (await s.api(`/api/collections/places/records?filter=${encodeURIComponent('loc.lat > 42 && loc.lon < 24')}`)).json();
    if (list.totalItems !== 1) throw new Error(`API finds ${list.totalItems} matching records`);
    return `API stores ${JSON.stringify(list.items[0].loc)}`;
  });
  await step('create a view collection: records are read-only', async () => {
    await page.click('nav[aria-label=Collections] a:has-text("+ New")');
    await page.fill('input[name=name]', 'note_titles');
    await page.locator('select[name=type]').selectOption('view');
    await page.fill('textarea[name=viewQuery]', 'SELECT id, title FROM notes');
    await page.click('button:has-text("Save collection")');
    await page.locator('h1', { hasText: 'note_titles' }).waitFor();
    const c = await (await s.api('/api/collections/note_titles')).json();
    if (c.type !== 'view' || c.fields.map((f) => f.name).join(',') !== 'id,title') throw new Error(`API shows ${c.type} with ${c.fields?.map((f) => f.name)}`);
    await page.waitForFunction(() => document.querySelectorAll('tbody tr').length >= 3);
    const rows = await page.locator('tbody tr').count();
    const api = await count('note_titles');
    if (rows !== api) throw new Error(`UI shows ${rows} rows, API has ${api}`);
    if (await page.locator('button:has-text("New record"), tbody button:has-text("Delete")').count()) throw new Error('write buttons shown for a view');
    await page.locator('tbody tr').first().click();
    const dialog = page.locator('dialog[open]');
    await dialog.waitFor();
    if (await dialog.locator('button[type=submit]').count()) throw new Error('the record dialog offers Save for a view');
    if (!(await dialog.locator('input[name=title]').isDisabled())) throw new Error('view record inputs are editable');
    await dialog.locator('button:has-text("Close")').click();
    await dialog.waitFor({ state: 'detached', timeout: 10_000 }).catch(() => dialog.waitFor({ state: 'hidden' }));
    return `fields ${c.fields.map((f) => f.name).join(', ')}; ${rows} rows; no write controls`;
  });
  await step('import/export: the export lists every collection, a failed import shows its errors, an import adds one', async () => {
    await page.click('nav[aria-label=System] a:has-text("Import/export")');
    await page.waitForFunction(() => (document.querySelector('textarea[name=exportJson]')?.value ?? '').length > 0);
    const exported = JSON.parse(await page.locator('textarea[name=exportJson]').inputValue());
    const api = (await (await s.api('/api/collections?perPage=200')).json()).items;
    if (exported.length !== api.length) throw new Error(`export has ${exported.length} collections, API ${api.length}`);
    if (exported.some((c) => 'created' in c || 'updated' in c)) throw new Error('the export keeps timestamps');
    const importButton = page.locator('button:text-is("Import")');
    // the review names what deleteMissing would delete (nothing is imported here)
    await page.fill('textarea[name=importJson]', JSON.stringify(exported.filter((c) => c.name !== 'tasks')));
    await page.check('input[name=deleteMissing]');
    await page.locator('.review .danger-text', { hasText: 'tasks' }).waitFor();
    await page.click('button:text-is("Clear")');
    // a failed check: the server's errors are shown and nothing is kept
    await page.fill('textarea[name=importJson]', JSON.stringify([{ name: 'ui_bad', type: 'base', listRule: 'nope = 1' }]));
    await page.locator('.review', { hasText: 'ui_bad' }).waitFor();
    const errorsBefore = consoleErrors.length;
    await importButton.click();
    await page.locator('pre.error').waitFor();
    // Chrome logs the expected 400 as a console error; keep any other error.
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    const errorText = await page.locator('pre.error').textContent();
    if (!errorText.includes('listRule')) throw new Error(`error shown: ${errorText}`);
    if ((await s.api('/api/collections/ui_bad')).ok) throw new Error('the failed import kept ui_bad');
    // a good import: a new collection and a changed rule on an existing one
    await page.fill('textarea[name=importJson]', JSON.stringify([
      { name: 'ui_imported', type: 'base', listRule: '', fields: [{ name: 'title', type: 'text', max: 40 }] },
      { name: 'tasks', viewRule: '' },
    ]));
    await page.locator('.review', { hasText: 'ui_imported' }).waitFor();
    await importButton.click();
    await page.locator('p.ok[role=status]', { hasText: 'Imported 2 collections' }).waitFor();
    const c = await (await s.api('/api/collections/ui_imported')).json();
    if (c.listRule !== '' || !c.fields?.some((f) => f.name === 'title' && f.max === 40)) throw new Error(`ui_imported: ${JSON.stringify(c).slice(0, 200)}`);
    const tasks = await (await s.api('/api/collections/tasks')).json();
    if (tasks.viewRule !== '' || !tasks.fields.some((f) => f.name === 'label')) throw new Error(`tasks after the import: viewRule ${tasks.viewRule}, fields ${tasks.fields.map((f) => f.name)}`);
    await page.locator('nav[aria-label=Collections] a', { hasText: 'ui_imported' }).waitFor();
    return `${exported.length} collections exported; the failed import showed its errors; ui_imported created, tasks changed`;
  });
  await step('edit a collection: rename it and a field (data kept), then remove the field', async () => {
    const before = await (await s.api('/api/collections/ui_imported')).json();
    const titleId = before.fields.find((f) => f.name === 'title').id;
    await s.api('/api/collections/ui_imported/records', { method: 'POST', body: JSON.stringify({ title: 'Hello' }) });
    await page.locator('nav[aria-label=Collections] a[href$="/collections/ui_imported"]').click();
    await page.locator('h1', { hasText: 'ui_imported' }).waitFor();
    await page.click('button:has-text("Edit collection")');
    await page.fill('input[aria-label="Collection name"]', 'ui_renamed');
    const names = page.locator('input[aria-label="Field name"]');
    await names.first().waitFor();
    await names.first().fill('heading');
    await page.click('button:has-text("Save collection")');
    await page.locator('h1', { hasText: 'ui_renamed' }).waitFor();
    const renamed = await (await s.api('/api/collections/ui_renamed')).json();
    const heading = renamed.fields?.find((f) => f.name === 'heading');
    if (heading?.id !== titleId) throw new Error(`fields after the rename: ${JSON.stringify(renamed.fields?.map((f) => [f.name, f.id]))}`);
    const rows = (await (await s.api('/api/collections/ui_renamed/records')).json()).items;
    if (rows.length !== 1 || rows[0].heading !== 'Hello') throw new Error(`records after the rename: ${JSON.stringify(rows)}`);
    await page.click('button:has-text("Edit collection")');
    await page.click('button[aria-label="Remove field heading"]');
    await page.locator('button[aria-label="Keep field heading"]').waitFor();
    await page.click('button:has-text("Save collection")');
    for (let i = 0; i < 50; i++) {
      const c = await (await s.api('/api/collections/ui_renamed')).json();
      if (!c.fields.some((f) => f.name === 'heading')) return `ui_imported renamed to ui_renamed, title to heading (same id, data kept), then heading removed: ${c.fields.map((f) => f.name).join(', ')}`;
      await page.waitForTimeout(100);
    }
    throw new Error('heading was never removed');
  });
  await step('auth options: identity field error, then manageRule and a token lifetime', async () => {
    await page.locator('nav[aria-label=Collections] a[href$="/collections/users"]').click();
    await page.locator('h1', { hasText: 'users' }).waitFor();
    await page.click('button:has-text("Edit collection")');
    await page.locator('input[name=identityFields]').waitFor();
    // "name" has no UNIQUE index, so PocketBase's check refuses it.
    await page.fill('input[name=identityFields]', 'email,name');
    const errorsBefore = consoleErrors.length;
    await page.click('button:has-text("Save collection")');
    const error = page.locator('form p.error');
    await error.waitFor();
    // Chrome logs the expected 400 as a console error; keep any other error.
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    const message = await error.innerText();
    if (!message.includes('UNIQUE')) throw new Error(`error shown: ${message}`);
    await page.fill('input[name=identityFields]', 'email');
    // Inputs with a bound [name] carry it only inside Angular's form; they are found by their aria-label.
    await page.locator('input[aria-label="manageRule locked"]').uncheck();
    await page.fill('input[aria-label="manageRule"]', '@request.auth.id = "nobody"');
    await page.fill('input[aria-label="authToken duration"]', '3600');
    await page.click('button:has-text("Save collection")');
    await page.locator('input[name=identityFields]').waitFor({ state: 'detached' });
    const c = await (await s.api('/api/collections/users')).json();
    if (c.manageRule !== '@request.auth.id = "nobody"' || c.authToken?.duration !== 3600 || c.passwordAuth?.identityFields?.join() !== 'email')
      throw new Error(`API shows manageRule ${c.manageRule}, authToken ${c.authToken?.duration}, identityFields ${c.passwordAuth?.identityFields}`);
    return `"${message.slice(0, 60)}", then manageRule, authToken ${c.authToken.duration} s`;
  });
  await step('OAuth2: missing secret error, then a provider that auth-methods lists', async () => {
    await page.locator('nav[aria-label=Collections] a[href$="/collections/users"]').click();
    await page.locator('h1', { hasText: 'users' }).waitFor();
    await page.click('button:has-text("Edit collection")');
    await page.locator('input[name=oauth2Enabled]').check();
    await page.locator('select[aria-label="Provider to add"]').selectOption('github');
    await page.click('button:has-text("+ Add provider")');
    await page.fill('input[aria-label="github client id"]', 'admin-ui-client');
    const errorsBefore = consoleErrors.length;
    await page.click('button:has-text("Save collection")');
    const error = page.locator('form p.error');
    await error.waitFor();
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    const message = await error.innerText();
    if (!message.includes('oauth2.providers.0.clientSecret')) throw new Error(`error shown: ${message}`);
    await page.fill('input[aria-label="github client secret"]', 'admin-ui-secret');
    await page.click('button:has-text("Save collection")');
    await page.locator('input[name=oauth2Enabled]').waitFor({ state: 'detached' });
    const methods = await (await fetch(`${s.url}/api/collections/users/auth-methods`)).json();
    const github = methods.oauth2?.providers?.find((p) => p.name === 'github');
    if (!methods.oauth2?.enabled || !github?.authURL.includes('client_id=admin-ui-client'))
      throw new Error(`auth-methods: ${JSON.stringify(methods.oauth2).slice(0, 200)}`);
    return `"${message.slice(0, 70)}", then auth-methods lists ${github.displayName}`;
  });
  await step('OAuth2: Apple client secret generated in the form', async () => {
    await page.locator('nav[aria-label=Collections] a[href$="/collections/users"]').click();
    await page.locator('h1', { hasText: 'users' }).waitFor();
    await page.click('button:has-text("Edit collection")');
    await page.locator('select[aria-label="Provider to add"]').selectOption('apple');
    await page.click('button:has-text("+ Add provider")');
    await page.fill('input[aria-label="apple client id"]', 'com.example.web');
    await page.click('button:has-text("Generate secret")');
    await page.fill('input[aria-label="Apple team id"]', 'ABCDE12345');
    await page.fill('input[aria-label="Apple key id"]', 'KEY1234567');
    // No key yet: the server's validation error is shown.
    const errorsBefore = consoleErrors.length;
    await page.click('button:has-text("Generate and fill the client secret")');
    const error = page.locator('.provider [role=alert]');
    await error.waitFor();
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    const message = await error.innerText();
    if (!message.includes('privateKey: Cannot be blank.')) throw new Error(`error shown: ${message}`);
    const key = generateKeyPairSync('ec', { namedCurve: 'P-256' });
    await page.fill('textarea[aria-label="Apple private key"]', key.privateKey.export({ type: 'pkcs8', format: 'pem' }));
    await page.click('button:has-text("Generate and fill the client secret")');
    await page.locator('.provider [role=status]').waitFor();
    const secret = await page.locator('input[aria-label="apple client secret"]').inputValue();
    const [h, c, sig] = secret.split('.');
    const claims = JSON.parse(Buffer.from(c ?? '', 'base64url').toString() || '{}');
    const verifies = !!sig && verify('sha256', Buffer.from(`${h}.${c}`), { key: key.publicKey, dsaEncoding: 'ieee-p1363' }, Buffer.from(sig, 'base64url'));
    if (!verifies || claims.sub !== 'com.example.web' || claims.iss !== 'ABCDE12345' || claims.exp - claims.iat !== 15777000)
      throw new Error(`secret in the form: verifies ${verifies}, claims ${JSON.stringify(claims)}`);
    await page.click('button:has-text("Save collection")');
    await page.locator('input[name=oauth2Enabled]').waitFor({ state: 'detached' });
    const methods = await (await fetch(`${s.url}/api/collections/users/auth-methods`)).json();
    const apple = methods.oauth2?.providers?.find((p) => p.name === 'apple');
    if (!apple?.authURL.includes('client_id=com.example.web')) throw new Error(`auth-methods: ${JSON.stringify(methods.oauth2).slice(0, 200)}`);
    return `"${message.slice(0, 60)}", then a secret that verifies (${claims.exp - claims.iat} s); auth-methods lists ${apple.displayName}`;
  });
  await step('a saved collection: whoever has gone to another page meanwhile stays there', async () => {
    await page.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).click();
    await page.locator('h1', { hasText: 'notes' }).waitFor();
    await page.click('button:has-text("Edit collection")');
    // the list of collections, which the page loads after the save, waits until the settings page is open
    let release;
    const held = new Promise((r) => { release = r; }), isList = (url) => url.pathname === '/api/collections';
    await page.route(isList, async (route) => { await held; await route.continue(); });
    try {
      await page.click('button:has-text("Save collection")');
      await page.locator('button:has-text("Save collection")').waitFor({ state: 'detached' });
      await page.click('nav[aria-label=System] a:has-text("Settings")');
      await page.locator('h1', { hasText: 'Settings' }).waitFor();
      const list = page.waitForResponse((r) => isList(new URL(r.url())));
      release();
      await (await list).finished();
      await page.waitForTimeout(300); // time for a jump that must not happen
    } finally {
      release();
      await page.unroute(isList);
    }
    if (!page.url().endsWith('/settings')) throw new Error(`the page went to ${new URL(page.url()).hash}`);

    // the same, when the other page is still on its way: its code arrives after the list (a new page has none of it yet)
    await page.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).click();
    await page.locator('h1', { hasText: 'notes' }).waitFor();
    await page.reload();
    await page.click('button:has-text("Edit collection")');
    await page.locator('button:has-text("Save collection")').waitFor();
    let releaseList, releaseCode;
    const listHeld = new Promise((r) => { releaseList = r; }), codeHeld = new Promise((r) => { releaseCode = r; });
    const isCode = (url) => url.pathname.endsWith('.js');
    await page.route(isList, async (route) => { await listHeld; await route.continue(); });
    await page.route(isCode, async (route) => { await codeHeld; await route.continue(); });
    try {
      const asked = page.waitForRequest((r) => isList(new URL(r.url())));
      await page.click('button:has-text("Save collection")');
      await asked;
      const code = page.waitForRequest((r) => isCode(new URL(r.url())));
      await page.click('nav[aria-label=System] a:has-text("Settings")');
      await code;
      const list = page.waitForResponse((r) => isList(new URL(r.url())));
      releaseList();
      await (await list).finished();
      await page.waitForTimeout(300); // time for a jump that must not happen
      releaseCode();
      await page.locator('h1', { hasText: 'Settings' }).waitFor({ timeout: 5000 });
    } finally {
      releaseList();
      releaseCode();
      await page.unroute(isList);
      await page.unroute(isCode);
    }
    return 'the settings page stays open, and opens when it was still on its way';
  });
  await step('settings: validation error, then save', async () => {
    await page.click('nav[aria-label=System] a:has-text("Settings")');
    await page.locator('h1', { hasText: 'Settings' }).waitFor();
    await page.locator('input[name=appName]').waitFor();
    await page.fill('input[name=appURL]', 'not a url');
    const errorsBefore = consoleErrors.length;
    await saveSettings(400);
    await page.locator('p.error', { hasText: 'Must be a valid URL.' }).first().waitFor({ timeout: 5000 });
    // Chrome logs the expected 400 as a console error; keep any other error.
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    await page.fill('input[name=appURL]', 'https://admin-test.example.com');
    await page.fill('input[name=appName]', 'Admin UI test');
    await page.fill('input[name=maxDays]', '9');
    await saveSettings();
    const saved = await (await s.api('/api/settings')).json();
    const got = `${saved.meta.appName} | ${saved.meta.appURL} | maxDays ${saved.logs.maxDays}`;
    if (got !== 'Admin UI test | https://admin-test.example.com | maxDays 9') throw new Error(`API shows ${got}`);
    return 'API confirms the invalid URL was refused and the new values saved';
  });
  await step('settings: enable the batch API, then a batch request works', async () => {
    const batch = () => s.api('/api/batch', { method: 'POST', body: JSON.stringify({ requests: [
      { method: 'POST', url: '/api/collections/notes/records', body: { title: 'batch from admin test', owner: s.userId } }] }) });
    const off = (await batch()).status;
    if (off !== 403) throw new Error(`batch before enabling answered ${off}, expected 403`);
    await page.check('input[name=batchEnabled]');
    await page.fill('input[name=batchMaxRequests]', '10');
    await saveSettings();
    const saved = (await (await s.api('/api/settings')).json()).batch;
    if (!saved.enabled || saved.maxRequests !== 10) throw new Error(`API shows batch ${JSON.stringify(saved)}`);
    const on = await batch();
    if (on.status !== 200 || (await count('notes', "title = 'batch from admin test'")) !== 1) throw new Error(`batch after enabling answered ${on.status}`);
    // Leave the data as the restore step expects it.
    await s.api(`/api/collections/notes/records/${(await on.json())[0].body.id}`, { method: 'DELETE' });
    // the API preview knows it at once, without loading the page again
    await page.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).click();
    await page.click('button:has-text("API preview")');
    const topic = page.locator('dialog[open] nav button', { hasText: 'Batch' });
    await topic.waitFor();
    if (/off/.test(await topic.innerText())) throw new Error('the API preview still says that batches are off');
    await page.keyboard.press('Escape');
    await page.click('nav[aria-label=System] a:has-text("Settings")');
    await page.locator('input[name=batchEnabled]').waitFor();
    return 'batch refused while off; enabled in the UI; a batch create then worked; the API preview follows';
  });
  await step('settings: a rate limit rule limits guests, then off again', async () => {
    const section = page.locator('[data-rate-limits]');
    const health = async (n) => { const out = []; for (let i = 0; i < n; i++) out.push((await fetch(`${s.url}/api/health`)).status); return out.join(' '); };
    await section.locator('input[name=rateEnabled]').check();
    await section.locator('.rule').first().waitFor(); // the default rules, drawn after the check
    const before = await section.locator('.rule').count();
    await section.locator('button:has-text("Add rule")').click();
    const rule = section.locator('.rule').nth(before);
    await rule.waitFor();
    const errorsBefore = consoleErrors.length;
    await saveSettings(400);
    await section.locator('p.error', { hasText: 'Cannot be blank.' }).waitFor({ timeout: 5000 });
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 400/.test(m)));
    await rule.locator('input[name=ruleLabel]').fill('GET /api/health');
    await rule.locator('input[name=ruleMax]').fill('2');
    await rule.locator('input[name=ruleDuration]').fill('60');
    await rule.locator('select[name=ruleAudience]').selectOption('@guest');
    await saveSettings();
    const stored = (await (await s.api('/api/settings')).json()).rateLimits;
    const last = JSON.stringify(stored.rules.at(-1));
    if (!stored.enabled || stored.rules.length !== before + 1 || !/"label":"GET \/api\/health"/.test(last) || !/"audience":"@guest"/.test(last)) throw new Error(`API shows ${JSON.stringify(stored)}`);
    const limited = await health(3);
    if (limited !== '200 200 429') throw new Error(`three guest requests answered ${limited}`);
    await rule.locator('button:has-text("Remove")').click();
    await section.locator('input[name=rateEnabled]').uncheck();
    await saveSettings();
    const after = (await (await s.api('/api/settings')).json()).rateLimits;
    if (after.enabled || after.rules.length !== before || (await health(3)) !== '200 200 200') throw new Error(`after switching off: ${JSON.stringify(after)}`);
    return 'an empty rule refused; 2 a minute for guests: 200 200 429; removed and off again: no limit';
  });
  await step('settings: automatic backups scheduled, shown on the Backups page, then off again', async () => {
    const section = page.locator('[data-backup-schedule]');
    const stored = async () => { const b = (await (await s.api('/api/settings')).json()).backups; return `${b.cron}|${b.cronMaxKeep}`; };
    const expectStored = async (want) => { const got = await stored(); if (got !== want) throw new Error(`API shows ${got}, expected ${want}`); };
    await section.locator('select[name=backupPreset]').selectOption('0 0 * * 0');
    await section.locator('input[name=backupKeep]').fill('4');
    await saveSettings();
    await expectStored('0 0 * * 0|4');
    await section.locator('select[name=backupPreset]').selectOption('custom');
    await section.locator('input[name=backupCron]').fill('30 2 * * *');
    await saveSettings();
    await expectStored('30 2 * * *|4');
    const jobs = await (await s.api('/api/crons')).json();
    if (!jobs.some((j) => j.id === '__pbAutoBackup__' && j.expression === '30 2 * * *')) throw new Error(`cron jobs: ${JSON.stringify(jobs)}`);
    await page.click('nav[aria-label=System] a:has-text("Backups")');
    await page.locator('[data-schedule]', { hasText: '30 2 * * * (UTC), the newest 4 kept' }).waitFor({ timeout: 5000 });
    await page.click('[data-schedule] a');
    await section.locator('select[name=backupPreset]').waitFor();
    if ((await section.locator('select[name=backupPreset]').inputValue()) !== 'custom') throw new Error('the page does not show the custom schedule');
    await section.locator('select[name=backupPreset]').selectOption('');
    await saveSettings();
    await expectStored('|4');
    return 'weekly, then a custom time, each in the API and as a cron job; the Backups page shows it; off again';
  });
  await step('settings: S3 for files and backups, test buttons, then off again', async () => {
    const s3 = await startS3({ buckets: ['files', 'backups'] });
    try {
      const fill = async (test, form, bucket) => {
        const section = page.locator(`fieldset[data-s3=${test}]`);
        await section.locator(`input[name=${form}Enabled]`).check();
        await section.locator(`input[name=${form}Endpoint]`).fill(s3.url);
        await section.locator(`input[name=${form}Bucket]`).fill(bucket);
        await section.locator(`input[name=${form}Region]`).fill(s3.region);
        await section.locator(`input[name=${form}AccessKey]`).fill(s3.accessKey);
        await section.locator(`input[name=${form}Secret]`).fill(s3.secret);
        await section.locator(`input[name=${form}ForcePathStyle]`).check();
        return section;
      };
      const files = await fill('storage', 's3', 'files');
      const backups = await fill('backups', 'backupsS3', 'backups');
      await saveSettings();
      for (const section of [files, backups]) {
        await section.locator('button:has-text("Test the saved settings")').click();
        await section.locator('[role=status]', { hasText: 'Connection works' }).waitFor({ timeout: 10_000 });
      }
      // A record file and a backup now go to the buckets.
      const form = new FormData();
      form.append('title', 'note on S3');
      form.append('owner', s.userId);
      form.append('attachment', new Blob(['stored on S3\n']), 'on-s3.txt');
      const rec = await (await fetch(`${s.url}/api/collections/notes/records`, { method: 'POST', headers: { authorization: s.token }, body: form })).json();
      if (!s3.keys('files').some((k) => k.endsWith('/' + rec.attachment))) throw new Error(`files bucket holds: ${s3.keys('files').join(', ') || 'nothing'}`);
      await s.api(`/api/collections/notes/records/${rec.id}`, { method: 'DELETE' });
      const created = await s.api('/api/backups', { method: 'POST', body: JSON.stringify({ name: 'on_s3.zip' }) });
      if (created.status !== 204 || !s3.keys('backups').includes('on_s3.zip')) throw new Error(`backup on S3: ${created.status}, bucket holds ${s3.keys('backups').join(', ') || 'nothing'}`);
      await s.api('/api/backups/on_s3.zip', { method: 'DELETE' });
      // Off again, so the restore step below uses the local backups.
      await files.locator('input[name=s3Enabled]').uncheck();
      await backups.locator('input[name=backupsS3Enabled]').uncheck();
      await saveSettings();
      const saved = await (await s.api('/api/settings')).json();
      if (saved.s3.enabled || saved.backups.s3.enabled) throw new Error('API still shows S3 enabled');
      return 'saved in the UI, both tests passed, a record file and a backup reached the buckets, switched off';
    } finally {
      await s3.stop();
    }
  });
  // Emails (B8) through a fake SMTP server (tests/lib/smtp.mjs); the links in the emails open the public confirm pages.
  const smtp = await startSmtp({ username: 'mailer', password: 'mail-pass' });
  try {
    const linkIn = (m, kind) => new RegExp(`href="([^"]*/_/#/auth/confirm-${kind}/[^"]+)"`).exec(mailParts(m.raw)['text/html'] ?? '')?.[1];
    const subjectOf = (m) => /^Subject: (.*)$/m.exec(m.raw)?.[1];
    // A page of its own for the email links, as a user would open them from a mail client.
    const openLink = async (url) => {
      const p = await context.newPage();
      p.on('pageerror', (e) => consoleErrors.push(e.message));
      p.on('console', (m) => { if (m.type() === 'error') consoleErrors.push(m.text()); });
      await p.goto(url);
      return p;
    };
    await step('mail settings: SMTP saved in the UI, then a test email arrives', async () => {
      await page.click('nav[aria-label=System] a:has-text("Settings")');
      await page.locator('h1', { hasText: 'Settings' }).waitFor();
      const mail = page.locator('fieldset[data-mail]');
      await mail.locator('input[name=senderName]').waitFor();
      await page.fill('input[name=appURL]', s.url); // the email links then open this server
      await mail.locator('input[name=senderName]').fill('Admin Test');
      await mail.locator('input[name=senderAddress]').fill('noreply@example.test');
      await mail.locator('input[name=smtpEnabled]').check();
      await mail.locator('input[name=smtpHost]').fill('127.0.0.1');
      await mail.locator('input[name=smtpPort]').fill(String(smtp.port));
      await mail.locator('input[name=smtpUsername]').fill('mailer');
      await mail.locator('input[name=smtpPassword]').fill('mail-pass');
      await saveSettings();
      const saved = await (await s.api('/api/settings')).json();
      if (!saved.smtp.enabled || saved.smtp.port !== smtp.port || saved.meta.senderAddress !== 'noreply@example.test')
        throw new Error(`API shows smtp ${JSON.stringify(saved.smtp)}, sender ${saved.meta.senderAddress}`);
      if ('password' in saved.smtp) throw new Error('the API returned the SMTP password');
      await mail.locator('input[name=testTo]').fill('test-to@example.test');
      await mail.locator('select[name=testTemplate]').selectOption('password-reset');
      await mail.locator('select[name=testCollection]').selectOption('users');
      await mail.locator('button:has-text("Send test email")').click();
      await mail.locator('[role=status]', { hasText: 'Sent to test-to@example.test' }).waitFor({ timeout: 10_000 });
      const m = await smtp.waitFor((x) => x.to.includes('test-to@example.test'));
      if (!/Reset your Admin UI test password/.test(subjectOf(m) ?? '')) throw new Error(`test email subject: ${subjectOf(m)}`);
      return `SMTP on port ${smtp.port}; test email "${subjectOf(m)}" from ${m.from}`;
    });
    await step('email templates: a new verification subject is used', async () => {
      await page.locator('nav[aria-label=Collections] a[href$="/collections/users"]').click();
      await page.locator('h1', { hasText: 'users' }).waitFor();
      await page.click('button:has-text("Edit collection")');
      await page.locator('details.template summary', { hasText: 'Verification' }).click();
      await page.fill('input[aria-label="verificationTemplate subject"]', 'Please verify your {APP_NAME} account');
      await page.click('button:has-text("Save collection")');
      await page.locator('input[name=otpEnabled]').waitFor({ state: 'detached' });
      const c = await (await s.api('/api/collections/users')).json();
      if (c.verificationTemplate?.subject !== 'Please verify your {APP_NAME} account' || !c.resetPasswordTemplate?.body.includes('{TOKEN}'))
        throw new Error(`API shows ${JSON.stringify(c.verificationTemplate).slice(0, 120)}`);
      smtp.clear();
      const res = await fetch(`${s.url}/api/collections/users/request-verification`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ email: 'ann@example.test' }) });
      const m = await smtp.waitFor((x) => x.to.includes('ann@example.test'));
      if (res.status !== 204 || subjectOf(m) !== 'Please verify your Admin UI test account') throw new Error(`request ${res.status}, subject ${subjectOf(m)}`);
      return `subject "${subjectOf(m)}"; other templates untouched`;
    });
    await step('email links: the confirm pages verify, reset the password and change the email', async () => {
      const done = [];
      // A token without its claims is refused on the page, without a request.
      let p = await openLink(`${s.url}/_/#/auth/confirm-verification/not-a-token`);
      await p.locator('[role=alert]', { hasText: 'Invalid or expired verification token.' }).waitFor();
      await p.close();
      // Verification: confirmed as the page opens.
      const verify = linkIn(await smtp.waitFor((x) => x.to.includes('ann@example.test')), 'verification');
      if (!verify?.startsWith(s.url)) throw new Error(`verification link: ${verify}`);
      p = await openLink(verify);
      await p.locator('[role=status]', { hasText: 'Successfully verified ann@example.test.' }).waitFor({ timeout: 10_000 });
      await p.close();
      const user = () => s.api(`/api/collections/users/records/${s.userId}`).then((r) => r.json());
      if (!(await user()).verified) throw new Error('the API shows the user unverified');
      done.push('verified');
      // Password reset: the new password, twice.
      smtp.clear();
      await fetch(`${s.url}/api/collections/users/request-password-reset`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ email: 'ann@example.test' }) });
      p = await openLink(linkIn(await smtp.waitFor((x) => x.to.includes('ann@example.test')), 'password-reset'));
      await p.locator('text=Type your new password for').waitFor();
      await p.fill('input[name=password]', 'new-password-1');
      await p.fill('input[name=passwordConfirm]', 'new-password-1');
      await p.click('button:has-text("Set new password")');
      await p.locator('[role=status]', { hasText: 'The password was successfully changed.' }).waitFor({ timeout: 10_000 });
      await p.close();
      const signIn = (identity, password) => fetch(`${s.url}/api/collections/users/auth-with-password`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity, password }) });
      const signedIn = await signIn('ann@example.test', 'new-password-1');
      if (signedIn.status !== 200) throw new Error(`sign-in with the new password answered ${signedIn.status}`);
      done.push('password reset');
      // Email change: requested by the signed-in user, confirmed with the password.
      smtp.clear();
      const annToken = (await signedIn.json()).token;
      const req = await fetch(`${s.url}/api/collections/users/request-email-change`, { method: 'POST', headers: { 'content-type': 'application/json', authorization: annToken }, body: JSON.stringify({ newEmail: 'ann2@example.test' }) });
      if (req.status !== 204) throw new Error(`request-email-change answered ${req.status}`);
      p = await openLink(linkIn(await smtp.waitFor((x) => x.to.includes('ann2@example.test')), 'email-change'));
      await p.locator('strong', { hasText: 'ann2@example.test' }).waitFor();
      await p.fill('input[name=password]', 'new-password-1');
      await p.click('button:has-text("Confirm new email")');
      await p.locator('[role=status]', { hasText: 'The email was successfully changed.' }).waitFor({ timeout: 10_000 });
      await p.close();
      if ((await user()).email !== 'ann2@example.test' || (await signIn('ann2@example.test', 'new-password-1')).status !== 200)
        throw new Error(`the API shows ${(await user()).email}`);
      done.push('email changed');
      return done.join(', ') + ' through the links in the emails';
    });
    await step('superuser: "Forgotten password" emails a link to the reset page', async () => {
      // Not submitted: a new superuser password would end this test's own superuser session.
      smtp.clear();
      const p = await openLink(`${s.url}/_/#/login`);
      await p.click('a:has-text("Forgotten password")');
      // The sign-in page has an email input too: wait for the reset form, or a slow machine fills the old page's input
      // and the form is sent empty (a 400).
      await p.locator('button:has-text("Send recovery link")').waitFor();
      await p.fill('input[name=email]', s.email);
      await p.click('button:has-text("Send recovery link")');
      await p.locator('[role=status]', { hasText: 'for the recovery link!' }).waitFor({ timeout: 10_000 });
      await p.close();
      const link = linkIn(await smtp.waitFor((x) => x.to.includes(s.email)), 'password-reset');
      const reset = await openLink(link);
      await reset.locator('strong', { hasText: s.email }).waitFor();
      const shown = await reset.locator('input[name=passwordConfirm]').count();
      await reset.close();
      if (shown !== 1) throw new Error('the reset page shows no password form');
      return 'recovery email sent; its link opens the new-password form for the superuser';
    });
  } finally {
    await smtp.stop();
  }

  await step('backups: restore brings the old data back', async () => {
    // The backup from 'create a backup' has the seed notes; add one more, restore, and the extra note must be gone.
    const before = await count('notes');
    await s.api('/api/collections/notes/records', { method: 'POST', body: JSON.stringify({ title: 'after the backup', owner: s.userId }) });
    if ((await count('notes')) !== before + 1) throw new Error('could not add the extra note');
    await page.click('nav[aria-label=System] a:has-text("Backups")');
    await page.locator('h1', { hasText: 'Backups' }).waitFor();
    const key = (await (await s.api('/api/backups')).json())[0].key;
    await page.locator('tbody tr', { hasText: key }).locator('button:has-text("Restore")').click();
    await page.locator('[role=status]', { hasText: 'Restored' }).waitFor({ timeout: 30_000 });
    const after = await count('notes');
    const extra = await count('notes', "title = 'after the backup'");
    if (extra !== 0 || after !== before) throw new Error(`after restore: ${after} notes (expected ${before}), extra note count ${extra}`);
    return `${before + 1} -> ${after} notes`;
  });
  await step('backups: upload, download link, delete', async () => {
    const key = (await (await s.api('/api/backups')).json())[0].key;
    const token = (await (await s.api('/api/files/token', { method: 'POST' })).json()).token;
    const bytes = Buffer.from(await (await fetch(`${s.url}/api/backups/${encodeURIComponent(key)}?token=${token}`)).arrayBuffer());
    await page.setInputFiles('input[name=upload]', { name: 'uploaded_copy.zip', mimeType: 'application/zip', buffer: bytes });
    await page.locator('tbody tr', { hasText: 'uploaded_copy.zip' }).waitFor({ timeout: 10_000 });
    const [download] = await Promise.all([
      page.waitForEvent('download', { timeout: 10_000 }),
      page.locator('tbody tr', { hasText: 'uploaded_copy.zip' }).locator('button:has-text("Download")').click(),
    ]);
    if (download.suggestedFilename() !== 'uploaded_copy.zip') throw new Error(`download named ${download.suggestedFilename()}`);
    await page.locator('tbody tr', { hasText: 'uploaded_copy.zip' }).locator('button:has-text("Delete")').click();
    await page.locator('tbody tr', { hasText: 'uploaded_copy.zip' }).waitFor({ state: 'detached', timeout: 10_000 });
    const keys = (await (await s.api('/api/backups')).json()).map((b) => b.key);
    if (keys.includes('uploaded_copy.zip')) throw new Error('API still lists the deleted backup');
    return `uploaded ${(bytes.length / 1024).toFixed(0)} KB, downloaded, deleted`;
  });
  await step('truncate a collection: every record deleted', async () => {
    await s.api('/api/collections', { method: 'POST', body: JSON.stringify({ name: 'ui_truncate', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }] }) });
    for (const t of ['one', 'two', 'three'])
      await s.api('/api/collections/ui_truncate/records', { method: 'POST', body: JSON.stringify({ title: t }) });
    await visit('collections/ui_truncate');
    await page.locator('h1', { hasText: 'ui_truncate' }).waitFor();
    await page.locator('tbody tr.clickable').first().waitFor();
    const before = await count('ui_truncate');
    await page.click('button:has-text("Truncate")');
    const ask = page.locator('dialog[open]');
    await ask.locator('input[name=confirmName]').fill('ui_truncate');
    await ask.locator('button[type=submit]').click();
    await page.locator('tbody td', { hasText: 'No records.' }).waitFor({ timeout: 10_000 });
    const after = await count('ui_truncate');
    await s.api('/api/collections/ui_truncate', { method: 'DELETE' });
    if (after !== 0) throw new Error(`${after} records left`);
    return `${before} -> ${after} records`;
  });
  // ---------- the tools that came with TASKS B37 ----------
  const until = async (what, test) => {
    for (let i = 0; i < 60; i++) { const v = await test(); if (v) return v; await page.waitForTimeout(100); }
    throw new Error(`never happened: ${what}`);
  };
  const json = async (path, init) => (await s.api(path, init)).json();
  const post = (path, body) => json(path, { method: 'POST', body: JSON.stringify(body) });
  const open = async (name) => {
    await visit(`collections/${name}`);
    await page.locator('h1', { hasText: name }).waitFor();
  };
  // Chrome logs an expected 400 as a console error; any other error is kept.
  const expect400 = async (work) => {
    const before = consoleErrors.length;
    await work();
    consoleErrors.push(...consoleErrors.splice(before).filter((m) => !/status of 400/.test(m)));
  };
  const confirmName = async (name) => {
    const dialog = page.locator('dialog[open]');
    await dialog.waitFor();
    const button = dialog.locator('button[type=submit]');
    await dialog.locator('input[name=confirmName]').fill(name + 'x');
    if (!(await button.isDisabled())) throw new Error('the button works without the right name');
    await dialog.locator('input[name=confirmName]').fill(name);
    await button.click();
  };
  const fieldBox = (name) => page.locator(`.field[data-field="${name}"]`);
  // Keeps the first answer to such a request back, until the returned function lets it through and the page has it.
  const holdFirst = async (pattern) => {
    let release, first = true, arrived;
    const free = new Promise((r) => { release = r; });
    const handler = async (route) => {
      if (!first) return route.continue();
      first = false;
      const response = await route.fetch();
      await free;
      arrived = page.waitForEvent('requestfinished', { predicate: (r) => r === route.request() });
      await route.fulfill({ response });
    };
    await page.route(pattern, handler);
    return async () => {
      if (first) throw new Error(`nothing asked for ${pattern}`);
      release();
      await until('the late answer', async () => arrived);
      await arrived;
      await page.evaluate(() => new Promise((r) => requestAnimationFrame(() => requestAnimationFrame(r))));
      await page.unroute(pattern, handler);
    };
  };

  await step('field options: a select, limits and a relation in a new collection, then changed and reordered', async () => {
    await page.click('nav[aria-label=Collections] a:has-text("+ New")');
    await page.fill('input[name=name]', 'ui_opts');
    await fieldBox('title').locator('summary').click();
    await fieldBox('title').locator('input[name=max]').fill('12');
    await fieldBox('title').locator('input[name=pattern]').fill('^[a-z ]+$');
    await fieldBox('title').locator('input[name=help]').fill('Lower case only');
    const add = async (name, type) => {
      const n = await page.locator('input[aria-label="Field name"]').count();
      await page.click('button:has-text("+ Add field")');
      await page.locator('input[aria-label="Field name"]').nth(n).waitFor();
      await page.locator('input[aria-label="Field name"]').nth(n).fill(name);
      await page.locator('select[aria-label="Field type"]').nth(n).selectOption(type);
      await fieldBox(name).waitFor();
    };
    await add('state', 'select');
    await fieldBox('state').locator('textarea[name=values]').fill('new\nin progress, waiting\ndone');
    await add('note', 'relation');
    await page.locator('select[aria-label="Related collection of note"]').selectOption({ label: 'notes' });
    await add('score', 'number');
    await fieldBox('score').locator('summary').click();
    await fieldBox('score').locator('input[name=min]').fill('-2');
    await fieldBox('score').locator('input[name=onlyInt]').check();
    await page.click('button:has-text("Save collection")');
    await page.locator('h1', { hasText: 'ui_opts' }).waitFor();
    let c = await json('/api/collections/ui_opts');
    const f = (name) => c.fields.find((x) => x.name === name);
    const notes = await json('/api/collections/notes');
    if (f('title').max !== 12 || f('title').pattern !== '^[a-z ]+$' || f('title').help !== 'Lower case only') throw new Error(`title: ${JSON.stringify(f('title'))}`);
    if (f('state').values.join('|') !== 'new|in progress, waiting|done' || f('state').maxSelect !== 1) throw new Error(`state: ${JSON.stringify(f('state'))}`);
    if (f('note').collectionId !== notes.id) throw new Error(`note: ${JSON.stringify(f('note'))}`);
    if (f('score').min !== -2 || f('score').max !== null || f('score').onlyInt !== true) throw new Error(`score: ${JSON.stringify(f('score'))}`);
    const ids = Object.fromEntries(c.fields.map((x) => [x.name, x.id]));
    await page.click('button:has-text("Edit collection")');
    await fieldBox('state').locator('summary').click();
    await fieldBox('state').locator('input[name=maxSelect]').fill('2');
    await page.click('button[aria-label="Move score up"]');
    await page.click('button[aria-label="Move score up"]');
    await page.click('button:has-text("Save collection")');
    c = await until('the change saved', async () => { const x = await json('/api/collections/ui_opts'); return x.fields.find((y) => y.name === 'state').maxSelect === 2 && x; });
    const order = c.fields.map((x) => x.name).join();
    if (order !== 'id,title,score,state,note,created,updated') throw new Error(`order: ${order}`);
    if (c.fields.some((x) => ids[x.name] !== x.id)) throw new Error('a field lost its id');
    return `title max 12 with a pattern, 3 select values, a relation, a number; then maxSelect 2 and the order ${order}`;
  });
  await step('indexes: a unique one is added, follows a renamed field, and goes with a removed one', async () => {
    await open('ui_opts');
    await page.click('button:has-text("Edit collection")');
    await page.check('input[aria-label="Index on title"]');
    await page.check('input[name=indexUnique]');
    await page.click('button:has-text("+ Add index")');
    await page.locator('textarea[aria-label="Index 1"]').waitFor();
    await page.check('input[aria-label="Index on score"]');
    await page.check('input[aria-label="Index on state"]');
    await page.click('button:has-text("+ Add index")');
    await page.locator('textarea[aria-label="Index 2"]').waitFor();
    await page.click('button:has-text("Save collection")');
    let c = await until('two indexes', async () => { const x = await json('/api/collections/ui_opts'); return x.indexes.length === 2 && x; });
    if (!/^CREATE UNIQUE INDEX `idx_\w{10}` ON `ui_opts` \(`title`\)$/.test(c.indexes[0])) throw new Error(`index: ${c.indexes[0]}`);
    await page.locator('textarea[aria-label="Index 1"]').waitFor({ state: 'detached' });
    await page.click('button:has-text("Edit collection")');
    await page.locator('input[aria-label="Field name"]').first().fill('heading');
    await page.click('button[aria-label="Remove field score"]');
    await page.click('button:has-text("Save collection")');
    c = await until('one index left', async () => { const x = await json('/api/collections/ui_opts'); return x.indexes.length === 1 && x; });
    if (!c.indexes[0].includes('(`heading`)')) throw new Error(`index after the rename: ${c.indexes[0]}`);
    await post('/api/collections/ui_opts/records', { heading: 'same' });
    const twice = await s.api('/api/collections/ui_opts/records', { method: 'POST', body: JSON.stringify({ heading: 'same' }) });
    if (twice.status !== 400) throw new Error(`the second record with the same heading: ${twice.status}`);
    return `${c.indexes[0]}; a second record with the same heading is refused`;
  });
  await step('view query: "Try the query" shows the error, then the fields and a sample', async () => {
    await page.click('nav[aria-label=Collections] a:has-text("+ New")');
    await page.locator('select[name=type]').selectOption('view');
    await page.fill('textarea[name=viewQuery]', 'SELECT title FROM notes');
    await expect400(async () => {
      await page.click('button:has-text("Try the query")');
      await page.locator('p.error', { hasText: 'missing required id column' }).waitFor();
    });
    await page.fill('textarea[name=viewQuery]', 'SELECT id, title FROM notes');
    await page.click('button:has-text("Try the query")');
    const table = page.locator('[aria-label="Sample of the view\'s records"]');
    await table.waitFor();
    const rows = await table.locator('tbody tr').count();
    if (rows !== await count('notes')) throw new Error(`${rows} sample rows`);
    await page.click('button:has-text("Cancel")');
    return `the reason, then ${rows} rows of id and title`;
  });
  await step('auth options: OTP, MFA with a rule, and tokens made invalid', async () => {
    const user = `ui-token-${Date.now()}@example.test`;
    await post('/api/collections/users/records', { email: user, password: 'password123', passwordConfirm: 'password123' });
    const signedIn = await post('/api/collections/users/auth-with-password', { identity: user, password: 'password123' });
    const refresh = () => s.api('/api/collections/users/auth-refresh', { method: 'POST', headers: { authorization: signedIn.token } });
    if ((await refresh()).status !== 200) throw new Error('the token does not work before');
    await open('users');
    await page.click('button:has-text("Edit collection")');
    await page.check('input[name=otpEnabled]');
    await page.fill('input[name=otpDuration]', '240');
    await page.fill('input[name=otpLength]', '6');
    await page.check('input[name=mfaEnabled]');
    await page.fill('input[name=mfaDuration]', '900');
    await page.fill('input[name=mfaRule]', 'name = "two factors"');
    await page.check('input[aria-label="Invalidate auth tokens"]');
    await page.click('button:has-text("Save collection")');
    await page.locator('input[name=identityFields]').waitFor({ state: 'detached' });
    const c = await json('/api/collections/users');
    if (c.otp.duration !== 240 || c.otp.length !== 6 || !c.otp.enabled || !c.mfa.enabled || c.mfa.duration !== 900 || c.mfa.rule !== 'name = "two factors"')
      throw new Error(`API shows ${JSON.stringify([c.otp, c.mfa])}`);
    const after = (await refresh()).status;
    if (after !== 401) throw new Error(`the old token still gives ${after}`);
    await s.api('/api/collections/users', { method: 'PATCH', body: JSON.stringify({ mfa: { enabled: false }, otp: { enabled: false } }) });
    return 'OTP 240 s with 6 digits, MFA 900 s with a rule; the old token gives 401';
  });
  await step('record dialog: pick a relation, then duplicate the record', async () => {
    const note = (await json(`/api/collections/notes/records?filter=${encodeURIComponent("title = 'seed note 2'")}`)).items[0];
    await open('ui_opts');
    await page.click('button:has-text("New record")');
    const dialog = page.locator('dialog[open]').first();
    await dialog.locator('input[name=heading]').fill('picked');
    if (!(await dialog.innerText()).includes('Lower case only')) throw new Error('the help text is missing');
    const wholeList = await holdFirst(/\/api\/collections\/notes\/records\?/);
    await dialog.locator('button[aria-label="Pick note"]').click();
    const picker = page.locator('sb-record-picker dialog[open]');
    await picker.waitFor();
    await picker.locator('input[name=pickerSearch]').fill('note 2');
    await picker.locator('button:has-text("Search")').click();
    await picker.locator('li', { hasText: 'seed note 2' }).waitFor();
    await wholeList(); // the list from before the search comes only now
    if ((await picker.locator('li').count()) !== 1) throw new Error(`the search shows ${await picker.locator('li').count()} records`);
    await picker.locator('li input').check();
    await picker.locator('button:text-is("Use")').click();
    await picker.waitFor({ state: 'detached' });
    if ((await dialog.locator('input[name=note]').inputValue()) !== note.id) throw new Error('the id is not in the box');
    await dialog.locator('button[type=submit]').click();
    const row = page.locator('tbody tr', { hasText: 'picked' });
    await row.waitFor();
    await row.click();
    await page.locator('dialog[open] button:has-text("Duplicate")').click();
    await page.locator('dialog[open] h2', { hasText: 'New record' }).waitFor();
    await page.locator('dialog[open] input[name=heading]').fill('picked again');
    await page.locator('dialog[open] button[type=submit]').click();
    await page.locator('tbody tr', { hasText: 'picked again' }).waitFor();
    const n = await count('ui_opts', `note = '${note.id}'`);
    if (n !== 2) throw new Error(`${n} records point to the note`);
    return 'found by text, saved, and duplicated with the same relation';
  });
  await step('lists: a late answer to an earlier question is dropped', async () => {
    await visit('settings');
    const notes = await holdFirst(/\/api\/collections\/notes\/records\?/);
    await page.click('nav[aria-label=Collections] a:has-text("notes")');
    await page.locator('h1', { hasText: 'notes' }).waitFor();
    await page.click('nav[aria-label=Collections] a:has-text("ui_opts")');
    await page.locator('tbody tr', { hasText: 'picked again' }).waitFor();
    await notes();
    const rows = await page.locator('tbody tr.clickable').allInnerTexts();
    if (rows.length !== (await count('ui_opts')) || !rows.some((r) => r.includes('picked again'))) throw new Error(`the table of ui_opts shows ${JSON.stringify(rows)}`);

    const logs = await holdFirst(/\/api\/logs\?/);
    await page.click('nav[aria-label=System] a:has-text("Logs")');
    await page.locator('h1', { hasText: 'Logs' }).waitFor();
    const filtered = page.waitForResponse((r) => /\/api\/logs\?.*NONE/.test(r.url()));
    await page.fill('input[name=filter]', "data.method = 'NONE'");
    await page.keyboard.press('Enter');
    await filtered;
    await logs();
    const entries = await page.locator('tbody tr.clickable').count();
    if (entries !== 0) throw new Error(`the filter that nothing matches shows ${entries} entries`);
    return 'a collection opened over another one, and a log filter';
  });
  await step('records: hide a column, then delete the ticked ones', async () => {
    await open('ui_opts');
    await page.locator('tbody tr.clickable').first().waitFor();
    await page.locator('details.columns summary').click();
    await page.uncheck('input[aria-label="Show column updated"]');
    await page.locator('thead button', { hasText: 'updated' }).waitFor({ state: 'detached' });
    await page.reload();
    await page.locator('tbody tr.clickable').first().waitFor();
    if (await page.locator('thead button', { hasText: 'updated' }).count()) throw new Error('the choice was forgotten');
    const before = await count('ui_opts');
    await page.locator('tbody tr', { hasText: 'picked again' }).locator('input[type=checkbox]').check();
    await page.locator('tbody tr', { hasText: 'same' }).locator('input[type=checkbox]').check();
    await page.click('button:has-text("Delete selected")');
    await until('two records fewer', async () => (await count('ui_opts')) === before - 2);
    return `${before} -> ${before - 2} records; the column stays hidden after a reload`;
  });
  await step('account actions: a token for a user works', async () => {
    await open('users');
    await page.locator('tbody tr', { hasText: 'ann' }).first().click();
    const dialog = page.locator('dialog[open]');
    await dialog.locator('.account summary').click();
    await dialog.locator('input[name=tokenSeconds]').fill('120');
    await dialog.locator('button:has-text("Make a token")').click();
    await dialog.locator('textarea[name=impersonateToken]').waitFor();
    const token = await dialog.locator('textarea[name=impersonateToken]').inputValue();
    const me = await s.api(`/api/collections/users/records/${s.userId}`, { headers: { authorization: token } });
    const claims = JSON.parse(Buffer.from(token.split('.')[1], 'base64url').toString());
    if (me.status !== 200 || claims.id !== s.userId || claims.refreshable !== false) throw new Error(`status ${me.status}, refreshable ${claims.refreshable}`);
    await dialog.locator('button:has-text("Cancel")').click();
    return 'a 120 s token that signs in as the user and cannot be renewed';
  });
  await step('SQL console: a query, an error, a change, and the earlier queries', async () => {
    await page.click('nav[aria-label=System] a:has-text("SQL console")');
    await page.fill('#sql-query', 'SELECT id, title, NULL AS empty_one FROM notes ORDER BY title');
    await page.press('#sql-query', 'Control+Enter');
    const table = page.locator('[aria-label="Query result"]');
    await table.waitFor();
    const rows = await table.locator('tbody tr').count();
    if (rows !== await count('notes')) throw new Error(`${rows} rows`);
    if (!(await table.innerText()).includes('NULL')) throw new Error('NULL is not shown');
    await expect400(async () => {
      await page.fill('#sql-query', 'SELECT nope FROM notes');
      await page.click('button:text-is("Run")');
      await page.locator('pre.error', { hasText: 'no such column: nope' }).waitFor();
    });
    await page.fill('#sql-query', "UPDATE notes SET title = 'seed note 3!' WHERE title = 'seed note 3'");
    await page.click('button:text-is("Run")');
    await page.locator('p[role=status]', { hasText: '1 row(s) changed' }).waitFor();
    if (await count('notes', "title = 'seed note 3!'") !== 1) throw new Error('the change is not in the API');
    const earlier = await page.locator('select[name=history] option').count();
    if (earlier !== 3) throw new Error(`${earlier - 1} earlier queries listed`); // the one that failed isn't kept
    return `${rows} rows, the error text, 1 row changed, 2 earlier queries`;
  });
  await step('logs: an entry opens, then every entry is deleted', async () => {
    await page.click('nav[aria-label=System] a:has-text("Logs")');
    await page.locator('tbody tr.clickable').first().click();
    const dialog = page.locator('dialog[open]');
    await dialog.locator('pre', { hasText: '"status"' }).waitFor();
    await dialog.locator('button:has-text("Close")').click();
    await dialog.waitFor({ state: 'detached' });
    await page.click('button:has-text("Delete all entries")');
    const left = await until('an almost empty log', async () => { const l = await json('/api/logs?perPage=1'); return l.totalItems < 20 && { n: l.totalItems }; });
    if (!(await page.locator('footer').innerText()).includes('kept')) throw new Error('how long entries are kept is not shown');
    return `the entry's data shown; ${left.n} entries after it`;
  });
  await step('delete a collection: only once its name is typed', async () => {
    await open('ui_opts');
    await page.click('button:has-text("Delete collection")');
    await page.locator('dialog[open] button:has-text("Cancel")').click();
    await page.locator('dialog[open]').waitFor({ state: 'detached' });
    if ((await s.api('/api/collections/ui_opts')).status !== 200) throw new Error('Cancel deleted it');
    await page.click('button:has-text("Delete collection")');
    await confirmName('ui_opts');
    await page.locator('nav[aria-label=Collections] a[href$="/collections/ui_opts"]').waitFor({ state: 'detached' });
    const status = (await s.api('/api/collections/ui_opts')).status;
    if (status !== 404) throw new Error(`the API still answers ${status}`);
    // a collection that a relation points to can't be deleted: the reason is shown
    await post('/api/collections', { name: 'ui_target', type: 'base' });
    await post('/api/collections', { name: 'ui_source', type: 'base', fields: [{ name: 'to', type: 'relation', collectionId: (await json('/api/collections/ui_target')).id }] });
    await open('ui_target');
    await expect400(async () => {
      await page.click('button:has-text("Delete collection")');
      await confirmName('ui_target');
      await page.locator('p.error[role=alert]').waitFor();
    });
    const reason = await page.locator('p.error[role=alert]').innerText();
    for (const name of ['ui_source', 'ui_target']) await s.api(`/api/collections/${name}`, { method: 'DELETE' });
    return `deleted; one in use answers "${reason.slice(0, 90)}"`;
  });
  await step('rich text: typed with styles, a list, a link, a table and a picture, stored as clean HTML', async () => {
    const articles = await (await s.api('/api/collections', { method: 'POST', body: JSON.stringify({ name: 'articles', type: 'base', fields: [
      { name: 'title', type: 'text' }, { name: 'body', type: 'editor', convertURLs: true }, { name: 'pictures', type: 'file', maxSelect: 5, maxSize: 5000000, mimeTypes: ['image/png'], thumbs: ['100x100'] }] }) })).json();
    if (!articles.id) throw new Error(JSON.stringify(articles));
    const form = new FormData();
    form.append('title', 'a picture');
    form.append('pictures', new Blob([await makePng(60, 40)], { type: 'image/png' }), 'red.png');
    const picture = await (await fetch(`${s.url}/api/collections/articles/records`, { method: 'POST', headers: { authorization: s.token }, body: form })).json();
    await visit('collections/articles');
    await page.locator('h1', { hasText: 'articles' }).waitFor();
    await page.click('button:has-text("New record")');
    const dialog = page.locator('dialog[open]'), tool = (name) => dialog.locator(`[role=toolbar] button[aria-label="${name}"]`);
    const text = page.frameLocator('dialog[open] iframe').locator('body[contenteditable=true]'), panel = dialog.locator('.panel');
    const write = (words) => page.keyboard.type(words);
    await dialog.locator('input[name=title]').fill('written here');
    await text.click();
    await write('Title');
    await dialog.locator('select[aria-label=Style]').selectOption('h2');
    await page.keyboard.press('End');
    await page.keyboard.press('Enter');
    await write('one ');
    await page.keyboard.press('ControlOrMeta+b');
    await write('two');
    await dialog.locator('[role=toolbar] button[aria-label=Bold][aria-pressed=true]').waitFor({ timeout: 5000 });
    await tool('Bold').click();
    await page.keyboard.press('Enter');
    await write('item');
    await tool('Bullet list').click();
    await page.keyboard.press('Enter'); // the caret stayed at the end of the line
    await write('inner');
    await tool('More indent').click();
    await page.keyboard.press('Enter');
    await tool('Less indent').click();
    await page.keyboard.press('Enter'); // out of the list
    // an address: one that would run code is refused; Enter sets the link and doesn't save the record; Escape closes only the row
    await tool('Link').click();
    await panel.locator('input[aria-label=Address]').fill('javascript:alert(1)');
    await page.keyboard.press('Enter');
    await dialog.locator('[role=alert]', { hasText: 'Type an address' }).waitFor({ timeout: 5000 });
    await page.keyboard.press('Escape');
    await panel.waitFor({ state: 'detached', timeout: 5000 });
    await tool('Link').click();
    await panel.locator('input[aria-label=Address]').fill('example.com/x');
    await panel.locator('label', { hasText: 'in a new tab' }).click();
    await panel.locator('input[aria-label=Address]').press('Enter');
    await panel.waitFor({ state: 'detached', timeout: 5000 });
    // a picture of a collection, by its thumbnail
    await tool('Picture, video or sound').click();
    await panel.locator('input[aria-label=Description]').fill('Red "one"');
    await panel.locator('select[aria-label="From a collection"]').selectOption('articles');
    await panel.locator('.media button').click();
    await page.frameLocator('dialog[open] iframe').locator('img').waitFor({ timeout: 5000 });
    await tool('Table').click();
    await panel.locator('label', { hasText: 'Rows' }).locator('input').fill('1');
    await panel.locator('label', { hasText: 'Columns' }).locator('input').fill('1');
    await panel.locator('button', { hasText: 'Insert' }).click();
    await write('a1'); // the caret is in the first cell
    await panel.locator('button', { hasText: 'Add a row' }).click();
    await write('a2');
    await panel.locator('button', { hasText: 'Add a column' }).click();
    await tool('Undo').click();
    await dialog.locator('button[type=submit]').click();
    await dialog.waitFor({ state: 'detached', timeout: 10_000 });
    const { body } = (await (await s.api(`/api/collections/articles/records?filter=${encodeURIComponent("title = 'written here'")}`)).json()).items[0];
    const expected = '<h2>Title</h2><p>one <b>two</b></p><ul><li>item<ul><li>inner</li></ul></li></ul>'
      + `<p><a href="https://example.com/x" target="_blank" rel="noopener">https://example.com/x</a><img src="/api/files/${picture.collectionId}/${picture.id}/${picture.pictures[0]}" alt="Red &quot;one&quot;"></p>`
      + '<table border="1" style="border-collapse: collapse; width: 100%;"><tbody><tr><td>a1</td></tr><tr><td>a2</td></tr></tbody></table>';
    if (body.replaceAll('&nbsp;', ' ') !== expected) throw new Error(`stored: ${body}`);
    // the table of records shows the words
    await page.locator('tbody td', { hasText: /^Title one two item inner/ }).waitFor({ timeout: 5000 });
    return `${body.length} characters`;
  });
  await step("rich text: what nobody changed stays as it was, a stored script doesn't run, pasted text is cleaned", async () => {
    const policy = (await fetch(`${s.url}/_/`)).headers.get('content-security-policy') ?? '';
    if (!/script-src 'self';/.test(policy) || /script-src[^;]*unsafe/.test(policy)) throw new Error(`the page's Content-Security-Policy: ${policy}`);
    const errorsBefore = consoleErrors.length;
    const ran = "top.document.title='it ran';parent.document.title='it ran'";
    const stored = `<div class="card" data-x="1"><custom-tag y>kept</custom-tag><!-- note --><pre>  a\n b</pre></div>\r\n<p>end<br></p><img src="x" onerror="${ran}">`
      + `<svg onload="${ran}"></svg><script>${ran}</script><a href="javascript:${ran}">link</a><details open ontoggle="${ran}">more</details><iframe srcdoc="<script>${ran}</script>"></iframe>`;
    const add = async (title, body) => (await (await s.api('/api/collections/articles/records', { method: 'POST', body: JSON.stringify({ title, body }) })).json()).id;
    const read = async (id) => (await (await s.api(`/api/collections/articles/records/${id}`)).json()).body;
    const [odd, whole, empty] = [await add('odd', stored), await add('whole page', '<!doctype html><html><head><title>t</title></head><body><p>x</p></body></html>'), await add('empty', '')];
    await page.reload();
    const dialog = page.locator('dialog[open]'), text = page.frameLocator('dialog[open] iframe').locator('body[contenteditable=true]');
    const open = async (id) => { await page.locator('tbody tr', { hasText: id }).click(); await dialog.waitFor(); };
    const save = async () => { await dialog.locator('button[type=submit]').click(); await dialog.waitFor({ state: 'detached', timeout: 10_000 }); };
    await open(odd);
    await text.locator('details[open]').waitFor({ timeout: 5000 });
    await page.waitForTimeout(300); // time for a script that must not run
    await dialog.locator('input[name=title]').fill('odd, with a new title');
    await save();
    if (await read(odd) !== stored) throw new Error(`the text changed: ${await read(odd)}`);
    if (/it ran/.test(await page.title())) throw new Error('a script of the stored text ran');
    // a whole page can only be edited as HTML: the frame would drop its head
    await open(whole);
    await dialog.locator('textarea[name=body]').waitFor({ timeout: 5000 });
    await dialog.locator('button[aria-label=HTML][aria-disabled=true]').waitFor({ timeout: 5000 });
    await dialog.locator('textarea[name=body]').fill('<!doctype html><html><head></head><body>y</body></html>');
    await save();
    if (await read(whole) !== '<!doctype html><html><head></head><body>y</body></html>') throw new Error(`the page became ${await read(whole)}`);
    await open(empty);
    await text.click();
    await text.evaluate((body, html) => {
      const data = new DataTransfer();
      data.setData('text/html', html);
      body.dispatchEvent(new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }));
    }, `<style>p{color:red}</style><p class="MsoNormal" style="color:red" onclick="${ran}">Pasted <span style="font-weight:700">bold</span><o:p></o:p></p><script>${ran}</script><p><a href="javascript:${ran}">a</a><!-- c --></p>`);
    await save();
    const pasted = (await read(empty)).replaceAll('&nbsp;', ' ');
    if (pasted !== '<p>Pasted <strong>bold</strong></p><p><a>a</a></p>') throw new Error(`pasted: ${pasted}`);
    // on a phone, the dialog and the buttons fit the screen
    await onPhone(async () => {
      await open(empty);
      await text.waitFor();
      const box = await dialog.boundingBox();
      if (box.x < 0 || box.x + box.width > 390 || await tooWide()) throw new Error(`the dialog is ${box.width} px wide on a screen of 390, and its content ${await tooWide()} px wider`);
      await dialog.locator('button', { hasText: 'Cancel' }).click();
    });
    // the browser says what it blocked: the scripts, and the picture that isn't there
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/Blocked script execution|Content Security Policy|status of 404/.test(m)));
    await s.api('/api/collections/articles', { method: 'DELETE' });
    await visit('collections');
    return 'the odd text is the same to the last character';
  });
  await step('map: a click, dragging, the arrow keys and a pasted link set the point; nothing is loaded before it opens', async () => {
    await (await s.api('/api/collections', { method: 'POST', body: JSON.stringify({ name: 'spots', type: 'base', fields: [{ name: 'title', type: 'text' }, { name: 'place', type: 'geoPoint' }] }) })).json();
    // OpenStreetMap's servers are never asked by a test: the browser gets this picture for each of theirs
    const asked = [], picture = await makePng(256, 256);
    const isMap = (url) => url.hostname.endsWith('openstreetmap.org');
    await page.route(isMap, async (route) => { asked.push({ url: route.request().url(), referer: (await route.request().allHeaders()).referer }); await route.fulfill({ status: 200, contentType: 'image/png', body: picture }); });
    try {
      await visit('collections/spots');
      await page.locator('h1', { hasText: 'spots' }).waitFor();
      await page.click('button:has-text("New record")');
      const dialog = page.locator('dialog[open]'), map = dialog.locator('.map'), lon = dialog.locator('input[aria-label=Longitude]'), lat = dialog.locator('input[aria-label=Latitude]');
      await dialog.locator('input[name=title]').fill('by map');
      if (asked.length) throw new Error(`the map's server was asked before the map was open: ${asked[0].url}`);
      const open = dialog.locator('button[aria-label="Map for place"]');
      await open.click();
      await map.locator('img').first().waitFor();
      const point = async () => [Number(await lon.inputValue()), Number(await lat.inputValue())];
      const becomes = async (what, right) => { for (let i = 0; i < 50 && !right(await point()); i++) await page.waitForTimeout(50); const p = await point(); if (!right(p)) throw new Error(`${what}: the point is ${p}`); return p; };
      // a link from another map
      const paste = dialog.locator('input[aria-label="Coordinates or a map link for place"]');
      await paste.fill('https://www.google.com/maps/@12.9716,77.5946,13z');
      await becomes('the link', ([x, y]) => x === 77.5946 && y === 12.9716);
      await paste.fill('no place');
      const unread = dialog.locator('[role=alert]', { hasText: 'There are no coordinates in this text.' });
      await unread.waitFor({ timeout: 5000 });
      await paste.fill('');
      await unread.waitFor({ state: 'detached', timeout: 5000 }); // the map moves up when it goes
      // the pin is in the middle now; a click 100 pixels to the right of it, at zoom 13
      const box = await map.boundingBox(), middle = [box.x + box.width / 2, box.y + box.height / 2], perPixel = 360 / (256 * 2 ** 13);
      await page.mouse.click(middle[0] + 100, middle[1]);
      const clicked = await becomes('the click', ([x]) => Math.abs(x - 77.5946 - 100 * perPixel) < 2 * perPixel);
      if (Math.abs(clicked[1] - 12.9716) > 2 * perPixel) throw new Error(`the click also moved the latitude: ${clicked}`);
      // dragging the map leaves the point alone, and a click in the middle then is somewhere else
      const drag = async (from, by) => { await page.mouse.move(...from); await page.mouse.down(); await page.mouse.move(from[0] + by[0] / 2, from[1] + by[1] / 2); await page.mouse.move(from[0] + by[0], from[1] + by[1]); await page.mouse.up(); };
      await drag([middle[0] - 60, middle[1] + 60], [0, -50]);
      await page.waitForTimeout(100);
      if (String(await point()) !== String(clicked)) throw new Error(`dragging the map moved the point to ${await point()}`);
      // dragging the pin moves it: it stands 100 pixels right of the middle and 50 above
      await drag([middle[0] + 100, middle[1] - 50 - 12], [-40, 30]);
      const dragged = await becomes('dragging the pin', ([x, y]) => x < clicked[0] - 30 * perPixel && y < clicked[1]);
      // the keyboard: the point by 8 pixels, the size by + and -
      await map.focus();
      await page.keyboard.press('ArrowUp');
      await becomes('the arrow key', ([x, y]) => x === dragged[0] && y > dragged[1]);
      const before = asked.length;
      await page.keyboard.press('+');
      for (let i = 0; i < 50 && !asked.slice(before).some((a) => a.url.includes('/14/')); i++) await page.waitForTimeout(50);
      if (!asked.slice(before).some((a) => a.url.includes('/14/'))) throw new Error('"+" did not make the map larger');
      // OpenStreetMap's rules: the address, the Referer, the credit in sight, and no more than the box shows
      const odd = asked.find((a) => !/^https:\/\/tile\.openstreetmap\.org\/\d+\/\d+\/\d+\.png$/.test(a.url) || !a.referer?.startsWith(s.url));
      if (odd) throw new Error(`asked for ${odd.url} with the Referer ${odd.referer}`);
      if (!await map.locator('.credit a', { hasText: 'OpenStreetMap contributors' }).isVisible()) throw new Error('the credit is not visible');
      const shown = await map.locator('img').count();
      if (shown > 20) throw new Error(`${shown} pictures for one view`);
      const chosen = await point();
      await dialog.locator('button[type=submit]').click();
      await dialog.waitFor({ state: 'detached', timeout: 10_000 });
      const saved = (await (await s.api('/api/collections/spots/records')).json()).items[0].place;
      if (saved.lon !== chosen[0] || saved.lat !== chosen[1]) throw new Error(`stored ${JSON.stringify(saved)}, the form had ${chosen}`);
      // on a phone, with the map open
      await onPhone(async () => {
        await page.locator('tbody tr', { hasText: 'by map' }).click();
        await open.click();
        await map.locator('img').first().waitFor();
        if (await tooWide()) throw new Error(`the dialog's content is ${await tooWide()} px wider than the dialog`);
        await dialog.locator('button', { hasText: 'Cancel' }).click();
      });
      return `stored ${JSON.stringify(saved)}, ${asked.length} pictures asked for in all`;
    } finally {
      await page.unroute(isMap);
      await s.api('/api/collections/spots', { method: 'DELETE' });
      await visit('collections');
    }
  });
  await step('on a phone, with a larger font: no page and no dialog is too wide', async () => {
    const long = 'a rather long value that somebody typed';
    await s.api('/api/collections', { method: 'POST', body: JSON.stringify({ name: 'every_kind', type: 'base', fields: [
      ...['text', 'number', 'bool', 'email', 'url', 'date', 'json', 'editor', 'geoPoint'].map((type) => ({ name: `a_${type}`, type })),
      { name: 'one_of', type: 'select', values: [long, 'b'], maxSelect: 1 }, { name: 'some_of', type: 'select', values: [long, 'b'], maxSelect: 2 },
      { name: 'related', type: 'relation', collectionId: '_pb_users_auth_', maxSelect: 3 }, { name: 'files', type: 'file', maxSelect: 5 }] }) });
    const isMap = (url) => url.hostname.endsWith('openstreetmap.org'), picture = await makePng(256, 256), wrong = [];
    await page.route(isMap, (route) => route.fulfill({ status: 200, contentType: 'image/png', body: picture }));
    let looked = 0;
    const look = async (name) => { await page.waitForTimeout(50); looked++; if (await tooWide()) wrong.push(`${name}: ${await tooWide()} px`); };
    try {
      await visit('collections/every_kind');
      await onPhone(async () => {
        const dialog = page.locator('dialog[open]'), tool = (name) => dialog.locator(`[role=toolbar] button[aria-label="${name}"]`);
        await page.locator('h1', { hasText: 'every_kind' }).waitFor();
        await look('the records');
        await page.click('button:has-text("New record")');
        await page.frameLocator('dialog[open] iframe').locator('body[contenteditable=true]').waitFor();
        await look('a new record');
        for (const name of ['Link', 'Picture, video or sound', 'Table']) { await tool(name).click(); await dialog.locator('.panel').waitFor(); await look(`the text's row "${name}"`); }
        await dialog.locator('button[aria-label="Map for a_geoPoint"]').click();
        await dialog.locator('.map img').first().waitFor();
        await look('the map');
        await dialog.locator('button', { hasText: 'Cancel' }).click();
        await dialog.waitFor({ state: 'detached' });
        await page.click('button:has-text("Edit collection")');
        await page.locator('button:has-text("Save collection")').waitFor();
        await look('the collection editor');
        for (const name of ['overview', 'overview?show=rules', 'import-export', 'logs', 'backups', 'crons', 'sql', 'settings']) {
          await page.goto(`${s.url}/_/#/${name}`);
          await page.locator('h1').waitFor();
          if (name === 'settings') await page.locator('input[name=appName]').waitFor();
          await look(name);
        }
      });
    } finally {
      await page.unroute(isMap);
      await s.api('/api/collections/every_kind', { method: 'DELETE' });
      await visit('collections');
    }
    if (wrong.length) throw new Error(`too wide: ${wrong.join('; ')}`);
    return `${looked} pages and dialogs fit`;
  });
  await step('installer page: a bad token is refused, a static token creates a superuser and signs in', async () => {
    // The server opens #/pbinstall/{token} on its first start with a 30-minute token of its installer superuser; here a
    // static token of the test's own superuser (impersonate) stands in for it, in a signed-out browser context.
    const su = (await (await s.api(`/api/collections/_superusers/records?filter=${encodeURIComponent(`email='${s.email}'`)}`)).json()).items[0];
    const token = (await (await s.api(`/api/collections/_superusers/impersonate/${su.id}`, { method: 'POST', body: JSON.stringify({ duration: 1800 }) })).json()).token;
    const guest = await browser.newContext();
    try {
      const p = await guest.newPage();
      p.on('pageerror', (e) => consoleErrors.push(e.message));
      await p.goto(`${s.url}/_/#/pbinstall/not-a-token`);
      await p.locator('[role=alert]', { hasText: 'The installer token is invalid or has expired.' }).waitFor();
      await p.goto('about:blank');
      await p.goto(`${s.url}/_/#/pbinstall/${token}`);
      const email = `installer-${Date.now()}@example.com`;
      const password = `Pw-${Math.random().toString(36).slice(2)}-installer`;
      await p.fill('input[name=email]', email);
      await p.fill('input[name=password]', password);
      await p.fill('input[name=passwordConfirm]', password);
      await p.click('button:has-text("Create superuser and sign in")');
      await p.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).waitFor({ timeout: 10_000 });
      const found = (await (await s.api(`/api/collections/_superusers/records?filter=${encodeURIComponent(`email='${email}'`)}`)).json()).items;
      if (found.length !== 1) throw new Error('the API does not list the new superuser');
      await s.api(`/api/collections/_superusers/records/${found[0].id}`, { method: 'DELETE' });
      return 'bad token refused; new superuser created and signed in, then deleted';
    } finally {
      await guest.close();
    }
  });
  await step('superuser: their own new password leads to the sign-in, which takes it', async () => {
    const email = 'second@example.com', [first, second] = [1, 2].map(() => `Pw-${Math.random().toString(36).slice(2)}-second`);
    const made = await (await s.api('/api/collections/_superusers/records', { method: 'POST', body: JSON.stringify({ email, password: first, passwordConfirm: first }) })).json();
    const other = await browser.newContext();
    try {
      const p = await other.newPage(), signIn = async (password) => {
        await p.fill('input[name=email]', email);
        await p.fill('input[name=password]', password);
        await p.click('button[type=submit]');
        await p.locator('nav[aria-label=Collections] a', { hasText: 'notes' }).waitFor({ timeout: 10_000 });
      };
      p.on('pageerror', (e) => consoleErrors.push(e.message));
      await p.goto(`${s.url}/_/#/login`);
      await signIn(first);
      await p.goto(`${s.url}/_/#/collections/_superusers`);
      await p.locator('tbody tr', { hasText: email }).click();
      await p.fill('dialog[open] input[name=password]', second);
      await p.fill('dialog[open] input[name=passwordConfirm]', second);
      await p.click('dialog[open] button[type=submit]');
      await p.locator('[role=status]', { hasText: 'Your sign-in ended, as with a new password or email.' }).waitFor({ timeout: 10_000 });
      await signIn(second);
      return 'the sign-in page said why, and took the new password';
    } finally {
      await other.close();
      await s.api(`/api/collections/_superusers/records/${made.id}`, { method: 'DELETE' });
    }
  });
  await step('backups: one made by PocketBase is restored, and leads to the sign-in with its own superuser', async () => {
    // the last step: the server has PocketBase's data from here on
    const p = servers.pb;
    const signedIn = await (await fetch(`${p.url}/api/collections/_superusers/auth-with-password`, { method: 'POST', headers: { 'content-type': 'application/json' }, body: JSON.stringify({ identity: p.email, password: p.password }) })).json();
    const asPb = (path, init = {}) => fetch(p.url + path, { ...init, headers: { authorization: signedIn.token, 'content-type': 'application/json' } });
    await asPb('/api/collections', { method: 'POST', body: JSON.stringify({ name: 'from_pocketbase', type: 'base', fields: [{ name: 'title', type: 'text' }] }) });
    await asPb('/api/collections/from_pocketbase/records', { method: 'POST', body: JSON.stringify({ title: 'made in PocketBase' }) });
    await asPb('/api/backups', { method: 'POST', body: JSON.stringify({ name: 'moved.zip' }) });
    const { token } = await (await asPb('/api/files/token', { method: 'POST' })).json();
    const bytes = Buffer.from(await (await fetch(`${p.url}/api/backups/moved.zip?token=${token}`)).arrayBuffer());
    await page.click('nav[aria-label=System] a:has-text("Backups")');
    await page.setInputFiles('input[name=upload]', { name: 'moved.zip', mimeType: 'application/zip', buffer: bytes });
    const errorsBefore = consoleErrors.length;
    await page.locator('tbody tr', { hasText: 'moved.zip' }).locator('button:has-text("Restore")').click();
    await page.locator('[role=status]', { hasText: 'moved.zip is restored, with its own superusers.' }).waitFor({ timeout: 30_000 });
    consoleErrors.push(...consoleErrors.splice(errorsBefore).filter((m) => !/status of 401/.test(m))); // the old session's
    if (!page.url().endsWith('/_/#/login')) throw new Error(`the page is ${page.url()}`);
    await page.fill('input[name=email]', p.email);
    await page.fill('input[name=password]', p.password);
    await page.click('button[type=submit]');
    await page.locator('nav[aria-label=Collections] a', { hasText: 'from_pocketbase' }).click();
    await page.locator('tbody td', { hasText: 'made in PocketBase' }).waitFor({ timeout: 10_000 });
    return 'signed in with the superuser of PocketBase, whose collection and record are there';
  });
  report.functional.push({ name: 'console errors', ok: consoleErrors.length === 0, ms: 0, detail: consoleErrors.slice(0, 3).join(' | ') || 'none' });
  await context.close();
} finally {
  await browser.close();
  for (const s of Object.values(servers)) await s.stop();
}

console.log(`Chrome ${report.chrome}, ${runs} cold loads per server (interleaved, median)\n`);
const kinds = Object.keys(report.load);
console.log(`| Admin UI /_/ | ${kinds.join(' | ')} |`);
console.log(`|---|${kinds.map(() => '---|').join('')}`);
for (const metric of Object.keys(report.load[kinds[0]])) console.log(`| ${metric} | ${kinds.map((k) => report.load[k][metric]).join(' | ')} |`);
console.log('\n| .NET admin UI step | Result | ms | Detail |\n|---|---|---|---|');
for (const f of report.functional) console.log(`| ${f.name} | ${f.ok ? 'pass' : 'FAIL'} | ${f.ms} | ${f.detail} |`);
const json = arg('json');
if (json) writeFileSync(json, JSON.stringify(report, null, 2));
process.exitCode = report.functional.every((f) => f.ok) ? 0 : 1;
