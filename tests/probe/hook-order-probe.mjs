// Probe: the order of PocketBase's model, record and collection hooks (onModel* / onRecord* / onCollection*) for record
// and collection saves and deletes, and of the settings saves (onSettingsReload).
// PocketBase gets a pb_hooks file that logs every hook; SmrutiBase runs as tests/hookorder, a small C# host that
// binds the same hooks on the library (built here first). Each handler logs, then calls next().
// Prints one block per API call with the hooks it fired, so `pb` and `sb` outputs can be diffed.
// Request logs (`_logs`) are left out: PocketBase saves them as models too, in the background.
// Usage: node tests/probe/hook-order-probe.mjs [pb|sb]
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { root, startServer } from '../lib/servers.mjs';
import { startSmtp } from '../lib/smtp.mjs';

const kind = process.argv[2] ?? 'pb';
const actions = ['Validate', 'Create', 'CreateExecute', 'AfterCreateSuccess', 'AfterCreateError', 'Update', 'UpdateExecute',
  'AfterUpdateSuccess', 'AfterUpdateError', 'Delete', 'DeleteExecute', 'AfterDeleteSuccess', 'AfterDeleteError'];

const extraArgs = [];
let hooksDir = null;
if (kind === 'pb') {
  // Every handler is self-contained: PocketBase runs each one in its own isolated JS context.
  const lines = [];
  for (const a of actions) {
    const err = a.endsWith('Error') ? ' + " err"' : '';
    lines.push(`onModel${a}((e) => { console.log("HOOK onModel${a} " + e.model.tableName() + " new=" + e.model.isNew()${err}); e.next(); });`);
    lines.push(`onRecord${a}((e) => { console.log("HOOK onRecord${a} " + e.record.collection().name + " new=" + e.record.isNew()${err}); e.next(); });`);
    lines.push(`onCollection${a}((e) => { console.log("HOOK onCollection${a} " + e.collection.name + " new=" + e.collection.isNew()${err}); e.next(); });`);
  }
  lines.push('onSettingsReload((e) => { console.log("HOOK onSettingsReload settings reload"); e.next(); });');
  // The temp folder is .pb_temp_to_delete in PocketBase and .sb_temp in SmrutiBase (the sb prefix, D6): both print <temp>.
  lines.push('onBackupCreate((e) => { console.log("HOOK onBackupCreate backup named=" + (e.name !== "") + " exclude=" + e.exclude.map((x) => x === ".pb_temp_to_delete" ? "<temp>" : x).join(",")); e.next(); });');
  lines.push('onMailerSend((e) => { console.log("HOOK onMailerSend mail to=" + e.message.to.length); e.next(); });');
  for (const m of ['AuthAlert', 'PasswordReset', 'Verification', 'EmailChange', 'OTP']) {
    lines.push(`onMailerRecord${m}Send((e) => { console.log("HOOK onMailerRecord${m}Send " + e.record.collection().name + " meta=" + Object.keys(e.meta).sort().join(",")); e.next(); });`);
  }
  hooksDir = mkdtempSync(join(tmpdir(), 'hook-order-'));
  writeFileSync(join(hooksDir, 'order.pb.js'), lines.join('\n') + '\n');
  extraArgs.push(`--hooksDir=${hooksDir}`);
} else {
  const build = spawnSync('dotnet', ['build', join(root, 'tests', 'hookorder'), '-c', 'Release', '-v', 'q', '-nologo'], { encoding: 'utf8' });
  if (build.status !== 0) throw new Error(`building tests/hookorder failed:\n${build.stdout}${build.stderr}`);
  process.env.SMRUTIBASE_EXE = join(root, 'tests', 'hookorder', 'bin', 'Release', 'net11.0', 'hookorder' + (process.platform === 'win32' ? '.exe' : ''));
}

const srv = await startServer(kind, { extraArgs });
let seen = 0;
const hooks = () => {
  const out = srv.log();
  const fresh = out.slice(seen);
  seen = out.length;
  return [...fresh.matchAll(/HOOK (\S+) (\S+) (.*)$/gm)].filter((m) => m[2] !== '_logs').map((m) => `  ${m[1]} ${m[2]} ${m[3].trim()}`);
};
const pause = () => new Promise((r) => setTimeout(r, 300));

try {
  const su = new PocketBase(srv.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(srv.email, srv.password);
  await su.settings.update({ batch: { enabled: true, maxRequests: 50, timeout: 3, maxBodySize: 0 } });
  const open = { listRule: '', viewRule: '', createRule: '', updateRule: '', deleteRule: '' };
  const text = (name, extra = {}) => ({ name, type: 'text', ...extra });
  const parent = await su.collections.create({ name: 'hparent', type: 'base', ...open, fields: [text('name')] });
  const rel = (extra) => ({ name: 'parent', type: 'relation', collectionId: parent.id, maxSelect: 1, ...extra });
  await su.collections.create({ name: 'hchild', type: 'base', ...open, fields: [text('title', { required: true }), rel({ required: true, cascadeDelete: true })] });
  await su.collections.create({ name: 'hlink', type: 'base', ...open, fields: [text('title'), rel({})] });
  await su.collections.create({ name: 'hreq', type: 'base', ...open, fields: [text('title'), rel({ required: true })] });
  const superuserId = su.authStore.record.id;
  await pause();
  hooks(); // forget the set-up

  const step = async (label, fn) => {
    let result;
    try { result = await fn(); result = 'ok'; }
    catch (e) { result = `error ${e.status}`; }
    await pause();
    console.log(`${label}: ${result}`);
    for (const line of hooks()) console.log(line);
  };

  // Set-up between steps is forgotten after a pause: PocketBase's console output can arrive a moment late.
  const forget = async () => { await pause(); hooks(); };
  const p1 = await su.collection('hparent').create({ name: 'p1' });
  await forget();
  let child, link;
  await step('create parent', () => su.collection('hparent').create({ name: 'p0' }));
  await step('create child', async () => { child = await su.collection('hchild').create({ title: 'c1', parent: p1.id }); });
  await step('create link', async () => { link = await su.collection('hlink').create({ title: 'l1', parent: p1.id }); });
  await step('create child that fails validation', () => su.collection('hchild').create({ parent: p1.id }));
  await step('view child (no hooks)', () => su.collection('hchild').getOne(child.id));
  await step('update child', () => su.collection('hchild').update(child.id, { title: 'c1b' }));
  await step('update child that fails validation', () => su.collection('hchild').update(child.id, { title: '' }));
  await step('batch: two creates, then a failing one', () => {
    const b = su.createBatch();
    b.collection('hlink').create({ title: 'b1' });
    b.collection('hlink').create({ title: 'b2' });
    b.collection('hchild').create({ parent: p1.id });
    return b.send();
  });
  await step('batch: create and update', () => {
    const b = su.createBatch();
    b.collection('hlink').create({ title: 'b3' });
    b.collection('hchild').update(child.id, { title: 'c1c' });
    return b.send();
  });
  await step('delete link', () => su.collection('hlink').delete(link.id));
  await su.collection('hlink').create({ title: 'l2', parent: p1.id });
  await forget();
  await step('delete parent (cascades to the child, unsets the link)', () => su.collection('hparent').delete(p1.id));
  const p2 = await su.collection('hparent').create({ name: 'p2' });
  await su.collection('hreq').create({ title: 'r1', parent: p2.id });
  await forget();
  await step('delete parent of a required reference', () => su.collection('hparent').delete(p2.id));

  const guest = new PocketBase(srv.url);
  guest.autoCancellation(false);
  let user;
  await step('sign up', async () => { user = await guest.collection('users').create({ email: 'hooks@example.test', password: 'hooks12345', passwordConfirm: 'hooks12345' }); });
  await step('sign in (first sign-in origin)', () => guest.collection('users').authWithPassword('hooks@example.test', 'hooks12345'));
  await step('change password (ends sign-in origins)', () => su.collection('users').update(user.id, { password: 'hooks67890', passwordConfirm: 'hooks67890' }));
  guest.authStore.clear(); // the old token was revoked, and a revoked token fails even a sign-in
  await guest.collection('users').authWithPassword('hooks@example.test', 'hooks67890');
  await forget();
  await step('delete user (and its sign-in origins)', () => su.collection('users').delete(user.id));
  await step('delete the only superuser', () => su.collection('_superusers').delete(superuserId));

  // Collections
  await step('create collection', () => su.collections.create({ name: 'hcol', type: 'base', ...open, fields: [text('a'), text('b')] }));
  await step('create collection that fails validation', () => su.collections.create({ name: 'hcol', type: 'base' }));
  await step('update collection rule', () => su.collections.update('hcol', { listRule: null }));
  await step('update collection that fails validation', () => su.collections.update('hcol', { listRule: 'missing = 1' }));
  await step('create view', () => su.collections.create({ name: 'hview', type: 'view', listRule: '', viewQuery: 'SELECT id, a FROM hcol' }));
  const col = await su.collections.getOne('hcol');
  await forget();
  await step('update collection a view uses (the view is saved again)', () =>
    su.collections.update('hcol', { fields: col.fields.map((f) => (f.name === 'a' ? { ...f, max: 10 } : f)) }));
  await step('delete collection a view uses', () => su.collections.delete('hcol'));
  await step('delete view', () => su.collections.delete('hview'));
  await step('delete collection', () => su.collections.delete('hcol'));
  await step('delete a system collection', () => su.collections.delete('_mfas'));
  await su.collections.create({ name: 'hauth', type: 'auth', ...open, fields: [] });
  await su.collection('hauth').create({ email: 'auth@example.test', password: 'hooks12345', passwordConfirm: 'hooks12345' });
  await new PocketBase(srv.url).collection('hauth').authWithPassword('auth@example.test', 'hooks12345');
  await forget();
  await step('delete an auth collection (and its sign-in origins)', () => su.collections.delete('hauth'));

  // Settings
  await step('update settings', () => su.settings.update({ meta: { appName: 'Hooks' } }));
  await step('update settings that fails validation', () => su.settings.update({ meta: { appName: '' } }));

  // Backups
  await step('create backup (generated name)', () => su.backups.create(''));
  await step('create backup (named)', () => su.backups.create('hooks_backup.zip'));

  // E-mails, through a fake SMTP server
  const smtp = await startSmtp();
  try {
    await su.settings.update({ smtp: { enabled: true, host: '127.0.0.1', port: smtp.port, username: '', password: '', authMethod: 'PLAIN', tls: false, localName: '' } });
    await su.collections.update('users', { otp: { enabled: true } });
    const mailer = new PocketBase(srv.url);
    mailer.autoCancellation(false);
    const mailUser = await mailer.collection('users').create({ email: 'mail@example.test', password: 'hooks12345', passwordConfirm: 'hooks12345' });
    await forget();
    await step('request verification', () => mailer.collection('users').requestVerification('mail@example.test'));
    await step('request password reset', () => mailer.collection('users').requestPasswordReset('mail@example.test'));
    await step('request an OTP (the OTP is saved, then its sentTo)', () => mailer.collection('users').requestOTP('mail@example.test'));
    await mailer.collection('users').authWithPassword('mail@example.test', 'hooks12345');
    await forget();
    await step('request email change', () => mailer.collection('users').requestEmailChange('new-mail@example.test'));
    await step('sign in from a new device (alert)', () => {
      const other = new PocketBase(srv.url);
      return other.send('/api/collections/users/auth-with-password', { method: 'POST', body: { identity: 'mail@example.test', password: 'hooks12345' }, headers: { 'User-Agent': 'another-device' } });
    });
    void mailUser;
  } finally {
    await smtp.stop();
  }
} finally {
  await srv.stop();
  if (hooksDir) rmSync(hooksDir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
