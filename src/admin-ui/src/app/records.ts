import { Component, computed, effect, inject, signal } from '@angular/core';
import { toSignal } from '@angular/core/rxjs-interop';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router } from '@angular/router';
import { CollectionField, CollectionModel, RecordModel } from 'pocketbase';
import { ApiPreview } from './api-preview';
import { CollectionForm } from './collection-form';
import { ConfirmName } from './confirm-name';
import { Newest } from './newest';
import { errorText, Pb } from './pb';
import { RecordForm } from './record-form';
import { plainText } from './rich-text-html';

const COLUMNS = 'sb_columns';

function storedColumns(): Record<string, string[]> {
  try {
    const value: unknown = JSON.parse(localStorage.getItem(COLUMNS) ?? '{}');
    return value && typeof value === 'object' ? value as Record<string, string[]> : {};
  } catch {
    return {};
  }
}

@Component({
  selector: 'sb-records',
  imports: [FormsModule, RecordForm, CollectionForm, ConfirmName, ApiPreview],
  template: `
    @if (creatingCollection()) {
      @defer (on immediate) {
        <sb-collection-form [collection]="null" (saved)="collectionSaved($event)" (cancelled)="closeCollectionForm()" />
      } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
    } @else if (!collection()) {
      <p class="muted">Pick a collection on the left, or create one.</p>
    } @else {
      <header class="bar">
        <h1>{{ collection()!.name }} <span class="tag">{{ collection()!.type }}</span></h1>
        <div class="actions">
          <button (click)="showingApi.set(true)">API preview</button>
          @if (!pb.hideControls()) { <button (click)="editingCollection.set(true)">Edit collection</button> }
          @if (!pb.hideControls() && !readOnly()) { <button class="danger" (click)="asking.set('truncate')">Truncate</button> }
          @if (!pb.hideControls() && !collection()!.system) { <button class="danger" (click)="asking.set('delete')">Delete collection</button> }
          @if (!readOnly()) { <button class="primary" (click)="openRecord(null)">New record</button> }
        </div>
      </header>

      @if (editingCollection()) {
        @defer (on immediate) {
          <sb-collection-form [collection]="collection()" (saved)="collectionSaved($event)" (cancelled)="editingCollection.set(false)" />
        } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
      }

      <form class="filters" (ngSubmit)="page.set(1); load()">
        <input name="filter" [(ngModel)]="filter" placeholder="Filter, e.g. title ~ 'abc' && created > '2026-01-01'" aria-label="Filter" />
        <button type="submit">Apply</button>
      </form>
      <details class="columns">
        <summary class="muted small">Columns ({{ columns().length }} of {{ allColumns().length }})</summary>
        @for (f of allColumns(); track f.name) {
          <label class="inline"><input type="checkbox" [checked]="columns().includes(f)" (change)="toggleColumn(f.name)" [attr.aria-label]="'Show column ' + f.name" /> {{ f.name }}</label>
        }
      </details>
      @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
      @if (selected().length) {
        <div class="bar card selection" role="status">
          <span>{{ selected().length }} selected</span>
          <div class="actions">
            <button (click)="selected.set([])">Clear</button>
            <button class="danger" (click)="removeSelected()" [disabled]="loading()">Delete selected</button>
          </div>
        </div>
      }

      <div class="table-wrap">
        <table>
          <thead>
            <tr>
              @if (!readOnly()) { <th class="pick"><input type="checkbox" [checked]="items().length > 0 && selected().length === items().length" (change)="selectAll($event)" aria-label="Select every record on this page" /></th> }
              @for (f of columns(); track f.name) {
                <th><button class="link" (click)="toggleSort(f.name)">{{ f.name }} {{ sortMark(f.name) }}</button></th>
              }
              <th aria-label="Actions"></th>
            </tr>
          </thead>
          <tbody>
            @for (r of items(); track r.id) {
              <tr (click)="openRecord(r)" class="clickable">
                @if (!readOnly()) { <td class="pick" (click)="$event.stopPropagation()"><input type="checkbox" [checked]="selected().includes(r.id)" (change)="toggleSelected(r.id)" [attr.aria-label]="'Select ' + r.id" /></td> }
                @for (f of columns(); track f.name) { <td [title]="cell(r, f)">{{ cell(r, f) }}</td> }
                <td>@if (!readOnly()) { <button class="danger small" (click)="$event.stopPropagation(); remove(r)">Delete</button> }</td>
              </tr>
            } @empty {
              <tr><td [attr.colspan]="columns().length + 2" class="muted">{{ loading() ? 'Loading…' : 'No records.' }}</td></tr>
            }
          </tbody>
        </table>
      </div>
      <footer class="bar">
        <span class="muted">{{ total() }} record(s)</span>
        <div class="actions">
          <button [disabled]="page() <= 1" (click)="page.set(page() - 1); load()">Previous</button>
          <span>Page {{ page() }} / {{ pages() || 1 }}</span>
          <button [disabled]="page() >= pages()" (click)="page.set(page() + 1); load()">Next</button>
        </div>
      </footer>

      @if (editing() !== undefined) {
        @defer (on immediate) {
          <sb-record-form [collection]="collection()!" [record]="editing()!" [readOnly]="readOnly()" (saved)="recordSaved()" (cancelled)="editing.set(undefined)" />
        } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
      }
      @if (showingApi()) {
        @defer (on immediate) {
          <sb-api-preview [collection]="collection()!" (closed)="showingApi.set(false)" />
        } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
      }
      @if (asking() === 'truncate') {
        <sb-confirm-name [title]="'Delete every record of ' + collection()!.name + '?'" action="Delete every record" [word]="collection()!.name"
          text="Records in other collections that point to them with cascade delete are deleted too. This can't be undone."
          (confirmed)="truncate()" (cancelled)="asking.set(null)" />
      }
      @if (asking() === 'delete') {
        <sb-confirm-name [title]="'Delete the collection ' + collection()!.name + '?'" action="Delete the collection" [word]="collection()!.name"
          [text]="readOnly() ? 'The view goes; the records it reads stay in their own collections.' : 'The collection goes with all its records and their files. There is no undo.'"
          (confirmed)="deleteCollection()" (cancelled)="asking.set(null)" />
      }
    }
  `,
  styles: `
    .filters { display: flex; gap: .5rem; margin: .75rem 0; }
    .filters input { flex: 1; min-width: 0; }
    .columns { margin: 0 0 .5rem; }
    .columns summary { cursor: pointer; width: max-content; }
    .columns .inline { display: inline-flex; gap: .3rem; align-items: center; margin: .35rem .9rem 0 0; }
    .selection { padding: .5rem .75rem; }
    .pick { width: 1px; }
    .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: .5rem; }
    table { width: 100%; border-collapse: collapse; font-size: .9rem; }
    th, td { text-align: left; padding: .45rem .6rem; border-bottom: 1px solid var(--line); max-width: 18rem; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    th { background: var(--panel); position: sticky; top: 0; }
    tr.clickable:hover td { background: var(--hover); cursor: pointer; }
    h1 { font-size: 1.3rem; margin: 0; display: flex; gap: .5rem; align-items: center; }
  `,
})
export class Records {
  readonly pb = inject(Pb);
  private readonly route = inject(ActivatedRoute);
  private readonly router = inject(Router);
  private readonly params = toSignal(this.route.paramMap);
  private readonly query = toSignal(this.route.queryParamMap);

  readonly collection = computed(() => {
    const name = this.params()?.get('name');
    return this.pb.collections().find((c) => c.name === name) ?? null;
  });
  /** View records can't be created, changed or deleted. */
  readonly readOnly = computed(() => this.collection()?.type === 'view');
  readonly creatingCollection = computed(() => !this.params()?.get('name') && this.query()?.get('new') === '1');
  readonly allColumns = computed(() => (this.collection()?.fields ?? []).filter((f) => f.type !== 'password' && f.name !== 'tokenKey'));
  /** The chosen columns of each collection, by its id, kept in this browser. */
  private readonly chosen = signal<Record<string, string[]>>(storedColumns());
  readonly columns = computed(() => {
    const names = this.chosen()[this.collection()?.id ?? ''];
    const shown = names ? this.allColumns().filter((f) => names.includes(f.name)) : [];
    return shown.length ? shown : this.allColumns().filter((f) => !f.hidden).slice(0, 7);
  });
  /** The ids ticked on this page. */
  readonly selected = signal<string[]>([]);
  readonly asking = signal<'truncate' | 'delete' | null>(null);

  readonly items = signal<RecordModel[]>([]);
  readonly total = signal(0);
  readonly pages = signal(0);
  readonly page = signal(1);
  readonly loading = signal(false);
  readonly error = signal('');
  readonly sort = signal('-created');
  readonly editing = signal<RecordModel | null | undefined>(undefined);
  readonly editingCollection = signal(false);
  readonly showingApi = signal(false);
  private readonly newest = new Newest();
  filter = '';

  constructor() {
    effect(() => {
      const c = this.collection();
      if (!c) return;
      this.page.set(1);
      this.filter = '';
      this.asking.set(null);
      this.editingCollection.set(false);
      this.showingApi.set(false);
      this.sort.set(c.fields.some((f) => f.name === 'created') ? '-created' : '');
      void this.load();
    });
  }

  async load(): Promise<void> {
    const c = this.collection();
    if (!c) return;
    const wanted = this.newest.ask();
    this.loading.set(true);
    this.error.set('');
    try {
      const res = await this.pb.client.collection(c.name).getList(this.page(), 30, { filter: this.filter, sort: this.sort() });
      if (!wanted()) return;
      this.items.set(res.items);
      this.selected.set([]);
      this.total.set(res.totalItems);
      this.pages.set(res.totalPages);
    } catch (err) {
      if (!wanted()) return;
      this.error.set(errorText(err));
      this.items.set([]);
    } finally {
      if (wanted()) this.loading.set(false);
    }
  }

  toggleSort(name: string): void {
    this.sort.set(this.sort() === name ? '-' + name : name);
    void this.load();
  }

  sortMark(name: string): string {
    return this.sort() === name ? '▲' : this.sort() === '-' + name ? '▼' : '';
  }

  cell(r: RecordModel, f: CollectionField): string {
    const v = r[f.name];
    if (v === null || v === undefined) return '';
    if (f.type === 'editor') return plainText(String(v)).slice(0, 200);
    return typeof v === 'object' ? JSON.stringify(v) : String(v);
  }

  openRecord(r: RecordModel | null): void {
    this.editing.set(r);
  }

  async recordSaved(): Promise<void> {
    this.editing.set(undefined);
    await this.load();
  }

  async remove(r: RecordModel): Promise<void> {
    if (!confirm(`Delete record ${r.id}?`)) return;
    try {
      await this.pb.client.collection(this.collection()!.name).delete(r.id);
      await this.load();
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  toggleColumn(name: string): void {
    const shown = this.columns().map((f) => f.name);
    const names = shown.includes(name) ? shown.filter((n) => n !== name) : [...shown, name];
    this.chosen.set({ ...this.chosen(), [this.collection()!.id]: names });
    try { localStorage.setItem(COLUMNS, JSON.stringify(this.chosen())); } catch { /* storage is full or off: only this visit remembers */ }
  }

  toggleSelected(id: string): void {
    this.selected.set(this.selected().includes(id) ? this.selected().filter((x) => x !== id) : [...this.selected(), id]);
  }

  selectAll(ev: Event): void {
    this.selected.set((ev.target as HTMLInputElement).checked ? this.items().map((r) => r.id) : []);
  }

  /** Deletes the ticked records one after the other; the first one the server refuses stops it, with its reason. */
  async removeSelected(): Promise<void> {
    const ids = this.selected();
    if (!confirm(`Delete ${ids.length} record(s)?`)) return;
    this.loading.set(true);
    let failed = '';
    for (const id of ids) {
      try {
        await this.pb.client.collection(this.collection()!.name).delete(id);
      } catch (err) {
        failed = `${id}: ${errorText(err)}`;
        break;
      }
    }
    await this.load();
    if (failed) this.error.set(failed);
  }

  /** Deletes the collection with its records and files (DELETE /api/collections/{name}). */
  async deleteCollection(): Promise<void> {
    this.asking.set(null);
    this.error.set('');
    try {
      await this.pb.client.collections.delete(this.collection()!.id);
      await this.reloadThenGo(['/collections']);
    } catch (err) {
      this.error.set(errorText(err)); // another collection's relation or view still needs it
    }
  }

  /** Deletes every record of the collection (DELETE /api/collections/{name}/truncate), cascades included. */
  async truncate(): Promise<void> {
    const name = this.collection()!.name;
    this.asking.set(null);
    this.error.set('');
    try {
      await this.pb.client.collections.truncate(name);
      await this.load();
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  async collectionSaved(c: CollectionModel): Promise<void> {
    this.editingCollection.set(false);
    await this.reloadThenGo(['/collections', c.name]);
  }

  /** Whoever has opened another page while the list was loading, or is on the way to one, isn't taken back. */
  private async reloadThenGo(to: string[]): Promise<void> {
    const here = this.router.url;
    await this.pb.loadCollections();
    if (this.router.url === here && !this.router.currentNavigation()) await this.router.navigate(to);
  }

  async closeCollectionForm(): Promise<void> {
    await this.router.navigate(['/collections']);
  }
}
