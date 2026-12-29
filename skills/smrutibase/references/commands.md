# Commands and flags

`./smrutibase <command> --help` prints the same. The test of this skill compares this page with the program.

## Commands

| Command | What it does |
|---|---|
| `./smrutibase serve` | Applies new migrations, then starts the server, by default on `127.0.0.1:8090` |
| `./smrutibase serve example.com` | The same at `https://example.com`, on ports 80 and 443, with a certificate that renews itself ([deploy.md](deploy.md)) |
| `./smrutibase superuser create EMAIL PASSWORD` | Adds a superuser |
| `./smrutibase superuser upsert EMAIL PASSWORD` | Adds it, or changes the password when it exists: good for scripts |
| `./smrutibase superuser update EMAIL PASSWORD` | Changes a password |
| `./smrutibase superuser delete EMAIL` | Removes a superuser |
| `./smrutibase superuser otp EMAIL` | Prints a one-time password for a superuser, when they are switched on for `_superusers` |
| `./smrutibase superuser ips [IP ...]` | The only addresses superusers may come from; with none, any address |
| `./smrutibase migrate up` | Applies the new migrations without starting the server |
| `./smrutibase migrate down 1` | Takes back the last one (it asks first) |
| `./smrutibase migrate create add_tags` | Writes an empty migration file (it asks first) |
| `./smrutibase migrate collections` | Writes all collections as they are now into one migration (it asks first) |
| `./smrutibase migrate history-sync` | Forgets the migrations whose files are gone |
| `./smrutibase update` | Replaces the program with the newest release, after a backup of the data; `--backup=false` makes none ([deploy.md](deploy.md)). Since 0.2.4 |

## Flags of `serve`

| Flag | Meaning |
|---|---|
| `--http=127.0.0.1:8090` | The address to listen on. `0.0.0.0:8090` opens it to the network. With a domain: where visitors are sent to https, default `0.0.0.0:80` |
| `--origins=https://app.example.com` | The frontends that may call it from another address (CORS). Default: all |
| `--https=0.0.0.0:443` | With a domain: the address for https. That is its default |

## Flags of every command

| Flag | Default | Meaning |
|---|---|---|
| `--dir` | `sb_data` beside the program | The database and the uploaded files. Give the same one to every command |
| `--migrationsDir` | `sb_migrations` beside the data folder | Migration files |
| `--hooksDir` | `sb_hooks` beside the data folder | JavaScript hooks |
| `--publicDir` | `sb_public` beside the program | Static files served at `/` |
| `--indexFallback` | true | Unknown paths give `index.html`, for frontends with their own router |
| `--automigrate` | true | Writes a migration for each collection change made in the admin UI. Turn it off on a server |
| `--hooksWatch` | true | Restarts when a hooks file changes. No effect on Windows. Turn it off on a server |
| `--hooksPool` | 15 | JavaScript engines kept ready |
| `--queryTimeout` | 30 | Seconds a SELECT may take |
| `--encryptionEnv` | none | The name of the environment variable whose 32 characters encrypt the stored settings |
| `--dev` | false | Prints SQL statements, logs and emails to the console |
| `--help`, `--version` | | |
