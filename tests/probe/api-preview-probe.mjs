// What the admin UI's "API preview" says is true (TASKS B46): its texts are plain data (src/admin-ui/src/app/api-docs.ts),
// and this probe makes them for collections of every kind (each field type, open, by a rule, closed, a view, sign-in with
// everything on, superusers), runs every JavaScript example with the official SDK and every curl example with curl, and
// compares each sample answer with the real one. The Dart examples are only made, not run. Prints one line per topic;
// anything that isn't right is on its line, and ends with exit code 1. Run it with pb and sb and diff the two outputs:
//   node tests/probe/api-preview-probe.mjs pb > pb.txt; node tests/probe/api-preview-probe.mjs sb > sb.txt
import { execFile, spawn } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { promisify } from 'node:util';
import { EventSource } from '../node_modules/eventsource/dist/index.js';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { apiTopics, codeParts } from '../../src/admin-ui/src/app/api-docs.ts';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { makePng, startServer } from '../lib/servers.mjs';
import { mailParts, mailToken, startSmtp } from '../lib/smtp.mjs';

globalThis.EventSource ??= EventSource;
const run = promisify(execFile), AsyncFunction = (async () => {}).constructor;
const kind = process.argv[2] === 'pb' ? 'pb' : 'sb', only = process.argv[3];
const work = mkdtempSync(join(tmpdir(), 'api-preview-')), png = await makePng(200, 200);
writeFileSync(join(work, 'example.png'), png);
// the SDK opens the provider's page in a popup: this one follows the redirects back to the server
globalThis.window = { open: () => ({ close() {}, location: { set href(url) { fetch(url).then((r) => r.text()); } } }), innerWidth: 1000, innerHeight: 800 };
const wrong = [];

/** The keys of a value, all the way down: what a sample answer and the real one must share. */
const shape = (v) => Array.isArray(v) ? (v.length ? [shape(v[0])] : []) : v && typeof v === 'object' ? Object.fromEntries(Object.entries(v).map(([k, x]) => [k, k === 'rawUser' || k === 'any' ? 1 : shape(x)])) : typeof v;
const same = (a, b) => JSON.stringify(a) === JSON.stringify(b);
/** Whether a real answer has the shape the sample has. A list may be empty, and an email address hidden. */
const fits = (says, is) => {
  if (Array.isArray(says) && Array.isArray(is)) return !says.length || !is.length || fits(says[0], is[0]);
  if (typeof says !== 'object' || typeof is !== 'object') return says === is;
  // names that older apps still read, and what an answer says when it ended the record's older sign-ins, as the first one-time password does
  const old = ['authUrl', 'avatarUrl', 'tokenKeyChanged'];
  const keys = (o) => Object.keys(o).filter((k) => k !== 'expand' && !old.includes(k) && !(k === 'email' && !(says.email && is.email))).sort(); // (PocketBase's order is random in some)
  return same(keys(says), keys(is)) && keys(says).every((k) => fits(says[k], is[k]));
};

/** Everything for some of the collections, on servers of its own; gives the lines. */
async function lane(names) {
  const lines = [], server = await startServer(kind), smtp = await startSmtp(), fake = await startOAuth2();
  try {
    const call = async (method, path, body, token) => {
      const form = body instanceof FormData;
      const res = await fetch(server.url + path, { method, headers: { ...(body !== undefined && !form ? { 'content-type': 'application/json' } : {}), ...(token ? { authorization: token } : {}) }, body: body === undefined ? undefined : form ? body : JSON.stringify(body) });
      const text = await res.text();
      let json = null;
      try { json = JSON.parse(text); } catch { /* a file, or nothing */ }
      return { status: res.status, json, text };
    };
    const signInAs = async (collection, identity, password) => (await call('POST', `/api/collections/${collection}/auth-with-password`, { identity, password })).json;
    const admin = (await signInAs('_superusers', server.email, server.password)).token;
    const ok = (r, what) => { if (r.status >= 300) throw new Error(`${what}: ${r.status} ${r.text}`); return r.json; };

    ok(await call('PATCH', '/api/settings', { smtp: { enabled: true, host: '127.0.0.1', port: smtp.port }, batch: { enabled: true, maxRequests: 50, timeout: 10 } }, admin), 'settings');

    // ---- the collections -------------------------------------------------------------------------------------------------
    const team = ok(await call('POST', '/api/collections', { name: 'teams', type: 'base', listRule: '', viewRule: '', fields: [{ name: 'title', type: 'text' }] }, admin), 'teams');
    const others = ok(await call('POST', '/api/collections/teams/records', { title: 'A team' }, admin), 'a team').id;
    const every = [
      { name: 'title', type: 'text', required: true, min: 6, max: 50 }, { name: 'slug', type: 'text', required: true, autogeneratePattern: '[a-z]{12}' }, { name: 'short', type: 'text', max: 3 }, { name: 'body', type: 'editor', required: true },
      { name: 'amount', type: 'number', required: true, min: 5, max: 90, onlyInt: true }, { name: 'small', type: 'number', max: 0.5 }, { name: 'done', type: 'bool', required: true }, { name: 'contact', type: 'email', required: true, onlyDomains: ['example.test'] }, { name: 'site', type: 'url', required: true },
      { name: 'due', type: 'date', required: true, min: '2030-01-01 00:00:00.000Z' }, { name: 'state', type: 'select', required: true, maxSelect: 1, values: ["it's new", 'old'] }, { name: 'tags', type: 'select', required: true, maxSelect: 3, values: ['work', 'home', '$5'] },
      { name: 'team', type: 'relation', required: true, maxSelect: 1, collectionId: team.id }, { name: 'watchers', type: 'relation', maxSelect: 5, collectionId: team.id }, { name: 'data', type: 'json', required: true }, { name: 'place', type: 'geoPoint', required: true },
      { name: 'picture', type: 'file', required: true, maxSelect: 1, thumbs: ['100x100'], mimeTypes: ['image/png'] }, { name: 'papers', type: 'file', maxSelect: 4, maxSize: 3 << 20 }, { name: 'secret', type: 'text', hidden: true },
      { name: 'created', type: 'autodate', onCreate: true }, { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true },
    ];
    const rules = (rule) => ({ listRule: rule, viewRule: rule, createRule: rule, updateRule: rule, deleteRule: rule });
    const ruled = '@request.auth.id != "" && @request.auth.collectionName = "members"';
    const plain = [{ name: 'note', type: 'text' }, { name: 'n', type: 'number' }];
    const provider = { name: 'github', clientId: 'id', clientSecret: 'secret', authURL: fake.url + '/github/authorize', tokenURL: fake.url + '/github/token', userInfoURL: fake.url + '/github/userinfo' };
    const members = { type: 'auth', ...rules(''), oauth2: { enabled: true, providers: [provider] }, otp: { enabled: true, duration: 300, length: 8 }, fields: [{ name: 'username', type: 'text', required: true, autogeneratePattern: '[a-z]{10}' }, { name: 'nick', type: 'text' }, { name: 'created', type: 'autodate', onCreate: true }] };
    for (const c of [
      { name: 'every', type: 'base', ...rules(''), fields: every }, { name: 'by_rule', type: 'base', ...rules(ruled), fields: plain }, { name: 'closed', type: 'base', ...rules(null), fields: plain },
      { name: 'guarded', type: 'base', ...rules(ruled), fields: [{ name: 'papers', type: 'file', maxSelect: 3, protected: true }] }, { name: 'bare', type: 'base', ...rules(''), fields: [] }, { name: 'dollar', type: 'base', ...rules(''), fields: [{ name: '_odd$', type: 'bool' }].map((f) => ({ ...f, name: '_odd' })) },
      { name: 'members', ...members, indexes: ['CREATE UNIQUE INDEX idx_members_username ON members (username)'], passwordAuth: { enabled: true, identityFields: ['email', 'username'] } },
      { name: 'two_step', ...members, mfa: { enabled: true, duration: 300 } }, { name: 'no_sign_in', type: 'auth', ...rules(null), passwordAuth: { enabled: false, identityFields: ['email'] }, fields: [] },
    ]) ok(await call('POST', '/api/collections', c, admin), c.name);
    ok(await call('POST', '/api/collections', { name: 'some_view', type: 'view', listRule: '', viewRule: '', viewQuery: 'SELECT id, title, team, picture, created FROM every' }, admin), 'some_view');

    const collections = ok(await call('GET', '/api/collections?perPage=200', undefined, admin), 'collections').items;
    const context = { url: server.url, collections, batch: true };

    // ---- the state a topic starts from ------------------------------------------------------------------------------------
    const clean = async (name) => { for (const r of (await call('GET', `/api/collections/${name}/records?perPage=200`, undefined, admin)).json.items) if (r.email !== server.email) await call('DELETE', `/api/collections/${name}/records/${r.id}`, undefined, admin); };
    /** A record made as the create example says, with this email address in an auth collection. */
    const make = async (c, email = 'test@example.com') => {
      const topic = apiTopics(c, context).find((t) => t.id === 'create'), form = new FormData();
      for (const m of topic.examples.js.matchAll(/^ {2}(\w+): (.*),$/gm)) {
        const value = m[2].includes('fileInput') ? null : new Function('return ' + m[2])();
        if (value === null) form.append(m[1], new Blob([png], { type: 'image/png' }), 'example.png');
        else form.append(m[1], typeof value === 'object' ? JSON.stringify(value) : String(value).replace('RELATED_RECORD_ID', others).replace('test@example.com', email));
      }
      const text = JSON.stringify([...form].map(([, v]) => (typeof v === 'string' ? v : '')));
      if (text.includes('RELATED_RECORD_ID')) for (const [k, v] of [...form]) if (typeof v === 'string' && v.includes('RELATED_RECORD_ID')) form.set(k, v.replaceAll('RELATED_RECORD_ID', others));
      return ok(await call('POST', `/api/collections/${c.name}/records`, form, admin), 'a record of ' + c.name);
    };
    const start = async (c, topic) => {
      smtp.clear();
      const base = c.type === 'view' ? collections.find((x) => x.name === 'every') : c;
      await clean(base.name);
      if (base.name !== 'members') { await clean('members'); await make(collections.find((x) => x.name === 'members')); }
      const system = c.system && c.name !== '_superusers';
      // the examples of "Create" and "Batch" make test@example.com themselves
      const email = ['create', 'batch'].includes(topic.id) ? 'first@example.com' : 'test@example.com';
      const record = system ? { id: 'none' } : await make(base, email), other = system ? { id: 'none' } : await make(base, 'other@example.com');
      const member = c.type === 'auth' ? ok(await call('POST', `/api/collections/${c.name}/impersonate/${record.id}`, {}, admin), 'a token') : await signInAs('members', 'test@example.com', 'YOUR_PASSWORD');
      return { record, other, member: member.token, memberRecord: member.record };
    };
    const password = (mail) => /\b\d{8}\b/.exec(mailParts(mail.raw)['text/plain'] ?? '')?.[0];
    const holds = (token) => JSON.parse(Buffer.from(token.split('.')[1], 'base64url')); // whose token it is
    /** The one-time password or the token of the email for this record. An email of an earlier example can come late. */
    const fromMail = async (what, record) => {
      const mail = await smtp.waitFor((m) => (what === 'token' ? mailToken(m.raw) && holds(mailToken(m.raw)).id === record.id : password(m)));
      return what === 'token' ? mailToken(mail.raw) : password(mail);
    };
    /** "Create" ends with a request for an email: it has to arrive, and before the next example. */
    const emailOf = async (topic) => { if (topic.id === 'create' && topic.examples.curl.includes('/request-verification')) await smtp.waitFor((m) => m.to.includes('test@example.com') && mailToken(m.raw)); };
    const ruleOf = (c, topic) => ({ list: c.listRule, realtime: c.listRule, view: c.viewRule, files: c.viewRule, create: c.createRule, update: c.updateRule, delete: c.deleteRule, batch: c.updateRule })[topic.id];
    /** The least a caller needs: nothing, a member's token, or a superuser's. */
    const tokenFor = (c, topic, s) => (topic.group === 'Sign-in' ? s.member : ruleOf(c, topic) === null ? admin : ruleOf(c, topic) === '' ? '' : s.member);
    const fill = (text, s) => text.replaceAll('OTHER_RECORD_ID', s.other.id).replaceAll('RELATED_RECORD_ID', others).replaceAll(/\bRECORD_ID/g, s.record.id);

    // ---- the examples -----------------------------------------------------------------------------------------------------
    const runJs = async (c, topic) => {
      const s = await start(c, topic), token = tokenFor(c, topic, s);
      fake.nextCode = fake.code('js-' + c.name, { userinfo: { body: { id: 7, login: 'octo', name: 'Octo', email: 'octo@example.com' } }, emails: { body: [{ email: 'octo@example.com', primary: true, verified: true }] } });
      let code = fill(topic.examples.js, s).replace("import PocketBase from 'pocketbase';", '').replace(/^(const pb = .*)$/m, '$1\nsetup(pb);');
      code = code.replaceAll("'ONE_TIME_PASSWORD'", "await mail('otp')").replaceAll("'EMAIL_TOKEN'", "await mail('token')");
      const mfa = topic.group === 'Sign-in' && c.mfa?.enabled && topic.id.startsWith('auth-with');
      const setup = (pb) => { if (token) pb.authStore.save(token, topic.group === 'Sign-in' ? s.memberRecord : null); };
      const fileInput = { files: [new File([png], 'example.png', { type: 'image/png' })] };
      await new AsyncFunction('PocketBase', 'setup', 'fileInput', 'console', 'mail', code)(PocketBase, setup, fileInput, { log() {} }, (what) => fromMail(what, s.record)).then(
        () => { if (mfa) throw new Error('signed in with one method'); },
        (e) => { if (!(mfa && e.status === 401 && e.response.mfaId)) throw e; });
      await emailOf(topic);
      return 'ok';
    };

    // A shell's reading of an example: comments, lines joined with "\", words in single quotes.
    const commands = (text) => text.split('\n\n').map((part) => part.split('\n').filter((l) => !l.startsWith('#')).join('\n').replaceAll('\\\n', ' '))
      .map((line) => [...line.matchAll(/(?:'[^']*'|\\'|[^\s'\\])+/g)].map((m) => m[0].replace(/'([^']*)'|\\(')/g, (_, a, b) => a ?? b)));
    const matches = (path, real) => new RegExp('^' + path.replace(/[.*+?^$()|[\]\\]/g, '\\$&').replace(/\{[^}]+\}/g, '[^/]+') + '$').test(real);

    const runCurl = async (c, topic, seen) => {
      const s = await start(c, topic), token = tokenFor(c, topic, s), statuses = [];
      const known = { TOKEN: token, OAUTH2_CODE: fake.code('curl-' + c.name, { userinfo: { body: { id: 8, login: 'mona', name: 'Mona', email: 'mona@example.com' } }, emails: { body: [{ email: 'mona@example.com', primary: true, verified: true }] } }), CODE_VERIFIER: 'x'.repeat(43), REDIRECT_URL: server.url + '/api/oauth2-redirect' };
      if (topic.id === 'files') known.FILE_NAME = [].concat(s.record[c.fields.find((f) => f.type === 'file').name])[0];
      let stream;
      try {
        for (const args of commands(fill(topic.examples.curl, s))) {
          if (args.some((a) => a.includes('ONE_TIME_PASSWORD'))) known.ONE_TIME_PASSWORD = await fromMail('otp', s.record);
          if (args.some((a) => a.includes('EMAIL_TOKEN'))) known.EMAIL_TOKEN = await fromMail('token', s.record);
          const real = args.slice(1).map((a) => a.replace(/\b(?:FILE_TOKEN|EMAIL_TOKEN|TOKEN|OAUTH2_CODE|CODE_VERIFIER|REDIRECT_URL|ONE_TIME_PASSWORD|OTP_ID|CLIENT_ID|FILE_NAME)\b/g, (k) => known[k] ?? k));
          const method = real.includes('-X') ? real[real.indexOf('-X') + 1] : real.includes('-F') ? 'POST' : 'GET', path = new URL(real.at(-1)).pathname;
          if (args[0] !== 'curl') throw new Error('not a curl command: ' + args.join(' '));
          if (real.includes('-N')) {
            stream = spawn('curl', ['-sS', ...real]);
            let text = '';
            known.CLIENT_ID = await new Promise((done, fail) => { stream.on('error', fail); stream.stdout.setEncoding('utf8').on('data', (d) => { text += d; const m = /"clientId":"([^"]+)"/.exec(text); if (m) done(m[1]); }); });
            statuses.push('connected');
            continue;
          }
          const out = (await run('curl', ['-sS', '-w', '\n%{http_code}', ...real], { cwd: work })).stdout, cut = out.lastIndexOf('\n'), status = Number(out.slice(cut + 1)), text = out.slice(0, cut).trim();
          const json = text ? JSON.parse(text) : null;
          statuses.push(status);
          if (json?.otpId) known.OTP_ID = json.otpId;
          if (path === '/api/files/token') known.FILE_TOKEN = json.token;
          const endpoint = topic.endpoints.find((e) => e.method === method && matches(e.path, path)) ?? (topic.id === 'create' && path.endsWith('/request-verification') ? 'verification' : null);
          if (!endpoint) throw new Error(`no endpoint is described for ${method} ${path}`);
          const mfa = c.mfa?.enabled && status === 401 && json.mfaId;
          if (status >= 300 && !mfa) throw new Error(`${method} ${path}: ${status} ${out}${known.EMAIL_TOKEN ? `\nthe email's token: ${JSON.stringify(holds(known.EMAIL_TOKEN))}, the record: ${s.record.id}` : ''}`);
          if (endpoint !== 'verification') seen.push({ endpoint, status, json });
        }
        await emailOf(topic);
        return statuses.join(' ');
      } finally {
        stream?.kill();
      }
    };

    // ---- the sample answers -----------------------------------------------------------------------------------------------
    const provoke = async (c, topic, endpoint, answer, s) => {
      const token = tokenFor(c, topic, s), base = '/api/collections/' + c.name;
      const path = (id) => endpoint.path.replace('{id}', id).replace('{file name}', 'none.txt');
      const names = Object.keys(answer.body?.data ?? {});
      switch (`${topic.id} ${answer.status}`) {
        case 'list 400': return call('GET', path() + '?filter=(((', undefined, token || admin);
        case 'view 404': case 'delete 404': case 'files 404': return call(endpoint.method, path('none'), undefined, token);
        case 'update 404': return call('PATCH', path('none'), {}, token);
        case 'create 400': {
          if (names.length) return call('POST', path(), {}, token);
          return call('POST', path(), {}, ''); // by the rule, or an id that is taken
        }
        case 'update 400': return call('PATCH', path(s.record.id), { [names[0]]: '' }, token || admin);
        case 'create 403': case 'update 403': case 'delete 403': case 'list 403': case 'view 403': return call(endpoint.method, path(s.record.id), ['POST', 'PATCH'].includes(endpoint.method) ? {} : undefined);
        case 'realtime 404': return call('POST', '/api/realtime', { clientId: 'none', subscriptions: [] });
        case 'batch 400': return call('POST', '/api/batch', { requests: [{ method: 'PATCH', url: `${base}/records/none`, body: {} }] }, admin);
        case 'batch 403': {
          await call('PATCH', '/api/settings', { batch: { enabled: false } }, admin);
          const r = await call('POST', '/api/batch', { requests: [] }, admin);
          await call('PATCH', '/api/settings', { batch: { enabled: true } }, admin);
          return r;
        }
        case 'files 401': case 'auth-refresh 401': case 'email-change 401': return call('POST', path(), {});
        case 'auth-with-password 400': return call('POST', path(), { identity: 'test@example.com', password: 'not this one' });
        case 'auth-with-password 401': return call('POST', path(), { identity: 'test@example.com', password: 'YOUR_PASSWORD' });
        case 'auth-with-oauth2 400': return call('POST', path(), {});
        case 'auth-with-otp 400': return call('POST', path(), endpoint.path.endsWith('/request-otp') ? {} : { otpId: 'none', password: '12345678' });
        case 'verification 400': case 'password-reset 400': return call('POST', path(), {});
        case 'email-change 400': return call('POST', path(), {}, s.member);
        case 'auth-with-password 200': case 'auth-with-otp 200': case 'auth-with-oauth2 200': return null; // with two methods asked for, the example's answer is the 401
        default: return undefined;
      }
    };
    const checkAnswers = async (c, topic, seen) => {
      const bad = [], s = await start(c, topic);
      for (const endpoint of topic.endpoints) {
        for (const answer of endpoint.answers) {
          const at = `${endpoint.method} ${endpoint.path} ${answer.status}`;
          const real = seen.find((x) => x.endpoint === endpoint && x.status === answer.status) ?? (topic.id === 'realtime' && answer.status === 200 ? { status: 200, json: { action: 'create', record: (await call('GET', `/api/collections/${c.name}/records/${s.record.id}`, undefined, tokenFor(c, topic, s))).json } } : await provoke(c, topic, endpoint, answer, s));
          if (real === null && c.mfa?.enabled) continue;
          if (!real) { bad.push(`${at}: not tried`); continue; }
          if (real.status !== answer.status) { bad.push(`${at}: really ${real.status} ${real.text ?? JSON.stringify(real.json)}`); continue; }
          if (answer.status >= 400 && !answer.body.mfaId) { if (!same(answer.body, real.json)) bad.push(`${at}: says ${JSON.stringify(answer.body)}, is ${JSON.stringify(real.json)}`); continue; }
          const says = shape(answer.body);
          let is = shape(real.json);
          if (topic.id === 'auth-methods') is = Object.fromEntries(Object.keys(says).map((k) => [k, is[k]])); // the older names for old apps come after these
          if (!fits(says, is)) bad.push(`${at}: says ${JSON.stringify(says)}, is ${JSON.stringify(is)}`);
        }
      }
      return bad;
    };

    // ---- all of it --------------------------------------------------------------------------------------------------------
    for (const c of collections) {
      if (['teams', 'users'].includes(c.name) || (c.system && !['_superusers', '_mfas'].includes(c.name)) || (only && c.name !== only) || names.includes(c.name) !== (names[0] !== 'not')) continue;
      for (const topic of apiTopics(c, context)) {
        const name = `${c.name} ${topic.id}`, problems = [], seen = [];
        for (const [language, code] of Object.entries(topic.examples)) {
          if (/undefined|\[object|NaN/.test(code)) problems.push(`${language}: a value is missing: ${code}`);
          if (codeParts(code, language).map((p) => p.text).join('') !== code) problems.push(`${language}: colouring changes the text`);
        }
        for (const t of [...topic.text, ...topic.endpoints.flatMap((e) => [...(e.body ?? []), ...(e.query ?? [])].map((p) => p.text))]) if (t.split('`').length % 2 === 0 || /undefined|NaN|\.\./.test(t.replaceAll('...', ''))) problems.push('text: ' + t);
        if (topic.off) { lines.push(`${name}: off (${topic.off})${problems.length ? ' WRONG ' + problems.join(' | ') : ''}`); wrong.push(...problems); continue; }
        const system = c.system && c.name !== '_superusers' && !['list'].includes(topic.id);
        if (system) { lines.push(`${name}: made${problems.length ? ' WRONG ' + problems.join(' | ') : ''}`); wrong.push(...problems); continue; }
        const said = [];
        for (const [language, f] of [['js', () => (c.system && c.name !== '_superusers' ? 'made' : runJs(c, topic))], ['curl', () => runCurl(c, topic, seen)]]) {
          try { said.push(`${language} ${await f()}`); } catch (e) { problems.push(`${language}: ${e.message} ${JSON.stringify(e.response ?? '')}\n${fill(topic.examples[language], { other: { id: 'OTHER' }, record: { id: 'RECORD' } })}`); }
        }
        if (!problems.length) problems.push(...await checkAnswers(c, topic, seen));
        lines.push(`${name}: ${said.join(', ')}, answers ${topic.endpoints.map((e) => e.answers.map((a) => a.status).join(' ')).join(' / ')}${problems.length ? ' WRONG ' + problems.join(' | ') : ''}`);
        wrong.push(...problems);
      }
    }
  } finally {
    await server.stop();
    await smtp.stop();
    await fake.stop();
  }
  return lines;
}

try {
  const signIn = ['members', 'two_step'], rest = ['not', 'every', ...signIn];
  for (const lines of await Promise.all([lane(['every']), lane(signIn), lane(rest)])) for (const l of lines) console.log(l);
} finally {
  rmSync(work, { recursive: true, force: true, maxRetries: 10 });
}
if (wrong.length) process.exitCode = 1;
