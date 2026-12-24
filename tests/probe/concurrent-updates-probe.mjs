// Probe: updates of one record at the same time (TASKS C7). PocketBase reads the record, changes it and writes every
// column back, so of two updates that overlap one is lost: a counter's "+", a file added with "docs+", even a field the
// other update never named. SmrutiBase writes the fields that were set, and applies modifiers to the value that is stored
// when it writes. So this isn't compared line by line: against SmrutiBase every line must say "ok"; against PocketBase
// the lines show what is lost there ("lost"). Everything runs on two collections: "posts", and "checked", which has a
// validate hook of its own (then the hook must see the value that is stored, so the save takes another way).
//
//   node tests/probe/concurrent-updates-probe.mjs [pb|sb]
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { EventSource } from '../node_modules/eventsource/dist/index.js';
import PocketBase from '../node_modules/pocketbase/dist/pocketbase.es.mjs';
import { startServer } from '../lib/servers.mjs';

globalThis.EventSource ??= EventSource;
const kind = process.argv[2] ?? 'sb';
const hooks = mkdtempSync(join(tmpdir(), 'cu-hooks-'));
writeFileSync(join(hooks, 'main.pb.js'), `
// the usual counter in a hook: a like adds one to its post
onRecordAfterCreateSuccess((e) => {
  const post = $app.findRecordById(e.record.get("of"), e.record.get("post"))
  post.set("likes+", 1)
  $app.save(post)
  e.next()
}, "likes")
// a check of its own, over two fields: it must hold for what is stored
onRecordValidate((e) => {
  if (e.record.getInt("low") > e.record.getInt("high")) throw new BadRequestError("low is above high")
  e.next()
}, "ranges")
onRecordValidate((e) => {
  if (e.record.getInt("likes") > 1000 || e.record.getInt("likes") < -1000) throw new BadRequestError("too far")
  e.next()
}, "checked")
// one record saved twice, in a transaction that is rolled back and then for good
routerAdd("POST", "/rollback/{of}/{id}", (e) => {
  const of = e.request.pathValue("of"), post = $app.findRecordById(of, e.request.pathValue("id"))
  post.set("likes+", 1)
  post.set("title", "kept")
  try { $app.runInTransaction((tx) => { tx.save(post); throw new Error("no") }) } catch (_) {}
  const between = $app.findRecordById(of, post.id)
  $app.save(post)
  const after = $app.findRecordById(of, post.id)
  return e.json(200, [between.getInt("likes"), between.get("title"), after.getInt("likes"), after.get("title")])
})
// two copies of a record, saved one after the other
routerAdd("POST", "/copies/{of}/{id}", (e) => {
  const of = e.request.pathValue("of"), id = e.request.pathValue("id"), a = $app.findRecordById(of, id), b = $app.findRecordById(of, id)
  a.set("likes+", 2); a.set("title", "a"); $app.save(a)
  b.set("likes+", 3); b.set("body", "b"); $app.save(b)
  b.set("likes-", 1); $app.save(b)
  const c = $app.findRecordById(of, id)
  return e.json(200, [c.getInt("likes"), c.get("title"), c.get("body"), b.getInt("likes"), b.get("title"), b.original().getInt("likes")])
})
`);
const server = await startServer(kind, { extraArgs: [`--hooksDir=${hooks}`] });
const lost = kind === 'pb' ? 'lost' : 'FAIL';
const check = (name, ok, detail = '') => { console.log(`${ok ? 'ok  ' : lost} ${name}${detail === '' ? '' : ': ' + detail}`); if (!ok && kind !== 'pb') process.exitCode = 1; };
const many = (n, fn) => Promise.all(Array.from({ length: n }, (_, i) => fn(i)));
try {
  const su = new PocketBase(server.url);
  su.autoCancellation(false);
  await su.collection('_superusers').authWithPassword(server.email, server.password);
  const tags = Array.from({ length: 40 }, (_, i) => `t${i}`);
  const tagsOf = await su.collections.create({ name: 'topics', type: 'base', fields: [{ name: 'name', type: 'text' }] });
  const fields = [
    { name: 'title', type: 'text' }, { name: 'body', type: 'text' }, { name: 'likes', type: 'number' }, { name: 'stock', type: 'number', min: 0, onlyInt: true },
    { name: 'tags', type: 'select', maxSelect: 40, values: tags }, { name: 'docs', type: 'file', maxSelect: 30 }, { name: 'few', type: 'file', maxSelect: 3 },
    { name: 'topics', type: 'relation', collectionId: tagsOf.id, maxSelect: 50 }, { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true }];
  for (const name of ['posts', 'checked']) await su.collections.create({ name, type: 'base', listRule: '', viewRule: '', fields });
  await su.collections.create({ name: 'likes', type: 'base', fields: [{ name: 'post', type: 'text' }, { name: 'of', type: 'text' }] });
  await su.collections.create({ name: 'ranges', type: 'base', fields: [{ name: 'low', type: 'number' }, { name: 'high', type: 'number' }] });
  const user = await su.collection('users').create({ email: 'race@example.test', password: 'old-password', passwordConfirm: 'old-password', name: 'n' });
  for (const name of ['posts', 'checked']) {
  console.log(`-- ${name}`);
  const col = su.collection(name), made = (data = {}) => col.create({ title: 'x', ...data });

  let p = await made({ likes: 5 });
  const seen = await many(500, () => col.update(p.id, { 'likes+': 1 }));
  let r = await col.getOne(p.id);
  check('500 "likes+" at once all count', r.likes === 505, `5 -> ${r.likes}`);
  check('each of them is answered with its own count', new Set(seen.map((x) => x.likes)).size === 500, `${new Set(seen.map((x) => x.likes)).size} different answers`);

  p = await made();
  await many(300, (i) => i % 3 === 0 ? col.update(p.id, { title: `title ${i}` }) : i % 3 === 1 ? col.update(p.id, { 'likes+': 1 }) : col.update(p.id, { 'likes-': 2 }));
  r = await col.getOne(p.id);
  check('counters beside updates of another field', r.likes === -100, `${r.likes} (100 times +1 and -2)`);

  p = await made();
  await many(3, (i) => col.update(p.id, [{ title: 'new title' }, { body: 'new body' }, { likes: 7 }][i]));
  r = await col.getOne(p.id);
  check('three updates of three fields', r.title === 'new title' && r.body === 'new body' && r.likes === 7, JSON.stringify([r.title, r.body, r.likes]));

  p = await made({ stock: 10 });
  const orders = await many(60, () => col.update(p.id, { 'stock-': 1 }).then((x) => x.stock, (e) => e.response?.data?.stock?.code ?? e.status));
  r = await col.getOne(p.id);
  check('60 orders for a stock of 10: ten pass, the field\'s minimum refuses the others', r.stock === 0 && orders.filter((x) => typeof x === 'number').length === 10 && orders.filter((x) => x === 'validation_min_number_constraint').length === 50,
    `stock ${r.stock}, ${orders.filter((x) => typeof x === 'number').length} passed`);

  p = await made();
  await many(40, (i) => col.update(p.id, { 'tags+': `t${i}` }));
  r = await col.getOne(p.id);
  check('40 select values added at once', r.tags.length === 40, `${r.tags.length} stored`);
  await many(20, (i) => col.update(p.id, { 'tags-': `t${i}` }));
  r = await col.getOne(p.id);
  check('20 of them removed at once', r.tags.length === 20 && r.tags.every((t) => Number(t.slice(1)) >= 20), `${r.tags.length} left`);
  const topics = await many(30, (i) => su.collection('topics').create({ name: `n${i}` }));
  await many(30, (i) => col.update(p.id, { '+topics': topics[i].id }));
  r = await col.getOne(p.id);
  check('30 relations added at once', r.topics.length === 30, `${r.topics.length} stored`);

  p = await made();
  const file = (i) => new File([`file ${i}`], `f${i}.txt`, { type: 'text/plain' });
  await many(20, (i) => col.update(p.id, { 'docs+': file(i) }));
  r = await col.getOne(p.id);
  const texts = await Promise.all(r.docs.map(async (n) => (await fetch(su.files.getURL(r, n))).text()));
  check('20 files uploaded at once, one request each', r.docs.length === 20 && new Set(texts).size === 20 && texts.every((t) => t.startsWith('file ')), `${r.docs.length} files on the record`);
  const gone = r.docs.slice(0, 5);
  await many(10, (i) => (i < 5 ? col.update(p.id, { "docs-": gone[i] ?? "none" }) : col.update(p.id, { "docs+": file(100 + i) })).catch(() => 0));
  r = await col.getOne(p.id);
  const status = await Promise.all([...r.docs, ...gone].map(async (n) => (await fetch(su.files.getURL(r, n))).status));
  check('5 files removed while 5 are added', r.docs.length === 20 && status.filter((x) => x === 200).length === 20 && status.slice(-5).every((x) => x === 404), `${r.docs.length} files, ${status.filter((x) => x === 200).length} can be read`);
  const few = await many(8, (i) => col.update(p.id, { 'few+': file(i) }).then(() => 'ok', (e) => e.response?.data?.few?.code ?? e.status));
  r = await col.getOne(p.id);
  check('8 uploads for a field of 3 files: three pass', r.few.length === 3 && few.filter((x) => x === 'ok').length === 3 && few.filter((x) => x === 'validation_too_many_files').length === 5, `${r.few.length} stored, ${few.filter((x) => x === 'ok').length} passed`);

  let kept = 0;
  for (let i = 0; i < 6; i++) {
    const password = `new-password-${i}`;
    await Promise.all([su.collection('users').update(user.id, { password, passwordConfirm: password }), ...Array.from({ length: 12 }, (_, k) => new Promise((done) => setTimeout(done, k * 8)).then(() => su.collection('users').update(user.id, { name: `n${i}-${k}` })))]);
    kept += await new PocketBase(server.url).collection('users').authWithPassword('race@example.test', password).then(() => 1, () => 0);
  }
  check('a new password stays while the profile is saved', kept === 6, `${kept} of 6 sign in with the new one`);

  p = await made();
  await many(200, () => su.collection('likes').create({ post: p.id, of: name }));
  r = await col.getOne(p.id);
  check('200 likes counted by a hook', r.likes === 200, `${r.likes}`);

  const range = await su.collection('ranges').create({ low: 0, high: 100 });
  let broken = 0;
  for (let i = 0; i < 10; i++) {
    await su.collection('ranges').update(range.id, { low: 0, high: 100 });
    await Promise.all([su.collection('ranges').update(range.id, { low: 80 }), su.collection('ranges').update(range.id, { high: 20 })].map((x) => x.catch(() => 0)));
    const x = await su.collection('ranges').getOne(range.id);
    if (x.low > x.high) broken++;
  }
  console.log(`${broken ? 'FAIL' : 'ok  '} a hook's own check holds for what is stored: ${broken} of 10 broken`);
  if (broken) process.exitCode = 1;

  p = await made({ likes: 1 });
  const rolled = await su.send(`/rollback/${name}/${p.id}`, { method: 'POST' });
  check('saved again after a rollback', JSON.stringify(rolled) === '[1,"x",2,"kept"]', JSON.stringify(rolled));
  p = await made({ likes: 1 });
  const copies = await su.send(`/copies/${name}/${p.id}`, { method: 'POST' });
  check('two copies saved one after the other', JSON.stringify(copies) === '[5,"a","b",5,"a",1]', JSON.stringify(copies));

  // a text that isn't UTF-8, put there with SQL: it never compares equal to what was read
  p = await made({ likes: 1 });
  await su.sql.run(`UPDATE ${name} SET body = CAST(x'61ff62' AS TEXT) WHERE id = '${p.id}'`);
  await col.update(p.id, { 'likes+': 1, title: 'saved' }, { requestKey: null });
  r = await col.getOne(p.id);
  check('a row with a broken text can be saved', r.likes === 2 && r.title === 'saved', JSON.stringify([r.likes, r.title]));

  // what subscribers see: the last event of the record holds the last count
  p = await made();
  let last, events = 0;
  await new PocketBase(server.url).collection(name).subscribe(p.id, (e) => { events++; last = Math.max(last ?? 0, e.record.likes); });
  await many(100, (i) => col.update(p.id, i % 2 ? { 'likes+': 1 } : { title: `t${i}` }));
  for (let i = 0; i < 100 && events < 100; i++) await new Promise((done) => setTimeout(done, 20));
  check('realtime events show the stored counts', events === 100 && last === 50, `${events} events, highest count ${last}`);
  }
} finally {
  await server.stop();
  rmSync(hooks, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
}
process.exit();
