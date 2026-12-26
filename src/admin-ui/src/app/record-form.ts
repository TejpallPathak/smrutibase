import { Component, ElementRef, inject, input, OnInit, output, signal, viewChild, viewChildren } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { CollectionField, CollectionModel, RecordModel } from 'pocketbase';
import { MapPoint } from './map-point';
import { errorText, Pb } from './pb';
import { RecordPicker } from './record-picker';
import { RichText } from './rich-text';

/** Create/edit form generated from the collection's fields, shown in a native modal dialog. */
@Component({
  selector: 'sb-record-form',
  imports: [FormsModule, RecordPicker, RichText, MapPoint],
  template: `
    <dialog #dialog [class.wide]="hasText" aria-labelledby="record-form-title" (cancel)="cancelled.emit()" (close)="cancelled.emit()">
      <form class="form" (ngSubmit)="save()">
        <h2 id="record-form-title">{{ readOnly() ? current()!.id : current() ? 'Edit ' + current()!.id : 'New record' }} <span class="muted">in {{ collection().name }}</span></h2>
        <fieldset class="plain" [disabled]="readOnly()">
        @for (f of editable; track f.name) {
          <div class="field">
            <label [attr.for]="'rf-' + f.name"><span>{{ f.name }} <span class="muted small">{{ f.type }}{{ f.required ? ', required' : '' }}{{ f.hidden ? ', hidden' : '' }}</span></span></label>
            @switch (f.type) {
              @case ('bool') { <input type="checkbox" [id]="'rf-' + f.name" [name]="f.name" [attr.name]="f.name" [(ngModel)]="values[f.name]" /> }
              @case ('number') { <input type="number" step="any" [id]="'rf-' + f.name" [name]="f.name" [attr.name]="f.name" [(ngModel)]="values[f.name]" /> }
              @case ('json') { <textarea [id]="'rf-' + f.name" spellcheck="false" [name]="f.name" [attr.name]="f.name" rows="4" [(ngModel)]="values[f.name]"></textarea> }
              @case ('editor') {
                @defer (on immediate) {
                  <sb-rich-text #rich [name]="f.name" [start]="values[f.name]" [readOnly]="readOnly()" [convertUrls]="!!f['convertURLs']" />
                } @error { <textarea [id]="'rf-' + f.name" [name]="f.name" [attr.name]="f.name" rows="6" [(ngModel)]="values[f.name]"></textarea> }
              }
              @case ('select') {
                <select [id]="'rf-' + f.name" [name]="f.name" [attr.name]="f.name" [multiple]="(f['maxSelect'] ?? 1) > 1" [(ngModel)]="values[f.name]">
                  @if ((f['maxSelect'] ?? 1) <= 1) { <option value="">—</option> }
                  @for (v of f['values'] ?? []; track v) { <option [value]="v">{{ v }}</option> }
                </select>
              }
              @case ('file') {
                <div class="files">
                  @for (name of fileList(f); track name) {
                    <span class="file">
                      @if (isImage(name) && (!f['protected'] || fileToken())) { <img [src]="fileUrl(name, '100x100')" alt="" width="40" height="40" loading="lazy" /> }
                      <a [href]="fileUrl(name)" target="_blank" rel="noopener" (click)="openProtected(f, name, $event)">{{ name }}</a>
                      <button type="button" class="small" (click)="removeFile(f, name)">Remove</button>
                    </span>
                  }
                  <input type="file" [id]="'rf-' + f.name" [multiple]="(f['maxSelect'] ?? 1) > 1" (change)="pickFiles(f, $event)" />
                </div>
              }
              @case ('relation') {
                <span class="geo">
                  <input [id]="'rf-' + f.name" [name]="f.name" [attr.name]="f.name" [(ngModel)]="values[f.name]" spellcheck="false" [placeholder]="(f['maxSelect'] ?? 1) > 1 ? 'record ids, separated by commas' : 'record id'" />
                  @if (target(f)) { <button type="button" (click)="picking.set(f)" [attr.aria-label]="'Pick ' + f.name">Pick…</button> }
                </span>
              }
              @case ('geoPoint') {
                <span class="geo">
                  <input type="number" step="any" min="-180" max="180" [name]="f.name + '.lon'" [attr.name]="f.name + '.lon'" [(ngModel)]="values[f.name].lon" aria-label="Longitude" placeholder="lon" />
                  <input type="number" step="any" min="-90" max="90" [name]="f.name + '.lat'" [attr.name]="f.name + '.lat'" [(ngModel)]="values[f.name].lat" aria-label="Latitude" placeholder="lat" />
                  @if (!readOnly()) { <button type="button" (click)="toggleMap(f)" [attr.aria-expanded]="maps().includes(f.name)" [attr.aria-label]="'Map for ' + f.name">Map</button> }
                </span>
                @if (maps().includes(f.name)) {
                  @defer (on immediate) {
                    <sb-map-point [name]="f.name" [lon]="values[f.name].lon" [lat]="values[f.name].lat" (moved)="values[f.name] = $event" />
                  } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
                }
              }
              @default {
                <input [id]="'rf-' + f.name" [type]="f.type === 'email' ? 'email' : f.type === 'url' ? 'url' : 'text'" [placeholder]="f.type === 'date' ? 'UTC, e.g. 2026-01-31 12:00:00Z' : ''" [name]="f.name" [attr.name]="f.name" [(ngModel)]="values[f.name]" />
              }
            }
            @if (f['help']) { <span class="muted small-text">{{ f['help'] }}</span> }
          </div>
        }
        </fieldset>
        @if (collection().type === 'auth' && !readOnly()) {
          <label><span>password <span class="muted small">{{ current() ? 'leave empty to keep' : 'required' }}</span></span>
            <input type="password" name="password" autocomplete="new-password" [(ngModel)]="password" /></label>
          <label><span>passwordConfirm</span>
            <input type="password" name="passwordConfirm" autocomplete="new-password" [(ngModel)]="passwordConfirm" /></label>
        }
        @if (collection().type === 'auth' && current()) {
          <details class="account">
            <summary>Account actions</summary>
            <div class="actions wrap">
              <button type="button" (click)="send('verification')" [disabled]="busy() || !current()!['email']">Send verification email</button>
              <button type="button" (click)="send('reset')" [disabled]="busy() || !current()!['email']">Send password reset email</button>
            </div>
            <div class="actions wrap">
              <label class="inline">Sign-in token valid for (s) <input type="number" min="0" name="tokenSeconds" [(ngModel)]="tokenSeconds" placeholder="default" /></label>
              <button type="button" (click)="impersonate()" [disabled]="busy()">Make a token</button>
            </div>
            @if (token()) {
              <label>Token <textarea name="impersonateToken" readonly rows="4" [value]="token()" (focus)="$any($event.target).select()"></textarea></label>
              <p class="muted small-text">It signs in as this record and can't be renewed. Keep it secret: it works until it expires or the record's password changes.</p>
            }
            @if (message()) { <p class="ok" role="status">{{ message() }}</p> }
          </details>
        }
        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
        <div class="actions">
          @if (!readOnly() && current()) { <button type="button" class="first" (click)="duplicate()">Duplicate</button> }
          <button type="button" (click)="close()">{{ readOnly() ? 'Close' : 'Cancel' }}</button>
          @if (!readOnly()) { <button type="submit" class="primary" [disabled]="busy()">Save</button> }
        </div>
      </form>
    </dialog>
    @if (picking(); as f) {
      @defer (on immediate) {
        <sb-record-picker [collection]="target(f)!" [selected]="ids(f)" [max]="f['maxSelect'] ?? 1" (done)="picked(f, $event)" (cancelled)="picking.set(null)" />
      } @error { <p class="error" role="alert">This part of the page couldn't load. Reload the page.</p> }
    }
  `,
  styles: `
    dialog { width: min(40rem, 95vw); border: 1px solid var(--line); border-radius: .75rem; padding: 1.25rem; background: var(--bg); color: var(--fg); }
    dialog.wide { width: min(63rem, 95vw); }
    dialog::backdrop { background: rgb(0 0 0 / .4); }
    .form { display: grid; grid-template-columns: minmax(0, 1fr); gap: .75rem; }
    h2 { margin: 0; font-size: 1.1rem; }
    label, .field { display: grid; grid-template-columns: minmax(0, 1fr); gap: .25rem; }
    .field input[type=checkbox] { justify-self: start; }
    .small-text { font-size: .8rem; }
    .account summary { cursor: pointer; }
    .account[open] { display: grid; gap: .6rem; }
    .actions.wrap { flex-wrap: wrap; justify-content: flex-start; }
    .actions .first { margin-right: auto; }
    .inline { display: flex; gap: .4rem; align-items: center; }
    .inline input { width: 8rem; }
    .file img { object-fit: cover; border-radius: .3rem; }
    .files { display: grid; grid-template-columns: minmax(0, 1fr); gap: .35rem; }
    .file { display: flex; gap: .5rem; align-items: center; min-width: 0; }
    .file a { min-width: 0; overflow-wrap: anywhere; }
    .actions { display: flex; justify-content: flex-end; gap: .5rem; }
    .plain { border: 0; padding: 0; margin: 0; display: grid; grid-template-columns: minmax(0, 1fr); gap: .75rem; min-width: 0; }
    .geo { display: flex; gap: .5rem; }
    .geo input { flex: 1; min-width: 0; width: 0; }
  `,
})
export class RecordForm implements OnInit {
  private readonly pb = inject(Pb);
  readonly collection = input.required<CollectionModel>();
  readonly record = input<RecordModel | null>(null);
  /** For view collections: show the values only. */
  readonly readOnly = input(false);
  readonly saved = output<void>();
  readonly cancelled = output<void>();
  private readonly dialog = viewChild.required<ElementRef<HTMLDialogElement>>('dialog');
  private readonly rich = viewChildren<RichText>('rich');

  readonly busy = signal(false);
  readonly error = signal('');
  readonly message = signal('');
  /** The record being edited; null for a new one, also after Duplicate. */
  readonly current = signal<RecordModel | null>(null);
  /** The relation field whose records are being picked. */
  readonly picking = signal<CollectionField | null>(null);
  readonly token = signal('');
  /** The geoPoint fields whose map is open. Nothing is loaded from the map's server before. */
  readonly maps = signal<string[]>([]);
  tokenSeconds: number | null = null;
  // A file token for the protected files' thumbnails; a click on a file asks for a new one, as they last 3 minutes.
  readonly fileToken = signal('');
  editable: CollectionField[] = [];
  hasText = false;
  values: Record<string, any> = {};
  password = '';
  passwordConfirm = '';
  private readonly uploads = new Map<string, File[]>();
  private readonly removed = new Map<string, string[]>();

  ngOnInit(): void {
    const skip = new Set(['id', 'password', 'tokenKey', 'created', 'updated']);
    this.editable = this.collection().fields.filter((f) => !skip.has(f.name) && f.type !== 'autodate');
    this.hasText = this.editable.some((f) => f.type === 'editor');
    const r = this.record();
    this.current.set(r);
    if (r && this.editable.some((f) => f.type === 'file' && f['protected'])) void this.pb.client.files.getToken().then((t) => this.fileToken.set(t), () => undefined);
    for (const f of this.editable) {
      const v = r?.[f.name];
      if (f.type === 'json') this.values[f.name] = v === undefined || v === null ? '' : JSON.stringify(v, null, 2);
      else if (f.type === 'relation') this.values[f.name] = Array.isArray(v) ? v.join(',') : (v ?? '');
      else if (f.type === 'geoPoint') this.values[f.name] = { lon: v?.lon ?? 0, lat: v?.lat ?? 0 };
      else if (f.type !== 'file') this.values[f.name] = v ?? (f.type === 'bool' ? false : (f.type === 'select' && (f['maxSelect'] ?? 1) > 1) ? [] : '');
    }
    queueMicrotask(() => this.dialog().nativeElement.showModal());
  }

  /** The collection a relation field points to, once the list has it. */
  target(f: CollectionField): CollectionModel | undefined {
    return this.pb.collections().find((c) => c.id === f['collectionId']);
  }

  toggleMap(f: CollectionField): void {
    this.maps.set(this.maps().includes(f.name) ? this.maps().filter((n) => n !== f.name) : [...this.maps(), f.name]);
  }

  ids(f: CollectionField): string[] {
    return String(this.values[f.name] ?? '').split(',').map((x) => x.trim()).filter(Boolean);
  }

  picked(f: CollectionField, ids: string[]): void {
    this.values[f.name] = ids.join(',');
    this.picking.set(null);
  }

  /** The same values as a new record. Its files stay with the first one, and an auth record needs its own email and password. */
  duplicate(): void {
    this.current.set(null);
    this.removed.clear();
    this.token.set('');
    this.message.set('');
    if (this.collection().type === 'auth') this.values['email'] = '';
  }

  async send(what: 'verification' | 'reset'): Promise<void> {
    const email = this.current()!['email'] as string;
    const api = this.pb.client.collection(this.collection().name);
    await this.act(async () => {
      if (what === 'verification') await api.requestVerification(email);
      else await api.requestPasswordReset(email);
      this.message.set(`Asked for the email to ${email}. The server sends no second one within 2 minutes, and none to a verified address.`);
    });
  }

  async impersonate(): Promise<void> {
    await this.act(async () => {
      const client = await this.pb.client.collection(this.collection().name).impersonate(this.current()!.id, Number(this.tokenSeconds ?? 0));
      this.token.set(client.authStore.token);
    });
  }

  private async act(work: () => Promise<void>): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    this.message.set('');
    try {
      await work();
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }

  isImage(name: string): boolean {
    return /\.(png|jpe?g|gif|webp)$/i.test(name);
  }

  /** A protected file opens with a fresh file token. */
  async openProtected(f: CollectionField, name: string, ev: Event): Promise<void> {
    if (!f['protected']) return;
    ev.preventDefault();
    await this.act(async () => {
      const token = await this.pb.client.files.getToken();
      window.open(this.pb.client.files.getURL(this.current()!, name, { token }), '_blank', 'noopener');
    });
  }

  fileList(f: CollectionField): string[] {
    const v = this.current()?.[f.name];
    const names: string[] = Array.isArray(v) ? v : v ? [v] : [];
    return names.filter((n) => !(this.removed.get(f.name) ?? []).includes(n));
  }

  fileUrl(name: string, thumb?: string): string {
    return this.pb.client.files.getURL(this.current()!, name, { ...(thumb ? { thumb } : {}), ...(this.fileToken() ? { token: this.fileToken() } : {}) });
  }

  pickFiles(f: CollectionField, ev: Event): void {
    this.uploads.set(f.name, Array.from((ev.target as HTMLInputElement).files ?? []));
  }

  removeFile(f: CollectionField, name: string): void {
    this.removed.set(f.name, [...(this.removed.get(f.name) ?? []), name]);
  }

  close(): void {
    this.dialog().nativeElement.close();
  }

  async save(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      for (const text of this.rich()) this.values[text.name()] = text.read();
      const body: Record<string, any> = {};
      for (const f of this.editable) {
        if (f.type === 'file') continue;
        let v = this.values[f.name];
        if (f.type === 'json') v = v === '' ? null : JSON.parse(v);
        if (f.type === 'geoPoint') v = { lon: Number(v.lon) || 0, lat: Number(v.lat) || 0 };
        if (f.type === 'relation') {
          const ids = String(v ?? '').split(',').map((x) => x.trim()).filter(Boolean);
          v = (f['maxSelect'] ?? 1) > 1 ? ids : (ids[0] ?? '');
        }
        body[f.name] = v;
      }
      for (const [field, names] of this.removed) body[field + '-'] = names;
      for (const [field, files] of this.uploads) if (files.length) body[field + (this.current() ? '+' : '')] = files;
      if (this.password) {
        body['password'] = this.password;
        body['passwordConfirm'] = this.passwordConfirm;
      }
      const api = this.pb.client.collection(this.collection().name);
      const record = this.current();
      if (record) await api.update(record.id, body);
      else await api.create(body);
      // The parent removes this component (and its dialog) when it hears "saved"; on an error the dialog stays open.
      this.saved.emit();
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
