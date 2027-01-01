# Changelog

All notable changes to this project are documented here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the project uses [semantic versioning](https://semver.org/).

## [0.1.0] - 2027-01-01

First public release.

### Added

- Channel engine with MLLP, HTTP, file, channel and JavaScript sources and destinations.
- HL7 v2, JSON, XML and raw data types.
- Declarative filters and transformer steps, and sandboxed JavaScript with code templates and lookup tables.
- Per-destination queues: `never`, `onFailure`, `always`; strict FIFO; retry interval and limit; AR/AE classification.
- SQLite message store with full-text search, reprocess and per-channel retention.
- Configuration folder with validation and hot reload.
- Web console: channels, patch bay view, message browser with HL7 field inspector, JSON editor with live validation, test bench, events, templates and lookups.
- REST API, cookie and API key authentication, viewer / operator / admin roles.
- Prometheus metrics, health checks, Docker image, Windows service and systemd support.
