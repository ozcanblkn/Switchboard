# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing.

- **More FHIR**: AllergyIntolerance, Condition and MedicationRequest from AL1, DG1 and RXE, and a FHIR source that turns incoming resources into HL7 v2. (Patient, Encounter, Observation, DiagnosticReport and transaction bundles are done; see docs/fhir.md.)
- **PostgreSQL message store** for sites that want the store on a managed database.
- **More connectors**: DICOM over TLS, query/retrieve (C-FIND, C-MOVE) and modality worklist; WS-Security signing and MTOM attachments for the SOAP destination. (File, SFTP, FTP and FTPS, S3, Windows shares, the SOAP web service source and destination, the DICOM C-STORE listener and sender and the document writer are done; see docs/connectors.md and docs/web-services.md.)
- **SAML sign-in**, and certificate pinning for LDAP. (Stored users, OpenID Connect, LDAP and Active Directory sign-in and the audit trail are done; see docs/identity.md.)
- **Inbound HTTP**: bcrypt password hashes and client certificate checks on HTTP sources with a port of their own, and own ports for the SOAP source. (Own ports with HTTPS, API keys, Basic with PBKDF2 hashes and bearer tokens are done; see docs/connectors.md.)
- **Live status pushed to the console** instead of polled, and the connection log kept across redeployments. (Per-connector live states and a connection log of the last 200 events are done; see docs/architecture.md.)
