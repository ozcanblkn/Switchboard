# Roadmap

In rough order. Open an issue if something here matters to you, or if something is missing. The README's "What it does not do (yet)" lists every known gap against Mirth Connect; this page says which of them are planned and what is done so far.

- **Read-only database lookups from scripts**: a query function for lookups against a configured connection, parameterised and limited to reads, so scripts stop needing a database reader channel for a code lookup. Mirth scripts that use `DatabaseConnectionFactory` for reads could then be converted.
- **Importing messages from a file**: load an export (HL7 or JSON lines, as the message browser exports them) into a channel's history, with the option to process the messages or only store them.
- **More FHIR**: AllergyIntolerance, Condition and MedicationRequest from AL1, DG1 and RXE, and a FHIR source that turns incoming resources into HL7 v2. (Patient, Encounter, Observation, DiagnosticReport and transaction bundles are done; see docs/fhir.md.)
- **PostgreSQL message store** for sites that want the store on a managed database, and a first step towards running more than one engine against the same store. Clustering itself (shared queues, failover) has no plan yet.
- **More connectors**: DICOM over TLS, query/retrieve (C-FIND, C-MOVE) and modality worklist; WS-Security signing and MTOM attachments for the SOAP destination; multipart/form-data bodies for the HTTP sender; JMS and WebDAV. (File, SFTP, FTP and FTPS, S3, Windows shares, the SOAP web service source and destination, the DICOM C-STORE listener and sender and the document writer are done; see docs/connectors.md and docs/web-services.md.)
- **An XSLT step** for XML channels, so Mirth's XSLT steps convert instead of being left out.
- **PDF fonts**: embedding a TrueType font in the document writer, so text outside Windows-1252 prints as written.
- **SAML sign-in**, and certificate pinning for LDAP. (Stored users, OpenID Connect, LDAP and Active Directory sign-in and the audit trail are done; see docs/identity.md.)
- **Inbound HTTP**: bcrypt password hashes and client certificate checks on HTTP sources with a port of their own, and own ports for the SOAP source. (Own ports with HTTPS, API keys, Basic with PBKDF2 hashes and bearer tokens are done; see docs/connectors.md.)
- **Live status pushed to the console** instead of polled, and the connection log kept across redeployments. (Per-connector live states and a connection log of the last 200 events are done; see docs/architecture.md.)
- **HL7 conformance**: message structure checks (segment order, groups and repetition from the HL7 message definitions), data type and table checks, and the same validation for the replies HL7 destinations get. (Required MSH fields, accepted versions, segment ids, field lengths, the segments common message types need, per-type profiles and the MLLP sender's accepted ACK codes are done; see docs/data-types.md.)
- **Loops over X12 segments and raw text**, and Mirth iterators on channels other than HL7 v2. (`forEach` rules and steps over HL7, JSON, DICOM, XML and delimited content are done; see docs/data-types.md.)
- **Known gaps with no plan yet**: NCPDP and HL7 v3 parsing (handle them as raw text), MLLP release 2, cron-style polling schedules and archiving pruned messages. Java or .NET interop in scripts is ruled out by the sandbox.
