# Benchmarks

Two tools measure Switchboard, and both live in the repository so anyone can rerun them:

- `tools/Switchboard.Bench` drives a real channel end to end over MLLP and reports throughput and ACK latency.
- `tools/Switchboard.Bench.Micro` uses BenchmarkDotNet to time the HL7 codec and MLLP framing in isolation.

The numbers below come from one laptop and are meant to show the order of magnitude and where the time goes, not to promise capacity on your hardware. Rerun the tools on the machine you plan to deploy on.

## What the end-to-end benchmark does

One process hosts everything:

1. A fresh SQLite store in a temporary folder, with the same schema, WAL mode and settings the server uses.
2. A channel engine with one channel: an MLLP source on a free loopback port, `response: afterProcessing`, and an MLLP destination.
3. A small MLLP receiver standing in for the EMR. It parses each message and answers `AA`.
4. N client connections. Each sends a synthetic ADT message (seven segments, about 540 bytes, different patient and control id every time), waits for the ACK, and sends the next. This is how real senders behave: one message in flight per connection.

Warm-up messages are sent first and not measured, so JIT compilation, the script cache, the SQLite page cache and the connection pool are warm. Latency is measured on the client with `Stopwatch` timestamps, from just before the frame is written to just after the ACK has been read. Percentiles come from every sample, sorted, by nearest rank. Throughput is measured messages divided by the time from the first measured send to the last ACK.

The scenarios build on each other, so the difference between two results is the cost of what was added:

| Scenario | Channel |
|---|---|
| `passthrough` | No filter, no steps. Store, send to the receiver, ACK. |
| `transform` | A two-rule filter (`MSH-9.1 equals ADT`, `MSH-9.2 in [A01, A02, A03, A08]`), `map`, `set`, `copy` and `toMap` steps, and a metadata column (`mrn`). |
| `transform+script` | `transform` plus a JavaScript step that reads and rewrites the patient name and writes to `channelMap`. |
| `queued` | `transform+script` with the destination in `queue.mode: always`. The ACK is sent once the message is stored and queued; a background worker delivers it. `drain s` is the time until the receiver has every message. |

Every message passes the filter, so every message reaches the receiver. The tool exits with code 1 if any ACK is not `AA` or the receiver did not get every message.

## How to run it

```bash
# the four scenarios, 20,000 measured messages each, 4 connections
dotnet run -c Release --project tools/Switchboard.Bench -- --scenario all

# one scenario, other settings, machine-readable output
dotnet run -c Release --project tools/Switchboard.Bench -- --scenario transform+script --connections 16 --messages 50000 --json

# micro-benchmarks (about 11 minutes for all of them)
dotnet run -c Release --project tools/Switchboard.Bench.Micro -- --filter '*' --inProcess
```

Options: `--messages` (default 20000), `--connections` (1 to 100, default 4), `--warmup` (default 2000), `--scenario` (`passthrough`, `transform`, `transform+script`, `queued` or `all`; default `transform+script`) and `--json`. Always use `-c Release`; a Debug build prints a warning.

`--inProcess` runs the micro-benchmarks inside the launching process. Without it, BenchmarkDotNet builds a separate project per job, and on the machine below that build failed to copy its app host. In-process runs still measure optimised Release code on the same runtime.

## Machine

| | |
|---|---|
| CPU | 13th Gen Intel Core i9-13900H, 14 cores (6 performance, 8 efficiency), 20 logical processors, 2.6 GHz base |
| Memory | 31.6 GB |
| Disk | NVMe SSD (the temporary folder, where the store is created) |
| OS | Windows 11 Home 10.0.26300, x64 |
| .NET | SDK 10.0.404, runtime 10.0.15, server GC |
| Power | Laptop on mains power |

The machine was not idle. Other builds and test runs were going on at the same time (processor load was around 30 % before the runs started), and antivirus real-time scanning was on. Both add noise, and the spread between runs below reflects it.

## Results

Three consecutive runs of `dotnet run -c Release --project tools/Switchboard.Bench -- --scenario all` (20,000 measured messages after 2,000 warm-up messages, 4 connections). Latency is in milliseconds.

| Run | Scenario | msg/s | p50 | p95 | p99 | max | errors | drain s |
|---|---|--:|--:|--:|--:|--:|--:|--:|
| 1 | passthrough | 375 | 6.95 | 26.85 | 41.90 | 1321.58 | 0 | |
| 1 | transform | 342 | 7.92 | 28.14 | 37.33 | 1778.42 | 0 | |
| 1 | transform+script | 464 | 5.79 | 22.68 | 32.76 | 1049.28 | 0 | |
| 1 | queued | 336 | 8.00 | 31.44 | 42.98 | 1101.72 | 0 | 76.38 |
| 2 | passthrough | 379 | 7.24 | 26.68 | 39.80 | 578.17 | 0 | |
| 2 | transform | 437 | 5.20 | 20.32 | 31.74 | 1641.91 | 0 | |
| 2 | transform+script | 409 | 6.28 | 24.59 | 40.44 | 1199.05 | 0 | |
| 2 | queued | 285 | 9.70 | 35.25 | 47.81 | 1173.29 | 0 | 80.85 |
| 3 | passthrough | 316 | 8.72 | 31.21 | 47.71 | 956.24 | 0 | |
| 3 | transform | 340 | 8.39 | 29.66 | 43.14 | 1115.94 | 0 | |
| 3 | transform+script | 323 | 8.19 | 29.49 | 43.17 | 1530.75 | 0 | |
| 3 | queued | 337 | 7.27 | 27.62 | 39.30 | 2621.68 | 0 | 75.12 |

With a different number of connections (`--scenario transform+script --connections N`, one run each):

| Connections | msg/s | p50 | p95 | p99 | max |
|--:|--:|--:|--:|--:|--:|
| 1 | 296 | 2.15 | 5.46 | 24.18 | 1471.79 |
| 4 | 323 to 464 (table above) | 5.79 to 8.19 | 22.68 to 29.49 | 32.76 to 43.17 | 1049.28 to 1530.75 |
| 16 | 360 | 35.53 | 71.21 | 157.75 | 1882.89 |

Micro-benchmarks (BenchmarkDotNet 0.15.8, in-process, default job):

| Operation | Mean | Allocated |
|---|--:|--:|
| Parse ADT (7 segments, about 540 bytes) | 2.59 µs | 6,936 B |
| Parse ORU (23 segments) | 6.08 µs | 18,600 B |
| Encode an unchanged message | 1.25 µs | 4,112 B |
| Get `PID-5.1` | 74 ns | 32 B |
| Get `PID-3[2].1` | 84 ns | 104 B |
| Set `PV1-3.9` | 293 ns | 648 B |
| Parse, set three fields, encode | 4.18 µs | 12,616 B |
| Build an ACK | 2.20 µs | 4,088 B |
| MLLP: frame an ADT message | 217 ns | 1.11 KB |
| MLLP: read a framed ADT message from a buffered stream | 31.7 µs | 5.3 KB |

## Reading the numbers

**One channel handled roughly 300 to 460 messages per second** on this laptop, with every message and every delivery stored in SQLite and full-text indexed before the sender got its ACK. That is about 1.1 to 1.6 million messages an hour from a single channel, which is more than most hospital feeds carry at peak. Median ACK latency was 5 to 10 ms with four senders and about 2 ms with one.

**The store sets the pace, not the pipeline.** The filter, four declarative steps and a JavaScript step made no difference that stands out from the run-to-run noise: `transform+script` was both the fastest and the slowest scenario in different runs. Parsing, path access and encoding together cost a few microseconds per message, while each message takes three write transactions (store the raw message, record the delivery, complete the message) plus a queue depth read, all through one writer. Full-text indexing is a large part of each write: in a separate ad hoc test on the same machine, not part of the tools, inserting a row of about 800 bytes into a table with the FTS5 trigger took about three times as long as into the same table without it (roughly 300 µs against 100 µs).

**More connections add latency, not throughput.** Going from 1 to 4 to 16 connections raised throughput only slightly while the median latency grew from 2 ms to 35 ms, because writes are serialised. Senders queue behind the writer instead of overloading it.

**The queue costs delivery throughput.** In `queued` the sender is acknowledged as soon as the message is stored and queued, but the queue worker then competes with the inbound messages for the same writer and reads its next message back from the store. Delivery finished 75 to 81 seconds after the first message, about 247 to 266 messages per second, against 285 to 337 acknowledged per second.

**Maximum latency is not representative here.** Every run had a few pauses of 0.5 to 2.6 seconds. They also appeared in an ad hoc single-threaded loop that only called the store (including on plain reads), so they come from the environment (file system, antivirus scanning, other work on the machine) rather than from lock contention in the engine. On this machine p99 is the more useful tail figure; measure max on a quiet server.

**Reading an MLLP frame costs more than parsing the message.** `Mllp.ReadAsync` reads one byte per call through a `BufferedStream`, about 58 ns per byte, so a 540-byte frame takes about 32 µs against 2.6 µs to parse it. It is a few percent of a message's time today, so it was left alone; once the store gets faster it is the obvious next thing to change.

## Caveats

- **Single process, loopback network.** Sender, engine and receiver share one process and its CPUs and thread pool, and talk over 127.0.0.1. There is no network latency, and the clients and receiver take CPU time from the engine.
- **SQLite on a local SSD.** The store is a fresh database in the temporary folder. A larger database, a slower disk or a network share will behave differently. The database grows as the run goes on (about 50 MB for 20,000 messages), so longer runs write into a larger file.
- **Durability settings.** The store uses WAL mode with `synchronous = NORMAL`, as the server does. Each commit is written to the WAL before the ACK is sent, so a crash of the Switchboard process loses nothing that was acknowledged. The WAL is only flushed to the disk at checkpoints, so a power cut or an operating system crash can lose the last transactions before a checkpoint. `synchronous = FULL` would flush on every commit and lower throughput; it is not configurable today.
- **Content stored and indexed.** Every scenario stores the full message and its transformed and encoded forms, and indexes them for full-text search. A channel with `storage.storeContent: false` does less work per message; none of the numbers above use it.
- **Server GC.** The benchmark uses server garbage collection, like the ASP.NET Core host.
- **A busy laptop.** See the notes under Machine. Results on a dedicated server will differ in both directions: fewer interruptions, but often slower single-thread performance and storage than a recent laptop.
