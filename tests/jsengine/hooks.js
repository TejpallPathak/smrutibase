// A pb_hooks file in the style of a real app: registered at load, the handler reads and writes the record.
const MAX = 5 * 1024 * 1024;
function today() { return new Date().toISOString().slice(0, 10); }
onRecordCreateRequest((e) => {
  const ref = e.record.getString('order_ref').trim();
  if (!ref) throw new BadRequestError('Please add your order number.');
  e.record.set('order_ref', ref);
  e.record.set('status', 'pending');
  if (!/^\d{4}-\d{2}-\d{2}$/.test(today())) throw new Error('bad date');
  const parts = ref.split('-').map((x) => x.toUpperCase());
  e.record.set('note', `${parts.join('/')} on ${today()}`);
  e.next();
}, 'orders');
