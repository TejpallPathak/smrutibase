import { Component, computed, inject, signal } from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { errorText, Pb } from './pb';

interface SqlResult { execTime: number; affectedRows: number; columns: { name: string; type: string }[]; rows: (string | null)[][] }

const HISTORY = 'sb_sql_history';
const PAGE = 250;
/** Words that mean a query may change something; PocketBase's console asks before these too. */
const CHANGES = /\b(alter|replace|insert|create|update|delete|drop|detach|pragma)\b/i;

/** Runs SQL on the data database (POST /api/sql), for superusers. */
@Component({
  selector: 'sb-sql-console',
  imports: [FormsModule, DecimalPipe],
  template: `
    <header class="bar"><h1>SQL console</h1></header>
    <p class="muted">Runs directly on the data database: no API rules, hooks or realtime events. A query that starts with a write word runs in one transaction. At most 1,000 rows come back.</p>
    <form (ngSubmit)="run()">
      <label for="sql-query" class="sr-only">SQL query</label>
      <textarea id="sql-query" name="query" rows="7" spellcheck="false" autocapitalize="none" maxlength="5000" [(ngModel)]="query"
        (keydown.control.enter)="run()" (keydown.meta.enter)="run()" placeholder="SELECT id, name, type FROM _collections ORDER BY name"></textarea>
      <div class="bar">
        <span class="muted">Ctrl+Enter runs it</span>
        <div class="actions">
          @if (history().length) {
            <label class="inline">Earlier queries
              <select name="history" [ngModel]="''" (ngModelChange)="query = $event">
                <option value="">choose…</option>
                @for (h of history(); track h) { <option [value]="h">{{ h.length > 80 ? h.slice(0, 80) + '…' : h }}</option> }
              </select></label>
            <button type="button" (click)="clearHistory()">Forget them</button>
          }
          <button type="submit" class="primary" [disabled]="busy()">{{ busy() ? 'Running…' : 'Run' }}</button>
        </div>
      </div>
    </form>
    @if (error()) { <pre class="error" role="alert">{{ error() }}</pre> }
    @if (result(); as r) {
      <p class="muted" role="status">
        @if (r.columns.length) { {{ r.rows.length | number }} row(s){{ r.rows.length === 1000 ? ', the most the server sends' : '' }} }
        @else { Done, {{ r.affectedRows | number }} row(s) changed }
        in {{ r.execTime | number }} ms</p>
      @if (r.columns.length) {
        <div class="table-wrap" role="region" aria-label="Query result" tabindex="0">
          <table>
            <thead><tr>@for (c of r.columns; track $index) { <th>{{ c.name }} @if (c.type) { <span class="tag">{{ c.type }}</span> }</th> }</tr></thead>
            <tbody>
              @for (row of rows(); track $index) {
                <tr>@for (v of row; track $index) { <td [title]="v ?? 'NULL'">@if (v === null) { <span class="muted">NULL</span> } @else { {{ v }} }</td> }</tr>
              } @empty { <tr><td [attr.colspan]="r.columns.length" class="muted">No rows.</td></tr> }
            </tbody>
          </table>
        </div>
        @if (rows().length < r.rows.length) { <button (click)="shown.set(shown() + 250)">Show more rows</button> }
      }
    }
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    textarea { width: 100%; }
    pre.error { white-space: pre-wrap; font-family: var(--mono); font-size: .85rem; }
    .inline { display: flex; flex-wrap: wrap; gap: .4rem; align-items: center; }
    .inline select { max-width: min(18rem, 100%); }
    .table-wrap { overflow: auto; max-height: 65dvh; border: 1px solid var(--line); border-radius: .5rem; margin-bottom: .75rem; }
    table { border-collapse: separate; border-spacing: 0; font-size: .85rem; min-width: 100%; }
    th, td { text-align: left; padding: .4rem .6rem; border-bottom: 1px solid var(--line); white-space: nowrap; max-width: 24rem; overflow: hidden; text-overflow: ellipsis; }
    td { font-family: var(--mono); font-size: .8rem; }
    th { background: var(--panel); position: sticky; top: 0; }
  `,
})
export class SqlConsole {
  private readonly pb = inject(Pb);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly result = signal<SqlResult | null>(null);
  readonly shown = signal(PAGE);
  readonly rows = computed(() => (this.result()?.rows ?? []).slice(0, this.shown()));
  readonly history = signal<string[]>(this.stored());
  private asked = false;
  query = '';

  async run(): Promise<void> {
    const query = this.query.trim();
    if (!query || this.busy()) return;
    // With "hide collection controls" on, the first query of any kind asks too.
    if (CHANGES.test(query) || (this.pb.hideControls() && !this.asked)) {
      if (!confirm('This query may change or delete data, and that can\'t be undone. Run it?')) return;
      this.asked = true;
    }
    this.busy.set(true);
    this.error.set('');
    this.result.set(null);
    this.shown.set(PAGE);
    try {
      this.result.set(await this.pb.client.sql.run(query) as SqlResult);
      this.remember([query, ...this.history().filter((h) => h !== query)].slice(0, 25));
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }

  clearHistory(): void {
    this.remember([]);
  }

  private stored(): string[] {
    try {
      const list: unknown = JSON.parse(localStorage.getItem(HISTORY) ?? '[]');
      return Array.isArray(list) ? list.filter((x) => typeof x === 'string') : [];
    } catch {
      return [];
    }
  }

  private remember(list: string[]): void {
    this.history.set(list);
    try { localStorage.setItem(HISTORY, JSON.stringify(list)); } catch { /* storage is full or off: only this visit remembers */ }
  }
}
