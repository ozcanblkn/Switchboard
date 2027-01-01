# Switchboard

An open-source HL7 v2 integration engine for .NET. It receives messages over MLLP, HTTP or files, filters and transforms them with declarative steps or sandboxed JavaScript, and delivers them to any number of destinations, each with its own queue. It stores every message and delivery attempt so you can search, inspect and reprocess them later.

Channels are plain JSON files. You review them in pull requests, diff them, deploy them by copying a folder, and the engine hot-reloads them. A web console shows what is flowing, what is queued and why something failed.

![Channel overview: one source, three destinations, each cable coloured by delivery health](docs/screenshots/patch-bay.png)

[![CI](https://github.com/ozcanblkn/Switchboard/actions/workflows/ci.yml/badge.svg)](https://github.com/ozcanblkn/Switchboard/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10-512BD4)

## Why another engine

Hospital integration teams have relied on Mirth Connect for years. In March 2025 its owner announced that from version 4.6 it is sold under a commercial licence; [4.5.2 is the last open-source release](https://www.nextgen.com/products-and-services/mirth-connect-downloads). Community forks exist and are worth a look, such as [Open Integration Engine](https://github.com/OpenIntegrationEngine/engine) and [BridgeLink](https://www.healthcareittoday.com/2025/08/14/a-look-at-bridgelinks-fork-of-the-open-source-mirth-connect/).

Switchboard is not a fork and shares no code with them. It is a clean implementation of the same proven ideas for teams that live in .NET, with a few opinions of its own:

- **Configuration is code.** Channels, code templates and lookup tables are text files in a folder you keep in git. There is no binary export, and no database you have to back up just to keep your interfaces.
- **One process, one file to back up.** The message store is SQLite in WAL mode with full-text search. No external database, broker or JVM.
- **Explain every decision.** A filtered message says which rule rejected it and why. A failed step says which step, which line of script, and what it saw.
- **Safe defaults.** Messages are stored before they are acknowledged. Queues are strict FIFO per destination. Scripts run in a sandbox with time, memory and recursion limits, and have no file, network or CLR access.

## Features

| Area | What you get |
|---|---|
| Sources | MLLP listener (with idle timeout, connection limit, frame size limit), HTTP endpoint with optional API key, file reader (polling, minimum file age, move or delete, HL7 batch splitting), channel reader, JavaScript poller |
| Destinations | MLLP sender (persistent connection, ACK checking), HTTP (any method, headers, templated URL), file writer (templated names, atomic writes, path traversal guard), channel writer, JavaScript |
| Data types | HL7 v2, JSON, XML and raw text, per channel and per destination output |
| Filters | Declarative rules (`equals`, `in`, `contains`, `matches`, `exists` and more, with `all`/`any`) or a script; every rejection carries a human-readable reason |
| Transformers | `set`, `copy`, `map` (inline table or lookup file), `replace`, `removeSegment`, `toMap`, and `script` steps, run in order |
| Scripting | Sandboxed modern JavaScript (via [Jint](https://github.com/sebastienros/jint)) with HL7 path access, maps, code templates, lookups, logging, routing to other channels, ACK building |
| Reliability | Store before acknowledge; per-destination queue modes `never`, `onFailure`, `always`; strict FIFO; retry interval and retry limit; AR/CR treated as permanent, AE/CE and network errors as transient; unprocessed messages recovered on restart |
| Responses | Auto ACK on receipt or after processing (AA or AE with the reason), or reply with a destination's response (`respondFrom`) |
| Message store | Every message, every stage (received, transformed, encoded, response) and every delivery attempt; full-text search; keyset paging; per-channel retention; metadata-only mode for sensitive feeds |
| Operations | Web console, REST API, Prometheus `/metrics`, `/health/live` and `/health/ready`, hot reload on file change, reprocess, retry now, clear queue, Windows service and systemd support |
| Security | Cookie sign-in with PBKDF2 password hashes, API keys, three roles (viewer, operator, admin), login rate limiting, strict security headers and CSP |

## Quick start

With Docker:

```bash
git clone https://github.com/ozcanblkn/Switchboard.git
cd Switchboard
docker compose up --build
docker compose logs switchboard | grep password   # first admin password
```

Open http://localhost:8080 and sign in as `admin`. The sample configuration starts a simulated hospital information system that sends admissions and lab results every few seconds, so there is traffic to look at straight away.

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

Comments and trailing commas are allowed in channel files. A file that does not parse or validate is reported on the console and in the Events log; the rest of the channels keep running. The [sample configuration](samples/config) shows every connector and step type in use.

### HL7 paths

`PID-5.1` is the first component of field 5. `OBX[2]-5` is field 5 of the second OBX segment. `PID-3[2].1` is the first component of the second repetition. `PID-5-1` is accepted as well. Setting a component escapes the value; setting a whole field takes it as raw HL7.

### Templates in values

Any string value in a step, a file name, a URL or a header can use `${...}`: an HL7 path (`${PID-3.1}`), a map entry (`${mrn}` or `${channelMap.mrn}`), `${messageId}`, `${channelId}`, `${uuid}`, `${date:yyyyMMdd}`, `${receivedAt:o}` or `${env:FHIR_TOKEN}`.

## Scripting

Scripts are plain JavaScript. What they can use:

| Name | What it is |
|---|---|
| `msg` | The message. For HL7: `msg.get('PID-5.1')`, `msg.set('PID-8', 'F')`, `msg.exists(path)`, `msg.count('OBX')`, `msg.segments('OBX')`, `msg.addSegment(text, after)`, `msg.removeSegment('NTE')`. For JSON: a plain object. For XML: `get`/`set` by XPath |
| `tmp` | Assign it to send something other than `msg` from a destination transformer (for example a FHIR resource) |
| `channelMap`, `sourceMap`, `responseMap`, `globalChannelMap`, `globalMap` | `get`, `put`, `containsKey`, `remove`, `keys` |
| `$('key')` | Looks a key up in the response, channel, source, global channel and global maps, in that order |
| `lookup(table, code, fallback)` | Reads a lookup table |
| `hl7.parse`, `hl7.escape`, `hl7.unescape`, `hl7.timestamp()`, `hl7.toIso(dtm)` | HL7 helpers |
| `ack(code, text)` | Builds an ACK for the current message, for script destinations that answer the sender |
| `router.routeMessage(channelId, message)` | Sends a message to another channel and returns its response |
| `logger.info(...)` and friends | Writes to the message's script log and the server log |
| `uuid()`, `formatDate(format)`, `messageId`, `channelId`, `channelName`, `destinationName` | Context |

A filter script returns `true` to accept. A script destination returns the response to store, or nothing. Functions in `templates/*.js` are available in every script.

Limits, all configurable: 5 seconds and 64 MB per script run, 256 levels of recursion. There is no access to files, network, timers or .NET types.

## How delivery works

1. The source receives a message and the engine writes it to the store. Only then is the sender acknowledged (with `response: onReceive`) or processing starts (with `afterProcessing`).
2. The channel filter and transformer run once. A rejected message is stored as filtered, with the reason.
3. Each destination gets its own copy and runs its own filter and transformer.
4. Delivery follows the destination's queue mode:
   - `never`: one attempt; a failure marks the message as errored.
   - `onFailure` (default): one attempt; a transient failure goes to the queue and is retried in order.
   - `always`: every message goes through the queue, so the source never waits for this destination.
5. While a queue holds messages, new ones join the end of it. Order is preserved, which is what most receiving systems require for ADT.
6. An `AR` or `CR` acknowledgement, an HTTP 4xx or an invalid message is a permanent failure: the message is marked as errored and the queue moves on. `AE`, `CE`, timeouts, connection errors, HTTP 408, 429 and 5xx are retried.
7. With `afterProcessing`, the sender receives `AA`, or `AE` naming the destination that failed. With `respondFrom`, it receives that destination's response.

Messages that were stored but not processed when the engine stopped are picked up again at the next start.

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

- `dotnet Switchboard.Server.dll hash-password "secret"` prints a hash for the `Users` list. Without any users, the server creates `admin` with a random password on first start and logs it.
- Roles: **viewer** reads everything; **operator** also starts, stops, sends, reprocesses and retries; **admin** also edits channels, templates and lookups and clears queues.
- API clients send `X-Api-Key`. Every console action has a REST endpoint under `/api`.
- `/metrics` serves Prometheus counters per channel and status, queue depth per destination, channel up/down and seconds since the last message. It carries no message content.
- `/health/live` and `/health/ready` are for load balancers and orchestrators.
- Run it as a Windows service (`sc.exe create Switchboard binPath= "...\Switchboard.Server.exe"`) or a systemd unit; both are supported by the host.
- Back up `data/messages.db` and your configuration repository. Nothing else holds state.

## If you know Mirth Connect

| Mirth Connect | Switchboard |
|---|---|
| Channel, exported as XML | Channel, a JSON file in git |
| Source connector, destination connector | `source`, `destinations[]` |
| Filter, transformer (per source and destination) | `filter`, `transformer` (per channel and per destination) |
| Rule builder, mapper, message builder steps | Filter rules, `set` / `copy` / `map` / `toMap` steps |
| JavaScript steps (Rhino, E4X for HL7) | JavaScript steps (Jint, path API for HL7: `msg.get('PID-5.1')`) |
| `$c`, `$s`, `$r`, `$gc`, `$g`, `$()` | `channelMap`, `sourceMap`, `responseMap`, `globalChannelMap`, `globalMap`, `$()` |
| Code template libraries | `templates/*.js` |
| Channel writer / reader, `router.routeMessage` | `channel` destination and source, `router.routeMessage` |
| Queue on failure / always, retry count and interval | `queue.mode`, `maxRetries`, `retryIntervalSeconds` |
| Respond from | `respondFrom` |
| Dashboard, message browser, reprocess | Console: channels, messages with full-text search, reprocess |
| Data pruner | `storage.retainDays` per channel |

Moving a channel over is mostly mechanical: connectors and rules map one to one. The real work is in E4X scripts, which need rewriting to the path API (`msg['PID']['PID.5']['PID.5.1'].toString()` becomes `msg.get('PID-5.1')`).

## What it does not do (yet)

Be clear about the gaps before you plan a migration:

- No database reader or writer, SFTP, SMTP, DICOM, X12 or web service (SOAP) connectors.
- No clustering. One engine process per set of channels; scale by splitting channels across instances.
- No visual drag-and-drop editor. The console edits JSON with live validation and a test bench.
- No message attachments or per-message encryption at rest. Use disk encryption and metadata-only storage for sensitive feeds.

See [docs/roadmap.md](docs/roadmap.md) for what is planned next.

## Project layout

```
src/Switchboard.Core            HL7 parser, pipeline, connectors, scripting. No ASP.NET dependency.
src/Switchboard.Storage.Sqlite  Message store: SQLite, WAL, FTS5.
src/Switchboard.Server          Host, REST API, auth, metrics, web console (vanilla JS, no build step).
tests/Switchboard.Tests         Unit, pipeline, scripting and in-memory server tests.
samples/config                  Channels, templates and lookups that run out of the box.
docs/                           Architecture, decision records, screenshots.
```

Read [docs/architecture.md](docs/architecture.md) for the message lifecycle, threading model and storage schema, and [docs/adr](docs/adr) for the reasoning behind the main design choices.

## Contributing

Issues and pull requests are welcome. See [CONTRIBUTING.md](CONTRIBUTING.md). Never attach real patient data: the test suite and samples use made-up people only.

## Licence

MIT. See [LICENSE](LICENSE).

Switchboard is an independent project. It is not affiliated with or endorsed by NextGen Healthcare; Mirth is a trademark of its owner and is mentioned here only to describe compatibility of concepts.
