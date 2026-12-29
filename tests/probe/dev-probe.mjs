// Probe: dev mode and the query timeout (B22). With --dev, PocketBase prints every log entry to stdout (all levels;
// the logs table still keeps only those at logs.minLevel or above), every SQL statement as "[N.NNms] sql", and every
// email it sends; the admin UI's files get no Cache-Control header, and the OTP request limit is off. --queryTimeout
// is the time limit, in seconds, of its record and model SELECT queries. The SQL texts differ between the two servers
// (their query builders differ), so the probe checks their format and counts them, and prints everything else.
// Prints one line per case; run it with pb and sb and diff the outputs.
// Usage: node tests/probe/dev-probe.mjs [pb|sb]
import { startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb';
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
let ids = {};
const mask = (s) => {
  for (const [k, v] of Object.entries(ids)) s = s.split(v).join(`<${k}>`);
  return s.replace(/\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d/g, '<time>').replace(/\d{4}-\d\d-\d\d \d\d:\d\d:\d\d(\.\d+)?Z/g, '<date>')
    .replace(/127\.0\.0\.1:\d+/g, '<host>').replace(/eyJ[\w-]+\.[\w-]+\.[\w-]+/g, '<token>').replace(/pbc_\d+/g, '<pbc>')
    .replace(/(execTime[\\"]*):[\d.e+-]+/g, '$1:<ms>').replace(/\b[a-z0-9]{15}\b/g, '<id>')
    .replace(/(pb|sb)_backup_\d+\.zip/g, '<backup>.zip').replace(/@\d{6}\b/g, '@<code>').replace(/\b\d{6}\b/g, '<code>');
};
const line = (label, value) => console.log(`${label}: ${mask(typeof value === 'string' ? value : JSON.stringify(value))}`);

const api = async (srv, method, path, body, token) => {
  const h = {};
  if (token) h.authorization = token;
  if (body !== undefined) h['content-type'] = 'application/json';
  let res;
  try {
    res = await fetch(srv.url + path, { method, headers: h, body: body === undefined ? undefined : JSON.stringify(body), signal: AbortSignal.timeout(120_000) });
  } catch (e) {
    return { status: 0, json: `no answer: ${e.name}`, headers: new Headers() };
  }
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json, headers: res.headers };
};

// Splits what a server printed into entries: SQL statements ("[1.00ms] ..." with their continuation lines), log
// entries ("INFO ...", "DEBUG ...", "[-6] ..." and their "└─" lines) and sent emails ("<time> Mail sent" and its tree).
const entries = (text) => {
  const out = [];
  let cur = null;
  for (const l of text.replace(/\r/g, '').split('\n')) {
    if (/^\[\d+\.\d\dms\] /.test(l)) out.push(cur = { kind: 'sql', lines: [l] });
    else if (/^(DEBUG|INFO|WARN|ERROR|\[-?\d+\]) /.test(l)) out.push(cur = { kind: 'log', lines: [l] });
    else if (/^\d{4}\/\d\d\/\d\d \d\d:\d\d:\d\d Mail sent$/.test(l)) out.push(cur = { kind: 'mail', lines: [l] });
    else if (cur) cur.lines.push(l);
    else if (l.trim()) out.push(cur = { kind: 'other', lines: [l] });
  }
  for (const e of out) while (e.lines.length > 1 && !e.lines.at(-1).trim()) e.lines.pop();
  return out;
};

// Runs a step and prints what the server printed meanwhile: the SQL statements as a count (and whether all have the
// "[N.NNms] " form), the rest line by line.
const step = async (srv, label, fn) => {
  const before = srv.stdout().length;
  const result = await fn();
  await sleep(300);
  const printed = entries(srv.stdout().slice(before));
  const sql = printed.filter((e) => e.kind === 'sql');
  line(`${label}: result`, result ?? '');
  line(`${label}: sql statements printed`, sql.length > 0 ? `yes${sql.every((e) => /^\[\d+\.00ms\] [A-Za-z(]/.test(e.lines[0])) ? ', all "[N.00ms] sql"' : ', not all in form'}` : 'none');
  for (const e of printed.filter((x) => x.kind !== 'sql')) line(`${label}: printed`, e.lines.join('\n'));
};

const scenario = async (dev) => {
  const smtp = await startSmtp();
  const srv = await startServer(kind, { extraArgs: dev ? ['--dev'] : [] });
  const tag = dev ? 'dev' : 'not dev';
  try {
    await sleep(300);
    // The start: the SQL statements as a count, the rest but the health checks of startServer.
    const start = entries(srv.stdout()).filter((e) => !/Server started|REST API|Dashboard|^INFO GET \/api\/health$/.test(e.lines[0]));
    const startSql = start.filter((e) => e.kind === 'sql');
    line(`${tag}, start: sql statements printed`, startSql.length > 0 ? `yes${startSql.every((e) => /^\[\d+\.00ms\] [A-Za-z(]/.test(e.lines[0])) ? ', all "[N.00ms] sql"' : ', not all in form'}` : 'none');
    for (const e of start.filter((x) => x.kind !== 'sql')) line(`${tag}, start: printed`, e.lines.join('\n'));
    await step(srv, `${tag}, superuser sign-in`, async () => (await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).status);
    const su = (await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
    await sleep(300);
    await step(srv, `${tag}, health`, async () => (await api(srv, 'GET', '/api/health')).status);
    await step(srv, `${tag}, missing collection`, async () => (await api(srv, 'GET', '/api/collections/nope/records')).status);
    await step(srv, `${tag}, bad record`, async () => {
      const r = await api(srv, 'POST', '/api/collections/users/records', { email: 'bad', password: '1' });
      return `${r.status} ${Object.keys(r.json.data ?? {}).join(',')}`;
    });
    await step(srv, `${tag}, settings`, async () => (await api(srv, 'PATCH', '/api/settings', {
      meta: { senderName: 'Probe', senderAddress: 'probe@example.test' },
      smtp: { enabled: true, host: '127.0.0.1', port: smtp.port },
    }, su)).status);
    await step(srv, `${tag}, test email`, async () => (await api(srv, 'POST', '/api/settings/test/email', { email: 'to@example.test', template: 'password-reset' }, su)).status);
    await step(srv, `${tag}, backup`, async () => (await api(srv, 'POST', '/api/backups', { name: 'probe.zip' }, su)).status);
    await step(srv, `${tag}, a debug app log`, async () => (await api(srv, 'POST', '/api/crons/__pbDBOptimize__', undefined, su)).status);
    // An admin UI file (the first script or stylesheet the page loads): each UI has its own cache policy, so only
    // whether a Cache-Control header is sent is compared.
    const html = await (await fetch(`${srv.url}/_/`)).text();
    const asset = html.match(/(?:src|href)="(?:\.\/|\/_\/)?([^"]+\.(?:js|css))"/)?.[1];
    const file = await fetch(`${srv.url}/_/${asset}`);
    line(`${tag}, an admin UI file: status and Cache-Control`, `${file.status} ${file.headers.get('cache-control') ? 'set' : 'none'}`);

    // The OTP request limit: from the 11th OTP within its duration on, the last one is sent again (not in dev mode).
    await api(srv, 'PATCH', '/api/collections/users', { otp: { enabled: true } }, su);
    const user = await api(srv, 'POST', '/api/collections/users/records', { email: 'otp@example.test', password: 'pass123456', passwordConfirm: 'pass123456' });
    ids = { ...ids, user: user.json.id };
    const seen = [];
    for (let i = 1; i <= 12; i++) {
      const r = await api(srv, 'POST', '/api/collections/users/request-otp', { email: 'otp@example.test' });
      seen.push(`${i}:${r.status}${seen.some((s) => s.endsWith(`=${r.json.otpId}`)) ? ' again' : ''}=${r.json.otpId}`);
    }
    line(`${tag}, 12 OTP requests`, seen.map((s) => s.replace(/=.*/, '')).join(' '));
    await sleep(6000); // the log is stored every 3 s; asking for it earlier would print more statements
    const logs = await api(srv, 'GET', `/api/logs?perPage=200&sort=created&filter=${encodeURIComponent("data.type != 'request'")}`, undefined, su);
    line(`${tag}, app logs kept`, logs.json.items.map((l) => `${l.level} ${l.message}`).sort());
    // the log was written and read meanwhile, in auxiliary.db: only the main database's statements are printed
    line(`${tag}, statements on the log printed`, (srv.stdout().match(/^\[\d+\.\d\dms\] .*_logs\b/gm) ?? []).length);
  } finally {
    await srv.stop();
    await smtp.stop();
  }
};

const only = process.argv[3] ?? '';
if (only !== 'timeout') {
  await scenario(true);
  await scenario(false);
}

// ---- --queryTimeout: a list request whose query runs longer than the limit ----
{
  const srv = await startServer(kind, { extraArgs: ['--queryTimeout=1'] });
  try {
    const su = (await api(srv, 'POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
    await api(srv, 'POST', '/api/collections', { name: 'big', type: 'base', listRule: '', fields: [{ name: 'n', type: 'number' }] }, su);
    for (let i = 0; i < 300; i++) await api(srv, 'POST', '/api/collections/big/records', { n: i + 1 }, su);
    const quick = await api(srv, 'GET', '/api/collections/big/records?perPage=1&filter=n>0');
    line('queryTimeout=1: a quick list', `${quick.status} totalItems=${quick.json.totalItems}`);
    // No record matches, so the first row never comes: the whole join runs before the query's first step ends.
    // (PocketBase's limit covers a query until its first row: a slow query that finds rows early runs on.)
    const slow = '@collection.big:a.n ?< @collection.big:b.n && @collection.big:b.n ?< @collection.big:c.n && @collection.big:c.n ?< @collection.big:a.n';
    const started = performance.now();
    const r = await api(srv, 'GET', `/api/collections/big/records?skipTotal=1&filter=${encodeURIComponent(slow)}`, undefined, su);
    const secs = (performance.now() - started) / 1000;
    line('queryTimeout=1: a slow list', `${r.status} ${JSON.stringify(r.json)}`);
    line('queryTimeout=1: answered after 1 to 5 s', secs >= 0.9 && secs < 5);
    const total = await api(srv, 'GET', `/api/collections/big/records?perPage=1&filter=${encodeURIComponent(slow)}`, undefined, su);
    line('queryTimeout=1: a slow count', `${total.status} ${JSON.stringify(total.json)}`);
    const view = await api(srv, 'GET', `/api/collections/big/records?perPage=1&filter=${encodeURIComponent('id != ""')}`, undefined, su);
    line('queryTimeout=1: a quick list afterwards', view.status);
    // The other list errors behind the same generic answer: the request log keeps the filter or sort error.
    for (const qs of ['filter=' + encodeURIComponent('n =='), 'filter=' + encodeURIComponent('nope = 1'), 'sort=nope', 'filter=' + encodeURIComponent('n > 1 && (')]) {
      const bad = await api(srv, 'GET', `/api/collections/big/records?${qs}`, undefined, su);
      line(`list error, ${decodeURIComponent(qs)}`, `${bad.status} ${JSON.stringify(bad.json)}`);
    }
    // A missing collection: its 404 keeps the finder's error.
    const missing = await api(srv, 'GET', '/api/collections/nope/records', undefined, su);
    line('missing collection', `${missing.status} ${JSON.stringify(missing.json)}`);
    await sleep(6000); // the log is stored every 3 s; asking for it earlier would print more statements
    const logs = await api(srv, 'GET', `/api/logs?perPage=20&sort=created&filter=${encodeURIComponent("data.status >= 400")}`, undefined, su);
    line('queryTimeout=1: the request log', logs.json.items.map((l) => `${l.level} ${String(l.data.error)} ${String(l.data.details).replace(/; failed query: [\s\S]*/, '; failed query: <sql>')}`).sort()); // entries of the same millisecond come in either order
  } finally {
    await srv.stop();
  }
}
