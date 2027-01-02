# Switchboard

An open-source HL7 v2 integration engine for .NET. It receives messages over MLLP, HTTP, SOAP web services, DICOM, files and shared folders, SFTP, FTP(S), Amazon S3 or database queries, filters and transforms them with declarative steps or sandboxed JavaScript, and delivers them to any number of destinations (MLLP, HTTP, SOAP web services, DICOM, files, PDF documents, SFTP, FTP(S), S3, databases, e-mail), each with its own queue. It stores every message and delivery attempt so you can search, inspect and reprocess them later.

Channels are plain JSON files. You review them in pull requests, diff them, deploy them by copying a folder, and the engine hot-reloads them. The web console edits the same files through forms, shows what is flowing, what is queued and why something failed, and alerts people when an interface breaks or goes quiet.

![A 30-second tour: the channel list, a channel and its destinations, the channel editor, the channel map, a message compared stage by stage, dark theme](docs/screenshots/demo.gif)

[![CI](https://github.com/ozcanblkn/Switchboard/actions/workflows/ci.yml/badge.svg)](https://github.com/ozcanblkn/Switchboard/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

## Design principles

Switchboard is built for integration teams that run on .NET and want their interfaces to be as reviewable as the rest of their code:

- **Configuration is code.** Channels, code templates and lookup tables are text files in a folder you keep in git. There is no binary export, and no database you have to back up just to keep your interfaces.
- **One process, one file to back up.** The message store is SQLite in WAL mode with full-text search. No external database, broker or JVM.
- **Explain every decision.** A filtered message says which rule rejected it and why. A failed step says which step, which line of script, and what it saw.
- **Safe defaults.** Messages are stored before they are acknowledged. Queues are strict FIFO per destination unless a destination opts into rotation. Scripts run in a sandbox with time, memory and recursion limits, and have no file, network or CLR access.

## Features

| Area | What you get |
|---|---|
| Sources | MLLP listener (with idle timeout, connection limit, frame size limit; custom start and end bytes or no framing for other TCP peers, client mode that connects out, TLS and mutual TLS), HTTP endpoint under `/in/` or on a port of its own with optional HTTPS (PFX or PEM certificate), opened and closed with the channel (API key, Basic with a password or a PBKDF2 hash, or static bearer tokens; request method, path, query parameters and headers in the sourceMap with credentials redacted; status code, content type and headers taken from the processed message), SOAP 1.1 and 1.2 web service listener (message from a named element, SOAP Faults for failed messages, generated WSDL) ([docs/web-services.md](docs/web-services.md)), file reader (polling, minimum file age, move or delete, HL7 batch splitting; UNC paths and mounted shares), SFTP reader (host key pinning, password or key), FTP and FTPS reader (explicit or implicit TLS, certificate pinning, passive mode), S3 and MinIO reader (prefix as a folder, move by copy then delete) ([docs/connectors.md](docs/connectors.md)), database reader (SQL Server, PostgreSQL, MySQL and MariaDB, SQLite: polling query, row as message or JSON, mark-as-read statement), DICOM C-STORE listener (AE title checks, storage SOP classes, C-ECHO; metadata as JSON, the object kept as an attachment), channel reader, JavaScript poller |
| Batch processing | Any source can split one payload into several messages: HL7 batches, JSON arrays (optionally at a path), delimited records with the header repeated, X12 transaction sets in their envelope, or a JavaScript splitter; parts are stored and processed in order and share a searchable `batchId` ([docs/data-types.md](docs/data-types.md)) |
| Destinations | MLLP sender (persistent connection, ACK checking with an optional MSA-2 control id check and the codes that count as delivered, the same framings, TLS with certificate pinning and client certificates), HTTP (any method, headers, query parameters, templated URL, Basic or Digest authentication, a proxy per destination, binary bodies from base64), SOAP web service (1.1 and 1.2, templated body with escaped values, SOAPAction, WS-Security UsernameToken or Basic authentication, faults reported as errors, certificate pinning and client certificates), file writer (templated names, atomic writes, path traversal guard), SFTP and FTP(S) upload (atomic rename), S3 and MinIO upload (Signature V4, path-style or virtual-host addressing), database writer (the same drivers, parameterised statements), e-mail (templated subject and body, message attachment), DICOM C-STORE sender (the original object, status codes mapped to retry or give up, C-ECHO check from the form), document writer (PDF, HTML or text from the message or a template), channel writer, JavaScript |
| Data types | HL7 v2, JSON, XML, raw text, delimited text (CSV, tab or pipe separated, quoting, header row, conversion to JSON), X12 (delimiters from ISA, segment and element paths such as `NM1[2]-03`) and DICOM (patient, study and series attributes as JSON paths), per channel and per destination output; strict HL7 v2 validation per channel (MSH-9, MSH-10 and MSH-12, accepted versions, segment ids, a field length limit, the segments common message types need and profiles of required segments and fields per message type), answering with AR or AE ([docs/data-types.md](docs/data-types.md#strict-hl7-validation)) |
| Filters | Declarative rules (`equals`, `in`, `contains`, `matches`, `exists` and more, with `all`/`any`) or a script; `forEach` loops over repeating segments, field repetitions, components, JSON arrays, XML node sets or records, passing when any or every repeat passes, nested with an index each; every rejection carries a human-readable reason, naming the repeat that decided it ([docs/data-types.md](docs/data-types.md#loops-over-repeats)) |
| Transformers | `set`, `copy`, `map` (inline table or lookup file), `replace`, `removeSegment`, `toMap`, `destinationSet` (send this message to only some destinations, optionally under filter rules), `forEach` (run steps for every repeat, with the index in paths such as `OBX[i]-5`, in `${i}` and in scripts) and `script` steps, run in order |
| FHIR | HL7 v2 to FHIR R4 templates: Patient, Encounter, Observation and DiagnosticReport resources, and transaction bundles for ADT and ORU messages with conditional updates keyed on the patient identifier ([docs/fhir.md](docs/fhir.md)) |
| Scripting | Sandboxed modern JavaScript (via [Jint](https://github.com/sebastienros/jint)) with HL7 path access, maps, code templates, lookups, logging, routing to other channels, ACK building |
| Reliability | Store before acknowledge; per-destination queue modes `never`, `onFailure`, `always`; strict FIFO, or rotation past a failing message where order does not matter; retry interval and retry limit; AR/CR treated as permanent, AE/CE and network errors as transient; unprocessed messages recovered on restart; destination chains (`waitForPrevious`) that wait for a queued destination's reply; optional parallel processing per channel (`processingThreads`) with each destination queue still in order |
| Responses | Auto ACK on receipt or after processing (AA or AE with the reason), with per-channel codes (enhanced CA, CE, CR), fixed MSA-3 texts and MSH-15 accept acknowledgement handling; reply with a destination's response or the postprocessor's (`respondFrom`); response transformers read replies into maps or fail the delivery |
| Channel scripts | Deploy and undeploy scripts, a preprocessor on the raw text, a postprocessor after all destinations; global deploy, undeploy, preprocessor and postprocessor scripts that run around every channel's; a server-wide configuration map (`configuration.json`) read with `$cfg('key')` in scripts and `${cfg:key}` in templates, edited in the console |
| Alerts | Rules for errors, queue depth and inactivity (with active hours and days), per channel or tag, throttled; sent by e-mail, webhook or into a channel |
| Message store | Every message, every stage (received, transformed, encoded, response) and every delivery attempt; full-text search; custom metadata columns you can search on (`mrn`, `order`...); keyset paging; per-channel retention, with content cleared sooner than metadata and failed messages kept if wanted; metadata-only mode for sensitive feeds; attachment handlers (regular expression, HL7 OBX-5 of type ED, JSON path) that move documents out of the stored message into an attachment store, put them back when sending and offer them as downloads |
| Console | Live connector status next to every source and destination (Listening, Connected (n connections), Receiving, Polling, Sending, Waiting for response, Queued, Error) and a per-channel connection log of the last 200 connections, polls and sends, without message content; a channel editor in tabs (summary, source, filter and transform, destinations, scripts) with a form for every connector, filter rule and step, advanced settings folded away, errors shown next to the field and the JSON one click away; channel list folded into collapsible groups (`group`), test bench, throughput charts, patch bay view of each channel, a map of how all channels connect, message browser with an HL7 field inspector and a field-by-field compare of any two stages (received, transformed, each destination's output), export to HL7 or JSON lines, single and bulk reprocess to all or chosen destinations (as a new message or overwriting the original), removing messages, search by error text, destination and delivery status, content (received, transformed, responses) and size, channel clone, import and export of the whole configuration, statistics reset per channel, per destination or for every channel with the time of the reset shown and lifetime totals on hover, dark mode |
| Operations | REST API for everything the console does, Prometheus `/metrics`, `/health/live` and `/health/ready`, hot reload on file change, a start-up state per channel (`initialState`: started, paused or stopped) and a deploy order from `dependsOn`, reprocess, retry now, clear queue, reset statistics (counts since the reset beside lifetime totals, kept across restarts; Prometheus counters stay monotonic), Windows service and systemd support |
| Security | Users managed in the console, OpenID Connect single sign-on (Entra ID, Keycloak), LDAP and Active Directory sign-in (direct or search-then-bind, LDAPS or StartTLS, groups mapped to roles) ([docs/identity.md](docs/identity.md)), PBKDF2 password hashes, API keys, three roles (viewer, operator, admin), an append-only audit trail with CSV export, login rate limiting, strict security headers and CSP |
| Privacy | AES-256-GCM encryption of stored message content and attachments with key rotation; patient fields masked server-side for chosen roles (HL7 fields, JSON paths, XPaths, metadata columns); message content kept out of Information-level logs |
| Observability | OpenTelemetry traces (one trace per message, across channels and HTTP hops) and metrics over OTLP; ready-made Jaeger, Prometheus and Grafana stack with a dashboard |
| Migration | Importer for Mirth Connect channel, group and server exports: connectors, queues, filters, mapper steps, iterators and scripts, code template libraries, error alerts, channel dependencies, channel groups, the configuration map, global scripts, regular expression attachment handlers, processing threads, DICOM listeners and senders and the Document Writer, with a report of what needs manual work |
| Public demo | Read-only mode with anonymous visitors, secret redaction, rate limits and short retention, plus a Docker Compose and Caddy kit for HTTPS |

<table>
  <tr>
    <td><img src="docs/screenshots/patch-bay.png" alt="Channel overview: one source, three destinations, each cable coloured by delivery health"></td>
    <td><img src="docs/screenshots/channel-map.png" alt="Channel map: every channel and the routes between them"></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/compare.png" alt="A message compared field by field between the received and transformed stages"></td>
    <td><img src="docs/screenshots/channels.png" alt="Channel list with totals, per-channel counts and the throughput chart"></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/channel-form.png" alt="Channel editor: destinations listed on the left, the chosen one edited on the right"></td>
    <td><img src="docs/screenshots/messages.png" alt="Message browser with custom metadata columns and a message open in the side panel"></td>
  </tr>
  <tr>
    <td><img src="docs/screenshots/alerts.png" alt="Alert rules and recent notices"></td>
    <td><img src="docs/screenshots/audit.png" alt="Audit trail of sign-ins, message views and changes"></td>
  </tr>
</table>

## Quick start

With Docker:

```bash
git clone https://github.com/ozcanblkn/Switchboard.git
cd Switchboard
docker compose up --build
```

Open http://localhost:8080 and sign in as `admin`. On a fresh install the server generates the password, and the sign-in page says where it is:

```bash
docker compose logs switchboard | grep password                 # Linux, macOS, Git Bash
docker compose logs switchboard | Select-String password        # PowerShell
```

Channels that listen on ports of their own (MLLP, DICOM, an HTTP source with `port`) need those ports published too: add them under `ports:` in `docker-compose.yml`, as it does for 6661 and 6662. Validation keeps channels off the server's own port (8080 in the image). See [docs/connectors.md](docs/connectors.md#containers).

To choose it yourself, start with `SWITCHBOARD_ADMIN_PASSWORD` set (12 characters or more), for example `SWITCHBOARD_ADMIN_PASSWORD='a long passphrase' docker compose up --build`; outside Docker the setting is `Switchboard:InitialAdminPassword`. It only applies while no user exists. Change the password under Your account after the first sign-in; a generated password file is deleted when you do. The sample configuration starts a simulated hospital information system that sends admissions and lab results every few seconds, so there is traffic to look at straight away.

With the .NET 10 SDK:

```bash
dotnet run --project src/Switchboard.Server
```

In development the server reads `samples/config` and writes its data to `.data/`. The first admin password is printed at startup and saved in `.data/initial-admin-password.txt`.

Send your own message to the ADT router:

```bash
printf '\x0bMSH|^~\\&|HIS|NORTH|SB|NORTH|20270101120000||ADT^A01|MSG0001|P|2.5\rPID|1||MRN100001^^^NORTH^MR||Doe^Jane||19800101|F\rPV1|1|I|ICU^04^A\r\x1c\r' | nc localhost 6661
```

## A channel

```jsonc
// config/channels/adt-router.json (the file name must match the id)
{
  "id": "adt-router",
  "name": "ADT router",
  "source": { "type": "mllp", "port": 6661, "response": "afterProcessing" },
  "filter": {
    "rules": [
      { "name": "ADT only", "field": "MSH-9.1", "op": "equals", "value": "ADT" },
      { "field": "MSH-9.2", "op": "in", "values": ["A01", "A02", "A03", "A08"] }
    ]
  },
  "transformer": [
    { "type": "map", "field": "PV1-3.1", "target": "PV1-3.9", "lookup": "wards" },
    { "type": "set", "field": "MSH-5", "value": "EMR" },
    { "type": "toMap", "key": "mrn", "field": "PID-3.1" }
  ],
  "destinations": [
    {
      "type": "mllp", "name": "emr", "host": "emr.internal", "port": 6670,
      "queue": { "mode": "onFailure", "retryIntervalSeconds": 10 }
    },
    {
      "type": "file", "name": "audit-archive",
      "directory": "out/adt", "fileName": "${date:yyyy-MM-dd}/${MSH-10}.hl7"
    },
    {
      "type": "http", "name": "patient-index",
      "method": "PUT", "url": "https://fhir.internal/Patient?identifier=${mrn}",
      "outboundDataType": "json",
      "filter": { "rules": [{ "field": "MSH-9.2", "op": "in", "values": ["A01", "A08"] }] },
      "transformer": [{ "type": "script", "code": "tmp = fhirPatient(msg);" }]
    }
  ]
}
```

The configuration folder:

```
config/
  channels/    one JSON file per channel
  templates/   JavaScript functions every script can call
  lookups/     two-column CSV code tables
```

Comments and trailing commas are allowed in channel files. A file that does not parse or validate is reported on the console and in the Events log; the rest of the channels keep running. An enabled channel starts when it is deployed unless `"initialState"` says `"paused"` (queues run, the source stays closed until someone starts it) or `"stopped"`; a redeploy after an edit keeps a running channel running. `"dependsOn": ["lab-archive"]` deploys and starts the channels listed before this one and stops them after it, which matters when this channel routes to them; a cycle is refused, and a listed channel that does not exist is ignored. `"group": "Laboratory"` lists the channel in that folder of the console's channel list; unlike tags, which alert rules target, a channel has one group and the engine ignores it. The [sample configuration](samples/config) shows every connector and step type in use.

### HL7 paths

`PID-5.1` is the first component of field 5. `OBX[2]-5` is field 5 of the second OBX segment. `PID-3[2].1` is the first component of the second repetition. `PID-5-1` is accepted as well. Setting a component escapes the value; setting a whole field takes it as raw HL7. Inside a `forEach` loop, an index name stands for the current repeat: `OBX[i]-5`, `PID-3[i].1`, `PID-5.i`.

JSON channels use dotted paths (`patient.ids[0].value`), XML channels XPath, delimited channels a record and a column (`row[2].name`, `row[2].3`) and X12 channels a segment, element and component (`NM1[2]-03`, `CLM-05-1`). [docs/data-types.md](docs/data-types.md) covers each data type and batch splitting.

### Templates in values

Any string value in a step, a file name, a URL or a header can use `${...}`: an HL7 path (`${PID-3.1}`), a map entry (`${mrn}` or `${channelMap.mrn}`), `${messageId}`, `${channelId}`, `${uuid}`, `${date:yyyyMMdd}`, `${receivedAt:o}` or `${env:FHIR_TOKEN}`.

## Scripting

Scripts are plain JavaScript. What they can use:

| Name | What it is |
|---|---|
| `msg` | The message. For HL7: `msg.get('PID-5.1')`, `msg.set('PID-8', 'F')`, `msg.exists(path)`, `msg.count('OBX')`, `msg.segments('OBX')`, `msg.addSegment(text, after)`, `msg.removeSegment('NTE')`. For JSON: a plain object. For XML: `get`/`set` by XPath. For delimited text: `msg.get('row[2].name')`, `set`, `count()`, `columns()`, `toJson()`. For X12: `msg.get('NM1[2]-03')`, `set`, `count('CLM')`, `segments('NM1')` |
| `tmp` | Assign it to send something other than `msg` from a destination transformer (for example a FHIR resource) |
| `channelMap`, `sourceMap`, `responseMap`, `globalChannelMap`, `globalMap` | `get`, `put`, `containsKey`, `remove`, `keys` |
| `$('key')` | Looks a key up in the response, channel, source, global channel and global maps, in that order, then in the configuration map |
| `$cfg('key')`, `configurationMap` | Reads the server configuration map (`configuration.json`); `configurationMap` has `get`, `containsKey` and `keys` |
| `lookup(table, code, fallback)` | Reads a lookup table |
| `hl7.parse`, `hl7.escape`, `hl7.unescape`, `hl7.timestamp()`, `hl7.toIso(dtm)` | HL7 helpers |
| `DateUtil.getCurrentDate(pattern)`, `formatDate(pattern, date)`, `getDate(pattern, text)`, `convertDate(in, out, text)` | Dates with Java-style patterns as Mirth scripts write them (`yyyyMMddHHmmss`, `SSS`, `EEE`, `a`, `Z`); other pattern letters are refused |
| `XmlUtil.prettyPrint`, `encode`, `decode`; `JsonUtil.prettyPrint`, `escape` | Indent XML or JSON, escape text for XML or for a JSON string |
| `ack(code, text)` | Builds an ACK for the current message, for script destinations that answer the sender |
| `router.routeMessage(channelId, message)` | Sends a message to another channel and returns its response |
| `destinationSet` | In the source filter and transformer: `destinationSet.remove('archive')`, `removeAllExcept(['lab', 'emr'])`, `removeAll()`, `contains(name)`; destinations by name or by number from 1 |
| `logger.info(...)` and friends | Writes to the message's script log and the server log |
| `uuid()`, `formatDate(format)`, `messageId`, `channelId`, `channelName`, `destinationName` | Context |

A filter script returns `true` to accept. A script destination returns the response to store, or nothing. Functions in `templates/*.js` are available in every script.

Limits, all configurable: 5 seconds and 64 MB per script run, 256 levels of recursion. There is no access to files, network, timers or .NET types.

## Connectors at a glance

```jsonc
// poll an outbox table; each row becomes a message, then gets marked as read
"source": {
  "type": "database", "driver": "sqlServer",
  "connectionString": "Server=db01;Database=Interface;User Id=switchboard;Password=${env:DB_PASSWORD};TrustServerCertificate=true",
  "query": "SELECT TOP 100 id, hl7 FROM outbox WHERE sent = 0 ORDER BY id",
  "messageColumn": "hl7",
  "afterRead": "UPDATE outbox SET sent = 1 WHERE id = @id"
}

// values always travel as parameters, never spliced into the SQL; drivers: sqlServer, postgres, mySql (MySQL and MariaDB), sqlite
{ "type": "database", "name": "warehouse", "driver": "postgres", "connectionString": "...",
  "statement": "INSERT INTO admissions (control_id, mrn) VALUES (@id, @mrn)",
  "parameters": { "id": "${MSH-10}", "mrn": "${PID-3.1}" } }

// the server's host key must match; the first failed attempt names the key it saw
{ "type": "sftp", "name": "partner", "directory": "inbound", "fileName": "${MSH-10}.hl7",
  "connection": { "host": "sftp.partner.example", "username": "hospital", "password": "${env:SFTP_PASSWORD}",
                  "hostKeyFingerprint": "SHA256:mJb0x2..." } }

// FTPS with AUTH TLS; S3 or MinIO with keys from the environment
{ "type": "ftp", "name": "lab-drop", "directory": "/inbound",
  "connection": { "host": "ftp.partner.example", "username": "north", "password": "${env:FTP_PASSWORD}", "security": "explicit" } }
{ "type": "s3", "name": "archive", "prefix": "hl7/", "fileName": "${date:yyyy-MM-dd}/${MSH-10}.hl7",
  "connection": { "bucket": "north-archive", "region": "eu-west-2" } }

{ "type": "smtp", "name": "critical-email", "host": "smtp.example.org", "from": "switchboard@example.org",
  "to": "lab-on-call@example.org", "subject": "Critical result for ${PID-3.1}", "attachMessage": true }

// SOAP 1.1 with a WS-Security UsernameToken; a SOAP Fault fails the delivery with its fault string
{ "type": "soap", "name": "emr-results", "url": "https://emr.example.org/ws/results", "soapAction": "urn:north:submitResult",
  "body": "<r:submitResult xmlns:r=\"urn:north\"><r:hl7>${message}</r:hl7></r:submitResult>",
  "authentication": "usernameToken", "username": "switchboard", "password": "${env:EMR_WS_PASSWORD}", "responseElement": "return" }
```

A failure to connect or log in is retried from the queue; an error in the statement, a rejected recipient or a key mismatch is reported on the message. Secrets can come from the environment with `${env:NAME}`. [docs/connectors.md](docs/connectors.md) covers the file, SFTP, FTP and S3 connectors, Windows shares, TCP framings and TLS, and the HTTP sender; [docs/web-services.md](docs/web-services.md) the SOAP source and destination and HTTP source responses.

## Channel scripts and metadata

```jsonc
"preprocessor": "return message.replace(/^\\x02VENDOR\\|/, '');",   // raw text in, raw text out
"postprocessor": "return responseMap.get('emr');",                  // with "respondFrom": "postprocessor"
"deployScript": "globalChannelMap.put('startedBy', 'deploy');",
"metadata": [
  { "name": "mrn", "field": "PID-3.1" },
  { "name": "patient", "field": "${PID-5.1}, ${PID-5.2}" }
]
```

Metadata columns are stored with each message, shown in the message browser and searchable: `GET /api/messages?channel=adt-router&meta.mrn=MRN100001`. A destination's `responseTransformer` runs steps on the reply, for example to keep the receiving system's id in the response map.

Settings shared by every channel live in `config/configuration.json`, as plain values or with a description and a secret flag, and can be edited under **Templates and lookups**:

```json
{
  "labHost": "lis.north.example.org",
  "lisApiToken": { "value": "${env:LIS_API_TOKEN}", "secret": true, "description": "Token for the LIS API" }
}
```

Scripts read them with `$cfg('labHost')`, message templates (HTTP URLs, file names, `set` steps) with `${cfg:labHost}`. Connection settings such as passwords still take `${env:NAME}` only. Secret values, and keys that end in password, secret, token or apiKey, are shown to administrators only. Global scripts in `config/global/` (`deploy.js`, `undeploy.js`, `preprocessor.js`, `postprocessor.js`) run for every channel: the global deploy script and preprocessor before the channel's own, the global undeploy script and postprocessor after it.

## How delivery works

1. The source receives a message and the engine writes it to the store. Only then is the sender acknowledged (with `response: onReceive`) or processing starts (with `afterProcessing`).
2. The channel filter and transformer run once. A rejected message is stored as filtered, with the reason.
3. Each destination gets its own copy and runs its own filter and transformer. Destinations the source took out of the message's destination set (a `destinationSet` step or `destinationSet.remove(...)` in a script) are stored as filtered, with the reason, and run nothing.
4. Delivery follows the destination's queue mode:
   - `never`: one attempt; a failure marks the message as errored.
   - `onFailure` (default): one attempt; a transient failure goes to the queue and is retried in order.
   - `always`: every message goes through the queue, so the source never waits for this destination.
5. While a queue holds messages, new ones join the end of it. Order is preserved, which is what most receiving systems require for ADT.
6. An `AR` or `CR` acknowledgement, an HTTP 4xx or an invalid message is a permanent failure: the message is marked as errored and the queue moves on. `AE`, `CE`, timeouts, connection errors, HTTP 408, 429 and 5xx are retried.
7. Destinations run one after another in list order, each with the replies of those before it in `responseMap`. A destination with `waitForPrevious: true` also waits when the one before it is queued: it joins its own queue and runs its filter and transformer once that one has been delivered or has given up, with its reply.
8. With `afterProcessing`, the sender receives `AA`, or `AE` naming the destination that failed. With `respondFrom`, it receives that destination's response.

Messages that were stored but not processed when the engine stopped are picked up again at the next start.

Reprocessing runs a stored message through its channel again. By default it becomes a new message that points back to the original (`reprocessedFrom`) and goes to every destination. `POST /api/messages/{id}/reprocess?reprocessTo=lab` limits it to the named destinations (repeat the parameter for more; the others are stored as not selected), and `overwrite=true` keeps the original id and replaces its results instead: the chosen destinations run again, the others keep what they recorded, which is the usual repair after one receiver was down. A message with queued deliveries cannot be overwritten. `POST /api/messages/reprocess` takes the same two parameters with the message browser's search filters. Administrators remove messages one at a time (`DELETE /api/messages/{id}`) or by search (`POST /api/messages/remove?channel=...`, up to 50,000 per call); messages with queued deliveries are kept, and every removal goes to the audit trail.

A channel processes one message at a time by default, so messages leave in the order they arrived. `"processingThreads": 4` lets up to four messages from the source run side by side (scripts, filters, transformers, storage and different destinations); each destination still sends one message at a time and its queue stays in order, but two messages can reach different destinations, or finish, in the opposite order. Keep the default for ADT and anything else where order matters. See [docs/architecture.md](docs/architecture.md#threading).

Attachments keep large documents out of the stored message:

```jsonc
"attachments": { "type": "hl7" }                                           // OBX-5 data of type ED
"attachments": { "type": "regex", "pattern": "<Document>(?<data>[^<]+)</Document>", "base64": true, "mimeType": "application/pdf" }
"attachments": { "type": "json", "path": "$.documents[*].content", "minSize": 1024 }
```

The content goes to the attachment store (encrypted when data protection is on), the message keeps an `${attachment:id}` token, and destinations put the document back when they send unless they set `"reattach": false`. The message browser lists attachments; roles under masking see the list but cannot download them. Attachments are deleted with their message.

## Performance

On a laptop (Intel Core i9-13900H, NVMe SSD, Windows 11, .NET 10), one channel with a filter, four declarative steps and a JavaScript step handled 323 to 464 messages per second over four MLLP connections in three runs, with a median ACK latency of 5.8 to 8.2 ms and a p99 of 33 to 43 ms. Every message was stored and full-text indexed before it was acknowledged. The single SQLite writer sets the limit: parsing, path access and encoding cost a few microseconds per message, and adding the filter, steps and script made no difference that stood out from run-to-run noise.

```bash
dotnet run -c Release --project tools/Switchboard.Bench -- --scenario all
```

[docs/benchmarks.md](docs/benchmarks.md) has every scenario, the exact commands, the machine, the micro-benchmarks and the caveats.

## Operating it

Configuration lives in `appsettings.json`, environment variables (`Switchboard__DataDirectory=/data`) or the command line.

```jsonc
{
  "Switchboard": {
    "ConfigDirectory": "config",
    "DataDirectory": "data",
    "Users": [
      { "Username": "ayse", "PasswordHash": "pbkdf2-sha256$210000$...", "Role": "admin" }
    ],
    "ApiKeys": [
      { "Name": "deploy-pipeline", "Key": "at least 16 random characters", "Role": "operator" }
    ]
  }
}
```

- `dotnet Switchboard.Server.dll hash-password "secret"` prints a hash for the `Users` list. Without any users, the server creates `admin` with a random password on first start and logs it. More users are created in the console under **Users**.
- Roles: **viewer** reads everything; **operator** also starts, stops, sends, reprocesses, retries and resets statistics; **admin** also edits channels, templates and lookups, clears queues and removes messages.
- API clients send `X-Api-Key`. Every console action has a REST endpoint under `/api`.
- `/metrics` serves Prometheus counters per channel and status, queue depth per destination, channel up/down and seconds since the last message. It carries no message content.
- `POST /api/channels/{id}/statistics/reset` (with `?destination=<name>` for one destination) and `POST /api/statistics/reset` (every channel) start the console's counts again from zero, like Mirth's "Clear statistics". Messages are not deleted: the store records a baseline, so the reset survives a restart and lifetime totals stay available (`stats.lifetime` and `stats.resetAt` in `/api/dashboard`). Queued counts are the live queue and are not reset, and `/metrics` keeps reporting lifetime totals so Prometheus counters never go down.
- `/health/live` and `/health/ready` are for load balancers and orchestrators.
- Run it as a Windows service (`sc.exe create Switchboard binPath= "...\Switchboard.Server.exe"`) or a systemd unit; both are supported by the host.
- Back up `data/messages.db`, `data/users.json`, `data/audit.db` and your configuration repository. Nothing else holds state. `GET /api/config/export` downloads every channel, template, lookup and alert rule as one file that `POST /api/config/import` reads back.

### Users, single sign-on and audit

Admins manage users on the **Users** page: create, change role, reset the password, disable or delete. Users live in `data/users.json`; those in `Switchboard:Users` stay read-only bootstrap accounts. Disabling a user or resetting their password ends their sessions at once, and there is always at least one enabled admin.

Set `Switchboard:Oidc` to sign in through Entra ID, Keycloak or another OpenID Connect provider, with a claim such as `roles` mapped to viewer, operator or admin. Password sign-in can then be turned off.

Sign-ins, failed sign-ins, opening a message's content, exports, reprocessing and every configuration and user change go to an append-only audit trail in `data/audit.db` (kept 365 days by default). Admins filter and download it as CSV on the **Audit** page. Setup for Entra ID and Keycloak and the list of recorded actions are in [docs/identity.md](docs/identity.md).

### Alerts

Rules live in `config/alerts.json` and reload like channels. The console lists them, sends test notices and shows what went out.

```jsonc
{
  "alerts": [
    { "id": "lab-errors", "condition": "error", "channels": ["tag:lab"], "throttleMinutes": 10,
      "actions": [{ "type": "email", "to": "lab-integration@example.org" }] },
    { "id": "emr-backlog", "condition": "queueDepth", "threshold": 50,
      "actions": [{ "type": "webhook", "url": "https://hooks.example.org/switchboard" }] },
    { "id": "quiet-adt", "condition": "inactivity", "channels": ["adt-router"], "minutes": 20,
      "activeHours": "07:00-22:00", "activeDays": ["mon", "tue", "wed", "thu", "fri"],
      "actions": [{ "type": "channel", "channel": "alert-log" }] }
  ]
}
```

Errors within the throttle window are counted and reported together. Queue and inactivity alerts send one notice when the condition starts, a reminder per throttle window while it lasts, and a "resolved" notice when it clears. E-mail uses `Switchboard:Smtp` (`Host`, `Port`, `Security`, `Username`, `Password`, `From`).

### Traces and metrics

Switchboard can export OpenTelemetry traces and metrics over OTLP. Every message gets a span with a child span for each filter and transformer stage and each send attempt. A message routed to another channel stays in the same trace, and an HTTP source continues the caller's `traceparent`. The console shows each message's trace id and can link it to your trace viewer.

```jsonc
"Telemetry": { "Enabled": true, "OtlpEndpoint": "http://localhost:4317",
               "TraceUrlTemplate": "http://localhost:16686/trace/{traceId}" }
```

Telemetry is off by default and costs nothing while it is off. `deploy/observability` runs an OpenTelemetry Collector, Jaeger, Prometheus and Grafana with a ready-made Switchboard dashboard. [docs/observability.md](docs/observability.md) lists every span, attribute and metric.

### Protecting patient data

- **Encryption at rest.** Set `Switchboard__Encryption__Key` to 32 random bytes in base64 (`openssl rand -base64 32`) and message content, maps and script logs are stored with AES-256-GCM. Old plain rows stay readable; `dotnet Switchboard.Server.dll reencrypt` encrypts them, and moves rows to a new key after a rotation (`PreviousKeys`). Encrypted content is not full-text indexed: search then finds control ids, message types and metadata.
- **Masking.** Viewers see patient fields (`PID-5`, `PID-7`, `PID-11`, `NK1-2` and more, plus FHIR names and addresses) as `***` in the message content the API returns, exports included; the test bench is masked too for any role added to the list. Metadata columns marked `"sensitive": true`, and columns that read a masked HL7 field, are hidden as well. Roles, fields, JSON paths and XPaths are configurable under `Switchboard:Masking`.
- Message content stays out of the server log at the Information level.

Back up the key separately from `messages.db`: without it the encrypted rows cannot be read. Details, the threat model and rotation steps are in [docs/data-protection.md](docs/data-protection.md).

### Public demo

`Switchboard:Demo:Enabled` turns an instance into a read-only showcase: visitors are signed in as a `demo` viewer without a form, write endpoints stay closed, visitor traffic is rate limited and stored data is deleted after `ResetHours`. Administrators sign in at `/#/login`. Whatever the mode, only administrators see credentials in channel definitions and alert rules; everyone else gets them redacted. [`deploy/demo`](deploy/demo) runs it behind Caddy with automatic HTTPS; details are in [docs/demo.md](docs/demo.md).

## Coming from Mirth Connect

Many hospital integration teams run Mirth Connect. In March 2025 its owner announced that from version 4.6 it is sold under a commercial licence; [4.5.2 is the last open-source release](https://www.nextgen.com/products-and-services/mirth-connect-downloads). Community forks exist and are worth a look, such as [Open Integration Engine](https://github.com/OpenIntegrationEngine/engine) and [BridgeLink](https://www.healthcareittoday.com/2025/08/14/a-look-at-bridgelinks-fork-of-the-open-source-mirth-connect/). Switchboard is not a fork and shares no code with Mirth Connect or the forks; it is a separate engine, and this section maps the concepts for teams that know Mirth.

| Mirth Connect | Switchboard |
|---|---|
| Channel, exported as XML | Channel, a JSON file in git |
| Source connector, destination connector | `source`, `destinations[]` |
| Filter, transformer (per source and destination) | `filter`, `transformer` (per channel and per destination) |
| Rule builder, mapper, message builder steps | Filter rules, `set` / `copy` / `map` / `toMap` steps |
| JavaScript steps (Rhino, E4X for HL7) | JavaScript steps (Jint, path API for HL7: `msg.get('PID-5.1')`) |
| `$c`, `$s`, `$r`, `$gc`, `$g`, `$()` | `channelMap`, `sourceMap`, `responseMap`, `globalChannelMap`, `globalMap`, `$()` |
| Code template libraries | `templates/*.js`, one file per library (converted by the importer) |
| Channel writer / reader, `router.routeMessage` | `channel` destination and source, `router.routeMessage` |
| Queue on failure / always, retry count and interval, rotate | `queue.mode`, `maxRetries`, `retryIntervalSeconds`, `queue.rotate` |
| Respond from | `respondFrom` |
| Data types HL7 v2, JSON, XML, raw, delimited, EDI/X12; process batch | `dataType` (with `delimited` settings), `source.batch` |
| Database reader / writer, File reader / writer (local, SMB, SFTP, FTP, S3), SMTP sender | `database` source and destination; `file` (UNC path for SMB), `sftp`, `ftp` and `s3` source and destination; `smtp` destination |
| HTTP Listener, Web Service Listener / Sender | `http` source on the same port and context path; `soap` source and destination |
| Deploy, undeploy, preprocessor, postprocessor scripts | `deployScript`, `undeployScript`, `preprocessor`, `postprocessor` |
| Global scripts | `global/deploy.js`, `undeploy.js`, `preprocessor.js`, `postprocessor.js` |
| Configuration map, `$cfg` | `configuration.json`, `$cfg('key')`, `configurationMap.get('key')`, `${cfg:key}` in templates |
| Attachment handlers (regular expression, entire message) | `attachments` (`regex`, `hl7`, `json`) |
| Wait for previous destination, max processing threads | `waitForPrevious`, `processingThreads` |
| Response transformer | `responseTransformer` per destination |
| Custom metadata columns | `metadata`, searchable as `meta.name=value` |
| Alerts (error, with e-mail or channel actions) | `alerts.json`: error, queue depth and inactivity rules; e-mail, webhook or channel actions. The importer converts error alerts |
| Channel export / import, clone | Export and import of a channel or the whole configuration, clone |
| Initial state, channel dependencies | `initialState`, `dependsOn` |
| Channel groups, Clear statistics | `group` (a folder in the channel list); Reset statistics per channel, destination or all channels |
| Dashboard, message browser, reprocess, remove | Console: channels with throughput charts, messages with full-text, metadata, error, delivery, content type and size search, export, single and bulk reprocess to selected destinations with or without overwriting, remove results |
| `destinationSet.remove()`, `removeAllExcept()`, destination set filter | `destinationSet` in source scripts, `destinationSet` steps |
| Iterator rules and steps (Mirth 3.6 and later) | `forEach` rules and steps |
| HL7 v2 strict validation, response validation with successful ACK codes | `hl7Validation` per channel; `successCodes` on the MLLP sender |
| Data pruner (metadata and content days, skip errored messages) | `storage.retainDays`, `storage.retainContentDays`, `storage.keepErrors` per channel; `Switchboard:EventRetainDays` for events |

Moving a channel over is mostly mechanical, and the importer does that part. Give it a channel, group or server export:

```bash
dotnet Switchboard.Server.dll import-mirth north-export.xml --out config/channels --disable
```

or choose **Import and export** then **Import from Mirth Connect** on the Channels page to preview and save channels from the console. It converts connectors, queues, responses, data types (delimited and X12 included) and batch processing, rule builder rules, mapper and message builder steps, iterators, channel scripts, code template libraries and error alerts, rewrites the common E4X patterns (`msg['PID']['PID.5']['PID.5.1'].toString()` becomes `msg.get('PID-5.1')`), keeps passwords out of the files, and lists everything it could not convert, element by element. The real work left is in E4X-heavy scripts. See [docs/migrating-from-mirth.md](docs/migrating-from-mirth.md).

## What it does not do (yet)

Be clear about the gaps before you plan a migration. Compared with Mirth Connect, these are missing:

- **Connectors.** No JMS or WebDAV connectors. DICOM is C-STORE and C-ECHO only: no DICOM over TLS, storage commitment, query/retrieve (C-FIND, C-MOVE) or modality worklist. The HTTP sender sends the message as the request body, never as multipart/form-data. No MLLP release 2 (commit acknowledgements). Readers poll on an interval; there are no cron-style schedules. The SOAP source has no port of its own (HTTP sources do).
- **Web service security.** WS-Security in the SOAP destination is a UsernameToken with a text password: no signing, encryption or MTOM attachments.
- **Data types.** NCPDP and HL7 v3 are not parsed; handle them as raw text. X12 is read and written but not validated against implementation guides. Strict HL7 v2 validation checks required MSH fields, versions, segment ids, field lengths and per-type profiles, not message structure (segment order and groups), data types or code tables.
- **Transformers and scripts.** No XSLT step; transform XML in a script step. `forEach` loops cover HL7 v2, JSON, XML, DICOM and delimited content, not X12 segments or raw text. Scripts have no database access at all, not even read-only lookups (Mirth's `DatabaseConnectionFactory`): use lookup tables, a database reader channel or a database destination. There is no Java or .NET interop and no `ChannelUtil`, `FileUtil`, `HTTPUtil` or `SMTPConnectionFactory`.
- **Messages.** No import of messages from a file, as Mirth's "Import messages" restores an export with its history; a file reader channel can only receive them as new messages. Pruned messages are deleted, not archived.
- **Documents.** PDFs from the document writer use the standard fonts with Windows-1252 text, so letters outside it lose their accents (ş becomes s) and other scripts (Arabic, Cyrillic, Greek, CJK) become question marks; there is no font embedding. There is no RTF output.
- **Scale.** No clustering or shared store: one engine process per set of channels, with its own SQLite file. Scale by splitting channels across instances.
- **Sign-in.** No SAML, and LDAP server certificates are checked only against the operating system's trust store (no pinning).
- **Encryption at rest** covers message content and attachments, not metadata columns (see [docs/data-protection.md](docs/data-protection.md)).
- **The Mirth importer** leaves uncommon E4X, JavaScript and custom attachment handlers, non-error alert triggers, XSLT and other unsupported steps and unsupported connectors to you; it lists each of them.

See [docs/roadmap.md](docs/roadmap.md) for what is planned next.

## Project layout

```
src/Switchboard.Core            HL7 parser, pipeline, connectors, scripting. No ASP.NET dependency.
src/Switchboard.Storage.Sqlite  Message store: SQLite, WAL, FTS5.
src/Switchboard.Server          Host, REST API, auth, metrics, web console (vanilla JS, no build step).
tests/Switchboard.Tests         Unit, pipeline, scripting and in-memory server tests.
tools/Switchboard.Bench*        End-to-end MLLP benchmark and BenchmarkDotNet micro-benchmarks.
samples/config                  Channels, templates and lookups that run out of the box.
deploy/observability            Collector, Jaeger, Prometheus and Grafana for local tracing and dashboards.
deploy/demo                     Docker Compose and Caddy setup for a public read-only demo.
docs/                           Architecture, decision records, benchmarks, screenshots.
```

Read [docs/architecture.md](docs/architecture.md) for the message lifecycle, threading model and storage schema, and [docs/adr](docs/adr) for the reasoning behind the main design choices.

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md). Never attach real patient data: the test suite and samples use made-up people only.

## Licence

MIT. See [LICENSE](LICENSE).

Switchboard is an independent project. It is not affiliated with or endorsed by NextGen Healthcare; Mirth is a trademark of its owner and is mentioned here only to describe compatibility of concepts.
