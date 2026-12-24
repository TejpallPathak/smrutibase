// A fake OAuth2 / OpenID Connect provider for tests. Every provider a server is configured with can point at it, with
// its own path prefix: authURL `${fake.url}/<name>/authorize`, tokenURL `${fake.url}/<name>/token`, userInfoURL
// `${fake.url}/<name>/userinfo` (and `.../userinfo/emails` for GitHub, Gitea and Bitbucket).
// What each step answers is chosen by the authorization code: `fake.code(code, scenario)` registers one.
//   scenario.token:    { status = 200, type = 'application/json', body } where body is an object (sent as JSON) or a
//                      string; the default is { access_token: 'at-<code>', token_type: 'Bearer', refresh_token:
//                      'rt-<code>', expires_in: 3600 }
//   scenario.paramsOnly: true answers 401 when the client id/secret come in an Authorization header (so a client has
//                      to retry with them in the form, as x/oauth2 does)
//   scenario.userinfo: { status = 200, type = 'application/json', body }
//   scenario.emails:   { status = 200, type = 'application/json', body } for `<userinfo>/emails`
// GET /<name>/authorize redirects to redirect_uri with `code` (fake.nextCode, default 'code-1') and the given state.
// GET /jwks serves fake.jwks (an RSA and an Ed25519 key by default); fake.sign(claims, { alg, kid }) makes JWTs.
// Every request is logged: fake.log entries have method, path, contentType, authorization, accept and body.
import { constants, generateKeyPairSync, randomBytes, sign as cryptoSign } from 'node:crypto';
import { createServer } from 'node:http';

const b64url = (buf) => Buffer.from(buf).toString('base64url');

export async function startOAuth2() {
  const rsa = generateKeyPairSync('rsa', { modulusLength: 2048 });
  const ed = generateKeyPairSync('ed25519');
  const rsaJwk = rsa.publicKey.export({ format: 'jwk' });
  const edJwk = ed.publicKey.export({ format: 'jwk' });
  const codes = new Map();
  const log = [];
  const state = {
    nextCode: 'code-1',
    jwks: {
      keys: [
        { kty: 'RSA', kid: 'rsa-1', use: 'sig', alg: 'RS256', n: rsaJwk.n, e: rsaJwk.e },
        { kty: 'RSA', kid: 'rsa-384', use: 'sig', alg: 'RS384', n: rsaJwk.n, e: rsaJwk.e },
        { kty: 'RSA', kid: 'rsa-512', use: 'sig', alg: 'RS512', n: rsaJwk.n, e: rsaJwk.e },
        { kty: 'RSA', kid: 'ps-256', use: 'sig', alg: 'PS256', n: rsaJwk.n, e: rsaJwk.e },
        { kty: 'OKP', kid: 'ed-1', use: 'sig', alg: 'EdDSA', crv: 'Ed25519', x: edJwk.x },
        { kty: 'RSA', kid: 'no-alg', use: 'sig', n: rsaJwk.n, e: rsaJwk.e },
      ],
    },
  };

  const server = createServer(async (req, res) => {
    const chunks = [];
    for await (const c of req) chunks.push(c);
    const body = Buffer.concat(chunks).toString('utf8');
    const u = new URL(req.url, 'http://x');
    const entry = {
      method: req.method,
      path: u.pathname + u.search,
      contentType: req.headers['content-type'] ?? '',
      authorization: decodeAuth(req.headers.authorization),
      accept: req.headers.accept ?? '',
      body,
    };
    for (const h of ['notion-version', 'trakt-api-key', 'trakt-api-version', 'client-id']) if (req.headers[h]) entry[h] = req.headers[h];
    log.push(entry);
    const send = (status, type, out, headers = {}) => {
      entry.status = status;
      res.writeHead(status, { ...(type ? { 'content-type': type } : {}), ...headers });
      res.end(out);
    };
    const reply = (spec, fallback) => {
      const s = { status: 200, type: 'application/json', ...(spec ?? {}) };
      const b = 'body' in s ? s.body : fallback;
      send(s.status, s.type, typeof b === 'string' ? b : JSON.stringify(b));
    };

    try {
      if (u.pathname === '/jwks') return reply({ body: state.jwks });
      if (u.pathname.endsWith('/authorize')) {
        const redirect = u.searchParams.get('redirect_uri');
        if (!redirect) return send(400, 'text/plain', 'missing redirect_uri');
        const target = new URL(redirect);
        if (state.authorizeError) target.searchParams.set('error', state.authorizeError);
        else target.searchParams.set('code', state.nextCode);
        target.searchParams.set('state', u.searchParams.get('state') ?? '');
        return send(302, '', '', { location: target.toString() });
      }
      if (u.pathname.endsWith('/token') && req.method === 'POST') {
        const form = new URLSearchParams(body);
        const code = form.get('code') ?? '';
        const sc = codes.get(code);
        if (!sc) return reply({ status: 400 }, { error: 'invalid_grant', error_description: 'unknown code' });
        if (sc.paramsOnly && req.headers.authorization) return reply({ status: 401 }, { error: 'invalid_client' });
        return reply(sc.token, { access_token: `at-${code}`, token_type: 'Bearer', refresh_token: `rt-${code}`, expires_in: 3600 });
      }
      if (u.pathname.includes('/userinfo')) {
        const token = String(req.headers.authorization ?? '').replace(/^\S+\s+/, '');
        const sc = [...codes.entries()].find(([code, s]) => accessToken(code, s) === token)?.[1];
        if (!sc) return reply({ status: 401 }, { message: 'bad token' });
        if (u.pathname.endsWith('/emails')) return reply(sc.emails ?? { status: 404 }, { message: 'Not Found' });
        return reply(sc.userinfo, {});
      }
      send(404, 'text/plain', 'not found');
    } catch (e) {
      send(500, 'text/plain', String(e?.stack ?? e));
    }
  });
  await new Promise((r) => server.listen(0, '127.0.0.1', r));
  const url = `http://127.0.0.1:${server.address().port}`;

  /** A JWT signed with the fake's keys: alg RS256/RS384/RS512 (key rsa-1/rsa-384/rsa-512), PS256, EdDSA, or 'none'. */
  function signJwt(claims, { alg = 'RS256', kid, header = {} } = {}) {
    const kidFor = { RS256: 'rsa-1', RS384: 'rsa-384', RS512: 'rsa-512', PS256: 'ps-256', EdDSA: 'ed-1' };
    const h = { alg, typ: 'JWT', ...(kid === null ? {} : { kid: kid ?? kidFor[alg] }), ...header };
    const input = `${b64url(JSON.stringify(h))}.${b64url(JSON.stringify(claims))}`;
    let sig;
    if (alg === 'none') sig = Buffer.alloc(0);
    else if (alg === 'EdDSA') sig = cryptoSign(null, Buffer.from(input), ed.privateKey);
    else if (alg === 'PS256') sig = cryptoSign('sha256', Buffer.from(input), { key: rsa.privateKey, padding: constants.RSA_PKCS1_PSS_PADDING, saltLength: 32 });
    else sig = cryptoSign({ RS256: 'sha256', RS384: 'sha384', RS512: 'sha512' }[alg], Buffer.from(input), rsa.privateKey);
    return `${input}.${b64url(sig)}`;
  }

  /** The same claims signed by a different RSA key (a forged token). */
  function signForged(claims, { kid = 'rsa-1' } = {}) {
    const other = generateKeyPairSync('rsa', { modulusLength: 2048 });
    const input = `${b64url(JSON.stringify({ alg: 'RS256', typ: 'JWT', kid }))}.${b64url(JSON.stringify(claims))}`;
    return `${input}.${b64url(cryptoSign('sha256', Buffer.from(input), other.privateKey))}`;
  }

  return {
    url,
    log,
    get nextCode() { return state.nextCode; },
    set nextCode(v) { state.nextCode = v; },
    get authorizeError() { return state.authorizeError; },
    set authorizeError(v) { state.authorizeError = v; },
    get jwks() { return state.jwks; },
    set jwks(v) { state.jwks = v; },
    code(code, scenario = {}) { codes.set(code, scenario); return code; },
    /** A fresh unique code with the scenario. */
    newCode(scenario = {}) { const c = 'c-' + randomBytes(6).toString('hex'); codes.set(c, scenario); return c; },
    sign: signJwt,
    signForged,
    endpoints: (name) => ({ authURL: `${url}/${name}/authorize`, tokenURL: `${url}/${name}/token`, userInfoURL: `${url}/${name}/userinfo` }),
    stop: () => new Promise((r) => { server.closeAllConnections?.(); server.close(() => r()); }),
  };
}

/** The access token a scenario's token endpoint hands out. */
function accessToken(code, scenario) {
  const body = scenario.token?.body;
  if (body === undefined) return `at-${code}`;
  if (typeof body === 'object') return body?.access_token;
  try { return JSON.parse(body)?.access_token; } catch { return new URLSearchParams(body).get('access_token'); }
}

function decodeAuth(h) {
  if (!h) return '';
  const m = /^Basic\s+(.+)$/i.exec(h);
  return m ? 'Basic ' + Buffer.from(m[1], 'base64').toString('utf8') : h;
}
