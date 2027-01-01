import { Component, computed, effect, inject, OnInit, signal } from '@angular/core';
import { Router, RouterLink, RouterLinkActive, RouterOutlet } from '@angular/router';
import { errorText, Pb } from './pb';

@Component({
  selector: 'sb-shell',
  imports: [RouterOutlet, RouterLink, RouterLinkActive],
  template: `
    <div class="layout">
      <aside>
        <div class="brand">SmrutiBase</div>
        <nav aria-label="Collections">
          <div class="nav-head">
            <span>Collections</span>
            @if (!pb.hideControls()) {
              <a routerLink="/collections" [queryParams]="{ new: 1 }" class="small" title="New collection">+ New</a>
            }
          </div>
          @for (c of pb.collections(); track c.id) {
            @if (!c.system) {
              <a [routerLink]="['/collections', c.name]" routerLinkActive="active">
                {{ c.name }} <span class="tag">{{ c.type }}</span>
              </a>
            }
          }
          @if (systemCount() > 0) {
            <!-- PocketBase also keeps its system collections (_superusers, _otps, _mfas, ...) folded away. -->
            <details class="system-list">
              <summary>System collections ({{ systemCount() }})</summary>
              @for (c of pb.collections(); track c.id) {
                @if (c.system) {
                  <a [routerLink]="['/collections', c.name]" routerLinkActive="active" class="system">
                    {{ c.name }} <span class="tag">{{ c.type }}</span>
                  </a>
                }
              }
            </details>
          }
          @if (loadError()) { <p class="error">{{ loadError() }}</p> }
        </nav>
        <nav aria-label="System">
          <div class="nav-head"><span>System</span></div>
          <a routerLink="/overview" routerLinkActive="active">Collections overview</a>
          <a routerLink="/import-export" routerLinkActive="active">Import/export</a>
          <a routerLink="/logs" routerLinkActive="active">Logs</a>
          <a routerLink="/backups" routerLinkActive="active">Backups</a>
          <a routerLink="/crons" routerLinkActive="active">Crons</a>
          <a routerLink="/sql" routerLinkActive="active">SQL console</a>
          <a routerLink="/settings" routerLinkActive="active">Settings</a>
        </nav>
        <button class="signout" (click)="signOut()">Sign out {{ email }}</button>
      </aside>
      <main><router-outlet /></main>
    </div>
  `,
  styles: `
    .layout { display: grid; grid-template-columns: 15rem minmax(0, 1fr); min-height: 100dvh; }
    aside { border-right: 1px solid var(--line); padding: 1rem .75rem; display: flex; flex-direction: column; gap: 1.25rem; background: var(--panel); }
    .brand { font-weight: 700; font-size: 1.1rem; padding: 0 .5rem; }
    nav { display: grid; gap: .1rem; }
    .nav-head { display: flex; justify-content: space-between; align-items: center; color: var(--muted); font-size: .8rem; text-transform: uppercase; letter-spacing: .04em; padding: 0 .5rem .25rem; }
    nav a { padding: .35rem .5rem; border-radius: .4rem; color: inherit; text-decoration: none; display: flex; justify-content: space-between; gap: .5rem; }
    nav a:hover { background: var(--hover); }
    nav a.active { background: var(--accent-soft); color: var(--accent); }
    nav a.system { color: var(--muted); }
    .system-list summary { cursor: pointer; padding: .35rem .5rem; color: var(--muted); font-size: .85rem; border-radius: .4rem; }
    .system-list summary:hover { background: var(--hover); }
    .nav-head a { padding: 0; color: var(--accent); }
    .signout { margin-top: auto; font-size: .85rem; }
    main { padding: 1.25rem 1.5rem; min-width: 0; }
    @media (max-width: 720px) { .layout { grid-template-columns: minmax(0, 1fr); } aside { border-right: 0; border-bottom: 1px solid var(--line); } }
  `,
})
export class Shell implements OnInit {
  readonly pb = inject(Pb);
  private readonly router = inject(Router);
  readonly loadError = signal('');
  readonly systemCount = computed(() => this.pb.collections().filter((c) => c.system).length);
  readonly email = (this.pb.client.authStore.record?.['email'] as string | undefined) ?? '';

  constructor() {
    // The SDK forgets a sign-in whose token stopped working: the superuser's own new password or email, or their record is gone.
    effect(() => {
      if (!this.pb.signedIn() && !this.pb.left) void this.router.navigateByUrl('/login', { state: { notice: 'Your sign-in ended, as with a new password or email. Sign in again.' } });
    });
  }

  async ngOnInit(): Promise<void> {
    try {
      await Promise.all([this.pb.loadCollections(), this.pb.loadSettings()]);
    } catch (err) {
      this.loadError.set(errorText(err));
    }
  }

  async signOut(): Promise<void> {
    this.pb.signOut();
    await this.router.navigateByUrl('/login');
  }
}
