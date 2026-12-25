import { Routes } from '@angular/router';
import { superuserGuard } from './pb';

export const routes: Routes = [
  { path: 'login', loadComponent: () => import('./login').then((m) => m.Login) },
  { path: 'request-password-reset', loadComponent: () => import('./request-password-reset').then((m) => m.RequestPasswordReset) },
  // The installer page the server opens on its first start (PocketBase's #/pbinstall/{token}).
  { path: 'pbinstall/:token', loadComponent: () => import('./installer').then((m) => m.Installer) },
  // Public pages the default email templates link to ({APP_URL}/_/#/auth/confirm-.../{TOKEN}), as in PocketBase.
  ...(['verification', 'password-reset', 'email-change'] as const).map((mode) => ({
    path: `auth/confirm-${mode}/:token`,
    data: { mode },
    loadComponent: () => import('./auth-confirm').then((m) => m.AuthConfirm),
  })),
  {
    path: '',
    canActivate: [superuserGuard],
    loadComponent: () => import('./shell').then((m) => m.Shell),
    children: [
      { path: '', pathMatch: 'full', redirectTo: 'collections' },
      { path: 'collections', loadComponent: () => import('./records').then((m) => m.Records) },
      { path: 'collections/:name', loadComponent: () => import('./records').then((m) => m.Records) },
      { path: 'overview', loadComponent: () => import('./overview').then((m) => m.Overview) },
      { path: 'import-export', loadComponent: () => import('./collections-io').then((m) => m.CollectionsIo) },
      { path: 'logs', loadComponent: () => import('./logs').then((m) => m.Logs) },
      { path: 'backups', loadComponent: () => import('./backups').then((m) => m.Backups) },
      { path: 'crons', loadComponent: () => import('./crons').then((m) => m.Crons) },
      { path: 'sql', loadComponent: () => import('./sql-console').then((m) => m.SqlConsole) },
      { path: 'settings', loadComponent: () => import('./settings').then((m) => m.Settings) },
    ],
  },
  { path: '**', redirectTo: '' },
];
