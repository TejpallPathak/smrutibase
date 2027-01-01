# Putting it on a server

SmrutiBase is not production ready yet. For a demo, a test or a small tool whose loss would not hurt, this is how to run it.

## The plan

1. HTTPS, in one of two ways:
   - **More than one app or site on the server, now or later:** the program listens on `127.0.0.1` only, behind nginx or Caddy, which has the certificate. This is the usual way.
   - **Only this app:** the program does it itself, see [HTTPS without a proxy](#https-without-a-proxy).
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
    large_client_header_buffers 4 64k;   # long filters: nginx refuses addresses over 8 KB otherwise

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

## HTTPS without a proxy

`./smrutibase serve notes.example.com` serves the app at `https://notes.example.com`. The certificate comes from Let's Encrypt when the server starts, and it renews itself. Whoever comes with `http://` is sent to `https://`, and `www.notes.example.com` to the name without `www.`.

It needs:
- a DNS entry that leads the domain to this server, before the start;
- ports 80 and 443, open in the firewall and used by nothing else. nginx, Apache or Caddy on the same server have them already: then use the proxy;
- on Linux, the system's OpenSSL 3 (`libssl.so.3`; Ubuntu 22.04, Debian 12, RHEL 9 or newer) and the right to use ports under 1024.

In the service above, change the start line and add the right:

```ini
ExecStart=/opt/notes/smrutibase serve notes.example.com --automigrate=false --hooksWatch=false
AmbientCapabilities=CAP_NET_BIND_SERVICE
CapabilityBoundingSet=CAP_NET_BIND_SERVICE
```

Leave `trustedProxy` out of the settings below: there is no proxy, and visitors could write that header themselves.

When it doesn't work, the program's output says what the certificate authority saw and when the next try comes: after 1, 5, 30, then every 60 minutes. The app runs meanwhile, but browsers can't open it. Correct the DNS entry or the firewall and restart it.

- **Try it out first** when you are not sure: Let's Encrypt limits how often it checks a name, and has a practice server without these limits. Start with `SB_ACME_DIRECTORY=https://acme-staging-v02.api.letsencrypt.org/directory` in the environment. Browsers don't trust its certificates. Take the variable away again, and a real certificate is made.
- `SB_ACME_DIRECTORY` also takes another certificate authority that speaks ACME, such as a company's own.
- Certificates of your own, wildcards (`*.example.com`) and DNS checks need a proxy.
- The keys and certificates are in `sb_data/.autocert_cache`. Backups leave them out: a restored server simply gets new ones.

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
- It holds the data of the moment it began. The app can go on reading and writing meanwhile, and files that are deleted meanwhile are still in it.
- A link to a folder inside `sb_data` (for example `storage` on another disk) makes every backup fail: a zip can't hold it. Move the whole `sb_data` instead (`--dir`), or keep files on S3.
- Restoring replaces the data, in the running program, on every system. Migrations that are newer than the backup run right after it. A damaged backup is refused, and the server goes on with the data it has.
- Never copy `data.db` of a running server by itself: recent changes are in the files beside it.

## Updating

1. Read the notes of every release in between, and try the new version on a copy of the data.
2. Replace the program: `./smrutibase update` (0.2.4 or newer), as the user who owns the program, with the same `--dir` as the server. It downloads the newest release for this system, compares it with the release's `checksums.txt`, starts it once to see that it runs here, makes the backup `@update_v<version>.zip`, and puts it in the old one's place. When one of these steps fails, nothing has changed.
3. Restart the service: the running server keeps the old version until then. Look at the log and `GET /api/health`.

Before 0.2.4, make a backup, stop the service, and replace the program by hand with the one from the Releases page.

- **To go back:** stop the service, put the old program from the Releases page in its place, start it, and restore the backup when the data has to go back too.
- The command asks `api.github.com` and downloads from `github.com`. On Linux it needs OpenSSL 3. `SB_UPDATE_URL` names a mirror with the same answers.
- With automatic HTTPS and without root on Linux, give the new program its right to the ports again: `sudo setcap cap_net_bind_service=+ep ./smrutibase`.
- In a container, build a new image instead.

**From 0.2.5 or older:** nothing has to be changed in the data. In hooks, `err.status = 409`, `err.message = "..."` and `err.data.title = { code, message }` on an API error were ignored: now they are what the client gets, so look for hooks that set one of them. Where an auth collection maps the provider's user name to a field, a sign-up with Google, Apple, Microsoft and eight other providers fills it from the person's name (`johndoe`). An auth collection can't get a new field named `tokenKeyChanged`. If a hook of yours changes the `indexes` of an auth collection while it is stored, look at its list of indexes in the admin UI: it shows what is there now. A C# server built on the library: publish it again with the new package, never swap only `SmrutiBase.Core.dll`, because one field of the C# API became a property (`OAuth2Provider.Extra`; your code stays as it is).

**From 0.2.4 or older:** nothing has to be changed in the data. When two collections were changed at the same moment, the server could go on with an older version of one of them, its rules too, until the next change or restart. The stored collections are right, and in force after the update. A client now waits for the code after `e.next()` in a request hook: move slow work there into a cron job. A rule that compares a whole `json` field of the body compares it with its JSON text (`@request.body.data = "\"text\""`), or use a path into it (`@request.body.data.kind = "text"`). An API error that a hook of a collection or of the settings throws is a 400 with its reason, and `header.values("x")` is `null` without such a header.

**From 0.2.3 or older:** nothing has to be changed. On Windows, a backup could fail with "Failed to create backup." when files were deleted at the same time: if a scheduled one is missing, that can be why. In hooks, `localeCompare` sorts by letters as PocketBase does (`"a"` before `"B"`), dates keep the time zone they were made with, and a value that isn't JSON (`NaN`, an object inside itself) in a record's data is an error. A text with a control character such as `\u0000` is refused in a `json` field; tabs and line breaks are fine. `superuser update` with an empty password is refused. If a script or an agent changed collections quickly with `--automigrate` on, the migrations can lack changes made within the same second: compare them with the collections, or write all of them into one new file with `./smrutibase migrate collections`.

**From 0.2.2 or older:** nothing has to be changed. Batches and long lists work with an `onRecordEnrich` hook, and a `json` field with line breaks no longer breaks realtime events. What is stricter now, as in PocketBase: a password of more than 72 bytes, a `json` text in which one object has a name twice, and a `page` or `perPage` that isn't a number are refused with a 400, and a damaged PNG gets no thumb. If creates with files failed while somebody removed fields of the collection, their files may still be in `sb_data/storage`: they take only space.

**From 0.2.1 or older:** make a new backup after the update. A backup made while record files were deleted or replaced could lack these files, and one of a data folder with a link to a folder lacked what is behind the link. Then look for hooks that sort, cut or add to the rows of `arrayOf(...)` before `e.json(200, rows)`: they sent the rows as they came from the database, and send now what the hook made of them.

**From 0.2.0 or older:** a `json` field that holds a plain number was read as `null`. The stored values are right, and read as numbers after the update; nothing has to be repaired. If your app wrote such a field back after reading `null` from it, that `null` is stored now. A `bool` column in which another program stored a number other than 1 reads as `false`, as in PocketBase.

**From 0.1.0 or 0.1.1:** a migration that assigned a whole object to `mfa`, `otp`, `passwordAuth`, `authAlert`, `rateLimits`, `trustedProxy`, `batch`, `logs` or `smtp` changed nothing there, without an error, and the update doesn't run it again. After the update, look in the admin UI whether these settings are as the migrations say, and set what is missing in a new migration. All known problems of older versions: https://github.com/TejpallPathak/smrutibase/security/advisories

## A PocketBase app

- Its frontend works as it is: change the address given to `new PocketBase(...)`.
- Its hooks and migrations load as they are: `./smrutibase serve --hooksDir=pb_hooks --migrationsDir=pb_migrations`. They must be written for PocketBase 0.23 or newer.
- Its data moves with everything in it (SmrutiBase 0.2.2 or newer): collections, rules, records, files, settings, logs, and the users with their passwords, sign-ins and linked accounts. Two ways:
  - Make a backup in PocketBase, upload it in SmrutiBase's admin UI under Backups, and restore it. Then sign in with PocketBase's superuser: the backup's superusers replace the ones that were there.
  - Stop PocketBase, copy its data folder, and start `./smrutibase serve --dir=<the copy>`. Never run both programs on one folder at the same time.
- It must come from PocketBase 0.23 or newer. Older data is refused and not changed: start a current PocketBase with it once, which converts it.
- If its settings are encrypted (`--encryptionEnv`), give SmrutiBase the same key.
- Files on S3 stay where they are: the settings that come along point to them.
- PocketBase can open the folder again afterwards, so you can go back. Since 0.2.4 it can also open a folder that SmrutiBase made.
- A view that calls SQLite's `soundex()` doesn't work: SmrutiBase's SQLite lacks that function.
