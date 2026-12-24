/** The parts of a CREATE INDEX statement (PocketBase's parseIndex and buildIndex in its admin UI). */
export interface IndexParts {
  unique: boolean;
  optional: boolean;
  schema: string;
  name: string;
  table: string;
  columns: { name: string; collate: string; sort: string }[];
  where: string;
}

const INDEX = /^\s*create\s+(unique\s+)?\s*index\s*(if\s+not\s+exists\s+)?(\S*)\s+on\s+(\S*)\s*\(([\s\S]*?)\)(?:\s*where\s+([\s\S]*?))?\s*$/i;
const COLUMN = /^([\s\S]+?)(?:\s+collate\s+([\w]+))?(?:\s+(asc|desc))?$/i;
const unquote = (s: string): string => s.trim().replace(/^["'`[{]|["'`\]}]$/g, '');

/** The statement's parts, or null when it isn't a CREATE INDEX this can read (an expression with brackets, for example). */
export function parseIndex(sql: string): IndexParts | null {
  const m = INDEX.exec(sql.trim());
  if (!m) return null;
  const names = (m[3] ?? '').split('.');
  const columns = m[5].split(',').map((c) => COLUMN.exec(c.trim())).filter((c) => c !== null)
    .map((c) => ({ name: unquote(c[1]), collate: c[2] ?? '', sort: c[3]?.toUpperCase() ?? '' }));
  return {
    unique: !!m[1], optional: !!m[2], schema: names.length === 2 ? unquote(names[0]) : '', name: unquote(names[names.length - 1]),
    table: unquote(m[4]), columns, where: m[6]?.trim() ?? '',
  };
}

export function buildIndex(p: IndexParts): string {
  const columns = p.columns.map((c) => (/[( ]/.test(c.name) ? c.name : '`' + c.name + '`')
    + (c.collate ? ` COLLATE ${c.collate}` : '') + (c.sort ? ` ${c.sort}` : ''));
  return 'CREATE ' + (p.unique ? 'UNIQUE ' : '') + 'INDEX ' + (p.optional ? 'IF NOT EXISTS ' : '') + (p.schema ? '`' + p.schema + '`.' : '')
    + '`' + (p.name || 'idx_' + randomId(10)) + '` ON `' + p.table + '` ('
    + (columns.length > 1 ? '\n  ' + columns.join(',\n  ') + '\n' : columns.join('')) + ')' + (p.where ? ' WHERE ' + p.where : '');
}

/**
 * The indexes after the form's field changes: a renamed column gets its new name, and an index on a removed field goes
 * with it, as in PocketBase's admin UI. Statements that can't be read stay as they are.
 */
export function followFields(indexes: string[], renamed: Map<string, string>, removed: Set<string>): string[] {
  return indexes.flatMap((sql) => {
    const p = parseIndex(sql);
    if (!p) return [sql];
    if (p.columns.some((c) => removed.has(c.name))) return [];
    if (!p.columns.some((c) => renamed.has(c.name))) return [sql];
    return [buildIndex({ ...p, columns: p.columns.map((c) => ({ ...c, name: renamed.get(c.name) ?? c.name })) })];
  });
}

/** Random letters and digits from the browser's secure generator. */
export function randomId(length: number): string {
  const alphabet = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789';
  let out = '';
  while (out.length < length)
    for (const b of crypto.getRandomValues(new Uint8Array(length)))
      if (b < 248 && out.length < length) out += alphabet[b % 62]; // 248 = 4 * 62: every character equally likely
  return out;
}
