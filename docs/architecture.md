# Architecture

Switchboard is a single process. It hosts channels, stores messages in a local SQLite database, and serves a REST API and a web console. This document covers how a message moves through it, where state lives, and how the parts are wired together.

## Components

```mermaid
flowchart LR
  subgraph Server["Switchboard.Server (ASP.NET Core host)"]
    API["REST API and console"]
    Host["EngineHost: loads config, watches files, deploys"]
    Metrics["/metrics, /health"]
  end
  subgraph Core["Switchboard.Core"]
    Engine["ChannelEngine"]
    Runtime["ChannelRuntime (one per channel)"]
    Dest["DestinationRuntime (one per destination)"]
    Conn["Connectors: MLLP, HTTP, file, channel, script"]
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
  R->>R: parse, channel filter, channel transformer
  R->>D: copy per destination: filter, transformer, encode
  alt queue empty and mode is not "always"
    D->>T: send
    T-->>D: ACK
  else
    D->>DB: status Queued
    D-->>T: later, in order
  end
  D->>DB: destination result
  R->>DB: source result, final status
  alt response = afterProcessing
    R-->>S: AA, or AE naming the failed destination, or respondFrom's response
  end
```

### Status

A message's status is derived from its destinations, with this precedence: **error** over **queued** over **sent** over **filtered**. A message whose channel filter rejects it is **filtered** with no destinations. A message that cannot be parsed is **error** and the sender gets `AR`.

### Recovery

With `response: onReceive`, a message is acknowledged as soon as it is stored. If the process stops before processing finishes, the message stays in the **received** state. On the next start, each channel loads its unprocessed messages and runs them before accepting new ones.

Queued destination records are durable too. A destination's queue worker reads the oldest queued record for its channel and name, so a restart resumes exactly where it stopped.

## Queues and ordering

Each destination has its own queue worker. The invariant is simple: **if a destination has anything queued, a new message for it is queued too**. This keeps delivery in arrival order, which receiving systems need for ADT: an A03 discharge must not overtake the A01 admission it closes.

The queue worker retries the head of the queue at `retryIntervalSeconds`. A permanent failure (AR/CR, HTTP 4xx other than 408 and 429, or an encoding error) marks the head as errored and moves on, so one bad message cannot block a feed forever. With `maxRetries` above zero, a transient failure also gives up after that many attempts.

`always` puts every message through the queue, so a slow receiver never slows the source. `never` makes one attempt and records the outcome.

## Threading

- Each MLLP connection has its own task. Messages on one connection are processed one at a time, in order, because the sender waits for each ACK.
- With `onReceive`, the source hands messages to an in-memory channel, and one processing loop per channel keeps them in order.
- Each destination serialises its own sends. An MLLP destination keeps one connection open and reuses it.
- Writes to SQLite go through one semaphore. Reads use separate connections and run concurrently, which WAL mode allows.

## Storage

SQLite, one file: `data/messages.db`.

| Table | Holds |
|---|---|
| `messages` | One row per received message: channel, times, status, type summary, control id, raw and transformed content, response, maps, script log, filter reason, error |
| `destinations` | One row per message and destination: status, encoded content, response, attempts, next attempt time, error |
| `message_text` | FTS5 index over the raw and transformed content, kept in sync by triggers. Diacritics are folded, so `sahin` finds `Şahin` |
| `events` | Deployments, starts, stops, configuration errors and operator actions |

Searches page by message id (`before=`), so a page costs the same at the millionth message as at the first. The pruner deletes messages older than each channel's `retainDays` in batches of 2000, and never deletes a message that still has queued destinations.

With `storage.storeContent: false`, only metadata is kept: times, status, type, control id and errors. Use it for feeds whose content must not be kept.

## Configuration and deployment

`EngineHost` loads `config/` at startup and watches it. A change is debounced (750 ms) and the folder is reloaded. A channel is redeployed only if its definition changed; unchanged channels keep running and keep their connections. Files that fail to parse or validate are reported and skipped, and a running channel with a broken edit keeps its last good definition.

Validation runs before anything is deployed: ids, duplicate ports and HTTP paths across channels, script syntax, regular expressions, HL7 paths, encodings, `respondFrom` targets, and channel destinations that point at a channel with a channel source.

Saving from the console writes the same files (to a temporary file, then renamed), so the folder stays the source of truth.

## Scripting

Each script runs in a fresh [Jint](https://github.com/sebastienros/jint) engine with a time limit, a memory limit and a recursion limit. Parsed scripts are cached by source text. The engine exposes only the objects listed in the README; there is no CLR interop, file, network or timer access. Code templates are prepended as prepared scripts.

Error messages carry the line number in the user's script, not in the wrapper the engine adds.

## Security

- Sign-in uses an HTTP-only, SameSite=Strict cookie. Passwords are PBKDF2-SHA256 with 210,000 iterations and a per-user salt. Login is rate limited per client address.
- API keys are compared in constant time. Each key has a role.
- Every API route requires authentication unless it opts out. The opt-outs are the console's static files, `/health/*`, `/metrics` and the `/in/*` HTTP sources, which can each require their own key.
- Responses carry a strict Content-Security-Policy, `X-Frame-Options: DENY`, `nosniff` and `no-referrer`.
- Secrets in channel files are referenced as `${env:NAME}` and resolved at send time, so they never need to be committed.
