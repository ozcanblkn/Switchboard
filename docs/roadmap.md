# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing.

- **More FHIR**: AllergyIntolerance, Condition and MedicationRequest from AL1, DG1 and RXE, and a FHIR source that turns incoming resources into HL7 v2. (Patient, Encounter, Observation, DiagnosticReport and transaction bundles are done; see docs/fhir.md.)
- **LDAP sign-in** for sites without an OpenID Connect provider. (Stored users, OpenID Connect and the audit trail are done.)
- **PostgreSQL message store** for sites that want the store on a managed database.
- **More connectors**: DICOM (C-STORE receiver for routing metadata), and WS-Security signing and MTOM attachments for the SOAP destination. (File, SFTP, FTP and FTPS, S3, Windows shares and the SOAP web service source and destination are done; see docs/connectors.md and docs/web-services.md.)
