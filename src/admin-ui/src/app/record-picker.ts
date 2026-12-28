import { Component, ElementRef, inject, input, OnInit, output, signal, viewChild } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { CollectionModel, RecordModel } from 'pocketbase';
import { Newest } from './newest';
import { errorText, Pb } from './pb';

/** The text a record is known by: its presentable fields, or the first of a few usual names, else its id. */
export function recordTitle(collection: CollectionModel | undefined, record: RecordModel): string {
  const presentable = (collection?.fields ?? []).filter((f) => f['presentable'] && !f.hidden).map((f) => f.name);
  const names = presentable.length ? presentable : ['title', 'name', 'heading', 'label', 'subject', 'username', 'email', 'slug'].filter((n) => record[n]).slice(0, 1);
  return names.map((n) => record[n]).filter((v) => v !== undefined && v !== null && v !== '')
    .map((v) => (typeof v === 'object' ? JSON.stringify(v) : String(v))).join(', ') || record.id;
}

/** Search a collection and pick records for a relation field. */
@Component({
  selector: 'sb-record-picker',
  imports: [FormsModule],
  template: `
    <dialog #dialog aria-labelledby="picker-title" (close)="$event.stopPropagation(); cancelled.emit()" (cancel)="$event.stopPropagation()">
      <div class="form">
        <h1 id="picker-title">Pick from {{ collection().name }}</h1>
        <search><form class="filters" (ngSubmit)="search()">
          <input name="pickerSearch" type="search" [(ngModel)]="term" aria-label="Search records" placeholder="text, or a filter such as created > '2026-01-01'" autofocus />
          <button type="submit">Search</button>
        </form></search>
        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
        <ul>
          @for (r of items(); track r.id) {
            <li><label class="row">
              <input [type]="max() > 1 ? 'checkbox' : 'radio'" name="picked" [checked]="picked().includes(r.id)" (change)="toggle(r.id)" />
              <span class="title">{{ title(r) }}</span> <code class="muted">{{ r.id }}</code>
            </label></li>
          } @empty { <li class="muted">{{ loading() ? 'Loading…' : 'No records found.' }}</li> }
        </ul>
        <div class="bar">
          <span class="muted" role="status">{{ picked().length }} picked{{ max() > 1 ? ' of at most ' + max() : '' }}</span>
          <div class="actions">
            @if (page() < pages()) { <button type="button" (click)="more()">Show more</button> }
            <button type="button" (click)="dialog.close()">Cancel</button>
            <button type="button" class="primary" (click)="done.emit(picked())">Use</button>
          </div>
        </div>
      </div>
    </dialog>
  `,
  styles: `
    dialog { width: min(36rem, 95vw); }
    .form { display: grid; gap: .75rem; }
    h1 { margin: 0; font-size: 1.1rem; }
    .filters { display: flex; gap: .5rem; }
    .filters input { flex: 1; min-width: 0; }
    ul { list-style: none; margin: 0; padding: 0; max-height: 50dvh; overflow: auto; border: 1px solid var(--line); border-radius: .5rem; }
    li { border-bottom: 1px solid var(--line); padding: .4rem .6rem; }
    li:last-child { border-bottom: 0; }
    .row { display: flex; gap: .5rem; align-items: baseline; cursor: pointer; }
    .title { flex: 1; min-width: 0; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
    code { font-family: var(--mono); font-size: .8rem; }
  `,
})
export class RecordPicker implements OnInit {
  private readonly pb = inject(Pb);
  readonly collection = input.required<CollectionModel>();
  readonly selected = input<string[]>([]);
  readonly max = input(1);
  readonly done = output<string[]>();
  readonly cancelled = output<void>();
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  readonly items = signal<RecordModel[]>([]);
  readonly picked = signal<string[]>([]);
  readonly page = signal(1);
  readonly pages = signal(0);
  readonly loading = signal(false);
  readonly error = signal('');
  private readonly newest = new Newest();
  term = '';

  ngOnInit(): void {
    this.picked.set([...this.selected()]);
    queueMicrotask(() => this.dialog().nativeElement.showModal());
    void this.search();
  }

  title(r: RecordModel): string {
    return recordTitle(this.collection(), r);
  }

  toggle(id: string): void {
    const has = this.picked().includes(id);
    if (this.max() <= 1) this.picked.set(has ? [] : [id]);
    else if (has) this.picked.set(this.picked().filter((x) => x !== id));
    else this.picked.set([...this.picked(), id]);
  }

  async search(): Promise<void> {
    this.page.set(1);
    this.items.set([]);
    await this.load();
  }

  async more(): Promise<void> {
    if (this.loading()) return; // the next page follows the one that is on its way
    this.page.set(this.page() + 1);
    await this.load();
  }

  // Plain text is looked for in the id and the text fields; anything with an operator is sent as a filter.
  private filter(): string {
    const term = this.term.trim();
    if (!term || /[=<>~]/.test(term)) return term;
    const fields = this.collection().fields.filter((f) => ['text', 'email', 'url', 'editor'].includes(f.type) && f.name !== 'tokenKey').map((f) => f.name);
    return fields.map((f) => this.pb.client.filter(`${f} ~ {:term}`, { term })).join(' || ');
  }

  private async load(): Promise<void> {
    const wanted = this.newest.ask();
    this.loading.set(true);
    this.error.set('');
    try {
      const res = await this.pb.client.collection(this.collection().name).getList(this.page(), 30, { filter: this.filter() });
      if (!wanted()) return;
      this.items.set([...this.items(), ...res.items]);
      this.pages.set(res.totalPages);
    } catch (err) {
      if (wanted()) this.error.set(errorText(err));
    } finally {
      if (wanted()) this.loading.set(false);
    }
  }
}
