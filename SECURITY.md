# Security policy

## Reporting a vulnerability

Please report security issues privately through [GitHub security advisories](https://github.com/ozcanblkn/Switchboard/security/advisories/new). Do not open a public issue.

Include what you found, how to reproduce it, and the version or commit. I aim to acknowledge reports within a few days and to publish a fix and an advisory once one is available.

## Supported versions

Only the latest minor release receives security fixes.

## Deployment guidance

Switchboard moves patient data. When you deploy it:

- Put the console and API behind TLS (a reverse proxy or the Kestrel HTTPS endpoint). MLLP has no encryption of its own; keep it on trusted networks or tunnel it.
- Change the generated admin password after the first start (that also deletes `data/initial-admin-password.txt`), or set `Switchboard:Users` or `Switchboard:InitialAdminPassword` before it. Prefer single sign-on for staff accounts, and keep one configured admin as a break-glass account.
- Keep `data/audit.db` for as long as your accountability rules require (`Switchboard:AuditRetentionDays`), and copy it off the server if the trail must survive the server.
- Give API keys the lowest role that works, and at least 32 random characters.
- Use `${env:NAME}` for credentials in channel files; never commit them.
- Set `storage.storeContent: false` on feeds whose content you must not retain, and keep `retainDays` as short as your audit needs allow.
- Encrypt the disk that holds `data/`.
