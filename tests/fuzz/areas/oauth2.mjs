// OAuth2 sign-in with every provider, whose answers are random: tokens, user data with values of every kind, wrong types and
// status codes; new users, linked ones and data given with them. What each server asks the provider is compared too.
import { startOAuth2 } from '../../lib/oauth2.mjs';
import { makeApp, sorted, texts } from '../lib.mjs';

let fake;
export const cleanup = () => fake?.stop();
const base = '/api/collections/users';
export const share = 0.5;
export async function prepare(p, r) {
  await makeApp(p, r); fake = await startOAuth2();
  p.names = JSON.parse((await p.send({ path: '/api/collections/meta/oauth2-providers', as: 'su' })).pb.text).map((x) => x.name);
}
const values = ['abc', '', 5, 0, 1.5, true, false, null, [], ['a'], {}, { a: 1 }, 'ü😀', '12345', 1e21, 12345678901234567890, 'a@example.test'];
/** User data with the names that the providers read, most of it as they send it. */
function info(r, id) {
  const text = () => r.pick([...texts.slice(0, 8), 'Ann Bee']), email = `${id}@oauth.test`, odd = (v) => (r.chance(0.1) ? r.pick(values) : v), o = {};
  const all = { id, sub: id, uid: id, uuid: id, user_id: id, open_id: id, accountId: id, name: text(), login: 'ann', username: 'ann_b', preferred_username: 'pref', display_name: text(), displayName: text(), given_name: 'A', family_name: 'B', email, mail: email, userPrincipalName: email, email_verified: true, verified_email: true, verified: true, is_email_verified: true, emailVerified: true, picture: 'http://127.0.0.1:1/a.png', avatar_url: '', avatar: 'a1', profile_image_url: '', html_url: 'x', global_name: text(), discriminator: '0', nickname: 'nick', first_name: 'F', last_name: 'L', default_email: email, state: 'active', confirmed_at: '2024-01-01', bot: { owner: { type: 'person', user: { id, name: text(), person: { email } } } }, data: r.chance(0.5) ? { id, open_id: id, name: text(), email, attributes: { email, full_name: text(), is_email_verified: true }, user: { open_id: id, union_id: id, display_name: text() }, username: 'dn' } : [{ id, login: 'ann', display_name: text(), email }], response: [{ id, first_name: 'F', last_name: 'L', screen_name: 's' }, ], kakao_account: { email, is_email_verified: true, is_email_valid: true, profile: { nickname: 'n', profile_image_url: '' }, profile_nickname_needs_agreement: false }, properties: { nickname: 'n' }, user: { ids: { slug: id, uuid: id }, username: 'u', name: text(), images: { avatar: { full: '' } }, private: false, email, id }, account: { uuid: id }, displayname: text(), groups: ['a'], _id: id, images: [{ url: '', width: 5 }], links: { avatar: { href: '' } }, status: 1 };
  for (const [k, v] of Object.entries(all)) if (r.chance(0.92)) o[k] = odd(v);
  return r.of([20, o], [0.5, () => r.pick(values)], [0.5, []]);
}
/** The pictures of Discord's and Yandex's users have an address of theirs, whatever the fake provider says: nobody loads those. */
export const mapping = (r, name) => ({ ...r.pick([{}, { name: 'name' }, { name: 'name', username: 'name' }, { id: 'name' }]), avatarURL: /^(discord|yandex)$/.test(name) ? '' : 'avatar' });
export async function step(p, r) {
  const name = r.pick(p.names), id = r.pick(['1', '77', r.id()]), at = fake.endpoints(name), body = info(r, id);
  const config = { name, clientId: 'cid', clientSecret: 'secret', ...at, displayName: r.pick(['', 'Mine']), pkce: r.pick([null, true, false]), extra: r.pick([undefined, {}, { jwksURL: `${fake.url}/jwks`, issuers: [fake.url] }, { x: 1 }]) };
  await p.send({ method: 'PATCH', path: base, as: 'su', body: { oauth2: { enabled: true, mappedFields: mapping(r, name), providers: [config] } } }, { note: `provider ${name} ${JSON.stringify(config.extra)}` });
  const claims = { iss: fake.url, aud: 'cid', sub: id, exp: Math.floor(Date.now() / 1000) + r.pick([3600, -100]), iat: Math.floor(Date.now() / 1000), name: 'Claim', email: `${id}@oauth.test`, email_verified: r.pick([true, 'true', false, null, 1]), ...(r.chance(0.1) && { aud: 'other' }), ...(r.chance(0.1) && { iss: 'x' }) };
  const idToken = r.of([3, () => fake.sign(claims, { alg: r.pick(['RS256', 'EdDSA', 'PS256', 'RS512']) })], [1, () => fake.sign(claims, { alg: 'none' })], [0.5, 'x.y.z'], [2, undefined]);
  const scenario = { userinfo: { status: r.of([12, 200], [0.5, 401], [0.5, 500], [0.5, 204]), body: r.of([14, body], [0.5, '{"id":1'], [0.5, ''], [0.5, '{"id":"a","id":"b"}']) }, emails: r.pick([undefined, { status: 200, body: [{ email: `${id}@mails.test`, primary: true, verified: true, is_confirmed: true, is_primary: true }] }, { status: 200, body: { values: [{ email: `${id}@v.test`, is_primary: true, is_confirmed: true }] } }, { status: 500, body: 'x' }]),
    token: r.of([8, () => ({ body: { access_token: `at${r.id()}`, token_type: r.pick(['Bearer', 'bearer', '', 'mac']), refresh_token: r.pick(['rt', '', 5]), expires_in: r.pick([3600, '3600', 0, -5, 1.5, null, 'x', 1e12]), id_token: idToken, scope: 'a' } })], [1, { type: 'application/x-www-form-urlencoded', body: `access_token=form${id}&token_type=bearer&expires_in=60` }], [0.5, { status: 400, body: { error: 'invalid_grant', error_description: 'gone "é"', error_uri: 'u' } }], [0.4, { status: 200, body: { error: 'x' } }], [0.4, { status: 200, body: '{' }], [0.4, { status: 500, type: 'text/html', body: '<h1>no</h1>' }], [0.3, { body: {} }]), paramsOnly: r.chance(0.1) };
  const code = fake.newCode(scenario), as = r.pick([undefined, undefined, 'ann', 'su']);
  fake.log.length = 0; const asked = {};
  const request = { method: 'POST', path: `${base}/auth-with-oauth2${r.pick(['', '', '?expand=x', '?fields=meta', '?fields=record'])}`, as, body: { provider: r.chance(0.97) ? name : 'nope', code, codeVerifier: r.pick(['v', '', 'v'.repeat(43)]), redirectURL: r.pick(['http://127.0.0.1/r', 'x']), ...(r.chance(0.4) && { createData: r.pick([{ name: 'given' }, { name: 5, nope: 1 }, { password: 'long-enough-1' }, { email: 'given@example.test' }, { id: r.id(), name: 'x' }, { verified: true }, null, { avatar: 'x' }]) }) } };
  // one after the other: the provider's log says who asked
  const answers = {}; for (const s of [p.pb, p.sb]) { answers[s.kind] = await p.ask(s, request); asked[s.kind] = fake.log.splice(0).map((e) => `${e.method} ${e.path} ct=${e.contentType} auth=${e.authorization} accept=${e.accept} ${e.body} -> ${e.status}`).join('\n'); }
  p.count++;
  const hide = (s, t) => p.mask(s, t).replaceAll(fake.url, '<fake>').replace(/"expiry":"[^"]*"/g, '"expiry":"#"').replace(/c-[0-9a-f]{12}/g, '<code>').replace(/("avatar":")\w+?(_\w{10}|_<random>)(\.\w+)?"/g, '$1<random>"');
  const [a, b] = [p.pb, p.sb].map((s) => `${answers[s.kind].status} ${hide(s, sorted(answers[s.kind].text))}`), note = `${name} as ${as} ${JSON.stringify(request.body)} ${request.path} answers ${JSON.stringify(scenario).slice(0, 1500)}`;
  if (a !== b) p.differs(note, a, b, request); if (asked.pb !== asked.sb) p.differs(`what was asked: ${note}`, `200 ${asked.pb}`, `200 ${asked.sb}`, request, `asked ${name}`);
  await p.send({ path: '/api/collections/_externalAuths/records?sort=provider,providerId&perPage=200&fields=provider,providerId,recordRef', as: 'su' }, { note: `linked after ${note}`, normal: (t) => { try { return JSON.stringify(JSON.parse(t).items.map((x) => `${x.provider} ${/^<id/.test(x.providerId) ? '<id>' : x.providerId} ${p.fixed.has(x.recordRef)}`)); } catch { return t; } } });
  if (r.chance(0.3)) for (const s of [p.pb, p.sb]) { const all = JSON.parse((await p.ask(s, { path: `${base}/records?perPage=200`, as: 'su' })).text).items.filter((x) => !p.users.some((u) => u.id === x.id)); for (const x of all) await p.ask(s, { method: 'DELETE', path: `${base}/records/${x.id}`, as: 'su' }); }
}
