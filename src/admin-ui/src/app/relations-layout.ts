// Where everything stands in the relations diagram (TASKS B47): plain data without Angular, because a test runs it
// (tests/tools/relations-layout.test.mjs). So this file uses only types from outside, and no TypeScript that Node can't
// strip.
//
// A collection stands left of the ones it points to, so the arrows run to the right: `comments` | `posts` | `users`.
// Collections that belong together form a group, the largest group comes first, and collections without any relation fill
// the space below. The same collections always give the same picture.
import type { CollectionField, CollectionModel } from 'pocketbase';

export const TABLE_WIDTH = 230;
export const HEAD_HEIGHT = 34;
export const ROW_HEIGHT = 24;
const GAP_X = 96, GAP_Y = 28, EDGE = 52;

export interface DiagramField {
  name: string;
  type: string;
  hidden: boolean;
  /** The name of the collection it points to, also when that one isn't in the picture. */
  to?: string;
  many?: boolean;
}
export interface DiagramTable {
  id: string;
  name: string;
  type: string;
  system: boolean;
  fields: DiagramField[];
  x: number;
  y: number;
  height: number;
}
export interface DiagramLine { from: string; to: string; field: string; path: string; }
export interface Diagram { width: number; height: number; tables: DiagramTable[]; lines: DiagramLine[]; }
export interface DiagramOptions {
  /** With the system collections. */
  system: boolean;
  /** Every field, or only the id and the relations. */
  allFields: boolean;
}

const byName = (a: DiagramTable, b: DiagramTable): number => (a.name < b.name ? -1 : a.name > b.name ? 1 : 0);
const stackHeight = (tables: DiagramTable[]): number => tables.reduce((sum, t) => sum + t.height + GAP_Y, -GAP_Y);
const middle = (t: DiagramTable): number => t.y + t.height / 2;

export function relationsDiagram(collections: readonly CollectionModel[], options: DiagramOptions): Diagram {
  const names = new Map(collections.map((c) => [c.id, c.name]));
  const shownFields = (c: CollectionModel): CollectionField[] => c.fields.filter((f) => options.allFields || f.name === 'id' || f.type === 'relation');
  const tables = collections.filter((c) => options.system || !c.system).map((c): DiagramTable => {
    const fields = shownFields(c).map((f): DiagramField => ({
      name: f.name, type: f.type, hidden: Boolean(f.hidden),
      ...(f.type === 'relation' ? { to: names.get(f['collectionId'] as string) ?? '?', many: ((f['maxSelect'] as number | undefined) ?? 1) > 1 } : {}),
    }));
    return { id: c.id, name: c.name, type: c.type, system: Boolean(c.system), fields, x: 0, y: 0, height: HEAD_HEIGHT + fields.length * ROW_HEIGHT };
  }).sort(byName);
  const byId = new Map(tables.map((t) => [t.id, t]));
  const relations = collections.flatMap((c) => c.fields.filter((f) => f.type === 'relation').map((f) => ({ from: c.id, to: f['collectionId'] as string, field: f.name })))
    .filter((r) => byId.has(r.from) && byId.has(r.to));

  // who points to whom, once for each pair
  const targets = new Map(tables.map((t) => [t.id, new Set<string>()])), neighbours = new Map(tables.map((t) => [t.id, new Set<string>()]));
  for (const r of relations) {
    if (r.from !== r.to) targets.get(r.from)!.add(r.to);
    neighbours.get(r.from)!.add(r.to);
    neighbours.get(r.to)!.add(r.from);
  }

  const groups: DiagramTable[][] = [], alone: DiagramTable[] = [], seen = new Set<string>();
  for (const t of tables) {
    if (seen.has(t.id)) continue;
    if (!neighbours.get(t.id)!.size) { alone.push(t); continue; }
    const group: DiagramTable[] = [], open = [t.id];
    seen.add(t.id);
    for (let id = open.pop(); id !== undefined; id = open.pop()) {
      group.push(byId.get(id)!);
      for (const n of neighbours.get(id)!) if (!seen.has(n)) { seen.add(n); open.push(n); }
    }
    groups.push(group.sort(byName));
  }

  // each group as a block that starts at 0,0; then the blocks in rows, and the rest below them
  const blocks = groups.map((group) => ({ group, ...arrange(group, targets, neighbours) })).sort((a, b) => b.group.length - a.group.length || byName(a.group[0], b.group[0]));
  const area = tables.reduce((sum, t) => sum + (TABLE_WIDTH + GAP_X) * (t.height + GAP_Y), 0);
  const across = Math.max(TABLE_WIDTH, Math.sqrt(area * 1.7), ...blocks.map((b) => b.width));
  let x = 0, y = 0, rowHeight = 0;
  for (const b of blocks) {
    if (x > 0 && x + b.width > across) { x = 0; y += rowHeight + 2 * GAP_Y; rowHeight = 0; }
    for (const t of b.group) { t.x += x; t.y += y; }
    x += b.width + GAP_X;
    rowHeight = Math.max(rowHeight, b.height);
  }
  if (alone.length) {
    const top = blocks.length ? y + rowHeight + 2 * GAP_Y : 0;
    const columns = new Array<number>(Math.max(1, Math.min(alone.length, Math.floor((across + GAP_Y) / (TABLE_WIDTH + GAP_Y))))).fill(top);
    for (const t of alone) {
      const shortest = columns.indexOf(Math.min(...columns));
      t.x = shortest * (TABLE_WIDTH + GAP_Y);
      t.y = columns[shortest];
      columns[shortest] += t.height + GAP_Y;
    }
  }
  for (const t of tables) { t.x = Math.round(t.x + EDGE); t.y = Math.round(t.y + EDGE); }

  return {
    width: Math.max(0, ...tables.map((t) => t.x + TABLE_WIDTH)) + EDGE,
    height: Math.max(0, ...tables.map((t) => t.y + t.height)) + EDGE,
    tables,
    lines: relations.map((r) => ({ ...r, path: line(byId.get(r.from)!, r.field, byId.get(r.to)!) })),
  };
}

/** Puts a group's tables into columns, each left of the ones it points to; gives the size of the block. */
function arrange(group: DiagramTable[], targets: Map<string, Set<string>>, neighbours: Map<string, Set<string>>): { width: number; height: number } {
  // how many steps a table is from the end; a relation that closes a circle doesn't count
  const steps = new Map<string, number>(), path = new Set<string>();
  const stepsOf = (id: string): number => {
    const known = steps.get(id);
    if (known !== undefined) return known;
    path.add(id);
    let most = 0;
    for (const to of [...targets.get(id)!].sort()) if (!path.has(to)) most = Math.max(most, 1 + stepsOf(to));
    path.delete(id);
    steps.set(id, most);
    return most;
  };
  for (const t of group) stepsOf(t.id);
  const layers: DiagramTable[][] = Array.from({ length: Math.max(...steps.values()) + 1 }, () => []);
  for (const t of group) layers[layers.length - 1 - steps.get(t.id)!].push(t);

  // a column that would be far taller than the block is wide becomes several
  const byId = new Map(group.map((t) => [t.id, t]));
  settle(layers, byId, neighbours);
  const area = group.reduce((sum, t) => sum + (TABLE_WIDTH + GAP_X) * (t.height + GAP_Y), 0);
  const tallest = Math.max(600, Math.sqrt(area), ...group.map((t) => t.height));
  const columns = layers.flatMap((layer) => {
    const parts: DiagramTable[][] = [[]];
    for (const t of layer) {
      const last = parts[parts.length - 1];
      if (last.length && stackHeight([...last, t]) > tallest) parts.push([t]);
      else last.push(t);
    }
    return parts;
  });
  settle(columns, byId, neighbours);
  columns.forEach((column, i) => { for (const t of column) t.x = i * (TABLE_WIDTH + GAP_X); });
  return { width: columns.length * (TABLE_WIDTH + GAP_X) - GAP_X, height: Math.max(...columns.map(stackHeight)) };
}

/** Orders each column by where its tables' neighbours are, so that fewer lines cross, and stacks it around the middle. */
function settle(columns: DiagramTable[][], byId: Map<string, DiagramTable>, neighbours: Map<string, Set<string>>): void {
  const height = Math.max(...columns.map(stackHeight));
  const stack = (column: DiagramTable[]): void => {
    let y = (height - stackHeight(column)) / 2;
    for (const t of column) { t.y = y; y += t.height + GAP_Y; }
  };
  columns.forEach(stack);
  for (let round = 0; round < 8; round++) {
    for (const column of round % 2 ? columns : [...columns].reverse()) {
      const wanted = new Map(column.map((t) => {
        const others = [...neighbours.get(t.id)!].map((id) => byId.get(id)!).filter((n) => !column.includes(n));
        return [t.id, others.length ? others.reduce((sum, n) => sum + middle(n), 0) / others.length : middle(t)];
      }));
      column.sort((a, b) => wanted.get(a.id)! - wanted.get(b.id)! || byName(a, b));
      stack(column);
    }
  }
}

/** From a relation field to the id it holds: a curve from one side to the other, or round the right side in one column. */
function line(from: DiagramTable, field: string, to: DiagramTable): string {
  const row = (t: DiagramTable, name: string): number => {
    const i = t.fields.findIndex((f) => f.name === name);
    return t.y + (i < 0 ? HEAD_HEIGHT / 2 : HEAD_HEIGHT + (i + .5) * ROW_HEIGHT);
  };
  const y1 = row(from, field), y2 = row(to, 'id');
  const toRight = to.x >= from.x + TABLE_WIDTH, toLeft = from.x >= to.x + TABLE_WIDTH;
  const x1 = toLeft ? from.x : from.x + TABLE_WIDTH, x2 = toRight ? to.x : to.x + TABLE_WIDTH;
  const bend = toRight || toLeft ? Math.min(140, Math.max(44, Math.abs(x2 - x1) / 2)) : 44;
  return `M ${x1} ${y1} C ${x1 + (toLeft ? -bend : bend)} ${y1} ${x2 + (toRight ? -bend : bend)} ${y2} ${x2} ${y2}`;
}
