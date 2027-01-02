// Form editor for channel definitions. It edits the same JSON object the JSON view shows, so the two never disagree:
// every control writes straight into the model and calls onChange. Field specs below mirror ChannelDefinition.cs.
// A spec with a group is shown in a collapsed section of that name, opened by itself when one of its fields has a value.

import { h, fill } from './dom.js';
import { icon } from './icons.js';
import { menu, tabBar, disclosure } from './ui.js';

const ENCODINGS = ['utf-8', 'iso-8859-1', 'iso-8859-9', 'windows-1252', 'windows-1254', 'us-ascii'];
const DRIVERS = [['sqlServer', 'SQL Server'], ['postgres', 'PostgreSQL'], ['mySql', 'MySQL or MariaDB'], ['sqlite', 'SQLite']];
const FRAMINGS = [['mllp', 'MLLP'], ['custom', 'Custom start and end bytes'], ['raw', 'None (until the peer closes or pauses)']];
const FRAMING = 'Framing';
const TLS = 'Encryption (TLS)';
const ADVANCED = 'Advanced';
const AUTH = 'Authentication';
const framingFields = [
  { key: 'framing', label: 'Framing', kind: 'select', options: FRAMINGS, placeholder: 'MLLP', group: FRAMING },
  { key: 'startBytes', label: 'Start bytes (hex)', placeholder: '02', hint: 'Custom framing. May be empty.', group: FRAMING },
  { key: 'endBytes', label: 'End bytes (hex)', placeholder: '03', hint: 'Custom framing, e.g. 03 or 0A for one message per line.', group: FRAMING },
  { key: 'rawPauseMilliseconds', label: 'A pause that ends a message (ms)', kind: 'number', placeholder: '1000', hint: 'No framing only.', group: FRAMING },
];
const DATA_TYPES = [['hl7v2', 'HL7 v2'], ['json', 'JSON'], ['xml', 'XML'], ['raw', 'Raw text'], ['delimited', 'Delimited (CSV)'], ['x12', 'X12 (EDI)'], ['dicom', 'DICOM']];

// an example path per data type, for placeholders and notes
const PATH_EXAMPLES = { hl7v2: 'MSH-9.1', json: 'patient.ward', xml: '/order/patient/@mrn', delimited: 'row[1].ward', x12: 'NM1[2]-03', dicom: 'modality', raw: '' };

const BATCH_SPLITS = [['hl7', 'HL7 batch: one message per MSH'], ['jsonArray', 'JSON array: one message per element'], ['delimited', 'Delimited: one message per record'],
  ['x12', 'X12: one message per transaction set'], ['script', 'Script: returns an array of strings']];

const sftpFields = [
  { key: 'connection.host', label: 'Host', required: true },
  { key: 'connection.port', label: 'Port', kind: 'number', placeholder: '22' },
  { key: 'connection.username', label: 'User', required: true },
  { key: 'connection.password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
  { key: 'connection.privateKeyPath', label: 'Private key file', group: 'Keys and host check' },
  { key: 'connection.hostKeyFingerprint', label: 'Host key fingerprint', placeholder: 'SHA256:…', hint: 'As ssh-keygen -l prints it. The first failed connection shows the key the server presented.', group: 'Keys and host check' },
  { key: 'connection.trustAnyHostKey', label: 'Trust any host key (test servers only)', kind: 'bool', group: 'Keys and host check' },
];

const ftpFields = [
  { key: 'connection.host', label: 'Host', required: true },
  { key: 'connection.security', label: 'Encryption', kind: 'select', options: [['none', 'None (plain FTP)'], ['explicit', 'Explicit TLS (AUTH TLS)'], ['implicit', 'Implicit TLS']], placeholder: 'none',
    hint: 'Plain FTP sends the password and the data unencrypted.' },
  { key: 'connection.port', label: 'Port', kind: 'number', placeholder: '21, or 990 for implicit TLS' },
  { key: 'connection.username', label: 'User', placeholder: 'anonymous' },
  { key: 'connection.password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
  { key: 'connection.passive', label: 'Passive mode', kind: 'bool', default: true, hint: 'Turn off only for servers that need active mode; it rarely works through NAT.', group: ADVANCED },
  { key: 'connection.certificateFingerprint', label: 'Certificate fingerprint (SHA-256)', placeholder: 'AB:CD:…', hint: 'For a self-signed certificate. Certificates from a trusted issuer need nothing here.', group: ADVANCED },
  { key: 'connection.trustAnyCertificate', label: 'Trust any certificate (test servers only)', kind: 'bool', group: ADVANCED },
];

const S3_CREDENTIALS = 'Credentials';
const s3Fields = [
  { key: 'connection.bucket', label: 'Bucket', required: true },
  { key: 'connection.region', label: 'Region', placeholder: 'AWS_REGION, or us-east-1' },
  { key: 'connection.endpoint', label: 'Endpoint', placeholder: 'AWS', hint: 'For MinIO and other S3-compatible stores, e.g. https://minio.example.org:9000.', group: 'Other S3-compatible stores' },
  { key: 'connection.pathStyle', label: 'Path-style addressing (endpoint/bucket/key)', kind: 'bool', hint: 'Most MinIO installations need it.', group: 'Other S3-compatible stores' },
  { key: 'connection.accessKeyId', label: 'Access key id', placeholder: 'AWS_ACCESS_KEY_ID', group: S3_CREDENTIALS },
  { key: 'connection.secretAccessKey', label: 'Secret access key', kind: 'secret', hint: 'Use ${env:NAME}, or leave both keys empty to read the AWS_* environment variables.', group: S3_CREDENTIALS },
  { key: 'connection.sessionToken', label: 'Session token', kind: 'secret', hint: 'Only for temporary credentials.', group: S3_CREDENTIALS },
];

/** The DICOM destination's connection check: a C-ECHO sent by the server, so it tests the server's own network path. */
async function dicomEcho(d) {
  const res = await fetch('/api/dicom/echo', { method: 'POST', headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ host: d.host, port: d.port, calledAeTitle: d.calledAeTitle, callingAeTitle: d.callingAeTitle, timeoutSeconds: 10 }) });
  if (res.status === 403) return 'Only administrators can run the connection check.';
  const body = await res.json().catch(() => ({}));
  if (!res.ok) return body.errors ? Object.values(body.errors).flat().join(' ') : (body.detail ?? `The check failed (HTTP ${res.status}).`);
  return body.success ? `${d.calledAeTitle} answered: ${body.response}` : `No answer: ${body.error}`;
}

const webAuthFields = [
  { key: 'apiKey', label: 'Required X-Api-Key', kind: 'secret', hint: 'Leave every field here empty to accept any caller that can reach the port.', group: AUTH },
  { key: 'username', label: 'Basic authentication user', group: AUTH },
  { key: 'password', label: 'Basic authentication password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.', group: AUTH },
  { key: 'passwordHash', label: 'Basic authentication password hash', placeholder: 'pbkdf2-sha256$…', hint: 'Instead of the password: what hash-password prints, so the password is stored nowhere.', group: AUTH },
  { key: 'bearerTokens', label: 'Accepted bearer tokens', kind: 'list', placeholder: 'none', hint: 'Comma-separated, each may be ${env:NAME}. Basic authentication and bearer tokens cannot be combined.', group: AUTH },
];

const OWN_PORT = 'Own port and HTTPS';

const readerAdvanced = (extra = []) => [
  ...extra,
  { key: 'splitBatch', label: 'Split HL7 batch files into messages', kind: 'bool', default: true, hint: 'Ignored when a batch split is chosen under Batch processing.', group: ADVANCED },
  { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED },
];

export const SOURCES = {
  mllp: {
    label: 'MLLP listener', icon: 'plug', blurb: 'Receives HL7 over TCP, the way most hospital systems send it.',
    template: { type: 'mllp', port: 6661 },
    fields: [
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'host', label: 'Listen on', placeholder: '0.0.0.0', hint: 'In client mode, the host to connect to.' },
      { key: 'mode', label: 'Connection', kind: 'select', options: [['server', 'Listen for senders'], ['client', 'Connect to the sender']], placeholder: 'Listen for senders' },
      { key: 'reconnectSeconds', label: 'Reconnect after (s)', kind: 'number', placeholder: '10', hint: 'Client mode.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED },
      { key: 'maxConnections', label: 'Max connections', kind: 'number', placeholder: '100', group: ADVANCED },
      { key: 'idleTimeoutSeconds', label: 'Close idle connections after (s)', kind: 'number', placeholder: 'never', group: ADVANCED },
      ...framingFields,
      { key: 'tls.certificatePath', label: 'TLS certificate (.pfx)', hint: 'Turns on TLS. Required to listen with TLS; optional in client mode.', group: TLS },
      { key: 'tls.certificatePassword', label: 'Certificate password', kind: 'secret', hint: 'Use ${env:NAME}.', group: TLS },
      { key: 'tls.requireClientCertificate', label: 'Require a client certificate (mutual TLS)', kind: 'bool', group: TLS },
      { key: 'tls.trustedFingerprints', label: 'Trusted certificate fingerprints (SHA-256)', kind: 'list', placeholder: 'trusted issuers only', hint: 'Peer certificates to accept without a trusted issuer, comma-separated.', group: TLS },
    ],
  },
  http: {
    label: 'HTTP endpoint', icon: 'globe', blurb: 'Accepts POST and PUT requests on a path of this server, or on a port of its own.',
    template: { type: 'http', path: 'inbound' },
    fields: [
      { key: 'path', label: 'Path', required: (s) => s.port == null, prefix: (s) => (s.port == null ? '/in/' : `:${s.port}/`),
        hint: 'With a port of its own this is the context path on that port; empty accepts every path.' },
      { key: 'port', label: 'Port', kind: 'number', placeholder: 'the server\'s port, under /in/',
        hint: 'A listener of the channel\'s own, opened and closed with it, for senders that cannot change their address. Publish the port when Switchboard runs in a container.', group: OWN_PORT },
      { key: 'host', label: 'Listen on', placeholder: '0.0.0.0', hint: 'An IP address of this server.', group: OWN_PORT },
      { key: 'tls.certificatePath', label: 'HTTPS certificate (.pfx or .pem)', hint: 'Turns on HTTPS on the own port. Use ${env:NAME} for a path that differs per server.', group: OWN_PORT },
      { key: 'tls.keyPath', label: 'Private key (.pem)', hint: 'For a PEM certificate; leave empty for a .pfx file.', group: OWN_PORT },
      { key: 'tls.certificatePassword', label: 'Certificate or key password', kind: 'secret', hint: 'Use ${env:NAME}.', group: OWN_PORT },
      { key: 'responseContentType', label: 'Response content type', placeholder: 'text/plain', hint: 'Templates allowed, e.g. ${replyType}.', group: 'Response' },
      { key: 'responseStatusCode', label: 'Response status code', placeholder: '200, or 202 without a response',
        hint: 'A number or a template such as ${httpStatus}, read after processing (set it in a postprocessor or a step).', group: 'Response' },
      { key: 'responseHeaders', label: 'Response headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value template', group: 'Response' },
      ...webAuthFields,
    ],
  },
  soap: {
    label: 'SOAP web service', icon: 'envelopeCode', blurb: 'Accepts SOAP 1.1 and 1.2 envelopes and answers with a SOAP response or fault.',
    template: { type: 'soap', path: 'ws/adt', messageElement: 'arg0' },
    fields: [
      { key: 'path', label: 'Path', required: true, prefix: '/in/' },
      { key: 'messageElement', label: 'Message element', placeholder: 'first element in the body, as XML',
        hint: 'Local name of the element that carries the message, e.g. arg0. Its text becomes the message.' },
      { key: 'operation', label: 'Operation (WSDL)', placeholder: 'acceptMessage', group: 'WSDL' },
      { key: 'namespace', label: 'Namespace (WSDL)', placeholder: 'urn:switchboard:ws', group: 'WSDL' },
      { key: 'wsdl', label: 'Serve a WSDL at /in/<path>?wsdl', kind: 'bool', default: true, group: 'WSDL' },
      { key: 'faultOnError', label: 'Answer with a SOAP Fault when the message fails', kind: 'bool', default: true, hint: 'The channel response (an AE, for example) goes into the fault detail.', group: 'Response' },
      { key: 'responseXml', label: 'Send an XML response as XML, not as text in <return>', kind: 'bool', group: 'Response' },
      ...webAuthFields,
    ],
  },
  file: {
    label: 'File reader', icon: 'folder', blurb: 'Polls a folder and reads each file as one message or a batch.',
    template: { type: 'file', directory: 'in', pattern: '*.hl7' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, wide: true, hint: 'A local path, a UNC path such as \\\\fileserver\\hl7 on Windows, or a mounted share on Linux.' },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '5' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      { key: 'errorDirectory', label: 'Move unreadable files to' },
      ...readerAdvanced([{ key: 'minAgeSeconds', label: 'Skip files younger than (s)', kind: 'number', placeholder: '2', group: ADVANCED }]),
    ],
  },
  sftp: {
    label: 'SFTP reader', icon: 'folderLock', blurb: 'Polls a folder on an SSH server.',
    template: { type: 'sftp', connection: { host: '', username: '' }, directory: 'outbound' },
    fields: [...sftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      ...readerAdvanced()],
  },
  ftp: {
    label: 'FTP reader', icon: 'server', blurb: 'Polls a folder on an FTP or FTPS server.',
    template: { type: 'ftp', connection: { host: '' }, directory: 'outbound' },
    fields: [...ftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      ...readerAdvanced([{ key: 'minAgeSeconds', label: 'Skip files younger than (s)', kind: 'number', placeholder: '2', group: ADVANCED }])],
  },
  s3: {
    label: 'S3 reader', icon: 'bucket', blurb: 'Polls a prefix in an Amazon S3 or MinIO bucket.',
    template: { type: 's3', connection: { bucket: '' }, prefix: 'inbound/' },
    fields: [...s3Fields,
      { key: 'prefix', label: 'Prefix', placeholder: 'top of the bucket', hint: 'Read like a folder: objects under deeper prefixes are ignored.' },
      { key: 'pattern', label: 'Object name pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'moveTo', label: 'Move read objects to prefix', placeholder: 'e.g. processed/', hint: 'Empty deletes them after reading.' },
      ...readerAdvanced()],
  },
  database: {
    label: 'Database reader', icon: 'database', blurb: 'Runs a query on a timer; each row becomes a message.',
    template: { type: 'database', driver: 'sqlServer', connectionString: 'Server=db;Database=Interface;User Id=switchboard;Password=${env:DB_PASSWORD};TrustServerCertificate=true', query: 'SELECT TOP 100 id, payload FROM outbox WHERE processed = 0 ORDER BY id', messageColumn: 'payload', afterRead: 'UPDATE outbox SET processed = 1 WHERE id = @id' },
    fields: [
      { key: 'driver', label: 'Database', kind: 'select', options: DRIVERS, required: true },
      { key: 'connectionString', label: 'Connection string', required: true, wide: true, hint: 'Passwords as ${env:NAME}.' },
      { key: 'query', label: 'Query', kind: 'code', lang: 'sql', required: true },
      { key: 'messageColumn', label: 'Message column', hint: 'Empty sends the whole row as a JSON object.' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'afterRead', label: 'After each row', kind: 'code', lang: 'sql', hint: 'Runs once the row is stored. Columns are available as @name.' },
      { key: 'maxRows', label: 'Rows per poll', kind: 'number', placeholder: '100', group: ADVANCED },
    ],
  },
  dicom: {
    label: 'DICOM listener', icon: 'scan', blurb: 'Receives images and other objects with C-STORE, and answers C-ECHO.',
    template: { type: 'dicom', port: 11112, aeTitle: 'SWITCHBOARD' },
    fields: [
      { key: 'port', label: 'Port', kind: 'number', required: true, hint: '104 is the registered DICOM port; 11112 needs no special rights.' },
      { key: 'aeTitle', label: 'AE title', placeholder: 'any', hint: 'Peers must call this AE title. Empty accepts any.' },
      { key: 'allowedCallingAeTitles', label: 'Accept calls from', kind: 'list', placeholder: 'any AE title', hint: 'Comma-separated calling AE titles, e.g. NORTH_CT, NORTH_MR.' },
      { key: 'host', label: 'Listen on', placeholder: '0.0.0.0', group: ADVANCED },
      { key: 'sopClasses', label: 'SOP classes', kind: 'list', placeholder: 'every storage class', hint: 'Comma-separated UIDs, e.g. 1.2.840.10008.5.1.4.1.1.2 for CT images.', group: ADVANCED },
      { key: 'maxObjectMegabytes', label: 'Largest object (MB)', kind: 'number', placeholder: '256', group: ADVANCED },
      { key: 'maxAssociations', label: 'Max associations', kind: 'number', placeholder: '50', group: ADVANCED },
    ],
  },
  channel: {
    label: 'Channel reader', icon: 'route', blurb: 'Receives messages other channels send with a channel destination.',
    template: { type: 'channel' }, fields: [],
  },
  script: {
    label: 'JavaScript poller', icon: 'code', blurb: 'Runs a script on a timer; whatever it returns becomes a message.',
    template: { type: 'script', code: 'return null; // return a string or an array of strings', pollSeconds: 10 },
    fields: [
      { key: 'code', label: 'Script', kind: 'code', required: true },
      { key: 'pollSeconds', label: 'Run every (s)', kind: 'number', placeholder: '10' },
    ],
  },
};

const PROXY = 'Proxy';
export const DESTINATIONS = {
  mllp: {
    label: 'MLLP sender', icon: 'plug', blurb: 'Sends HL7 over TCP and waits for the ACK.',
    template: { type: 'mllp', name: 'emr', host: 'localhost', port: 6670 },
    fields: [
      { key: 'host', label: 'Host', required: true },
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'requireAck', label: 'Wait for an ACK', kind: 'bool', default: true },
      { key: 'keepConnectionOpen', label: 'Keep the connection open', kind: 'bool', default: true, group: ADVANCED },
      { key: 'validateControlId', label: 'Refuse an ACK for another control id (MSA-2)', kind: 'bool', group: ADVANCED },
      { key: 'successCodes', label: 'ACK codes that count as delivered', kind: 'list', placeholder: 'AA, CA', hint: 'A positive code left off fails the message; AE and CE are retried.', group: ADVANCED },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED },
      ...framingFields,
      { key: 'tls.trustedFingerprints', label: 'Trusted server fingerprints (SHA-256)', kind: 'list', placeholder: 'trusted issuers only', hint: 'Filling in any field here turns TLS on.', group: TLS },
      { key: 'tls.serverName', label: 'Server name', placeholder: 'the host', group: TLS },
      { key: 'tls.certificatePath', label: 'Client certificate (.pfx)', hint: 'For receivers that require mutual TLS.', group: TLS },
      { key: 'tls.certificatePassword', label: 'Certificate password', kind: 'secret', group: TLS },
      { key: 'tls.trustAnyCertificate', label: 'Trust any server certificate (test systems only)', kind: 'bool', group: TLS },
    ],
  },
  http: {
    label: 'HTTP sender', icon: 'globe', blurb: 'Calls a REST or other HTTP API.',
    template: { type: 'http', name: 'api', url: 'https://', contentType: 'application/json' },
    fields: [
      { key: 'url', label: 'URL', required: true, wide: true, hint: 'Templates allowed, e.g. …/Patient/${PID-3.1}' },
      { key: 'method', label: 'Method', kind: 'select', options: ['POST', 'PUT', 'PATCH', 'GET', 'DELETE'], placeholder: 'POST' },
      { key: 'contentType', label: 'Content type', placeholder: 'application/hl7-v2' },
      { key: 'headers', label: 'Headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value', group: 'Headers and parameters' },
      { key: 'queryParameters', label: 'Query parameters', kind: 'kv', keyLabel: 'Name', valueLabel: 'Value template', group: 'Headers and parameters' },
      { key: 'authentication', label: 'Authentication', kind: 'select', options: [['none', 'None'], ['basic', 'Basic'], ['digest', 'Digest']], placeholder: 'None', group: AUTH },
      { key: 'username', label: 'User', group: AUTH },
      { key: 'password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.', group: AUTH },
      { key: 'proxy', label: 'Proxy', placeholder: 'the server\'s HTTPS_PROXY setting', hint: 'For example http://proxy.north.example:3128.', group: PROXY },
      { key: 'proxyUsername', label: 'Proxy user', group: PROXY },
      { key: 'proxyPassword', label: 'Proxy password', kind: 'secret', group: PROXY },
      { key: 'binary', label: 'The message is base64: send it decoded, as bytes', kind: 'bool', hint: 'For a PDF or an image taken from the message.', group: ADVANCED },
    ],
  },
  soap: {
    label: 'SOAP web service', icon: 'envelopeCode', blurb: 'Calls a SOAP service with the message in the body.',
    template: { type: 'soap', name: 'service', url: 'https://', body: '<submit xmlns="urn:example">\n  <message>${message}</message>\n</submit>' },
    fields: [
      { key: 'url', label: 'Service URL', required: true, wide: true, hint: 'Templates allowed.' },
      { key: 'version', label: 'SOAP version', kind: 'select', options: [['soap11', 'SOAP 1.1'], ['soap12', 'SOAP 1.2']], placeholder: 'SOAP 1.1' },
      { key: 'soapAction', label: 'SOAP action', placeholder: 'none' },
      { key: 'body', label: 'Body', kind: 'code', lang: 'xml', required: true,
        hint: '${message} inserts the message escaped, ${messageXml} inserts XML as it is; other placeholders are escaped too. A whole envelope is sent as it is.' },
      { key: 'header', label: 'SOAP header', kind: 'code', lang: 'xml', hint: 'XML placed in the envelope header. Optional.', group: ADVANCED },
      { key: 'responseElement', label: 'Store the content of this response element', placeholder: 'the whole response envelope', hint: 'Local name, e.g. return. A SOAP Fault always fails the send.', group: ADVANCED },
      { key: 'headers', label: 'HTTP headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value template', group: ADVANCED },
      { key: 'authentication', label: 'Authentication', kind: 'select', options: [['none', 'None'], ['basic', 'HTTP Basic'], ['usernameToken', 'WS-Security UsernameToken']], placeholder: 'None', group: AUTH },
      { key: 'username', label: 'User', group: AUTH },
      { key: 'password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.', group: AUTH },
      { key: 'certificateFingerprint', label: 'Server certificate fingerprint (SHA-256)', placeholder: 'AB:CD:…', hint: 'For a self-signed certificate.', group: TLS },
      { key: 'trustAnyCertificate', label: 'Trust any server certificate (test servers only)', kind: 'bool', group: TLS },
      { key: 'clientCertificatePath', label: 'Client certificate (.pfx)', hint: 'For services that require mutual TLS.', group: TLS },
      { key: 'clientCertificatePassword', label: 'Client certificate password', kind: 'secret', group: TLS },
    ],
  },
  file: {
    label: 'File writer', icon: 'folder', blurb: 'Writes each message to a file in a folder.',
    template: { type: 'file', name: 'archive', directory: 'out', fileName: '${date:yyyy-MM-dd}/${MSH-10}.hl7' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, wide: true, hint: 'A local path, a UNC path such as \\\\fileserver\\hl7 on Windows, or a mounted share on Linux.' },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7', hint: 'Templates allowed; subfolders are created.' },
      { key: 'append', label: 'Append to the file if it exists', kind: 'bool' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED },
    ],
  },
  sftp: {
    label: 'SFTP upload', icon: 'folderLock', blurb: 'Uploads each message to an SSH server.',
    template: { type: 'sftp', name: 'partner', connection: { host: '', username: '' }, directory: 'inbound' },
    fields: [...sftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED }],
  },
  ftp: {
    label: 'FTP upload', icon: 'server', blurb: 'Uploads each message to an FTP or FTPS server.',
    template: { type: 'ftp', name: 'partner', connection: { host: '' }, directory: 'inbound' },
    fields: [...ftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7', hint: 'Uploaded as name.part, then renamed.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED }],
  },
  s3: {
    label: 'S3 upload', icon: 'bucket', blurb: 'Stores each message as an object in a bucket.',
    template: { type: 's3', name: 'archive', connection: { bucket: '' }, prefix: 'hl7/', fileName: '${date:yyyy-MM-dd}/${MSH-10}.hl7' },
    fields: [...s3Fields,
      { key: 'prefix', label: 'Prefix', placeholder: 'top of the bucket' },
      { key: 'fileName', label: 'Object name', placeholder: '${messageId}.hl7', hint: 'Templates allowed; / makes sub-prefixes.' },
      { key: 'contentType', label: 'Content type', placeholder: 'text/plain', group: ADVANCED },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8', group: ADVANCED }],
  },
  database: {
    label: 'Database writer', icon: 'database', blurb: 'Runs an insert or update for each message.',
    template: { type: 'database', name: 'warehouse', driver: 'sqlServer', connectionString: 'Server=db;Database=Warehouse;User Id=switchboard;Password=${env:DB_PASSWORD};TrustServerCertificate=true', statement: 'INSERT INTO admissions (control_id, mrn, message) VALUES (@id, @mrn, @message)', parameters: { id: '${MSH-10}', mrn: '${PID-3.1}' } },
    fields: [
      { key: 'driver', label: 'Database', kind: 'select', options: DRIVERS, required: true },
      { key: 'connectionString', label: 'Connection string', required: true, wide: true },
      { key: 'statement', label: 'Statement', kind: 'code', lang: 'sql', required: true, hint: '@message is always available.' },
      { key: 'parameters', label: 'Parameters', kind: 'kv', keyLabel: 'Name (without @)', valueLabel: 'Value template' },
    ],
  },
  smtp: {
    label: 'E-mail', icon: 'mail', blurb: 'Sends the message, or a text made from it, by e-mail.',
    template: { type: 'smtp', name: 'email', host: 'smtp.example.org', port: 587, from: 'switchboard@example.org', to: '', subject: 'Message ${MSH-10} from ${channelName}' },
    fields: [
      { key: 'host', label: 'SMTP server', required: true },
      { key: 'port', label: 'Port', kind: 'number', placeholder: '587' },
      { key: 'from', label: 'From', required: true },
      { key: 'to', label: 'To', required: true, hint: 'Comma-separated; templates allowed.' },
      { key: 'cc', label: 'Cc' },
      { key: 'subject', label: 'Subject', wide: true },
      { key: 'body', label: 'Body', kind: 'code', lang: 'text', hint: 'Empty sends the message itself.' },
      { key: 'security', label: 'Security', kind: 'select', options: [['auto', 'Automatic'], ['startTls', 'STARTTLS'], ['sslOnConnect', 'TLS on connect'], ['none', 'None']], placeholder: 'auto', group: 'Sign-in and security' },
      { key: 'username', label: 'User', group: 'Sign-in and security' },
      { key: 'password', label: 'Password', kind: 'secret', group: 'Sign-in and security' },
      { key: 'attachMessage', label: 'Attach the message as a file', kind: 'bool', group: 'Attachment' },
      { key: 'attachmentName', label: 'Attachment name', placeholder: 'message-${messageId}.txt', group: 'Attachment' },
    ],
  },
  dicom: {
    label: 'DICOM sender', icon: 'scan', blurb: 'Sends the stored object to a PACS with C-STORE.',
    template: { type: 'dicom', name: 'pacs', host: '', port: 104, calledAeTitle: 'PACS' },
    fields: [
      { key: 'host', label: 'Host', required: true },
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'calledAeTitle', label: 'Called AE title', required: true, hint: 'The AE title of the receiving system.' },
      { key: 'callingAeTitle', label: 'Calling AE title', placeholder: 'SWITCHBOARD', hint: 'The receiving system usually has to know it.' },
      { key: 'echo', label: 'Send C-ECHO', kind: 'action', run: dicomEcho, hint: 'The server calls the peer with the values above, saved or not, and shows the answer.' },
    ],
  },
  document: {
    label: 'Document writer', icon: 'document', blurb: 'Writes a PDF, HTML or text document made from the message.',
    template: { type: 'document', name: 'report', directory: 'out/documents', fileName: '${date:yyyy-MM-dd}/${messageId}.pdf' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, hint: 'A local path, a UNC path on Windows, or a mounted share on Linux.' },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.pdf', hint: 'Templates allowed; subfolders are created.' },
      { key: 'format', label: 'Format', kind: 'select', options: [['pdf', 'PDF'], ['html', 'HTML'], ['text', 'Plain text']], placeholder: 'PDF' },
      { key: 'title', label: 'Title', placeholder: 'none', hint: 'Printed at the top. Templates allowed, e.g. Result for ${PID-5.1}.' },
      { key: 'template', label: 'Template', kind: 'code', lang: 'text', hint: 'Empty writes the message itself. ${message} inserts the message; other ${...} values work as everywhere.' },
      { key: 'htmlTemplate', label: 'The template is HTML', kind: 'bool', hint: 'HTML output keeps it, with values escaped. PDF and text output turn it into text: no styling, images or borders.', group: 'Layout' },
      { key: 'pageSize', label: 'Page size (PDF)', kind: 'select', options: [['a4', 'A4'], ['letter', 'Letter']], placeholder: 'A4', group: 'Layout' },
      { key: 'fontSize', label: 'Font size (PDF, pt)', kind: 'number', placeholder: '10', group: 'Layout' },
      { key: 'monospaced', label: 'Fixed-width font (PDF)', kind: 'bool', default: true, hint: 'Keeps HL7 segments and columns aligned. PDF text uses the Windows-1252 letters; others lose their accents.', group: 'Layout' },
    ],
  },
  channel: {
    label: 'Channel writer', icon: 'route', blurb: 'Hands the message to another channel on this engine.',
    template: { type: 'channel', name: 'next', channelId: '' },
    fields: [{ key: 'channelId', label: 'Channel', kind: 'channel', required: true }],
  },
  script: {
    label: 'JavaScript', icon: 'code', blurb: 'Runs a script that sends the message however it needs to.',
    template: { type: 'script', name: 'script', code: "logger.info('sending ' + msg['MSH-10']);\nreturn 'ok';" },
    fields: [{ key: 'code', label: 'Script', kind: 'code', required: true }],
  },
};

const STEPS = {
  set: { label: 'Set a field', template: { type: 'set', field: 'MSH-5', value: '' }, fields: [{ key: 'field', label: 'Field', required: true }, { key: 'value', label: 'Value', hint: 'Templates allowed.' }] },
  copy: { label: 'Copy a field', template: { type: 'copy', from: '', to: '' }, fields: [{ key: 'from', label: 'From', required: true }, { key: 'to', label: 'To', required: true }] },
  map: {
    label: 'Translate a code', template: { type: 'map', field: '', lookup: '' },
    fields: [{ key: 'field', label: 'Field', required: true }, { key: 'target', label: 'Write to', hint: 'Empty writes back to the same field.' },
      { key: 'lookup', label: 'Lookup table', kind: 'lookup' }, { key: 'default', label: 'When there is no match', hint: 'Empty keeps the original value.' },
      { key: 'table', label: 'Or an inline table', kind: 'kv', keyLabel: 'Code', valueLabel: 'Becomes' }],
  },
  replace: { label: 'Find and replace', template: { type: 'replace', field: '', pattern: '', replacement: '' }, fields: [{ key: 'field', label: 'Field', required: true }, { key: 'pattern', label: 'Pattern (regex)', required: true }, { key: 'replacement', label: 'Replace with' }] },
  removeSegment: { label: 'Remove segments', template: { type: 'removeSegment', segment: 'NTE' }, fields: [{ key: 'segment', label: 'Segment', required: true }] },
  toMap: {
    label: 'Save to a map', template: { type: 'toMap', key: '', field: '' },
    fields: [{ key: 'key', label: 'Key', required: true }, { key: 'field', label: 'Field', required: true },
      { key: 'map', label: 'Map', kind: 'select', options: [['channel', 'channelMap'], ['response', 'responseMap'], ['globalChannel', 'globalChannelMap'], ['global', 'globalMap']], placeholder: 'channel' }],
  },
  script: { label: 'JavaScript', template: { type: 'script', code: "msg['PV1-3.1'] = msg['PV1-3.1'].trim();" }, fields: [{ key: 'code', label: 'Script', kind: 'code', required: true }] },
  destinationSet: {
    label: 'Choose destinations', sourceOnly: true, withFilter: true, template: { type: 'destinationSet', action: 'removeAllExcept', destinations: [] },
    fields: [
      { key: 'action', label: 'Action', kind: 'select', options: [['remove', 'Do not send to the ticked destinations'], ['removeAllExcept', 'Send only to the ticked destinations'], ['removeAll', 'Send to no destination']], placeholder: 'do not send to the ticked destinations' },
      { key: 'destinations', label: 'Destinations', kind: 'destinations', hint: 'Skipped destinations are stored as filtered, with the reason. In a script: destinationSet.remove(\'name\') or destinationSet.removeAllExcept([\'a\', \'b\']).' },
    ],
  },
  forEach: {
    label: 'Loop over repeats', nested: true, template: { type: 'forEach', field: 'OBX[i]', steps: [] },
    fields: [
      { key: 'field', label: 'Repeating path', required: true, hint: 'Put the index where the repeat is: OBX[i], PID-3[i] or PID-5.i in HL7, results[i] in JSON, /order/item[i] in XML, row[i] for delimited records.' },
      { key: 'index', label: 'Index name', placeholder: 'i', hint: 'The steps inside use it in paths (OBX[i]-5), in values (${i}) and as a variable in scripts. It counts from 1, or from 0 in JSON paths. A loop inside a loop needs another name.' },
    ],
  },
};

const OPERATORS = [['equals', 'equals'], ['notEquals', 'does not equal'], ['in', 'is one of'], ['notIn', 'is not one of'], ['contains', 'contains'],
  ['startsWith', 'starts with'], ['matches', 'matches regex'], ['exists', 'has a value'], ['notExists', 'is empty'], ['script', 'script returns true']];

// ---------------------------------------------------------------- model helpers

const get = (obj, path) => path.split('.').reduce((o, k) => (o == null ? undefined : o[k]), obj);

function set(obj, path, value) {
  const keys = path.split('.');
  const chain = [obj];
  for (const k of keys.slice(0, -1)) chain.push(chain.at(-1)[k] ??= {});
  const last = keys.at(-1);
  if (value !== undefined && value !== '') { chain.at(-1)[last] = value; return; }
  delete chain.at(-1)[last];
  // a nested block left empty (tls with every field cleared) would otherwise still switch the feature on
  for (let i = keys.length - 1; i > 0 && Object.keys(chain[i]).length === 0; i--) delete chain[i - 1][keys[i - 1]];
}

const clone = (o) => structuredClone(o);

/** Keeps the fields every source or destination has (name, filter, queue...) when its type changes. */
function retype(old, template, common) {
  const next = clone(template);
  for (const k of common) if (old[k] !== undefined) next[k] = old[k];
  return next;
}

function codeArea(value, onInput, rows = 6, label) {
  const area = h('textarea', { class: 'code-input', rows, spellcheck: 'false', 'aria-label': label }, value ?? '');
  area.addEventListener('keydown', (e) => {
    if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); area.setRangeText('  ', area.selectionStart, area.selectionEnd, 'end'); area.dispatchEvent(new Event('input')); }
  });
  area.addEventListener('input', () => onInput(area.value));
  return area;
}

const hasValue = (v) => v !== undefined && v !== null && v !== '' && !(Array.isArray(v) && !v.length) && !(typeof v === 'object' && !Array.isArray(v) && !Object.keys(v).length);

// ---------------------------------------------------------------- field rendering

let seq = 0;
const newId = () => `f${++seq}`;

/** One labelled control. base is the JSON path of obj (e.g. "destinations[1]."), so validation errors find the field. */
function control(obj, given, ctx, changed, base = '') {
  // a few specs depend on other settings (the HTTP path reads differently with a port of its own)
  const spec = { ...given, required: typeof given.required === 'function' ? given.required(obj) : given.required, prefix: typeof given.prefix === 'function' ? given.prefix(obj) : given.prefix };
  const value = get(obj, spec.key);
  const id = newId();
  const path = base + spec.key;
  const write = (v) => { set(obj, spec.key, v); changed(); };
  const kind = spec.kind ?? 'text';
  const hint = spec.hint ? h('span', { class: 'hint', id: `${id}-hint` }, spec.hint) : null;
  const described = spec.hint ? `${id}-hint` : null;

  if (kind === 'bool') {
    const input = h('input', { type: 'checkbox', id, 'aria-describedby': described, checked: (value ?? spec.default ?? false) || null, onchange: () => write(input.checked === (spec.default ?? false) ? undefined : input.checked) });
    return h('div', { class: 'field check-field wide', 'data-path': path }, h('label', { class: 'check', for: id }, input, h('span', {}, spec.label)), hint);
  }

  if (kind === 'action') {
    const out = h('span', { class: 'hint', role: 'status' });
    const button = h('button', { type: 'button', class: 'btn sm', onclick: async () => {
      button.disabled = true;
      out.textContent = 'Waiting for an answer…';
      try { out.textContent = await spec.run(obj); } catch (err) { out.textContent = err.message; } finally { button.disabled = false; }
    } }, spec.label);
    return h('div', { class: 'field wide' }, h('div', {}, button), out, hint);
  }

  if (kind === 'destinations') {
    const names = (ctx.model?.destinations ?? []).map((d) => d.name).filter(Boolean);
    const chosen = new Set(value ?? []);
    return h('fieldset', { class: 'field wide check-group', 'data-path': path }, h('legend', { class: 'label' }, spec.label),
      names.length ? names.map((n) => h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: chosen.has(n) || null, onchange: (e) => {
        if (e.target.checked) chosen.add(n); else chosen.delete(n);
        write(chosen.size ? names.filter((x) => chosen.has(x)) : undefined);
      } }), n)) : h('span', { class: 'hint' }, 'The channel has no destinations yet.'),
      hint);
  }

  if (kind === 'kv') {
    return h('div', { class: 'field wide', 'data-path': path }, h('span', { class: 'label' }, spec.label), kvEditor(obj, spec, changed), hint);
  }

  let input;
  if (kind === 'list') {
    input = h('input', { type: 'text', id, value: (value ?? []).join(', '), placeholder: spec.placeholder ?? '', spellcheck: 'false',
      oninput: () => { const items = input.value.split(',').map((t) => t.trim()).filter(Boolean); write(items.length ? items : undefined); } });
  } else if (kind === 'number') {
    input = h('input', { type: 'number', id, value: value ?? '', placeholder: spec.placeholder ?? '', required: spec.required || null, inputmode: 'numeric',
      oninput: () => write(input.value === '' ? undefined : Number(input.value)) });
  } else if (kind === 'select' || kind === 'channel' || kind === 'lookup') {
    const options = kind === 'channel' ? ctx.channels.filter((c) => c.id !== ctx.selfId).map((c) => [c.id, c.name])
      : kind === 'lookup' ? ctx.lookups.map((l) => [l, l])
      : spec.options.map((o) => (Array.isArray(o) ? o : [o, o]));
    input = h('select', { id, onchange: () => write(input.value || undefined) },
      spec.required && value ? null : h('option', { value: '' }, spec.required ? 'Choose…' : spec.placeholder ? `Default (${spec.placeholder})` : 'None'),
      options.map(([v, l]) => h('option', { value: v, selected: value === v || null }, l)),
      value && !options.some(([v]) => v === value) ? h('option', { value, selected: true }, `${value} (not found)`) : null);
  } else if (kind === 'code') {
    input = codeArea(value, (v) => write(v || undefined), spec.lang === 'sql' ? 4 : 7, spec.label);
    input.id = id;
  } else {
    input = h('input', { type: kind === 'secret' ? 'password' : 'text', id, value: value ?? '', placeholder: spec.placeholder ?? '', required: spec.required || null, readonly: spec.readonly || null,
      autocomplete: kind === 'secret' ? 'new-password' : 'off', spellcheck: 'false', oninput: () => write(input.value) });
    // values already in use elsewhere (channel groups), offered without restricting what can be typed
    if (spec.suggestions?.length) input.setAttribute('list', `${id}-list`);
  }
  if (described) input.setAttribute('aria-describedby', described);
  const wide = spec.wide || kind === 'code';
  return h('div', { class: 'field' + (wide ? ' wide' : ''), 'data-path': path },
    h('label', { for: id, class: 'label' }, spec.label, spec.required ? h('span', { class: 'req', title: 'Required' }, ' *') : null),
    spec.prefix ? h('div', { class: 'prefixed' }, h('span', {}, spec.prefix), input) : input,
    spec.suggestions?.length && kind === 'text' ? h('datalist', { id: `${id}-list` }, spec.suggestions.map((v) => h('option', { value: v }))) : null,
    hint);
}

function grid(obj, specs, ctx, changed, base) {
  return h('div', { class: 'form-grid' }, specs.map((s) => control(obj, s, ctx, changed, base)));
}

/** The fields without a group first, then one collapsed section per group. */
function fieldSet(obj, specs, ctx, changed, base = '') {
  const main = specs.filter((s) => !s.group);
  const groups = [...new Set(specs.filter((s) => s.group).map((s) => s.group))];
  return [
    main.length ? grid(obj, main, ctx, changed, base) : null,
    groups.map((g) => {
      const inGroup = specs.filter((s) => s.group === g);
      return disclosure(g, grid(obj, inGroup, ctx, changed, base), { open: inGroup.some((s) => s.kind !== 'action' && hasValue(get(obj, s.key))) });
    }),
  ];
}

function kvEditor(obj, spec, changed) {
  const box = h('div', { class: 'kv-edit' });
  const draw = () => {
    const entries = Object.entries(get(obj, spec.key) ?? {});
    const commit = (list) => { set(obj, spec.key, list.length ? Object.fromEntries(list) : undefined); changed(); };
    fill(box, entries.map(([k, v], i) => {
      const key = h('input', { type: 'text', value: k, 'aria-label': spec.keyLabel, placeholder: spec.keyLabel, spellcheck: 'false' });
      const val = h('input', { type: 'text', value: v, 'aria-label': spec.valueLabel, placeholder: spec.valueLabel, spellcheck: 'false' });
      const update = () => { const list = Object.entries(get(obj, spec.key) ?? {}); list[i] = [key.value, val.value]; commit(list); };
      key.addEventListener('change', update);
      val.addEventListener('input', update);
      return h('div', { class: 'kv-row' }, key, val, removeButton(`Remove ${k || 'row'}`, () => { commit(entries.filter((_, j) => j !== i)); draw(); }));
    }), h('button', { type: 'button', class: 'btn sm ghost add', onclick: () => { commit([...entries, [`key${entries.length + 1}`, '']]); draw(); } }, icon('plus'), 'Add row'));
  };
  draw();
  return box;
}

const removeButton = (label, onclick) => h('button', { type: 'button', class: 'btn icon-btn ghost sm', 'aria-label': label, title: label, onclick }, icon('close'));

/** A titled block inside a tab. */
function block(title, description, ...content) {
  return h('section', { class: 'form-block' },
    title ? h('div', { class: 'form-block-head' }, h('h3', {}, title), description ? h('p', {}, description) : null) : null,
    content);
}

// ---------------------------------------------------------------- connector picker

/** The chosen connector as one card with a Change button; the button opens every choice as a grid of cards. */
function connectorPicker(types, current, onPick, label) {
  const chosen = types[current] ?? { label: current, blurb: '', icon: 'plug' };
  const box = h('div', { class: 'connector' });
  let open = false;
  const draw = () => fill(box,
    h('div', { class: 'connector-current' },
      h('span', { class: 'connector-icon' }, icon(chosen.icon)),
      h('div', { class: 'grow' }, h('strong', {}, chosen.label), h('span', {}, chosen.blurb)),
      h('button', { type: 'button', class: 'btn sm', 'aria-expanded': String(open), onclick: () => { open = !open; draw(); } }, open ? 'Keep this type' : 'Change type')),
    open ? h('div', { class: 'type-grid', role: 'radiogroup', 'aria-label': label }, Object.entries(types).map(([t, s]) =>
      h('button', { type: 'button', role: 'radio', 'aria-checked': String(t === current), class: 'type-card', onclick: () => { open = false; if (t !== current) onPick(t); else draw(); } },
        h('span', { class: 'connector-icon' }, icon(s.icon)), h('span', { class: 'type-text' }, h('strong', {}, s.label), h('span', {}, s.blurb))))) : null);
  draw();
  return box;
}

// ---------------------------------------------------------------- filter and steps

// a repeating path per data type, with the index where the repeat is; data types missing here cannot iterate
const LOOP_EXAMPLES = { hl7v2: 'OBX[i]', json: 'results[i]', dicom: 'series[i]', xml: '/order/item[i]', delimited: 'row[i]' };
const LOOP_HINT = 'Put the index where the repeat is: OBX[i] (segments), PID-3[i] (repetitions) or PID-5.i (components) in HL7, results[i] in JSON, /order/item[i] in XML, row[i] for delimited records.';

/** The first of i, j, k... that no enclosing loop uses, so nested loops get names of their own. */
const freeIndex = (scope) => ['i', 'j', 'k', 'm', 'n'].find((n) => !scope.includes(n)) ?? `i${scope.length}`;

const loopExample = (type, index) => (LOOP_EXAMPLES[type] ?? 'OBX[i]').replace('[i]', `[${index}]`);

function modeSelect(value, label, onPick, words = ['all', 'any']) {
  const select = h('select', { 'aria-label': label, onchange: () => onPick(select.value) },
    h('option', { value: 'all', selected: (value ?? 'all') === 'all' || null }, words[0]), h('option', { value: 'any', selected: value === 'any' || null }, words[1]));
  return select;
}

const moveTools = (n, what, list, i, commit) => h('span', { class: 'step-tools' },
  h('button', { type: 'button', class: 'btn icon-btn ghost sm', 'aria-label': `Move ${what} ${n} up`, title: 'Move up', disabled: i === 0 || null, onclick: () => { [list[i - 1], list[i]] = [list[i], list[i - 1]]; commit(); } }, icon('up')),
  h('button', { type: 'button', class: 'btn icon-btn ghost sm', 'aria-label': `Move ${what} ${n} down`, title: 'Move down', disabled: i === list.length - 1 || null, onclick: () => { [list[i + 1], list[i]] = [list[i], list[i + 1]]; commit(); } }, icon('down')),
  removeButton(`Remove ${what} ${n}`, () => { list.splice(i, 1); commit(); }));

/** "Add rule" and, where the data type can iterate, "Add loop over repeats". */
function addRuleButtons(type, scope, add) {
  const index = freeIndex(scope);
  return h('div', { class: 'add-row' },
    h('button', { type: 'button', class: 'btn sm ghost add', onclick: () => add({ field: '', value: '' }) }, icon('plus'), 'Add rule'),
    LOOP_EXAMPLES[type] ? h('button', { type: 'button', class: 'btn sm ghost add', onclick: () => add({ op: 'forEach', field: loopExample(type, index), ...(index === 'i' ? {} : { index }), rules: [] }) }, icon('plus'), 'Add loop over repeats') : null);
}

function filterEditor(owner, changed, dataType, base) {
  const type = dataType ?? 'hl7v2';
  const box = h('div', { class: 'rules' });
  const draw = () => {
    const filter = owner.filter;
    const rules = filter?.rules ?? [];
    const ensure = () => (owner.filter ??= { rules: [] });
    // every edit that changes the shape redraws the whole filter; an emptied filter is removed, not left as { rules: [] }
    const commit = () => { if (owner.filter && !owner.filter.rules.length) delete owner.filter; changed(); draw(); };
    const mode = modeSelect(filter?.mode, 'Combine rules', (v) => { set(ensure(), 'mode', v === 'all' ? undefined : v); changed(); });
    fill(box,
      rules.length ? h('p', { class: 'sentence' }, 'Accept the message when ', mode, ' of these rules match.') : h('p', { class: 'placeholder-text' }, 'No rules: every message is accepted.'),
      ruleList(rules, `${base}filter.rules`, type, changed, commit, []),
      addRuleButtons(type, [], (rule) => { ensure().rules.push(rule); commit(); }));
  };
  draw();
  return box;
}

/** The rows of one rule list; a loop is a card holding its own list. scope: index names of the loops around it. */
function ruleList(rules, at, type, changed, commit, scope) {
  if (!rules.length) return null;
  const example = PATH_EXAMPLES[type] || 'field';
  return h('div', { class: 'rule-list' }, rules.map((rule, i) => {
    const path = `${at}[${i}]`;
    const n = scope.length ? `${scope.length + 1}.${i + 1}` : String(i + 1);
    if (rule.op === 'forEach') return loopRule(rule, rules, i, path, n, type, changed, commit, scope);
    const op = rule.op ?? 'equals';
    const field = h('input', { type: 'text', value: rule.field ?? '', placeholder: example, 'aria-label': `Rule ${n} field`, spellcheck: 'false', 'data-path': `${path}.field`, oninput: () => { set(rule, 'field', field.value); changed(); } });
    const opSel = h('select', { 'aria-label': `Rule ${n} condition`, onchange: () => {
      set(rule, 'op', opSel.value === 'equals' ? undefined : opSel.value);
      if (['in', 'notIn'].includes(opSel.value)) { rule.values = rule.values ?? (rule.value ? [rule.value] : []); delete rule.value; }
      else if (rule.values) { rule.value = rule.values[0]; delete rule.values; }
      commit();
    } }, OPERATORS.map(([v, l]) => h('option', { value: v, selected: op === v || null }, l)));
    let value = null;
    if (op === 'script') {
      value = codeArea(rule.script, (v) => { set(rule, 'script', v); changed(); }, 3, `Rule ${n} script`);
      value.dataset.path = `${path}.script`;
    } else if (['in', 'notIn'].includes(op)) {
      const input = h('input', { type: 'text', value: (rule.values ?? []).join(', '), placeholder: 'A01, A04, A08', 'aria-label': `Rule ${n} values, comma-separated`, spellcheck: 'false', 'data-path': `${path}.values`,
        oninput: () => { rule.values = input.value.split(',').map((s) => s.trim()).filter(Boolean); changed(); } });
      value = input;
    } else if (!['exists', 'notExists'].includes(op)) {
      const input = h('input', { type: 'text', value: rule.value ?? '', placeholder: 'value', 'aria-label': `Rule ${n} value`, spellcheck: 'false', 'data-path': `${path}.value`, oninput: () => { set(rule, 'value', input.value); changed(); } });
      value = input;
    }
    return h('div', { class: 'rule' + (op === 'script' ? ' script' : ''), 'data-path': path },
      h('span', { class: 'rule-n', 'aria-hidden': 'true' }, i + 1),
      op === 'script' ? null : field, opSel, value ?? h('span'),
      h('label', { class: 'check', title: 'Reverse the rule' }, h('input', { type: 'checkbox', checked: rule.negate || null, onchange: (e) => { set(rule, 'negate', e.target.checked || undefined); changed(); } }), 'not'),
      moveTools(n, 'rule', rules, i, commit));
  }));
}

/** A forEach rule: the repeating path, the index name, whether any or every repeat must pass, and the inner rules. */
function loopRule(rule, rules, i, path, n, type, changed, commit, scope) {
  const index = rule.index || 'i';
  const field = h('input', { type: 'text', class: 'loop-path', value: rule.field ?? '', placeholder: loopExample(type, index), 'aria-label': `Rule ${n}: repeating path`, spellcheck: 'false', 'data-path': `${path}.field`,
    oninput: () => { set(rule, 'field', field.value); changed(); } });
  const name = h('input', { type: 'text', class: 'loop-index', value: rule.index ?? '', placeholder: 'i', 'aria-label': `Rule ${n}: index name`, spellcheck: 'false', 'data-path': `${path}.index`,
    oninput: () => { set(rule, 'index', name.value.trim()); changed(); }, onchange: () => commit() });
  const match = modeSelect(rule.match === 'all' ? 'all' : 'any', `Rule ${n}: which repeats must pass`, (v) => { set(rule, 'match', v === 'all' ? 'all' : undefined); changed(); }, ['every repeat', 'any repeat']);
  const inner = rule.rules ?? (rule.rules = []);
  const innerScope = [...scope, index];
  return h('div', { class: 'rule-loop', 'data-path': path },
    h('div', { class: 'rule-loop-head' },
      h('span', { class: 'rule-n', 'aria-hidden': 'true' }, i + 1),
      h('span', { class: 'loop-word' }, 'For each'), field, h('span', { class: 'loop-word' }, 'as'), name,
      h('span', { class: 'loop-word' }, 'pass when'), match, h('span', { class: 'loop-word' }, 'passes'),
      h('label', { class: 'check', title: 'Reverse the rule' }, h('input', { type: 'checkbox', checked: rule.negate || null, onchange: (e) => { set(rule, 'negate', e.target.checked || undefined); changed(); } }), 'not'),
      moveTools(n, 'rule', rules, i, commit)),
    h('div', { class: 'rule-loop-body' },
      scope.length ? null : h('p', { class: 'hint' }, LOOP_HINT),
      inner.length ? h('p', { class: 'sentence' }, 'A repeat passes when ', modeSelect(rule.mode, `Rule ${n}: combine the inner rules`, (v) => { set(rule, 'mode', v === 'all' ? undefined : v); changed(); }),
        ' of these rules match. Write ', h('code', {}, `[${index}]`), ' in paths and ', h('code', {}, `\${${index}}`), ' in values.') : h('p', { class: 'placeholder-text' }, 'No rules yet: add what each repeat is checked for.'),
      ruleList(inner, `${path}.rules`, type, changed, commit, innerScope),
      addRuleButtons(type, innerScope, (r) => { inner.push(r.op === 'forEach' ? r : { ...r, field: rule.field ?? '' }); commit(); })));
}

const clipText = (t, n = 60) => { const s = String(t ?? '').replace(/\s+/g, ' ').trim(); return s.length > n ? s.slice(0, n - 1) + '…' : s; };

/** One line that says what a step does, shown while it is collapsed. */
function describeStep(step) {
  switch (step.type) {
    case 'set': return `Set ${step.field || '…'} to ${step.value ? `"${clipText(step.value, 40)}"` : 'empty'}`;
    case 'copy': return `Copy ${step.from || '…'} to ${step.to || '…'}`;
    case 'map': return `Translate ${step.field || '…'}${step.target ? ` into ${step.target}` : ''} with ${step.lookup ? `the ${step.lookup} table` : 'an inline table'}`;
    case 'replace': return `Replace /${clipText(step.pattern, 24)}/ in ${step.field || '…'}`;
    case 'removeSegment': return `Remove ${step.segment || '…'} segments`;
    case 'toMap': return `Save ${step.field || '…'} as ${step.key || '…'} in ${step.map ?? 'channel'}Map`;
    case 'script': return clipText(step.code, 70) || 'Empty script';
    case 'destinationSet': return { remove: 'Skip the ticked destinations', removeAll: 'Send to no destination', removeAllExcept: 'Send only to the ticked destinations' }[step.action ?? 'remove'];
    case 'forEach': { const n = (step.steps ?? []).length; return `For each ${step.field || '…'}${step.index ? ` as ${step.index}` : ''}: ${n} step${n === 1 ? '' : 's'}`; }
    default: return step.type;
  }
}

/** An ordered list of steps; each opens to its settings. source: the source transformer, the only place sourceOnly steps may go. */
function stepsEditor(owner, key, ctx, changed, emptyText, base, source = false) {
  const box = h('div', { class: 'steps' });
  const expanded = ctx.expanded;
  const draw = () => {
    const steps = owner[key] ?? [];
    const commit = (list) => { if (list.length) owner[key] = list; else delete owner[key]; changed(); draw(); };
    const loops = !!LOOP_EXAMPLES[ctx.model?.dataType ?? 'hl7v2'];
    const types = Object.entries(STEPS).filter(([, s]) => (source || !s.sourceOnly) && (loops || !s.nested));
    const add = menu(h('button', { type: 'button', class: 'btn sm ghost add', 'aria-haspopup': 'menu', 'aria-expanded': 'false' }, icon('plus'), 'Add step'),
      types.map(([t, s]) => ({ label: s.label, onclick: () => { const step = clone(s.template); expanded.add(step); commit([...steps, step]); } })), { align: 'start' });
    fill(box,
      steps.length ? null : h('p', { class: 'placeholder-text' }, emptyText),
      steps.length ? h('ol', { class: 'step-list' }, steps.map((step, i) => {
        const at = `${base}${key}[${i}]`;
        const spec = STEPS[step.type] ?? { label: step.type, fields: [] };
        const open = expanded.has(step);
        const move = (d) => { const list = [...steps]; [list[i], list[i + d]] = [list[i + d], list[i]]; commit(list); };
        const toggle = () => { if (open) expanded.delete(step); else expanded.add(step); draw(); };
        const type = h('select', { 'aria-label': `Step ${i + 1} type`, onchange: () => { const list = [...steps]; list[i] = retype(step, STEPS[type.value].template, ['name', 'enabled']); expanded.add(list[i]); commit(list); } },
          Object.entries(STEPS).filter(([t, s]) => source || !s.sourceOnly || step.type === t).map(([t, s]) => h('option', { value: t, selected: step.type === t || null }, s.label)));
        return h('li', { class: 'step' + (step.enabled === false ? ' off' : '') + (open ? ' open' : ''), 'data-path': at },
          h('div', { class: 'step-head' },
            h('span', { class: 'step-n' }, i + 1),
            h('button', { type: 'button', class: 'step-toggle', 'aria-expanded': String(open), onclick: toggle },
              h('span', { class: 'step-title' }, step.name || spec.label),
              h('span', { class: 'step-summary' }, describeStep(step))),
            step.enabled === false ? h('span', { class: 'tag' }, 'Off') : null,
            h('span', { class: 'step-tools' },
              h('button', { type: 'button', class: 'btn icon-btn ghost sm', 'aria-label': `Move step ${i + 1} up`, title: 'Move up', disabled: i === 0 || null, onclick: () => move(-1) }, icon('up')),
              h('button', { type: 'button', class: 'btn icon-btn ghost sm', 'aria-label': `Move step ${i + 1} down`, title: 'Move down', disabled: i === steps.length - 1 || null, onclick: () => move(1) }, icon('down')),
              removeButton(`Remove step ${i + 1}`, () => commit(steps.filter((_, j) => j !== i))))),
          open ? h('div', { class: 'step-body' },
            h('div', { class: 'form-grid' },
              h('div', { class: 'field' }, h('span', { class: 'label' }, 'Type'), type),
              (() => { const id = newId(); return h('div', { class: 'field' }, h('label', { class: 'label', for: id }, 'Description'), h('input', { type: 'text', id, value: step.name ?? '', placeholder: 'Optional', oninput: (e) => { set(step, 'name', e.target.value); changed(); } })); })(),
              h('div', { class: 'field check-field wide' }, h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: step.enabled !== false || null, onchange: (e) => { set(step, 'enabled', e.target.checked ? undefined : false); changed(); draw(); } }), 'Run this step'))),
            grid(step, spec.fields, ctx, changed, `${at}.`),
            spec.withFilter ? [h('p', { class: 'hint' }, 'Only when the message matches these rules (no rules: always).'), filterEditor(step, changed, ctx.model?.dataType ?? 'hl7v2', `${at}.`)] : null,
            spec.nested ? h('div', { class: 'loop-steps' }, h('p', { class: 'hint' }, 'Run for each repeat, in order. The repeats are counted once, before the first step.'),
              stepsEditor(step, 'steps', ctx, changed, 'No steps yet: add what to do with each repeat.', `${at}.`, source)) : null) : null);
      })) : null,
      add);
  };
  draw();
  return box;
}

// ---------------------------------------------------------------- tabs

export const SECTIONS = [['summary', 'Summary'], ['source', 'Source'], ['filter', 'Filter and transform'], ['destinations', 'Destinations'], ['scripts', 'Scripts']];

/** A comma-separated text input for a list of strings; an empty list removes the key. */
function listField(obj, key, label, placeholder, hint, changed, base = '') {
  const id = newId();
  const input = h('input', { type: 'text', id, value: (get(obj, key) ?? []).join(', '), placeholder, spellcheck: 'false',
    oninput: () => { const items = input.value.split(',').map((t) => t.trim()).filter(Boolean); set(obj, key, items.length ? items : undefined); changed(); } });
  return h('div', { class: 'field', 'data-path': base + key }, h('label', { class: 'label', for: id }, label), input, hint ? h('span', { class: 'hint' }, hint) : null);
}

function delimitedSettings(model, ctx, changed) {
  const settings = model.delimited ?? {};
  const commit = () => { if (Object.keys(settings).length) model.delimited = settings; else delete model.delimited; changed(); };
  return [
    h('p', { class: 'hint' }, 'Type \\t for a tab and \\n or \\r\\n for line breaks. Address values as row[2].name or row[2].3; a bare column name reads the first record.'),
    grid(settings, [
      { key: 'columnSeparator', label: 'Column separator', placeholder: ',' },
      { key: 'recordSeparator', label: 'Record separator', placeholder: '\\n', hint: 'With \\n, CRLF line endings are read too.' },
      { key: 'quote', label: 'Quote character', placeholder: '"', hint: 'A quote inside a value is written twice.' },
      { key: 'header', label: 'The first record holds the column names', kind: 'bool' },
    ], ctx, commit, 'delimited.'),
    h('div', { class: 'form-grid' }, listField(settings, 'columnNames', 'Column names', 'mrn, name, ward', 'Use these names instead of, or without, a header row.', commit, 'delimited.')),
  ];
}

/** Strict HL7 checks: off removes hl7Validation altogether, so a channel file only carries it when it is used. */
function hl7ValidationSettings(model, ctx, changed) {
  const box = h('div', { class: 'hl7-validation' });
  const draw = () => {
    const v = model.hl7Validation;
    const id = newId();
    const toggle = h('label', { class: 'check', for: id },
      h('input', { type: 'checkbox', id, checked: !!v || null, onchange: (e) => { if (e.target.checked) model.hl7Validation = {}; else delete model.hl7Validation; changed(); draw(); } }),
      h('span', {}, 'Validate messages strictly'));
    if (!v) { fill(box, h('div', { class: 'field', 'data-path': 'hl7Validation' }, toggle, h('span', { class: 'hint' }, 'Reject messages without MSH-9, MSH-10 or MSH-12, with malformed segment ids or without the segments their type needs. Needs the answer after processing.'))); return; }
    const profiles = v.profiles ?? [];
    const commitProfiles = (list) => { if (list.length) v.profiles = list; else delete v.profiles; changed(); };
    fill(box,
      h('div', { class: 'field', 'data-path': 'hl7Validation' }, toggle,
        h('span', { class: 'hint' }, 'Always checked: MSH-9, MSH-10 and MSH-12 have values, segment ids are three upper-case letters or digits, and there is one MSH. A message that fails is answered with the reject code, stored as an error with every violation listed, and goes no further.')),
      h('div', { class: 'form-grid' }, listField(v, 'versions', 'Accepted versions (MSH-12)', 'any version', 'For example 2.3, 2.5.1.', changed, 'hl7Validation.')),
      grid(v, [
        { key: 'maxFieldLength', label: 'Longest field (characters)', kind: 'number', placeholder: 'no limit' },
        { key: 'rejectWith', label: 'Answer an invalid message with', kind: 'select', options: [['AR', 'AR (reject)'], ['AE', 'AE (error)']], placeholder: 'AR', hint: 'The generated ACK codes under Source, Response to the sender, replace it: CR for AR, for example.' },
        { key: 'requiredSegments', label: 'Require the segments common message types need (EVN, PID and PV1 for ADT, OBR for ORU^R01, ORC for ORM^O01, SCH for SIU, MSA for ACK)', kind: 'bool', default: true },
        { key: 'convertLineBreaks', label: 'Read line feeds between segments as carriage returns', kind: 'bool', default: true, hint: 'Off makes a line feed between segments a violation.' },
      ], ctx, changed, 'hl7Validation.'),
      h('h4', { class: 'sub-title' }, 'Profiles'),
      h('p', { class: 'hint' }, 'Segments and fields particular message types must carry: ADT^A01, ADT^* for every ADT event, or * for every message.'),
      profiles.map((p, i) => {
        const at = `hl7Validation.profiles[${i}].`;
        return h('div', { class: 'profile-row', 'data-path': `hl7Validation.profiles[${i}]` },
          grid(p, [{ key: 'messageType', label: 'Message type', required: true, placeholder: 'ADT^A01' }], ctx, changed, at),
          listField(p, 'segments', 'Segments', 'PV1, NK1', null, changed, at),
          listField(p, 'fields', 'Fields with a value', 'PID-3.1, PV1-3', null, changed, at),
          removeButton(`Remove profile ${p.messageType || i + 1}`, () => { commitProfiles(profiles.filter((_, j) => j !== i)); draw(); }));
      }),
      h('button', { type: 'button', class: 'btn sm ghost add', onclick: () => { commitProfiles([...profiles, { messageType: 'ADT^*', fields: ['PID-3.1'] }]); draw(); } }, icon('plus'), 'Add profile'));
  };
  draw();
  return box;
}

function summary(model, ctx, changed, redraw) {
  const type = model.dataType ?? 'hl7v2';
  const storage = model.storage ?? {};
  return [
    block('Channel', null,
      grid(model, [
        { key: 'name', label: 'Name', required: true },
        { key: 'id', label: 'Id', required: true, readonly: !ctx.isNew, hint: ctx.isNew ? 'Lower-case letters, digits and dashes. It becomes the file name.' : 'The file name. Clone the channel to change it.' },
        { key: 'description', label: 'Description', wide: true },
        { key: 'group', label: 'Group', placeholder: 'Laboratory', hint: 'The folder the channel list shows it in. A channel has one group; tags are for alert rules.',
          suggestions: [...new Set((ctx.channels ?? []).map((c) => c.group).filter(Boolean))].sort() },
      ], ctx, changed),
      h('div', { class: 'form-grid' }, listField(model, 'tags', 'Tags', 'adt, lab', 'Alert rules can target tags.', changed)),
      grid(model, [{ key: 'enabled', label: 'Enabled: deploy this channel', kind: 'bool', default: true }], ctx, changed)),
    block('Message format', 'How the channel reads the messages it receives. Filters and steps address fields in this format.',
      grid(model, [
        { key: 'dataType', label: 'Format', kind: 'select', options: DATA_TYPES, placeholder: 'HL7 v2',
          hint: type === 'x12' ? 'Delimiters are read from the ISA segment. Paths look like NM1[2]-03 or CLM-05-1.' : undefined },
      ], ctx, () => { changed(); if ((model.dataType ?? 'hl7v2') !== type) redraw(); }),
      type === 'delimited' ? delimitedSettings(model, ctx, changed) : null,
      type === 'hl7v2' ? hl7ValidationSettings(model, ctx, changed) : null),
    disclosure('Deployment', [
      grid(model, [
        { key: 'initialState', label: 'When deployed', kind: 'select', options: [['started', 'Start'], ['paused', 'Start paused (source closed)'], ['stopped', 'Stay stopped']], placeholder: 'Start',
          hint: 'Applies to an enabled channel. A redeploy keeps a running channel running.' },
        { key: 'processingThreads', label: 'Messages processed at once', kind: 'number', placeholder: '1',
          hint: 'Above 1, messages can finish out of order; each destination queue still sends in the order messages reached it. Keep 1 where order matters, as for ADT.' },
      ], ctx, changed),
      h('div', { class: 'form-grid' }, listField(model, 'dependsOn', 'Depends on', 'lab-archive', 'Channel ids deployed and started before this one, and stopped after it.', changed)),
    ], { open: hasValue(model.initialState) || hasValue(model.processingThreads) || hasValue(model.dependsOn), hint: 'Start-up state, order and parallel processing' }),
    disclosure('Message storage', grid(model, [
      { key: 'storage.retainDays', label: 'Keep messages for (days)', kind: 'number', placeholder: '30', hint: '0 keeps them forever.' },
      { key: 'storage.retainContentDays', label: 'Keep content for (days)', kind: 'number', placeholder: '0', hint: 'Clears the message text, responses and maps sooner while status and metadata stay searchable. 0 keeps content as long as the message.' },
      { key: 'storage.storeContent', label: 'Store message content', kind: 'bool', default: true, hint: 'Off keeps only status and metadata, for channels carrying data you may not retain.' },
      { key: 'storage.keepErrors', label: 'Keep failed messages', kind: 'bool', hint: 'Failed messages are not pruned or cleared until they are reprocessed or removed.' },
    ], ctx, changed), { open: Object.keys(storage).length > 0, hint: 'How long messages and their content are kept' }),
    disclosure('Metadata columns', metadataEditor(model, changed), { open: (model.metadata ?? []).length > 0, hint: 'Values saved with every message and searchable' }),
    disclosure('Attachments', attachmentSettings(model, ctx, changed, redraw), { open: !!model.attachments, hint: 'Move large content such as PDFs out of the message' }),
  ];
}

function batchSettings(src, changed, redraw) {
  const batch = src.batch;
  const id = newId();
  const select = h('select', { id, onchange: () => {
    if (!select.value) delete src.batch;
    else src.batch = { split: select.value, ...(select.value === 'script' ? { code: "return message.split('\\n\\n');" } : {}) };
    changed(); redraw();
  } }, h('option', { value: '' }, 'No splitting: one payload is one message'),
  BATCH_SPLITS.map(([v, l]) => h('option', { value: v, selected: batch?.split === v || null }, l)));
  const extra = batch?.split === 'jsonArray'
    ? [{ key: 'batch.path', label: 'Path to the array', placeholder: 'the document itself', hint: 'Dotted, e.g. entries or bundle.items. An array of strings splits into the strings.' }]
    : batch?.split === 'script'
      ? [{ key: 'batch.code', label: 'Splitter script', kind: 'code', required: true, hint: 'message holds the payload. Return an array of strings; objects are sent as JSON.' }]
      : [];
  return [
    h('p', { class: 'hint' }, 'Split one received payload into several messages. Each part is stored and processed on its own, in order, with a shared batchId you can search for. Delimited splitting uses the format set under Summary and repeats the header row in every part.'),
    h('div', { class: 'form-grid' }, h('div', { class: 'field', 'data-path': 'source.batch' }, h('label', { for: id, class: 'label' }, 'Split'), select)),
    extra.length ? grid(src, extra, {}, changed, 'source.') : null,
  ];
}

function source(model, ctx, changed, redraw) {
  const src = model.source ?? (model.source = clone(SOURCES.mllp.template));
  const spec = SOURCES[src.type] ?? { fields: [] };
  const responders = [...(model.destinations ?? []).map((d) => [d.name, `Destination ${d.name}`]), ...(model.postprocessor ? [['postprocessor', 'Postprocessor']] : [])];
  const hl7 = (model.dataType ?? 'hl7v2') === 'hl7v2';
  const responseOpen = hasValue(src.response) || hasValue(src.respondFrom) || hasValue(src.ack);
  return [
    block('Connector', 'Where the messages of this channel come from.',
      connectorPicker(SOURCES, src.type, (t) => {
        model.source = retype(src, SOURCES[t].template, t === 'dicom' ? ['response'] : ['response', 'respondFrom', 'batch']);
        // a DICOM listener produces dicom messages; the object is then always kept as an attachment
        if (t === 'dicom') { model.dataType = 'dicom'; delete model.attachments; }
        changed(); redraw();
      }, 'Source type')),
    block('Settings', null,
      src.type === 'channel'
        ? h('p', { class: 'placeholder-text' }, 'Point a channel destination in another channel at ', h('code', {}, model.id), ' to send messages here. There is nothing to set.')
        : fieldSet(src, spec.fields, ctx, changed, 'source.')),
    disclosure('Response to the sender', [
      grid(src, [
        { key: 'response', label: 'Answer the sender', kind: 'select', options: [['afterProcessing', 'After processing'], ['onReceive', 'As soon as it is stored'], ['none', 'Never']], placeholder: 'after processing' },
        ...(src.type === 'dicom' ? [] : [{ key: 'respondFrom', label: 'Reply with', kind: 'select', options: responders, placeholder: 'automatic ACK', hint: 'Forward a destination\'s reply, e.g. the ACK of the receiving system.' }]),
      ], ctx, changed, 'source.'),
      hl7 && src.type !== 'dicom' && src.response !== 'none' ? ackSettings(src, ctx, changed) : null,
      src.type === 'dicom' ? h('p', { class: 'hint' }, 'The peer gets Success once the message is stored or processed, and Processing Failure when it errored. Each object is one message: its metadata as JSON (patientId, studyInstanceUid, modality, tags.<Keyword>) with the object kept as an attachment.') : null,
    ], { open: responseOpen, hint: hl7 ? 'When and how the sender is acknowledged' : 'When the sender gets an answer' }),
    src.type === 'dicom' ? null : disclosure('Batch processing', batchSettings(src, changed, redraw), { open: !!src.batch, hint: 'Split one payload into several messages' }),
  ];
}

/** Codes and texts of the generated ACK; left empty, the usual AA, AE and AR with the error as text are sent. */
function ackSettings(src, ctx, changed) {
  return [h('h4', { class: 'sub-title' }, 'Generated ACK'),
    grid(src, [
      { key: 'ack.acceptCode', label: 'Accept code', kind: 'select', options: [['AA', 'AA (original mode)'], ['CA', 'CA (enhanced mode)']], placeholder: 'AA' },
      { key: 'ack.errorCode', label: 'Error code', kind: 'select', options: [['AE', 'AE'], ['CE', 'CE']], placeholder: 'AE' },
      { key: 'ack.rejectCode', label: 'Reject code', kind: 'select', options: [['AR', 'AR'], ['CR', 'CR']], placeholder: 'AR', hint: 'Sent when the message cannot be parsed.' },
      { key: 'ack.acceptText', label: 'Accept text (MSA-3)', placeholder: 'empty' },
      { key: 'ack.errorText', label: 'Error text (MSA-3)', placeholder: 'the error', hint: 'The error itself still goes into ERR-8.' },
      { key: 'ack.rejectText', label: 'Reject text (MSA-3)', placeholder: 'the parser\'s message' },
      { key: 'ack.useMsh15', label: 'Follow the sender\'s MSH-15 (NE: no ACK, SU: only accepts, ER: only errors)', kind: 'bool' },
    ], ctx, changed, 'source.')];
}

const PATH_NOTES = {
  hl7v2: 'HL7 paths such as PID-5.1 or OBX[2]-5', json: 'dotted JSON paths such as patient.ids[0].value', xml: 'XPath such as /order/patient/@mrn',
  delimited: 'a record and a column such as row[2].name or row[2].3', x12: 'a segment, element and component such as NM1[2]-03 or CLM-05-1', raw: 'any name: raw text is read and written whole',
  dicom: 'dotted paths into the DICOM metadata such as patientId, modality or tags.InstitutionName',
};

function filterSection(model, ctx, changed) {
  const type = model.dataType ?? 'hl7v2';
  return [
    block('Filter', 'Filtered messages are stored with the reason and go nowhere.', filterEditor(model, changed, type, '')),
    block('Transformer', `Steps run in order, top to bottom. Fields use ${PATH_NOTES[type] ?? PATH_NOTES.hl7v2}.`,
      stepsEditor(model, 'transformer', ctx, changed, 'No steps: the message passes through unchanged.', '', true)),
  ];
}

const DEST_COMMON = ['name', 'enabled', 'filter', 'transformer', 'queue', 'timeoutSeconds', 'outboundDataType', 'responseTransformer', 'waitForPrevious', 'reattach'];

function destinations(model, ctx, changed, redraw) {
  const list = model.destinations ?? (model.destinations = []);
  const open = ctx.open;
  if (open.dest >= list.length) open.dest = list.length - 1;
  if (open.dest < 0 && list.length) open.dest = 0;
  const addMenu = menu(h('button', { type: 'button', class: 'btn sm add-dest', 'aria-haspopup': 'menu', 'aria-expanded': 'false' }, icon('plus'), 'Add destination'),
    Object.entries(DESTINATIONS).map(([t, s]) => ({ label: s.label, glyph: s.icon, onclick: () => {
      const d = clone(s.template);
      let n = 1; while (list.some((x) => x.name === (n === 1 ? d.name : `${d.name}-${n}`))) n++;
      if (n > 1) d.name = `${d.name}-${n}`;
      list.push(d); open.dest = list.length - 1; open.destTab = 'settings'; changed(); redraw();
    } })), { align: 'start' });

  const side = h('div', { class: 'dest-side' },
    list.length ? h('ol', { class: 'dest-list', 'aria-label': 'Destinations' }, list.map((d, i) => {
      const spec = DESTINATIONS[d.type] ?? { label: d.type, icon: 'plug' };
      return h('li', {}, h('button', { type: 'button', class: 'dest-item', 'data-path': `destinations[${i}]`, 'aria-current': open.dest === i ? 'true' : null, onclick: () => { open.dest = i; redraw(); } },
        h('span', { class: 'connector-icon sm' }, icon(spec.icon)),
        h('span', { class: 'dest-text' }, h('strong', {}, d.name || 'Unnamed'), h('span', {}, spec.label, d.enabled === false ? ' · disabled' : '')),
        h('span', { class: 'dest-order', 'aria-label': `Destination ${i + 1}` }, i + 1)));
    })) : null,
    addMenu);

  if (!list.length) {
    return h('div', { class: 'dest-layout empty-dests' }, h('div', { class: 'card-empty' },
      h('p', {}, 'No destinations yet: messages are stored and go nowhere.'), addMenu));
  }
  const i = open.dest;
  const d = list[i];
  const spec = DESTINATIONS[d.type] ?? { fields: [] };
  const base = `destinations[${i}].`;
  const move = (delta) => { [list[i], list[i + delta]] = [list[i + delta], list[i]]; delete list[0].waitForPrevious; open.dest = i + delta; changed(); redraw(); };
  const tab = open.destTab ?? 'settings';
  const panelBody = tab === 'filter'
    ? [block('Filter', 'Messages this destination should skip. Skipped messages are recorded as filtered for this destination.', filterEditor(d, changed, model.dataType ?? 'hl7v2', base)),
      block('Transformer', 'Changes made for this destination only.', stepsEditor(d, 'transformer', ctx, changed, 'No steps: sends the channel\'s transformed message as it is.', base))]
    : tab === 'response'
      ? [block('Response transformer', 'Runs on the reply (ACK, HTTP body). Save values to the response map, or throw to fail the delivery.',
        stepsEditor(d, 'responseTransformer', ctx, changed, 'No steps: the reply is stored as received.', base))]
      : [
        block(null, null, grid(d, [{ key: 'name', label: 'Name', required: true }, { key: 'enabled', label: 'Enabled', kind: 'bool', default: true }], ctx, () => { changed(); }, base)),
        block('Connector', null, connectorPicker(DESTINATIONS, d.type, (t) => { list[i] = retype(d, DESTINATIONS[t].template, DEST_COMMON); changed(); redraw(); }, 'Destination type')),
        block('Settings', null, fieldSet(d, spec.fields, ctx, changed, base)),
        disclosure('Queue and retries', grid(d, [
          { key: 'queue.mode', label: 'Queue', kind: 'select', options: [['onFailure', 'When sending fails'], ['always', 'Always (answer first, send after)'], ['never', 'Never (fail the message)']], placeholder: 'when sending fails' },
          { key: 'queue.retryIntervalSeconds', label: 'Retry every (s)', kind: 'number', placeholder: '10' },
          { key: 'queue.maxRetries', label: 'Give up after', kind: 'number', placeholder: 'never', hint: 'Empty retries until it works: nothing is dropped silently.' },
          { key: 'timeoutSeconds', label: 'Timeout (s)', kind: 'number', placeholder: '30' },
          { key: 'queue.rotate', label: 'Let later messages pass a failing one', kind: 'bool', hint: 'A message waiting for its retry no longer holds the queue. Order is lost, so leave this off for ADT and orders.' },
        ], ctx, changed, base), { open: hasValue(d.queue) || hasValue(d.timeoutSeconds), hint: d.queue?.mode === 'never' ? 'Never queues' : d.queue?.mode === 'always' ? 'Always queues' : 'Queues when sending fails' }),
        disclosure('Order and format', [
          i === 0 ? null : h('p', { class: 'hint' }, 'Destinations run in list order and each sees the replies of those before it in responseMap. When the one before is queued, a destination normally goes ahead without its reply; with the option below it waits in its own queue until that one has been delivered or has given up.'),
          grid(d, [
            ...(i > 0 ? [{ key: 'waitForPrevious', label: 'Wait for the destination before it', kind: 'bool' }] : []),
            { key: 'outboundDataType', label: 'Send as', kind: 'select', options: DATA_TYPES, placeholder: 'same as channel' },
            ...(model.attachments ? [{ key: 'reattach', label: 'Put attachments back into the message when sending', kind: 'bool', default: true, hint: 'Off leaves the content out, e.g. for a system that must not receive the documents.' }] : []),
          ], ctx, changed, base),
        ], { open: hasValue(d.waitForPrevious) || hasValue(d.outboundDataType) || d.reattach === false, hint: 'Chains, output format and attachments' }),
      ];
  const panel = h('div', { class: 'dest-panel' },
    h('div', { class: 'dest-panel-head' },
      h('span', { class: 'connector-icon' }, icon(spec.icon ?? 'plug')),
      h('div', { class: 'grow' }, h('h3', {}, d.name || 'Unnamed'), h('p', {}, `${spec.label ?? d.type} · destination ${i + 1} of ${list.length}`)),
      h('div', { class: 'actions' },
        h('button', { type: 'button', class: 'btn icon-btn ghost', 'aria-label': 'Move up', title: 'Move up', disabled: i === 0 || null, onclick: () => move(-1) }, icon('up')),
        h('button', { type: 'button', class: 'btn icon-btn ghost', 'aria-label': 'Move down', title: 'Move down', disabled: i === list.length - 1 || null, onclick: () => move(1) }, icon('down')),
        h('button', { type: 'button', class: 'btn icon-btn ghost danger', 'aria-label': `Remove destination ${d.name}`, title: 'Remove', onclick: () => {
          if (!confirm(`Remove destination ${d.name}?`)) return;
          list.splice(i, 1); if (list[0]) delete list[0].waitForPrevious; open.dest = Math.max(0, i - 1); changed(); redraw();
        } }, icon('trash')))),
    tabBar([['settings', 'Settings'], ['filter', 'Filter and transform'], ['response', 'Response']], tab, (t) => { open.destTab = t; redraw(); }, { label: 'Destination', className: 'sub-tabs' }),
    h('div', { class: 'dest-panel-body' }, panelBody));
  return h('div', { class: 'dest-layout' }, side, panel);
}

const SCRIPTS = [
  ['deployScript', 'Deploy', 'Runs once when the channel starts, e.g. to fill globalChannelMap.'],
  ['undeployScript', 'Undeploy', 'Runs when the channel stops.'],
  ['preprocessor', 'Preprocessor', 'Runs on the raw text before it is parsed. Return the text to use, e.g. to strip a vendor prefix.'],
  ['postprocessor', 'Postprocessor', 'Runs after every destination. responseMap holds their replies; return a string to reply with it (Reply with: Postprocessor, under Source).'],
];

function scripts(model, ctx, changed, redraw) {
  const current = ctx.open.script ?? 'deployScript';
  const [key, title, text] = SCRIPTS.find((s) => s[0] === current);
  const area = codeArea(model[key], (v) => { set(model, key, v || undefined); changed(); marks.get(key).textContent = v ? 'Set' : 'Empty'; }, 18, `${title} script`);
  const marks = new Map();
  return h('div', { class: 'script-layout' },
    h('div', { class: 'script-side' },
      h('ul', { class: 'script-list', 'aria-label': 'Scripts' }, SCRIPTS.map(([k, t]) => {
        const mark = h('span', { class: 'script-mark' + (model[k] ? ' set' : '') }, model[k] ? 'Set' : 'Empty');
        marks.set(k, mark);
        return h('li', {}, h('button', { type: 'button', class: 'script-item', 'data-path': k, 'aria-current': k === current ? 'true' : null, onclick: () => { ctx.open.script = k; redraw(); } }, h('span', {}, t), mark));
      })),
      h('p', { class: 'hint' }, 'Global scripts (Templates and lookups) run around these: the global deploy and preprocessor before the channel\'s, the global undeploy and postprocessor after it. Scripts read the configuration map with $cfg(\'key\').')),
    h('div', { class: 'script-main field', 'data-path': key }, h('h3', {}, title), h('p', { class: 'hint' }, text), area));
}

const ATTACHMENT_HANDLERS = [['regex', 'Regular expression'], ['hl7', 'HL7: OBX-5 of type ED'], ['json', 'JSON path']];

function attachmentSettings(model, ctx, changed, redraw) {
  const type = model.dataType ?? 'hl7v2';
  if (type === 'dicom') {
    return h('p', { class: 'hint' }, 'A DICOM channel always keeps the object (pixel data included) in the attachment store, encrypted when data protection is on, and stores only its metadata in the message. A DICOM sender puts it back when it sends. Keep message content stored: the object belongs to the stored message.');
  }
  const settings = model.attachments;
  const id = newId();
  const select = h('select', { id, onchange: () => {
    if (!select.value) delete model.attachments;
    else model.attachments = { ...(settings ?? {}), type: select.value };
    changed(); redraw();
  } }, h('option', { value: '' }, 'None: keep everything in the message'),
  ATTACHMENT_HANDLERS.map(([v, l]) => h('option', { value: v, selected: settings?.type === v || null }, l)));
  const extra = !settings ? [] : [
    ...(settings.type === 'regex' ? [{ key: 'pattern', label: 'Pattern', required: true, wide: true, placeholder: '<Document>(?<data>[^<]+)</Document>',
      hint: 'A named group data (or the first group) is taken; without groups, the whole match.' }] : []),
    ...(settings.type === 'json' ? [{ key: 'path', label: 'Path', required: true, placeholder: 'document.content', hint: 'String values only; [*] selects every element of an array.' }] : []),
    { key: 'mimeType', label: 'Media type', placeholder: settings.type === 'hl7' ? 'from OBX-5.2 and 5.3' : 'application/octet-stream' },
    ...(settings.type === 'hl7' ? [] : [{ key: 'base64', label: 'The content is base64', kind: 'bool', hint: 'Downloads are decoded; sending puts the text back unchanged either way.' }]),
    { key: 'minSize', label: 'Smallest size to extract (characters)', kind: 'number', placeholder: '0' },
  ];
  return [
    h('p', { class: 'hint' }, 'Moves large content, such as a base64 PDF, out of the stored message into the attachment store (encrypted when data protection is on). The message keeps a ${attachment:id} token and destinations put the content back when they send. Attachments are deleted with their message.'),
    type === 'hl7v2' || !settings || settings.type !== 'hl7' ? null : h('p', { class: 'hint warn' }, 'The HL7 handler needs the HL7 v2 message format.'),
    h('div', { class: 'form-grid' }, h('div', { class: 'field', 'data-path': 'attachments' }, h('label', { for: id, class: 'label' }, 'Extract'), select)),
    extra.length ? grid(settings, extra, ctx, changed, 'attachments.') : null,
  ];
}

function metadataEditor(model, changed) {
  const box = h('div', { class: 'rules' });
  const draw = () => {
    const cols = model.metadata ?? [];
    const commit = () => { if (!cols.length) delete model.metadata; changed(); };
    fill(box,
      h('p', { class: 'hint' }, 'Shown in the message browser and searchable. A field path, a map value or a template like ${PID-5.1} ${PID-5.2}. Mark columns that hold patient data as sensitive: they are masked for the roles set in Switchboard:Masking (viewers by default).'),
      cols.length ? h('div', { class: 'rule-list' }, cols.map((c, i) => h('div', { class: 'rule meta-row', 'data-path': `metadata[${i}]` },
        h('input', { type: 'text', value: c.name, placeholder: 'Column name, e.g. mrn', 'aria-label': `Column ${i + 1} name`, spellcheck: 'false', 'data-path': `metadata[${i}].name`, oninput: (e) => { c.name = e.target.value; changed(); } }),
        h('input', { type: 'text', value: c.field, placeholder: 'Field or template, e.g. PID-3.1', 'aria-label': `Column ${i + 1} field or template`, spellcheck: 'false', 'data-path': `metadata[${i}].field`, oninput: (e) => { c.field = e.target.value; changed(); } }),
        h('label', { class: 'check', title: 'Holds patient data: masked for viewers and other masked roles' },
          h('input', { type: 'checkbox', checked: c.sensitive || null, onchange: (e) => { set(c, 'sensitive', e.target.checked || undefined); changed(); } }), 'Sensitive'),
        removeButton(`Remove column ${c.name || i + 1}`, () => { cols.splice(i, 1); commit(); draw(); })))) : null,
      h('button', { type: 'button', class: 'btn sm ghost add', onclick: () => { (model.metadata ??= []).push({ name: '', field: '' }); changed(); draw(); } }, icon('plus'), 'Add column'));
  };
  draw();
  return box;
}

// ---------------------------------------------------------------- validation messages

/** The tab a validation error belongs to, from the JSON path it starts with. */
export function sectionOf(path) {
  if (/^source\b/.test(path)) return 'source';
  if (/^(filter|transformer)\b/.test(path)) return 'filter';
  if (/^destinations\b/.test(path)) return 'destinations';
  if (/^(preprocessor|postprocessor|deployScript|undeployScript)\b/.test(path)) return 'scripts';
  return 'summary';
}

/** "destinations[1].host is required." → { path: 'destinations[1].host', text: 'is required.' } */
export function splitError(error) {
  const m = /^([A-Za-z]\w*(?:\[\d+\])?(?:\.[A-Za-z]\w*(?:\[\d+\])?)*)[:\s]?\s*(.*)$/s.exec(error);
  return m ? { path: m[1], text: m[2] } : { path: '', text: error };
}

const parentPath = (p) => p.replace(/(\.[A-Za-z]\w*|\[\d+\])$/, '');

/**
 * Renders the form into container. ctx: { channels: [{id, name}], lookups: [name], isNew, selfId }.
 * onChange is called after every edit with the (mutated) model. Returns { nav, show, setErrors }.
 */
export function channelForm(container, model, ctx, onChange, { section: initial = 'summary', onSection = () => {} } = {}) {
  ctx = { ...ctx, model, open: { dest: 0, destTab: 'settings', script: 'deployScript' }, expanded: new WeakSet() };
  let section = SECTIONS.some(([k]) => k === initial) ? initial : 'summary';
  let errors = [];
  const nav = h('div', { class: 'editor-tabs-host' });
  const notice = h('div', { class: 'form-errors', 'aria-live': 'polite' });
  const body = h('div', { class: 'form-body' });
  const changed = () => onChange(model);

  const drawNav = () => {
    const counts = {};
    for (const e of errors) { const s = sectionOf(splitError(e).path); counts[s] = (counts[s] ?? 0) + 1; }
    fill(nav, tabBar(SECTIONS.map(([key, label]) => [key, label,
      counts[key] ? h('span', { class: 'tab-badge error', title: `${counts[key]} problem${counts[key] > 1 ? 's' : ''}` }, counts[key])
        : key === 'destinations' ? h('span', { class: 'tab-badge' }, (model.destinations ?? []).length) : null]),
    section, (key) => { section = key; onSection(key); redraw(); }, { label: 'Channel settings', className: 'editor-tabs' }));
  };

  const applyErrors = () => {
    body.querySelectorAll('.field-error').forEach((e) => e.remove());
    body.querySelectorAll('.invalid').forEach((e) => e.classList.remove('invalid'));
    const loose = [];
    for (const error of errors) {
      const { path, text } = splitError(error);
      if (sectionOf(path) !== section) continue;
      let p = path, el = null;
      while (p && !(el = body.querySelector(`[data-path="${CSS.escape(p)}"]`))) p = parentPath(p) === p ? '' : parentPath(p);
      if (!el || (el.classList.contains('dest-item') && p !== path)) { if (el) el.classList.add('invalid'); loose.push(error); continue; }
      const holder = el.closest('.field, .rule, .rule-loop, .step, .kv-row') ?? el;
      holder.classList.add('invalid');
      holder.closest('details')?.setAttribute('open', '');
      const exact = p === path;
      const message = exact ? (/^is required/.test(text) ? 'This field is required.' : text.charAt(0).toUpperCase() + text.slice(1)) : error;
      const target = holder.classList.contains('step') ? holder.querySelector('.step-head') : holder.classList.contains('rule-loop') ? holder.querySelector('.rule-loop-head') : null;
      const node = h('p', { class: 'field-error' }, icon('warn'), h('span', {}, message));
      if (target) target.after(node); else holder.append(node);
    }
    fill(notice, loose.length ? h('div', { class: 'banner error' }, icon('warn'), h('div', {}, h('strong', {}, 'Fix these before saving'), h('ul', {}, loose.map((e) => h('li', {}, e))))) : null);
  };

  const redraw = () => {
    drawNav();
    const content = {
      summary: () => summary(model, ctx, changed, redraw),
      source: () => source(model, ctx, changed, redraw),
      filter: () => filterSection(model, ctx, changed),
      destinations: () => destinations(model, ctx, changed, redraw),
      scripts: () => scripts(model, ctx, changed, redraw),
    }[section]();
    fill(body, content);
    applyErrors();
  };
  redraw();
  fill(container, notice, body);
  return {
    nav,
    show: (s) => { section = s; onSection(s); redraw(); },
    /** Shows server validation errors next to their fields and counts them on the tabs. */
    setErrors: (list) => { errors = list ?? []; drawNav(); applyErrors(); },
    /** The first tab that has a problem, to jump to on a failed save. */
    firstErrorSection: () => errors.length ? sectionOf(splitError(errors[0]).path) : null,
    get section() { return section; },
  };
}
