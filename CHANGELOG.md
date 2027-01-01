# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [semantic versioning](https://semver.org/).

## [Unreleased]

### Added

- Public read-only demo mode (`Switchboard:Demo`): anonymous visitors signed in as a viewer, per-address rate limits, capped search pages and downloads, retention forced to `ResetHours`, a console banner, and a Docker Compose and Caddy deployment kit in `deploy/demo`. See docs/demo.md.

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
