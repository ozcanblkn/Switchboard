# File transfer, TCP, HTTP, DICOM and document connectors

Switchboard reads and writes files in four places: local or shared folders (`file`), SSH servers (`sftp`), FTP and FTPS servers (`ftp`) and Amazon S3 or S3-compatible object stores (`s3`). All four behave the same way, so a channel can move between them by changing the connection block.

- **Readers poll.** Every `pollSeconds` the reader lists its folder, keeps the names that match `pattern` (a wildcard such as `*.hl7` or `ORU_??.txt`) and reads them oldest first.
- **A file is finished before it is touched.** Files changed in the last `minAgeSeconds` are skipped, because the sender may still be writing them. S3 objects appear whole, so the S3 reader defaults to 0.
- **Nothing is lost on a failure.** A file is moved to `moveTo` or deleted only after the channel has stored every message in it. If the engine stops or the store is unavailable half-way, the file stays where it is and is read again on the next poll.
- **Writers never expose half a file.** The file, SFTP and FTP writers upload under `name.part` and rename to the final name when the upload is complete. S3 needs no temporary name: an object only becomes visible once the whole PUT has arrived.
- **File names are templates.** `${MSH-10}.hl7` or `${date:yyyy-MM-dd}/${messageId}.hl7`. A `/` in the template creates subfolders (or S3 sub-prefixes); values from the message are cleaned so they cannot add path separators, and a name that would land outside the target folder fails the delivery.
- **Connection problems wait in the queue.** A server that is down, a refused login, a missing folder or a permission error is retried at the destination's retry interval, so messages queue up while the partner fixes their side.
- **Batch files.** `splitBatch` (on by default) splits HL7 batch files into one message per MSH. A `batch` setting on the source replaces it; see [data-types.md](data-types.md).

Each reader puts `originalFilename`, `fileDirectory`, `fileSize`, `batchIndex` and `connector` in the sourceMap; the remote readers add `remoteHost`, and the S3 reader `bucket` and `key`.

## Local folders and Windows shares

```jsonc
{ "type": "file", "directory": "\\\\fileserver\\hl7\\in", "pattern": "*.hl7", "moveTo": "\\\\fileserver\\hl7\\done" }
```

Switchboard has no SMB client of its own. It opens a share the way the operating system does:

- **Windows**: use the UNC path (`\\fileserver\hl7\in`, written `"\\\\fileserver\\hl7\\in"` in JSON). The share is opened with the rights of the account the service runs as, so grant that account (a domain service account or a group managed service account) read and write on the share. Mapped drive letters belong to an interactive logon and are not visible to a Windows service; use the UNC path instead.
- **Linux and containers**: mount the share (`mount -t cifs //fileserver/hl7 /mnt/hl7 -o credentials=/etc/switchboard/smb,uid=switchboard`, or a CIFS or NFS volume in Docker or Kubernetes) and point `directory` at the mount point.

Both readers and writers work with either form, including the move-to and error folders. Keep the share reachable at start-up: a reader whose folder cannot be created or opened fails to start and says why.

## SFTP

```jsonc
{ "type": "sftp", "directory": "/outbound", "moveTo": "/outbound/done",
  "connection": { "host": "sftp.partner.example", "username": "north", "password": "${env:SFTP_PASSWORD}",
                  "hostKeyFingerprint": "SHA256:mJb0x2..." } }
```

Password or private key (`privateKeyPath`, `privateKeyPassphrase`). The server's host key must match `hostKeyFingerprint` as `ssh-keygen -l` prints it; without one the connection is refused and the error names the key the server presented. `trustAnyHostKey` is for test servers only.

## FTP and FTPS

```jsonc
{ "type": "ftp", "name": "partner", "directory": "/inbound", "fileName": "${MSH-10}.hl7",
  "connection": { "host": "ftp.partner.example", "username": "north", "password": "${env:FTP_PASSWORD}",
                  "security": "explicit" } }
```

| Setting | Default | Meaning |
|---|---|---|
| `security` | `none` | `none` for plain FTP, `explicit` for FTPS with AUTH TLS on the normal port, `implicit` for FTPS with TLS from the first byte. |
| `port` | 21, or 990 for `implicit` | |
| `username`, `password` | `anonymous`, none | The password may be `${env:NAME}`. |
| `passive` | `true` | Passive mode (EPSV, falling back to PASV): the client opens the data connection, which works through NAT and most firewalls. Set `false` only for servers that need active mode. |
| `certificateFingerprint` | none | SHA-256 of the server certificate in hex, colons allowed, for a self-signed certificate. |
| `trustAnyCertificate` | `false` | Skip certificate checks. Test servers only. |

Plain FTP sends the password and every file in clear text; use it only on a network you trust, and prefer FTPS or SFTP. With TLS the certificate must pass the operating system's checks (trusted issuer, host name, validity), or match `certificateFingerprint`. A refused certificate is reported with the reason and retried, like a refused login. Data connections are encrypted too.

The reader lists folders with MLSD when the server offers it and with LIST otherwise, asking MDTM for a modification time the listing lacks. MLSD and MDTM report UTC; LIST output is in the server's local time, which shifts `minAgeSeconds` by the time zone difference. The writer deletes an existing file before renaming over it, because some servers refuse to rename onto an existing name.

## Amazon S3 and S3-compatible stores

```jsonc
{ "type": "s3", "prefix": "inbound/", "pattern": "*.hl7", "moveTo": "processed/",
  "connection": { "bucket": "north-hl7", "region": "eu-west-2" } }

{ "type": "s3", "name": "archive", "prefix": "hl7/", "fileName": "${date:yyyy-MM-dd}/${MSH-10}.hl7",
  "connection": { "bucket": "north-archive", "endpoint": "https://minio.example.org:9000", "pathStyle": true,
                  "accessKeyId": "switchboard", "secretAccessKey": "${env:MINIO_SECRET}" } }
```

| Setting | Default | Meaning |
|---|---|---|
| `bucket` | | DNS-compatible bucket name: 3 to 63 lower-case letters, digits, dots and dashes. |
| `region` | `AWS_REGION`, `AWS_DEFAULT_REGION`, then `us-east-1` | The region the request is signed for. S3-compatible stores usually accept `us-east-1`. |
| `endpoint` | AWS (`https://s3.<region>.amazonaws.com`) | Base URL of an S3-compatible store such as MinIO. |
| `pathStyle` | `false` | Address the bucket as `endpoint/bucket/key` instead of `bucket.endpoint/key`. Most MinIO installations need it. |
| `accessKeyId`, `secretAccessKey`, `sessionToken` | the environment | Left empty, they are read from `AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY` and `AWS_SESSION_TOKEN`. Use `${env:NAME}` for a secret in the channel file. |
| `prefix` | top of the bucket | Read like a folder: the reader takes only objects directly under it, so objects under `inbound/done/` are not read again by a reader on `inbound/`. |
| `moveTo` (reader) | none | Prefix in the same bucket that read objects are copied to before they are deleted. Without it they are only deleted. |
| `contentType` (writer) | `text/plain` | Stored with the object. |

Requests are signed with AWS Signature Version 4 over the server's own HTTP client; there is no AWS SDK dependency. Credentials come from the channel or the environment only: instance profiles, ECS task roles, `~/.aws` files and STS role assumption are not read, so on EC2 or ECS put the keys (or a session token with its keys) in the service's environment. The reader needs `s3:ListBucket`, `s3:GetObject`, `s3:DeleteObject`, and `s3:PutObject` when `moveTo` is set; the writer needs `s3:PutObject`.

Throttling (429, 503), server errors, missing credentials, `403 Forbidden` and `404` (a bucket not created yet) are retried from the queue; any other rejection, such as a malformed request, fails the delivery.

## DICOM

A `dicom` source is a C-STORE SCP: modalities, PACS and other DICOM systems store objects to it, and each object becomes one message. A `dicom` destination is a C-STORE SCU that sends the object on. Both use [fo-dicom](https://github.com/fo-dicom/fo-dicom) (MS-PL). A channel with a DICOM source has the `dicom` data type, described in [data-types.md](data-types.md#dicom).

```jsonc
"dataType": "dicom",
"source": { "type": "dicom", "port": 11112, "aeTitle": "NORTH_GW", "allowedCallingAeTitles": ["NORTH_CT1", "NORTH_MR1"] },
"filter": { "rules": [{ "field": "modality", "op": "in", "values": ["CT", "MR"] }] },
"destinations": [
  { "type": "dicom", "name": "pacs", "host": "pacs.north.example", "port": 104, "calledAeTitle": "NORTH_PACS", "callingAeTitle": "NORTH_GW" }
]
```

| Source setting | Default | Meaning |
|---|---|---|
| `host`, `port` | `0.0.0.0`, required | Where the listener accepts associations. The port must not be used by another MLLP or DICOM listener. |
| `aeTitle` | `SWITCHBOARD` | The AE title peers must call. Associations calling another title are refused (called AE not recognised). Empty accepts any. |
| `allowedCallingAeTitles` | any | Calling AE titles allowed to associate; others are refused (calling AE not recognised). |
| `sopClasses` | every storage class | SOP class UIDs to accept, such as `1.2.840.10008.5.1.4.1.1.2` (CT Image Storage). Other presentation contexts are rejected. |
| `maxObjectMegabytes` | 256 | Larger objects are refused with Out of Resources (A700). At most 512. |
| `maxAssociations` | 50 | Concurrent associations. |

C-ECHO is always answered. The listener accepts whichever transfer syntax the peer proposes first and stores the object in it. The peer gets Success once the message is stored (`response: onReceive`) or processed (the default), and Processing Failure (0110) when the message fails, so a modality can send again. A filtered object is still answered with Success: the channel received it and chose not to pass it on. The sourceMap has `remoteAddress`, `callingAe`, `calledAe`, `sopClassUid` and `sopInstanceUid`.

The object itself never sits in the message text: the channel moves the `object` field into the attachment store before the message is stored, and the destination puts it back when it sends. It is encrypted at rest with the message content when an encryption key is set, deleted with the message by retention, and offered as a `.dcm` download in the message detail (not to masked roles). For this reason a dicom channel must store content, and its attachment handler cannot be changed.

| Destination setting | Default | Meaning |
|---|---|---|
| `host`, `port` | required | The receiving SCP. |
| `calledAeTitle` | required | Its AE title. |
| `callingAeTitle` | `SWITCHBOARD` | The AE title Switchboard calls with; most archives only accept known calling titles. |
| `timeoutSeconds` | 30 | For the connection, the association and each response. |

The destination sends the object exactly as it was received, with the original transfer syntax and pixel data; edits to the metadata in a transformer are not written into it. It only works on dicom channels. Success and Warning statuses are delivered. Out of Resources (A7xx), Processing Failure (0110), Resource Limitation (0213), a refused association, a timeout and network errors are retried from the queue; any other status (SOP class not supported, data set does not match, Cannot Understand and so on) fails the delivery.

The destination form has **Check connection (C-ECHO)**, which calls the peer with the values in the form, saved or not (`POST /api/dicom/echo`, admins only).

DICOM over TLS, storage commitment, C-FIND, C-MOVE and modality worklist are not supported. Keep DICOM links on a trusted network or behind a TLS tunnel.

## Document writer

A `document` destination writes each message as a PDF, an HTML page or a text file into a folder. Files are written under a `.part` name and renamed, the file name is a template (subfolders are created, values are cleaned so they cannot add path separators, and a name that leaves the folder fails the delivery), and a disk error is retried from the queue.

```jsonc
{ "type": "document", "name": "discharge letter", "directory": "/srv/letters", "fileName": "${date:yyyy-MM}/${PID-3.1}-${messageId}.pdf",
  "title": "Discharge summary for ${PID-5.2} ${PID-5.1}",
  "template": "Patient: ${PID-5}\nMRN: ${PID-3.1}\nWard: ${PV1-3.1}\n\n${message}" }
```

| Setting | Default | Meaning |
|---|---|---|
| `directory`, `fileName` | required, `${messageId}.pdf` | Where the file goes. |
| `format` | `pdf` | `pdf`, `html` or `text`. |
| `template` | the message | Text with `${...}` placeholders; `${message}` is the outbound message. |
| `htmlTemplate` | `false` | The template is HTML. |
| `title` | none | A heading on the first page, and the document title; a template. |
| `pageSize` | `a4` | `a4` or `letter` (PDF). |
| `fontSize` | 10 | Points, 4 to 72 (PDF). |
| `monospaced` | `true` | Courier, which keeps HL7 segments and fixed-width columns aligned; `false` uses Helvetica (PDF). |

PDF output is plain text laid out on pages: each line of the content (each HL7 segment, since segments end in a carriage return) starts a new line, long lines wrap at a space, pages are numbered at the foot, and the file is PDF 1.4 with compressed pages. Switchboard writes it itself, with no PDF library. It uses the standard PDF fonts, so text is limited to the Windows-1252 character set: accented letters outside it are written without the accent (ş as s, ğ as g), and other scripts (Greek, Cyrillic, Arabic, Chinese) become `?`. Use HTML output for those.

HTML output wraps the message, or a text template, in a `<pre>` block of a small page. With `htmlTemplate` the template is the page: every placeholder value, `${message}` included, is HTML-escaped, so message content cannot add markup or scripts. A template that holds a whole document (`<html>...`) is written as it is; anything else goes inside the page's body. PDF and text output turn an HTML template into text: paragraphs, headings and rows become lines, table cells are separated by tabs, list items get a dash, `<pre>` keeps its spacing, and styling, images and borders are dropped.

## MLLP and other TCP framings

The `mllp` source and destination speak MLLP by default. The same connectors handle the other ways systems put messages on a TCP connection, client-mode listeners and TLS.

```jsonc
// a lab analyser that frames messages with STX and ETX and connects to us over mutual TLS
"source": { "type": "mllp", "port": 7100, "framing": "custom", "startBytes": "02", "endBytes": "03",
  "tls": { "certificatePath": "/etc/switchboard/north-hub.pfx", "certificatePassword": "${env:HUB_PFX_PASSWORD}",
           "requireClientCertificate": true, "trustedFingerprints": ["3F:A1:..."] } }

// pull messages from a system that listens and expects us to connect
"source": { "type": "mllp", "mode": "client", "host": "ris.north.example", "port": 5200, "reconnectSeconds": 10 }

// send over TLS, pinning a self-signed certificate, and refuse ACKs for another message
{ "type": "mllp", "name": "emr", "host": "emr.north.example", "port": 6671, "validateControlId": true,
  "tls": { "trustedFingerprints": ["9C:0D:..."] } }
```

| Setting | Default | Meaning |
|---|---|---|
| `framing` | `mllp` | `mllp` (VT ... FS CR), `custom` or `raw`. |
| `startBytes`, `endBytes` | none | For `custom`: hex bytes such as `02` and `03`, or `1C 0D`. The start may be empty; `endBytes` of `0A` reads one message per line. |
| `rawPauseMilliseconds` | 1000 | For `raw`: a message ends when the peer closes its side of the connection or sends nothing for this long. |
| `mode` (source) | `server` | `client` connects to `host`:`port` and reads what the other side sends, answering on the same connection; it reconnects after `reconnectSeconds`. A client-mode source does not take its port on this server, so it never clashes with a listener. |
| `validateControlId` (destination) | `false` | With `requireAck`, the ACK's MSA-2 must equal the message's MSH-10. A mismatch closes the connection and the message is retried, so an ACK left over from an earlier message is never taken for this one. |
| `successCodes` (destination) | `AA`, `CA` | With `requireAck`, the MSA-1 codes that count as delivered, for receivers that answer a stored message with `AE` or only ever with `CA`. A positive code left off the list fails the message for good, since a retry would get the same answer; other codes keep their usual meaning (`AR` and `CR` permanent, the rest retried). |
| `tls.certificatePath`, `tls.certificatePassword` | none | A PKCS#12 file. A listener must have one to use TLS; a sender or client-mode source presents it when the server asks for a client certificate. |
| `tls.requireClientCertificate` (listener) | `false` | Mutual TLS: the client must present a certificate that chains to a trusted root or is listed in `trustedFingerprints`. The subject of the client's certificate goes into the sourceMap as `clientCertificate`. |
| `tls.trustedFingerprints` | none | SHA-256 hashes of peer certificates to accept without a trusted issuer: self-signed servers for a sender, client certificates for a listener. |
| `tls.serverName` (sender) | the host | The name the server's certificate must carry. |
| `tls.trustAnyCertificate` (sender) | `false` | Skips the server check. Test systems only. |

A failed handshake, an untrusted server certificate or a missing client certificate file is retried from the queue like a refused connection. With `custom` or `raw` framing the sender still reads the answer as an HL7 ACK when `requireAck` is on; set `requireAck: false` for receivers that answer with something else or not at all. Reads are never cancelled part-way: a connection idle past `idleTimeoutSeconds` is closed, and a raw-mode pause leaves the read pending for the next message, so TLS streams stay consistent.

### Generated ACKs

Any HL7 v2 channel that answers the sender itself (no `respondFrom`, or a destination that returned nothing) builds the ACK from `source.ack`:

```jsonc
"source": { "type": "mllp", "port": 6661,
  "ack": { "acceptCode": "CA", "errorCode": "CE", "rejectCode": "CR", "errorText": "Not processed by NORTH", "useMsh15": true } }
```

| Setting | Default | Meaning |
|---|---|---|
| `acceptCode`, `errorCode`, `rejectCode` | `AA`, `AE`, `AR` | MSA-1 for a processed message, a failed one and one that could not be parsed. Enhanced-mode codes (`CA`, `CE`, `CR`) are allowed; a positive code for a failure, or the reverse, is refused. |
| `acceptText`, `errorText`, `rejectText` | none | A fixed MSA-3. Without one, a positive ACK has no text and an error or reject carries the reason. The reason always goes into ERR-8. |
| `useMsh15` | `false` | Follow the sender's MSH-15 (accept acknowledgement type): `NE` gets no ACK, `SU` only positive ones, `ER` only errors, `AL` or an empty field always. Messages that cannot be parsed are always answered. |

A channel with [`hl7Validation`](data-types.md#strict-hl7-validation) answers a message that fails it with `AR` (or `AE`), mapped through these codes.

## HTTP source

An `http` source accepts `POST` and `PUT` requests. By default it is served on Switchboard's own port under `/in/<path>`. With `port` it gets a listener of its own instead, a small Kestrel host that opens when the channel starts and closes when it stops or pauses, so a partner that cannot change its URL keeps the address it had on the old engine.

```jsonc
{ "type": "http", "port": 8443, "host": "0.0.0.0", "path": "lab",
  "tls": { "certificatePath": "/certs/lab.pem", "keyPath": "/certs/lab.key" },
  "bearerTokens": ["${env:LAB_TOKEN_A}", "${env:LAB_TOKEN_B}"] }
```

| Setting | Default | Meaning |
|---|---|---|
| `path` | required without `port` | Under `/in/` on the server's port. With `port` it is the context path on that port: `lab` accepts `/lab` and everything below it, and an empty path accepts every path. |
| `port` | none | Listen on this port with the channel's own listener. It serves only this channel: the console, the API and other channels are not reachable through it. Other methods get 405, other paths 404. |
| `host` | `0.0.0.0` | The IP address the own listener binds to, such as `127.0.0.1` behind a reverse proxy. |
| `tls.certificatePath` | none | Turns on HTTPS on the own port: a PKCS#12 (`.pfx`) file, or a PEM certificate with `tls.keyPath`. Paths may be `${env:NAME}`. Under `/in/` the server's own HTTPS settings apply instead. |
| `tls.keyPath` | none | The PEM private key, for a PEM certificate. |
| `tls.certificatePassword` | none | The `.pfx` password, or the password of an encrypted PEM key. Use `${env:NAME}`. |
| `apiKey` | none | Callers send it in `X-Api-Key`. |
| `username` with `password` or `passwordHash` | none | HTTP Basic. `passwordHash` takes what `dotnet Switchboard.Server.dll hash-password "secret"` prints (PBKDF2-SHA256), so the password itself is stored nowhere; a password that verified is remembered for the life of the process as a keyed digest, so a sender that authenticates on every request does not pay the key derivation each time. |
| `bearerTokens` | none | `Authorization: Bearer <token>` with any of these static tokens. Each may be `${env:NAME}`. Basic and bearer both use the Authorization header, so a source takes one or the other. |

Every check that is set must pass; with none set, anyone who can reach the port can post. Secrets are compared as hashes in constant time. The same authentication settings apply to the `soap` source.

Validation refuses a port that another enabled channel listens on (HTTP, MLLP or DICOM) and the ports of the Switchboard server itself, read from the settings Kestrel reads (`Urls`, `ASPNETCORE_URLS`, `HTTP_PORTS`, `HTTPS_PORTS`, `Kestrel:Endpoints`). A port held by another program only shows when the channel starts: the channel fails with "Port 8443 on 0.0.0.0 is already in use by another program", which appears on the dashboard and in the events.

Besides `connector`, `method`, `contentType` and `query`, the sourceMap holds:

| Key | Value |
|---|---|
| `remoteAddress` | The caller's address. |
| `path` | Under `/in/`, the path after `/in/`; on an own port, the full request path, such as `/lab/results`. |
| `queryParameters` | The query string as an object, a parameter given twice joined with commas: `sourceMap.get('queryParameters')['ward']`. |
| `headers` | The request headers as an object, names case-insensitive: `sourceMap.get('headers')['X-Trace']`. Credentials (`Authorization`, `X-Api-Key`, cookies and headers named like a token or password) read `[redacted]`, so they are never stored with the message. |

The reply (status code, content type and headers from the processed message) is described in [web-services.md](web-services.md#http-source-responses).

### Containers

Inside Docker an own port has to be published like an MLLP port, and the listener should bind to `0.0.0.0`:

```yaml
services:
  switchboard:
    ports:
      - "8080:8080"   # console, API and /in/ sources
      - "6661:6661"   # ADT in (MLLP)
      - "8443:8443"   # lab results in (HTTPS on its own port)
    volumes:
      - ./certs:/certs:ro
```

The certificate files must be readable by the container's user (`$APP_UID`).

## HTTP sender

An `http` destination sends the outbound message as the request body (nothing for `GET` and `DELETE`). A 2xx answer is a delivery and its body is stored as the response; 408, 429, 5xx and network errors are retried from the queue, and other 4xx answers fail the message, since sending the same request again would get the same answer.

```jsonc
{ "type": "http", "name": "registry", "method": "POST", "url": "https://registry.north.example/api/patients",
  "contentType": "application/json",
  "queryParameters": { "mrn": "${PID-3.1}", "source": "north" },
  "authentication": "digest", "username": "feed", "password": "${env:REGISTRY_PASSWORD}",
  "proxy": "http://proxy.north.example:3128", "proxyUsername": "gateway", "proxyPassword": "${env:PROXY_PASSWORD}" }
```

| Setting | Default | Meaning |
|---|---|---|
| `url`, `method` | required, `POST` | A template; values from the message are URL-escaped. |
| `contentType` | `application/hl7-v2` | Parameters such as `charset` are allowed; a text body gets `charset=utf-8` when none is given. |
| `headers` | none | Header values are templates. |
| `queryParameters` | none | Added after any query already in the URL; values are rendered, then escaped. |
| `authentication` | `none` | `basic` sends the user and password with every request; `digest` waits for the server's challenge and answers it, and never offers the credentials to any other scheme. |
| `username`, `password` | none | Required with `basic` and `digest`; keep the password in `${env:NAME}`. |
| `proxy` | the process settings | An `http://` proxy for this destination. Without it the usual `HTTPS_PROXY`, `HTTP_PROXY` and `NO_PROXY` variables apply. Credentials go in `proxyUsername` and `proxyPassword`, not in the URL; they are sent when the proxy asks for them. |
| `binary` | `false` | The outbound message is base64 and is sent decoded, as bytes, with `contentType`: a PDF or an image taken out of an HL7 message, for example. A message that is not base64 fails without a retry. |
| `timeoutSeconds` | 30 | No answer in time is retried. |

Multipart form uploads are not built for you; put the multipart body together in a transformer when a server needs one.

## From Mirth Connect

The importer converts the File Reader and File Writer with the `FILE`, `SFTP`, `FTP`, `S3` and `SMB` schemes, the TCP Listener and Sender in every transmission mode, the HTTP Listener on its own port and the HTTP Sender, the DICOM Listener and Sender, and the Document Writer; see [migrating-from-mirth.md](migrating-from-mirth.md). WebDAV is not supported.

The SOAP web service source and destination, and the HTTP source's response settings, are described in [web-services.md](web-services.md).
