# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [semantic versioning](https://semver.org/).

## [Unreleased]

### Added

- Mirth Connect channel importer: the `import-mirth` command, `POST /api/import/mirth` (preview) and `/api/import/mirth/save`, and an Import from Mirth dialog on the dashboard. Converts connectors, queues, responses, rule builder rules, mapper and message builder steps and channel scripts, rewrites common E4X to the path API, and reports what needs manual work. See docs/migrating-from-mirth.md.
- OpenTelemetry traces and metrics: a span per message with child spans for each stage and send attempt, trace context carried across channels and HTTP, pipeline counters and histograms, OTLP export, trace links in the console, and a Jaeger, Prometheus and Grafana stack in `deploy/observability`.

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
