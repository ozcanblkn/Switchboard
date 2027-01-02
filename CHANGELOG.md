# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [semantic versioning](https://semver.org/).

## [Unreleased]

### Added

- Destination chains: `waitForPrevious: true` on a destination makes it wait while the destination before it is queued. It is then stored as queued and waiting, and once the earlier destination is sent, filtered or has given up, its filter and transformer run with the earlier replies in `responseMap`. A waiting message heads that destination's FIFO queue, so later messages stay behind it. The message detail shows waiting records; the store schema moves to version 3 (a `waiting` column) in place.
- Attachments (`attachments` on a channel): a regular expression (the `data` group, the first group or the whole match), HL7 OBX-5 data of type ED (media type from OBX-5.2 and 5.3, base64 from OBX-5.4), or a JSON path selecting string values. Matching content moves to an attachment store in `data/attachments`, encrypted like message content when a key is set, and the stored message keeps an `${attachment:id}` token. Destinations put the content back when they send, or leave it out with `reattach: false`. The message detail lists attachments with a download, which masked roles cannot use (403) and which is audited as `message.attachment`. Retention deletes attachments with their message, reprocessing copies them, and `reencrypt` re-encrypts them.
- Configuration map: `config/configuration.json` holds server-wide values, plain or with a description and a secret flag, and may use `${env:NAME}`. Scripts read it with `$cfg('key')`, `configurationMap.get('key')` and as the last place `$('key')` looks; templates with `${cfg:key}`. It is edited on the Templates and lookups page (admins; secret values are shown to admins only, and an edit that leaves `[redacted]` keeps the stored value) and through `GET`/`PUT /api/configuration`, and it travels in the configuration export.
- Global scripts in `config/global/`: deploy and preprocessor run before every channel's own, undeploy and postprocessor after. For a channel replying from its postprocessor, the global postprocessor's return value is the fallback. Edited on the Templates and lookups page and through `/api/global-scripts`, validated before saving, included in the configuration export.
- `processingThreads` on a channel (1 to 64, default 1) processes that many messages from the source at once. Each destination still sends one message at a time, in queue order; messages can reach destinations and finish out of order, which docs/architecture.md explains. Batches take one slot, and messages routed from other channels take none, so routing channels cannot deadlock.
- The channel form has processing threads under General, the attachment handler under Storage and attachments, and per destination "wait for the destination before it" and "put attachments back". Validation checks processing threads, that the first destination does not wait, attachment patterns, paths, media types and data types, and that a channel with an attachment handler stores content.
- The Mirth importer converts the configuration map of a server export into `configuration.json` entries (credential values become `${env:MIRTH_CFG_<KEY>}`), the global scripts (Mirth's default scripts dropped, E4X rewritten) and connector variables that name a configuration key into `${cfg:key}`. It maps Regex and Entire Message attachment handlers, "reattach attachments" turned off and the source's max processing threads. `$cfg` and `configurationMap` are no longer reported as unsupported. The console's import dialog and the save endpoint store the configuration map and global scripts on request, and the command line writes them under `server/`.
- SOAP web service destination (`"type": "soap"`): SOAP 1.1 or 1.2, SOAPAction (header for 1.1, content type parameter for 1.2), a body template where `${message}` and every other placeholder are XML-escaped and `${messageXml}` inserts XML as it is, or a whole envelope; an optional SOAP header template, HTTP headers, HTTP Basic or a WS-Security UsernameToken with a text password, a pinned server certificate, a client certificate from a PKCS#12 file, and the destination timeout. A SOAP Fault fails the send with its fault string (Server and Receiver faults are retried, the others are not); the response, or the content of `responseElement`, is stored and available to `respondFrom` and the response transformer. Carriage returns in the message are written as `&#xD;`, so HL7 segments arrive intact.
- SOAP web service source (`"type": "soap"`) under `/in/<path>`: accepts SOAP 1.1 and 1.2 envelopes, takes the message from a named element (or the first element of the body, as XML), answers in the caller's version with the channel response inside `<{operation}Response><return>`, or with a SOAP Fault when the message fails, the envelope cannot be read or the channel is stopped. Serves a WSDL at `?wsdl`. Puts `soapVersion`, `soapAction` and `operation` in the sourceMap. Documents with a DTD are refused.
- The HTTP source takes its status code (`responseStatusCode`), content type and extra headers (`responseHeaders`) from templates read after processing, so a postprocessor or a step can answer 201 with a Location header, for example.
- HTTP and SOAP sources accept HTTP Basic credentials (`username`, `password`) as well as an API key; both are compared in constant time. HTTP and SOAP sources share the `/in/` paths and validation refuses a path used twice.
- The channel form has the SOAP source and destination and the new HTTP source settings; validation checks that the SOAP body and header are well-formed XML with the placeholders filled in, XML names, header names, status codes, authentication settings and that certificate settings come with an https URL. The channel map draws a route from a SOAP destination to a SOAP source on the same engine.
- The Mirth importer converts the Web Service Listener to a `soap` source that reads Mirth's default service in Mirth's namespace, so existing clients only change the address, and the Web Service Sender to a `soap` destination (envelope, address, SOAP version, SOAPAction, headers, Basic authentication, timeout). It also converts the HTTP Listener's Basic credentials, response status code and response headers. See docs/web-services.md.
- FTP and FTPS source and destination (`"type": "ftp"`): plain FTP, explicit TLS (AUTH TLS) or implicit TLS, passive (EPSV, then PASV) or active mode, certificate checks by the operating system or a pinned SHA-256 fingerprint. They behave like the SFTP connectors: polling with a wildcard pattern and minimum file age, move or delete only after every message is stored, upload under a `.part` name and rename. Uses FluentFTP (MIT), which has no further dependencies.
- Amazon S3 and S3-compatible (MinIO) source and destination (`"type": "s3"`): bucket, prefix read as a folder, region, endpoint override, path-style addressing, keys from the channel (`${env:NAME}` allowed) or from `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and `AWS_SESSION_TOKEN`. The reader deletes each object after reading, or copies it to a `moveTo` prefix first. Requests are signed with AWS Signature Version 4, implemented in Switchboard and checked against the AWS test suite; no AWS SDK.
- docs/connectors.md describes the file, SFTP, FTP and S3 connectors, and how to read and write Windows shares: UNC paths on Windows, mounted shares on Linux. The file connector form says so.
- The channel form has FTP and S3 readers and uploads; validation checks ports, TLS settings, certificate fingerprints, bucket names, regions, endpoints, key pairs and prefixes, and refuses a move-to folder that is the folder being read.
- The Mirth importer converts the File Reader and Writer with the FTP, S3 and SMB schemes: FTP to `ftp` (passwords to environment variables, initial commands flagged), S3 to `s3` (bucket and prefix from the host field, the default credential chain to the environment variables), SMB to `file` with a UNC path.
- Delimited data type (`"dataType": "delimited"`): configurable column and record separators, quote character with doubling as the escape, an optional header row and column names. Paths such as `row[2].name` or `row[2].3` work in filters, steps, metadata and templates; scripts get `msg.get`, `set`, `count`, `columns` and `toJson`. Untouched content is stored and sent exactly as received. See docs/data-types.md.
- X12 data type (`"dataType": "x12"`): delimiters read from the ISA segment, paths such as `NM1[2]-03` and `CLM-05-1`, `X12 837` as the message type and ISA-13 as the control id. A reader and writer, not a validator; untouched content round-trips unchanged.
- Batch splitting on every source (`source.batch`): HL7 batches, JSON arrays (optionally at a path), delimited records with the header repeated, X12 transaction sets inside their ISA/GS envelope, or a JavaScript splitter returning an array of strings. Each part is stored and processed in order as its own message, with a shared `batchId` in its metadata (searchable as `meta.batchId`) and `batchIndex` and `batchSize` in its sourceMap. A payload that cannot be split is stored whole as an error.
- The channel form has the delimited format under General and a Batch section under Source; filter placeholders and step notes follow the channel's data type. The message viewer puts X12 segments on their own lines.
- The Mirth importer maps the DELIMITED and EDI/X12 data types, the delimited serialisation properties, and "process batch" for HL7 v2 and delimited records; JavaScript batch scripts and fixed-width columns are reported for manual work.
- HL7 v2 to FHIR R4 code templates in `samples/config/templates/fhir.js`: Patient (every identifier, name, gender, birth date, address, telecom, deceased), Encounter (status from the trigger event, class, location, period), Observation (numeric values with UCUM units, coded values, reference ranges, interpretation, LOINC codes), DiagnosticReport, and transaction bundles for ADT and ORU messages that update by identifier instead of creating duplicates. The sample FHIR patient index and lab results channels write these bundles. See docs/fhir.md.
- A Compare tab in the message detail: pick any two stages (received, transformed, or what a destination sent) and see the HL7 fields that changed, were added or were removed, with field names; other formats are compared line by line.
- A channel map page that draws every channel and the routes between them, from channel destinations and from MLLP or HTTP destinations aimed at another channel's listener on the same engine, coloured by each route's delivery health.
- `Switchboard:InitialAdminPassword` (`SWITCHBOARD_ADMIN_PASSWORD` in the Compose file) sets the first admin's password on a fresh install instead of generating one.
- The sign-in page tells a first-time user where the generated admin password is, while it is still unchanged. The password file is deleted when that admin changes the password or is removed.
- A light, dark and system theme switch at the bottom of the navigation rail and on the sign-in page. The choice is kept in the browser and applied before the first paint.

### Changed

- The README leads with what Switchboard is; the Mirth Connect licence background and the concept mapping moved to a Coming from Mirth Connect section. A short recorded tour replaces the single screenshot at the top.
- Redesigned console. A navigation rail with icons, and a channel list where each row shows the channel's state, source, received, sent and error counts, the last 24 hours and quick actions. Export, import and the Mirth importer sit in one menu. The chart opens on the last hour when the engine has less than two hours of history. Instrument Sans and JetBrains Mono ship with the server under the SIL Open Font License, so the console still works with no internet access.
- Microsoft.Extensions.Hosting.Systemd, Microsoft.Extensions.Hosting.WindowsServices and Microsoft.AspNetCore.Mvc.Testing 10.0.16, Microsoft.NET.Test.Sdk 17.14.2.
- Dependabot opens one grouped pull request per ecosystem, leaves major versions to manual upgrades, and no longer proposes OpenTelemetry 1.21+ or Microsoft.Bcl 11.x, which need the .NET 11 runtime libraries.

### Fixed

- The HL7 viewer drew a border around every segment, because its class name clashed with the segmented control's.
- A long message list no longer widens the page past the window.

## [0.2.0] - 2027-01-02

### Added

- Mirth Connect channel importer: the `import-mirth` command, `POST /api/import/mirth` (preview) and `/api/import/mirth/save`, and an Import from Mirth dialog on the dashboard. Converts connectors, queues, responses, rule builder rules, mapper and message builder steps and channel scripts, rewrites common E4X to the path API, and reports what needs manual work. See docs/migrating-from-mirth.md.
- OpenTelemetry traces and metrics: a span per message with child spans for each stage and send attempt, trace context carried across channels and HTTP, pipeline counters and histograms, OTLP export, trace links in the console, and a Jaeger, Prometheus and Grafana stack in `deploy/observability`.
- User management: users stored in `data/users.json` next to the read-only configuration users, with a console page and `/api/users` to create, change role, reset password, disable and delete; users change their own password under Your account. The last enabled admin cannot be removed, and sessions of disabled or deleted users, or after a password reset, stop working on the next request.
- OpenID Connect single sign-on (`Switchboard:Oidc`) with claim-to-role mapping, a default role or deny, and an option to turn off password sign-in. Documented for Entra ID and Keycloak.
- Audit trail in `data/audit.db`: sign-ins and failures, sign-outs, message content views, exports and reprocessing with their filters, channel, template, lookup, alert, configuration and user changes. Append-only, pruned after `Switchboard:AuditRetentionDays` (365 by default), filterable on the Audit page and `/api/audit`, downloadable as CSV.
- Encryption at rest of message content with AES-256-GCM (`Switchboard:Encryption:Key`), key rotation with previous keys and a `reencrypt` command; masking of patient fields in API responses for chosen roles (`Switchboard:Masking`), including sensitive metadata columns. See docs/data-protection.md.
- Reproducible benchmarks: `tools/Switchboard.Bench` drives a channel end to end over MLLP and reports throughput and ACK latency percentiles, and `tools/Switchboard.Bench.Micro` times the HL7 codec with BenchmarkDotNet. Results and method are in `docs/benchmarks.md`.
- Public read-only demo mode (`Switchboard:Demo`): anonymous visitors signed in as a viewer, per-address rate limits, capped search pages and downloads, retention forced to `ResetHours`, a console banner, and a Docker Compose and Caddy deployment kit in `deploy/demo`. See docs/demo.md.

### Changed

- A fresh install's generated `admin` is now a stored user: its password can be changed in the console, and it can be deleted once another admin exists.
- Script log lines reach the server log at Debug level only, and request and HTTP client logs are limited to warnings, so message content stays out of Information-level logs.

### Fixed

- The server creates the message store's schema before it takes requests. On a fresh data directory the first dashboard, metrics or readiness request could fail with "no such table: messages".

### Security

- Channel definitions, channel exports and alert rules returned to non-administrators have passwords, API keys, tokens, authorization headers, connection string passwords, URL credentials and the paths of alert webhook URLs redacted. HTTP destination endpoints in status and logs no longer include URL credentials.

## [0.1.0] - 2027-01-01

First public release.

### Added

- Channel engine with MLLP, HTTP, file, SFTP, database, channel and JavaScript sources, and MLLP, HTTP, file, SFTP, database, e-mail, channel and JavaScript destinations. Database connectors support SQL Server, PostgreSQL and SQLite.
- HL7 v2, JSON, XML and raw data types.
- Declarative filters and transformer steps, and sandboxed JavaScript with code templates and lookup tables.
- Channel scripts: deploy, undeploy, preprocessor and postprocessor. Response transformers on destinations.
- Per-destination queues: `never`, `onFailure`, `always`; strict FIFO; retry interval and limit; transient and permanent failures classified per connector.
- SQLite message store with full-text search, custom metadata columns, reprocess and per-channel retention; schema migrations at startup.
- Alert rules for errors, queue depth and inactivity, with active hours, channel and tag selection and throttling; e-mail, webhook and channel actions.
- Configuration folder with validation and hot reload; export and import of a channel or the whole configuration; channel clone.
- Web console: form editor for channels with a JSON view, test bench, throughput chart and sparklines, patch bay view, message browser with HL7 field inspector and metadata columns, message export (HL7, JSON lines), bulk reprocess, alerts, events, templates, lookups and global map.
- REST API, cookie and API key authentication, viewer / operator / admin roles.
- Prometheus metrics, health checks, Docker image, Windows service and systemd support.
