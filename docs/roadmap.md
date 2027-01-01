# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing.

- **Database connectors**: reader (polling query) and writer (parameterised statements) for SQL Server and PostgreSQL.
- **SFTP** source and destination.
- **Batch and split**: split HL7 batches and JSON arrays at the source, with per-item status.
- **Alerts**: rules such as "queue deeper than N for M minutes" or "no message for an hour during the day", sent by email or webhook.
- **Message diff** in the console between received, transformed and encoded content.
- **FHIR helpers**: a code template library for common v2-to-FHIR mappings (Patient, Encounter, Observation).
- **Channel import** from Mirth Connect XML exports for connectors, filters and declarative steps.
- **PostgreSQL message store** for sites that want the store on a managed database.
