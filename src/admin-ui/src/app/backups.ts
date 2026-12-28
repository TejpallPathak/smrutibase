import { Component, inject, OnInit, signal } from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { Router, RouterLink } from '@angular/router';
import { ClientResponseError } from 'pocketbase';
import { errorText, Pb } from './pb';

/** Shape of GET /api/backups items (the SDK does not export its own type). */
interface BackupFileInfo {
  key: string;
  size: number;
  modified: string;
}

@Component({
  selector: 'sb-backups',
  imports: [DecimalPipe, RouterLink],
  template: `
    <header class="bar">
      <h1>Backups</h1>
      <div class="actions">
        <label class="upload">
          <input type="file" accept=".zip,application/zip" name="upload" (change)="upload($event)" [disabled]="busy()" />
          <span>Upload backup</span>
        </label>
        <button class="primary" [disabled]="busy()" (click)="create()">{{ busy() ? 'Working…' : 'Create backup' }}</button>
      </div>
    </header>
    <p class="muted">A backup is a zip of the database (copied with SQLite's online backup API, so the app keeps running), the request log and uploaded files. Restoring replaces all of them with the backup's content. A backup made by PocketBase 0.23 or newer can be uploaded and restored too.</p>
    @if (schedule(); as s) {
      <p class="muted" data-schedule>@if (s.cron) { Automatic backups: <code>{{ s.cron }}</code> (UTC), the newest {{ s.keep }} kept. } @else { Automatic backups are off. } <a routerLink="/settings">Change</a></p>
    }
    @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
    @if (message()) { <p class="ok" role="status">{{ message() }}</p> }
    <div class="table-wrap">
      <table>
        <thead><tr><th>File</th><th>Size</th><th>Modified (UTC)</th><th><span class="sr-only">Actions</span></th></tr></thead>
        <tbody>
          @for (b of items(); track b.key) {
            <tr>
              <td>{{ b.key }}</td><td>{{ b.size / 1048576 | number: '1.1-1' }} MB</td><td>{{ b.modified }}</td>
              <td class="row-actions">
                <button class="small" (click)="download(b.key)" [disabled]="busy()">Download</button>
                <button class="small" (click)="restore(b.key)" [disabled]="busy()">Restore</button>
                <button class="small danger" (click)="remove(b.key)" [disabled]="busy()">Delete</button>
              </td>
            </tr>
          } @empty { <tr><td colspan="4" class="muted">No backups yet.</td></tr> }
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
    .upload { display: inline-flex; align-items: center; cursor: pointer; background: var(--panel); border: 1px solid var(--line); border-radius: .4rem; padding: .4rem .8rem; }
    .upload:focus-within { outline: 2px solid var(--accent); outline-offset: 1px; }
    .upload input { position: absolute; opacity: 0; width: 1px; height: 1px; }
    .ok { color: var(--accent); margin: .25rem 0; }
    .sr-only { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); }
  `,
})
export class Backups implements OnInit {
  private readonly pb = inject(Pb);
  private readonly router = inject(Router);
  readonly items = signal<BackupFileInfo[]>([]);
  readonly schedule = signal<{ cron: string; keep: number } | null>(null);
  readonly busy = signal(false);
  readonly error = signal('');
  readonly message = signal('');

  ngOnInit(): void {
    void this.load();
    void this.pb.client.settings.getAll({ fields: 'backups' })
      .then((s) => this.schedule.set({ cron: s['backups'].cron, keep: s['backups'].cronMaxKeep }))
      .catch(() => { /* the list's own error is enough */ });
  }

  async load(): Promise<void> {
    try {
      this.items.set(await this.pb.client.backups.getFullList());
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  private async run(action: () => Promise<string>): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    this.message.set('');
    try {
      this.message.set(await action());
      if (this.pb.isSuperuser()) await this.load();
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }

  create(): Promise<void> {
    return this.run(async () => {
      await this.pb.client.backups.create('');
      return 'Backup created.';
    });
  }

  upload(event: Event): Promise<void> {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return Promise.resolve();
    return this.run(async () => {
      const form = new FormData();
      form.append('file', file);
      await this.pb.client.backups.upload(form);
      return `Uploaded ${file.name}.`;
    });
  }

  async download(key: string): Promise<void> {
    try {
      // Downloads need a short-lived file token, because a link can't send the Authorization header.
      const token = await this.pb.client.files.getToken();
      const a = document.createElement('a');
      a.href = this.pb.client.backups.getDownloadURL(token, key);
      a.download = key;
      a.click();
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  restore(key: string): Promise<void> {
    if (!confirm(`Restore ${key}? All current data, logs, files and superusers are replaced with the backup's content.`)) return Promise.resolve();
    return this.run(async () => {
      await this.pb.client.backups.restore(key);
      try {
        await this.pb.client.collection('_superusers').authRefresh();
      } catch (err) {
        if (!(err instanceof ClientResponseError) || err.status !== 401) throw err;
        // the superuser of this session isn't in the backup, or has another password there
        this.pb.signOut();
        await this.router.navigateByUrl('/login', { state: { notice: `${key} is restored, with its own superusers. Sign in with one of them.` } });
        return '';
      }
      await Promise.all([this.pb.loadCollections(), this.pb.loadSettings()]);
      return `Restored ${key}.`;
    });
  }

  remove(key: string): Promise<void> {
    if (!confirm(`Delete ${key}? This can't be undone.`)) return Promise.resolve();
    return this.run(async () => {
      await this.pb.client.backups.delete(key);
      return `Deleted ${key}.`;
    });
  }
}
