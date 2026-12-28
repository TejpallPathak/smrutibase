import { Component, inject, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { Router, RouterLink } from '@angular/router';
import { errorText, Pb } from './pb';

@Component({
  selector: 'sb-login',
  imports: [FormsModule, RouterLink],
  template: `
    <main class="login">
      <form class="card" (ngSubmit)="submit()">
        <h1>Superuser sign-in</h1>
        @if (notice) { <p class="notice" role="status">{{ notice }}</p> }
        <label>Email <input name="email" type="email" autocomplete="username" required [(ngModel)]="email" /></label>
        <label>Password <input name="password" type="password" autocomplete="current-password" required [(ngModel)]="password" /></label>
        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
        <button type="submit" class="primary" [disabled]="busy()">{{ busy() ? 'Signing in…' : 'Sign in' }}</button>
        <a class="forgot" routerLink="/request-password-reset">Forgotten password</a>
      </form>
    </main>
  `,
  styles: `
    .login { min-height: 100dvh; display: grid; place-items: center; padding: 1rem; }
    .card { width: min(24rem, 100%); display: grid; gap: .9rem; }
    h1 { font-size: 1.25rem; margin: 0 0 .25rem; }
    .notice { margin: 0; overflow-wrap: anywhere; }
    .forgot { justify-self: center; font-size: .9rem; }
  `,
})
export class Login {
  private readonly pb = inject(Pb);
  private readonly router = inject(Router);
  /** Why somebody is here who was signed in a moment ago. */
  readonly notice = this.router.currentNavigation()?.extras.state?.['notice'] as string | undefined;
  email = '';
  password = '';
  readonly busy = signal(false);
  readonly error = signal('');

  async submit(): Promise<void> {
    this.busy.set(true);
    this.error.set('');
    try {
      await this.pb.signIn(this.email, this.password);
      await this.router.navigateByUrl('/collections');
    } catch (err) {
      this.error.set(errorText(err));
    } finally {
      this.busy.set(false);
    }
  }
}
