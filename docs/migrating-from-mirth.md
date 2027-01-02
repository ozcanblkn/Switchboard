# Migrating from Mirth Connect

Switchboard can read Mirth Connect channel exports and turn them into channel files. The importer does the mechanical part of a migration (connectors, queues, rule builder rules, mapper and message builder steps, iterators) and tells you, element by element, what it could not do. It never saves anything on its own, and it never copies a password into a channel file.

Plan on reviewing every imported channel before you turn it on. The importer is a head start, not a lift and shift.

## Running it

Export from the Mirth Administrator: a single channel, a channel group, or a backup of the whole server configuration. All three formats are accepted, and every channel in the file is converted.

### From the console

On the Channels page, open **Import and export**, choose **Import from Mirth Connect** (admins only) and pick the XML file. The preview lists each channel with its source, the number of findings by level, and any validation errors. Open a row to read the findings.

Channels that did not convert, or that do not pass the channel validator yet, cannot be selected. Select the rest and choose **Save** (the button names what it saves, such as "Save 6 channels"). By default they are saved disabled, so no listener opens and no poller starts until you have reviewed them; clear the option if you really want them running straight away. If a channel with the same id already exists, the dialog offers to replace it.

### From the command line

```bash
dotnet Switchboard.Server.dll import-mirth north-export.xml --out config/channels --disable
```

| Option | Meaning |
|---|---|
| `--out <directory>` | Where the channel files go. Default: `mirth-import`. |
| `--disable` | Write every channel with `"enabled": false`. |
| `--force` | Replace files that already exist in the directory. Without it they are skipped and listed. |

A server export also yields `server/configuration.json` (the configuration map), `server/global/*.js` (the global scripts that do something), `server/templates/*.js` (code template libraries) and `server/alerts.json` (converted alerts) in the output directory, laid out as in the config folder; copy them next to `channels/`, merging `alerts.json` into yours if you have one.

The command prints the report below and exits with 0 when the export could be read, 1 when it could not, and 2 for wrong arguments. Channels are validated against each other and against the files already in the output directory, so a port clash with an earlier import shows up as an `invalid` line.

```
Lab Results Router  ->  lab-results-router.json
  manual   destination 'Results table' (Database Writer): ${message.rawData} cannot be resolved by Switchboard. ...
  warning  destination 'Results table' (Database Writer): The password was not copied into the channel file. Set the environment variable LAB_RESULTS_ROUTER_DEST_RESULTS_TABLE_PASSWORD on the Switchboard server.
  info     source (HTTP Listener): Listens on port 8090 of its own at /lab/results, as in Mirth. ...

Imaging Gateway  ->  imaging-gateway.json
  warning  channel: Mirth presented DICOM objects as XML (elements such as tag00100020). Switchboard's dicom messages are JSON: ...
  info     source (DICOM Listener): Mirth accepted any called AE title; so does the converted listener (aeTitle is empty). ...

7 of 7 channels converted, 9 manual, 17 warnings, 9 info; 1 channel does not pass validation yet.
```

### Through the API

`POST /api/import/mirth` with the XML as the body returns, for each channel, `id`, `name`, `mirthId`, `definition` (the channel file's JSON, or absent when it could not be converted), `findings`, `errors` (from the validator) and `exists`. Nothing is saved. Add `?disable=true` to validate the channels as a save with `disable` stores them: a disabled listener may share a port with a running channel, so some errors only apply to channels saved enabled. The console does this while its disable option is ticked.

`POST /api/import/mirth/save` with `{ "channels": [definition, ...], "overwrite": false, "disable": true }` saves the definitions. The request is all or nothing: if any channel fails validation the answer is 400 with the errors per channel id, and existing ids give 409 unless `overwrite` is set. Both endpoints need the admin role.

For a server export the preview also returns `configuration` (entries with `key`, `value`, `secret` and `description`), `globalScripts` (`deploy`, `undeploy`, `preprocessor`, `postprocessor`), `templates` (`name` and `code` for each library) and `alerts` (rules as they go into `alerts.json`). Pass them back in the save request to store them; the console offers this as a tick box. Keys already in `configuration.json`, global scripts and template files that already exist, and alert rules with an id already in `alerts.json` are kept unless `overwrite` is set. Templates must parse and the merged alert rules must validate (e-mail actions need `Switchboard:Smtp`), or nothing is saved.

## Reading the findings

| Level | Meaning |
|---|---|
| `manual` | Not converted, or converted into something that will not work as is. You have to finish it. |
| `warning` | Converted with a default or a guess. Check the value before going live. |
| `info` | Converted, with a small difference in behaviour worth knowing about. |

Each finding names the element, for example `destination 'EMR' filter rule 2 'ADT only'` or `source transformer step 3 'Set facility'`, and says what to do.

## What converts

### Channels

| Mirth | Switchboard |
|---|---|
| Name, description | `name`, `description`; the id is the name in lower case with dashes (`NORTH ADT Inbound` becomes `north-adt-inbound`), made unique within the export |
| Disabled channel | `"enabled": false` |
| Initial state started, paused or stopped | `initialState` `started`, `paused` or `stopped` |
| Channel dependencies (server export) | `dependsOn` with the Switchboard ids; a dependency on a channel outside the export is listed in a `manual` finding |
| Channel groups (group export, or the groups of a server export) | `group` with the group's name, so the channel list shows the same folders; the default group becomes no group. A channel in several groups of the file takes the first |
| Source data type HL7V2, JSON, XML, RAW, DELIMITED, EDI/X12, DICOM | `dataType` `hl7v2`, `json`, `xml`, `raw`, `delimited`, `x12`, `dicom`; other types (NCPDP, HL7 v3) become `raw` with a warning. DICOM gets a warning too: Mirth showed DICOM objects as XML (`tag00100020`), Switchboard as JSON (`patientId`, `tags.PatientID`), so filters and steps that read attributes need rewriting |
| Delimited data type properties: column and record delimiters, quote token, column names, skipped header record | `delimited`: `columnSeparator`, `recordSeparator`, `quote`, `columnNames`, `header`. Fixed-width columns are flagged; a quote escape other than doubling gets a warning |
| HL7 v2 data type: strict validation, convert line breaks | `hl7Validation`, with `convertLineBreaks: false` when Mirth did not convert them. A warning says the checks differ: Mirth used HAPI's validation rules, Switchboard checks MSH-9, MSH-10 and MSH-12, segment ids and the segments common types need, so add `versions`, `maxFieldLength` or `profiles` for more. A channel that answered before processing gets a `manual` finding instead, because nothing is validated by then |
| Process batch: HL7 v2 split on MSH, delimited split per record | `source.batch` with `split` `hl7` or `delimited` (file and SFTP readers keep their own HL7 splitting, `splitBatch`). JavaScript batch scripts and other delimited split modes are flagged: Mirth calls its script once per message with a reader, Switchboard calls `source.batch.code` once with the whole payload |
| Destination outbound data type, when it differs | `outboundDataType` |
| Deploy, undeploy, preprocessor, postprocessor scripts | `deployScript`, `undeployScript`, `preprocessor`, `postprocessor`; scripts that only hold comments and `return` are dropped |
| Custom metadata columns | `metadata`, reading the same map variable (`${mrn}`); the default SOURCE and TYPE columns are dropped because every message already carries its source and type |
| Pruning (metadata and content days, pruning errored messages) and storage mode metadata or disabled | `storage.retainDays`, `storage.retainContentDays`, `storage.keepErrors` (set when Mirth did not prune errored messages), `storage.storeContent: false`. Archiving before pruning is reported. |
| Attachment handler Regex (pattern and media type), Entire Message | `attachments` with `type: regex`; Entire Message becomes a pattern that matches the whole message. Only the first of several patterns is converted, and replacement text is dropped, each with a warning. JavaScript and custom handlers are flagged. A DICOM handler on a dicom channel is dropped with an info finding: dicom channels always keep the object as an attachment. |
| Source max processing threads above 1 | `processingThreads` (at most 64) |
| Destination "reattach attachments" turned off | `reattach: false` on the destination |

### Sources

| Mirth | Switchboard |
|---|---|
| TCP Listener | `mllp`: host, port, encoding, connection limit, idle timeout. MLLP stays MLLP; frame mode (`Basic`) and MLLP with other frame bytes become `framing: custom` with `startBytes` and `endBytes`, and frame mode without end bytes becomes `framing: raw`. Client mode becomes `mode: client` with the remote address and port and the reconnect interval |
| HTTP Listener | `http` on its own `port` and `host` with the context path as `path`, so senders keep their address (a port that is a Mirth variable falls back to `/in/{path}` on Switchboard's port, with a warning); response content type, status code and headers; Basic authentication credentials become `username` and `password` (password to an environment variable); other authentication schemes are flagged |
| Web Service Listener | `soap` at `/in/{service name}`, reading Mirth's default service (`acceptMessage`, message in `arg0`, Mirth's namespace) so existing clients only change the address; users become `username` and `password`; a custom service class is flagged. See [web-services.md](web-services.md) |
| File Reader, local | `file`: directory, filter, poll interval, minimum file age, move-to directory, error directory, batch splitting, encoding |
| File Reader, SFTP | `sftp`: host, port and directory from the host field (`host:port/path`; the path is absolute, as in Mirth), user, key file, filter, poll interval, move-to directory |
| File Reader, FTP | `ftp`: host, port and directory as for SFTP, user (or `anonymous`), passive mode, filter, poll interval, move-to directory. Mirth's FTP is unencrypted and so is the converted connection; a warning suggests `security` |
| File Reader, S3 | `s3`: bucket and prefix from the host field (`bucket/prefix`), region, access key id, filter, poll interval; a move-to directory becomes a `moveTo` prefix in the same bucket. The default credential chain becomes the `AWS_*` environment variables, with a warning |
| File Reader, SMB | `file` with the share as a UNC path (`smb://server/share/in` becomes `\\server\share\in`); a warning says to give the service account access or mount the share on Linux, and the Mirth password is not copied |
| Database Reader | `database`: driver and connection string from the JDBC URL, query, poll interval; the update statement becomes `afterRead` with `${column}` turned into `@column` |
| Channel Reader | `channel` |
| JavaScript Reader | `script`, with the poll interval |
| DICOM Listener | `dicom`: host, port, the application entity as `aeTitle` (empty accepts any called AE title, as Mirth did); the channel becomes `dicom` if it was not. TLS is flagged |

### Destinations

| Mirth | Switchboard |
|---|---|
| TCP Sender | `mllp`: host, port, keep connection open, ignore response (as `requireAck: false`), response timeout, encoding, framing as for the listener, and `validateControlId` when the destination validated responses with the HL7 "validate message control id" setting, and `successCodes` when its "successful ACK code" list is not the usual AA and CA (codes built from variables are flagged) |
| HTTP Sender | `http`: URL, method, headers, query parameters (a parameter with several values keeps the first, with a warning), content type, binary data type as `binary`, Basic or Digest authentication (the password moves to an environment variable), proxy address and port as `proxy`, socket timeout. Multipart requests and parameters or headers taken from a map variable are flagged |
| Web Service Sender | `soap`: envelope as `body` (`${message.encodedData}` becomes `${messageXml}` inside CDATA or in an XML channel, `${message}` elsewhere), location URI (or the WSDL URL without `?wsdl`), SOAP version from the envelope, SOAPAction, headers, Basic authentication, socket timeout; MTOM attachments are flagged |
| File Writer, local | `file`: directory, file name pattern, append, encoding |
| File Writer, SFTP | `sftp` |
| File Writer, FTP | `ftp` |
| File Writer, S3 | `s3`: bucket, prefix, file name pattern as the object name |
| File Writer, SMB | `file` with a UNC path |
| Database Writer | `database`: each `${value}` in the statement becomes a named parameter (`@mrn` with `"mrn": "${mrn}"`) |
| DICOM Sender | `dicom`: host, port, application entity as `calledAeTitle`, local application entity as `callingAeTitle`, response timeout. It sends the object as received: a custom template, storage commitment, a user identity and TLS are flagged, and on a channel whose data type is not DICOM the destination is left out |
| Document Writer | `document`: output folder as `directory`, the file name pattern, page size (A4 or Letter; other sizes become A4 with a warning), the HTML template with `${message.encodedData}` as `${message}` and `htmlTemplate: true`. PDF output renders the template as text; RTF, password protection and attaching the document to the message are flagged |
| Channel Writer | `channel`, with the target's Mirth id replaced by the converted channel's id when the target is in the same export |
| SMTP Sender | `smtp`: host, port, TLS or SSL, user, from, to, cc, subject, body |
| JavaScript Writer | `script` |

Velocity variables in file names, URLs, headers and e-mail fields are translated where there is an equivalent: `${message.messageId}` to `${messageId}`, `${message.channelId}` to `${channelId}`, `${date.get('yyyyMMdd')}` to `${date:yyyyMMdd}`, `${UUID}` to `${uuid}`, a key of the configuration map in the same server export to `${cfg:key}`, and other map variables such as `${mrn}` or `${originalFilename}` stay as they are.

### Queues and responses

| Mirth | Switchboard |
|---|---|
| Queue never, no retries | `queue.mode: never` |
| Queue never, with N retries | `onFailure` with `maxRetries: N + 1` (one attempt plus N retries), so the message still ends up as errored |
| Queue on failure | `onFailure`, retrying until delivered |
| Queue always | `always` |
| Retry interval | `retryIntervalSeconds` (rounded up to whole seconds) |
| Rotate queue | `queue.rotate` (only with the queue on, as in Mirth) |
| Respond from None | `response: none` |
| Auto-generate before processing, or respond before processing | `response: onReceive` |
| Auto-generate after the source transformer or after destinations | `response: afterProcessing` |
| Respond from a destination | `respondFrom` with the destination's name |
| Respond from the postprocessor | `respondFrom: postprocessor` |
| Respond from a response map variable | a postprocessor that returns it, when the channel has none |
| HL7 v2 response generation (ACK codes, ACK messages, MSH-15 accept acknowledgement) | `source.ack`: `acceptCode`, `errorCode`, `rejectCode`, `acceptText`, `errorText`, `rejectText`, `useMsh15`. Mirth's stock messages are not copied, so MSA-3 carries the actual error unless the channel set its own text. |
| Wait for previous destination | Nothing to convert: Switchboard always runs destinations one after another in list order, with earlier replies in `responseMap`, which is what Mirth's chains do. Switchboard's own `waitForPrevious` goes further (it also waits while the destination before is queued), so the importer leaves it off. Destinations that Mirth ran in a separate, parallel chain run in order too. |

### Filters

Rule builder rules whose field is a plain HL7 reference (`msg['PID']['PID.3']['PID.3.1'].toString()`) and whose values are string literals become declarative rules on the path `PID-3.1`:

| Condition | Rule |
|---|---|
| equals, one value / several values | `equals` / `in` |
| not equal, one value / several values | `notEquals` / `notIn` |
| contains | `contains` |
| not contain | `contains` with `negate: true` |
| exists, not exist | `exists`, `notExists` |

Any other rule builder rule becomes the equivalent script rule. JavaScript rules are copied and rewritten (see below). When all operators are AND the filter mode is `all`, when all are OR it is `any`; a mixture is combined with AND and flagged. Disabled rules are left out.

Iterator rules (Mirth 3.6 and later) become `forEach` rules on HL7 v2 channels: the target `msg['OBX']` becomes `OBX[i]`, `msg['PID']['PID.3']` becomes `PID-3[i]`, and a target inside another iterator, `msg['OBX'][i]['OBX.5']`, becomes `OBX[i]-5[j]` when the inner index variable is `j`: Mirth's index variable is the index name. "Intersect iterations" becomes `match: all`, otherwise any repeat passing is enough, as in Mirth. The child rules convert as above, with `msg['OBX'][i]['OBX.3']['OBX.3.1']` becoming `OBX[i]-3.1`; a child field written without the index after one of the iterator's prefix substitutions gets it, as Mirth's editor would have added it. Mirth counts iterations from 0 and Switchboard's HL7 paths from 1, so both address the same repeat; child scripts, which Mirth wrote for an index from 0, start with `i -= 1;` on their first line so `msg['OBX'][i]` (rewritten to `msg.get('OBX[' + (i + 1) + ']-5')`) still reads the right segment. An iterator over anything else (E4X lists such as `msg..OBX`, components, JSON or XML channels) is left out with a `manual` finding.

### Transformer steps

| Mirth step | Switchboard step |
|---|---|
| Mapper reading an HL7 field | `toMap` into the channel, response, global channel or global map (the connector map becomes the channel map) |
| Mapper with a default value or replacements, or reading anything else | a `script` step that does the same |
| Message builder setting a literal | `set` |
| Message builder copying another field | `copy` |
| Message builder reading a map value (`$('x')`) | `set` with `${x}` |
| Message builder replacements | `replace` steps after it |
| JavaScript | `script`, rewritten (see below) |
| Iterator | `forEach` with the converted child steps, nested iterators included (see Filters for paths and indexes) |

Step names and the enabled flag are kept. Response transformers convert the same way.

### JavaScript and E4X

Mirth scripts usually read HL7 through E4X, which Switchboard does not have. The importer rewrites the patterns whose meaning is certain and leaves everything else alone:

| Mirth | Switchboard |
|---|---|
| `msg['PID']['PID.5']['PID.5.1'].toString()` | `msg.get('PID-5.1')` |
| `msg.PID['PID.5']['PID.5.1'].toString()` (dot access to the segment) | `msg.get('PID-5.1')`, and the same for assignments and `.length()` |
| `msg['PID']['PID.8'] = 'F';` on one line | `msg.set('PID-8', 'F');` |
| `msg['OBX'][i]['OBX.5']['OBX.5.1'].toString()` | `msg.get('OBX[' + (i + 1) + ']-5.1')` |
| `msg['OBX'].length()` | `msg.count('OBX')` |
| `$c('k')`, `$c('k', v)` and the same for `$gc`, `$g`, `$r`, `$s` | `channelMap.get('k')`, `channelMap.put('k', v)` and so on |
| `UUIDGenerator.getUUID()` | `uuid()` |

A reference without `.toString()` is an XML list in Mirth, not a string, so it is not rewritten. Every line that still uses E4X (`for each`, `new XML`, `msg..OBX`, `.children()`, `tmp[...]`, XML literals) is listed in a `manual` finding with its line number. `$cfg('key')` and `configurationMap.get('key')` work unchanged against Switchboard's configuration map, and `destinationSet.remove(...)`, `removeAllExcept(...)` and `removeAll()` work unchanged in source filters and transformers. `destinationSet` takes destination names or numbers; a number is the destination's position from 1, which matches Mirth's metadata id unless destinations were deleted in Mirth, so check numbered calls after an import. `DateUtil` (`getCurrentDate`, `formatDate`, `getDate`, `convertDate`), `XmlUtil` (`prettyPrint`, `encode`, `decode`) and `JsonUtil` (`prettyPrint`, `escape`) work unchanged; other members of those objects are flagged. Scripts that call Mirth-only objects such as `DatabaseConnectionFactory`, `FileUtil`, `importPackage` or Java classes are flagged the same way: Switchboard's sandbox has no file, network or Java access, so that work moves into a connector, a step or a code template. A script that no longer parses (for example because of `for each`) also fails validation: the console and the API refuse to save it until it is fixed, and the command line writes it but marks it `invalid`.

### Databases

JDBC URLs become ADO.NET connection strings for the drivers Switchboard ships with:

| JDBC | Connection string |
|---|---|
| `jdbc:sqlserver://host:1433;databaseName=Lab` | `Server=host,1433;Database=Lab` |
| `jdbc:jtds:sqlserver://host:1433/Lab` | `Database=Lab;Server=host,1433` |
| `jdbc:postgresql://host:5432/interface?ssl=true` | `Database=interface;Host=host;Port=5432;SSL Mode=Require` |
| `jdbc:mysql://host:3306/lab?useSSL=true` (or `jdbc:mariadb:`) | `Database=lab;Server=host;Port=3306;SslMode=Required` |
| `jdbc:sqlite:/data/north.db` | `Data Source=/data/north.db` |

The user name is added. Known URL properties (encryption, application name, timeouts, schema) are translated and unknown ones are listed. The .NET SQL Server client encrypts by default, so a SQL Server connection without an encryption setting gets a reminder to add `TrustServerCertificate=true` or a trusted certificate. MySQL's `connectTimeout` is in milliseconds and becomes seconds; `characterEncoding`, `useUnicode`, `serverTimezone` and `allowPublicKeyRetrieval` are dropped because MySqlConnector does not need them. Other databases (Oracle, DB2 and the rest) are reported as unsupported.

### Server settings

A server export carries the configuration map, the global scripts, code template libraries, alerts and channel dependencies. Channel and group exports can carry code template libraries too.

- **Configuration map.** Each entry becomes an entry of `configuration.json` with its comment as the description. Values of keys that name a credential (ending in password, secret, token, apiKey and the like) are not copied: they become `${env:MIRTH_CFG_<KEY>}` with the secret flag, and a `warning` finding lists the variables to set. Keys with characters Switchboard does not accept (spaces, for example) are listed in a `manual` finding.
- **Global scripts.** Deploy, undeploy, preprocessor and postprocessor scripts go to `global/*.js`, with the same E4X rewriting and findings as channel scripts. Mirth's default scripts (comments and a bare `return`) are left out. Mirth runs the global deploy and undeploy scripts once per redeploy of everything; Switchboard runs them each time a channel starts or stops, so make them safe to run more than once.
- **Code templates.** Each library becomes one file in `templates/`, named after the library (`North helpers` becomes `templates/north-helpers.js`), with a comment above each function. Function and compiled-code templates are kept and go through the same E4X rewriting and findings as channel scripts; code snippets (the drawer type) are left out, because Mirth only offered them in the editor. Mirth could limit a template to some script contexts; Switchboard loads every template into every script, so a name used by two libraries is a clash to resolve.
- **Alerts.** An alert on errors becomes an `error` rule in `alerts.json` with the same name, enabled flag and channels (mapped to the converted ids; "all channels" stays all channels). E-mail recipients become `email` actions and "send to channel" becomes a `channel` action. A filter on error types or a regular expression, custom subjects and templates, partial (per-connector) channel selections and alerts to Mirth users have no equivalent and are listed as findings; an alert with another kind of trigger, or without an action Switchboard can carry out, is not converted. E-mail actions need `Switchboard:Smtp` before the rules can be saved.

### Secrets

Passwords for databases, SFTP, FTP, key passphrases and SMTP, S3 secret access keys, and literal credentials in HTTP and Web Service sender headers (`Authorization`, API keys, tokens), Web Service sender and listener passwords, HTTP Listener Basic passwords, are replaced with `${env:NAME}`, where the name is built from the channel id and the connector, for example `LAB_RESULTS_ROUTER_DEST_RESULTS_TABLE_PASSWORD`. A `warning` finding names each variable so you can set it on the server. Secret JDBC URL properties (`password`, `trustStorePassword` and the like) are dropped, and neither they nor any other secret value appears in the findings.

## What does not convert

| Mirth | What to do |
|---|---|
| JMS, WebDAV and other connectors | A channel with such a source is not converted; such a destination is left out. See the gaps listed in the README. |
| File Reader and Writer over WebDAV | Not converted. |
| FTP initial commands, S3 temporary credentials and custom headers | Flagged; Switchboard sends no initial commands and signs with static keys. |
| Database Reader or Writer in JavaScript mode | Not converted: scripts have no database access. Rewrite as a query or a parameterised statement. |
| Regular expression file filters | Replaced with `*` and flagged; write a wildcard pattern. |
| SFTP host key checking | Set `hostKeyFingerprint`. Exports that disabled checking get `trustAnyHostKey: true` with a warning. |
| HTTP listener authentication other than Basic (digest, JavaScript, OAuth 2.0, custom) | Flagged; set `apiKey`, a `passwordHash` or `bearerTokens`. |
| Outbound templates, custom connector templates (anything other than the encoded message) | Flagged; build the content in a script step and assign it to `tmp`. |
| XSLT and other step types, iterators over anything but HL7 v2 segments and fields, filters and transformers from before Mirth 3.5 | Flagged and left out. |
| JavaScript and custom attachment handlers, DICOM over TLS, encrypted storage, MLLP release 2, polling schedules other than an interval, JavaScript batch scripts | Flagged where they appear. |

## A checklist for each channel

1. Read every `manual` finding and fix it in the channel file or the form editor.
2. Set the environment variables the `warning` findings name.
3. Check ports, paths and host names: Mirth often used configuration map variables for them. Settings that take `${cfg:key}` (URLs, file names, templates) keep working; host names and ports of MLLP senders and listeners do not, so write the value in.
4. Send a few real-looking (synthetic) messages through the test bench and compare the output with Mirth's.
5. Enable the channel, and keep Mirth's copy stopped so the two do not compete for the same port, directory or table.
