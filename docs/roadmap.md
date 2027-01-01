# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing.

- **Channel import** from Mirth Connect XML exports for connectors, filters and declarative steps.
- **Batch and split**: split JSON arrays and database result sets at the source, with per-item status.
- **Message diff** in the console between received, transformed and encoded content.
- **FHIR helpers**: a code template library for common v2-to-FHIR mappings (Patient, Encounter, Observation).
- **LDAP sign-in** for sites without an OpenID Connect provider. (Stored users, OpenID Connect and the audit trail are done.)
- **PostgreSQL message store** for sites that want the store on a managed database.
- **More connectors**: plain FTP, web service (SOAP) sender, DICOM (C-STORE receiver for routing metadata).
