import { Component, inject, OnInit, signal } from '@angular/core';
import { errorText, Pb } from './pb';

/** Shape of GET /api/crons items. */
interface CronJob {
  id: string;
  expression: string;
}

@Component({
  selector: 'sb-crons',
  template: `
    <header class="bar">
      <h1>Crons</h1>
      <div class="actions">
        <button [disabled]="busy()" (click)="refresh()">Refresh</button>
      </div>
    </header>
    <p class="muted">The app's scheduled jobs, checked each minute (UTC) while the server runs. A program built on SmrutiBase adds its own with <code>app.Cron().Add(...)</code>; the system jobs' ids start with "__pb". Run runs a job now, in the background.</p>
    @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
    @if (message()) { <p class="ok" role="status">{{ message() }}</p> }
    <div class="table-wrap">
      <table>
        <thead><tr><th>Job</th><th>Schedule</th><th><span class="sr-only">Actions</span></th></tr></thead>
        <tbody>
          @for (j of items(); track j.id) {
            <tr>
              <td>{{ j.id }}</td><td><code>{{ j.expression }}</code></td>
              <td class="row-actions">
                <button class="small" (click)="run(j.id)" [disabled]="busy()" [attr.aria-label]="'Run ' + j.id">Run</button>
              </td>
            </tr>
          } @empty { <tr><td colspan="3" class="muted">No cron jobs.</td></tr> }
        </tbody>
      </table>
    </div>
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    .table-wrap { overflow: auto; border: 1px solid var(--line); border-radius: .5rem; margin-top: .75rem; }
    table { width: 100%; border-collapse: collapse; font-size: .9rem; }
    th, td { text-align: left; padding: .45rem .6rem; border-bottom: 1px solid var(--line); }
    th { background: var(--panel); }
    .row-actions { display: flex; gap: .35rem; justify-content: flex-end; }
    .ok { color: var(--accent); margin: .25rem 0; }
    .sr-only { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); }
  `,
})
export class Crons implements OnInit {
  private readonly pb = inject(Pb);
  readonly items = signal<CronJob[]>([]);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly message = signal('');

  ngOnInit(): void {
    void this.load();
  }

  async load(): Promise<void> {
    try {
      this.items.set(await this.pb.client.crons.getFullList());
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  async refresh(): Promise<void> {
    this.error.set('');
    this.message.set('');
    await this.load();
  }

  async run(id: string): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    this.message.set('');
    try {
      await this.pb.client.crons.run(id);
      this.message.set(`Started ${id}.`);
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
