// What the "API preview" dialog says (TASKS B46): for one collection, each call with an example in JavaScript, Dart and curl,
// its parameters, who may make it, and what the server answers. Plain data without Angular, because a test runs it:
// tests/probe/api-preview-probe.mjs runs every JavaScript and curl example against PocketBase and SmrutiBase and compares
// every sample answer with the real one. So this file uses only types from outside, and no TypeScript that Node can't
// strip. Texts mark code with backticks. The placeholders in capitals (RECORD_ID, TOKEN, ...) are the ones the test fills in.
import type { CollectionField, CollectionModel } from 'pocketbase';

export type Language = 'js' | 'dart' | 'curl';

export interface ApiParam { name: string; type: string; required?: boolean; text: string; }
/** `body` is null for an answer without one. */
export interface ApiAnswer { status: number; when: string; body: unknown; }
export interface ApiAccess { who: string; rule?: string; refused?: string; }
export interface ApiEndpoint {
  title: string;
  method: string;
  path: string;
  access: ApiAccess;
  body?: ApiParam[];
  query?: ApiParam[];
  answers: ApiAnswer[];
}
export interface ApiTopic {
  id: string;
  group: 'Records' | 'Sign-in';
  title: string;
  /** Why the topic can't be used now (the option is off), or ''. */
  off: string;
  text: string[];
  examples: Record<Language, string>;
  endpoints: ApiEndpoint[];
}
export interface ApiContext {
  /** Where the server is, without a slash at the end. */
  url: string;
  collections: readonly CollectionModel[];
  /** Whether the batch API is on in the settings. */
  batch: boolean;
}

export const FILTER_OPERATORS: readonly (readonly [string, string])[] = [
  ['=', 'equal'], ['!=', 'not equal'], ['>', 'greater'], ['>=', 'greater or equal'], ['<', 'less'], ['<=', 'less or equal'],
  ['~', 'contains (put % in the text for your own pattern)'], ['!~', "doesn't contain"],
];

// ---- sample values ------------------------------------------------------------------------------------------------------

const DATE = '2026-01-31 12:00:00.000Z';
/** A JavaScript expression in a sample body, where JSON has no value for it (a file). */
interface Expression { js: string; }
const isExpression = (v: unknown): v is Expression => typeof v === 'object' && v !== null && 'js' in v && Object.keys(v).length === 1;
type Body = Record<string, unknown>;

const many = (f: CollectionField): boolean => (f['maxSelect'] ?? 1) > 1;
const list = (f: CollectionField, name: string): string[] => (f[name] as string[] | undefined) ?? [];

/** A value the field accepts, or undefined when only the app can know one (a text with a pattern). */
function sample(f: CollectionField): unknown {
  switch (f.type) {
    case 'number': {
      const min = f['min'] as number | null | undefined, max = f['max'] as number | null | undefined;
      return min != null && min > 1 ? min : max != null && max < 1 ? max : 1;
    }
    case 'bool': return true;
    case 'email': return 'test@' + (list(f, 'onlyDomains')[0] ?? 'example.com');
    case 'url': return 'https://' + (list(f, 'onlyDomains')[0] ?? 'example.com');
    case 'editor': return '<p>test</p>';
    case 'date': return (f['min'] as string) > DATE ? f['min'] : f['max'] && (f['max'] as string) < DATE ? f['max'] : DATE;
    case 'select': return many(f) ? list(f, 'values').slice(0, 1) : list(f, 'values')[0] ?? '';
    case 'json': return { any: 'JSON value' };
    case 'geoPoint': return { lon: 77.59, lat: 12.97 };
    case 'relation': return many(f) ? ['RELATED_RECORD_ID'] : 'RELATED_RECORD_ID';
    case 'file': return { js: many(f) ? '[...fileInput.files]' : 'fileInput.files[0]' };
    case 'password': return 'YOUR_PASSWORD';
    default: return 'test'.padEnd(Math.min((f['min'] as number | undefined) ?? 0, 200), '-').slice(0, (f['max'] as number | undefined) || undefined);
  }
}

/** The fields a request can set, without an auth collection's own ones. */
const writable = (c: CollectionModel): CollectionField[] =>
  c.fields.filter((f) => f.type !== 'autodate' && !f.hidden && f.name !== 'id' && !(c.type === 'auth' && AUTH_FIELDS.includes(f.name)));
const AUTH_FIELDS = ['email', 'emailVisibility', 'verified', 'password', 'tokenKey'];
const emptyIsMade = (f: CollectionField): boolean => f.type === 'text' && Boolean(f['autogeneratePattern']);

function body(c: CollectionModel, forUpdate: boolean): Body {
  const out: Body = {};
  if (c.type === 'auth') {
    if (!forUpdate) Object.assign(out, { email: 'test@example.com', emailVisibility: true, password: 'YOUR_PASSWORD', passwordConfirm: 'YOUR_PASSWORD' });
    else Object.assign(out, { emailVisibility: true });
  }
  for (const f of writable(c)) if (!emptyIsMade(f)) out[f.name] = sample(f);
  return out;
}

/** What a record looks like in an answer: every field that isn't hidden, in the server's order. */
function record(c: CollectionModel): Body {
  const out: Body = { id: 'RECORD_ID', collectionId: c.id, collectionName: c.name };
  for (const f of c.fields) {
    if (f.hidden || f.name === 'id') continue;
    out[f.name] = f.type === 'autodate' ? DATE
      : f.type === 'file' ? (many(f) ? ['example_k2p9x0w3ab.png'] : 'example_k2p9x0w3ab.png')
      : c.type === 'auth' && f.name === 'verified' ? false
      : f.name === 'email' && c.type === 'auth' ? 'test@example.com'
      : sample(f);
  }
  return Object.fromEntries(Object.entries(out).sort(([a], [b]) => (a < b ? -1 : 1)));
}

// ---- the languages -------------------------------------------------------------------------------------------------------

const NAME = /^[A-Za-z_$][\w$]*$/;
const jsText = (s: string): string => `'${s.replaceAll('\\', '\\\\').replaceAll("'", "\\'").replaceAll('\n', '\\n')}'`;

function jsValue(v: unknown, indent = ''): string {
  if (isExpression(v)) return v.js;
  if (typeof v === 'string') return jsText(v);
  if (Array.isArray(v)) return `[${v.map((x) => jsValue(x, indent)).join(', ')}]`;
  if (v && typeof v === 'object') return `{ ${Object.entries(v).map(([k, x]) => `${NAME.test(k) ? k : jsText(k)}: ${jsValue(x, indent)}`).join(', ')} }`;
  return JSON.stringify(v);
}

function jsBody(b: Body): string {
  const entries = Object.entries(b);
  return entries.length ? `{\n${entries.map(([k, v]) => `  ${NAME.test(k) ? k : jsText(k)}: ${jsValue(v)},`).join('\n')}\n}` : '{}';
}

/** Without the files: Dart sends those in `files`, and JSON can't hold them. */
const withoutFiles = (b: Body): Body => Object.fromEntries(Object.entries(b).filter(([, v]) => !isExpression(v)));

function dartValue(v: unknown): string {
  if (typeof v === 'string') return jsText(v).replaceAll('$', '\\$');
  if (Array.isArray(v)) return `[${v.map(dartValue).join(', ')}]`;
  if (v && typeof v === 'object') return `{${Object.entries(v).map(([k, x]) => `${dartValue(k)}: ${dartValue(x)}`).join(', ')}}`;
  return JSON.stringify(v);
}

function dartBody(b: Body): string {
  const entries = Object.entries(withoutFiles(b));
  return entries.length ? `{\n${entries.map(([k, v]) => `  ${dartValue(k)}: ${dartValue(v)},`).join('\n')}\n}` : '{}';
}

const sh = (s: string): string => `'${s.replaceAll("'", "'\\''")}'`;

/** One curl command: its arguments on a line each, the address last. */
const curl = (address: string, ...args: string[]): string => ['curl', ...args.filter(Boolean), sh(address)].join(' \\\n  ');
const post = (address: string, json: unknown, ...args: string[]): string =>
  curl(address, '-X POST', ...args, "-H 'Content-Type: application/json'", `-d ${sh(JSON.stringify(json))}`);
const TOKEN = "-H 'Authorization: TOKEN'";

const examples = (ctx: ApiContext, js: string, dart: string, sh_: string): Record<Language, string> => ({
  js: `import PocketBase from 'pocketbase';\n\nconst pb = new PocketBase(${jsText(ctx.url)});\n\n${js.trim()}`,
  dart: `import 'package:pocketbase/pocketbase.dart';\n\nfinal pb = PocketBase(${dartValue(ctx.url)});\n\n${dart.trim()}`,
  curl: sh_.trim(),
});

// ---- parameters ----------------------------------------------------------------------------------------------------------

const EXPAND: ApiParam = {
  name: 'expand', type: 'text',
  text: 'Relations to include, for example `owner` or `owner.team`: up to 6 levels, separated by commas. They come in the record\'s `expand`, and only those the caller may view.',
};
const FIELDS: ApiParam = {
  name: 'fields', type: 'text',
  text: 'The fields to answer with, separated by commas, for example `id,expand.owner.name`. `*` stands for every field of a level, and `body:excerpt(200,true)` gives the first 200 characters as plain text.',
};

const TYPES: Record<string, string> = { number: 'number', bool: 'true or false', json: 'any JSON', geoPoint: 'object', file: 'file' };

function range(min: unknown, max: unknown, unit = ''): string {
  if (min != null && min !== '' && max != null && max !== '') return `, ${min} to ${max}${unit}`;
  return min != null && min !== '' ? `, ${min}${unit} or more` : max != null && max !== '' ? `, up to ${max}${unit}` : '';
}

function fieldParam(f: CollectionField, ctx: ApiContext): ApiParam {
  const other = ctx.collections.find((c) => c.id === f['collectionId'])?.name;
  const several = many(f) ? `, up to ${f['maxSelect']}` : '';
  const size = f['maxSize'] ? `, up to ${Math.round(((f['maxSize'] as number) / 1048576) * 100) / 100} MB each` : '';
  const text =
    f.type === 'text' ? `Text${range(f['min'] || null, f['max'] || null, ' characters')}${f['pattern'] ? ', matching `' + f['pattern'] + '`' : ''}${emptyIsMade(f) ? '. Made for you when you leave it out' : ''}`
    : f.type === 'number' ? `${f['onlyInt'] ? 'A whole number' : 'A number'}${range(f['min'], f['max'])}`
    : f.type === 'select' ? `One of ${list(f, 'values').map((v) => '`' + v + '`').join(', ')}`.replace(/^One of/, many(f) ? `Up to ${f['maxSelect']} of` : 'One of')
    : f.type === 'relation' ? `The id of a record${other ? ' of `' + other + '`' : ''}${several}`
    : f.type === 'file' ? `A file${several}${size}${list(f, 'mimeTypes').length ? ': ' + list(f, 'mimeTypes').map((m) => '`' + m + '`').join(', ') : ''}. Send it as \`multipart/form-data\``
    : f.type === 'date' ? 'A date in UTC, for example `' + DATE + '`'
    : f.type === 'geoPoint' ? 'A place, as `lon` (-180 to 180) and `lat` (-90 to 90)'
    : f.type === 'editor' ? 'HTML'
    : f.type === 'email' ? 'An email address'
    : f.type === 'url' ? 'A web address'
    : f.type === 'json' ? 'Any JSON value'
    : f.type === 'bool' ? '`true` or `false`'
    : f.type;
  return { name: f.name, type: f.type === 'select' || f.type === 'relation' ? (many(f) ? 'list of texts' : 'text') : TYPES[f.type] ?? 'text', required: Boolean(f.required) && !emptyIsMade(f), text: `${text}.${f['help'] ? ' ' + f['help'] : ''}` };
}

function bodyParams(c: CollectionModel, ctx: ApiContext, forUpdate: boolean): ApiParam[] {
  const own = writable(c).map((f) => fieldParam(f, ctx)).map((p) => (forUpdate ? { ...p, required: false } : p));
  if (c.type !== 'auth') return own;
  const email = c.fields.find((f) => f.name === 'email');
  return [
    forUpdate
      ? { name: 'email', type: 'text', text: 'Only superusers and callers that match the manage rule can set it here. Everybody else uses "Email change".' }
      : { name: 'email', type: 'text', required: Boolean(email?.required), text: 'The email address.' },
    { name: 'emailVisibility', type: 'true or false', text: 'Whether others see the email address. The record itself and superusers always do.' },
    ...(forUpdate ? [{ name: 'oldPassword', type: 'text', text: 'The password until now. Needed to change it, except for superusers and callers that match the manage rule.' }] : []),
    { name: 'password', type: 'text', required: !forUpdate, text: forUpdate ? 'The new password. It signs the record out everywhere.' : 'The password.' },
    { name: 'passwordConfirm', type: 'text', required: !forUpdate, text: 'The password again.' },
    { name: 'verified', type: 'true or false', text: 'Whether the email address is confirmed. Only superusers and callers that match the manage rule can set it.' },
    ...own,
  ];
}

// ---- who may call, and the answers -----------------------------------------------------------------------------------------

function access(rule: string | null | undefined, refused: string): ApiAccess {
  if (rule === null || rule === undefined) return { who: 'Only superusers.', refused: 'Everybody else gets a 403.' };
  if (rule === '') return { who: 'Everybody, without signing in.' };
  return { who: 'Requests that match the rule, and superusers.', rule, refused };
}
const needsToken = (rule: string | null | undefined): string => (rule === '' ? '' : TOKEN);
const OPEN: ApiAccess = { who: 'Everybody, without signing in.' };

const error = (status: number, message: string, data: unknown = {}): unknown => ({ data, message, status });
const BLANK = { code: 'validation_required', message: 'Cannot be blank.' };
const blank = (...names: string[]): Body => Object.fromEntries([...names].sort().map((n) => [n, BLANK]));
const INVALID = 'An error occurred while validating the submitted data.';
const missing = (...names: string[]): ApiAnswer => ({ status: 400, when: 'Something is missing or wrong', body: error(400, INVALID, blank(...names)) });
const DONE: ApiAnswer = { status: 204, when: 'Done, without a body', body: null };
const SUPERUSERS: ApiAnswer = { status: 403, when: 'Not a superuser', body: error(403, 'Only superusers can perform this action.') };
const NOT_FOUND: ApiAnswer = { status: 404, when: "No such record, or the rule doesn't let the caller see it", body: error(404, "The requested resource wasn't found.") };
const NO_TOKEN: ApiAnswer = { status: 401, when: 'Not signed in', body: error(401, 'The request requires valid record authorization token.') };
const onlySuperusers = (rule: string | null | undefined): ApiAnswer[] => (rule === null || rule === undefined ? [SUPERUSERS] : []);

// ---- records -------------------------------------------------------------------------------------------------------------

/** A field to filter by in the examples, with the value the create example gives it. */
function filterBy(c: CollectionModel): [string, string] {
  if (c.type === 'auth') return ['email', 'test@example.com'];
  const f = c.fields.find((x) => ['text', 'email', 'url'].includes(x.type) && !x.hidden && x.name !== 'id' && !x['pattern'] && !emptyIsMade(x));
  return f ? [f.name, String(sample(f))] : ['id', 'RECORD_ID'];
}

function listTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const [field, value] = filterBy(c), at = jsText(c.name), dart = dartValue(c.name);
  const sort = c.fields.some((f) => f.name === 'created') ? '-created' : 'id';
  const relation = c.fields.find((f) => f.type === 'relation' && !f.hidden)?.name;
  const address = `${ctx.url}/api/collections/${c.name}/records`;
  return {
    id: 'list', group: 'Records', title: 'List and search', off: '',
    text: ['Records in pages, filtered and sorted. Put values into a filter with `pb.filter`, as below: it quotes them, so nothing a user types can change the filter.'],
    examples: examples(ctx, `
// one page of 50 records
const page = await pb.collection(${at}).getList(1, 50, {
  filter: pb.filter('${field} ~ {:text}', { text: ${jsText(value)} }),
  sort: '${sort}',
});

// every record
const all = await pb.collection(${at}).getFullList({ sort: '${sort}' });

// the first one that matches
const first = await pb.collection(${at}).getFirstListItem(
  pb.filter('${field} = {:text}', { text: ${jsText(value)} }),${relation ? `\n  { expand: '${relation}' },` : ''}
);`, `
// one page of 50 records
final page = await pb.collection(${dart}).getList(
  page: 1,
  perPage: 50,
  filter: pb.filter('${field} ~ {:text}', {'text': ${dartValue(value)}}),
  sort: '${sort}',
);

// every record
final all = await pb.collection(${dart}).getFullList(sort: '${sort}');

// the first one that matches
final first = await pb.collection(${dart}).getFirstListItem(
  pb.filter('${field} = {:text}', {'text': ${dartValue(value)}}),${relation ? `\n  expand: '${relation}',` : ''}
);`, curl(address, '-G', needsToken(c.listRule), `--data-urlencode ${sh(`filter=${field} ~ "${value}"`)}`, `--data-urlencode ${sh(`sort=${sort}`)}`, "-d 'perPage=50'")),
    endpoints: [{
      title: 'List and search', method: 'GET', path: `/api/collections/${c.name}/records`,
      access: access(c.listRule, "Records that don't match are left out."),
      query: [
        { name: 'page', type: 'number', text: 'Which page, from 1.' },
        { name: 'perPage', type: 'number', text: 'Records on a page: 30 when you leave it out, 1,000 at most.' },
        { name: 'sort', type: 'text', text: `Fields to sort by, separated by commas, with \`-\` for the largest first: \`${sort}\`. \`@random\` mixes them${c.type === 'view' ? '' : ', `@rowid` keeps the order they were added'}.` },
        { name: 'filter', type: 'text', text: `Which records, for example \`${field} ~ "${value}"\`. Combine conditions with \`&&\`, \`||\` and brackets.` },
        EXPAND, FIELDS,
        { name: 'skipTotal', type: 'true or false', text: "Don't count: faster on large collections. `totalItems` and `totalPages` are then -1." },
      ],
      answers: [
        { status: 200, when: 'The records', body: { items: [record(c)], page: 1, perPage: 30, totalItems: 1, totalPages: 1 } },
        { status: 400, when: 'A filter or sort that can\'t be read', body: error(400, 'Something went wrong while processing your request.') },
        ...onlySuperusers(c.listRule),
      ],
    }],
  };
}

function viewTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const relation = c.fields.find((f) => f.type === 'relation' && !f.hidden)?.name;
  return {
    id: 'view', group: 'Records', title: 'View', off: '',
    text: ['One record, by its id.'],
    examples: examples(ctx,
      `const record = await pb.collection(${jsText(c.name)}).getOne('RECORD_ID'${relation ? `, { expand: '${relation}' }` : ''});`,
      `final record = await pb.collection(${dartValue(c.name)}).getOne('RECORD_ID'${relation ? `, expand: '${relation}'` : ''});`,
      curl(`${ctx.url}/api/collections/${c.name}/records/RECORD_ID${relation ? `?expand=${relation}` : ''}`, needsToken(c.viewRule))),
    endpoints: [{
      title: 'View', method: 'GET', path: `/api/collections/${c.name}/records/{id}`,
      access: access(c.viewRule, 'Everybody else gets a 404.'),
      query: [EXPAND, FIELDS],
      answers: [{ status: 200, when: 'The record', body: record(c) }, ...onlySuperusers(c.viewRule), NOT_FOUND],
    }],
  };
}

/** A form's fields. `-F` reads a value that starts with "<" or "@" from a file, so texts go in as `--form-string`. */
const formArgs = (b: Body): string[] => Object.entries(b).map(([k, v]) => (isExpression(v)
  ? `-F ${sh(`${k}=@example.png`)}`
  : `--form-string ${sh(`${k}=${typeof v === 'object' ? JSON.stringify(v) : String(v)}`)}`));

function createTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const b = body(c, false), at = jsText(c.name), dart = dartValue(c.name);
  const files = writable(c).filter((f) => f.type === 'file'), address = `${ctx.url}/api/collections/${c.name}/records`;
  const auth = c.type === 'auth' && c.name !== '_superusers';
  const required = c.type === 'auth' ? ['password', 'passwordConfirm'] : writable(c).filter((f) => f.required && !emptyIsMade(f)).map((f) => f.name);
  return {
    id: 'create', group: 'Records', title: 'Create', off: '',
    text: [`Adds a record. Send JSON, or \`multipart/form-data\` with files${files.length ? ': the SDK picks the right one' : ''}.`],
    examples: examples(ctx, `
const record = await pb.collection(${at}).create(${jsBody(b)});${files.length ? '\n// fileInput is an <input type="file"> of your page' : ''}${auth ? `

// send the email that confirms the address
await pb.collection(${at}).requestVerification(record.email);` : ''}`, `
final record = await pb.collection(${dart}).create(body: ${dartBody(b)}${files.length ? `, files: [
  // import 'package:http/http.dart' as http;
  await http.MultipartFile.fromPath(${dartValue(files[0].name)}, 'example.png'),
]` : ''});${auth ? `

// send the email that confirms the address
await pb.collection(${dart}).requestVerification(record.get<String>('email'));` : ''}`,
      (files.length ? curl(address, needsToken(c.createRule), ...formArgs(b)) : post(address, b, needsToken(c.createRule)))
      + (auth ? `\n\n# send the email that confirms the address\n${post(`${ctx.url}/api/collections/${c.name}/request-verification`, { email: 'test@example.com' })}` : '')),
    endpoints: [{
      title: 'Create', method: 'POST', path: `/api/collections/${c.name}/records`,
      access: access(c.createRule, 'Everybody else gets a 400.'),
      body: [{ name: 'id', type: 'text', text: 'Your own id: 15 of `a-z` and `0-9`, unless the collection says otherwise. Made for you when you leave it out.' }, ...bodyParams(c, ctx, false)],
      query: [EXPAND, FIELDS],
      answers: [
        { status: 200, when: 'The new record', body: record(c) },
        ...(required.length || c.createRule ? [{ status: 400, when: required.length ? 'Something is missing or wrong' : "The request doesn't match the rule", body: error(400, 'Failed to create record.', blank(...required)) }] : []),
        ...onlySuperusers(c.createRule),
      ],
    }],
  };
}

function updateTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const b = body(c, true), at = jsText(c.name), dart = dartValue(c.name), fields = writable(c);
  const files = fields.filter((f) => f.type === 'file'), address = `${ctx.url}/api/collections/${c.name}/records/RECORD_ID`;
  const number = fields.find((f) => f.type === 'number'), several = fields.find((f) => ['select', 'relation', 'file'].includes(f.type) && many(f));
  const text = ['Changes the fields you send, and leaves the others as they are.'];
  if (number || several) {
    text.push(`A \`+\` or \`-\` after a field's name changes the value that is stored: ${[number && `\`'${number.name}+': 1\` adds 1`, several && `\`'${several.name}-': [...]\` takes these out of the list`].filter(Boolean).join(', ')}. Nothing is lost when two people do it at once.`);
  }
  if (c.type === 'auth') text.push('A new password or email signs the record out everywhere. The answer then has `tokenKeyChanged: true`, and the SDK forgets its own sign-in.');
  const required = fields.find((f) => f.required && ['text', 'email', 'url', 'editor'].includes(f.type));
  return {
    id: 'update', group: 'Records', title: 'Update', off: '', text,
    examples: examples(ctx,
      `const record = await pb.collection(${at}).update('RECORD_ID', ${jsBody(b)});${files.length ? '\n// fileInput is an <input type="file"> of your page' : ''}`,
      `final record = await pb.collection(${dart}).update('RECORD_ID', body: ${dartBody(b)}${files.length ? `, files: [
  // import 'package:http/http.dart' as http;
  await http.MultipartFile.fromPath(${dartValue(files[0].name)}, 'example.png'),
]` : ''});`,
      files.length ? curl(address, '-X PATCH', needsToken(c.updateRule), ...formArgs(b))
        : curl(address, '-X PATCH', needsToken(c.updateRule), "-H 'Content-Type: application/json'", `-d ${sh(JSON.stringify(b))}`)),
    endpoints: [{
      title: 'Update', method: 'PATCH', path: `/api/collections/${c.name}/records/{id}`,
      access: access(c.updateRule, 'Everybody else gets a 404.'),
      body: bodyParams(c, ctx, true), query: [EXPAND, FIELDS],
      answers: [
        { status: 200, when: 'The record as it is now', body: record(c) },
        ...(required ? [{ status: 400, when: 'A value that isn\'t allowed', body: error(400, 'Failed to update record.', blank(required.name)) }] : []),
        ...onlySuperusers(c.updateRule), NOT_FOUND,
      ],
    }],
  };
}

function deleteTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const pointing = ctx.collections.filter((o) => o.type !== 'view' && o.fields.some((f) => f.type === 'relation' && f['collectionId'] === c.id && f['cascadeDelete'])).map((o) => '`' + o.name + '`');
  return {
    id: 'delete', group: 'Records', title: 'Delete', off: '',
    text: ["Deletes a record and its files. There is no undo.", ...(pointing.length ? [`Records of ${pointing.join(', ')} that point to it are deleted too.`] : [])],
    examples: examples(ctx,
      `await pb.collection(${jsText(c.name)}).delete('RECORD_ID');`,
      `await pb.collection(${dartValue(c.name)}).delete('RECORD_ID');`,
      curl(`${ctx.url}/api/collections/${c.name}/records/RECORD_ID`, '-X DELETE', needsToken(c.deleteRule))),
    endpoints: [{
      title: 'Delete', method: 'DELETE', path: `/api/collections/${c.name}/records/{id}`,
      access: access(c.deleteRule, 'Everybody else gets a 404.'),
      answers: [DONE, ...onlySuperusers(c.deleteRule), NOT_FOUND],
    }],
  };
}

function filesTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const f = c.fields.find((x) => x.type === 'file' && !x.hidden)!, name = many(f) ? `record.${f.name}[0]` : `record.${f.name}`;
  const thumb = list(f, 'thumbs')[0], closed = Boolean(f['protected']);
  return {
    id: 'files', group: 'Records', title: 'Files', off: '',
    text: [
      `A record holds the names of its files, and each file has an address of its own.${thumb ? ` Images come in other sizes too: ${list(f, 'thumbs').map((t) => '`' + t + '`').join(', ')}.` : ''}`,
      closed ? `The files of \`${f.name}\` are protected: their address needs a token, which lasts a few minutes and lets the caller open what the view rule allows.` : `Everybody who knows the address of a file in \`${f.name}\` can open it.`,
    ],
    examples: examples(ctx, `
const record = await pb.collection(${jsText(c.name)}).getOne('RECORD_ID');
${closed ? 'const token = await pb.files.getToken();\n' : ''}const url = pb.files.getURL(record, ${name}${thumb || closed ? `, { ${[thumb && `thumb: ${jsText(thumb)}`, closed && 'token'].filter(Boolean).join(', ')} }` : ''});`, `
final record = await pb.collection(${dartValue(c.name)}).getOne('RECORD_ID');
${closed ? 'final token = await pb.files.getToken();\n' : ''}final url = pb.files.getURL(
  record,
  record.get<${many(f) ? 'List<String>' : 'String'}>(${dartValue(f.name)})${many(f) ? '.first' : ''},${thumb ? `\n  thumb: ${dartValue(thumb)},` : ''}${closed ? '\n  token: token,' : ''}
);`, `${closed ? `# a token for protected files\n${curl(`${ctx.url}/api/files/token`, '-X POST', TOKEN)}\n\n` : ''}${curl(`${ctx.url}/api/files/${c.name}/RECORD_ID/FILE_NAME${closed ? '?token=FILE_TOKEN' : ''}`, "-o 'download'")}`),
    endpoints: [
      ...(closed ? [{
        title: 'A token for protected files', method: 'POST', path: '/api/files/token', access: { who: 'Everybody who is signed in.' },
        answers: [{ status: 200, when: 'The token', body: { token: 'FILE_TOKEN' } }, NO_TOKEN],
      }] : []),
      {
        title: 'The file', method: 'GET', path: `/api/files/${c.name}/{id}/{file name}`,
        access: closed ? access(c.viewRule, 'Everybody else gets a 404.') : { who: 'Everybody who knows the address.' },
        query: [
          { name: 'thumb', type: 'text', text: 'A smaller image, in one of the sizes set for the field. `100x100` fills the size, `100x100f` fits into it, `0x100` keeps the shape.' },
          ...(closed ? [{ name: 'token', type: 'text', required: true, text: 'The token of the call above.' }] : []),
          { name: 'download', type: 'true or false', text: 'Save the file instead of showing it.' },
        ],
        answers: [NOT_FOUND],
      },
    ],
  };
}

function realtimeTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const at = jsText(c.name), dart = dartValue(c.name);
  return {
    id: 'realtime', group: 'Records', title: 'Realtime', off: '',
    text: ['Get a message when a record is created, changed or deleted. The connection stays open, and the SDK opens it again when it breaks.'],
    examples: examples(ctx, `
// every record the list rule lets you see
await pb.collection(${at}).subscribe('*', (e) => {
  console.log(e.action, e.record); // create, update or delete
});

// one record, by the view rule
await pb.collection(${at}).subscribe('RECORD_ID', (e) => {
  console.log(e.action, e.record);
});

// stop listening: to one record, or to everything in the collection
await pb.collection(${at}).unsubscribe('RECORD_ID');
await pb.collection(${at}).unsubscribe();`, `
// every record the list rule lets you see
await pb.collection(${dart}).subscribe('*', (e) {
  print('\${e.action} \${e.record}'); // create, update or delete
});

// one record, by the view rule
await pb.collection(${dart}).subscribe('RECORD_ID', (e) {
  print('\${e.action} \${e.record}');
});

// stop listening: to one record, or to everything in the collection
await pb.collection(${dart}).unsubscribe('RECORD_ID');
await pb.collection(${dart}).unsubscribe();`, `
# open the connection: the first message holds your clientId
${curl(`${ctx.url}/api/realtime`, '-N')}

# in another terminal, say what you want to hear about
${post(`${ctx.url}/api/realtime`, { clientId: 'CLIENT_ID', subscriptions: [`${c.name}/*`] }, needsToken(c.listRule))}`),
    endpoints: [
      { title: 'Connect', method: 'GET', path: '/api/realtime', access: OPEN, answers: [{ status: 200, when: 'Messages, as they happen (text/event-stream). One of them', body: { action: 'create', record: record(c) } }] },
      {
        title: 'Subscribe', method: 'POST', path: '/api/realtime',
        access: { who: `Everybody. You hear about the records that the ${c.listRule === c.viewRule ? 'list and view rules let' : 'list rule (for `*`) or the view rule (for one record) lets'} you see.` },
        body: [
          { name: 'clientId', type: 'text', required: true, text: 'The id from the first message of the connection.' },
          { name: 'subscriptions', type: 'list of texts', text: `What to listen to: \`${c.name}/*\` or \`${c.name}/RECORD_ID\`. The list replaces the one before.` },
        ],
        answers: [DONE, { status: 404, when: 'No open connection with this id', body: error(404, 'Missing or invalid client id.') }],
      },
    ],
  };
}

function batchTopic(c: CollectionModel, ctx: ApiContext): ApiTopic {
  const at = jsText(c.name), dart = dartValue(c.name), all = body(c, false);
  // what a new record needs, or one field to show something
  const needed = c.type === 'auth' ? ['email', 'password', 'passwordConfirm'] : [];
  for (const f of writable(c)) if (f.required && f.name in all) needed.push(f.name);
  const b: Body = Object.fromEntries(Object.entries(all).filter(([k], i) => needed.includes(k) || (!needed.length && i === 0)));
  const files = Object.keys(b).filter((k) => isExpression(b[k]));
  const change = Object.fromEntries(Object.entries(withoutFiles(all)).filter(([k]) => !['email', 'password', 'passwordConfirm'].includes(k)).slice(0, 1));
  const records = `/api/collections/${c.name}/records`;
  const calls = {
    requests: [
      { method: 'POST', url: records, body: withoutFiles(b) },
      { method: 'PATCH', url: `${records}/RECORD_ID`, body: change },
      { method: 'DELETE', url: `${records}/OTHER_RECORD_ID` },
    ],
  };
  const token = [c.createRule, c.updateRule, c.deleteRule].every((r) => r === '') ? '' : TOKEN;
  return {
    id: 'batch', group: 'Records', title: 'Batch', off: ctx.batch ? '' : 'The batch API is off. Switch it on under Settings.',
    text: ['Several changes in one request: all of them happen, or none. The rules of each call hold as if it came alone.'],
    examples: examples(ctx, `
const batch = pb.createBatch();
batch.collection(${at}).create(${jsValue(b)});
batch.collection(${at}).update('RECORD_ID', ${jsValue(change)});
batch.collection(${at}).delete('OTHER_RECORD_ID');

const results = await batch.send();${files.length ? '\n// fileInput is an <input type="file"> of your page' : ''}`, `
final batch = pb.createBatch();
batch.collection(${dart}).create(body: ${dartValue(withoutFiles(b))}${files.length ? `, files: [
  // import 'package:http/http.dart' as http;
  await http.MultipartFile.fromPath(${dartValue(files[0])}, 'example.png'),
]` : ''});
batch.collection(${dart}).update('RECORD_ID', body: ${dartValue(change)});
batch.collection(${dart}).delete('OTHER_RECORD_ID');

final results = await batch.send();`, files.length
      ? curl(`${ctx.url}/api/batch`, token, `--form-string ${sh(`@jsonPayload=${JSON.stringify(calls)}`)}`, ...files.map((k) => `-F ${sh(`requests.0.${k}=@example.png`)}`))
      : post(`${ctx.url}/api/batch`, calls, token)),
    endpoints: [{
      title: 'Batch', method: 'POST', path: '/api/batch', access: { who: "Everybody. Each call in it needs what its rule asks for." },
      body: [{ name: 'requests', type: 'list of objects', required: true, text: 'The calls, in order. Each has a `method` (`POST` creates, `PATCH` updates, `PUT` updates or creates by the `id` in its body, `DELETE` deletes), a `url` and a `body`. A file goes beside them in `multipart/form-data`, as `requests.0.field name`.' }],
      answers: [
        { status: 200, when: 'What each call answered', body: [{ body: record(c), status: 200 }, { body: record(c), status: 200 }, { body: null, status: 204 }] },
        {
          status: 400, when: 'One call failed (here the first), so nothing was changed',
          body: error(400, 'Batch transaction failed.', { requests: { 0: { code: 'batch_request_failed', message: 'Batch request failed.', response: error(404, "The requested resource wasn't found.") } } }),
        },
        { status: 403, when: 'The batch API is off in the settings', body: error(403, 'Batch requests are not allowed.') },
      ],
    }],
  };
}

// ---- sign-in -------------------------------------------------------------------------------------------------------------

const SIGNED_IN_JS = `
// the SDK keeps the token and sends it with every call
console.log(pb.authStore.isValid, pb.authStore.token, pb.authStore.record.id);

// sign out
pb.authStore.clear();`;
const SIGNED_IN_DART = `
// the SDK keeps the token and sends it with every call
print('\${pb.authStore.isValid} \${pb.authStore.token} \${pb.authStore.record?.id}');

// sign out
pb.authStore.clear();`;

/** The answer of every sign-in: with two sign-in methods asked for (MFA), the first one gives an mfaId instead. */
function signedIn(c: CollectionModel, more: Body = {}): ApiAnswer[] {
  const ok: ApiAnswer = { status: 200, when: 'Signed in', body: { ...more, record: record(c), token: 'TOKEN' } };
  return c['mfa']?.enabled ? [ok, { status: 401, when: 'The first of the two sign-in methods was right: send this `mfaId` with the second one', body: { mfaId: 'MFA_ID' } }] : [ok];
}
const MFA_PARAM: ApiParam = { name: 'mfaId', type: 'text', text: 'The id from the first sign-in method, when this is the second one.' };
const mfaParam = (c: CollectionModel): ApiParam[] => (c['mfa']?.enabled ? [MFA_PARAM] : []);
const mfaText = (c: CollectionModel): string[] => (c['mfa']?.enabled ? ['This collection asks for two sign-in methods. The first one answers a 401 with an `mfaId`; pass it to the second one: `{ mfaId: error.response.mfaId }`.'] : []);
const signInAccess = (c: CollectionModel): ApiAccess => access(c['authRule'] as string | null, 'Everybody else gets a 403.');

function signInTopics(c: CollectionModel, ctx: ApiContext): ApiTopic[] {
  const at = jsText(c.name), dart = dartValue(c.name), base = `/api/collections/${c.name}`, address = ctx.url + base;
  const identities: string[] = c['passwordAuth']?.identityFields ?? [], superusers = c.name === '_superusers';
  const providers: string[] = (c['oauth2']?.providers ?? []).map((p: { name: string }) => p.name), provider = providers[0] ?? 'google';
  const topics: (ApiTopic | false)[] = [
    {
      id: 'auth-methods', group: 'Sign-in', title: 'Sign-in methods', off: '',
      text: ['Which ways to sign in are switched on: for a sign-in page that shows only those.'],
      examples: examples(ctx, `const methods = await pb.collection(${at}).listAuthMethods();`, `final methods = await pb.collection(${dart}).listAuthMethods();`, curl(`${address}/auth-methods`)),
      endpoints: [{
        title: 'Sign-in methods', method: 'GET', path: `${base}/auth-methods`, access: OPEN, query: [FIELDS],
        answers: [{
          status: 200, when: 'The methods',
          body: {
            password: { identityFields: c['passwordAuth']?.enabled ? identities : [], enabled: Boolean(c['passwordAuth']?.enabled) },
            oauth2: { providers: c['oauth2']?.enabled ? providers.map((name) => ({ name, displayName: '...', logo: '...', state: '...', authURL: '...', codeVerifier: '...', codeChallenge: '...', codeChallengeMethod: 'S256' })) : [], enabled: Boolean(c['oauth2']?.enabled) },
            mfa: { enabled: Boolean(c['mfa']?.enabled), duration: c['mfa']?.enabled ? c['mfa'].duration : 0 },
            otp: { enabled: Boolean(c['otp']?.enabled), duration: c['otp']?.enabled ? c['otp'].duration : 0 },
          },
        }],
      }],
    },
    {
      id: 'auth-with-password', group: 'Sign-in', title: 'With a password', off: c['passwordAuth']?.enabled ? '' : 'Signing in with a password is off for this collection.',
      text: [`Signs in with ${identities.map((i) => '`' + i + '`').join(' or ') || 'an email'} and a password.`, ...mfaText(c)],
      examples: examples(ctx,
        `const auth = await pb.collection(${at}).authWithPassword('test@example.com', 'YOUR_PASSWORD');\n${SIGNED_IN_JS}`,
        `final auth = await pb.collection(${dart}).authWithPassword('test@example.com', 'YOUR_PASSWORD');\n${SIGNED_IN_DART}`,
        post(`${address}/auth-with-password`, { identity: 'test@example.com', password: 'YOUR_PASSWORD' })),
      endpoints: [{
        title: 'Sign in with a password', method: 'POST', path: `${base}/auth-with-password`, access: signInAccess(c),
        body: [
          { name: 'identity', type: 'text', required: true, text: `The ${identities.map((i) => '`' + i + '`').join(' or ') || 'email'} of the record.` },
          { name: 'password', type: 'text', required: true, text: 'The password.' },
          ...(identities.length > 1 ? [{ name: 'identityField', type: 'text', text: 'Look only in this field. Without it, the server finds the right one.' }] : []),
          ...mfaParam(c),
        ],
        query: [EXPAND, FIELDS],
        answers: [...signedIn(c), { status: 400, when: 'A wrong password, or no such record', body: error(400, 'Failed to authenticate.') }],
      }],
    },
    !superusers && {
      id: 'auth-with-oauth2', group: 'Sign-in', title: 'With OAuth2', off: c['oauth2']?.enabled ? '' : 'OAuth2 is off for this collection.',
      text: [
        `Signs in with an account from somewhere else, and creates the record the first time.${providers.length ? ` Set up here: ${providers.map((p) => '`' + p + '`').join(', ')}.` : ''}`,
        `Give the provider this redirect address: \`${ctx.url}/api/oauth2-redirect\`.`, ...mfaText(c),
      ],
      examples: examples(ctx, `
// opens the provider's page in a popup: call it from a click
const auth = await pb.collection(${at}).authWithOAuth2({ provider: ${jsText(provider)} });
${SIGNED_IN_JS}`, `
// import 'package:url_launcher/url_launcher.dart';
final auth = await pb.collection(${dart}).authWithOAuth2(${dartValue(provider)}, (url) async {
  await launchUrl(url);
});
${SIGNED_IN_DART}`, `
# after your own redirect page got a code from the provider
${post(`${address}/auth-with-oauth2`, { provider, code: 'OAUTH2_CODE', codeVerifier: 'CODE_VERIFIER', redirectURL: 'REDIRECT_URL' })}`),
      endpoints: [{
        title: 'Sign in with a code from the provider', method: 'POST', path: `${base}/auth-with-oauth2`, access: signInAccess(c),
        body: [
          { name: 'provider', type: 'text', required: true, text: `The provider's name, for example \`${provider}\`.` },
          { name: 'code', type: 'text', required: true, text: 'The code the provider sent to your redirect address.' },
          { name: 'codeVerifier', type: 'text', text: 'The `codeVerifier` from "Sign-in methods", for providers that use PKCE.' },
          { name: 'redirectURL', type: 'text', text: 'The redirect address the code was asked for, exactly as it was then.' },
          { name: 'createData', type: 'object', text: 'Fields for the record, when this is the first sign-in. JSON only, no files.' }, ...mfaParam(c),
        ],
        query: [EXPAND, FIELDS],
        answers: [...signedIn(c, { meta: { accessToken: '...', avatarURL: '...', email: 'test@example.com', expiry: DATE, id: '...', isNew: false, name: '...', rawUser: {}, refreshToken: '...', username: '...' } }), { status: 400, when: 'Something is missing, or the provider refused the code', body: error(400, 'An error occurred while loading the submitted data.', blank('code', 'provider')) }],
      }],
    },
    {
      id: 'auth-with-otp', group: 'Sign-in', title: 'With a one-time password', off: c['otp']?.enabled ? '' : 'One-time passwords are off for this collection.',
      text: ['Sends a password by email that works once and only for a short time. Using it also confirms the email address.', 'The first call answers with an `otpId` even when nobody has this address, so it gives nothing away.', ...mfaText(c)],
      examples: examples(ctx, `
const { otpId } = await pb.collection(${at}).requestOTP('test@example.com');

// ask for the password from the email, then
const auth = await pb.collection(${at}).authWithOTP(otpId, 'ONE_TIME_PASSWORD');
${SIGNED_IN_JS}`, `
final request = await pb.collection(${dart}).requestOTP('test@example.com');

// ask for the password from the email, then
final auth = await pb.collection(${dart}).authWithOTP(request.otpId, 'ONE_TIME_PASSWORD');
${SIGNED_IN_DART}`, `
# send the email
${post(`${address}/request-otp`, { email: 'test@example.com' })}

# sign in with the password from it
${post(`${address}/auth-with-otp`, { otpId: 'OTP_ID', password: 'ONE_TIME_PASSWORD' })}`),
      endpoints: [
        {
          title: 'Send the email', method: 'POST', path: `${base}/request-otp`, access: OPEN, body: [{ name: 'email', type: 'text', required: true, text: 'Where to send the password.' }],
          answers: [{ status: 200, when: 'Sent, if the address is known', body: { otpId: 'OTP_ID' } }, missing('email')],
        },
        {
          title: 'Sign in', method: 'POST', path: `${base}/auth-with-otp`, access: signInAccess(c),
          body: [{ name: 'otpId', type: 'text', required: true, text: 'The id from the first call.' }, { name: 'password', type: 'text', required: true, text: 'The password from the email.' }, ...mfaParam(c)],
          query: [EXPAND, FIELDS], answers: [...signedIn(c), { status: 400, when: 'A wrong or old password', body: error(400, 'Invalid or expired OTP.') }],
        },
      ],
    },
    {
      id: 'auth-refresh', group: 'Sign-in', title: 'Refresh', off: '',
      text: ['Checks the token you have, and answers with a new one and the record as it is now. Apps call it when a page loads.'],
      examples: examples(ctx, `const auth = await pb.collection(${at}).authRefresh();`, `final auth = await pb.collection(${dart}).authRefresh();`, curl(`${address}/auth-refresh`, '-X POST', TOKEN)),
      endpoints: [{
        title: 'Refresh', method: 'POST', path: `${base}/auth-refresh`, access: { who: `Everybody who is signed in with \`${c.name}\`.` }, query: [EXPAND, FIELDS],
        answers: [{ status: 200, when: 'The new token', body: { record: record(c), token: 'TOKEN' } }, NO_TOKEN],
      }],
    },
    !superusers && {
      id: 'verification', group: 'Sign-in', title: 'Verification', off: '',
      text: ["Confirms that an email address belongs to the user. The email links to a page of this server; to use a page of your own, change the link in the collection's email template."],
      examples: examples(ctx, `
await pb.collection(${at}).requestVerification('test@example.com');

// on your own page, with the token from the link
await pb.collection(${at}).confirmVerification('EMAIL_TOKEN');`, `
await pb.collection(${dart}).requestVerification('test@example.com');

// on your own page, with the token from the link
await pb.collection(${dart}).confirmVerification('EMAIL_TOKEN');`, `
# send the email
${post(`${address}/request-verification`, { email: 'test@example.com' })}

# with the token from the link
${post(`${address}/confirm-verification`, { token: 'EMAIL_TOKEN' })}`),
      endpoints: [
        { title: 'Send the email', method: 'POST', path: `${base}/request-verification`, access: OPEN, body: [{ name: 'email', type: 'text', required: true, text: 'The address to confirm. The answer is the same when nobody has it.' }], answers: [DONE, missing('email')] },
        { title: 'Confirm', method: 'POST', path: `${base}/confirm-verification`, access: OPEN, body: [{ name: 'token', type: 'text', required: true, text: 'The token from the link in the email.' }], answers: [DONE, missing('token')] },
      ],
    },
    {
      id: 'password-reset', group: 'Sign-in', title: 'Password reset', off: c['passwordAuth']?.enabled ? '' : 'Signing in with a password is off for this collection.',
      text: ['Sends an email with a link to set a new password. The new password signs the record out everywhere.'],
      examples: examples(ctx, `
await pb.collection(${at}).requestPasswordReset('test@example.com');

// on your own page, with the token from the link
await pb.collection(${at}).confirmPasswordReset('EMAIL_TOKEN', 'NEW_PASSWORD', 'NEW_PASSWORD');`, `
await pb.collection(${dart}).requestPasswordReset('test@example.com');

// on your own page, with the token from the link
await pb.collection(${dart}).confirmPasswordReset('EMAIL_TOKEN', 'NEW_PASSWORD', 'NEW_PASSWORD');`, `
# send the email
${post(`${address}/request-password-reset`, { email: 'test@example.com' })}

# with the token from the link
${post(`${address}/confirm-password-reset`, { token: 'EMAIL_TOKEN', password: 'NEW_PASSWORD', passwordConfirm: 'NEW_PASSWORD' })}`),
      endpoints: [
        { title: 'Send the email', method: 'POST', path: `${base}/request-password-reset`, access: OPEN, body: [{ name: 'email', type: 'text', required: true, text: 'The address. The answer is the same when nobody has it.' }], answers: [DONE, missing('email')] },
        {
          title: 'Set the new password', method: 'POST', path: `${base}/confirm-password-reset`, access: OPEN,
          body: [{ name: 'token', type: 'text', required: true, text: 'The token from the link in the email.' }, { name: 'password', type: 'text', required: true, text: 'The new password.' }, { name: 'passwordConfirm', type: 'text', required: true, text: 'The new password again.' }],
          answers: [DONE, missing('token', 'password', 'passwordConfirm')],
        },
      ],
    },
    // superusers change their own email directly, and the server refuses this for them
    !superusers && {
      id: 'email-change', group: 'Sign-in', title: 'Email change', off: '',
      text: ['Sends a link to the new address, which confirms it. The change signs the record out everywhere.'],
      examples: examples(ctx, `
// signed in as the record
await pb.collection(${at}).requestEmailChange('new@example.com');

// on your own page, with the token from the link and the record's password
await pb.collection(${at}).confirmEmailChange('EMAIL_TOKEN', 'YOUR_PASSWORD');`, `
// signed in as the record
await pb.collection(${dart}).requestEmailChange('new@example.com');

// on your own page, with the token from the link and the record's password
await pb.collection(${dart}).confirmEmailChange('EMAIL_TOKEN', 'YOUR_PASSWORD');`, `
# send the email
${post(`${address}/request-email-change`, { newEmail: 'new@example.com' }, TOKEN)}

# with the token from the link
${post(`${address}/confirm-email-change`, { token: 'EMAIL_TOKEN', password: 'YOUR_PASSWORD' })}`),
      endpoints: [
        { title: 'Send the email', method: 'POST', path: `${base}/request-email-change`, access: { who: `Everybody who is signed in with \`${c.name}\`.` }, body: [{ name: 'newEmail', type: 'text', required: true, text: 'The new address.' }], answers: [DONE, missing('newEmail'), NO_TOKEN] },
        { title: 'Confirm', method: 'POST', path: `${base}/confirm-email-change`, access: OPEN, body: [{ name: 'token', type: 'text', required: true, text: 'The token from the link in the email.' }, { name: 'password', type: 'text', required: true, text: "The record's password." }], answers: [DONE, missing('token', 'password')] },
      ],
    },
  ];
  return topics.filter((t) => t !== false);
}

/** Everything an app can do with this collection. */
export function apiTopics(c: CollectionModel, ctx: ApiContext): ApiTopic[] {
  const records = [listTopic(c, ctx), viewTopic(c, ctx)];
  if (c.type !== 'view') records.push(createTopic(c, ctx), updateTopic(c, ctx), deleteTopic(c, ctx));
  if (c.fields.some((f) => f.type === 'file' && !f.hidden)) records.push(filesTopic(c, ctx));
  if (c.type !== 'view') records.push(realtimeTopic(c, ctx), batchTopic(c, ctx));
  return c.type === 'auth' ? [...records, ...signInTopics(c, ctx)] : records;
}

/** Text with `code` in backticks, as its parts: every second one is code. */
export const textParts = (text: string): string[] => text.split('`');

/** What gets a colour, as (a text in quotes)|(a comment). JSON's names come first, without a group: they keep the plain colour. */
const COLOURED: Record<Language | 'json', RegExp> = {
  js: /('(?:[^'\\]|\\.)*')|(\/\/[^\n]*)/g,
  dart: /('(?:[^'\\]|\\.)*')|(\/\/[^\n]*)/g,
  curl: /('(?:[^'\\]|\\.)*')|(#[^\n]*)/g,
  json: /"(?:[^"\\]|\\.)*"(?=\s*:)|("(?:[^"\\]|\\.)*")/g,
};

/** An example's text in pieces to colour: comments, texts in quotes, and the rest. */
export function codeParts(code: string, language: Language | 'json'): { kind: '' | 'comment' | 'text'; text: string }[] {
  const parts: { kind: '' | 'comment' | 'text'; text: string }[] = [];
  let at = 0;
  for (const m of code.matchAll(COLOURED[language])) {
    const kind = m[1] !== undefined ? 'text' : m[2] !== undefined ? 'comment' : '';
    if (!kind) continue;
    if (m.index > at) parts.push({ kind: '', text: code.slice(at, m.index) });
    parts.push({ kind, text: m[0] });
    at = m.index + m[0].length;
  }
  if (at < code.length) parts.push({ kind: '', text: code.slice(at) });
  return parts;
}
