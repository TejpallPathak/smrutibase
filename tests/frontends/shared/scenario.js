// The same steps every frontend runs in the browser, through the official PocketBase JS SDK.
// The server is either PocketBase or the .NET prototype; the code does not know or care which.

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

async function waitFor(check, ms, what) {
  const end = Date.now() + ms;
  while (Date.now() < end) {
    if (check()) return;
    await sleep(25);
  }
  throw new Error(`timed out waiting for ${what}`);
}

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

async function pngFile(width, height) {
  const canvas = document.createElement('canvas');
  canvas.width = width;
  canvas.height = height;
  const ctx = canvas.getContext('2d');
  ctx.fillStyle = '#2f5bd3';
  ctx.fillRect(0, 0, width, height);
  ctx.fillStyle = '#ffffff';
  ctx.fillRect(width / 4, height / 4, width / 2, height / 2);
  const blob = await new Promise((r) => canvas.toBlob(r, 'image/png'));
  return new File([blob], 'browser photo.png', { type: 'image/png' });
}

/**
 * @param {typeof import('pocketbase').default} PocketBase
 * @param {string} apiUrl
 * @param {(steps: Array<{name: string, ok: boolean, detail: string}>) => void} onProgress
 */
export async function runScenario(PocketBase, apiUrl, onProgress = () => {}) {
  const steps = [];
  const step = async (name, fn) => {
    const t0 = performance.now();
    try {
      const detail = await fn();
      steps.push({ name, ok: true, detail: `${Math.round(performance.now() - t0)} ms${detail ? ' — ' + detail : ''}` });
    } catch (err) {
      const response = err?.response && Object.keys(err.response).length ? ' ' + JSON.stringify(err.response) : '';
      steps.push({ name, ok: false, detail: `${err?.status ?? ''} ${err?.message ?? err}${response}`.trim() });
    }
    onProgress([...steps]);
  };

  const pb = new PocketBase(apiUrl);
  pb.autoCancellation(false);
  const email = `fe_${Date.now()}_${Math.random().toString(36).slice(2, 8)}@example.test`;
  const password = 'Password-123!';
  const events = [];
  let note;

  await step('health check', async () => {
    const h = await pb.health.check();
    assert(h.code === 200, 'unexpected health response');
  });
  await step('sign up (email + password)', async () => {
    const u = await pb.collection('users').create({ email, password, passwordConfirm: password, name: 'Front End' });
    assert(u.id && u.email === undefined, 'email must stay hidden from guests');
  });
  await step('sign in', async () => {
    await pb.collection('users').authWithPassword(email, password);
    assert(pb.authStore.isValid && pb.authStore.record?.email === email, 'auth store not filled');
  });
  await step('realtime subscribe', () => pb.collection('notes').subscribe('*', (e) => events.push(e)));
  await step('create record with file upload', async () => {
    note = await pb.collection('notes').create({
      title: 'From the browser', owner: pb.authStore.record.id, priority: 2, tags: ['work'],
      meta: { source: 'browser' }, attachment: await pngFile(64, 48),
    });
    assert(note.attachment?.endsWith('.png'), 'file not stored');
    return note.attachment;
  });
  await step('realtime create event', () => waitFor(() => events.some((e) => e.action === 'create' && e.record.id === note?.id), 5000, 'create event'));
  await step('list with filter + sort', async () => {
    const l = await pb.collection('notes').getList(1, 10, { filter: "title ~ 'browser' && meta.source = 'browser'", sort: '-created' });
    assert(l.totalItems === 1 && l.items[0].id === note?.id, `expected 1 item, got ${l.totalItems}`);
  });
  await step('view with expand', async () => {
    const r = await pb.collection('notes').getOne(note.id, { expand: 'owner' });
    assert(r.expand?.owner?.email === email, 'expand.owner missing');
  });
  await step('update record', async () => {
    const u = await pb.collection('notes').update(note.id, { title: 'Edited in the browser', 'priority+': 1 });
    assert(u.title === 'Edited in the browser' && u.priority === 3, 'update not applied');
  });
  await step('realtime update event', () => waitFor(() => events.some((e) => e.action === 'update' && e.record.title === 'Edited in the browser'), 5000, 'update event'));
  await step('thumbnail loads as <img>', () => new Promise((ok, fail) => {
    const img = new Image();
    img.onload = () => (img.naturalWidth === 100 && img.naturalHeight === 100 ? ok(`${img.naturalWidth}x${img.naturalHeight}`) : fail(new Error(`thumb is ${img.naturalWidth}x${img.naturalHeight}`)));
    img.onerror = () => fail(new Error('image failed to load'));
    img.src = pb.files.getURL(note, note.attachment, { thumb: '100x100' });
  }));
  await step('auth refresh', async () => {
    const before = pb.authStore.token, again = new Promise((ok) => { pb.realtime.subscribe('PB_CONNECT', ok); });
    await sleep(1100); // tokens carry a seconds-based exp: wait so the new token differs
    await pb.collection('users').authRefresh();
    assert(pb.authStore.isValid && pb.authStore.token !== before, 'token not refreshed');
    await again; // since 0.30 the SDK connects realtime again with the new token; a change before that isn't heard
    await pb.realtime.unsubscribe('PB_CONNECT');
  });
  await step('delete record', () => pb.collection('notes').delete(note.id));
  await step('realtime delete event', () => waitFor(() => events.some((e) => e.action === 'delete' && e.record.id === note?.id), 5000, 'delete event'));
  await step('unsubscribe', () => pb.collection('notes').unsubscribe());
  await step('signed out: data hidden by rules', async () => {
    pb.authStore.clear();
    const l = await pb.collection('notes').getList(1, 10);
    assert(l.totalItems === 0, 'guest saw private notes');
  });
  return steps;
}

/** Reads ?api= from the page URL; same-origin deployments fall back to the page's own origin. */
export function apiUrlFromPage() {
  return new URLSearchParams(window.location.search).get('api') ?? window.location.origin;
}

/** Publishes the final result where the test runner reads it. */
export function publish(steps) {
  const el = document.getElementById('result');
  el.textContent = JSON.stringify(steps);
  el.dataset.done = 'true';
}
