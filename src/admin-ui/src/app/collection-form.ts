import { Component, inject, input, OnInit, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { CollectionModel } from 'pocketbase';
import { FieldData, FieldOptions } from './field-options';
import { buildIndex, followFields, randomId } from './indexes';
import { errorText, Pb } from './pb';

/** A field of the form: a copy of its data, edited in place. An existing one keeps its id, so a new name renames it, and removing it drops its column. */
interface FieldRow { key: number; field: FieldData; name: string; existing: boolean; removed: boolean; open: boolean }
interface RuleRow { key: 'listRule' | 'viewRule' | 'createRule' | 'updateRule' | 'deleteRule' | 'authRule' | 'manageRule'; locked: boolean; value: string }
interface TokenRow { key: string; label: string; duration: number | null; original: number | null; renew: boolean }
interface DryRun { fields: { name: string; type: string }[]; sample: Record<string, unknown>[] }
interface ProviderRow {
  name: string; clientId: string; clientSecret: string; authURL: string; tokenURL: string; userInfoURL: string; displayName: string; existing: boolean;
}
interface MappedRow { key: string; label: string; field: string }
/** An email template; only a changed one is sent, so an untouched form never rewrites the stored text. */
interface TemplateRow { key: string; label: string; subject: string; body: string; original: string }

/** The auth collection's email templates, by their option path. */
const TEMPLATES = [
  ['verificationTemplate', 'Verification'], ['resetPasswordTemplate', 'Password reset'],
  ['confirmEmailChangeTemplate', 'Email change'], ['otp.emailTemplate', 'One-time password'],
  ['authAlert.emailTemplate', 'New sign-in alert'],
] as const;

/** PocketBase's OAuth2 providers, by the name the API uses. */
const PROVIDERS = [
  'apple', 'bitbucket', 'box', 'discord', 'facebook', 'gitea', 'gitee', 'github', 'gitlab', 'google', 'instagram2', 'kakao',
  'lark', 'linear', 'livechat', 'mailcow', 'microsoft', 'monday', 'notion', 'oidc', 'oidc2', 'oidc3', 'patreon',
  'planningcenter', 'spotify', 'strava', 'trakt', 'twitch', 'twitter', 'vk', 'wakatime', 'yandex',
];
const MAPPED: [string, string][] = [['id', 'id'], ['name', 'name'], ['username', 'username'], ['avatarURL', 'avatar URL']];

const TOKENS: [string, string][] = [
  ['authToken', 'auth'], ['fileToken', 'file'], ['verificationToken', 'verification'],
  ['passwordResetToken', 'password reset'], ['emailChangeToken', 'email change'],
];

/** What a new field starts with, apart from the server's defaults. */
const NEW_FIELD: Record<string, FieldData> = {
  select: { values: [], maxSelect: 1 }, relation: { collectionId: '', maxSelect: 1 }, file: { maxSelect: 1 },
  autodate: { onCreate: true, onUpdate: false },
};
/** The options that every type has; the rest goes when a new field's type changes. */
const COMMON = ['name', 'type', 'required', 'help', 'hidden', 'presentable'];

const TYPES = ['text', 'number', 'bool', 'email', 'url', 'date', 'select', 'json', 'file', 'relation', 'editor', 'geoPoint', 'autodate'];

/**
 * Create a collection, or edit one: rename it, add, rename, reorder and remove fields and their options, the indexes, the
 * API rules, and an auth collection's options. The whole field list is sent, as PocketBase's API takes it: a field keeps its id when renamed, and a field left out is removed with its data.
 * A view's fields come from its SQL query.
 */
@Component({
  selector: 'sb-collection-form',
  imports: [FormsModule, FieldOptions],
  template: `
    <form class="card form" (ngSubmit)="save()">
      <h2>{{ collection() ? 'Edit ' + collection()!.name : 'New collection' }}</h2>
      @if (!collection()) {
        <div class="row">
          <label>Name <input name="name" required pattern="[A-Za-z0-9_]+" [(ngModel)]="name" /></label>
          <label>Type
            <select name="type" [(ngModel)]="type">
              <option value="base">base</option><option value="auth">auth</option><option value="view">view</option>
            </select>
          </label>
        </div>
      } @else if (!collection()!.system) {
        <div class="row">
          <label>Name <input name="name" required pattern="[A-Za-z0-9_]+" [(ngModel)]="name" aria-label="Collection name" /></label>
        </div>
      }
      @if (isView()) {
        <label class="query">View query <span class="muted small">(one SELECT with an id column; the fields come from its columns)</span>
          <textarea name="viewQuery" rows="5" spellcheck="false" [(ngModel)]="viewQuery"
            placeholder="SELECT p.id, p.title, COUNT(c.id) AS comments FROM posts p LEFT JOIN comments c ON c.post = p.id GROUP BY p.id"></textarea>
        </label>
        @if (fields.length) {
          <p class="muted small">Fields: @for (f of fields; track f.key) { <code>{{ f.name }}</code> ({{ f.field['type'] }}){{ $last ? '' : ', ' }} }</p>
        }
        <div class="actions left"><button type="button" (click)="previewView()" [disabled]="previewing()">{{ previewing() ? 'Trying…' : 'Try the query' }}</button></div>
        @if (previewError()) { <p class="error pre" role="alert">{{ previewError() }}</p> }
        @if (preview(); as p) {
          <div class="table-wrap" role="region" aria-label="Sample of the view's records" tabindex="0">
            <table>
              <thead><tr>@for (f of p.fields; track f.name) { <th>{{ f.name }} <span class="tag">{{ f.type }}</span></th> }</tr></thead>
              <tbody>
                @for (r of p.sample; track $index) { <tr>@for (f of p.fields; track f.name) { <td>{{ text(r[f.name]) }}</td> }</tr> }
                @empty { <tr><td [attr.colspan]="p.fields.length" class="muted">The query works, but gives no records yet.</td></tr> }
              </tbody>
            </table>
          </div>
        }
      } @else {
      <fieldset>
        <legend>Fields</legend>
        @for (f of fields; track f.key) {
          <div class="field" [attr.data-field]="f.name">
            <div class="row" [class.removed]="f.removed">
              <input [name]="'fname' + f.key" [(ngModel)]="f.name" [disabled]="f.removed" placeholder="name" aria-label="Field name" />
              <select [name]="'ftype' + f.key" [ngModel]="f.field['type']" (ngModelChange)="setType(f, $event)" [disabled]="f.existing" aria-label="Field type">
                @for (t of types; track t) { <option [value]="t">{{ t }}</option> }
              </select>
              @if (f.field['type'] === 'relation') {
                <select [name]="'ftarget' + f.key" [(ngModel)]="f.field['collectionId']" [disabled]="f.existing" [attr.aria-label]="'Related collection of ' + f.name">
                  <option value="">related collection…</option>
                  @for (c of targets(); track c.id) { <option [value]="c.id">{{ c.name }}</option> }
                </select>
              }
              @if (f.field['type'] !== 'autodate') {
                <label class="inline"><input type="checkbox" [name]="'freq' + f.key" [(ngModel)]="f.field['required']" [disabled]="f.removed" /> required</label>
              }
              <button type="button" class="small" (click)="move($index, -1)" [disabled]="$first" [attr.aria-label]="'Move ' + f.name + ' up'">↑</button>
              <button type="button" class="small" (click)="move($index, 1)" [disabled]="$last" [attr.aria-label]="'Move ' + f.name + ' down'">↓</button>
              <button type="button" (click)="toggleRemove($index)" [attr.aria-label]="(f.removed ? 'Keep field ' : 'Remove field ') + f.name">{{ f.removed ? 'Keep' : 'Remove' }}</button>
            </div>
            @if (!f.removed) {
              <details [open]="f.open" (toggle)="f.open = $any($event.target).open">
                <summary class="muted small">Options</summary>
                @if (f.open) { <sb-field-options [field]="f.field" [type]="f.field['type']" /> }
              </details>
            }
          </div>
        }
        @if (hasRemoved()) { <p class="muted small">Removed fields and their data are deleted when you save.</p> }
        <button type="button" (click)="addField()">+ Add field</button>
        @if (systemFields.length) {
          <details>
            <summary class="muted small">System fields ({{ systemFields.length }})</summary>
            @for (f of systemFields; track f.key) {
              <div class="field" [attr.data-field]="f.name">
                <div class="row"><strong>{{ f.name }}</strong> <span class="tag">{{ f.field['type'] }}</span>
                  @if (f.name === 'email' && isAuth()) {
                    <label class="inline"><input type="checkbox" [name]="'sreq' + f.key" [(ngModel)]="f.field['required']" /> required</label>
                  }
                </div>
                <sb-field-options [field]="f.field" [type]="f.field['type']" [system]="true" />
              </div>
            }
          </details>
        }
      </fieldset>
      <fieldset>
        <legend>Indexes</legend>
        @for (ix of indexes; track $index) {
          <div class="row">
            <textarea class="index" rows="1" spellcheck="false" [name]="'index' + $index" [(ngModel)]="ix.sql" [attr.aria-label]="'Index ' + ($index + 1)"></textarea>
            <button type="button" (click)="indexes.splice($index, 1)" [attr.aria-label]="'Remove index ' + ($index + 1)">Remove</button>
          </div>
        } @empty { <p class="muted small">None. An index makes filters and sorting on its fields faster; a unique one also refuses a value that another record has.</p> }
        <div class="row" role="group" aria-label="New index">
          <span class="muted small">On</span>
          @for (n of columnNames(); track n) {
            <label class="inline"><input type="checkbox" [checked]="indexColumns.includes(n)" (change)="toggleColumn(n)" [attr.aria-label]="'Index on ' + n" /> {{ n }}</label>
          }
          <label class="inline"><input type="checkbox" name="indexUnique" [(ngModel)]="indexUnique" /> <strong>unique</strong></label>
          <button type="button" (click)="addIndex()" [disabled]="!indexColumns.length">+ Add index</button>
        </div>
      </fieldset>
      }
      <fieldset>
        <legend>API rules <span class="muted small">(locked = superusers only, empty = everyone)</span></legend>
        @for (r of rules; track r.key) {
          @if (!isView() || r.key === 'listRule' || r.key === 'viewRule') {
          <div class="row">
            <span class="rule-name">{{ r.key }}</span>
            <label class="inline"><input type="checkbox" [name]="r.key + 'lock'" [(ngModel)]="r.locked" [attr.aria-label]="r.key + ' locked'" /> locked</label>
            <input [name]="r.key" [(ngModel)]="r.value" [disabled]="r.locked" [attr.aria-label]="r.key" placeholder="e.g. owner = @request.auth.id" />
          </div>
          }
        }
      </fieldset>
      @if (isAuth()) {
      <fieldset>
        <legend>Auth options</legend>
        @for (r of authRules; track r.key) {
          <div class="row">
            <span class="rule-name">{{ r.key }}</span>
            <label class="inline"><input type="checkbox" [name]="r.key + 'lock'" [(ngModel)]="r.locked" [attr.aria-label]="r.key + ' locked'" /> locked</label>
            <input [name]="r.key" [(ngModel)]="r.value" [disabled]="r.locked" [attr.aria-label]="r.key"
              [placeholder]="r.key === 'authRule' ? 'who may sign in, e.g. verified = true' : 'who may manage other records, e.g. @request.auth.role = &quot;staff&quot;'" />
          </div>
        }
        <div class="row">
          <label class="inline"><input type="checkbox" name="passwordEnabled" [(ngModel)]="passwordEnabled" /> password sign-in</label>
          <input name="identityFields" [(ngModel)]="identityFields" [disabled]="!passwordEnabled"
            placeholder="identity fields, e.g. email,username" aria-label="Identity fields" />
        </div>
        <div class="row">
          <span class="muted small">Token lifetimes (seconds):</span>
          @for (t of tokens; track t.key) {
            <label class="inline">{{ t.label }} <input type="number" min="10" class="secs" [name]="t.key" [(ngModel)]="t.duration" [attr.aria-label]="t.key + ' duration'" placeholder="default" /></label>
          }
        </div>
        @if (collection()) {
          <div class="row">
            <span class="muted small">Make every token issued so far invalid:</span>
            @for (t of tokens; track t.key) {
              <label class="inline"><input type="checkbox" [name]="t.key + 'renew'" [(ngModel)]="t.renew" [attr.aria-label]="'Invalidate ' + t.label + ' tokens'" /> {{ t.label }}</label>
            }
          </div>
        }
        <div class="row">
          <label class="inline"><input type="checkbox" name="mfaEnabled" [(ngModel)]="mfaEnabled" /> multi-factor sign-in: two different methods are needed</label>
          @if (mfaEnabled) {
            <label class="inline">time between the two (s) <input type="number" min="10" class="secs" name="mfaDuration" [(ngModel)]="mfaDuration" /></label>
            <input name="mfaRule" [(ngModel)]="mfaRule" aria-label="MFA rule" placeholder="for whom (empty: everyone), e.g. role = &quot;staff&quot;" />
          }
        </div>
      </fieldset>
      <fieldset>
        <legend>Emails</legend>
        <div class="row">
          <label class="inline"><input type="checkbox" name="otpEnabled" [(ngModel)]="otpEnabled" /> one-time password sign-in (emails a code)</label>
          @if (otpEnabled) {
            <label class="inline">valid for (s) <input type="number" min="10" class="secs" name="otpDuration" [(ngModel)]="otpDuration" /></label>
            <label class="inline">digits <input type="number" min="4" class="secs" name="otpLength" [(ngModel)]="otpLength" /></label>
          }
          <label class="inline"><input type="checkbox" name="alertEnabled" [(ngModel)]="alertEnabled" /> email an alert on a sign-in from a new device</label>
        </div>
        @if (collection()) {
          @for (t of templates; track t.key) {
            <details class="template">
              <summary>{{ t.label }} <span class="muted small">{{ t.subject }}</span></summary>
              <input [name]="'tsubject' + $index" [(ngModel)]="t.subject" [attr.aria-label]="t.key + ' subject'" placeholder="subject" />
              <textarea [name]="'tbody' + $index" rows="8" spellcheck="false" [(ngModel)]="t.body" [attr.aria-label]="t.key + ' body'" placeholder="HTML body"></textarea>
            </details>
          }
          <p class="muted small">{{ placeholders }}</p>
        } @else {
          <p class="muted small">The email templates can be edited once the collection is saved.</p>
        }
      </fieldset>
      <fieldset>
        <legend>OAuth2 <span class="muted small">(sign-in with another provider; set the provider's redirect URL to {{ redirectUrl }})</span></legend>
        <label class="inline"><input type="checkbox" name="oauth2Enabled" [(ngModel)]="oauth2Enabled" /> OAuth2 sign-in</label>
        @for (p of providers; track $index) {
          <div class="provider">
            <div class="row">
              <span class="rule-name">{{ p.name }}</span>
              <input [name]="'pid' + $index" [(ngModel)]="p.clientId" [attr.aria-label]="p.name + ' client id'" placeholder="client id" />
              <input type="password" autocomplete="new-password" [name]="'psecret' + $index" [(ngModel)]="p.clientSecret"
                [attr.aria-label]="p.name + ' client secret'" [placeholder]="p.existing ? 'client secret (unchanged)' : 'client secret'" />
              <button type="button" class="danger small" (click)="providers.splice($index, 1)" [attr.aria-label]="'Remove ' + p.name">Remove</button>
            </div>
            <div class="row">
              <span class="rule-name"></span>
              <input [name]="'pauth' + $index" [(ngModel)]="p.authURL" [attr.aria-label]="p.name + ' auth URL'" placeholder="auth URL (default)" />
              <input [name]="'ptoken' + $index" [(ngModel)]="p.tokenURL" [attr.aria-label]="p.name + ' token URL'" placeholder="token URL (default)" />
              <input [name]="'puser' + $index" [(ngModel)]="p.userInfoURL" [attr.aria-label]="p.name + ' user info URL'" placeholder="user info URL (default)" />
              <input [name]="'pdisplay' + $index" [(ngModel)]="p.displayName" [attr.aria-label]="p.name + ' display name'" placeholder="display name (default)" />
            </div>
            @if (p.name === 'apple') {
              <div class="row">
                <span class="rule-name"></span>
                <button type="button" class="small" (click)="appleOpen = !appleOpen" [attr.aria-expanded]="appleOpen">
                  {{ appleOpen ? 'Hide the secret generator' : 'Generate secret' }}</button>
                <span class="muted small">Apple's client secret is a JWT signed with your Sign in with Apple key. It expires, so generate a new one before then.</span>
              </div>
              @if (appleOpen) {
                <div class="row">
                  <span class="rule-name"></span>
                  <input name="appleTeamId" [(ngModel)]="appleTeamId" aria-label="Apple team id" placeholder="team id (10 characters)" />
                  <input name="appleKeyId" [(ngModel)]="appleKeyId" aria-label="Apple key id" placeholder="key id (10 characters)" />
                  <label class="inline">valid for (s)
                    <input type="number" min="1" max="15777000" class="secs" name="appleDuration" [(ngModel)]="appleDuration" aria-label="Apple secret duration" /></label>
                </div>
                <div class="row">
                  <span class="rule-name"></span>
                  <textarea name="applePrivateKey" rows="4" spellcheck="false" [(ngModel)]="applePrivateKey" aria-label="Apple private key"
                    placeholder="-----BEGIN PRIVATE KEY-----"></textarea>
                </div>
                <div class="row">
                  <span class="rule-name"></span>
                  <button type="button" (click)="generateAppleSecret(p)" [disabled]="appleBusy()">Generate and fill the client secret</button>
                  @if (appleError()) { <span class="error small" role="alert">{{ appleError() }}</span> }
                  @if (appleDone()) { <span class="muted small" role="status">Client secret filled in. Save the collection to keep it.</span> }
                </div>
              }
            }
          </div>
        }
        <div class="row">
          <select name="newProvider" [(ngModel)]="newProvider" aria-label="Provider to add">
            <option value="">choose a provider</option>
            @for (n of availableProviders(); track n) { <option [value]="n">{{ n }}</option> }
          </select>
          <button type="button" (click)="addProvider()" [disabled]="!newProvider">+ Add provider</button>
        </div>
        <div class="row">
          <span class="muted small">Copy the provider's data into fields:</span>
          @for (m of mapped; track m.key) {
            <label class="inline">{{ m.label }}
              <select [name]="'map' + m.key" [(ngModel)]="m.field" [attr.aria-label]="'mapped ' + m.key">
                <option value="">none</option>
                @for (f of fieldNames(m.field); track f) { <option [value]="f">{{ f }}</option> }
              </select>
            </label>
          }
        </div>
      </fieldset>
      }
      @if (error()) { <p class="error pre" role="alert">{{ error() }}</p> }
      <div class="actions">
        <button type="button" (click)="cancelled.emit()">Cancel</button>
        <button type="submit" class="primary" [disabled]="busy()">Save collection</button>
      </div>
    </form>
  `,
  styles: `
    .form { display: grid; gap: .9rem; margin-bottom: 1rem; }
    h2 { margin: 0; font-size: 1.1rem; }
    fieldset { border: 1px solid var(--line); border-radius: .5rem; display: grid; gap: .5rem; padding: .75rem; }
    .row { display: flex; gap: .5rem; align-items: center; flex-wrap: wrap; }
    .row input:not([type=checkbox]) { flex: 1; min-width: 8rem; }
    .inline { display: flex; gap: .3rem; align-items: center; white-space: nowrap; }
    .rule-name { width: 6.5rem; font-family: var(--mono); font-size: .85rem; }
    .row input.secs { flex: 0 0 6.5rem; min-width: 0; }
    .actions { display: flex; justify-content: flex-end; gap: .5rem; }
    .actions.left { justify-content: flex-start; }
    .field { border-bottom: 1px dashed var(--line); padding-bottom: .35rem; }
    .field summary { cursor: pointer; width: max-content; }
    details > summary { cursor: pointer; }
    .index { flex: 1; min-width: 12rem; field-sizing: content; }
    .pre { white-space: pre-wrap; }
    .table-wrap { overflow: auto; max-height: 20rem; border: 1px solid var(--line); border-radius: .5rem; }
    table { border-collapse: collapse; font-size: .85rem; min-width: 100%; }
    th, td { text-align: left; padding: .35rem .6rem; border-bottom: 1px solid var(--line); white-space: nowrap; max-width: 18rem; overflow: hidden; text-overflow: ellipsis; }
    .row.removed input:not([type=checkbox]), .row.removed select { text-decoration: line-through; opacity: .6; }
    .query { display: grid; gap: .3rem; }
    .query textarea { font-family: var(--mono); font-size: .85rem; }
    .provider { display: grid; gap: .35rem; padding-bottom: .5rem; border-bottom: 1px dashed var(--line); }
    .provider textarea { flex: 1; min-width: 8rem; font-family: var(--mono); font-size: .8rem; }
    .provider .row > .muted, .provider .row > .error { flex: 1 1 12rem; }
    .template { display: grid; gap: .35rem; }
    .template summary { cursor: pointer; }
    .template[open] { display: grid; gap: .35rem; padding-bottom: .5rem; }
    .template textarea { font-family: var(--mono); font-size: .8rem; }
  `,
})
export class CollectionForm implements OnInit {
  private readonly pb = inject(Pb);
  readonly collection = input<CollectionModel | null>(null);
  readonly saved = output<CollectionModel>();
  readonly cancelled = output<void>();
  readonly busy = signal(false);
  readonly error = signal('');
  readonly types = TYPES;
  name = '';
  type = 'base';
  viewQuery = '';
  fields: FieldRow[] = [];
  /** The system fields: their type's options can be changed, not their name or type. */
  systemFields: FieldRow[] = [];
  indexes: { sql: string }[] = [];
  indexColumns: string[] = [];
  indexUnique = false;
  readonly previewing = signal(false);
  readonly preview = signal<DryRun | null>(null);
  readonly previewError = signal('');
  private nextKey = 0;
  rules: RuleRow[] = [];
  authRules: RuleRow[] = [];
  passwordEnabled = true;
  identityFields = 'email';
  tokens: TokenRow[] = [];
  oauth2Enabled = false;
  providers: ProviderRow[] = [];
  mapped: MappedRow[] = [];
  newProvider = '';
  otpEnabled = false;
  otpDuration: number | null = 180;
  otpLength: number | null = 8;
  mfaEnabled = false;
  mfaDuration: number | null = 600;
  mfaRule = '';
  alertEnabled = true;
  templates: TemplateRow[] = [];
  readonly placeholders = 'Placeholders: {APP_NAME}, {APP_URL}, {RECORD:fieldName} and {TOKEN}; {OTP} and {OTP_ID} in the one-time password email; '
    + '{ALERT_INFO} in the alert. The text is HTML, sent inside the standard email layout with a plain-text copy.';
  readonly redirectUrl = `${window.location.origin}/api/oauth2-redirect`;
  // Apple's client secret generator (POST /api/settings/apple/generate-client-secret); the longest validity Apple allows is the default.
  appleOpen = false;
  appleTeamId = '';
  appleKeyId = '';
  appleDuration = 15777000;
  applePrivateKey = '';
  readonly appleBusy = signal(false);
  readonly appleError = signal('');
  readonly appleDone = signal(false);

  isView(): boolean {
    return (this.collection()?.type ?? this.type) === 'view';
  }

  isAuth(): boolean {
    return (this.collection()?.type ?? this.type) === 'auth';
  }

  ngOnInit(): void {
    const c = this.collection();
    this.name = c?.name ?? '';
    this.viewQuery = (c as { viewQuery?: string } | null)?.viewQuery ?? '';
    const row = (field: FieldData, existing: boolean): FieldRow =>
      ({ key: this.nextKey++, field: structuredClone(field), name: field['name'] as string, existing, removed: false, open: false });
    this.fields = c ? c.fields.filter((f) => !f.system).map((f) => row(f, true)) : [row({ name: 'title', type: 'text', required: true }, false)];
    this.systemFields = (c?.fields ?? []).filter((f) => f.system).map((f) => row(f, true));
    this.indexes = (c?.indexes ?? []).map((sql) => ({ sql }));
    const keys: RuleRow['key'][] = ['listRule', 'viewRule', 'createRule', 'updateRule', 'deleteRule'];
    this.rules = keys.map((key) => {
      const value = c ? (c[key] as string | null) : null;
      return { key, locked: value === null, value: value ?? '' };
    });
    // A new auth collection starts as PocketBase's do: everyone may sign in, nobody manages other records.
    const opts = (c ?? {}) as Record<string, unknown>;
    const authKeys: RuleRow['key'][] = ['authRule', 'manageRule'];
    this.authRules = authKeys.map((key) => {
      const value = c ? (opts[key] as string | null) : key === 'authRule' ? '' : null;
      return { key, locked: value === null, value: value ?? '' };
    });
    const passwordAuth = opts['passwordAuth'] as { enabled?: boolean; identityFields?: string[] } | undefined;
    this.passwordEnabled = passwordAuth?.enabled ?? true;
    this.identityFields = (passwordAuth?.identityFields ?? ['email']).join(',');
    this.tokens = TOKENS.map(([key, label]) => {
      const duration = (opts[key] as { duration?: number } | undefined)?.duration ?? null;
      return { key, label, duration, original: duration, renew: false };
    });
    // The API never returns client secrets: an empty secret box keeps the stored one.
    const oauth2 = opts['oauth2'] as { enabled?: boolean; providers?: Record<string, string>[]; mappedFields?: Record<string, string> } | undefined;
    this.oauth2Enabled = oauth2?.enabled ?? false;
    this.providers = (oauth2?.providers ?? []).map((p) => ({
      name: p['name'] ?? '', clientId: p['clientId'] ?? '', clientSecret: '', authURL: p['authURL'] ?? '', tokenURL: p['tokenURL'] ?? '',
      userInfoURL: p['userInfoURL'] ?? '', displayName: p['displayName'] ?? '', existing: true,
    }));
    this.mapped = MAPPED.map(([key, label]) => ({ key, label, field: oauth2?.mappedFields?.[key] ?? '' }));
    // New auth collections start with PocketBase's defaults: OTP off, alerts on.
    const otp = opts['otp'] as { enabled?: boolean; duration?: number; length?: number } | undefined;
    this.otpEnabled = otp?.enabled ?? false;
    this.otpDuration = otp?.duration ?? 180;
    this.otpLength = otp?.length ?? 8;
    const mfa = opts['mfa'] as { enabled?: boolean; duration?: number; rule?: string } | undefined;
    this.mfaEnabled = mfa?.enabled ?? false;
    this.mfaDuration = mfa?.duration ?? 600;
    this.mfaRule = mfa?.rule ?? '';
    this.alertEnabled = (opts['authAlert'] as { enabled?: boolean } | undefined)?.enabled ?? true;
    this.templates = TEMPLATES.map(([key, label]) => {
      const t = key.split('.').reduce<unknown>((o, k) => (o as Record<string, unknown> | undefined)?.[k], opts) as { subject?: string; body?: string } | undefined;
      const subject = t?.subject ?? '', body = t?.body ?? '';
      return { key, label, subject, body, original: JSON.stringify([subject, body]) };
    });
  }

  addField(): void {
    this.fields.push({ key: this.nextKey++, field: { type: 'text', required: false }, name: '', existing: false, removed: false, open: false });
  }

  /** A new field's type: the options of the old one go. A type that needs one (a select's values) shows them at once. */
  setType(f: FieldRow, type: string): void {
    f.field = { ...Object.fromEntries(Object.entries(f.field).filter(([k]) => COMMON.includes(k))), type, ...structuredClone(NEW_FIELD[type] ?? {}) };
    if (type === 'select') f.open = true;
  }

  move(i: number, by: number): void {
    const [row] = this.fields.splice(i, 1);
    this.fields.splice(i + by, 0, row);
  }

  /** The collections a relation can point to: any but a view. */
  targets(): CollectionModel[] {
    return this.pb.collections().filter((c) => c.type !== 'view');
  }

  columnNames(): string[] {
    return [...this.systemFields, ...this.fields].filter((f) => !f.removed && f.name.trim() && f.name !== 'id').map((f) => f.name.trim());
  }

  toggleColumn(name: string): void {
    this.indexColumns = this.indexColumns.includes(name) ? this.indexColumns.filter((n) => n !== name) : [...this.indexColumns, name];
  }

  addIndex(): void {
    const names = this.columnNames();
    const columns = this.indexColumns.filter((n) => names.includes(n)).map((name) => ({ name, collate: '', sort: '' }));
    if (!columns.length) return;
    this.indexes.push({ sql: buildIndex({ unique: this.indexUnique, optional: false, schema: '', name: '', table: this.name.trim() || 'collection', columns, where: '' }) });
    this.indexColumns = [];
    this.indexUnique = false;
  }

  /** Runs the view's query without keeping anything: its fields and up to 10 records, or what is wrong with it. */
  async previewView(): Promise<void> {
    this.previewing.set(true);
    this.previewError.set('');
    this.preview.set(null);
    try {
      this.preview.set(await this.pb.client.collections.dryRunViewQuery(this.viewQuery) as unknown as DryRun);
    } catch (err) {
      this.previewError.set(errorText(err));
    } finally {
      this.previewing.set(false);
    }
  }

  text(v: unknown): string {
    return v === null || v === undefined ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v);
  }

  /** An existing field is marked for removal (and can be kept again); a new one is just dropped from the form. */
  toggleRemove(i: number): void {
    const f = this.fields[i];
    if (f.existing) f.removed = !f.removed;
    else this.fields.splice(i, 1);
  }

  hasRemoved(): boolean {
    return this.fields.some((f) => f.removed);
  }

  availableProviders(): string[] {
    return PROVIDERS.filter((n) => !this.providers.some((p) => p.name === n));
  }

  addProvider(): void {
    if (!this.newProvider) return;
    this.providers.push({ name: this.newProvider, clientId: '', clientSecret: '', authURL: '', tokenURL: '', userInfoURL: '', displayName: '', existing: false });
    this.newProvider = '';
  }

  /** Signs Apple's client secret on the server (the provider's client id is the Services ID) and puts it in the secret box. */
  async generateAppleSecret(p: ProviderRow): Promise<void> {
    this.appleBusy.set(true);
    this.appleError.set('');
    this.appleDone.set(false);
    try {
      const r = await this.pb.client.settings.generateAppleClientSecret(
        p.clientId.trim(), this.appleTeamId.trim(), this.appleKeyId.trim(), this.applePrivateKey, Number(this.appleDuration));
      p.clientSecret = r.secret;
      this.appleDone.set(true);
    } catch (err) {
      this.appleError.set(errorText(err));
    } finally {
      this.appleBusy.set(false);
    }
  }

  // The indexes to save: those that weren't touched follow the renamed and removed fields.
  private indexList(): string[] {
    const removed = new Set(this.fields.filter((f) => f.existing && f.removed).map((f) => f.field['name'] as string));
    return followFields(this.indexes.map((ix) => ix.sql.trim()).filter(Boolean), this.renamed(), removed);
  }

  // The stored fields with another name in the form: old name to new name.
  private renamed(): Map<string, string> {
    return new Map(this.fields.filter((f) => f.existing && !f.removed && f.name.trim() !== f.field['name']).map((f) => [f.field['name'] as string, f.name.trim()]));
  }

  /** Fields a provider value can be copied into: this form's fields, plus the current choice. */
  fieldNames(current: string): string[] {
    const names = this.fields.filter((f) => !f.removed).map((f) => f.name.trim()).filter(Boolean);
    return current && !names.includes(current) ? [current, ...names] : names;
  }

  async save(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      const c = this.collection();
      // The fields in the form's order: an existing one with its id and changed options, a removed one left out.
      const fields = this.fields.filter((f) => !f.removed && (f.existing || f.name.trim())).map((f) => ({ ...f.field, name: f.name.trim() }));
      const body: Record<string, unknown> = Object.fromEntries(this.rules.map((r) => [r.key, r.locked ? null : r.value]));
      if (this.isAuth()) {
        const renamed = this.renamed();
        for (const r of this.authRules) body[r.key] = r.locked ? null : r.value;
        body['passwordAuth'] = {
          enabled: this.passwordEnabled,
          identityFields: this.identityFields.split(',').map((x) => x.trim()).filter(Boolean).map((n) => renamed.get(n) ?? n),
        };
        // Only changed lifetimes are sent; an empty box keeps the server's value.
        for (const t of this.tokens) {
          const change: Record<string, unknown> = {};
          if (t.duration !== null && `${t.duration}` !== '' && t.duration !== t.original) change['duration'] = Number(t.duration);
          if (t.renew) change['secret'] = randomId(50); // tokens signed with the old secret are refused from now on
          if (Object.keys(change).length) body[t.key] = change;
        }
        body['otp'] = { enabled: this.otpEnabled, ...(this.otpDuration ? { duration: Number(this.otpDuration) } : {}), ...(this.otpLength ? { length: Number(this.otpLength) } : {}) };
        body['mfa'] = { enabled: this.mfaEnabled, ...(this.mfaDuration ? { duration: Number(this.mfaDuration) } : {}), rule: this.mfaRule };
        body['authAlert'] = { enabled: this.alertEnabled };
        for (const t of this.templates) {
          if (JSON.stringify([t.subject, t.body]) === t.original) continue;
          const [option, nested] = t.key.split('.');
          const value = { subject: t.subject, body: t.body };
          if (nested) (body[option] as Record<string, unknown>)[nested] = value;
          else body[option] = value;
        }
        // Providers merge by name onto the stored ones, so a provider sent without a secret keeps its secret, pkce and extra.
        body['oauth2'] = {
          enabled: this.oauth2Enabled,
          mappedFields: Object.fromEntries(this.mapped.map((m) => [m.key, m.field])),
          providers: this.providers.map((p) => {
            const item: Record<string, unknown> = {
              name: p.name, clientId: p.clientId.trim(), authURL: p.authURL.trim(), tokenURL: p.tokenURL.trim(),
              userInfoURL: p.userInfoURL.trim(), displayName: p.displayName.trim(),
            };
            if (p.clientSecret) item['clientSecret'] = p.clientSecret;
            return item;
          }),
        };
      }
      let result: CollectionModel;
      if (c && !c.system && this.name.trim() !== c.name) body['name'] = this.name.trim();
      if (this.isView()) {
        // Views are read-only: no create, update or delete rules, and no fields of their own.
        delete body['createRule']; delete body['updateRule']; delete body['deleteRule'];
        body['viewQuery'] = this.viewQuery;
        if (c) result = await this.pb.client.collections.update(c.id, body);
        else result = await this.pb.client.collections.create({ ...body, name: this.name, type: 'view' });
      } else if (c) {
        // The whole list: the system fields first, then the others as the form shows them.
        body['fields'] = [...this.systemFields.map((f) => f.field), ...fields];
        body['indexes'] = this.indexList();
        result = await this.pb.client.collections.update(c.id, body);
      } else {
        body['name'] = this.name;
        body['type'] = this.type;
        if (this.indexes.length) body['indexes'] = this.indexList();
        body['fields'] = [
          ...fields,
          { name: 'created', type: 'autodate', onCreate: true, onUpdate: false },
          { name: 'updated', type: 'autodate', onCreate: true, onUpdate: true },
        ];
        result = await this.pb.client.collections.create(body);
      }
      this.saved.emit(result);
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
