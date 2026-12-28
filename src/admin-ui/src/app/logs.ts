import { Component, computed, effect, ElementRef, inject, OnInit, signal, viewChild } from '@angular/core';
import { DatePipe, JsonPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { LogModel } from 'pocketbase';
import { Newest } from './newest';
import { errorText, Pb } from './pb';

interface HourStat { date: string; total: number }

@Component({
  selector: 'sb-logs',
  imports: [FormsModule, DatePipe, JsonPipe, RouterLink],
  template: `
    <header class="bar">
      <h1>Request logs</h1>
      <div class="actions">
        <label class="inline"><input type="checkbox" name="errors" [(ngModel)]="errorsOnly" (change)="page.set(1); load()" /> Errors only</label>
        <button (click)="load()">Refresh</button>
        <button class="danger" (click)="clear()" [disabled]="!total() && !filter">Delete all entries</button>
      </div>
    </header>
    <form class="filters" (ngSubmit)="page.set(1); load()">
      <input name="filter" [(ngModel)]="filter" placeholder="Filter, e.g. data.status >= 400 && data.method = 'POST'" aria-label="Filter" />
      <button type="submit">Apply</button>
    </form>
    @if (error()) { <p class="error" role="alert">{{ error() }}</p> }

    <figure class="chart" aria-label="Requests per hour">
      @for (s of stats(); track s.date) {
        <div class="col" [title]="s.date + ': ' + s.total">
          <div class="bar-fill" [style.height.%]="(s.total / maxStat()) * 100"></div>
        </div>
      } @empty { <figcaption class="muted">No requests logged yet.</figcaption> }
    </figure>

    <div class="table-wrap">
      <table>
        <thead><tr><th>Time (UTC)</th><th>Status</th><th>Method</th><th>URL</th><th>ms</th><th>Auth</th><th>IP</th></tr></thead>
        <tbody>
          @for (l of items(); track l.id) {
            <tr [class.err]="+l.level > 0" class="clickable" (click)="open.set(l)">
              <td>{{ l.created | date: 'yyyy-MM-dd HH:mm:ss' : 'UTC' }}</td>
              <td>{{ l.data['status'] }}</td>
              <td>{{ l.data['method'] }}</td>
              <td [title]="l.data['url'] ?? l.message"><button class="link plain" (click)="$event.stopPropagation(); open.set(l)">{{ l.data['url'] ?? l.message }}</button></td>
              <td>{{ l.data['execTime'] }}</td>
              <td>{{ l.data['auth'] || (l.data['url'] ? 'guest' : '') }}</td>
              <td>{{ l.data['remoteIP'] }}</td>
            </tr>
          } @empty { <tr><td colspan="7" class="muted">No log entries.</td></tr> }
        </tbody>
      </table>
    </div>
    <footer class="bar">
      <span class="muted">{{ total() }} entries{{ days() === null ? '' : days() ? ' (kept ' + days() + ' days)' : ' (logging is off)' }} <a routerLink="/settings">Change</a></span>
      <div class="actions">
        <button [disabled]="page() <= 1" (click)="page.set(page() - 1); load()">Newer</button>
        <button [disabled]="page() >= pages()" (click)="page.set(page() + 1); load()">Older</button>
      </div>
    </footer>
    @if (open(); as l) {
      <dialog #detail aria-labelledby="log-title" closedby="any" (close)="open.set(null)">
        <h1 id="log-title">{{ l.message }}</h1>
        <p class="muted">{{ l.created }} · level {{ l.level }} · {{ l.id }}</p>
        <pre tabindex="0">{{ l.data | json }}</pre>
        <div class="actions"><button (click)="detail.close()" autofocus>Close</button></div>
      </dialog>
    }
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    .filters { display: flex; gap: .5rem; margin: .75rem 0; }
    .filters input { flex: 1; }
    .inline { display: flex; gap: .3rem; align-items: center; }
    .chart { display: flex; align-items: flex-end; gap: 2px; height: 5rem; margin: 0 0 1rem; padding: .5rem; border: 1px solid var(--line); border-radius: .5rem; }
    .col { flex: 1; height: 100%; display: flex; align-items: flex-end; }
    .bar-fill { width: 100%; background: var(--accent); border-radius: 2px 2px 0 0; min-height: 1px; }
    .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: .5rem; }
    table { width: 100%; border-collapse: collapse; font-size: .85rem; }
    th, td { text-align: left; padding: .4rem .6rem; border-bottom: 1px solid var(--line); white-space: nowrap; max-width: 28rem; overflow: hidden; text-overflow: ellipsis; }
    th { background: var(--panel); }
    tr.err td { color: var(--danger); }
    tr.clickable:hover td { background: var(--hover); cursor: pointer; }
    button.plain { font-weight: 400; max-width: 27rem; overflow: hidden; text-overflow: ellipsis; }
    dialog { width: min(44rem, 95vw); }
    dialog h1 { overflow-wrap: anywhere; font-size: 1.1rem; }
    dialog pre { overflow: auto; max-height: 60dvh; padding: .75rem; background: var(--panel); border-radius: .5rem; font-family: var(--mono); font-size: .8rem; white-space: pre-wrap; overflow-wrap: anywhere; }
    dialog .actions { justify-content: flex-end; }
  `,
})
export class Logs implements OnInit {
  private readonly pb = inject(Pb);
  readonly items = signal<LogModel[]>([]);
  readonly stats = signal<HourStat[]>([]);
  readonly maxStat = computed(() => Math.max(1, ...this.stats().map((s) => s.total)));
  readonly total = signal(0);
  readonly pages = signal(0);
  readonly page = signal(1);
  readonly error = signal('');
  /** How many days entries are kept (the logs settings); null until it is known. */
  readonly days = signal<number | null>(null);
  readonly open = signal<LogModel | null>(null);
  private readonly detail = viewChild<ElementRef<HTMLDialogElement>>('detail');
  filter = '';
  errorsOnly = false;

  constructor() {
    effect(() => {
      const dialog = this.detail()?.nativeElement;
      if (dialog && !dialog.open) dialog.showModal();
    });
  }

  ngOnInit(): void {
    void this.load();
    void this.pb.client.settings.getAll({ fields: 'logs.maxDays' }).then((s) => this.days.set(Number(s['logs']?.maxDays ?? 0)), () => undefined);
  }

  /** Deletes the whole log at once (DELETE /api/logs), whatever the filter shows. */
  async clear(): Promise<void> {
    if (!confirm('Delete every log entry, not only the ones shown? This can\'t be undone.')) return;
    try {
      await this.pb.client.logs.truncate();
      this.page.set(1);
      await this.load();
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  private readonly newest = new Newest();

  async load(): Promise<void> {
    const wanted = this.newest.ask();
    this.error.set('');
    const parts = [this.filter.trim(), this.errorsOnly ? 'level > 0' : ''].filter(Boolean).map((p) => `(${p})`);
    const filter = parts.join(' && ');
    try {
      const [list, stats] = await Promise.all([
        this.pb.client.logs.getList(this.page(), 50, { filter, sort: '-@rowid' }),
        this.pb.client.logs.getStats({ filter }),
      ]);
      if (!wanted()) return;
      this.items.set(list.items);
      this.total.set(list.totalItems);
      this.pages.set(list.totalPages);
      this.stats.set(stats.slice(-48));
    } catch (err) {
      if (wanted()) this.error.set(errorText(err));
    }
  }
}
