import { Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { CollectionModel } from 'pocketbase';
import { errorText, Pb } from './pb';

type Item = Record<string, unknown>;

/** What an import would do, worked out against the current collections as the server matches them (id, or name in any case). */
interface Review {
  created: string[];
  updated: string[];
  deleted: string[];
  /** "collection.field" for each field deleteMissing would remove from a listed collection. */
  deletedFields: string[];
}

/** The export: every collection as the API gives it, without its timestamps (a new server sets its own). */
const exportItem = (c: CollectionModel): Item => {
  const { created: _created, updated: _updated, ...rest } = c as unknown as Item;
  return rest;
};

@Component({
  selector: 'sb-collections-io',
  imports: [FormsModule],
  template: `
    <header class="bar"><h1>Import and export collections</h1></header>
    <p class="muted">The collections' settings as JSON: their fields, rules, indexes and options, without any records. Export them from one server and import them into another, or keep them as a copy of the schema.</p>

    <section class="card" aria-labelledby="export-head">
      <div class="bar">
        <h2 id="export-head">Export</h2>
        <div class="actions">
          <button (click)="copy()" [disabled]="!exported()">Copy</button>
          <button class="primary" (click)="download()" [disabled]="!exported()">Download JSON</button>
        </div>
      </div>
      <label for="export-json" class="muted small">{{ exportCount() }} collections</label>
      <textarea id="export-json" name="exportJson" rows="10" readonly [value]="exported()"></textarea>
      @if (copied()) { <p class="ok" role="status">Copied.</p> }
    </section>

    <section class="card" aria-labelledby="import-head">
      <div class="bar">
        <h2 id="import-head">Import</h2>
        <label class="upload">
          <input type="file" accept=".json,application/json" name="importFile" (change)="loadFile($event)" [disabled]="busy()" />
          <span>Load a JSON file</span>
        </label>
      </div>
      <label for="import-json">Collections JSON (an array, as the export writes it)</label>
      <textarea id="import-json" name="importJson" rows="10" [ngModel]="text()" (ngModelChange)="setText($event)" placeholder='[{"name": "posts", "type": "base", "fields": [...]}]'></textarea>
      <label class="inline">
        <input type="checkbox" name="deleteMissing" [ngModel]="deleteMissing()" (ngModelChange)="deleteMissing.set($event)" />
        Delete the collections and fields that are not in the import
      </label>
      @if (parseError()) { <p class="error" role="alert">{{ parseError() }}</p> }
      @if (review(); as r) {
        <div class="review" aria-live="polite">
          <h3>What the import does</h3>
          @if (r.created.length) { <p><strong>New:</strong> {{ r.created.join(', ') }}</p> }
          @if (r.updated.length) { <p><strong>Changed:</strong> {{ r.updated.join(', ') }}</p> }
          @if (r.deleted.length) { <p class="danger-text"><strong>Deleted, with all their records:</strong> {{ r.deleted.join(', ') }}</p> }
          @if (r.deletedFields.length) { <p class="danger-text"><strong>Fields deleted, with their values:</strong> {{ r.deletedFields.join(', ') }}</p> }
        </div>
      }
      @if (error()) { <pre class="error" role="alert">{{ error() }}</pre> }
      @if (message()) { <p class="ok" role="status">{{ message() }}</p> }
      <div class="actions">
        <button class="primary" (click)="import()" [disabled]="busy() || !review()">{{ busy() ? 'Importing…' : 'Import' }}</button>
        @if (text()) { <button (click)="clear()" [disabled]="busy()">Clear</button> }
      </div>
    </section>
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    h2 { font-size: 1.05rem; margin: 0; }
    h3 { font-size: .95rem; margin: 0 0 .25rem; }
    section { display: grid; gap: .5rem; margin-top: 1rem; }
    textarea { width: 100%; box-sizing: border-box; }
    .inline { display: flex; gap: .5rem; align-items: center; }
    .review { border: 1px solid var(--line); border-radius: .5rem; padding: .6rem .8rem; }
    .review p { margin: .2rem 0; }
    .danger-text { color: var(--danger); }
    pre.error { white-space: pre-wrap; font-family: var(--mono); font-size: .85rem; margin: 0; }
    .ok { color: var(--accent); margin: .25rem 0; }
    .upload { display: inline-flex; align-items: center; cursor: pointer; background: var(--panel); border: 1px solid var(--line); border-radius: .4rem; padding: .4rem .8rem; }
    .upload:focus-within { outline: 2px solid var(--accent); outline-offset: 1px; }
    .upload input { position: absolute; opacity: 0; width: 1px; height: 1px; }
  `,
})
export class CollectionsIo implements OnInit {
  private readonly pb = inject(Pb);
  readonly exported = signal('');
  readonly exportCount = signal(0);
  readonly copied = signal(false);
  readonly text = signal('');
  readonly deleteMissing = signal(false);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly message = signal('');

  private readonly parsed = computed<{ items: Item[] | null; error: string }>(() => {
    const raw = this.text().trim();
    if (!raw) return { items: null, error: '' };
    let value: unknown;
    try {
      value = JSON.parse(raw);
    } catch (err) {
      return { items: null, error: 'Not valid JSON: ' + (err instanceof Error ? err.message : String(err)) };
    }
    if (!Array.isArray(value)) return { items: null, error: 'The JSON must be an array of collections.' };
    if (value.length === 0) return { items: null, error: 'The array has no collections.' };
    if (value.some((x) => !x || typeof x !== 'object' || Array.isArray(x))) return { items: null, error: 'Each item must be a collection object.' };
    return { items: value as Item[], error: '' };
  });
  readonly parseError = computed(() => this.parsed().error);

  readonly review = computed<Review | null>(() => {
    const items = this.parsed().items;
    if (!items) return null;
    const existing = this.pb.collections();
    const matched = new Set<string>();
    const r: Review = { created: [], updated: [], deleted: [], deletedFields: [] };
    for (const item of items) {
      const id = item['id'] == null ? '' : String(item['id']);
      const name = item['name'] == null ? '' : String(item['name']);
      const key = (id || name).toLowerCase();
      const found = existing.find((c) => c.id === (id || name) || c.name.toLowerCase() === key);
      if (!found) {
        r.created.push(name || id || '(no name)');
        continue;
      }
      matched.add(found.id);
      r.updated.push(found.name === name || !name ? found.name : `${found.name} → ${name}`);
      if (this.deleteMissing() && found.type !== 'view') {
        const fields = Array.isArray(item['fields']) ? (item['fields'] as Item[]) : [];
        for (const f of found.fields) {
          if (f.system) continue;
          if (!fields.some((x) => x['id'] === f.id || x['name'] === f.name)) r.deletedFields.push(`${found.name}.${f.name}`);
        }
      }
    }
    if (this.deleteMissing()) r.deleted = existing.filter((c) => !c.system && !matched.has(c.id)).map((c) => c.name);
    return r;
  });

  ngOnInit(): void {
    void this.loadExport();
  }

  async loadExport(): Promise<void> {
    try {
      // the sidebar's list too (an import changes it); the export keeps the server's order (by creation)
      const [, ordered] = await Promise.all([
        this.pb.loadCollections(),
        this.pb.client.collections.getFullList({ batch: 200, sort: 'created' }),
      ]);
      this.exportCount.set(ordered.length);
      this.exported.set(JSON.stringify(ordered.map(exportItem), null, 2));
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  async copy(): Promise<void> {
    await navigator.clipboard.writeText(this.exported());
    this.copied.set(true);
    setTimeout(() => this.copied.set(false), 2000);
  }

  download(): void {
    const url = URL.createObjectURL(new Blob([this.exported()], { type: 'application/json' }));
    const a = document.createElement('a');
    a.href = url;
    a.download = `sb_schema_${new Date().toISOString().slice(0, 10)}.json`;
    a.click();
    URL.revokeObjectURL(url);
  }

  setText(value: string): void {
    this.text.set(value);
    this.error.set('');
    this.message.set('');
  }

  async loadFile(event: Event): Promise<void> {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (file) this.setText(await file.text());
  }

  clear(): void {
    this.setText('');
    this.deleteMissing.set(false);
  }

  async import(): Promise<void> {
    const items = this.parsed().items;
    const r = this.review();
    if (!items || !r) return;
    if ((r.deleted.length || r.deletedFields.length) &&
      !confirm('The import deletes collections or fields, with all their data. Continue?')) return;
    this.busy.set(true);
    this.error.set('');
    this.message.set('');
    try {
      await this.pb.client.collections.import(items as unknown as CollectionModel[], this.deleteMissing());
      this.message.set(`Imported ${items.length} collection${items.length === 1 ? '' : 's'}.`);
      this.text.set('');
      this.deleteMissing.set(false);
      await this.loadExport();
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
