# Data protection

Switchboard stores every message it handles, and most HL7 traffic identifies patients. Two features limit who can read
that data: **encryption at rest** for the message store, and **masking** of patient fields for chosen roles in the API
and console. A third rule applies all the time: message content stays out of the server log at the Information level.

## Threat model

- **In scope.** Someone who gets a copy of `data/messages.db`: a stolen backup, a disk image, a misplaced support
  bundle. With encryption on, they see statuses, times, control ids and metadata, but no message content.
- **In scope.** Staff who need to watch interfaces but have no reason to read clinical data. With masking, a viewer can
  follow a message through every stage and see that PID-5 was sent, without seeing the name.
- **Out of scope.** An attacker who controls the running server or its configuration: they hold the key and can read
  everything the engine can. Disk encryption, host hardening and access control on the configuration still matter.
- **Out of scope.** Whoever receives the messages downstream. Destinations get the real content; that is the job.

## Encryption at rest

Set a key and restart:

```sh
openssl rand -base64 32                      # 32 random bytes, base64
export Switchboard__Encryption__Key=...      # or the equivalent service/container secret
```

From then on the store encrypts content with AES-256-GCM. Each value gets a fresh random 96-bit nonce and is stored as

```
enc1:<key id>:<base64 of nonce | ciphertext | tag>
```

The key id is the first four bytes of the key's SHA-256 in hex, so it names a key without revealing it, and the
`enc1:` header is authenticated along with the content: a value that was modified, truncated or relabelled with another
key id fails to decrypt with an error that says so, instead of returning garbage. Plain content that happens to start
like a sealed value (a sender can post `enc1:...` to any source) is stored with an `enc0:` marker in front, which the
store removes on reading, so it is never taken for ciphertext.

### What is encrypted

| Encrypted | Stays in plain text, and why |
|---|---|
| Received content (`raw`) | Status, times, processing time: statistics and charts |
| Transformed content | Message type (`summary`) and control id: listing and search |
| Response to the sender | Custom metadata columns: exact-match search (`meta.mrn=...`) |
| Source map and channel map | Error text and filter reason: the message list, alerts and the dashboard |
| Script log | Event log: operator actions and engine events, no message content |
| Per destination: encoded content, response, queued channel map | Attachment index (`index.json`: ids, media types, sizes) |
| Attachments (`data/attachments/.../*.dat`) | |

The plain columns can still hold identifiers if a channel puts them there: a metadata column on `PID-5`, or a script
that throws an error containing a name. Keep identifying data out of metadata when encryption matters (an MRN is usually
enough to find a message), or mark such columns `sensitive` so at least viewers do not see them.

Encryption and decryption happen inside `SqliteMessageStore`. The engine, the API and the alert monitor see plain text;
`IMessageStore` is unchanged, and the schema version did not move.

### Search

Ciphertext cannot be full-text indexed. With encryption on, new content is not added to the FTS5 index, and the search
box matches instead:

- the control id (exact),
- the message type (prefix, so `ADT` finds `ADT^A01`),
- content of messages stored before encryption was turned on, which keep their index entries.

Metadata filters and the channel and status filters work as before. The console tells users this on the messages page
(it reads `GET /api/data-protection`, which reports `fullTextSearch: false`).

### Turning it on, rotating keys, turning it off

Turning encryption on does not touch existing rows: plain and encrypted values live side by side, and both read back
normally. To encrypt the old rows too, run the re-encrypt command against the same configuration:

```sh
dotnet Switchboard.Server.dll reencrypt
```

It walks both tables in batches of 500 rows, then the attachment store, and rewrites every content value and attachment that is not in the form the configured
keys call for. It is safe to interrupt and run again, and it can run next to the server (it takes the database write
lock per batch), though a quiet moment is kinder to throughput.

**Rotation.** Generate a new key, make it `Key`, and move the old one to `PreviousKeys`:

```jsonc
"Encryption": {
  "Key": "new key, from the environment",
  "PreviousKeys": ["old key"]          // Switchboard__Encryption__PreviousKeys__0
}
```

New content is sealed with the new key; old rows stay readable with the previous one. Run `reencrypt` to move them to
the new key, after which the old key can be removed. Alternatively keep it until retention has pruned every row it
sealed (`storage.retainDays`, or `storage.retainContentDays`, which clears content earlier and keeps only metadata).

**Turning it off.** Remove `Key` but list it under `PreviousKeys`, then run `reencrypt`: every value is decrypted, and
the rewritten rows go back into the full-text index.

A row sealed with a key that is not configured cannot be read, and everything that tries fails with an error naming the
key id: the message detail in the console, a destination working through its queue (logged as a queue read error), and
the re-encrypt command.

### Key management and backups

- Keep the key out of `appsettings.json` and out of git. Use an environment variable, a container secret or the
  service manager's secret store.
- **Back up the key separately from the database.** A backup of `messages.db` without the key is unreadable, which is
  the point; a lost key makes every encrypted row unreadable for good. There is no recovery.
- Back up `data/attachments` together with `messages.db`: a message whose attachments are missing cannot be sent again
  (the destination reports the missing attachment as a permanent failure).
- Restoring an old backup needs every key that sealed rows in it. Keep retired keys for as long as you keep backups
  that may contain their rows.
- Do not run `INSERT INTO message_text(message_text) VALUES('rebuild')` on an encrypted database: a rebuild bypasses the
  triggers and would index ciphertext. The triggers are recreated at every start and keep the index correct.

## Masking

For the roles listed in `Switchboard:Masking:Roles` (viewers by default), the server masks patient data in everything
the API returns: message detail, the message list, exports, the result of sending or reprocessing a message and the test
bench. Masking happens on the server; the browser never receives the masked values.

```jsonc
"Masking": {
  "Enabled": true,
  "Roles": ["viewer"],
  "Fields": ["PID-5", "PID-7", "PID-11", "PID-13", "PID-14", "PID-19", "NK1-2", "NK1-4", "NK1-5"],
  "JsonPaths": ["$..name", "$..birthDate", "$..address", "$..telecom", "$..patientName", "$..patientBirthDate",
                "$..PatientName", "$..PatientBirthDate", "$..PatientAddress", "$..PatientTelephoneNumbers",
                "$..OtherPatientNames", "$..PatientBirthName", "$..PatientMotherBirthName"],
  "XPaths": ["//*[local-name()='name' or local-name()='birthDate' or ...]"]
}
```

The values above are the defaults. A configured list replaces its default; set `Enabled: false` to turn masking off.
Invalid fields, paths or XPaths stop the server at startup with a message that names them.

- **HL7 v2.** Every non-empty repetition, component and sub-component of a listed field becomes `***`; the delimiters
  stay, so `PID-5` of `Doe^Jane~Roe^Janet` reads `***^***~***^***` and the field inspector still shows the structure.
  Fields are whole fields (`PID-5`, not `PID-5.1`). MSH-1 and MSH-2 (and the same fields of FHS and BHS) hold
  the delimiters and cannot be masked.
- **JSON.** Values selected by `JsonPaths` become `"***"`; an object or array selected as a whole has every value
  inside masked. Supported: `$.a.b`, `$['a']`, `$.a[0]`, `$.a[*]`, `$.*` and recursive `$..name`. The defaults cover
  FHIR resources and the patient name, birth date, address and telephone of DICOM messages (`patientName`,
  `tags.PatientName` and the like; see [data-types.md](data-types.md)).
- **XML.** Text and attributes of nodes selected by `XPaths` become `***`. Namespaced documents need `local-name()`.
- **Anything else** (raw text, delimited text such as CSV, X12, a plain `OK` response, content that fails to parse) cannot be masked field by field
  and is replaced entirely with `***`. Masking fails closed.
- **Maps, script log and errors.** Every value masked in the message's content is also replaced where it appears as a
  whole word in the source and channel maps, the script log and error text, so `channelMap.patient = 'Doe^Jane'` or a
  log line `admitted Jane Doe` do not give the name away. Objects and arrays that a script put in a map are scrubbed
  value by value. Values shorter than three characters are not scrubbed from free text (they would blank out unrelated
  words); they are still masked in the content.
- **Metadata.** Columns marked `"sensitive": true` in the channel (the form editor has a checkbox) show `***` for masked
  roles, in the list and the detail. A column whose field reads a masked HL7 field, as a path (`PID-5.1`) or inside a
  template (`${PID-5.1}, ${PID-5.2}`), is treated as sensitive without the flag, so forgetting it does not put names
  next to masked content. Values taken from maps or JSON paths cannot be traced that way; mark those columns yourself.
  If a message's channel no longer exists, all of its metadata is masked. Masked
  roles cannot filter on a sensitive column (the API answers 403), since matching guesses one at a time would reveal
  the value.
- **Search.** For masked roles the search box matches the control id only, in the message list, exports and bulk
  reprocessing. Full-text search reaches the content behind the mask: searching a name would list that patient's
  messages next to their MRN column, which is the same guessing the rule on sensitive columns prevents.

The console shows a note above the content tabs when it is masked, explains the narrower search on the messages page,
and hides filters on sensitive columns.

- **Attachments.** Documents moved out of a message by an attachment handler (a PDF, a scanned referral) cannot be
  masked field by field. Masked roles see that a message has attachments, with their media types and sizes, but
  downloading one answers 403 and the console shows no link. Downloads by other roles are written to the audit trail
  (`message.attachment`).

Known limit: errors shown in the message list and the dashboard are not scrubbed.

## Logging

Message content is kept out of the server log at the Information level:

- Lines that scripts write with `logger.info()`, `warn()` and `error()` are stored with the message (where encryption
  and masking apply) and reach the server log only at Debug, under the `Switchboard.Script` category.
- ASP.NET Core request logs (which include query strings such as a searched name) and HTTP client logs (which include
  destination URLs that templates may fill with message fields) are limited to warnings.
- The engine's own Information messages carry channel ids, endpoints and counts, never content.

Errors are logged at Warning and Error with their text; a script that throws with patient data in the message puts it
there, so write script errors that describe the problem, not the patient.
