import { Component, inject, OnInit, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, Router, RouterLink } from '@angular/router';
import { getTokenPayload, isTokenExpired } from 'pocketbase';
import { errorText, Pb } from './pb';

/**
 * PocketBase's installer page (#/pbinstall/{token}): the server opens it on its first start, with a 30-minute token of
 * the installer superuser, to create the first real superuser or to start from a backup.
 */
@Component({
  selector: 'sb-installer',
  imports: [FormsModule, RouterLink],
  template: `
    <main class="installer">
      @if (invalid()) {
        <div class="card">
          <h1>Set up SmrutiBase</h1>
          <p class="error" role="alert">The installer token is invalid or has expired.</p>
          <a routerLink="/login">Go to sign-in</a>
        </div>
      } @else if (restoring()) {
        <div class="card">
          <h1>Set up SmrutiBase</h1>
          <p role="status">Please wait while extracting the uploaded archive!</p>
        </div>
      } @else {
        <form class="card" (ngSubmit)="submit()">
          <h1>Set up SmrutiBase</h1>
          <p>Create your first superuser account in order to continue:</p>
          <label>Email <input name="email" type="email" autocomplete="username" required [(ngModel)]="email" /></label>
          <label>
            Password
            <input name="password" type="password" autocomplete="new-password" required [(ngModel)]="password" />
            <small>Recommended at least 10 characters.</small>
          </label>
          <label>Password confirm <input name="passwordConfirm" type="password" autocomplete="new-password" required [(ngModel)]="passwordConfirm" /></label>
          @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
          <button type="submit" class="primary" [disabled]="busy()">{{ busy() ? 'Creating…' : 'Create superuser and sign in' }}</button>
          <p class="or">Or initialize from a backup</p>
          <label class="file">
            Backup file (.zip)
            <input name="backup" type="file" accept=".zip" [disabled]="busy()" (change)="restore($event)" />
          </label>
        </form>
      }
    </main>
  `,
  styles: `
    .installer { min-height: 100dvh; display: grid; place-items: center; padding: 1rem; }
    .card { width: min(26rem, 100%); display: grid; gap: .9rem; }
    h1 { font-size: 1.25rem; margin: 0 0 .25rem; }
    p { margin: 0; }
    label small { display: block; opacity: .75; font-size: .8rem; margin-top: .25rem; }
    .or { text-align: center; opacity: .75; font-size: .9rem; }
  `,
})
export class Installer implements OnInit {
  private readonly pb = inject(Pb);
  private readonly router = inject(Router);
  private readonly route = inject(ActivatedRoute);
  private token = '';
  email = '';
  password = '';
  passwordConfirm = '';
  readonly busy = signal(false);
  readonly error = signal('');
  readonly invalid = signal(false);
  readonly restoring = signal(false);

  ngOnInit(): void {
    // A guest-only page, as in PocketBase: a signed-in superuser goes to the dashboard.
    if (this.pb.isSuperuser()) {
      void this.router.navigateByUrl('/');
      return;
    }
    this.token = this.route.snapshot.paramMap.get('token') ?? '';
    const payload = getTokenPayload(this.token);
    if (payload['type'] !== 'auth' || isTokenExpired(this.token)) this.invalid.set(true);
  }

  private get headers(): Record<string, string> {
    return { Authorization: this.token };
  }

  async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      await this.pb.client.collection('_superusers').create(
        { email: this.email, password: this.password, passwordConfirm: this.passwordConfirm },
        { headers: this.headers },
      );
      await this.pb.signIn(this.email, this.password);
      await this.router.navigateByUrl('/');
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }

  async restore(event: Event): Promise<void> {
    const input = event.target as HTMLInputElement;
    const file = input.files?.[0];
    input.value = '';
    if (!file) return;
    if (!confirm("Note that we don't perform validations for the uploaded backup files. Proceed with caution and only if you trust the file source.\n\n" +
      `Do you really want to upload and initialize "${file.name}"?`)) return;
    this.busy.set(true);
    this.error.set('');
    try {
      await this.pb.client.backups.upload({ file }, { headers: this.headers });
      await this.pb.client.backups.restore(file.name, { headers: this.headers });
      this.restoring.set(true);
      // PocketBase waits 3 seconds for the restore before it leaves the page.
      await new Promise((resolve) => setTimeout(resolve, 3000));
      await this.router.navigateByUrl('/');
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
