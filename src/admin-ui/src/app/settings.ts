import { Component, computed, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ClientResponseError } from 'pocketbase';
import { errorText, fieldErrors, Pb } from './pb';

/** An S3 section: the API never returns the secret, so an empty secret means "keep the saved one". */
interface S3Form {
  enabled: boolean;
  endpoint: string;
  bucket: string;
  region: string;
  accessKey: string;
  secret: string;
  forcePathStyle: boolean;
}

/** The SMTP section: the API never returns the password, so an empty password means "keep the saved one". */
interface SmtpForm {
  enabled: boolean;
  host: string;
  port: number;
  username: string;
  password: string;
  authMethod: string;
  tls: boolean;
  localName: string;
}

/** One of rateLimits.rules: at most maxRequests from a client within duration seconds. */
interface RateRule {
  label: string;
  audience: string;
  duration: number;
  maxRequests: number;
}

/** The parts of GET /api/settings this page edits. */
interface SettingsForm {
  appName: string;
  appURL: string;
  hideControls: boolean;
  senderName: string;
  senderAddress: string;
  smtp: SmtpForm;
  batchEnabled: boolean;
  batchMaxRequests: number;
  batchTimeout: number;
  batchMaxBodyMB: number;
  maxDays: number;
  minLevel: number;
  logIP: boolean;
  logAuthId: boolean;
  proxyHeaders: string;
  useLeftmostIP: boolean;
  superuserIPs: string;
  rateEnabled: boolean;
  rateRules: RateRule[];
  rateExcludedIPs: string;
  backupPreset: string;
  backupCron: string;
  backupKeep: number;
  s3: S3Form;
  backupsS3: S3Form;
}

/** The two S3 sections: where their settings live, the form key, and the filesystem name for POST /api/settings/test/s3. */
const S3_SECTIONS = [
  { form: 's3', path: 's3', test: 'storage', legend: 'File storage (S3)', note: 'Record files and their thumbnails are stored in this bucket instead of the local storage folder. Files already stored are not moved.' },
  { form: 'backupsS3', path: 'backups.s3', test: 'backups', legend: 'Backups storage (S3)', note: 'Backups are created in, listed from and restored from this bucket instead of the local backups folder.' },
] as const;

const s3Form = (s: Record<string, unknown>): S3Form => ({
  enabled: !!s['enabled'], endpoint: String(s['endpoint'] ?? ''), bucket: String(s['bucket'] ?? ''), region: String(s['region'] ?? ''),
  accessKey: String(s['accessKey'] ?? ''), secret: '', forcePathStyle: !!s['forcePathStyle'],
});
const s3Body = (f: S3Form) => ({
  enabled: f.enabled, endpoint: f.endpoint, bucket: f.bucket, region: f.region, accessKey: f.accessKey, forcePathStyle: f.forcePathStyle,
  ...(f.secret ? { secret: f.secret } : {}),
});

/** The emails POST /api/settings/test/email can send. */
const TEST_TEMPLATES = [
  ['verification', 'Verification'], ['password-reset', 'Password reset'], ['email-change', 'Email change'],
  ['otp', 'One-time password'], ['login-alert', 'New sign-in alert'],
] as const;

/** Backup schedules by their cron expression; "" is off, and any other expression is "custom". */
const BACKUP_PRESETS = [
  ['', 'Off'], ['0 0 * * *', 'Every day at 00:00'], ['0 0 * * 0', 'Every Sunday at 00:00'],
  ['0 0 * * 1,3', 'Every Monday and Wednesday at 00:00'], ['0 0 1 * *', 'On the first day of the month at 00:00'], ['custom', 'Custom…'],
] as const;

/** Suggestions for a rate limit's label: tags of every collection, and path prefixes. */
const RATE_LABELS = ['*:auth', '*:create', '*:list', '*:view', '*:update', '*:delete', '*:file', '/api/', '/api/batch', 'POST /api/'] as const;

const list = (text: string) => text.split(',').map((s) => s.trim()).filter(Boolean);

@Component({
  selector: 'sb-settings',
  imports: [FormsModule],
  template: `
    <header class="bar"><h1>Settings</h1></header>
    @if (form(); as f) {
      <form class="grid" (ngSubmit)="save()">
        <fieldset class="card">
          <legend>Application</legend>
          <label>App name <input name="appName" [(ngModel)]="f.appName" required /></label>
          @if (err('meta.appName')) { <p class="error">{{ err('meta.appName') }}</p> }
          <label>App URL <input name="appURL" [(ngModel)]="f.appURL" required /></label>
          @if (err('meta.appURL')) { <p class="error">{{ err('meta.appURL') }}</p> }
          <label class="inline"><input type="checkbox" name="hideControls" [(ngModel)]="f.hideControls" /> Hide collection create and edit controls</label>
        </fieldset>

        <fieldset class="card" data-mail>
          <legend>Mail</legend>
          <label>Sender name <input name="senderName" [(ngModel)]="f.senderName" required /></label>
          @if (err('meta.senderName')) { <p class="error">{{ err('meta.senderName') }}</p> }
          <label>Sender address <input name="senderAddress" type="email" [(ngModel)]="f.senderAddress" required /></label>
          @if (err('meta.senderAddress')) { <p class="error">{{ err('meta.senderAddress') }}</p> }
          <label class="inline"><input type="checkbox" name="smtpEnabled" [(ngModel)]="f.smtp.enabled" /> Send through an SMTP server</label>
          @if (f.smtp.enabled) {
            <label>Host <input name="smtpHost" [(ngModel)]="f.smtp.host" placeholder="smtp.example.com" /></label>
            @if (err('smtp.host')) { <p class="error">{{ err('smtp.host') }}</p> }
            <label>Port <input type="number" name="smtpPort" min="1" max="65535" [(ngModel)]="f.smtp.port" /></label>
            @if (err('smtp.port')) { <p class="error">{{ err('smtp.port') }}</p> }
            <label>Username <input name="smtpUsername" [(ngModel)]="f.smtp.username" autocomplete="off" /></label>
            @if (err('smtp.username')) { <p class="error">{{ err('smtp.username') }}</p> }
            <label>Password <input type="password" name="smtpPassword" [(ngModel)]="f.smtp.password" autocomplete="new-password" placeholder="Leave empty to keep the saved password" /></label>
            @if (err('smtp.password')) { <p class="error">{{ err('smtp.password') }}</p> }
            <label>Sign-in method
              <select name="smtpAuthMethod" [(ngModel)]="f.smtp.authMethod">
                <option value="PLAIN">PLAIN (default)</option>
                <option value="LOGIN">LOGIN</option>
              </select>
            </label>
            @if (err('smtp.authMethod')) { <p class="error">{{ err('smtp.authMethod') }}</p> }
            <label class="inline"><input type="checkbox" name="smtpTls" [(ngModel)]="f.smtp.tls" /> TLS from the start (usually port 465); otherwise STARTTLS is used when the server offers it</label>
            <label>EHLO name (optional) <input name="smtpLocalName" [(ngModel)]="f.smtp.localName" placeholder="localhost" /></label>
            @if (err('smtp.localName')) { <p class="error">{{ err('smtp.localName') }}</p> }
            <p class="muted small">The username and password are only sent over TLS, or to an SMTP server on this machine.</p>
          } @else {
            <p class="muted small">Without SMTP, emails go through the server's <code>sendmail</code> command, if it has one.</p>
          }
          <div class="test">
            <input name="testTo" type="email" [(ngModel)]="testTo" placeholder="to@example.com" aria-label="Test email address" />
            <select name="testTemplate" [(ngModel)]="testTemplate" aria-label="Test email template">
              @for (t of testTemplates; track t[0]) { <option [value]="t[0]">{{ t[1] }}</option> }
            </select>
            <select name="testCollection" [(ngModel)]="testCollection" aria-label="Collection for the test email">
              @for (c of authCollections(); track c.id) { <option [value]="c.name">{{ c.name }}</option> }
            </select>
            <button type="button" (click)="testEmail()" [disabled]="testing() === 'mail' || !testTo">{{ testing() === 'mail' ? 'Sending…' : 'Send test email' }}</button>
            @if (testResult()['mail']; as r) { <span [class]="r.ok ? 'ok' : 'error'" [attr.role]="r.ok ? 'status' : 'alert'">{{ r.text }}</span> }
          </div>
          <p class="muted small">The test uses the saved settings and the collection's email template.</p>
        </fieldset>

        <fieldset class="card">
          <legend>Batch API</legend>
          <label class="inline"><input type="checkbox" name="batchEnabled" [(ngModel)]="f.batchEnabled" /> Allow batch requests (several record changes in one transaction, <code>pb.createBatch()</code>)</label>
          <label>Max requests per batch
            <input type="number" name="batchMaxRequests" min="0" [(ngModel)]="f.batchMaxRequests" />
          </label>
          @if (err('batch.maxRequests')) { <p class="error">{{ err('batch.maxRequests') }}</p> }
          <label>Timeout (seconds)
            <input type="number" name="batchTimeout" min="0" [(ngModel)]="f.batchTimeout" />
          </label>
          @if (err('batch.timeout')) { <p class="error">{{ err('batch.timeout') }}</p> }
          <label>Max body size (MB, 0 = 128 MB)
            <input type="number" name="batchMaxBodyMB" min="0" step="any" [(ngModel)]="f.batchMaxBodyMB" />
          </label>
          @if (err('batch.maxBodySize')) { <p class="error">{{ err('batch.maxBodySize') }}</p> }
        </fieldset>

        <fieldset class="card">
          <legend>Request logs</legend>
          <label>Keep logs for (days, 0 turns logging off and deletes the stored logs)
            <input type="number" name="maxDays" min="0" [(ngModel)]="f.maxDays" />
          </label>
          @if (err('logs.maxDays')) { <p class="error">{{ err('logs.maxDays') }}</p> }
          <label>Minimum level
            <select name="minLevel" [(ngModel)]="f.minLevel">
              <option [ngValue]="-4">Debug (-4)</option>
              <option [ngValue]="0">Info (0): all requests</option>
              <option [ngValue]="4">Warn (4)</option>
              <option [ngValue]="8">Error (8): failed requests only</option>
            </select>
          </label>
          <label class="inline"><input type="checkbox" name="logIP" [(ngModel)]="f.logIP" /> Log IP addresses</label>
          <label class="inline"><input type="checkbox" name="logAuthId" [(ngModel)]="f.logAuthId" /> Log the signed-in record's id</label>
        </fieldset>

        <fieldset class="card">
          <legend>Behind a reverse proxy</legend>
          <label>Trusted proxy headers (comma separated, e.g. X-Real-IP)
            <input name="proxyHeaders" [(ngModel)]="f.proxyHeaders" placeholder="X-Forwarded-For" />
          </label>
          <label class="inline"><input type="checkbox" name="useLeftmostIP" [(ngModel)]="f.useLeftmostIP" /> Use the leftmost IP in the header</label>
          <p class="muted small">Only set this when a proxy you control always sets the header; otherwise clients can fake their IP.</p>
        </fieldset>

        <fieldset class="card">
          <legend>Superuser access</legend>
          <label>Allowed IPs or subnets (comma separated; empty = any address)
            <input name="superuserIPs" [(ngModel)]="f.superuserIPs" placeholder="203.0.113.10, 10.0.0.0/8" />
          </label>
          @for (e of listErrors('superuserIPs'); track e) { <p class="error">{{ e }}</p> }
          <p class="muted small">Superuser requests from any other address are refused, including this page. Include your own address.</p>
        </fieldset>

        <fieldset class="card" data-rate-limits>
          <legend>Rate limits</legend>
          <label class="inline"><input type="checkbox" name="rateEnabled" [(ngModel)]="f.rateEnabled" /> Limit how many requests one client (IP address) can send</label>
          @if (f.rateEnabled) {
            @for (r of f.rateRules; track r; let i = $index) {
              <div class="rule" role="group" [attr.aria-label]="'Rule ' + (i + 1)">
                <label>Applies to <input name="ruleLabel" [ngModelOptions]="alone" [(ngModel)]="r.label" list="rate-labels" placeholder="/api/ or posts:create" /></label>
                <label>Requests <input type="number" name="ruleMax" min="1" [ngModelOptions]="alone" [(ngModel)]="r.maxRequests" /></label>
                <label>Seconds <input type="number" name="ruleDuration" min="1" [ngModelOptions]="alone" [(ngModel)]="r.duration" /></label>
                <label>Who
                  <select name="ruleAudience" [ngModelOptions]="alone" [(ngModel)]="r.audience">
                    <option value="">Everyone</option>
                    <option value="@guest">Guests</option>
                    <option value="@auth">Signed-in users</option>
                  </select>
                </label>
                <button type="button" class="small danger" [attr.aria-label]="'Remove rule ' + (i + 1)" (click)="f.rateRules.splice(i, 1)">Remove</button>
              </div>
              @for (e of listErrors('rateLimits.rules.' + i); track e) { <p class="error">{{ e }}</p> }
            }
            @if (err('rateLimits.rules')) { <p class="error">{{ err('rateLimits.rules') }}</p> }
            <div><button type="button" class="small" (click)="addRule(f)">Add rule</button></div>
            <datalist id="rate-labels">@for (l of rateLabels; track l) { <option [value]="l"></option> }</datalist>
            <label>Never limited (IPs or subnets, comma separated)
              <input name="rateExcludedIPs" [(ngModel)]="f.rateExcludedIPs" placeholder="203.0.113.10, 10.0.0.0/8" />
            </label>
            @for (e of listErrors('rateLimits.excludedIPs'); track e) { <p class="error">{{ e }}</p> }
            <p class="muted small">A rule applies to a path (<code>/api/health</code>), a path with its method (<code>POST /api/batch</code>), every path under a prefix that ends in <code>/</code>, or an action on a collection (<code>posts:create</code>, <code>*:auth</code> for all of them). The most exact rule counts. Superusers are never limited. Behind a reverse proxy, set the trusted header above, or all clients share the proxy's address.</p>
          }
        </fieldset>

        <fieldset class="card" data-backup-schedule>
          <legend>Automatic backups</legend>
          <label>Schedule
            <select name="backupPreset" [(ngModel)]="f.backupPreset" (ngModelChange)="pickSchedule(f, $event)">
              @for (p of backupPresets; track p[0]) { <option [value]="p[0]">{{ p[1] }}</option> }
            </select>
          </label>
          @if (f.backupPreset === 'custom') {
            <label>Cron expression (minute, hour, day, month, weekday) <input name="backupCron" [(ngModel)]="f.backupCron" placeholder="30 2 * * *" /></label>
          }
          @if (err('backups.cron')) { <p class="error">{{ err('backups.cron') }}</p> }
          @if (f.backupPreset) {
            <label>Keep the newest <input type="number" name="backupKeep" min="1" [(ngModel)]="f.backupKeep" /></label>
            @if (err('backups.cronMaxKeep')) { <p class="error">{{ err('backups.cronMaxKeep') }}</p> }
            <p class="muted small">Times are UTC. Older automatic backups are deleted; the ones you make yourself stay.</p>
          }
        </fieldset>

        @for (x of s3Sections; track x.form) {
          <fieldset class="card" [attr.data-s3]="x.test">
            <legend>{{ x.legend }}</legend>
            <label class="inline"><input type="checkbox" [name]="x.form + 'Enabled'" [attr.name]="x.form + 'Enabled'" [(ngModel)]="f[x.form].enabled" /> Use S3-compatible storage</label>
            @if (f[x.form].enabled) {
              <label>Endpoint <input [name]="x.form + 'Endpoint'" [attr.name]="x.form + 'Endpoint'" [(ngModel)]="f[x.form].endpoint" placeholder="https://s3.eu-central-1.amazonaws.com" /></label>
              @if (err(x.path + '.endpoint')) { <p class="error">{{ err(x.path + '.endpoint') }}</p> }
              <label>Bucket <input [name]="x.form + 'Bucket'" [attr.name]="x.form + 'Bucket'" [(ngModel)]="f[x.form].bucket" /></label>
              @if (err(x.path + '.bucket')) { <p class="error">{{ err(x.path + '.bucket') }}</p> }
              <label>Region <input [name]="x.form + 'Region'" [attr.name]="x.form + 'Region'" [(ngModel)]="f[x.form].region" placeholder="us-east-1" /></label>
              @if (err(x.path + '.region')) { <p class="error">{{ err(x.path + '.region') }}</p> }
              <label>Access key <input [name]="x.form + 'AccessKey'" [attr.name]="x.form + 'AccessKey'" [(ngModel)]="f[x.form].accessKey" autocomplete="off" /></label>
              @if (err(x.path + '.accessKey')) { <p class="error">{{ err(x.path + '.accessKey') }}</p> }
              <label>Secret <input type="password" [name]="x.form + 'Secret'" [attr.name]="x.form + 'Secret'" [(ngModel)]="f[x.form].secret" autocomplete="new-password" placeholder="Leave empty to keep the saved secret" /></label>
              @if (err(x.path + '.secret')) { <p class="error">{{ err(x.path + '.secret') }}</p> }
              <label class="inline"><input type="checkbox" [name]="x.form + 'ForcePathStyle'" [attr.name]="x.form + 'ForcePathStyle'" [(ngModel)]="f[x.form].forcePathStyle" /> Force path-style addressing (needed by MinIO and some other providers)</label>
            }
            <p class="muted small">{{ x.note }}</p>
            <div class="test">
              <button type="button" (click)="testS3(x.test)" [disabled]="testing() === x.test">{{ testing() === x.test ? 'Testing…' : 'Test the saved settings' }}</button>
              @if (testResult()[x.test]; as r) { <span [class]="r.ok ? 'ok' : 'error'" [attr.role]="r.ok ? 'status' : 'alert'">{{ r.text }}</span> }
            </div>
          </fieldset>
        }

        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
        @if (saved()) { <p class="ok" role="status">Saved.</p> }
        <div class="actions"><button type="submit" class="primary" [disabled]="busy()">{{ busy() ? 'Saving…' : 'Save settings' }}</button></div>
      </form>
    } @else if (error()) {
      <p class="error" role="alert">{{ error() }}</p>
    } @else {
      <p class="muted">Loading…</p>
    }
  `,
  styles: `
    h1 { font-size: 1.3rem; margin: 0; }
    .grid { display: grid; grid-template-columns: minmax(0, 1fr); gap: 1rem; max-width: 46rem; }
    fieldset { display: grid; grid-template-columns: minmax(0, 1fr); gap: .6rem; margin: 0; }
    legend { font-weight: 600; padding: 0 .25rem; }
    label.inline { display: flex; align-items: center; gap: .4rem; }
    .ok { color: var(--accent); margin: 0; }
    .rule { display: grid; grid-template-columns: minmax(9rem, 1fr) 6rem 5rem 9rem auto; gap: .5rem; align-items: end; }
    .rule input, .rule select { width: 100%; }
    @media (max-width: 40rem) { .rule { grid-template-columns: 1fr 1fr; padding-bottom: .6rem; border-bottom: 1px solid var(--line); } .rule label:first-child { grid-column: 1 / -1; } }
    .test { display: flex; align-items: center; gap: .6rem; flex-wrap: wrap; }
    .test .error { white-space: pre-wrap; margin: 0; }
  `,
})
export class Settings implements OnInit {
  private readonly pb = inject(Pb);
  readonly form = signal<SettingsForm | null>(null);
  readonly errors = signal<Record<string, string>>({});
  readonly error = signal('');
  readonly busy = signal(false);
  readonly saved = signal(false);
  readonly s3Sections = S3_SECTIONS;
  readonly rateLabels = RATE_LABELS;
  readonly backupPresets = BACKUP_PRESETS;
  readonly alone = { standalone: true };
  readonly testing = signal('');
  readonly testResult = signal<Record<string, { ok: boolean; text: string }>>({});
  readonly testTemplates = TEST_TEMPLATES;
  readonly authCollections = computed(() => this.pb.collections().filter((c) => c.type === 'auth'));
  testTo = '';
  testTemplate = 'verification';
  testCollection = '_superusers';

  ngOnInit(): void {
    void this.load();
  }

  err(path: string): string {
    return this.errors()[path] ?? '';
  }

  listErrors(prefix: string): string[] {
    return Object.entries(this.errors())
      .filter(([k]) => k.startsWith(prefix + '.'))
      .map(([k, v]) => `${k.slice(prefix.length + 1)}: ${v}`);
  }

  addRule(f: SettingsForm): void {
    f.rateRules.push({ label: '', audience: '', duration: 10, maxRequests: 100 });
  }

  pickSchedule(f: SettingsForm, preset: string): void {
    if (preset !== 'custom') f.backupCron = preset;
    if (preset && !f.backupKeep) f.backupKeep = 3;
  }

  async load(): Promise<void> {
    try {
      const s = await this.pb.client.settings.getAll();
      this.form.set({
        appName: s['meta'].appName,
        appURL: s['meta'].appURL,
        hideControls: s['meta'].hideControls,
        senderName: s['meta'].senderName,
        senderAddress: s['meta'].senderAddress,
        smtp: {
          enabled: !!s['smtp'].enabled, host: s['smtp'].host ?? '', port: s['smtp'].port ?? 587, username: s['smtp'].username ?? '',
          password: '', authMethod: s['smtp'].authMethod || 'PLAIN', tls: !!s['smtp'].tls, localName: s['smtp'].localName ?? '',
        },
        batchEnabled: s['batch'].enabled,
        batchMaxRequests: s['batch'].maxRequests,
        batchTimeout: s['batch'].timeout,
        batchMaxBodyMB: s['batch'].maxBodySize / 1048576,
        maxDays: s['logs'].maxDays,
        minLevel: s['logs'].minLevel,
        logIP: s['logs'].logIP,
        logAuthId: s['logs'].logAuthId,
        proxyHeaders: (s['trustedProxy'].headers as string[]).join(', '),
        useLeftmostIP: s['trustedProxy'].useLeftmostIP,
        superuserIPs: (s['superuserIPs'] as string[]).join(', '),
        rateEnabled: s['rateLimits'].enabled,
        rateRules: ((s['rateLimits'].rules ?? []) as RateRule[]).map((r) => ({ ...r })),
        rateExcludedIPs: ((s['rateLimits'].excludedIPs ?? []) as string[]).join(', '),
        backupPreset: BACKUP_PRESETS.some(([cron]) => cron === s['backups'].cron) ? s['backups'].cron : 'custom',
        backupCron: s['backups'].cron,
        backupKeep: s['backups'].cronMaxKeep,
        s3: s3Form(s['s3']),
        backupsS3: s3Form(s['backups']['s3']),
      });
    } catch (err) {
      this.error.set(errorText(err));
    }
  }

  async save(): Promise<void> {
    const f = this.form();
    if (!f) return;
    this.busy.set(true);
    this.saved.set(false);
    this.error.set('');
    this.errors.set({});
    try {
      const s = await this.pb.client.settings.update({
        meta: { appName: f.appName, appURL: f.appURL, hideControls: f.hideControls, senderName: f.senderName, senderAddress: f.senderAddress },
        smtp: {
          enabled: f.smtp.enabled, host: f.smtp.host.trim(), port: Number(f.smtp.port), username: f.smtp.username,
          authMethod: f.smtp.authMethod, tls: f.smtp.tls, localName: f.smtp.localName.trim(),
          ...(f.smtp.password ? { password: f.smtp.password } : {}),
        },
        batch: {
          enabled: f.batchEnabled,
          maxRequests: Number(f.batchMaxRequests),
          timeout: Number(f.batchTimeout),
          maxBodySize: Math.round(Number(f.batchMaxBodyMB) * 1048576),
        },
        logs: { maxDays: Number(f.maxDays), minLevel: Number(f.minLevel), logIP: f.logIP, logAuthId: f.logAuthId },
        trustedProxy: { headers: list(f.proxyHeaders), useLeftmostIP: f.useLeftmostIP },
        superuserIPs: list(f.superuserIPs),
        s3: s3Body(f.s3),
        rateLimits: {
          enabled: f.rateEnabled,
          rules: f.rateRules.map((r) => ({ label: r.label.trim(), audience: r.audience, duration: Number(r.duration), maxRequests: Number(r.maxRequests) })),
          excludedIPs: list(f.rateExcludedIPs),
        },
        backups: { cron: f.backupCron.trim(), cronMaxKeep: Number(f.backupKeep), s3: s3Body(f.backupsS3) },
      });
      this.pb.hideControls.set(s['meta'].hideControls);
      this.pb.batch.set(Boolean(s['batch']?.enabled));
      f.s3.secret = '';
      f.backupsS3.secret = '';
      f.smtp.password = '';
      this.saved.set(true);
    } catch (err) {
      if (err instanceof ClientResponseError) this.errors.set(fieldErrors(err));
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }

  /** POST /api/settings/test/email: sends one auth email of a collection with the saved settings (not the unsaved form). */
  async testEmail(): Promise<void> {
    this.testing.set('mail');
    this.testResult.update(({ mail: _, ...rest }) => rest);
    try {
      await this.pb.client.settings.testEmail(this.testCollection, this.testTo.trim(), this.testTemplate);
      this.testResult.update((r) => ({ ...r, mail: { ok: true, text: `Sent to ${this.testTo.trim()}.` } }));
    } catch (err) {
      this.testResult.update((r) => ({ ...r, mail: { ok: false, text: errorText(err) } }));
    } finally {
      this.testing.set('');
    }
  }

  /** POST /api/settings/test/s3: uploads and deletes a small file with the saved settings (not the unsaved form). */
  async testS3(filesystem: 'storage' | 'backups'): Promise<void> {
    this.testing.set(filesystem);
    this.testResult.update(({ [filesystem]: _, ...rest }) => rest);
    try {
      await this.pb.client.settings.testS3(filesystem);
      this.testResult.update((r) => ({ ...r, [filesystem]: { ok: true, text: 'Connection works: a test file was uploaded and deleted.' } }));
    } catch (err) {
      this.testResult.update((r) => ({ ...r, [filesystem]: { ok: false, text: errorText(err) } }));
    } finally {
      this.testing.set('');
    }
  }
}
