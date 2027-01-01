# Public demo mode

Demo mode turns an instance into a public, read-only showcase: anyone can open the console without an account, look at channels, messages, alerts and events, and change nothing. It is meant for a portfolio or evaluation instance running the sample configuration with synthetic data. `deploy/demo` has a ready-made Docker Compose setup with HTTPS; see [its README](../deploy/demo/README.md).

## Configuration

```json
{
  "Switchboard": {
    "Demo": {
      "Enabled": true,
      "Banner": "Public demo with synthetic data. Changes are disabled.",
      "ResetHours": 24,
      "ReadsPerMinute": 300,
      "ExportsPerMinute": 6,
      "MaxPageSize": 100,
      "MaxExportMessages": 500
    }
  }
}
```

As environment variables: `Switchboard__Demo__Enabled=true`, `Switchboard__Demo__ResetHours=6` and so on. Everything except `Enabled` has the default shown.

| Setting | Effect |
|---|---|
| `Enabled` | Turns demo mode on. Off by default; nothing below applies while it is off. |
| `Banner` | Text shown at the top of every console page for visitors. |
| `ResetHours` | Messages and events older than this are deleted, whatever each channel's `retainDays` says. |
| `ReadsPerMinute` | API requests per minute for one visitor address. |
| `ExportsPerMinute` | Message downloads per minute for one visitor address. |
| `MaxPageSize` | Largest page of search results a visitor gets, whatever `limit` asks for (normally 500). |
| `MaxExportMessages` | Most messages one download returns to a visitor (normally 10,000). |

## Visitors

Every request without a session cookie or API key is signed in as `demo` with the viewer role. The console shows the banner, labels the user as a demo visitor and offers an administrator sign-in link instead of sign out.

Viewers could never change anything, and demo mode relies on that rather than adding a second permission system: every endpoint that writes requires the operator or administrator policy. A test enumerates every route that accepts POST, PUT, DELETE or PATCH from the endpoint data source, checks its authorization metadata and calls it as the visitor, expecting 403. The only write verbs open to viewers change nothing on the server: sign-in, sign-out and channel validation. Changing your own password is open to every signed-in user and refuses the visitor itself. A new endpoint without a policy fails that test.

In addition, demo mode:

- closes inbound HTTP sources (`/in/...`) with 403. They are anonymous by design and would otherwise let visitors put messages into the store;
- keeps the configuration export (`/api/config/export`) admin-only, as it always is. It contains every template and lookup table in one file;
- hides the save and test bench controls from read-only users, along with the other write controls the console already hid by role;
- leaves the visitor's reads (message views and downloads) out of the audit trail. Visitors only see masked, synthetic data, and recording every anonymous page view would grow `audit.db` without bound. Administrators' actions on the instance are recorded as usual.

## Administrators on a demo instance

Open `/#/login` and sign in with a configured account. A valid session cookie takes precedence over the visitor, so the administrator keeps their own name and role, is not rate limited and sees secrets. Signing out returns the browser to the visitor. API keys work as usual.

With the configuration mounted read-only, as `deploy/demo` does, saving channels, templates, lookups or alert rules from the console fails. Change the files and redeploy instead; the instance is meant to show a fixed configuration.

## Secrets

Channel definitions and alert rules can hold credentials, so they are redacted for everyone who is not an administrator, whether demo mode is on or not. This applies to:

- `GET /api/channels/{id}` (the definition shown in the console),
- `GET /api/channels/{id}/export` (the channel download),
- `GET /api/alerts` (the rules and the `alerts.json` text).

Redaction works on the JSON and replaces values with `[redacted]`:

- properties whose names end in `password`, `pwd`, `passphrase`, `secret`, `apiKey`, `token`, `accessKey`, `privateKey` or `credentials` (compared without case or separators), and the `Authorization`, `Proxy-Authorization` and `Cookie` headers, wherever they appear, along with everything nested inside such a property;
- the password in connection strings (`Password=`, `Pwd=`, quoted values included);
- credentials in URLs (`https://user:password@host`) and query parameters with secret names (`?token=...`);
- everything after the host in alert webhook URLs (`https://hooks.north.example/[redacted]`), because webhook services often put the token in the path.

A value that only references an environment variable, such as `${env:SMTP_PASSWORD}` or `Bearer ${env:FHIR_TOKEN}`, is kept: it says where the secret lives, not what it is. HTTP destination endpoints in channel status and in logs no longer include URL credentials either.

Redaction cannot recognise a secret written into a script or a code template. Keep secrets in environment variables, which is the recommended practice anyway.

## Rate limits and caps

Visitor requests are limited per client address: a token bucket of `ReadsPerMinute` tokens (the whole allowance is available as a burst, refilled every five seconds), and a separate window of `ExportsPerMinute` for message downloads, which walk the store and stream every matching message. A rejected request gets 429 with a `Retry-After` header. IPv6 clients are grouped by their /64 network, since one client usually owns the whole range. Sign-in keeps its own limit of 10 attempts per minute and address; health probes and static files are not limited.

Behind a reverse proxy the server sees the proxy's address, so it must take the client address from `X-Forwarded-For`. Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED=true` and make sure only the proxy can reach the server, as `deploy/demo` does; otherwise every visitor shares one bucket, or clients can pick their own address.

## Data reset

In demo mode the pruner deletes every channel's messages older than `ResetHours`, regardless of `retainDays`, and engine events of the same age. It runs every 10 minutes, or more often if `PruneIntervalMinutes` is lower, so data outlives `ResetHours` by at most that interval. As everywhere, messages still waiting in a destination queue are kept until they are sent or the queue is cleared.

SQLite reuses the space of deleted rows, so the database file levels off at roughly the size of `ResetHours` of traffic instead of growing. The configuration is not reset: mount it read-only so it cannot change.
