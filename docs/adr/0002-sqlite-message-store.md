# 2. SQLite as the message store

Date: 2027-01-01. Status: accepted.

## Context

Every message and delivery attempt must be stored before it is acknowledged, searchable for weeks, and pruned automatically. Many hospitals run interfaces on one Windows server with no database administrator; adding PostgreSQL or SQL Server to run an interface engine is a real cost.

## Decision

Use SQLite in WAL mode, one file, through `Microsoft.Data.Sqlite`. Writes are serialised in the process; reads run concurrently. Full-text search uses FTS5 with an external-content table kept in sync by triggers. The store sits behind `IMessageStore`, so another backend can be added without touching the pipeline.

## Consequences

- Nothing to install, one file to back up, and the same setup in development, tests and production.
- Write throughput is bounded by one writer. Each message costs a few small transactions. That is ample for typical hospital feeds, and a busier site can split channels across instances.
- Only one process may own the database. Switchboard is not clustered (see the README).
