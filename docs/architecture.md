# Architecture

Switchboard is a single process. It hosts channels, stores messages in a local SQLite database, and serves a REST API and a web console. This document covers how a message moves through it, where state lives, and how the parts are wired together.

## Components

```mermaid
flowchart LR
  subgraph Server["Switchboard.Server (ASP.NET Core host)"]
    API["REST API and console"]
    Host["EngineHost: loads config, watches files, deploys"]
    Metrics["/metrics, /health"]
    AlertSvc["AlertService: evaluates rules on a timer"]
  end
  subgraph Core["Switchboard.Core"]
    Engine["ChannelEngine"]
    Runtime["ChannelRuntime (one per channel)"]
    Dest["DestinationRuntime (one per destination)"]
    Conn["Connectors: MLLP, HTTP, SOAP, DICOM, file, SFTP, FTP, S3, database, SMTP, document, channel, script"]
    Alerts["AlertMonitor: error, queue depth, inactivity rules"]
    Steps["StepRunner: filters and declarative steps"]
    Scripts["ScriptHost: sandboxed JavaScript"]
  end
  Store[("SQLite message store (WAL, FTS5)")]
  Config[/"config/ folder (git)"/]

  Config --> Host --> Engine --> Runtime --> Dest
  Runtime --> Steps & Scripts
  Dest --> Conn
  Runtime & Dest --> Store
  API --> Engine & Store
  AlertSvc --> Alerts --> Engine
  Alerts --> Store
```

`Switchboard.Core` has no ASP.NET Core dependency. It can be embedded in another host, and the pipeline tests run it directly.

## Message lifecycle

```mermaid
sequenceDiagram
  participant S as Sender
  participant Src as Source connector
  participant R as ChannelRuntime
  participant DB as Store
  participant D as Destination (queue)
  participant T as Receiver

  S->>Src: MLLP frame
  Src->>R: ReceiveAsync
  R->>DB: insert (status Received, raw content)
  alt response = onReceive
    R-->>S: AA (message is durable)
  end
  R->>R: preprocessor, parse, channel filter, channel transformer, metadata columns
  R->>D: copy per destination: filter, transformer, encode
  alt queue empty and mode is not "always"
    D->>T: send
    T-->>D: ACK
  else
    D->>DB: status Queued
    D-->>T: later, in order
  end
  D->>D: response transformer on the reply
  D->>DB: destination result
  R->>R: postprocessor
  R->>DB: source result, final status
  alt response = afterProcessing
    R-->>S: AA, or AE naming the failed destination, or respondFrom's response
  end
```

### Status

A message's status is derived from its destinations, with this precedence: **error** over **queued** over **sent** over **filtered**. A message whose channel filter rejects it is **filtered** with no destinations. A message that cannot be parsed is **error** and the sender gets `AR`.

### Batches

A source with a `batch` setting splits the payload before anything is stored. Each part then goes through the lifecycle above as a message of its own, one after the other on the same task, so parts keep their order in every destination queue; they share a `batchId` in their metadata and sourceMap. The sender gets one response: the first failed part's, or else the last part's. A payload that cannot be split is stored whole as one errored message. See [data-types.md](data-types.md).

### Recovery

With `response: onReceive`, a message is acknowledged as soon as it is stored. If the process stops before processing finishes, the message stays in the **received** state. On the next start, each channel loads its unprocessed messages and runs them before accepting new ones.

Queued destination records are durable too. A destination's queue worker reads the oldest queued record for its channel and name, so a restart resumes exactly where it stopped.

## Queues and ordering

Each destination has its own queue worker. The invariant is simple: **if a destination has anything queued, a new message for it is queued too**. This keeps delivery in arrival order, which receiving systems need for ADT: an A03 discharge must not overtake the A01 admission it closes.

The queue worker retries the head of the queue at `retryIntervalSeconds`. A permanent failure (AR/CR, HTTP 4xx other than 408 and 429, or an encoding error) marks the head as errored and moves on, so one bad message cannot block a feed forever. With `maxRetries` above zero, a transient failure also gives up after that many attempts.

`always` puts every message through the queue, so a slow receiver never slows the source. `never` makes one attempt and records the outcome.

Where order does not matter (results copied to an archive, notifications), `queue.rotate` lets later messages pass a failing one: the worker takes the entry due soonest rather than the oldest, so a message that failed waits for its retry while the rest go out. New messages still join the queue behind it, and a chain of `waitForPrevious` destinations cannot rotate.

### Destination chains

Destinations always run in list order, and each one's filter and transformer see the replies of the destinations before it in `responseMap`. What `waitForPrevious: true` adds is what happens when the destination before it is queued (queue mode `always`, or a failed first attempt under `onFailure`):

- Without it, the destination goes ahead at once. Its filter and transformer run without the earlier reply.
- With it, the destination's record is stored as queued and marked as waiting, holding the channel's transformed message and its channel map. The destination's queue worker leaves the head alone while the destination before it (the nearest one that is not disabled) is still queued. Once that one is sent, filtered or errored, the worker runs the filter and transformer with the replies of every earlier destination that was sent, then delivers as usual. A destination in queue mode `never` still gets one attempt.
- When the destination before it is sent or fails at once, the waiting destination runs straight after it, as without the option.

A waiting head is the head of that destination's FIFO queue, so later messages for the destination queue behind it and order is kept. A chain can be longer than two: each link waits for the one before it. The first destination cannot wait.

## Threading

- Each MLLP connection has its own task. Messages on one connection are processed one at a time, in order, because the sender waits for each ACK.
- With `onReceive`, the source hands messages to an in-memory channel, and one processing loop per channel keeps them in order (`processingThreads` loops when it is set).
- `processingThreads` (1 to 64, default 1) is a per-channel semaphore around processing. With more than one slot, messages from the source (from several connections, or queued with `onReceive`) are parsed, filtered, transformed and stored side by side, and can be at different destinations at the same time. What stays ordered: each destination sends one message at a time, and its queue is FIFO in the order messages reached the destination. What no longer holds: two messages can reach a destination in the opposite order to their arrival, and responses can finish out of order. A batch takes one slot for all its parts, so parts stay in order. Messages routed from another channel (`router.routeMessage`, channel destinations) do not take a slot, so two channels routing to each other cannot deadlock.
- Each destination serialises its own sends. An MLLP destination keeps one connection open and reuses it.
- Writes to SQLite go through one semaphore. Reads use separate connections and run concurrently, which WAL mode allows.

## Storage

SQLite, one file: `data/messages.db`.

| Table | Holds |
|---|---|
| `messages` | One row per received message: channel, times, status, type summary, control id, raw and transformed content, response, maps, script log, filter reason, error, custom metadata (JSON, queried with `json_extract`) |
| `destinations` | One row per message and destination: status, encoded content, response, attempts, next attempt time, error, and whether a queued record waits for the destination before it |
| `message_text` | FTS5 index over the raw and transformed content, kept in sync by triggers. Diacritics are folded, so `sahin` finds `Şahin` |
| `events` | Deployments, starts, stops, configuration errors and operator actions |
| `statistics_resets` | One row per channel (destination empty) or destination whose counts were reset: the last message id at the time and when it happened |

With `Switchboard:Encryption:Key` set, the content columns (raw, transformed, response, maps, script log, and the destinations' encoded content, response and queued map) are encrypted with AES-256-GCM inside the store and left out of `message_text`; see [data-protection.md](data-protection.md).

The schema carries a version (`PRAGMA user_version`) and migrates in place at startup; version 2 added the metadata column, version 3 the `waiting` column of `destinations`.

Attachments are files next to the store: `data/attachments/<channel>/<message id>/`, with one `.dat` file per attachment and an `index.json` listing their ids, media types and sizes (written last, so a half-written folder has no index). Attachment content is sealed like message content: encrypted when a key is set. The pruner deletes a message's attachment folder once the message or its content is gone; reprocessing copies the attachments to the new message.

Searches page by message id (`before=`), so a page costs the same at the millionth message as at the first. The pruner runs every `PruneIntervalMinutes` (60 by default). It first clears the content of messages older than a channel's `retainContentDays` (raw, transformed, responses, maps, logs and encoded payloads go; status, summary, errors, timings and metadata columns stay, and the full-text triggers drop the search text), then deletes messages older than `retainDays`, both in batches of 2000. It never touches a message that still has queued destinations, and with `keepErrors` it leaves messages that failed, on the source or on any delivery, whole until they are reprocessed or removed. `EventRetainDays` (0 by default, which keeps them) deletes engine events older than that many days.

Besides full-text search, the browser filters on error text (the message's or any delivery's), on a destination and its delivery status, on where the text is looked for (received or transformed content through the full-text index, or responses matched as plain text, which misses encrypted rows) and on the size of the received content in stored characters. Reprocessing with `overwrite` resets the message row under the same id (status, transformed content, response, maps, log and metadata) and deletes only the delivery records of the destinations it runs again, in one transaction. Removing deletes the message row, whose delivery records and full-text entries go with it, and the attachment folder; rows that are still `Received` or have a queued delivery are skipped so no worker loses the row it is processing.

With `storage.storeContent: false`, only metadata is kept: times, status, type, control id and errors. Use it for feeds whose content must not be kept.

## Statistics

The counts in the console are computed from the store rather than kept in memory, so they survive restarts. Resetting them (Mirth's "Clear statistics") deletes nothing: it records a baseline in `statistics_resets`, the highest message id at that moment, read and written inside the store's write lock so no message falls between the two. A channel's current counts cover its messages with a higher id; the lifetime totals cover every stored message, and both come from the same pass over `messages`. A channel reset also resets its destinations and drops their own, older baselines, so a destination baseline, when there is one, is always the newer and wins. Resetting every channel writes a channel baseline for each channel with stored messages.

Consequences worth knowing: a message received before the reset but delivered after it is counted in the lifetime totals only; a message reprocessed under its own id keeps its original id and so its side of the baseline; pruned messages leave both the current counts and the lifetime totals, which therefore mean "stored", not "ever received". Queued is the live queue depth and is never reset. `/metrics` exports the lifetime totals, because a Prometheus counter that goes down reads as a process restart.

## Live connector status

Every source and destination of a running channel has a `ConnectorActivity`: counters and flags the runtime and the connectors update as things happen, kept in memory only. The state is derived from them rather than set, so two connections or overlapping sends cannot leave it wrong when they end in a different order than they began. From highest precedence: **Waiting for response** (an MLLP sender wrote a message and waits for the ACK), **Sending**, **Receiving** (a message is being stored and processed), **Polling**, **Error** (the last send, poll or connection attempt failed; cleared by the next success), **Queued** (the destination's queue depth, read from the store), **Connected (n connections)**, **Listening**, **Idle**. Each state carries the time it began.

Who reports what: the runtime wraps every send (sending, finished, failed with the retry class) and every received message; MLLP listeners and clients report connections and their peers, the MLLP sender its connection and the wait for the ACK, the DICOM listener its associations, the HTTP source its listener, and the file, SFTP, FTP, S3, database and JavaScript readers each poll with the number of messages the channel took. Connectors that report nothing still show sending, receiving and errors from the runtime.

The same events (listening, closed, connected and disconnected with the peer, poll started and finished, send started, finished and failed) go into a per-channel connection log of the last 200, newest first, which starts again with each deployment. It never holds message content: a failed send is logged as "will retry" or "will not retry" without the error text, because a receiver's rejection can quote the message; the destination's last error, shown to the same readers, carries it. The states are part of the channel status (`sourceConnection`, `destinations[].connection` in `/api/dashboard` and `/api/channels/{id}`), and the log is at `/api/channels/{id}/connections`. The console polls both every few seconds; there is no push channel.

## Configuration and deployment

`EngineHost` loads `config/` at startup and watches it. A change is debounced (750 ms) and the folder is reloaded. A channel is redeployed only if its definition changed; unchanged channels keep running and keep their connections. Files that fail to parse or validate are reported and skipped, and a running channel with a broken edit keeps its last good definition. Channels are deployed in `dependsOn` order (dependencies first, otherwise file order) and stopped in the reverse order at shutdown. A channel that was started or paused before a redeploy comes back the same way, so an edit never reopens a listener an operator paused; any other channel takes its `initialState` if it is enabled.

Validation runs before anything is deployed: ids, duplicate ports and HTTP paths across channels, listener ports that are the server's own, script syntax, regular expressions, HL7, X12 and delimited paths, delimited settings, batch settings, encodings, `respondFrom` targets, and channel destinations that point at a channel with a channel source.

Saving from the console writes the same files (to a temporary file, then renamed), so the folder stays the source of truth.

## Connectors and failure classes

Every destination connector maps its failures onto two classes, and the queue acts on the class, not the connector:

| Connector | Retried (transient) | Reported on the message (permanent) |
|---|---|---|
| MLLP | connection refused or dropped, timeout, `AE`/`CE` | `AR`/`CR`, message that cannot be encoded |
| HTTP | timeout, connection error, 408, 429, 5xx | other 4xx |
| Database | cannot connect, errors the driver marks transient (deadlock, failover) | constraint violations, syntax errors |
| SFTP | connection, authentication, host key mismatch, missing directory or permission | file name that leaves the target directory |
| FTP, FTPS | connection, login, untrusted certificate, server refusals (missing directory, permission, disk full) | file name that leaves the target directory |
| S3 | connection, timeout, missing credentials, 403, 404, 408, 429, 5xx | other 4xx (malformed request), key that leaves the prefix |
| SMTP | connection, TLS, authentication, 4xx replies | 5xx replies (unknown recipient), invalid addresses |
| DICOM | connection, timeout, refused association, Out of Resources (A7xx), Processing Failure (0110), Resource Limitation (0213) | other failure statuses (SOP class not supported, data set does not match), a message without a DICOM object |
| Document | disk errors (missing permission, disk full) | file name that leaves the target directory |

An exception a connector does not classify is treated as transient and logged, so an unexpected driver error leaves the message in the queue instead of stopping the channel.

Pollers (file, SFTP, FTP, S3, database) only complete a unit of work (move or delete the file or object, run `afterRead` on the row) after the channel has stored every message from it. A crash in between reads it again rather than losing it.

## Alerts

`AlertMonitor` runs every `AlertCheckSeconds` (30 by default). It reads errors since its last check from the store, queue depths from the running destinations and the last received time per channel, then applies each rule's channel selection, active hours and throttle. Errors inside a throttle window accumulate and go out as one notice. Notices are delivered by every action of the rule independently; a failing webhook does not stop the e-mail. The last 200 notices and their delivery results are kept in memory for the console and written to the event log.

## Scripting

Each script runs in a fresh [Jint](https://github.com/sebastienros/jint) engine with a time limit, a memory limit and a recursion limit. Parsed scripts are cached by source text. The engine exposes only the objects listed in the README; there is no CLR interop, file, network or timer access. Code templates are prepended as prepared scripts.

`config/configuration.json` (the configuration map) and `config/global/*.js` (global scripts) are loaded with the rest of the folder. An invalid configuration map keeps the previous values and is reported on the dashboard; a global script that does not parse is left out and reported. Global scripts run around the channel's: deploy and preprocessor first, undeploy and postprocessor last. For a channel that replies from its postprocessor, the global postprocessor's return value is used only when the channel's returned nothing.

Error messages carry the line number in the user's script, not in the wrapper the engine adds.

## Security

- Sign-in uses an HTTP-only, SameSite=Strict cookie. Passwords are PBKDF2-SHA256 with 210,000 iterations and a per-user salt. Login is rate limited per client address.
- API keys are compared in constant time. Each key has a role.
- Users are stored in `data/users.json` next to read-only users from the configuration; OpenID Connect sign-in maps a provider claim to a role. The cookie carries a security stamp that is checked against the user list on every request, so disabling a user or resetting a password ends their sessions immediately.
- An append-only audit trail in its own SQLite file (`data/audit.db`) records sign-ins, content views, exports and changes. See [identity.md](identity.md).
- Every API route requires authentication unless it opts out. The opt-outs are the console's static files, `/health/*`, `/metrics` and the `/in/*` HTTP and SOAP sources, which can each require their own API key, Basic credentials or bearer tokens. An HTTP source with a port of its own runs a separate Kestrel host that serves only that channel's context path, never the console or the API.
- Responses carry a strict Content-Security-Policy, `X-Frame-Options: DENY`, `nosniff` and `no-referrer`.
- Message content can be encrypted at rest, and patient fields are masked server-side for chosen roles ([data-protection.md](data-protection.md)).
- Secrets in channel files are referenced as `${env:NAME}` and resolved at send time, so they never need to be committed.
