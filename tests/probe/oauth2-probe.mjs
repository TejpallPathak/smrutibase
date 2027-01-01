// Probe: OAuth2 sign-in (B7 part 2): the auth-methods provider list, POST /auth-with-oauth2 (form checks, the token
// exchange, every provider's user mapping, new and existing records, linking, MFA), GET/POST /api/oauth2-redirect with
// the realtime "@oauth2" topic, and the SDK's all-in-one authWithOAuth2(). Every provider points at a fake OAuth2
// server (tests/lib/oauth2.mjs), whose request log is printed too, so the HTTP requests each server sends are compared.
// Prints one line per case; run it with pb and sb and diff the two outputs.
// Usage: node tests/probe/oauth2-probe.mjs [pb|sb]
// Expected differences: none known.
import { createHash } from 'node:crypto';
import { EventSource } from 'eventsource';
import PocketBase from 'pocketbase';
import { startOAuth2 } from '../lib/oauth2.mjs';
import { startServer } from '../lib/servers.mjs';

globalThis.EventSource = EventSource;
const kind = process.argv[2] ?? 'pb';
const srv = await startServer(kind);
const fake = await startOAuth2();
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// Random ids, tokens, dates and ports are replaced; objects that PocketBase builds from Go maps (meta, rawUser) are
// printed with sorted keys, because Go doesn't keep their order.
const ID = /^[a-z0-9]{15}$/, JWT = /^eyJ[\w-]+\.[\w-]+\.[\w-]+$/, DATE = /^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3}Z$/;
const sortKeys = (v) => (Array.isArray(v) ? v.map(sortKeys) : v && typeof v === 'object' ? Object.fromEntries(Object.keys(v).sort().map((k) => [k, sortKeys(v[k])])) : v);
// the server's port and the SDK's random state differ between runs
const urls = (s) => s.replaceAll(fake.url, '<fake>').replaceAll(srv.url, '<srv>').replaceAll(encodeURIComponent(fake.url), '<fake>')
  .replaceAll(encodeURIComponent(srv.url), '<srv>').replace(/([?&]state=)[A-Za-z0-9]{40}\b/g, '$1<state>');
const NOW = Math.floor(Date.now() / 1000);
const norm = (v) => JSON.parse(JSON.stringify(v ?? null), (k, x) => {
  if ((k === 'meta' || k === 'rawUser') && x && typeof x === 'object') return sortKeys(x);
  if (typeof x === 'number' && Math.abs(x - NOW) < 100000) return '<time>';
  if (typeof x !== 'string') return x;
  if (ID.test(x)) return '<id>';
  if (JWT.test(x)) return '<jwt>';
  if (DATE.test(x)) return '<date>';
  return urls(x);
});
const brief = (x) => JSON.stringify(norm(x));
// codes from fake.newCode() are random: shown as c-<code>
const line = (label, value) => console.log(`${label}: ${typeof value === 'string' ? value : brief(value)}`.replace(/\bc-[0-9a-f]{12}\b/g, 'c-<code>'));
const flushLog = (label) => {
  for (const e of fake.log.splice(0)) {
    const extra = ['notion-version', 'trakt-api-key', 'trakt-api-version', 'client-id'].filter((h) => e[h]).map((h) => ` ${h}=${e[h]}`).join('');
    console.log(`  ${label} -> ${e.method} ${urls(e.path)} ${e.status} ct=${e.contentType} auth=${e.authorization}${extra} body=${urls(e.body)}`.replace(/\bc-[0-9a-f]{12}\b/g, 'c-<code>'));
  }
};

const api = async (method, path, body, token, headers = {}) => {
  const h = { ...headers };
  if (token) h.authorization = token;
  let payload;
  if (body instanceof URLSearchParams) { payload = body.toString(); h['content-type'] = 'application/x-www-form-urlencoded'; }
  else if (typeof body === 'string') { payload = body; h['content-type'] ??= 'application/json'; }
  else if (body !== undefined) { payload = JSON.stringify(body); h['content-type'] = 'application/json'; }
  const res = await fetch(srv.url + path, { method, headers: h, body: payload, redirect: 'manual' });
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { json = text; }
  return { status: res.status, json, location: res.headers.get('location') };
};
const show = async (label, method, path, body, token, pick = (j) => j, headers) => {
  const r = await api(method, path, body, token, headers);
  line(label, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ${brief(pick(r.json))}`);
  flushLog(label);
  return r;
};

/** A realtime connection read with fetch: the clientId, then each event as it comes. */
async function sse(headers = {}) {
  const ac = new AbortController();
  const res = await fetch(srv.url + '/api/realtime', { headers, signal: ac.signal });
  const reader = res.body.getReader();
  const events = [];
  let buf = '';
  let waiting = null;
  (async () => {
    try {
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buf += Buffer.from(value).toString('utf8');
        let i;
        while ((i = buf.indexOf('\n\n')) >= 0) {
          const block = buf.slice(0, i);
          buf = buf.slice(i + 2);
          const ev = {};
          for (const l of block.split('\n')) {
            const c = l.indexOf(':');
            if (c > 0) ev[l.slice(0, c)] = l.slice(c + 1);
          }
          events.push(ev);
          waiting?.();
        }
      }
    } catch { /* closed */ }
  })();
  const next = async (ms = 2000) => {
    const t = Date.now();
    while (!events.length && Date.now() - t < ms) await new Promise((r) => { waiting = r; setTimeout(r, 50); });
    return events.shift() ?? null;
  };
  const first = await next();
  return { clientId: JSON.parse(first.data).clientId, next, close: () => ac.abort() };
}

const VERIFIER = 'v'.repeat(43);
const REDIRECT = 'http://localhost:5173/oauth2-callback';

try {
  const su = (await api('POST', '/api/collections/_superusers/auth-with-password', { identity: srv.email, password: srv.password })).json.token;
  const S = (label, method, path, body, pick, headers) => show(label, method, path, body, su, pick, headers);
  const provider = (name, extra = {}) => ({ name, clientId: 'client-' + name, clientSecret: 'secret-' + name, ...fake.endpoints(name), ...extra });
  const oauth = (collection, providerName, code, extra = {}, token, headers) =>
    api('POST', `/api/collections/${collection}/auth-with-oauth2`, { provider: providerName, code, codeVerifier: VERIFIER, redirectURL: REDIRECT, ...extra }, token, headers);
  const showOauth = async (label, collection, providerName, code, extra, token, pick = (j) => j) => {
    const r = await oauth(collection, providerName, code, extra, token);
    line(label, r.status >= 400 ? `${r.status} ${brief(r.json)}` : `${r.status} ${brief(pick(r.json))}`);
    flushLog(label);
    return r;
  };
  const count = async (name, filter) => (await api('GET', `/api/collections/${name}/records?perPage=1&filter=${encodeURIComponent(filter)}`, undefined, su)).json?.totalItems;

  // --- 0. Collections --------------------------------------------------------------------------------------------
  await S('create notes', 'POST', '/api/collections', { name: 'notes', type: 'base', fields: [{ name: 'title', type: 'text' }] }, (j) => j.name);
  await S('create members', 'POST', '/api/collections', {
    name: 'members', type: 'auth', createRule: '', listRule: '', viewRule: '',
    fields: [
      { name: 'providerId', type: 'text' },
      { name: 'fullName', type: 'text' },
      { name: 'username', type: 'text', pattern: '^[a-z0-9_]+$' },
      { name: 'avatarUrl', type: 'text' },
    ],
    indexes: ['CREATE UNIQUE INDEX idx_members_username ON members (username COLLATE NOCASE) WHERE username != \'\''],
    oauth2: {
      enabled: true,
      mappedFields: { id: 'providerId', name: 'fullName', username: 'username', avatarURL: 'avatarUrl' },
      providers: [
        provider('github', { pkce: false, clientId: 'id with space&x=1', clientSecret: 'sec:ret/+' }),
        provider('apple'),
        provider('google', { displayName: 'G Suite' }),
        provider('oidc', { authURL: fake.url + '/oidc/authorize?prompt=login' }),
        provider('livechat'),
        provider('microsoft', { extra: { idTokenEmailClaim: 'email' } }),
        provider('linear'),
        provider('vk'),
        provider('notion', { displayName: '' }),
      ],
    },
  }, (j) => j.oauth2);

  // --- 1. auth-methods -------------------------------------------------------------------------------------------
  const methods = async (label, collection, query = '') => {
    const r = await api('GET', `/api/collections/${collection}/auth-methods${query}`);
    const fix = (p) => {
      if (!p || typeof p !== 'object') return p;
      const out = { ...p };
      if (typeof p.state === 'string') out.state = p.state.length === 30 && /^[A-Za-z0-9]+$/.test(p.state) ? '<state30>' : 'BAD ' + p.state;
      if (p.codeVerifier) {
        out.codeVerifier = p.codeVerifier.length === 43 && /^[A-Za-z0-9]+$/.test(p.codeVerifier) ? '<verifier43>' : 'BAD ' + p.codeVerifier;
        const expected = createHash('sha256').update(p.codeVerifier).digest('base64url');
        out.codeChallenge = p.codeChallenge === expected ? '<challenge ok>' : 'BAD ' + p.codeChallenge;
      }
      for (const k of ['authURL', 'authUrl']) {
        if (typeof p[k] === 'string') out[k] = urls(p[k]).replace(/([?&]state=)[A-Za-z0-9]{30}(?=&)/, '$1<state>').replace(/([?&]code_challenge=)[\w-]{43}(?=&)/, '$1<challenge>');
      }
      if (typeof p.logo === 'string' && p.logo) out.logo = `<${p.logo.length} chars sha256:${createHash('sha256').update(p.logo).digest('hex').slice(0, 12)}>`;
      return query.includes('fields=') ? sortKeys(out) : out;
    };
    const j = r.json;
    if (j?.oauth2?.providers) j.oauth2.providers = j.oauth2.providers.map(fix);
    if (j?.authProviders) j.authProviders = j.authProviders.map(fix);
    line(label, `${r.status} ${JSON.stringify(query.includes('fields=') ? sortKeys(j) : j)}`);
  };
  await methods('methods members', 'members');
  await methods('methods members fields', 'members', '?fields=oauth2.providers.name,oauth2.enabled');
  await S('disable members oauth2', 'PATCH', '/api/collections/members', { oauth2: { enabled: false } }, (j) => j.oauth2.enabled);
  await methods('methods members disabled', 'members');
  await S('enable members oauth2', 'PATCH', '/api/collections/members', { oauth2: { enabled: true } }, (j) => j.oauth2.enabled);
  await methods('methods users (no providers)', 'users');

  // --- 2. auth-with-oauth2: collection and form checks -----------------------------------------------------------
  const m = '/api/collections/members/auth-with-oauth2';
  await show('oauth2 on base collection', 'POST', '/api/collections/notes/auth-with-oauth2', { provider: 'github', code: 'x' });
  await show('oauth2 on missing collection', 'POST', '/api/collections/nope/auth-with-oauth2', { provider: 'github', code: 'x' });
  await show('oauth2 disabled (users)', 'POST', '/api/collections/users/auth-with-oauth2', { provider: 'github', code: 'x' });
  await show('oauth2 empty body', 'POST', m, {});
  await show('oauth2 no body', 'POST', m);
  await show('oauth2 unknown provider', 'POST', m, { provider: 'gitlab', code: 'x' });
  await show('oauth2 provider not a name', 'POST', m, { provider: 'nope', code: 'x' });
  await show('oauth2 provider too long', 'POST', m, { provider: 'g'.repeat(101), code: 'x' });
  await show('oauth2 provider 100 chars', 'POST', m, { provider: 'g'.repeat(100), code: 'x' });
  await show('oauth2 provider number', 'POST', m, { provider: 123, code: 'x' });
  await show('oauth2 code number', 'POST', m, { provider: 'github', code: 5 });
  await show('oauth2 code blank', 'POST', m, { provider: 'github', code: '' });
  await show('oauth2 code spaces', 'POST', m, { provider: 'github', code: '   ' });
  await show('oauth2 createData string', 'POST', m, { provider: 'github', code: 'x', createData: 'x' });
  await show('oauth2 createData null', 'POST', m, { provider: 'github', code: 'unknown-code', createData: null });
  await show('oauth2 invalid json', 'POST', m, '{"provider":');
  await show('oauth2 json array', 'POST', m, '[1,2]');
  await show('oauth2 form body', 'POST', m, new URLSearchParams({ provider: 'github', code: 'unknown-code', redirectURL: REDIRECT }));
  await show('oauth2 legacy redirectUrl', 'POST', m, { provider: 'github', code: 'unknown-code', redirectUrl: 'http://legacy/cb' });
  await show('oauth2 both redirect names', 'POST', m, { provider: 'github', code: 'unknown-code', redirectUrl: 'http://legacy/cb', redirectURL: REDIRECT });

  // --- 3. The token exchange -------------------------------------------------------------------------------------
  const gh = (id, login, extra = {}) => ({ userinfo: { body: { id, login, name: login + ' name', avatar_url: `${fake.url}/avatars/${login}.png`, ...extra } } });
  const ghEmail = (email) => ({ emails: { body: [{ email: 'other@example.test', verified: true, primary: false }, { email, verified: true, primary: true }] } });
  await showOauth('token unknown code', 'members', 'github', 'unknown-code');
  await showOauth('token no access_token', 'members', 'github', fake.code('t-noaccess', { token: { body: { token_type: 'bearer' } } }));
  await showOauth('token error field', 'members', 'github', fake.code('t-errfield', { token: { body: { access_token: 'a', error: 'slow_down' } } }));
  await showOauth('token invalid json', 'members', 'github', fake.code('t-badjson', { token: { body: '{"access_token":' } }));
  await showOauth('token expires_in string', 'members', 'github', fake.code('t-expstr', { token: { body: { access_token: 'at-t-expstr', expires_in: '120' } }, ...gh(2001, 'expstr'), ...ghEmail('expstr@example.test') }), {}, undefined, (j) => ({ email: j.record.email, expiry: j.meta.expiry }));
  await showOauth('token expires_in bad string', 'members', 'github', fake.code('t-expbad', { token: { body: { access_token: 'at-t-expbad', expires_in: '12x' } } }));
  await showOauth('token expires_in float', 'members', 'github', fake.code('t-expfloat', { token: { body: { access_token: 'at-t-expfloat', expires_in: 1.5 } } }));
  await showOauth('token access_token number', 'members', 'github', fake.code('t-atnum', { token: { body: { access_token: 5 } } }));
  await showOauth('token uppercase keys', 'members', 'github', fake.code('t-upper', { token: { body: { ACCESS_TOKEN: 'at-t-upper', Token_Type: 'bearer' } }, ...gh(2002, 'upper'), ...ghEmail('upper@example.test') }), {}, undefined, (j) => ({ email: j.record.email, meta: j.meta }));
  await showOauth('token form encoded', 'members', 'github', fake.code('t-form', { token: { type: 'application/x-www-form-urlencoded', body: 'access_token=at-t-form&token_type=bearer&expires_in=60&refresh_token=rt-form' }, ...gh(2003, 'form'), ...ghEmail('form@example.test') }), {}, undefined, (j) => ({ email: j.record.email, meta: j.meta }));
  await showOauth('token text plain', 'members', 'github', fake.code('t-plain', { token: { type: 'text/plain; charset=utf-8', body: 'access_token=at-t-plain' }, ...gh(2004, 'plain'), ...ghEmail('plain@example.test') }), {}, undefined, (j) => ({ email: j.record.email, meta: j.meta }));
  await showOauth('token form error', 'members', 'github', fake.code('t-formerr', { token: { type: 'application/x-www-form-urlencoded', body: 'error=bad&access_token=x' } }));
  await showOauth('token 500 html', 'members', 'github', fake.code('t-500', { token: { status: 500, type: 'text/html', body: '<h1>down</h1>' } }));
  await showOauth('token params only', 'members', 'github', fake.code('t-params', { paramsOnly: true, ...gh(2005, 'params'), ...ghEmail('params@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('token mac type', 'members', 'github', fake.code('t-mac', { token: { body: { access_token: 'at-t-mac', token_type: 'MAC' } }, ...gh(2006, 'mac'), ...ghEmail('mac@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('token custom type', 'members', 'github', fake.code('t-custom', { token: { body: { access_token: 'at-t-custom', token_type: 'DPoP' } }, ...gh(2007, 'custom'), ...ghEmail('custom@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('token without code verifier', 'members', 'apple', fake.code('t-noverifier', {}), { codeVerifier: '' });
  await showOauth('token no redirectURL', 'members', 'github', fake.code('t-noredirect', {}), { redirectURL: '' });
  await S('members: closed token port', 'PATCH', '/api/collections/members', { oauth2: { providers: [provider('github', { tokenURL: 'http://127.0.0.1:9/token' })] } }, (j) => j.oauth2.providers.map((p) => p.name));
  await showOauth('token connection refused', 'members', 'github', 'x');

  // --- 4. The user info ------------------------------------------------------------------------------------------
  await S('members: github only', 'PATCH', '/api/collections/members', { oauth2: { providers: [provider('github', { pkce: false })] } }, (j) => j.oauth2.providers.map((p) => p.name));
  await showOauth('userinfo 500', 'members', 'github', fake.code('u-500', { userinfo: { status: 500, body: { message: 'boom' } } }));
  await showOauth('userinfo 404', 'members', 'github', fake.code('u-404', { userinfo: { status: 404, body: 'nope' } }));
  await showOauth('userinfo not json', 'members', 'github', fake.code('u-text', { userinfo: { type: 'text/plain', body: 'hello' } }));
  await showOauth('userinfo array', 'members', 'github', fake.code('u-array', { userinfo: { body: [1, 2] } }));
  await showOauth('userinfo id string', 'members', 'github', fake.code('u-idstr', { userinfo: { body: { id: '77', login: 'x' } } }));
  await showOauth('userinfo id float', 'members', 'github', fake.code('u-idfloat', { userinfo: { body: { id: 7.5, login: 'x' } } }));
  await showOauth('userinfo id exp', 'members', 'github', fake.code('u-idexp', { userinfo: { body: '{"id":1e3,"login":"x"}' } }));
  await showOauth('userinfo login number', 'members', 'github', fake.code('u-loginnum', { userinfo: { body: { id: 7, login: 8 } } }));
  await showOauth('userinfo name null', 'members', 'github', fake.code('u-namenull', { userinfo: { body: { id: 2010, login: 'namenull', name: null } }, ...ghEmail('namenull@example.test') }), {}, undefined, (j) => ({ record: j.record, meta: j.meta }));
  await showOauth('userinfo duplicate keys', 'members', 'github', fake.code('u-dup', { userinfo: { body: '{"id":2011,"id":2012,"login":"dup"}' }, ...ghEmail('dup@example.test') }), {}, undefined, (j) => ({ record: j.record, meta: j.meta }));
  await showOauth('userinfo key case', 'members', 'github', fake.code('u-case', { userinfo: { body: { ID: 2013, Login: 'case', login: 'case' } }, ...ghEmail('case@example.test') }), {}, undefined, (j) => ({ record: j.record, meta: j.meta }));
  await showOauth('userinfo null', 'members', 'github', fake.code('u-null', { userinfo: { body: 'null' } }), {}, undefined, (j) => ({ record: j.record, meta: j.meta }));
  await showOauth('userinfo numbers', 'members', 'github', fake.code('u-nums', { userinfo: { body: '{"id":2014,"login":"nums","big":12345678901234567890,"tiny":1e-7,"neg":-0.0,"f":1.50,"huge":1e21,"arr":[1,{"b":2,"a":true}],"obj":{"z":null}}' }, ...ghEmail('nums@example.test') }), {}, undefined, (j) => ({ rawUser: j.meta.rawUser }));
  await showOauth('userinfo emails 500', 'members', 'github', fake.code('u-em500', { ...gh(2015, 'em500'), emails: { status: 500, body: 'x' } }));
  await showOauth('userinfo emails 403', 'members', 'github', fake.code('u-em403', { ...gh(2016, 'em403'), emails: { status: 403, body: 'x' } }), {}, undefined, (j) => ({ record: j.record, isNew: j.meta.isNew }));
  await showOauth('userinfo emails unverified', 'members', 'github', fake.code('u-emunv', { ...gh(2017, 'emunv'), emails: { body: [{ email: 'emunv@example.test', verified: false, primary: true }] } }), {}, undefined, (j) => ({ record: j.record }));

  // --- 5. New and existing records -------------------------------------------------------------------------------
  await S('members: github + apple', 'PATCH', '/api/collections/members', { oauth2: { providers: [provider('github', { pkce: false }), provider('apple')] } }, (j) => j.oauth2.providers.map((p) => p.name));
  const octo = fake.code('n-octo', { ...gh(3001, 'octo'), ...ghEmail('octo@example.test') });
  await showOauth('new member', 'members', 'github', octo);
  await showOauth('same identity again', 'members', 'github', octo, {}, undefined, (j) => ({ record: j.record, isNew: j.meta.isNew }));
  line('external auths octo', await count('_externalAuths', 'provider = "github" && providerId = "3001"'));
  await S('external auth record', 'GET', `/api/collections/_externalAuths/records?filter=${encodeURIComponent('providerId = "3001"')}`, undefined, (j) => j.items);
  await showOauth('username taken (case)', 'members', 'github', fake.code('n-octo2', { ...gh(3002, 'OCTO'), ...ghEmail('octo2@example.test') }), {}, undefined, (j) => j.record);
  await showOauth('username bad pattern', 'members', 'github', fake.code('n-pattern', { ...gh(3003, 'Bad Name'), ...ghEmail('pattern@example.test') }), {}, undefined, (j) => j.record);
  await showOauth('username empty', 'members', 'github', fake.code('n-empty', { ...gh(3004, ''), ...ghEmail('empty@example.test') }), {}, undefined, (j) => j.record);
  await showOauth('no email from provider', 'members', 'github', fake.code('n-noemail', { ...gh(3005, 'noemail') }), {}, undefined, (j) => j.record);
  await showOauth('createData', 'members', 'github', fake.code('n-create', { ...gh(3006, 'create'), ...ghEmail('create@example.test') }),
    { createData: { email: 'given@example.test', emailVisibility: true, fullName: 'Given Name', username: 'given_user' } }, undefined, (j) => j.record);
  await showOauth('createData same email', 'members', 'github', fake.code('n-create2', { ...gh(3007, 'create2'), ...ghEmail('create2@example.test') }),
    { createData: { email: 'create2@example.test', password: 'Password-123', passwordConfirm: 'Password-123' } }, undefined, (j) => j.record);
  await showOauth('createData invalid', 'members', 'github', fake.code('n-create3', { ...gh(3008, 'create3'), ...ghEmail('create3@example.test') }),
    { createData: { username: 'Bad Name', password: 'short' } });
  await showOauth('createData verified', 'members', 'github', fake.code('n-create4', { ...gh(3009, 'create4'), ...ghEmail('create4@example.test') }),
    { createData: { verified: false } });
  await showOauth('createData id', 'members', 'github', fake.code('n-create5', { ...gh(3010, 'create5'), ...ghEmail('create5@example.test') }),
    { createData: { id: 'aaaaaaaaaaaaaab' } }, undefined, (j) => j.record);
  await showOauth('createData email empty', 'members', 'github', fake.code('n-create6', { ...gh(3011, 'create6'), ...ghEmail('create6@example.test') }),
    { createData: { email: '' } }, undefined, (j) => j.record);
  await showOauth('createData email taken', 'members', 'github', fake.code('n-create7', { ...gh(3012, 'create7'), ...ghEmail('create7@example.test') }),
    { createData: { email: 'octo@example.test' } });

  // existing password user, unverified, same email: linked, verified, password replaced
  await S('signup pre', 'POST', '/api/collections/members/records', { email: 'pre@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }, (j) => j.verified);
  await showOauth('existing unverified by email', 'members', 'github', fake.code('e-pre', { ...gh(3101, 'pre'), ...ghEmail('pre@example.test') }), {}, undefined, (j) => ({ record: j.record, isNew: j.meta.isNew }));
  await show('old password after link', 'POST', '/api/collections/members/auth-with-password', { identity: 'pre@example.test', password: 'Password-123' }, undefined, (j) => j.record.email);
  // existing verified user: linked, password kept
  const ver = (await api('POST', '/api/collections/members/records', { email: 'ver@example.test', password: 'Password-123', passwordConfirm: 'Password-123' })).json;
  await S('verify ver', 'PATCH', `/api/collections/members/records/${ver.id}`, { verified: true }, (j) => j.verified);
  await showOauth('existing verified by email', 'members', 'github', fake.code('e-ver', { ...gh(3102, 'ver'), ...ghEmail('ver@example.test') }), {}, undefined, (j) => ({ record: j.record, isNew: j.meta.isNew }));
  await show('password after verified link', 'POST', '/api/collections/members/auth-with-password', { identity: 'ver@example.test', password: 'Password-123' }, undefined, (j) => j.record.email);
  // an unverified record already linked to another provider loses that link
  const two = (await api('POST', '/api/collections/members/records', { email: 'two@example.test', password: 'Password-123', passwordConfirm: 'Password-123' })).json;
  await S('link two to apple', 'POST', '/api/collections/_externalAuths/records', { collectionRef: two.collectionId, recordRef: two.id, provider: 'apple', providerId: 'apple-two' }, (j) => j.provider);
  await showOauth('existing unverified with other link', 'members', 'github', fake.code('e-two', { ...gh(3103, 'two'), ...ghEmail('two@example.test') }), {}, undefined, (j) => ({ verified: j.record.verified }));
  await S('two links', 'GET', `/api/collections/_externalAuths/records?filter=${encodeURIComponent(`recordRef = "${two.id}"`)}&sort=provider`, undefined, (j) => j.items.map((x) => x.provider + ':' + x.providerId));
  // a verified record with an empty email gets the provider's email
  const noMail = (await api('POST', '/api/collections/members/records', { password: 'Password-123', passwordConfirm: 'Password-123', username: 'nomail' }, su)).json;
  await S('nomail created', 'GET', `/api/collections/members/records/${noMail.id}`, undefined, (j) => ({ email: j.email, verified: j.verified }));
  await S('link nomail', 'POST', '/api/collections/_externalAuths/records', { collectionRef: noMail.collectionId, recordRef: noMail.id, provider: 'github', providerId: '3104' }, (j) => j.provider);
  await showOauth('existing without email', 'members', 'github', fake.code('e-nomail', { ...gh(3104, 'nomail'), ...ghEmail('nomail@example.test') }), {}, undefined, (j) => ({ email: j.record.email, verified: j.record.verified }));
  // the external auth points at a different email than the record: not verified, email kept
  const diff = (await api('POST', '/api/collections/members/records', { email: 'diff@example.test', password: 'Password-123', passwordConfirm: 'Password-123' })).json;
  await S('link diff', 'POST', '/api/collections/_externalAuths/records', { collectionRef: diff.collectionId, recordRef: diff.id, provider: 'github', providerId: '3105' }, (j) => j.provider);
  await showOauth('existing link different email', 'members', 'github', fake.code('e-diff', { ...gh(3105, 'diff'), ...ghEmail('else@example.test') }), {}, undefined, (j) => ({ email: j.record.email, verified: j.record.verified }));
  await S('diff links after', 'GET', `/api/collections/_externalAuths/records?filter=${encodeURIComponent(`recordRef = "${diff.id}"`)}`, undefined, (j) => j.items.map((x) => x.provider + ':' + x.providerId));
  await show('diff old password', 'POST', '/api/collections/members/auth-with-password', { identity: 'diff@example.test', password: 'Password-123' }, undefined, (j) => j.record.email);

  // the signed-in user links a new identity
  const self = (await api('POST', '/api/collections/members/records', { email: 'self@example.test', password: 'Password-123', passwordConfirm: 'Password-123' })).json;
  const selfToken = (await api('POST', '/api/collections/members/auth-with-password', { identity: 'self@example.test', password: 'Password-123' })).json.token;
  await showOauth('signed-in user links', 'members', 'github', fake.code('e-self', { ...gh(3106, 'self'), ...ghEmail('someone@example.test') }), {}, selfToken, (j) => ({ email: j.record.email, verified: j.record.verified, isNew: j.meta.isNew }));
  await show('self password after link', 'POST', '/api/collections/members/auth-with-password', { identity: 'self@example.test', password: 'Password-123' }, undefined, (j) => j.record.email);
  await showOauth('signed-in user, identity linked elsewhere', 'members', 'github', octo, {}, selfToken, (j) => ({ email: j.record.email }));
  await showOauth('superuser token, new identity', 'members', 'github', fake.code('e-su', { ...gh(3107, 'sutok'), ...ghEmail('sutok@example.test') }), {}, su, (j) => ({ email: j.record.email, isNew: j.meta.isNew }));
  // The first letter of the signature: another last letter can still be the same signature (its two lowest bits don't count).
  const badToken = (token) => token.replace(/\.([^.])([^.]*)$/, (_, c, rest) => `.${c === 'A' ? 'B' : 'A'}${rest}`);
  await showOauth('invalid token', 'members', 'github', fake.code('e-other', { ...gh(3108, 'othertok'), ...ghEmail('othertok@example.test') }), {}, badToken(selfToken));
  void self;

  // create rule
  await S('members create rule null', 'PATCH', '/api/collections/members', { createRule: null }, (j) => j.createRule);
  await showOauth('create rule null, new identity', 'members', 'github', fake.code('r-null', { ...gh(3201, 'rnull'), ...ghEmail('rnull@example.test') }));
  await showOauth('create rule null, existing', 'members', 'github', octo, {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('create rule null, superuser token', 'members', 'github', fake.code('r-su', { ...gh(3202, 'rsu'), ...ghEmail('rsu@example.test') }), {}, su, (j) => ({ email: j.record.email }));
  await S('members create rule context', 'PATCH', '/api/collections/members', { createRule: '@request.context = "oauth2"' }, (j) => j.createRule);
  await showOauth('create rule context oauth2', 'members', 'github', fake.code('r-ctx', { ...gh(3203, 'rctx'), ...ghEmail('rctx@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await show('create rule context, plain create', 'POST', '/api/collections/members/records', { email: 'plain@example.test', password: 'Password-123', passwordConfirm: 'Password-123' });
  await S('members create rule body', 'PATCH', '/api/collections/members', { createRule: '@request.body.email != ""' }, (j) => j.createRule);
  await showOauth('create rule body email', 'members', 'github', fake.code('r-body', { ...gh(3204, 'rbody'), ...ghEmail('rbody@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('create rule body, no email', 'members', 'github', fake.code('r-body2', { ...gh(3205, 'rbody2') }));
  await S('members create rule back', 'PATCH', '/api/collections/members', { createRule: '' }, (j) => j.createRule);
  // auth rule and view rule
  await S('members auth rule', 'PATCH', '/api/collections/members', { authRule: 'verified = true' }, (j) => j.authRule);
  await showOauth('auth rule, new identity', 'members', 'github', fake.code('a-new', { ...gh(3301, 'anew'), ...ghEmail('anew@example.test') }), {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('auth rule, no email', 'members', 'github', fake.code('a-noemail', { ...gh(3302, 'anoemail') }), {}, undefined, (j) => ({ email: j.record.email, verified: j.record.verified }));
  await S('members auth rule back', 'PATCH', '/api/collections/members', { authRule: '' }, (j) => j.authRule);
  await S('members view rule null', 'PATCH', '/api/collections/members', { viewRule: null }, (j) => j.viewRule);
  await showOauth('view rule null', 'members', 'github', octo, {}, undefined, (j) => ({ email: j.record.email }));
  await showOauth('view rule null, expand', 'members', 'github', octo, {}, undefined, (j) => ({ email: j.record.email }));
  await S('members view rule back', 'PATCH', '/api/collections/members', { viewRule: '' }, (j) => j.viewRule);
  // a ?fields= pick comes out in Go's random map order: compared sorted
  await show('expand and fields', 'POST', '/api/collections/members/auth-with-oauth2?fields=token,record.email,meta.isNew,meta.username', { provider: 'github', code: octo, redirectURL: REDIRECT }, undefined,
    (j) => Object.fromEntries(Object.entries(j).sort(([a], [b]) => (a < b ? -1 : 1))));
  flushLog('expand and fields');

  // the avatar: a file field downloads it (never from a local address), a text field keeps the URL
  await S('users: oauth2 on', 'PATCH', '/api/collections/users', { oauth2: { enabled: true, providers: [provider('github')] } }, (j) => ({ enabled: j.oauth2.enabled, mappedFields: j.oauth2.mappedFields }));
  await showOauth('users new (avatar file field)', 'users', 'github', fake.code('av-1', { ...gh(3401, 'avatar'), ...ghEmail('avatar@example.test') }), {}, undefined, (j) => j.record);
  // logs are written in batches (PocketBase flushes every 3 s): wait for the warning, up to 10 s
  let logs;
  for (let i = 0; i < 100; i++) {
    logs = (await api('GET', `/api/logs?perPage=20&sort=-created&filter=${encodeURIComponent('message ~ "avatar"')}`, undefined, su)).json;
    if (logs?.items?.length) break;
    await sleep(100);
  }
  line('avatar warning log', (logs?.items ?? []).map((x) => ({ level: x.level, message: x.message, error: urls(String(x.data?.error ?? '')).replace(/127\.0\.0\.1:\d+/g, '127.0.0.1:<port>') })));
  // an avatar that is no address: the sign-in goes on without it
  const bad = ['12345', 'a@example.test', 'ftp://example.test/a.png', '//example.test/a.png', 'http://', 'http://[::1', 'http://exa mple.test/a', '/a.png', 'https:a', 'data:image/png;base64,AAAA', 'http://%zz/a'];
  for (const [i, url] of bad.entries()) await showOauth(`avatar ${url}`, 'users', 'github', fake.code(`av-bad-${i}`, { ...gh(3500 + i, `bad${i}`, { avatar_url: url }), ...ghEmail(`bad${i}@example.test`) }), {}, undefined, (j) => [j.status, j.message, j.record?.email, j.record?.verified]);
  await new Promise((r) => setTimeout(r, 3500));
  const warned = (await api('GET', `/api/logs?perPage=50&sort=@rowid&filter=${encodeURIComponent('message ~ "avatar"')}`, undefined, su)).json.items.slice(-bad.length);
  line('avatar warnings', warned.map((x) => urls(String(x.data?.error ?? '')).replace(/ on [^ ]+:\d+: .*/, ' on <dns>')).sort());

  // MFA: OAuth2 is the first factor; a second method completes it
  await S('mfa: create mfausers', 'POST', '/api/collections', {
    name: 'mfausers', type: 'auth', createRule: '', mfa: { enabled: true },
    oauth2: { enabled: true, providers: [provider('github', { pkce: false })] },
  }, (j) => j.mfa);
  await S('mfa: signup', 'POST', '/api/collections/mfausers/records', { email: 'mfa@example.test', password: 'Password-123', passwordConfirm: 'Password-123' }, (j) => j.email);
  const mfaCode = fake.code('mfa-1', { ...gh(3501, 'mfa'), ...ghEmail('mfa@example.test') });
  const mfa1 = await showOauth('mfa: oauth2 first', 'mfausers', 'github', mfaCode);
  await show('mfa: password second', 'POST', '/api/collections/mfausers/auth-with-password', { identity: 'mfa@example.test', password: 'Password-123', mfaId: mfa1.json?.mfaId }, undefined, (j) => j.record.email);
  await showOauth('mfa: new identity', 'mfausers', 'github', fake.code('mfa-2', { ...gh(3502, 'mfa2'), ...ghEmail('mfa2@example.test') }));
  const mfa3 = (await api('POST', '/api/collections/mfausers/auth-with-password', { identity: 'mfa@example.test', password: 'Password-123' })).json;
  await showOauth('mfa: password then oauth2', 'mfausers', 'github', mfaCode, { mfaId: mfa3?.mfaId }, undefined, (j) => j.record.email);
  await S('mfa: mfas left', 'GET', '/api/collections/_mfas/records', undefined, (j) => j.items.map((x) => x.method));

  // superusers
  await S('superusers oauth2 on', 'PATCH', '/api/collections/_superusers', { oauth2: { enabled: true, providers: [provider('github', { pkce: false })] } }, (j) => j.oauth2.enabled);
  await show('superusers new identity', 'POST', '/api/collections/_superusers/auth-with-oauth2', { provider: 'github', code: fake.code('su-new', { ...gh(3601, 'sunew'), ...ghEmail('sunew@example.test') }) });
  flushLog('superusers new identity');
  await show('superusers existing email', 'POST', '/api/collections/_superusers/auth-with-oauth2', { provider: 'github', code: fake.code('su-old', { ...gh(3602, 'suold'), ...ghEmail(srv.email) }) }, undefined, (j) => ({ email: j.record.email, isNew: j.meta.isNew }));
  flushLog('superusers existing email');

  // --- 6. Every provider's user mapping --------------------------------------------------------------------------
  const P = {
    apple: null, // id_token cases below
    bitbucket: { userinfo: { body: { uuid: '{bb-uuid}', username: 'bbuser', display_name: 'BB User', account_status: 'active', links: { avatar: { href: 'https://bb/av.png' } } } }, emails: { body: { values: [{ email: 'x@bb.test', is_primary: true, is_confirmed: false }, { email: 'bb@example.test', is_primary: true, is_confirmed: true }] } } },
    box: { userinfo: { body: { id: 'box1', name: 'Box User', login: 'box@example.test', avatar_url: 'https://box/av', status: 'active' } } },
    discord: { userinfo: { body: { id: 'd1', username: 'disc', global_name: null, discriminator: '1234', avatar: 'abc', email: 'disc@example.test', verified: true } } },
    facebook: { userinfo: { body: { id: 'fb1', name: 'FB User', email: 'fb@example.test', picture: { data: { url: 'https://fb/pic' } } } } },
    gitea: { userinfo: { body: { id: 41, login: 'gitea', full_name: 'Gitea User', avatar_url: 'https://gitea/av', active: true } }, emails: { body: [{ email: 'gitea@example.test', verified: true, primary: true }] } },
    gitee: { userinfo: { body: { id: 42, login: 'gitee', name: 'Gitee User', email: 'gitee@example.test', avatar_url: 'https://gitee/av' } } },
    github: { userinfo: { body: { id: 43, login: 'ghuser', name: 'GH User', avatar_url: 'https://gh/av' } }, emails: { body: [{ email: 'gh@example.test', verified: true, primary: true }] } },
    gitlab: { userinfo: { body: { id: 44, username: 'gl', name: 'GL User', email: 'gl@example.test', avatar_url: 'https://gl/av', confirmed_at: '2020-01-02T03:04:05Z' } } },
    google: { userinfo: { body: { sub: 'g1', name: 'Google User', picture: 'https://g/pic', email: 'google@example.test', email_verified: true } } },
    instagram2: { token: { body: { access_token: 'at-instagram2', permissions: ['instagram_business_basic'] } }, userinfo: { body: { id: 'ig1', user_id: 'ig-user', username: 'iguser', name: 'IG User', profile_picture_url: 'https://ig/pic' } } },
    kakao: { userinfo: { body: { id: 45, properties: { nickname: 'kakao', profile_image: 'https://kakao/img' }, kakao_account: { email: 'kakao@example.test', is_email_verified: true, is_email_valid: true } } } },
    lark: { userinfo: { body: { code: 0, data: { union_id: 'on_1', name: 'Lark User', avatar_url: 'https://lark/av', email: 'lark@example.test' } } } },
    linear: { userinfo: { body: { data: { viewer: { id: 'lin1', displayName: 'lin', name: 'Linear User', email: 'linear@example.test', avatarUrl: 'https://lin/av', active: true } } } } },
    livechat: { userinfo: { body: { account_id: 'lc1', name: 'LC User', email: 'lc@example.test', email_verified: true, avatar_url: 'https://lc/av' } } },
    mailcow: { userinfo: { body: { id: 'mc1', username: 'mc@mail.example.test', email: 'mc@example.test', full_name: 'MC User', active: 1 } } },
    microsoft: { userinfo: { body: { id: 'ms1', displayName: 'MS User', mail: 'ms@example.test', userPrincipalName: 'ms@example.test' } } },
    monday: { userinfo: { body: { data: { me: { id: 'mon1', enabled: true, name: 'Monday User', email: 'monday@example.test', is_verified: true, photo_small: 'https://mon/av' } } } } },
    notion: { userinfo: { body: { object: 'user', id: 'bot1', type: 'bot', bot: { owner: { type: 'user', user: { id: 'n1', name: 'Notion User', avatar_url: 'https://n/av', person: { email: 'notion@example.test' } } }, workspace_name: 'ws' } } } },
    oidc: { userinfo: { body: { sub: 'oidc1', name: 'OIDC User', preferred_username: 'oidcuser', picture: 'https://oidc/pic', email: 'oidc@example.test', email_verified: 'true' } } },
    patreon: { userinfo: { body: { data: { id: 'pat1', attributes: { email: 'pat@example.test', full_name: 'Pat User', vanity: 'pat', image_url: 'https://pat/img', is_email_verified: true } } } } },
    planningcenter: { userinfo: { body: { data: { id: 'pc1', attributes: { status: 'active', name: 'PC User', avatar: 'https://pc/av' } } } } },
    spotify: { userinfo: { body: { id: 'sp1', display_name: 'Spotify User', images: [{ url: 'https://sp/1' }, { url: 'https://sp/2' }], email: 'sp@example.test' } } },
    strava: { userinfo: { body: { id: 46, firstname: 'Stra', lastname: 'Va', username: 'strava', profile: 'https://strava/p' } } },
    trakt: { userinfo: { body: { user: { username: 'trakt', name: 'Trakt User', ids: { slug: 'trakt', uuid: 'tr-uuid' }, images: { avatar: { full: 'https://trakt/av' } } } } } },
    twitch: { userinfo: { body: { data: [{ id: 'tw1', login: 'twitch', display_name: 'Twitch User', email: 'twitch@example.test', profile_image_url: 'https://tw/av' }] } } },
    twitter: { userinfo: { body: { data: { id: 'x1', name: 'X User', username: 'xuser', confirmed_email: 'x@example.test', profile_image_url: 'https://x/av' } } } },
    vk: { token: { type: 'application/x-www-form-urlencoded', body: 'access_token=at-vk&expires_in=0&user_id=5&email=vk@example.test' }, userinfo: { body: { response: [{ id: 47, first_name: 'V', last_name: 'K', screen_name: 'vkuser', photo_max: 'https://vk/p' }] } } },
    wakatime: { userinfo: { body: { data: { id: 'wk1', display_name: 'Waka User', username: 'waka', email: 'waka@example.test', photo: 'https://waka/p', photo_public: true, is_email_confirmed: true } } } },
    yandex: { userinfo: { body: { id: 'ya1', real_name: 'Ya User', login: 'yauser', default_email: 'ya@example.test', is_avatar_empty: false, default_avatar_id: 'av1' } } },
  };
  const names = Object.keys(P);
  await S('create prov', 'POST', '/api/collections', {
    name: 'prov', type: 'auth', createRule: '',
    fields: [{ name: 'name', type: 'text' }, { name: 'username', type: 'text' }, { name: 'avatarUrl', type: 'text' }],
    oauth2: {
      enabled: true,
      mappedFields: { name: 'name', username: 'username', avatarURL: 'avatarUrl' },
      providers: [...names, 'oidc2', 'oidc3'].map((n) => provider(n, n === 'oidc2' || n === 'oidc3' ? { userInfoURL: '' } : n === 'mailcow' ? {} : {})),
    },
  }, (j) => j.oauth2.providers.length);
  await methods('methods prov', 'prov', '?fields=oauth2.providers.name,oauth2.providers.displayName,oauth2.providers.logo,oauth2.providers.authURL,oauth2.providers.codeChallengeMethod');
  let fallback = 0;
  const withEmail = (extra = {}) => ({ ...extra, createData: { email: `fallback${++fallback}@example.test`, ...(extra.createData ?? {}) } });
  for (const n of names) {
    if (!P[n]) continue;
    await showOauth(`provider ${n}`, 'prov', n, fake.code(`p-${n}`, P[n]), withEmail(), undefined, (j) => ({ record: { email: j.record.email, verified: j.record.verified, name: j.record.name, username: j.record.username, avatarUrl: j.record.avatarUrl }, meta: j.meta }));
  }
  // provider edge cases
  const pe = (label, n, sc, extra) => showOauth(`provider ${n} ${label}`, 'prov', n, fake.newCode(sc), withEmail(extra), undefined, (j) => ({ email: j.record.email, verified: j.record.verified, name: j.record.name, username: j.record.username, meta: j.meta }));
  await pe('inactive', 'bitbucket', { userinfo: { body: { uuid: 'bb2', account_status: 'closed' } } });
  await pe('emails 400', 'bitbucket', { userinfo: { body: { uuid: 'bb3', account_status: 'active' } }, emails: { status: 400, body: {} } });
  await pe('emails bad json', 'bitbucket', { userinfo: { body: { uuid: 'bb4', account_status: 'active' } }, emails: { body: '{' } });
  await pe('inactive', 'box', { userinfo: { body: { id: 'box2', status: 'inactive' } } });
  await pe('global name', 'discord', { userinfo: { body: { id: 'd2', username: 'disc2', global_name: 'Disc Two', discriminator: '0', avatar: '', email: 'd2@example.test', verified: false } } });
  await pe('discriminator 0', 'discord', { userinfo: { body: { id: 'd3', username: 'disc3', discriminator: '0' } } });
  await pe('inactive', 'gitea', { userinfo: { body: { id: 48, active: false } } });
  await pe('emails 404', 'gitea', { userinfo: { body: { id: 49, login: 'g49', active: true } } });
  await pe('emails bad json', 'gitea', { userinfo: { body: { id: 50, active: true } }, emails: { body: 'x' } });
  await pe('emails not verified', 'github', { userinfo: { body: { id: 51 } }, emails: { body: [{ email: 'n@example.test', verified: false, primary: true }] } });
  await pe('emails object', 'github', { userinfo: { body: { id: 52 } }, emails: { body: { email: 'n@example.test' } } });
  await pe('not confirmed', 'gitlab', { userinfo: { body: { id: 53, email: 'gl53@example.test', confirmed_at: null } } });
  await pe('confirmed bad date', 'gitlab', { userinfo: { body: { id: 54, email: 'gl54@example.test', confirmed_at: '2020-01-02 03:04:05' } } });
  await pe('confirmed offset', 'gitlab', { userinfo: { body: { id: 55, email: 'gl55@example.test', confirmed_at: '2020-01-02T03:04:05.123+02:00' } } });
  await pe('unverified', 'google', { userinfo: { body: { sub: 'g2', email: 'g2@example.test', email_verified: false } } });
  await pe('verified string', 'google', { userinfo: { body: { sub: 'g3', email: 'g3@example.test', email_verified: 'true' } } });
  await pe('permissions form', 'instagram2', { token: { type: 'application/x-www-form-urlencoded', body: 'access_token=at-ig2&permissions=1.5' }, userinfo: { body: { user_id: 'ig2' } } });
  await pe('permissions form missing', 'instagram2', { token: { type: 'application/x-www-form-urlencoded', body: 'access_token=at-ig3' }, userinfo: { body: { user_id: 'ig3' } } });
  await pe('permissions in user', 'instagram2', { token: { body: { access_token: 'at-ig4', permissions: 'from-token' } }, userinfo: { body: { user_id: 'ig4', permissions: 'from-user' } } });
  await pe('email invalid', 'kakao', { userinfo: { body: { id: 56, kakao_account: { email: 'k56@example.test', is_email_verified: true, is_email_valid: false } } } });
  await pe('inactive', 'linear', { userinfo: { body: { data: { viewer: { id: 'lin2', active: false } } } } });
  await pe('inactive', 'mailcow', { userinfo: { body: { id: 'mc2', active: 0 } } });
  await pe('active string', 'mailcow', { userinfo: { body: { id: 'mc3', active: '1' } } });
  await pe('username plain', 'mailcow', { userinfo: { body: { id: 'mc4', active: 1, username: 'plainuser', email: 'mc4@example.test' } } });
  await pe('disabled', 'monday', { userinfo: { body: { data: { me: { id: 'mon2', enabled: false } } } } });
  await pe('unverified', 'monday', { userinfo: { body: { data: { me: { id: 'mon3', enabled: true, email: 'mon3@example.test', is_verified: false } } } } });
  await pe('email_verified bool', 'oidc', { userinfo: { body: { sub: 'oidc2', email: 'oidc2@example.test', email_verified: true } } });
  await pe('email_verified 1', 'oidc', { userinfo: { body: { sub: 'oidc3', email: 'oidc3@example.test', email_verified: 1 } } });
  await pe('email_verified "1"', 'oidc', { userinfo: { body: { sub: 'oidc4', email: 'oidc4@example.test', email_verified: '1' } } });
  await pe('email_verified "yes"', 'oidc', { userinfo: { body: { sub: 'oidc5', email: 'oidc5@example.test', email_verified: 'yes' } } });
  await pe('email_verified object', 'oidc', { userinfo: { body: { sub: 'oidc6', email: 'oidc6@example.test', email_verified: { a: 1 } } } });
  await pe('sub number', 'oidc', { userinfo: { body: { sub: 7 } } });
  await pe('unverified', 'patreon', { userinfo: { body: { data: { id: 'pat2', attributes: { email: 'pat2@example.test', is_email_verified: false } } } } });
  await pe('Attributes key', 'planningcenter', { userinfo: { body: { data: { id: 'pc2', Attributes: { status: 'active', name: 'PC Two' } } } } });
  await pe('inactive', 'planningcenter', { userinfo: { body: { data: { id: 'pc3', attributes: { status: 'pending' } } } } });
  await pe('no images', 'spotify', { userinfo: { body: { id: 'sp2', display_name: 'S2', images: [] } } });
  await pe('id 0', 'strava', { userinfo: { body: { id: 0, firstname: '', lastname: '' } } });
  await pe('empty data', 'twitch', { userinfo: { body: { data: [] } } });
  await pe('no response', 'vk', { userinfo: { body: { response: [] } } });
  await pe('json token email', 'vk', { token: { body: { access_token: 'at-vk2', email: 'vk2@example.test' } }, userinfo: { body: { response: [{ id: 57, first_name: 'Only' }] } } });
  await pe('json token email number', 'vk', { token: { body: { access_token: 'at-vk3', email: 1000000 } }, userinfo: { body: { response: [{ id: 58 }] } } });
  await pe('form token no email', 'vk', { token: { type: 'application/x-www-form-urlencoded', body: 'access_token=at-vk4' }, userinfo: { body: { response: [{ id: 59 }] } } });
  await pe('private photo', 'wakatime', { userinfo: { body: { data: { id: 'wk2', photo: 'https://waka/p2', photo_public: false, is_email_confirmed: false, email: 'wk2@example.test' } } } });
  await pe('empty avatar', 'yandex', { userinfo: { body: { id: 'ya2', is_avatar_empty: true, default_avatar_id: 'x' } } });

  // Microsoft's id_token email claims (access tokens numbered so runs compare)
  let tokenNo = 0;
  const now = Math.floor(Date.now() / 1000);
  const msTok = (claims, mode) => ({ token: { body: { access_token: 'at-ms-' + (++tokenNo), id_token: fake.sign({ iat: now, ...claims }) } }, userinfo: { body: { id: 'ms-' + mode, displayName: 'MS', mail: 'mail@example.test' } } });
  let claimCase = 0;
  for (const [mode, claims] of [
    ['email', { email: 'claim@example.test' }],
    ['verified_primary_email', { verified_primary_email: 'vpe@example.test', email: 'e@example.test' }],
    ['email_and_xms_edov', { email: 'edov@example.test', xms_edov: true }],
    ['email_and_xms_edov', { email: 'edov2@example.test', xms_edov: '1' }],
    ['email_and_xms_edov', { email: 'edov3@example.test' }],
    ['any_verified', { email: 'any@example.test', xms_edov: true }],
    ['any_verified', { verified_primary_email: 'anyvpe@example.test', email: 'x@example.test', xms_edov: true }],
    ['email', { email: 'future@example.test', iat: now + 3600 }],
    ['email', { email: ['a@example.test'] }],
    ['unknown', { email: 'unknown@example.test' }],
  ]) {
    await S(`microsoft claim ${mode}`, 'PATCH', '/api/collections/prov', { oauth2: { providers: (await api('GET', '/api/collections/prov', undefined, su)).json.oauth2.providers.map((p) => (p.name === 'microsoft' ? { ...p, extra: { idTokenEmailClaim: mode } } : p)) } }, (j) => j.oauth2.providers.find((p) => p.name === 'microsoft').extra);
    await pe(`id_token ${mode} #${++claimCase}`, 'microsoft', msTok(claims, mode));
  }
  await pe('no id_token', 'microsoft', { userinfo: { body: { id: 'ms-noid', mail: 'm@example.test' } } });
  await methods('methods prov microsoft scopes', 'prov', '?fields=oauth2.providers.name,oauth2.providers.authURL');

  // OIDC without a userinfo URL: the id_token (oidc2 checks its signature with jwksURL; oidc3 doesn't)
  const provs = async () => (await api('GET', '/api/collections/prov', undefined, su)).json.oauth2.providers;
  const setExtra = async (name, extra) => S(`set ${name} extra`, 'PATCH', '/api/collections/prov', { oauth2: { providers: (await provs()).map((p) => (p.name === name ? { ...p, extra } : p)) } }, (j) => j.oauth2.providers.find((p) => p.name === name).extra);
  await setExtra('oidc2', { jwksURL: fake.url + '/jwks', issuers: ['https://issuer.example.test', 'https://other.example.test'] });
  const idt = (claims, opts) => ({ token: { body: { access_token: 'at-o-' + (++tokenNo), id_token: fake.sign({ iss: 'https://issuer.example.test', aud: 'client-oidc2', iat: now, exp: now + 600, sub: 'o-sub', email: 'o@example.test', email_verified: true, name: 'O User', ...claims }, opts) } } });
  await pe('RS256', 'oidc2', idt({ sub: 'o1', email: 'o1@example.test' }));
  await pe('RS384', 'oidc2', idt({ sub: 'o2', email: 'o2@example.test' }, { alg: 'RS384' }));
  await pe('RS512', 'oidc2', idt({ sub: 'o3', email: 'o3@example.test' }, { alg: 'RS512' }));
  await pe('PS256', 'oidc2', idt({ sub: 'o4', email: 'o4@example.test' }, { alg: 'PS256' }));
  await pe('EdDSA', 'oidc2', idt({ sub: 'o5', email: 'o5@example.test' }, { alg: 'EdDSA' }));
  await pe('aud array', 'oidc2', idt({ sub: 'o6', aud: ['x', 'client-oidc2'] }));
  await pe('other issuer in list', 'oidc2', idt({ sub: 'o7', iss: 'https://other.example.test' }));
  await pe('wrong issuer', 'oidc2', idt({ sub: 'o8', iss: 'https://evil.example.test' }));
  await pe('wrong aud', 'oidc2', idt({ sub: 'o9', aud: 'someone-else' }));
  await pe('no aud', 'oidc2', idt({ sub: 'o10', aud: undefined }));
  await pe('iat in future', 'oidc2', idt({ sub: 'o11', iat: now + 3600 }));
  await pe('iat in leeway', 'oidc2', idt({ sub: 'o12', iat: now + 120 }));
  await pe('expired', 'oidc2', idt({ sub: 'o13', exp: now - 3600 }));
  await pe('expired in leeway', 'oidc2', idt({ sub: 'o14', exp: now - 120 }));
  await pe('nbf future', 'oidc2', idt({ sub: 'o15', nbf: now + 3600 }));
  await pe('exp string', 'oidc2', idt({ sub: 'o16', exp: String(now + 600) }));
  await pe('forged', 'oidc2', { token: { body: { access_token: 'at-forged', id_token: fake.signForged({ iss: 'https://issuer.example.test', aud: 'client-oidc2', iat: now, sub: 'o17' }) } } });
  await pe('no kid', 'oidc2', idt({ sub: 'o18' }, { kid: null }));
  await pe('unknown kid', 'oidc2', idt({ sub: 'o19' }, { kid: 'nope' }));
  await pe('kid without alg', 'oidc2', idt({ sub: 'o20' }, { kid: 'no-alg' }));
  await pe('alg mismatch', 'oidc2', idt({ sub: 'o21' }, { alg: 'RS256', kid: 'rsa-384' }));
  await pe('alg none', 'oidc2', idt({ sub: 'o22' }, { alg: 'none', kid: 'rsa-1' }));
  await pe('not a jwt', 'oidc2', { token: { body: { access_token: 'at-notjwt', id_token: 'abc.def' } } });
  await pe('id_token number', 'oidc2', { token: { body: { access_token: 'at-idnum', id_token: 5 } } });
  await pe('no id_token', 'oidc2', { token: { body: { access_token: 'at-noid' } } });
  await pe('email_verified missing', 'oidc2', idt({ sub: 'o23', email_verified: undefined }));
  const savedJwks = fake.jwks;
  fake.jwks = { keys: 'x' };
  await pe('jwks bad', 'oidc2', idt({ sub: 'o24' }));
  fake.jwks = savedJwks;
  await setExtra('oidc2', { jwksURL: fake.url + '/missing-jwks' });
  await pe('jwks 404', 'oidc2', idt({ sub: 'o25' }));
  await setExtra('oidc2', { issuers: 'https://issuer.example.test' });
  await pe('issuers string', 'oidc2', idt({ sub: 'o26' }));
  await setExtra('oidc2', { issuers: [] });
  await pe('issuers empty', 'oidc2', idt({ sub: 'o27', iss: 'https://evil.example.test' }));
  await pe('unsigned (no jwksURL)', 'oidc3', { token: { body: { access_token: 'at-o3', id_token: fake.signForged({ aud: 'client-oidc3', iat: now, sub: 'o28', email: 'o28@example.test', email_verified: true }) } } });
  await pe('no iat', 'oidc3', { token: { body: { access_token: 'at-o3b', id_token: fake.sign({ aud: 'client-oidc3', sub: 'o29' }) } } });

  // Apple: the id_token's claims are checked before its signature (which needs Apple's real keys, so it isn't reached)
  const appleTok = (claims) => ({ token: { body: { access_token: 'at-ap-' + (++tokenNo), id_token: fake.sign({ iss: 'https://appleid.apple.com', aud: 'client-apple', iat: now, exp: now + 600, sub: 'ap', ...claims }) } } });
  await pe('no id_token', 'apple', { token: { body: { access_token: 'at-ap0' } } });
  await pe('no exp', 'apple', appleTok({ exp: undefined }));
  await pe('wrong iss', 'apple', appleTok({ iss: 'https://evil' }));
  await pe('wrong aud', 'apple', appleTok({ aud: 'x' }));
  await pe('expired', 'apple', appleTok({ exp: now - 3600 }));

  // --- 7. The OAuth2 redirect page and the "@oauth2" realtime topic ---------------------------------------------
  // PocketBase answers with an HTML page (200 completed, 400 failed). When the browser's IP differs from the IP that
  // opened the realtime connection, it asks for a confirmation first (POST /api/oauth2-redirect/confirm).
  const pageOf = async (res, c) => {
    const text = await res.text();
    await sleep(300);
    const events = c ? c.events.splice(0).map((e) => `${e.event} ${urls(e.data.replaceAll(c.clientId, '<clientId>'))}`) : [];
    const key = /name="key" value="([^"]*)"/.exec(text)?.[1];
    const html = text.replaceAll(c?.clientId ?? '\u0000', '<clientId>').replace(/name="key" value="[^"]*"/, 'name="key" value="<key>"')
      .replace(/<link rel="stylesheet"[^>]*>/, '<link stylesheet>');
    return { status: res.status, type: res.headers.get('content-type'), location: res.headers.get('location'), html, key, keyOk: key === undefined ? undefined : /^[A-Za-z0-9]{50}$/.test(key), events };
  };
  const pages = new Map();
  const showPage = (label, p) => {
    // each distinct page is printed once in full, then by its title
    let html = p.html;
    const title = /<title>(.*)<\/title>/.exec(html)?.[1];
    if (title && html.startsWith('<!DOCTYPE')) {
      if (pages.has(html)) html = `<page "${title}">`;
      else { pages.set(html, true); html = `<page "${title}">\n${html}`; }
    }
    console.log(`${label}: ${p.status} ${p.type} location=${p.location}${p.keyOk === undefined ? '' : ' key ' + (p.keyOk ? 'ok' : 'BAD')} events=${JSON.stringify(p.events)} ${html}`);
    return p;
  };
  const sseClient = async (headers) => {
    const c = await sse(headers);
    const events = [];
    (async () => { for (;;) { const e = await c.next(60_000); if (!e) break; events.push(e); } })();
    return { ...c, events };
  };
  const redirect = async (label, c, method, query, body, headers = {}) => showPage(label, await pageOf(await fetch(srv.url + '/api/oauth2-redirect' + query, {
    method, redirect: 'manual', headers: { ...headers, ...(body instanceof URLSearchParams ? { 'content-type': 'application/x-www-form-urlencoded' } : typeof body === 'string' ? { 'content-type': 'application/json' } : {}) },
    body: body instanceof URLSearchParams ? body.toString() : body,
  }), c));
  const confirm = async (label, c, body, headers = {}, method = 'POST', query = '') => showPage(label, await pageOf(await fetch(srv.url + '/api/oauth2-redirect/confirm' + query, {
    method, redirect: 'manual',
    headers: { ...headers, ...(body instanceof URLSearchParams ? { 'content-type': 'application/x-www-form-urlencoded' } : typeof body === 'string' ? { 'content-type': 'application/json' } : {}) },
    body: body instanceof URLSearchParams ? body.toString() : body,
  }), c));
  const subscribe = async (c, subs, headers = {}) => {
    const r = await api('POST', '/api/realtime', { clientId: c.clientId, subscriptions: subs }, undefined, headers);
    return `${r.status} ${brief(r.json)}`;
  };
  const q = (c, rest = '') => `?state=${c.clientId}${rest}`;

  let c = await sseClient();
  await redirect('redirect GET no params', null, 'GET', '');
  await redirect('redirect GET unknown state', null, 'GET', '?state=nope&code=abc');
  await redirect('redirect POST no params', null, 'POST', '', new URLSearchParams({}));
  await redirect('redirect HEAD', null, 'HEAD', '?state=nope');
  await redirect('redirect PUT', c, 'PUT', q(c, '&code=put'));
  await redirect('redirect, client not subscribed', c, 'GET', q(c, '&code=abc'));
  line('subscribe @oauth2', await subscribe(c, ['@oauth2']));
  await redirect('redirect GET with code', c, 'GET', q(c, '&code=abc&extra=1'));
  await redirect('redirect GET again (unsubscribed)', c, 'GET', q(c, '&code=abc'));
  line('subscribe @oauth2 + posts', await subscribe(c, ['@oauth2', 'posts']));
  await redirect('redirect GET error', c, 'GET', q(c, '&error=access_denied&code=zzz'));
  line('subscribe again', await subscribe(c, ['@oauth2']));
  await redirect('redirect GET no code', c, 'GET', q(c));
  line('subscribe again', await subscribe(c, ['@oauth2']));
  await redirect('redirect GET empty code and error', c, 'GET', q(c, '&code=&error='));
  line('subscribe again', await subscribe(c, ['@oauth2']));
  await redirect('redirect POST form', c, 'POST', '', new URLSearchParams({ state: c.clientId, code: 'form-code', user: JSON.stringify({ name: { firstName: 'Ann', lastName: 'Apple' }, email: 'ann@example.test' }) }));
  line('subscribe again', await subscribe(c, ['@oauth2']));
  await redirect('redirect POST json', c, 'POST', '', JSON.stringify({ state: c.clientId, code: 'json-code', error: '' }));
  line('subscribe again', await subscribe(c, ['@oauth2']));
  await redirect('redirect POST bad json', c, 'POST', '', '{"state":');
  await redirect('redirect POST query only', c, 'POST', q(c, '&code=q'), new URLSearchParams({}));
  await redirect('redirect POST multipart', c, 'POST', '', (() => { const f = new FormData(); f.append('state', c.clientId); f.append('code', 'multi'); return f; })());
  line('subscribe with options', await subscribe(c, ['@oauth2?options={"query":{"a":"1"}}']));
  await redirect('redirect, subscribed with options', c, 'GET', q(c, '&code=opt'));
  c.close();

  // the browser's IP (behind a trusted proxy header) differs from the realtime client's
  await S('trusted proxy', 'PATCH', '/api/settings', { trustedProxy: { headers: ['X-Real-IP'], useLeftmostIP: false } }, (j) => j.trustedProxy);
  const A = { 'X-Real-IP': '10.1.1.1' }, B = { 'X-Real-IP': '10.2.2.2' }, C = { 'X-Real-IP': '10.3.3.3' };
  const fresh = async (headers = A) => { c?.close(); c = await sseClient(headers); await subscribe(c, ['@oauth2'], headers); return c; };
  await fresh();
  line('subscribe from another IP', await subscribe(c, ['@oauth2'], B));
  let p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await confirm('confirm again', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm wrong key', c, new URLSearchParams({ state: c.clientId, key: 'x'.repeat(50) }), B);
  await confirm('confirm right key after wrong', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('cancel (no key)', c, new URLSearchParams({ state: c.clientId }), B);
  await fresh();
  p1 = await redirect('other IP one', c, 'GET', q(c, '&code=one'), undefined, B);
  let p2 = await redirect('other IP two', c, 'GET', q(c, '&code=two'), undefined, B);
  await confirm('confirm second key first', c, new URLSearchParams({ state: c.clientId, key: p2.key }), B);
  await confirm('then the first key', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm from a third IP', c, new URLSearchParams({ state: c.clientId, key: p1.key }), C);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm json', c, JSON.stringify({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm multipart', c, (() => { const f = new FormData(); f.append('state', c.clientId); f.append('key', p1.key); return f; })(), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm other state', c, new URLSearchParams({ state: 'other', key: p1.key }), B);
  await confirm('confirm empty', c, new URLSearchParams({}), B);
  await confirm('confirm key with a space', c, new URLSearchParams({ state: c.clientId, key: ' ' + p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  await confirm('confirm, state and key in query', c, undefined, B, 'POST', '?' + new URLSearchParams({ state: c.clientId, key: p1.key }));
  await redirect('same IP while one is pending', c, 'GET', q(c, '&code=y'), undefined, A);
  await confirm('confirm after the same IP finished', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  await redirect('other IP, error', c, 'GET', q(c, '&error=access_denied'), undefined, B);
  await fresh();
  await redirect('other IP, no code', c, 'GET', q(c), undefined, B);
  await fresh();
  p1 = await redirect('other IP, POST with user', c, 'POST', '', new URLSearchParams({ state: c.clientId, code: 'apple', user: JSON.stringify({ name: { firstName: 'Ann', lastName: 'Apple' } }) }), B);
  await confirm('confirm the POST', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  line('unsubscribe', await subscribe(c, ['posts'], A));
  await confirm('confirm after unsubscribing', c, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  await fresh();
  p1 = await redirect('other IP', c, 'GET', q(c, '&code=abc'), undefined, B);
  c.close();
  await sleep(300);
  await confirm('confirm after the client left', null, new URLSearchParams({ state: c.clientId, key: p1.key }), B);
  c = await sseClient();
  await subscribe(c, ['@oauth2']);
  await redirect('client without proxy header, redirect from B', c, 'GET', q(c, '&code=n'), undefined, B);
  c.close();
  c = null;
  line('subscribe unknown client', brief((await api('POST', '/api/realtime', { clientId: 'nope', subscriptions: [] })).json));
  await S('trusted proxy off', 'PATCH', '/api/settings', { trustedProxy: { headers: [] } }, (j) => j.trustedProxy);
  await fresh(B);
  await redirect('no trusted proxy, redirect from "another" IP', c, 'GET', q(c, '&code=x'), undefined, A);
  c.close();

  // A browser says with Sec-Fetch-Site where a request comes from: a page of another site needs a confirmation too.
  const from = (site) => ({ 'sec-fetch-site': site }), again = async (label, page) => confirm(label, c, new URLSearchParams({ state: c.clientId, key: page.key }));
  for (const site of ['cross-site', 'none', 'same-origin', 'same-site', 'Same-Origin', '']) {
    c = await sseClient(from('cross-site')); // the connection's own header doesn't count
    line(`subscribe, Sec-Fetch-Site "${site}"`, await subscribe(c, ['@oauth2'], from(site)));
    const page = await redirect('its redirect', c, 'GET', q(c, '&code=abc'));
    if (page.key) await again('its confirmation', page);
    c.close();
  }
  c = await sseClient();
  await subscribe(c, ['@oauth2'], from('cross-site'));
  await subscribe(c, ['@oauth2', 'posts'], from('same-site'));
  await redirect('subscribed again from the same site', c, 'GET', q(c, '&code=abc'));
  await subscribe(c, ['posts'], from('cross-site'));
  await subscribe(c, ['@oauth2']);
  await redirect('another site, for another topic', c, 'GET', q(c, '&code=abc'));
  await subscribe(c, ['@oauth2'], from('cross-site'));
  await subscribe(c, ['posts'], from('same-origin'));
  await redirect('another site, then without the topic', c, 'GET', q(c, '&code=abc'));
  await subscribe(c, ['@oauth2'], from('cross-site'));
  await redirect('another site, error', c, 'GET', q(c, '&error=denied'));
  for (let i = 1; i <= 5; i++) {
    await subscribe(c, ['@oauth2'], from('cross-site'));
    await again(`confirmation ${i} of one client`, await redirect('another site', c, 'GET', q(c, `&code=abc${i}`)));
  }
  c.close();

  // Apple's name from the redirect reaches auth-with-oauth2 only through Apple's real keys, so it isn't probed here.

  // --- 8. The SDK's all-in-one flow ------------------------------------------------------------------------------
  const pb = new PocketBase(srv.url);
  fake.nextCode = fake.code('sdk-1', { ...gh(3701, 'sdk'), ...ghEmail('sdk@example.test') });
  let opened = '';
  try {
    const auth = await pb.collection('members').authWithOAuth2({
      provider: 'github',
      createData: { fullName: 'From SDK' },
      urlCallback: async (url) => { opened = url; const r = await fetch(url); await r.text(); },
    });
    const u = new URL(opened);
    line('sdk authWithOAuth2', { opened: urls(u.origin + u.pathname), params: [...u.searchParams.keys()].sort(), redirect: urls(u.searchParams.get('redirect_uri')), record: auth.record, meta: sortKeys(auth.meta) });
  } catch (e) {
    line('sdk authWithOAuth2', `error ${e.status} ${brief(e.response)} ${e.message}`);
  }
  flushLog('sdk authWithOAuth2');
  fake.authorizeError = 'access_denied';
  try {
    await pb.collection('members').authWithOAuth2({ provider: 'github', urlCallback: async (url) => { await (await fetch(url)).text(); } });
    line('sdk authWithOAuth2 denied', 'no error');
  } catch (e) {
    line('sdk authWithOAuth2 denied', `error ${e.status} ${brief(e.response)} ${e.message}`);
  }
  fake.authorizeError = undefined;
  flushLog('sdk authWithOAuth2 denied');
  pb.realtime.unsubscribe();
} finally {
  await fake.stop();
  if (process.env.PROBE_SERVER_LOG) process.stderr.write(srv.log());
  await srv.stop();
}
process.exit(0);
