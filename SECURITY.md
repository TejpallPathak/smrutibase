# Security

## Reporting a problem

Please report security problems privately, not in a public issue:

1. Open the repository's [Security page](https://github.com/TejpallPathak/smrutibase/security).
2. Choose **Report a vulnerability**. Only the maintainer sees the report.

Say what an attacker can do, how to reproduce it, and the version (`smrutibase --version`). A small script or a list of requests helps most. Please test only against a server of your own.

SmrutiBase has one maintainer, so an answer can take a few days. Once a fix is released, the problem is described in the release notes and, if you like, with your name.

If the same problem exists in PocketBase, please report it to PocketBase too.

## Supported versions

Only the latest release gets security fixes. The project is at version 0.x and has not been through an independent security audit.

## Running it safely

- Never put plain HTTP on the internet. Let the server listen on `127.0.0.1` only, behind a reverse proxy with HTTPS (nginx, Caddy), or start it with its domain (`serve example.com`), which turns on its own HTTPS.
- With its own HTTPS, `.autocert_cache` in the data folder holds the private keys. On Linux and macOS only the program's user can read them, and backups leave them out. Don't copy that folder anywhere else.
- Behind a proxy, set the trusted proxy header in the settings, so that rate limits and logs see the real client address.
- Superusers can read and change everything, and run SQL. Use a strong password, limit their IP addresses in the settings, or block `/_/` in the proxy.
- `serve --encryptionEnv=<variable>` keeps the stored settings encrypted (they hold the SMTP password and S3 secrets).
- JavaScript hooks run with the server's own rights: they can read files and start programs. Only load hooks you trust.
