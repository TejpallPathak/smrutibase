# Putting it on a server

SmrutiBase is not production ready yet. For a demo, a test or a small tool whose loss would not hurt, this is how to run it.

## The plan

1. The program listens on `127.0.0.1` only, behind nginx or Caddy, which has the HTTPS certificate. SmrutiBase has no HTTPS of its own.
2. It runs as a service, as a user of its own that owns only its folder.
3. Migrations and hooks come from the repository. Nothing is changed by hand in the admin UI there.
4. Backups are made every day and copied to another machine, and restoring one has been tried.

## The service (Linux, systemd)

```ini
[Unit]
Description=Notes backend
After=network-online.target
Wants=network-online.target

[Service]
User=notes
Group=notes
WorkingDirectory=/opt/notes
ExecStart=/opt/notes/smrutibase serve --http=127.0.0.1:8090 --automigrate=false --hooksWatch=false
Restart=always
RestartSec=3
LimitNOFILE=8192
NoNewPrivileges=true
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/opt/notes/sb_data

[Install]
WantedBy=multi-user.target
```

Make the superuser before the first start, as the same user:

```sh
sudo -u notes /opt/notes/smrutibase superuser create admin@example.com "<a strong password>"
```

## The reverse proxy

Caddy gets the certificate by itself:

```
notes.example.com {
    request_body {
        max_size 50MB
    }
    reverse_proxy 127.0.0.1:8090 {
        header_up X-Real-IP {remote_host}
    }
}
```

nginx, with a certificate from certbot:

```nginx
server {
    listen 443 ssl;
    server_name notes.example.com;
    ssl_certificate     /etc/letsencrypt/live/notes.example.com/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/notes.example.com/privkey.pem;
    client_max_body_size 50M;

    location / {
        proxy_pass http://127.0.0.1:8090;
        proxy_http_version 1.1;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header Connection '';
        proxy_buffering off;          # realtime events arrive at once
        proxy_read_timeout 360s;      # and the connection stays open
    }
}
```

To keep the admin UI off the internet, refuse `/_/` in the proxy and open it through an SSH tunnel: `ssh -L 8090:127.0.0.1:8090 user@server`.

## The settings, as a migration

```js file=sb_migrations/1766500300_server_settings.js
migrate((app) => {
  const settings = app.settings()
  settings.meta.appName = "Notes"
  settings.meta.appURL = "https://notes.example.com"     // the links in emails
  settings.trustedProxy.headers = ["X-Real-IP"]          // the visitor's address, for limits and logs; only behind a proxy that sets it
  settings.rateLimits.enabled = true                     // with the default rules: sign-in, creates and the whole API
  settings.batch.enabled = false                         // unless the app uses pb.createBatch()
  settings.logs.maxDays = 7
  settings.backups.cron = "0 2 * * *"                    // every night at 2:00 UTC
  settings.backups.cronMaxKeep = 7
  app.save(settings)
})
```

Passwords and keys (SMTP, S3, OAuth2) never go into a migration: type them into the admin UI, or read them with `$os.getenv(...)`. To store the settings encrypted, put 32 random characters into an environment variable of the service and start with `--encryptionEnv=NAME`. Without that key neither the server nor a restored backup can read them.

## Backups

- A backup is a zip of the whole data folder: made by the schedule above, in the admin UI, or with `pb.backups.create("name.zip")` as a superuser. They are in `sb_data/backups`, so copy them to another machine, or keep them on S3 (Settings, Backups).
- Restoring replaces the data, in the running program, on every system.
- Never copy `data.db` of a running server by itself: recent changes are in the files beside it.

## Updating

1. Read the notes of every release in between.
2. Make a backup, and try the new version on a copy of the data.
3. Stop the service, replace the program, start it, and look at the log and `GET /api/health`.

## A PocketBase app

- Its frontend works as it is: change the address given to `new PocketBase(...)`.
- Its hooks and migrations load as they are: `./smrutibase serve --hooksDir=pb_hooks --migrationsDir=pb_migrations`. They must be written for PocketBase 0.23 or newer.
- Its data folder (`pb_data`) can't be opened. Collections can be exported in one admin UI and imported in the other; records have to be copied through the API, and users have to set a new password.
