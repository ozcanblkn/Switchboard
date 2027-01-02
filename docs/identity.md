# Users, single sign-on, directory sign-in and the audit trail

Switchboard has to answer two questions an auditor will ask about any system that carries patient data: who can get in, and who did what. This page covers the parts that answer them:

- **Users** managed by the server, with roles, in the console and the API.
- **Single sign-on** through an OpenID Connect provider such as Microsoft Entra ID or Keycloak.
- **Directory sign-in** against LDAP or Active Directory, with groups mapped to roles.
- **The audit trail**, an append-only record of sign-ins, content views and changes.

## Users

### Two kinds of accounts

| | Configuration users | Stored users |
|---|---|---|
| Where | `Switchboard:Users` in `appsettings.json` or the environment | `data/users.json` |
| Managed with | Your configuration management | The console (**Users**) or `/api/users` |
| Can be changed in the console | No, they are shown for reference | Yes: role, password, disable, delete |
| Purpose | Bootstrap and break-glass accounts that exist even if `users.json` is lost | Everyone else |

Passwords of both kinds are PBKDF2-SHA256 hashes (210,000 iterations, a salt per password). `users.json` is written to a temporary file and moved over the old one, so a crash never leaves half a user list. Back it up with `messages.db` and `audit.db`.

When there are no users anywhere, the first start creates a stored `admin`. Its password is `Switchboard:InitialAdminPassword` when that is set (12 characters or more; `Switchboard__InitialAdminPassword` as an environment variable, `SWITCHBOARD_ADMIN_PASSWORD` in the Compose file). Otherwise it is random, printed in the log and written to `data/initial-admin-password.txt`, and the sign-in page tells visitors where to look (never the password itself) while that file exists. Sign in and change the password under **Your account**, or create your own admin and delete `admin`: either removes the file. Installs from before stored users kept their generated admin in `data/initial-admin.json`; it keeps working as a configuration user.

### Roles

| Role | Can |
|---|---|
| viewer | Read the dashboard, messages, events, alerts, templates and lookups |
| operator | Also start, stop and pause channels, send and reprocess messages, retry queues, reset statistics, run the test bench |
| admin | Also edit channels, templates, lookups and alert rules, clear queues, remove messages, import and export configuration, manage users and read the audit trail |

### Rules

- Usernames are 1 to 64 letters, digits, dots, dashes, underscores or `@`, unique regardless of case across both kinds of accounts.
- Passwords have at least 12 characters.
- There is always at least one enabled admin. Demoting, disabling or deleting the last one is refused with `409 Conflict`. Configuration admins count, because they cannot be disabled.
- The session cookie is checked against the user list on every request. Disabling or deleting a user, or resetting their password, signs them out at once. A role change applies to their next request. For a configuration user, changing the password hash in the configuration (and restarting) ends the sessions signed in with the old password.
- Changing your own password, under **Your account** or by resetting it as an admin, ends your other sessions and keeps the current one. Password changes count against the same per-address limit as sign-in (10 a minute), so they cannot be used to guess a password.
- A change that cannot be written to `users.json` (a read-only folder, a file held open by another program) is refused with `503` and leaves the user list as it was.

### API

All under `/api/users` need the admin role.

| Request | Does |
|---|---|
| `GET /api/users` | Lists users: `username`, `role`, `disabled`, `managed` (stored in `users.json`), `createdAt`, `updatedAt` |
| `POST /api/users` `{ "username", "password", "role" }` | Creates a stored user |
| `PUT /api/users/{name}/role` `{ "role" }` | Changes the role |
| `POST /api/users/{name}/password` `{ "password" }` | Resets the password |
| `POST /api/users/{name}/disable`, `/enable` | Disables or enables the account |
| `DELETE /api/users/{name}` | Deletes it |
| `POST /api/auth/password` `{ "currentPassword", "newPassword" }` | Changes your own password (stored users only) |

Broken rules answer with a problem response and a sentence saying what to do, for example `409` with "Switchboard needs at least one enabled admin. Make another user an admin first."

## Single sign-on with OpenID Connect

With `Switchboard:Oidc:Enabled`, the sign-in page shows **Sign in with _DisplayName_**. Switchboard uses the authorization code flow with PKCE, reads the provider's discovery document from the authority, and maps a claim in the ID token to a Switchboard role. After sign-in the session cookie carries the user name and the mapped role, exactly like a password sign-in.

```jsonc
{
  "Switchboard": {
    "Oidc": {
      "Enabled": true,
      "DisplayName": "NORTH ID",
      "Authority": "https://login.microsoftonline.com/<tenant-id>/v2.0",
      "ClientId": "<application-id>",
      "ClientSecret": "${env:SWITCHBOARD_OIDC_SECRET}",
      "RoleClaim": "roles",
      "RoleMappings": {
        "Switchboard.Admins": "admin",
        "Switchboard.Operators": "operator",
        "Switchboard.Viewers": "viewer"
      },
      "DefaultRole": "none"
    },
    "LocalLogin": true
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Turns single sign-on on |
| `DisplayName` | `single sign-on` | Shown on the button and in the audit trail |
| `Authority` | | The issuer URL. `/.well-known/openid-configuration` is read from it |
| `ClientId`, `ClientSecret` | | The client registered at the provider. The secret can be plain text, `${env:NAME}`, or set directly as the environment variable `Switchboard__Oidc__ClientSecret` |
| `Scopes` | `openid`, `profile`, `email` | Requested scopes; `openid` is always added |
| `RoleClaim` | `roles` | The claim whose values are looked up in `RoleMappings`. A dotted name such as `realm_access.roles` reads into a JSON claim when no claim has that exact name |
| `RoleMappings` | | Claim value to role. Matching ignores case. When several values match, the highest role wins |
| `DefaultRole` | none | Role for accounts with no matching value. Empty or `none` refuses them |
| `NameClaim` | `preferred_username` | The user name shown in the console and the audit trail. Falls back to `email`, `upn`, `name`, then `sub` |
| `CallbackPath` | `/signin-oidc` | The redirect URI path to register at the provider |
| `RequireHttpsMetadata` | `true` | Turn off only for a test provider on plain HTTP |
| `Switchboard:LocalLogin` | `true` | `false` hides the password form and refuses password sign-in. It takes effect only while single sign-on is enabled, so a mistake cannot lock everyone out. API keys keep working |

Accounts the mapping refuses see "Your account has no Switchboard role" on the sign-in page, and the attempt is recorded in the audit trail with their user name.

Things to know:

- Serve Switchboard over HTTPS. The provider only redirects back to a registered URI, and the sign-in correlation cookies are marked `Secure`. Browsers accept those on `http://localhost` and `http://127.0.0.1` for testing. Behind a reverse proxy that terminates TLS, set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` so the redirect URI uses the external scheme.
- Single sign-on users are not stored. The role is decided at sign-in and kept for at most eight hours from then, however busy the session is; after that the user signs in again and the provider's current roles apply. So removing a role at the provider takes effect within eight hours. To end every single sign-on session at once, turn off `Oidc:Enabled` and restart.
- Signing out ends the Switchboard session, not the session at the provider.
- The last-admin rule counts users Switchboard stores and configures. Keep one password admin (a configuration user works well) as a break-glass account.

### Microsoft Entra ID

1. In the Entra admin center, open **App registrations**, **New registration**. Name it Switchboard and add a **Web** redirect URI: `https://switchboard.north.example/signin-oidc`.
2. Under **Certificates & secrets**, create a client secret. Put it in the environment of the service (`SWITCHBOARD_OIDC_SECRET`), not in a file.
3. Under **App roles**, create roles with the values `Switchboard.Admins`, `Switchboard.Operators` and `Switchboard.Viewers` (allowed member types: users and groups).
4. In **Enterprise applications**, open Switchboard, **Users and groups**, and assign people or groups to the roles. Assigned app roles arrive in the ID token's `roles` claim.
5. Configure Switchboard as in the example above: `Authority` is `https://login.microsoftonline.com/<tenant-id>/v2.0`, `ClientId` is the application (client) ID.

To use security groups instead of app roles, add a groups claim under **Token configuration**, set `RoleClaim` to `groups` and map group object IDs in `RoleMappings`.

### Keycloak

1. In your realm (for example `north`), create a client `switchboard` with **Client authentication** on and the **Standard flow** enabled. Set **Valid redirect URIs** to `https://switchboard.north.example/signin-oidc`, and copy the secret from the **Credentials** tab.
2. Create realm roles `switchboard-admin`, `switchboard-operator` and `switchboard-viewer`, and assign them to users or groups.
3. Keycloak puts realm roles in the access token, not the ID token. Open the client's dedicated scope (**Client scopes**, `switchboard-dedicated`), **Add mapper**, **By configuration**, **User Realm Role**: token claim name `roles`, multivalued on, **Add to ID token** on.
4. Configure Switchboard:

```jsonc
"Oidc": {
  "Enabled": true,
  "DisplayName": "NORTH ID",
  "Authority": "https://id.north.example/realms/north",
  "ClientId": "switchboard",
  "ClientSecret": "${env:SWITCHBOARD_OIDC_SECRET}",
  "RoleClaim": "roles",
  "RoleMappings": {
    "switchboard-admin": "admin",
    "switchboard-operator": "operator",
    "switchboard-viewer": "viewer"
  }
}
```

If you map client roles into the ID token without a flat claim, `RoleClaim` can point into the JSON: `resource_access.switchboard.roles`. This setup was tested end to end against Keycloak 26.0.

## LDAP and Active Directory

With `Switchboard:Ldap:Enabled`, the password form on the sign-in page also accepts directory accounts ("Use your _DisplayName_ account"). Switchboard checks the password with an LDAP bind and maps the user's groups to a role, like the OpenID Connect mapping. It works with Active Directory, OpenLDAP, 389 Directory Server and other LDAP v3 directories.

There are two ways to find the account:

- **Direct bind.** `UserDnTemplate` turns the user name into the name to bind as: a DN (`uid={0},ou=people,dc=north,dc=example`), an Active Directory user principal name (`{0}@north.example`) or a down-level name (`NORTH\{0}`). No service account is needed. With a DN template the user's own entry is then read for its groups.
- **Search, then bind.** A service account (`BindDn`, `BindPassword`; empty searches anonymously) finds the user under `SearchBase` with `UserFilter`, and Switchboard binds as the entry found with the user's password. Use it when users sign in with an attribute that is not in their DN (`sAMAccountName`, `mail`), when the DN depends on the department, or to read groups the user cannot read.

```jsonc
"Ldap": {
  "Enabled": true,
  "DisplayName": "NORTH directory",
  "Host": "dc1.north.example",
  "Security": "Ldaps",
  "SearchBase": "OU=Staff,DC=north,DC=example",
  "UserFilter": "(&(objectCategory=person)(objectClass=user)(sAMAccountName={0}))",
  "BindDn": "CN=svc-switchboard,OU=Service Accounts,DC=north,DC=example",
  "BindPassword": "${env:SWITCHBOARD_LDAP_PASSWORD}",
  "NameAttribute": "sAMAccountName",
  "RoleMappings": {
    "Switchboard Admins": "admin",
    "CN=Interface Analysts,OU=Groups,DC=north,DC=example": "operator",
    "Switchboard Viewers": "viewer"
  },
  "DefaultRole": "none"
}
```

An OpenLDAP directory with direct bind:

```jsonc
"Ldap": {
  "Enabled": true,
  "Host": "ldap.north.example",
  "Security": "StartTls",
  "UserDnTemplate": "uid={0},ou=people,dc=north,dc=example",
  "GroupSearchBase": "ou=groups,dc=north,dc=example",
  "GroupFilter": "(&(objectClass=groupOfNames)(member={dn}))",
  "RoleMappings": { "switchboard-admins": "admin", "switchboard-operators": "operator" },
  "DefaultRole": "viewer"
}
```

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Turns LDAP sign-in on |
| `DisplayName` | `directory` | Shown on the sign-in page and in the audit trail (`NORTH directory (LDAP)`) |
| `Host`, `Port` | , 389 or 636 | The directory server. `Port` 0 uses 389, or 636 with `Ldaps` |
| `Security` | `StartTls` | `Ldaps` (TLS from the first byte), `StartTls` (port 389, upgraded before anything is sent) or `None` (passwords in clear text: a test directory only) |
| `UserDnTemplate` | | Direct bind, with `{0}` for the user name. In a DN the name is escaped, so `x,ou=admins` cannot change the DN |
| `SearchBase` | | Search then bind: where to look for users (whole subtree) |
| `UserFilter` | `(&(objectClass=person)(uid={0}))` | The search, with `{0}` for the user name, escaped so `*` and `)` match only themselves. It must match exactly one entry |
| `BindDn`, `BindPassword` | anonymous | The service account. The password can be plain text, `${env:NAME}`, or the environment variable `Switchboard__Ldap__BindPassword` |
| `GroupAttribute` | `memberOf` | Attribute of the user entry that lists its groups (Active Directory; OpenLDAP with the memberof overlay) |
| `GroupSearchBase`, `GroupFilter` | , `(member={dn})` | Also search for groups, for directories without a member-of attribute. `{dn}` is the user's DN and `{0}` the user name, both escaped. In search mode the service account runs it |
| `NameAttribute` | what the user typed | Attribute used as the user name in the console and the audit trail, such as `sAMAccountName` or `uid` |
| `RoleMappings` | | Group DN, or group name (the first value of the DN, usually the CN), to role. Matching ignores case. When several groups match, the highest role wins |
| `DefaultRole` | none | Role for accounts in no mapped group. Empty or `none` refuses them |
| `TimeoutSeconds` | 10 | For the connection and each operation |

Things to know:

- **Passwords are never sent in clear text by default.** Use `Ldaps` or `StartTls`. The server certificate is checked by the operating system: on Windows against the machine's trusted roots, on Linux by OpenLDAP's libldap against the CA bundle in `/etc/ldap/ldap.conf` (`TLS_CACERT`) or the `LDAPTLS_CACERT` environment variable. For an internal CA in the container, mount its certificate and set `LDAPTLS_CACERT=/certs/north-ca.pem`. There is no "trust any certificate" setting, and no pinning.
- **Linux needs libldap.** The Docker image installs `libldap2`. On a plain Linux host install OpenLDAP's client library (`libldap2` on Ubuntu 24.04 and Debian 13, `libldap-2.5-0` on Debian 12, `openldap` on RHEL); without it sign-in answers 503 and the log says the library is missing.
- **Nested groups in Active Directory.** `memberOf` lists direct groups only. To count groups inside groups, set `GroupSearchBase` to the groups OU and `GroupFilter` to `(member:1.2.840.113556.1.4.1941:={dn})`, with search-then-bind so the service account runs it.
- **Direct bind with a user principal name** (`{0}@north.example`) does not know the user's DN, so it reads no groups and the `DefaultRole` decides. Use search-then-bind to map groups in Active Directory.
- **Local accounts come first.** The form tries the name as a local account, then in the directory. A name that exists as a local or configuration user is never looked up in the directory, so a directory entry called `admin` cannot become the local admin. Password changes for directory accounts happen in the directory.
- **Empty passwords are refused** before anything is sent: many directories treat a bind with an empty password as anonymous and report success.
- **Sessions.** Like single sign-on, directory users are not stored. The role is decided at sign-in and kept for at most eight hours; after that the user signs in again and current group membership applies. To end every directory session at once, turn off `Ldap:Enabled` and restart.
- **Role mappings in the environment.** Keys in environment variables cannot hold `=` or `,`, so map by group name there (`Switchboard__Ldap__RoleMappings__Switchboard Admins=admin` works in most service managers) or keep DN mappings in `appsettings.json`.
- **Failures.** A wrong password or an unknown user answers 401 "Wrong username or password". An account in no mapped group answers 403 "Your account has no Switchboard role". An unreachable directory, a TLS failure or a refused service account answers 503 and is logged with the reason; local accounts still sign in. Every refusal is in the audit trail as `auth.sign-in-failed`, and the sign-in rate limit counts directory attempts too.
- `Switchboard:LocalLogin: false` refuses local passwords while LDAP or OpenID Connect is enabled; the form stays for directory accounts.

## The audit trail

### What is recorded

| Group | Actions |
|---|---|
| Sign-in | `auth.sign-in` (with the method: password or the provider), `auth.sign-in-failed` (with the user name that was typed or sent by the provider), `auth.sign-out`, `auth.password-change` |
| Users | `user.create` (with the role), `user.role` (from and to), `user.password-reset`, `user.disable`, `user.enable`, `user.delete` |
| Messages | `message.view` (opening a message's content), `message.send`, `message.reprocess` (with the chosen destinations and whether it overwrote the original), `message.bulk-reprocess`, `message.export` and `message.bulk-remove` (with the filter used), `message.remove` |
| Channels | `channel.create`, `channel.update`, `channel.delete`, `channel.clone` (with the new id), `channel.export`, `channel.start`, `channel.stop`, `channel.pause`, `channel.clear-queue`, `channel.reset-statistics` (with the destination when only one was reset), `channel.reset-all-statistics` |
| Configuration | `template.update`, `lookup.update`, `alerts.update`, `config.export`, `config.import` (with the channel ids, the templates and lookups it wrote, whether it replaced the alert rules, and whether existing channels were replaced) |
| Audit trail | `audit.export`, `audit.prune` |

Each entry has the time, the user (an API key shows as `api:name`), the role, the action, the target (a channel id, a message id, `channel/destination` or a user name), a detail and the client address. Only requests that succeed are recorded, apart from failed sign-ins. Message content itself is never copied into the trail.

### Storage and retention

Entries live in their own SQLite file, `data/audit.db`, separate from the message store, so the trail can be archived, copied to a log collector or kept longer than messages on its own terms. A trigger refuses any update to an entry. The only delete is pruning: entries older than `Switchboard:AuditRetentionDays` (default 365, `0` keeps everything) are removed at startup and on every `PruneIntervalMinutes`, and each prune is itself recorded as `audit.prune`.

The trail holds personal data (user names and IP addresses). Under GDPR and KVKK that is justified by accountability for access to health data, and the retention setting is how you keep it no longer than your policy allows.

### Reading it

The **Audit** page (admins only) filters by user, action or action group, target and time range, pages back through older entries and downloads the current filter as CSV.

| Request | Does |
|---|---|
| `GET /api/audit?user=&action=&target=&from=&to=&limit=&before=` | Newest first. `action=channel` matches every `channel.*` action. `from` and `to` are ISO 8601 times. Pass the response's `nextBefore` as `before` for the next page |
| `GET /api/audit/export?...` | The same filters as CSV (UTF-8 with a byte order mark, up to 100,000 rows). Values that a spreadsheet would run as a formula are prefixed with `'` |
| `GET /api/audit/actions` | Every action name |

### Where the code is

`AuditMiddleware` in `src/Switchboard.Server/Audit/AuditTrail.cs` holds one table of the audited routes, so what is audited can be reviewed in one place. Sign-in, sign-out and user management record their entries where they happen, because only those endpoints know the outcome (which user failed, which role was granted).
