# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing.

- **Channel import** from Mirth Connect XML exports for connectors, filters and declarative steps.
- **Batch and split**: split JSON arrays and database result sets at the source, with per-item status.
- **Message diff** in the console between received, transformed and encoded content.
- **FHIR helpers**: a code template library for common v2-to-FHIR mappings (Patient, Encounter, Observation).
- **User management**: users and roles stored by the server, with an admin screen and optional LDAP or OpenID Connect sign-in.
- **PostgreSQL message store** for sites that want the store on a managed database.
- **More connectors**: plain FTP, web service (SOAP) sender, DICOM (C-STORE receiver for routing metadata).
