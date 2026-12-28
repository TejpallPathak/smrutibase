// Sign-in and what follows it: passwords, tokens of every kind in every place, one-time passwords, password and email changes,
// impersonation, and random options of the auth collection.
import { makeApp, sorted } from '../lib.mjs';

export async function prepare(p, r) {
  await makeApp(p, r);
  p.saved = { pb: {}, sb: {} };
  for (const s of [p.pb, p.sb]) p.saved[s.kind] = { ...s.tokens, none: '', wrong: 'x.y.z' };
}
const bases = '/api/collections/users';
export async function step(p, r) {
  const u = r.pick(p.users), token = r.pick(['su', 'ann', 'bob', 'cat', 'none', 'wrong', 'file', 'imp', 'old']);
  const auth = (s) => ({ authorization: p.saved[s.kind][token] ?? '' });
  const identity = () => r.pick([u.email, u.email.toUpperCase(), u.id, u.name, '', 5, null, 'nobody@example.test', ' ' + u.email]), secret = () => r.pick([u.password, u.password, 'wrong', '', null, 5, u.password + ' ', u.password.toUpperCase()]);
  const keep = (name, x) => { for (const s of [p.pb, p.sb]) { try { const t = JSON.parse(x[s.kind].text).token; if (t) p.saved[s.kind][name] = t; } catch { /* no token */ } } };
  const q = r.pick(['', '', '?expand=x', '?fields=token', '?fields=record.id,token', '?expand=docs_via_own&fields=record.expand']);
  const own = (s) => p.saved[s.kind][r.pick(['ann'])];
  const act = r.pick(['password', 'password', 'password', 'refresh', 'refresh', 'methods', 'otp', 'otpauth', 'verify', 'confirm', 'reset', 'confirmReset', 'email', 'confirmEmail', 'impersonate', 'filetoken', 'view', 'update', 'options', 'list', 'create', 'manage', 'oauth', 'superusers']);
  const send = (request, note) => p.send({ headers: auth, ...request }, { note: `${note ?? act} with ${token}: ${request.method ?? 'GET'} ${request.path} ${JSON.stringify(typeof request.body === 'function' ? '(token)' : request.body)} | options ${JSON.stringify(p.options)}`, normal: /fields=/.test(String(request.path)) ? sorted : undefined });
  const of = (kind) => { const k = r.chance(0.5) ? token : kind; return (s) => ({ token: p.saved[s.kind][k] }); };
  switch (act) {
    case 'password': { const x = await send({ method: 'POST', path: `${bases}/auth-with-password${q}`, body: { identity: identity(), password: secret(), ...(r.chance(0.2) && { identityField: r.pick(['email', 'name', 'id', 'nope', '', 5]) }) }, headers: r.chance(0.7) ? {} : auth }); if (x.pb.status === 200 && !q.includes('fields=record')) keep('old', x); break; }
    case 'refresh': { const x = await send({ method: 'POST', path: `${r.pick([bases, bases, '/api/collections/docs', '/api/collections/_superusers'])}/auth-refresh${q}` }); if (x.pb.status === 200) keep('old', x); break; }
    case 'methods': await send({ path: `${r.pick([bases, '/api/collections/_superusers', '/api/collections/docs'])}/auth-methods${r.pick(['', '?fields=mfa,otp'])}` }); break;
    case 'otp': await send({ method: 'POST', path: `${bases}/request-otp`, body: { email: r.pick([identity(), 'nobody@example.test']) }, headers: {} }); break;
    case 'otpauth': await send({ method: 'POST', path: `${bases}/auth-with-otp`, body: { otpId: r.pick(['nope', '', null, 'fuzznope0000000']), password: r.pick(['12345678', '', 5]) } }); break;
    case 'verify': await send({ method: 'POST', path: `${bases}/request-verification`, body: { email: r.pick(['nobody@example.test', '', 5, 'x', p.users[0].email]) } }); break;
    case 'confirm': await send({ method: 'POST', path: `${bases}/confirm-verification`, body: of('old') }); break;
    case 'reset': await send({ method: 'POST', path: `${bases}/request-password-reset`, body: { email: r.pick(['nobody@example.test', '', null, 'x']) } }); break;
    case 'confirmReset': { const pass = [r.pick(['newpass123', 'x', '', null]), r.pick(['newpass123', 'other', ''])]; await send({ method: 'POST', path: `${bases}/confirm-password-reset`, body: (s) => ({ token: p.saved[s.kind][token], password: pass[0], passwordConfirm: pass[1] }) }); break; }
    case 'email': await send({ method: 'POST', path: `${bases}/request-email-change`, body: { newEmail: r.pick(['', 'x', p.users[1].email, 5, null]) } }); break;
    case 'confirmEmail': { const pass = r.pick([u.password, 'x', '']); await send({ method: 'POST', path: `${bases}/confirm-email-change`, body: (s) => ({ token: p.saved[s.kind][token], password: pass }) }); break; }
    case 'impersonate': { const x = await send({ method: 'POST', path: `${bases}/impersonate/${r.pick([u.id, 'nope'])}${q}`, body: r.pick([{}, { duration: 100 }, { duration: -1 }, { duration: 'x' }, { duration: 1.5 }, { duration: 1e30 }, undefined]) }); if (x.pb.status === 200) keep('imp', x); break; }
    case 'filetoken': { const x = await send({ method: 'POST', path: '/api/files/token' }); if (x.pb.status === 200) keep('file', x); break; }
    case 'view': await send({ path: `${bases}/records/${r.pick([u.id, 'nope'])}${q}` }); break;
    case 'list': await send({ path: `${bases}/records${r.pick(['', "?filter=email~'example'", '?sort=-email', "?filter=verified=true", '?fields=id,email', "?filter=password!=''", "?filter=tokenKey!=''", "?filter=emailVisibility=true%26%26email='ann@example.test'"])}` }); break;
    case 'update': await send({ method: 'PATCH', path: `${bases}/records/${u.id}`, body: r.pick([{ name: r.pick(['x', '', 5]) }, { email: 'x@example.test' }, { verified: r.chance(0.5) }, { password: 'newpass123' }, { password: 'newpass123', passwordConfirm: 'newpass123' }, { oldPassword: 'wrong', password: 'newpass123', passwordConfirm: 'newpass123' }, { oldPassword: u.password, password: 'x', passwordConfirm: 'x' }, { emailVisibility: r.chance(0.5) }, { tokenKey: 'x' }, { id: 'x' }, {}, { avatar: 'x' }]) }); break;
    case 'create': { const id = r.id(); const x = await send({ method: 'POST', path: `${bases}/records`, body: { id, email: r.pick([`${id}@example.test`, p.users[0].email, '', 'x', undefined]), password: r.pick(['long-enough', 'short', '', undefined]), passwordConfirm: r.pick(['long-enough', 'short', 'other', undefined]), ...(r.chance(0.3) && { verified: true }), ...(r.chance(0.3) && { emailVisibility: true }), ...(r.chance(0.1) && { tokenKey: 'x'.repeat(40) }) } }); if (x.pb.status < 300 || x.sb.status < 300) await p.send({ method: 'DELETE', path: `${bases}/records/${id}`, as: 'su' }); break; }
    case 'manage': await p.send({ method: 'PATCH', path: bases, as: 'su', body: { manageRule: r.pick([null, "@request.auth.name = 'ann'", '']) } }); break;
    case 'oauth': await send({ method: 'POST', path: `${bases}/auth-with-oauth2`, body: r.pick([{ provider: 'google', code: 'x', redirectURL: 'x' }, { provider: 'nope' }, {}, { provider: 5 }, { provider: 'google', code: '', codeVerifier: 'x', redirectURL: 'http://x' }]) }); break;
    case 'superusers': await send({ path: `/api/collections/_superusers/records${r.pick(['', '/nope'])}` }); break;
    default: { // options of the collection
      p.options = r.pick([{ passwordAuth: { enabled: r.chance(0.8), identityFields: r.pick([['email'], ['email'], ['name'], [], ['nope'], ['id'], ['email', 'email']]) } }, { authRule: r.pick([null, '', 'verified = true', "name = 'ann'", 'nope = 1']) }, { otp: { enabled: r.chance(0.5), duration: r.pick([180, 5, 0, -1, 100000]), length: r.pick([8, 3, 4, 0]) } }, { mfa: { enabled: r.chance(0.3), duration: r.pick([1800, 5, 0]), rule: r.pick(['', "name = 'bob'", 'nope=1']) } }, { authToken: { duration: r.pick([3600, 5, 10, 0, 1e9]) } }, { authAlert: { enabled: false } }, { passwordAuth: null }, { oauth2: { enabled: true, providers: [] } }, { oauth2: { enabled: true, providers: [{ name: r.pick(['google', 'nope', 'github']), clientId: r.pick(['x', '']), clientSecret: 'y' }] } }]);
      await p.send({ method: 'PATCH', path: bases, as: 'su', body: p.options }, { note: `options ${JSON.stringify(p.options)}` });
      if (r.chance(0.6)) { p.options = undefined; await p.send({ method: 'PATCH', path: bases, as: 'su', body: { passwordAuth: { enabled: true, identityFields: ['email'] }, authRule: '', otp: { enabled: false, duration: 180, length: 8 }, mfa: { enabled: false, duration: 1800, rule: '' }, authToken: { duration: 604800 }, authAlert: { enabled: false }, oauth2: { enabled: false, providers: [] } } }); }
    }
  }
}
