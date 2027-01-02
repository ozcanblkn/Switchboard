# Observability

Switchboard reports what it does in three ways:

- The **message store and console** show every message, stage and delivery attempt. This is the record of truth.
- The **Prometheus endpoint** `/metrics` serves totals by channel and status, queue depth, channel state and time since the last message. The totals come from the store, so they survive restarts. This endpoint is always on.
- **OpenTelemetry** traces and metrics, described here, show where time goes and how a message travels through channels and other systems. They use the same trace as the application that sent the message and the one that receives it.

## Turning it on

```jsonc
{
  "Switchboard": {
    "Telemetry": {
      "Enabled": true,
      "OtlpEndpoint": "http://localhost:4317",
      "ServiceName": "switchboard",
      "TraceUrlTemplate": "http://localhost:16686/trace/{traceId}"
    }
  }
}
```

| Setting | Default | Meaning |
|---|---|---|
| `Enabled` | `false` | Registers the OpenTelemetry SDK with the OTLP exporter, ASP.NET Core and HttpClient instrumentation. |
| `OtlpEndpoint` | exporter default | An OTLP/gRPC endpoint, usually a collector, as an http or https URL; the server refuses to start with anything else. When it is empty, the standard `OTEL_EXPORTER_OTLP_*` environment variables apply, and so does `OTEL_EXPORTER_OTLP_PROTOCOL` for OTLP over HTTP. |
| `ServiceName` | `switchboard` | `service.name` on every span and metric. Give each instance its own name if you run several. |
| `TraceUrlTemplate` | none | Turns the trace id in the console's message detail into a link. `{traceId}` is replaced. This setting works even when `Enabled` is false, for example when another process exports the traces. |

The same settings work as environment variables (`Switchboard__Telemetry__Enabled=true`). Other standard SDK variables, such as `OTEL_METRIC_EXPORT_INTERVAL`, are honoured too.

### Cost when it is off

The pipeline is instrumented with `System.Diagnostics.ActivitySource` and `Meter`, both named `Switchboard`. The core library does not reference any OpenTelemetry package. While nothing listens, `StartActivity` returns null and every span helper returns straight away. Counters and histograms check for a listener before they record anything, and the source map is stored unchanged. The only work left is a few null checks and a stopwatch read per message.

## Traces

### Span model

```
POST /in/{**path}                      ASP.NET Core (HTTP and SOAP sources)
└─ receive adt-in                      one per received message
   ├─ transform source                 source filter and transformer
   ├─ transform emr                    destination filter and transformer
   ├─ send emr                         one per send attempt
   ├─ transform archive
   └─ send archive                     a channel destination...
      └─ receive adt-archive           ...continues the trace in the next channel
         └─ ...
```

- **receive {channel}** (server) covers storing the message and, unless the source acknowledges on receipt, the whole pipeline. It carries the message id, data type, message type and control id. Its final status is `switchboard.message.status`. When processing fails, the span status is *error* and its description gives the reason, such as the script error or a destination's failure.
- **process {channel}** replaces the pipeline part for sources that acknowledge on receipt (`"response": "onReceive"`). The message is processed later by the channel's worker, so this span is a child of the receive span, which has already ended.
- **transform source** and **transform {destination}** cover a filter and its transformer. `switchboard.filter.accepted` and `switchboard.filter.reason` show the decision. A script or step error sets the span status to *error*.
- **send {destination}** (client) covers one attempt, including the response transformer. It records the connector type, the attempt number and the outcome: `ok`, `transient` (the message may be retried) or `permanent`.

### Across channels

A channel destination and `router.routeMessage` call the next channel in the same async flow. The downstream **receive** span is therefore a child of the **send** span (or of the **transform** span, for a script), and the whole route is one trace.

### Queued retries

A send from a destination's queue runs on the queue worker, possibly hours after the message arrived. It starts **its own trace** with a span link back to the message's receive span, so a retry does not stretch the original trace over hours. It carries `switchboard.send.queued = true` and the attempt number. Trace viewers such as Jaeger show the link as a reference you can follow.

To find the message's span, the worker reads the message's source map from the store, once per queued attempt and only while telemetry is on. Inline sends need no extra read.

### W3C trace context

- **HTTP sources** continue the caller's `traceparent`. With telemetry on, the ASP.NET Core span does this and the message span becomes its child. Without a request span, the endpoint reads the header itself.
- **HTTP destinations** send `traceparent` for the current send span (or for the HttpClient span under it, when HttpClient instrumentation is on). This comes from .NET's built-in propagation in `HttpClient`, and a test covers it.
- MLLP has no header for trace context, so MLLP messages start a new trace. So do messages from file, SFTP, FTP, S3, database and polling script sources, even when the channel was deployed from an API request.

### Trace id in the source map

Each traced message has `traceId` and `spanId` in its source map. They are stored with the message, shown in the console and visible to scripts as `sourceMap.get('traceId')`. The console's message detail shows a **Trace** row, which links to `TraceUrlTemplate` when that is set. Reprocessing a message starts a new trace that links to the original message's span.

### Attributes

| Attribute | On | Example |
|---|---|---|
| `switchboard.channel.id` | all Switchboard spans except transform | `adt-in` |
| `switchboard.message.id` | receive, process, send | `1042` |
| `switchboard.message.data_type` | receive, process | `hl7v2` |
| `switchboard.message.type` | receive, process | `ADT^A01` (the root element for XML, the data type otherwise) |
| `switchboard.message.control_id` | receive, process | `MSG00017` |
| `switchboard.message.status` | receive, process | `sent`, `queued`, `filtered`, `error`, `received` |
| `switchboard.stage` | transform | `source`, `destination` |
| `switchboard.filter.accepted`, `switchboard.filter.reason` | transform | `false`, `Rule 1 failed: MSH-9.1 = 'ORU'` |
| `switchboard.destination.name` | transform, send | `emr` |
| `switchboard.destination.type` | send | `mllp`, `http`, `channel`, `script`... |
| `switchboard.send.attempt` | send | `1` |
| `switchboard.send.outcome` | send | `ok`, `transient`, `permanent` |
| `switchboard.send.queued` | send | `true` for attempts from the queue |

Spans carry no message content or map values. Status descriptions and filter reasons use the same text the console shows. A script writes its own errors and filter reasons, so keep patient data out of them as you would in the console.

## Metrics

The OpenTelemetry metrics come from the `Switchboard` meter. ASP.NET Core and HttpClient metrics are exported as well.

| Instrument | Type | Unit | Attributes | Counts |
|---|---|---|---|---|
| `switchboard.messages.received` | counter | `{message}` | channel | messages a source accepted |
| `switchboard.messages.filtered` | counter | `{message}` | channel | messages the source filter rejected |
| `switchboard.messages.sent` | counter | `{message}` | channel, destination | successful deliveries, inline or from a queue |
| `switchboard.messages.errored` | counter | `{message}` | channel, destination when it applies | source-side failures (no destination attribute) and deliveries that failed for good; a transient failure that waits in the queue is not counted |
| `switchboard.message.duration` | histogram | `s` | channel, status | receipt to the stored result of the source side and all inline destinations |
| `switchboard.send.duration` | histogram | `s` | channel, destination, outcome | one send attempt |
| `switchboard.destination.queue_depth` | observable gauge | `{message}` | channel, destination | queued messages, read from the store at collection time |

In Prometheus, with OTLP ingestion, these become `switchboard_messages_received_total`, `switchboard_message_duration_seconds_bucket`, `switchboard_destination_queue_depth` and so on. The attributes become labels such as `switchboard_channel_id`. They do not clash with the scraped `/metrics` families, which use the labels `channel` and `destination` under the job `switchboard`.

## Local stack

`deploy/observability/docker-compose.yml` runs:

| Service | Image | Port | Role |
|---|---|---|---|
| collector | `otel/opentelemetry-collector:0.120.0` | 4317 (gRPC), 4318 (HTTP) | receives OTLP from Switchboard and sends traces to Jaeger and metrics to Prometheus |
| jaeger | `jaegertracing/jaeger:2.5.0` | 16686 | trace storage (in memory) and UI |
| prometheus | `prom/prometheus:v3.2.1` | 9090 | scrapes `/metrics` and accepts OTLP metrics (`--web.enable-otlp-receiver`) |
| grafana | `grafana/grafana:11.5.2` | 3000 | provisioned Prometheus and Jaeger data sources and the *Switchboard* dashboard; anonymous users can view |

```bash
docker compose -f deploy/observability/docker-compose.yml up -d

Switchboard__Telemetry__Enabled=true \
Switchboard__Telemetry__OtlpEndpoint=http://localhost:4317 \
Switchboard__Telemetry__TraceUrlTemplate='http://localhost:16686/trace/{traceId}' \
dotnet run --project src/Switchboard.Server
```

Prometheus scrapes `host.docker.internal:8080`. Change the target in `deploy/observability/prometheus.yml` if Switchboard listens elsewhere. You can move the host ports with `OTLP_GRPC_PORT`, `OTLP_HTTP_PORT`, `JAEGER_PORT`, `PROMETHEUS_PORT` and `GRAFANA_PORT`.

The dashboard has stat panels for messages received and errors in the selected range, messages queued now and channels that are not started. Its charts show throughput and errors per channel, queue depth per destination, 95th-percentile processing latency per channel, 95th-percentile send latency per destination, and seconds since each channel's last message. Throughput, errors, queue depth and channel state come from the scraped `/metrics`, so they also work without OTLP. The two latency charts need the OpenTelemetry histograms.

### What was verified

The stack was started with Docker Compose under its own project name. Switchboard ran on the host with telemetry pointed at the collector, and HL7 messages were posted to an HTTP source with a `traceparent` header. The results:

- Jaeger returned the caller's trace with the ASP.NET Core request span, `receive`, `transform` and `send` spans, and the downstream channel's `receive` span in the same trace.
- Prometheus showed the scrape target as up and held both the scraped families and the OTLP families, including the duration histograms.
- Grafana reported healthy, with the data sources and the dashboard provisioned. The dashboard's queries returned data through the Grafana data source proxy.
