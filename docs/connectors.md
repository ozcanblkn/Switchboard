# File transfer connectors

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

## From Mirth Connect

The importer converts the File Reader and File Writer with the `FILE`, `SFTP`, `FTP`, `S3` and `SMB` schemes; see [migrating-from-mirth.md](migrating-from-mirth.md). WebDAV is not supported.

The SOAP web service source and destination, and the HTTP source's response settings, are described in [web-services.md](web-services.md).
