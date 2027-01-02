// Form editor for channel definitions. It edits the same JSON object the JSON tab shows, so the two never disagree:
// every control writes straight into the model and calls onChange. Field specs below mirror ChannelDefinition.cs.

import { h, fill } from './dom.js';

const ENCODINGS = ['utf-8', 'iso-8859-1', 'iso-8859-9', 'windows-1252', 'windows-1254', 'us-ascii'];
const DRIVERS = [['sqlServer', 'SQL Server'], ['postgres', 'PostgreSQL'], ['mySql', 'MySQL or MariaDB'], ['sqlite', 'SQLite']];
const FRAMINGS = [['mllp', 'MLLP'], ['custom', 'Custom start and end bytes'], ['raw', 'None (until the peer closes or pauses)']];
const framingFields = [
  { key: 'framing', label: 'Framing', kind: 'select', options: FRAMINGS, placeholder: 'MLLP' },
  { key: 'startBytes', label: 'Start bytes (hex)', placeholder: '02', hint: 'Custom framing. May be empty.' },
  { key: 'endBytes', label: 'End bytes (hex)', placeholder: '03', hint: 'Custom framing, e.g. 03 or 0A for one message per line.' },
  { key: 'rawPauseMilliseconds', label: 'A pause that ends a message (ms)', kind: 'number', placeholder: '1000', hint: 'No framing only.' },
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
  { key: 'connection.privateKeyPath', label: 'Private key file' },
  { key: 'connection.hostKeyFingerprint', label: 'Host key fingerprint', placeholder: 'SHA256:…', hint: 'As ssh-keygen -l prints it. The first failed connection shows the key the server presented.' },
  { key: 'connection.trustAnyHostKey', label: 'Trust any host key (test servers only)', kind: 'bool' },
];

const ftpFields = [
  { key: 'connection.host', label: 'Host', required: true },
  { key: 'connection.security', label: 'Encryption', kind: 'select', options: [['none', 'None (plain FTP)'], ['explicit', 'Explicit TLS (AUTH TLS)'], ['implicit', 'Implicit TLS']], placeholder: 'none',
    hint: 'Plain FTP sends the password and the data unencrypted.' },
  { key: 'connection.port', label: 'Port', kind: 'number', placeholder: '21, or 990 for implicit TLS' },
  { key: 'connection.username', label: 'User', placeholder: 'anonymous' },
  { key: 'connection.password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
  { key: 'connection.passive', label: 'Passive mode', kind: 'bool', default: true, hint: 'Turn off only for servers that need active mode; it rarely works through NAT.' },
  { key: 'connection.certificateFingerprint', label: 'Certificate fingerprint (SHA-256)', placeholder: 'AB:CD:…', hint: 'For a self-signed certificate. Certificates from a trusted issuer need nothing here.' },
  { key: 'connection.trustAnyCertificate', label: 'Trust any certificate (test servers only)', kind: 'bool' },
];

const s3Fields = [
  { key: 'connection.bucket', label: 'Bucket', required: true },
  { key: 'connection.region', label: 'Region', placeholder: 'AWS_REGION, or us-east-1' },
  { key: 'connection.endpoint', label: 'Endpoint', placeholder: 'AWS', hint: 'For MinIO and other S3-compatible stores, e.g. https://minio.example.org:9000.' },
  { key: 'connection.pathStyle', label: 'Path-style addressing (endpoint/bucket/key)', kind: 'bool', hint: 'Most MinIO installations need it.' },
  { key: 'connection.accessKeyId', label: 'Access key id', placeholder: 'AWS_ACCESS_KEY_ID' },
  { key: 'connection.secretAccessKey', label: 'Secret access key', kind: 'secret', hint: 'Use ${env:NAME}, or leave both keys empty to read the AWS_* environment variables.' },
  { key: 'connection.sessionToken', label: 'Session token', kind: 'secret', hint: 'Only for temporary credentials.' },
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
  { key: 'apiKey', label: 'Required X-Api-Key', kind: 'secret', hint: 'Leave the key and the user empty to accept any caller that can reach the port.' },
  { key: 'username', label: 'Basic authentication user' },
  { key: 'password', label: 'Basic authentication password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
];

export const SOURCES = {
  mllp: {
    label: 'MLLP listener', blurb: 'Receives HL7 over TCP, the way most hospital systems send it.',
    template: { type: 'mllp', port: 6661 },
    fields: [
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'host', label: 'Listen on', placeholder: '0.0.0.0' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' },
      { key: 'maxConnections', label: 'Max connections', kind: 'number', placeholder: '100' },
      { key: 'idleTimeoutSeconds', label: 'Close idle connections after (s)', kind: 'number', placeholder: 'never' },
      ...framingFields,
      { key: 'mode', label: 'Connection', kind: 'select', options: [['server', 'Listen for senders'], ['client', 'Connect to the sender']], placeholder: 'Listen for senders',
        hint: 'To connect out, set the host and port of the remote side.' },
      { key: 'reconnectSeconds', label: 'Reconnect after (s)', kind: 'number', placeholder: '10', hint: 'Client mode.' },
      { key: 'tls.certificatePath', label: 'TLS certificate (.pfx)', hint: 'Turns on TLS. Required to listen with TLS; optional in client mode.' },
      { key: 'tls.certificatePassword', label: 'Certificate password', kind: 'secret', hint: 'Use ${env:NAME}.' },
      { key: 'tls.requireClientCertificate', label: 'Require a client certificate (mutual TLS)', kind: 'bool' },
      { key: 'tls.trustedFingerprints', label: 'Trusted certificate fingerprints (SHA-256)', kind: 'list', placeholder: 'trusted issuers only', hint: 'Peer certificates to accept without a trusted issuer, comma-separated.' },
    ],
  },
  http: {
    label: 'HTTP endpoint', blurb: 'Accepts POST and PUT at /in/<path>.',
    template: { type: 'http', path: 'inbound' },
    fields: [
      { key: 'path', label: 'Path', required: true, prefix: '/in/' },
      { key: 'responseContentType', label: 'Response content type', placeholder: 'text/plain', hint: 'Templates allowed, e.g. ${replyType}.' },
      { key: 'responseStatusCode', label: 'Response status code', placeholder: '200, or 202 without a response',
        hint: 'A number or a template such as ${httpStatus}, read after processing (set it in a postprocessor or a step).' },
      { key: 'responseHeaders', label: 'Response headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value template' },
      ...webAuthFields,
    ],
  },
  soap: {
    label: 'SOAP web service', blurb: 'Accepts SOAP 1.1 and 1.2 envelopes at /in/<path> and answers with a SOAP response or fault.',
    template: { type: 'soap', path: 'ws/adt', messageElement: 'arg0' },
    fields: [
      { key: 'path', label: 'Path', required: true, prefix: '/in/' },
      { key: 'messageElement', label: 'Message element', placeholder: 'first element in the body, as XML',
        hint: 'Local name of the element that carries the message, e.g. arg0. Its text becomes the message.' },
      { key: 'operation', label: 'Operation (WSDL)', placeholder: 'acceptMessage' },
      { key: 'namespace', label: 'Namespace (WSDL)', placeholder: 'urn:switchboard:ws' },
      { key: 'wsdl', label: 'Serve a WSDL at /in/<path>?wsdl', kind: 'bool', default: true },
      { key: 'faultOnError', label: 'Answer with a SOAP Fault when the message fails', kind: 'bool', default: true, hint: 'The channel response (an AE, for example) goes into the fault detail.' },
      { key: 'responseXml', label: 'Send an XML response as XML, not as text in <return>', kind: 'bool' },
      ...webAuthFields,
    ],
  },
  file: {
    label: 'File reader', blurb: 'Polls a folder and reads each file as one message or an HL7 batch.',
    template: { type: 'file', directory: 'in', pattern: '*.hl7' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, hint: 'A local path, a UNC path such as \\\\fileserver\\hl7 on Windows, or a mounted share on Linux.' },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '5' },
      { key: 'minAgeSeconds', label: 'Skip files younger than (s)', kind: 'number', placeholder: '2' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      { key: 'errorDirectory', label: 'Move unreadable files to' },
      { key: 'splitBatch', label: 'Split HL7 batch files into messages', kind: 'bool', default: true, hint: 'Ignored when a batch split is chosen below.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' },
    ],
  },
  sftp: {
    label: 'SFTP reader', blurb: 'Polls a folder on an SSH server.',
    template: { type: 'sftp', connection: { host: '', username: '' }, directory: 'outbound' },
    fields: [...sftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      { key: 'splitBatch', label: 'Split HL7 batch files into messages', kind: 'bool', default: true, hint: 'Ignored when a batch split is chosen below.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  ftp: {
    label: 'FTP reader', blurb: 'Polls a folder on an FTP or FTPS server.',
    template: { type: 'ftp', connection: { host: '' }, directory: 'outbound' },
    fields: [...ftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'pattern', label: 'File pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'minAgeSeconds', label: 'Skip files younger than (s)', kind: 'number', placeholder: '2' },
      { key: 'moveTo', label: 'Move read files to', hint: 'Empty deletes them after reading.' },
      { key: 'splitBatch', label: 'Split HL7 batch files into messages', kind: 'bool', default: true, hint: 'Ignored when a batch split is chosen below.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  s3: {
    label: 'S3 reader', blurb: 'Polls a prefix in an Amazon S3 or MinIO bucket.',
    template: { type: 's3', connection: { bucket: '' }, prefix: 'inbound/' },
    fields: [...s3Fields,
      { key: 'prefix', label: 'Prefix', placeholder: 'top of the bucket', hint: 'Read like a folder: objects under deeper prefixes are ignored.' },
      { key: 'pattern', label: 'Object name pattern', placeholder: '*.hl7' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'moveTo', label: 'Move read objects to prefix', placeholder: 'e.g. processed/', hint: 'Empty deletes them after reading.' },
      { key: 'splitBatch', label: 'Split HL7 batch files into messages', kind: 'bool', default: true, hint: 'Ignored when a batch split is chosen below.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  database: {
    label: 'Database reader', blurb: 'Polls a query; each row becomes a message.',
    template: { type: 'database', driver: 'sqlServer', connectionString: 'Server=db;Database=Interface;User Id=switchboard;Password=${env:DB_PASSWORD};TrustServerCertificate=true', query: 'SELECT TOP 100 id, payload FROM outbox WHERE processed = 0 ORDER BY id', messageColumn: 'payload', afterRead: 'UPDATE outbox SET processed = 1 WHERE id = @id' },
    fields: [
      { key: 'driver', label: 'Database', kind: 'select', options: DRIVERS, required: true },
      { key: 'connectionString', label: 'Connection string', required: true, wide: true, hint: 'Passwords as ${env:NAME}.' },
      { key: 'query', label: 'Query', kind: 'code', lang: 'sql', required: true },
      { key: 'messageColumn', label: 'Message column', hint: 'Empty sends the whole row as a JSON object.' },
      { key: 'afterRead', label: 'After each row', kind: 'code', lang: 'sql', hint: 'Runs once the row is stored. Columns are available as @name.' },
      { key: 'pollSeconds', label: 'Poll every (s)', kind: 'number', placeholder: '10' },
      { key: 'maxRows', label: 'Rows per poll', kind: 'number', placeholder: '100' },
    ],
  },
  dicom: {
    label: 'DICOM listener', blurb: 'Receives images and other objects with C-STORE, and answers C-ECHO.',
    template: { type: 'dicom', port: 11112, aeTitle: 'SWITCHBOARD' },
    fields: [
      { key: 'port', label: 'Port', kind: 'number', required: true, hint: '104 is the registered DICOM port; 11112 needs no special rights.' },
      { key: 'aeTitle', label: 'AE title', placeholder: 'any', hint: 'Peers must call this AE title. Empty accepts any.' },
      { key: 'host', label: 'Listen on', placeholder: '0.0.0.0' },
      { key: 'allowedCallingAeTitles', label: 'Accept calls from', kind: 'list', placeholder: 'any AE title', hint: 'Comma-separated calling AE titles, e.g. NORTH_CT, NORTH_MR.' },
      { key: 'sopClasses', label: 'SOP classes', kind: 'list', placeholder: 'every storage class', hint: 'Comma-separated UIDs, e.g. 1.2.840.10008.5.1.4.1.1.2 for CT images.' },
      { key: 'maxObjectMegabytes', label: 'Largest object (MB)', kind: 'number', placeholder: '256' },
      { key: 'maxAssociations', label: 'Max associations', kind: 'number', placeholder: '50' },
    ],
  },
  channel: {
    label: 'Channel reader', blurb: 'Receives messages other channels send with a channel destination.',
    template: { type: 'channel' }, fields: [],
  },
  script: {
    label: 'JavaScript poller', blurb: 'Runs a script on a timer; whatever it returns becomes a message.',
    template: { type: 'script', code: "return null; // return a string or an array of strings", pollSeconds: 10 },
    fields: [
      { key: 'code', label: 'Script', kind: 'code', required: true },
      { key: 'pollSeconds', label: 'Run every (s)', kind: 'number', placeholder: '10' },
    ],
  },
};

export const DESTINATIONS = {
  mllp: {
    label: 'MLLP sender', template: { type: 'mllp', name: 'emr', host: 'localhost', port: 6670 },
    fields: [
      { key: 'host', label: 'Host', required: true },
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'requireAck', label: 'Wait for an ACK', kind: 'bool', default: true },
      { key: 'keepConnectionOpen', label: 'Keep the connection open', kind: 'bool', default: true },
      { key: 'validateControlId', label: 'Refuse an ACK for another control id (MSA-2)', kind: 'bool' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' },
      ...framingFields,
      { key: 'tls.trustedFingerprints', label: 'TLS: trusted server fingerprints (SHA-256)', kind: 'list', placeholder: 'trusted issuers only', hint: 'Filling in any TLS field turns TLS on.' },
      { key: 'tls.serverName', label: 'TLS: server name', placeholder: 'the host' },
      { key: 'tls.certificatePath', label: 'TLS: client certificate (.pfx)', hint: 'For receivers that require mutual TLS.' },
      { key: 'tls.certificatePassword', label: 'TLS: certificate password', kind: 'secret' },
      { key: 'tls.trustAnyCertificate', label: 'TLS: trust any server certificate (test systems only)', kind: 'bool' },
    ],
  },
  http: {
    label: 'HTTP sender', template: { type: 'http', name: 'api', url: 'https://', contentType: 'application/json' },
    fields: [
      { key: 'url', label: 'URL', required: true, wide: true, hint: 'Templates allowed, e.g. …/Patient/${PID-3.1}' },
      { key: 'method', label: 'Method', kind: 'select', options: ['POST', 'PUT', 'PATCH', 'GET', 'DELETE'], placeholder: 'POST' },
      { key: 'contentType', label: 'Content type', placeholder: 'application/hl7-v2' },
      { key: 'binary', label: 'The message is base64: send it decoded, as bytes', kind: 'bool', hint: 'For a PDF or an image taken from the message.' },
      { key: 'headers', label: 'Headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value' },
      { key: 'queryParameters', label: 'Query parameters', kind: 'kv', keyLabel: 'Name', valueLabel: 'Value template' },
      { key: 'authentication', label: 'Authentication', kind: 'select', options: [['none', 'None'], ['basic', 'Basic'], ['digest', 'Digest']], placeholder: 'None' },
      { key: 'username', label: 'User' },
      { key: 'password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
      { key: 'proxy', label: 'Proxy', placeholder: 'the server\'s HTTPS_PROXY setting', hint: 'For example http://proxy.north.example:3128.' },
      { key: 'proxyUsername', label: 'Proxy user' },
      { key: 'proxyPassword', label: 'Proxy password', kind: 'secret' },
    ],
  },
  soap: {
    label: 'SOAP web service',
    template: { type: 'soap', name: 'service', url: 'https://', body: '<submit xmlns="urn:example">\n  <message>${message}</message>\n</submit>' },
    fields: [
      { key: 'url', label: 'Service URL', required: true, wide: true, hint: 'Templates allowed.' },
      { key: 'version', label: 'SOAP version', kind: 'select', options: [['soap11', 'SOAP 1.1'], ['soap12', 'SOAP 1.2']], placeholder: 'SOAP 1.1' },
      { key: 'soapAction', label: 'SOAP action', placeholder: 'none' },
      { key: 'body', label: 'Body', kind: 'code', lang: 'xml', required: true,
        hint: '${message} inserts the message escaped, ${messageXml} inserts XML as it is; other placeholders are escaped too. A whole envelope is sent as it is.' },
      { key: 'header', label: 'SOAP header', kind: 'code', lang: 'xml', hint: 'XML placed in the envelope header. Optional.' },
      { key: 'responseElement', label: 'Store the content of this response element', placeholder: 'the whole response envelope', hint: 'Local name, e.g. return. A SOAP Fault always fails the send.' },
      { key: 'authentication', label: 'Authentication', kind: 'select', options: [['none', 'None'], ['basic', 'HTTP Basic'], ['usernameToken', 'WS-Security UsernameToken']], placeholder: 'None' },
      { key: 'username', label: 'User' },
      { key: 'password', label: 'Password', kind: 'secret', hint: 'Use ${env:NAME} to keep it out of the file.' },
      { key: 'headers', label: 'HTTP headers', kind: 'kv', keyLabel: 'Header', valueLabel: 'Value template' },
      { key: 'certificateFingerprint', label: 'Server certificate fingerprint (SHA-256)', placeholder: 'AB:CD:…', hint: 'For a self-signed certificate.' },
      { key: 'trustAnyCertificate', label: 'Trust any server certificate (test servers only)', kind: 'bool' },
      { key: 'clientCertificatePath', label: 'Client certificate (.pfx)', hint: 'For services that require mutual TLS.' },
      { key: 'clientCertificatePassword', label: 'Client certificate password', kind: 'secret' },
    ],
  },
  file: {
    label: 'File writer', template: { type: 'file', name: 'archive', directory: 'out', fileName: '${date:yyyy-MM-dd}/${MSH-10}.hl7' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, hint: 'A local path, a UNC path such as \\\\fileserver\\hl7 on Windows, or a mounted share on Linux.' },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7', hint: 'Templates allowed; subfolders are created.' },
      { key: 'append', label: 'Append to the file if it exists', kind: 'bool' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' },
    ],
  },
  sftp: {
    label: 'SFTP upload', template: { type: 'sftp', name: 'partner', connection: { host: '', username: '' }, directory: 'inbound' },
    fields: [...sftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  ftp: {
    label: 'FTP upload', template: { type: 'ftp', name: 'partner', connection: { host: '' }, directory: 'inbound' },
    fields: [...ftpFields,
      { key: 'directory', label: 'Remote folder', required: true },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.hl7', hint: 'Uploaded as name.part, then renamed.' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  s3: {
    label: 'S3 upload', template: { type: 's3', name: 'archive', connection: { bucket: '' }, prefix: 'hl7/', fileName: '${date:yyyy-MM-dd}/${MSH-10}.hl7' },
    fields: [...s3Fields,
      { key: 'prefix', label: 'Prefix', placeholder: 'top of the bucket' },
      { key: 'fileName', label: 'Object name', placeholder: '${messageId}.hl7', hint: 'Templates allowed; / makes sub-prefixes.' },
      { key: 'contentType', label: 'Content type', placeholder: 'text/plain' },
      { key: 'encoding', label: 'Encoding', kind: 'select', options: ENCODINGS, placeholder: 'utf-8' }],
  },
  database: {
    label: 'Database writer', template: { type: 'database', name: 'warehouse', driver: 'sqlServer', connectionString: 'Server=db;Database=Warehouse;User Id=switchboard;Password=${env:DB_PASSWORD};TrustServerCertificate=true', statement: 'INSERT INTO admissions (control_id, mrn, message) VALUES (@id, @mrn, @message)', parameters: { id: '${MSH-10}', mrn: '${PID-3.1}' } },
    fields: [
      { key: 'driver', label: 'Database', kind: 'select', options: DRIVERS, required: true },
      { key: 'connectionString', label: 'Connection string', required: true, wide: true },
      { key: 'statement', label: 'Statement', kind: 'code', lang: 'sql', required: true, hint: '@message is always available.' },
      { key: 'parameters', label: 'Parameters', kind: 'kv', keyLabel: 'Name (without @)', valueLabel: 'Value template' },
    ],
  },
  smtp: {
    label: 'E-mail', template: { type: 'smtp', name: 'email', host: 'smtp.example.org', port: 587, from: 'switchboard@example.org', to: '', subject: 'Message ${MSH-10} from ${channelName}' },
    fields: [
      { key: 'host', label: 'SMTP server', required: true },
      { key: 'port', label: 'Port', kind: 'number', placeholder: '587' },
      { key: 'security', label: 'Security', kind: 'select', options: [['auto', 'Automatic'], ['startTls', 'STARTTLS'], ['sslOnConnect', 'TLS on connect'], ['none', 'None']], placeholder: 'auto' },
      { key: 'username', label: 'User' },
      { key: 'password', label: 'Password', kind: 'secret' },
      { key: 'from', label: 'From', required: true },
      { key: 'to', label: 'To', required: true, hint: 'Comma-separated; templates allowed.' },
      { key: 'cc', label: 'Cc' },
      { key: 'subject', label: 'Subject', wide: true },
      { key: 'body', label: 'Body', kind: 'code', lang: 'text', hint: 'Empty sends the message itself.' },
      { key: 'attachMessage', label: 'Attach the message as a file', kind: 'bool' },
      { key: 'attachmentName', label: 'Attachment name', placeholder: 'message-${messageId}.txt' },
    ],
  },
  dicom: {
    label: 'DICOM sender', template: { type: 'dicom', name: 'pacs', host: '', port: 104, calledAeTitle: 'PACS' },
    fields: [
      { key: 'host', label: 'Host', required: true },
      { key: 'port', label: 'Port', kind: 'number', required: true },
      { key: 'calledAeTitle', label: 'Called AE title', required: true, hint: 'The AE title of the receiving system.' },
      { key: 'callingAeTitle', label: 'Calling AE title', placeholder: 'SWITCHBOARD', hint: 'The receiving system usually has to know it.' },
      { key: 'echo', label: 'Send C-ECHO', kind: 'action', run: dicomEcho, hint: 'The server calls the peer with the values above, saved or not, and shows the answer.' },
    ],
  },
  document: {
    label: 'Document writer', template: { type: 'document', name: 'report', directory: 'out/documents', fileName: '${date:yyyy-MM-dd}/${messageId}.pdf' },
    fields: [
      { key: 'directory', label: 'Folder', required: true, hint: 'A local path, a UNC path on Windows, or a mounted share on Linux.' },
      { key: 'fileName', label: 'File name', placeholder: '${messageId}.pdf', hint: 'Templates allowed; subfolders are created.' },
      { key: 'format', label: 'Format', kind: 'select', options: [['pdf', 'PDF'], ['html', 'HTML'], ['text', 'Plain text']], placeholder: 'PDF' },
      { key: 'title', label: 'Title', placeholder: 'none', hint: 'Printed at the top. Templates allowed, e.g. Result for ${PID-5.1}.' },
      { key: 'template', label: 'Template', kind: 'code', lang: 'text', hint: 'Empty writes the message itself. ${message} inserts the message; other ${...} values work as everywhere.' },
      { key: 'htmlTemplate', label: 'The template is HTML', kind: 'bool', hint: 'HTML output keeps it, with values escaped. PDF and text output turn it into text: no styling, images or borders.' },
      { key: 'pageSize', label: 'Page size (PDF)', kind: 'select', options: [['a4', 'A4'], ['letter', 'Letter']], placeholder: 'A4' },
      { key: 'fontSize', label: 'Font size (PDF, pt)', kind: 'number', placeholder: '10' },
      { key: 'monospaced', label: 'Fixed-width font (PDF)', kind: 'bool', default: true, hint: 'Keeps HL7 segments and columns aligned. PDF text uses the Windows-1252 letters; others lose their accents.' },
    ],
  },
  channel: {
    label: 'Channel writer', template: { type: 'channel', name: 'next', channelId: '' },
    fields: [{ key: 'channelId', label: 'Channel', kind: 'channel', required: true }],
  },
  script: {
    label: 'JavaScript', template: { type: 'script', name: 'script', code: "logger.info('sending ' + msg['MSH-10']);\nreturn 'ok';" },
    fields: [{ key: 'code', label: 'Script', kind: 'code', required: true }],
  },
};

const STEPS = {
  set: { label: 'Set a field', template: { type: 'set', field: 'MSH-5', value: '' }, fields: [{ key: 'field', label: 'Field', required: true }, { key: 'value', label: 'Value', hint: 'Templates allowed.' }] },
  copy: { label: 'Copy a field', template: { type: 'copy', from: '', to: '' }, fields: [{ key: 'from', label: 'From', required: true }, { key: 'to', label: 'To', required: true }] },
  map: {
    label: 'Translate a code', template: { type: 'map', field: '', lookup: '' },
    fields: [{ key: 'field', label: 'Field', required: true }, { key: 'target', label: 'Write to', hint: 'Empty writes back to the same field.' },
      { key: 'lookup', label: 'Lookup table', kind: 'lookup' }, { key: 'table', label: 'Or an inline table', kind: 'kv', keyLabel: 'Code', valueLabel: 'Becomes' },
      { key: 'default', label: 'When there is no match', hint: 'Empty keeps the original value.' }],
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

// ---------------------------------------------------------------- field rendering

function control(obj, spec, ctx, changed) {
  const value = get(obj, spec.key);
  const id = `f-${Math.random().toString(36).slice(2, 9)}`;
  const write = (v) => { set(obj, spec.key, v); changed(); };
  const kind = spec.kind ?? 'text';

  if (kind === 'bool') {
    const input = h('input', { type: 'checkbox', id, checked: (value ?? spec.default ?? false) || null, onchange: () => write(input.checked === (spec.default ?? false) ? undefined : input.checked) });
    return h('label', { class: 'check wide', for: id }, input, spec.label);
  }

  if (kind === 'action') {
    const out = h('span', { class: 'hint', role: 'status' });
    const button = h('button', { type: 'button', class: 'btn small', onclick: async () => {
      button.disabled = true;
      out.textContent = 'Waiting for an answer…';
      try { out.textContent = await spec.run(obj); } catch (err) { out.textContent = err.message; } finally { button.disabled = false; }
    } }, spec.label);
    return h('div', { class: 'field wide' }, h('div', {}, button), out, spec.hint ? h('span', { class: 'hint' }, spec.hint) : null);
  }

  if (kind === 'destinations') {
    const names = (ctx.model?.destinations ?? []).map((d) => d.name).filter(Boolean);
    const chosen = new Set(value ?? []);
    return h('fieldset', { class: 'field wide check-group' }, h('legend', { class: 'label' }, spec.label),
      names.length ? names.map((n) => h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: chosen.has(n) || null, onchange: (e) => {
        if (e.target.checked) chosen.add(n); else chosen.delete(n);
        write(chosen.size ? names.filter((x) => chosen.has(x)) : undefined);
      } }), n)) : h('span', { class: 'hint' }, 'The channel has no destinations yet.'),
      spec.hint ? h('span', { class: 'hint' }, spec.hint) : null);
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
      spec.required ? null : h('option', { value: '' }, spec.placeholder ? `Default (${spec.placeholder})` : 'None'),
      options.map(([v, l]) => h('option', { value: v, selected: value === v || null }, l)),
      value && !options.some(([v]) => v === value) ? h('option', { value, selected: true }, `${value} (not found)`) : null);
  } else if (kind === 'code') {
    input = codeArea(value, (v) => write(v || undefined), spec.lang === 'sql' ? 4 : 7, spec.label);
    input.id = id;
  } else if (kind === 'kv') {
    return h('div', { class: 'field wide' }, h('span', { class: 'label' }, spec.label), kvEditor(obj, spec, changed), spec.hint ? h('span', { class: 'hint' }, spec.hint) : null);
  } else {
    input = h('input', { type: kind === 'secret' ? 'password' : 'text', id, value: value ?? '', placeholder: spec.placeholder ?? '', required: spec.required || null, readonly: spec.readonly || null,
      autocomplete: kind === 'secret' ? 'new-password' : 'off', spellcheck: 'false', oninput: () => write(input.value) });
  }
  const wide = spec.wide || kind === 'code';
  return h('div', { class: 'field' + (wide ? ' wide' : '') },
    h('label', { for: id, class: 'label' }, spec.label, spec.required ? h('span', { class: 'req', 'aria-hidden': 'true' }, ' *') : null),
    spec.prefix ? h('div', { class: 'prefixed' }, h('span', {}, spec.prefix), input) : input,
    spec.hint ? h('span', { class: 'hint' }, spec.hint) : null);
}

function fields(obj, specs, ctx, changed) {
  return h('div', { class: 'form-grid' }, specs.map((s) => control(obj, s, ctx, changed)));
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
      return h('div', { class: 'kv-row' }, key, val, h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': `Remove ${k || 'row'}`, onclick: () => { commit(entries.filter((_, j) => j !== i)); draw(); } }, '✕'));
    }), h('button', { type: 'button', class: 'btn small', onclick: () => { commit([...entries, [`key${entries.length + 1}`, '']]); draw(); } }, 'Add row'));
  };
  draw();
  return box;
}

// ---------------------------------------------------------------- filter and steps

function filterEditor(owner, changed, dataType) {
  const example = PATH_EXAMPLES[dataType ?? 'hl7v2'] || 'field';
  const box = h('div', { class: 'rules' });
  const draw = () => {
    const filter = owner.filter;
    const rules = filter?.rules ?? [];
    const ensure = () => (owner.filter ??= { rules: [] });
    const rows = rules.map((rule, i) => {
      const op = rule.op ?? 'equals';
      const field = h('input', { type: 'text', value: rule.field ?? '', placeholder: example, 'aria-label': 'Field', spellcheck: 'false', oninput: () => { set(rule, 'field', field.value); changed(); } });
      const opSel = h('select', { 'aria-label': 'Condition', onchange: () => {
        set(rule, 'op', opSel.value === 'equals' ? undefined : opSel.value);
        if (['in', 'notIn'].includes(opSel.value)) { rule.values = rule.values ?? (rule.value ? [rule.value] : []); delete rule.value; }
        else if (rule.values) { rule.value = rule.values[0]; delete rule.values; }
        changed(); draw();
      } }, OPERATORS.map(([v, l]) => h('option', { value: v, selected: op === v || null }, l)));
      let value = null;
      if (op === 'script') {
        value = codeArea(rule.script, (v) => { set(rule, 'script', v); changed(); }, 3, 'Filter script');
      } else if (['in', 'notIn'].includes(op)) {
        const input = h('input', { type: 'text', value: (rule.values ?? []).join(', '), placeholder: 'A01, A04, A08', 'aria-label': 'Values, comma-separated', spellcheck: 'false',
          oninput: () => { rule.values = input.value.split(',').map((s) => s.trim()).filter(Boolean); changed(); } });
        value = input;
      } else if (!['exists', 'notExists'].includes(op)) {
        const input = h('input', { type: 'text', value: rule.value ?? '', 'aria-label': 'Value', spellcheck: 'false', oninput: () => { set(rule, 'value', input.value); changed(); } });
        value = input;
      }
      return h('div', { class: 'rule' + (op === 'script' ? ' script' : '') },
        op === 'script' ? null : field, opSel, value,
        h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: rule.negate || null, onchange: (e) => { set(rule, 'negate', e.target.checked || undefined); changed(); } }), 'not'),
        h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': 'Remove rule', onclick: () => {
          ensure().rules.splice(i, 1);
          if (!owner.filter.rules.length) delete owner.filter;
          changed(); draw();
        } }, '✕'));
    });
    const mode = h('select', { 'aria-label': 'Combine rules', onchange: () => { set(ensure(), 'mode', mode.value === 'all' ? undefined : mode.value); changed(); } },
      h('option', { value: 'all', selected: (filter?.mode ?? 'all') === 'all' || null }, 'all rules'), h('option', { value: 'any', selected: filter?.mode === 'any' || null }, 'any rule'));
    fill(box,
      rules.length ? h('p', { class: 'form-note' }, 'Accept the message when ', mode, ' match.') : h('p', { class: 'form-note' }, 'No filter: every message is accepted.'),
      rows,
      h('button', { type: 'button', class: 'btn small', onclick: () => { ensure().rules.push({ field: '', value: '' }); changed(); draw(); } }, 'Add rule'));
  };
  draw();
  return box;
}

/** source: the source transformer, the only place steps marked sourceOnly may go. */
function stepsEditor(owner, key, ctx, changed, emptyText, source = false) {
  const box = h('div', { class: 'steps' });
  const draw = () => {
    const steps = owner[key] ?? [];
    const commit = (list) => { if (list.length) owner[key] = list; else delete owner[key]; changed(); draw(); };
    fill(box, steps.length ? null : h('p', { class: 'form-note' }, emptyText),
      steps.map((step, i) => {
        const spec = STEPS[step.type] ?? { label: step.type, fields: [] };
        const type = h('select', { 'aria-label': 'Step type', onchange: () => { const list = [...steps]; list[i] = retype(step, STEPS[type.value].template, ['name', 'enabled']); commit(list); } },
          Object.entries(STEPS).filter(([t, s]) => source || !s.sourceOnly || step.type === t).map(([t, s]) => h('option', { value: t, selected: step.type === t || null }, s.label)));
        const move = (d) => { const list = [...steps]; [list[i], list[i + d]] = [list[i + d], list[i]]; commit(list); };
        return h('div', { class: 'step' + (step.enabled === false ? ' off' : '') },
          h('div', { class: 'step-head' }, h('span', { class: 'step-n' }, i + 1), type,
            h('input', { type: 'text', value: step.name ?? '', placeholder: 'Describe this step (optional)', 'aria-label': 'Step name', oninput: (e) => { set(step, 'name', e.target.value); changed(); } }),
            h('label', { class: 'check' }, h('input', { type: 'checkbox', checked: step.enabled !== false || null, onchange: (e) => { set(step, 'enabled', e.target.checked ? undefined : false); changed(); draw(); } }), 'on'),
            h('span', { class: 'step-tools' },
              h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': 'Move up', disabled: i === 0 || null, onclick: () => move(-1) }, '↑'),
              h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': 'Move down', disabled: i === steps.length - 1 || null, onclick: () => move(1) }, '↓'),
              h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': 'Remove step', onclick: () => commit(steps.filter((_, j) => j !== i)) }, '✕'))),
          fields(step, spec.fields, ctx, changed),
          spec.withFilter ? [h('p', { class: 'form-note' }, 'Only when the message matches these rules (no rules: always).'), filterEditor(step, changed, ctx.model?.dataType ?? 'hl7v2')] : null);
      }),
      h('button', { type: 'button', class: 'btn small', onclick: () => commit([...steps, clone(STEPS.set.template)]) }, 'Add step'));
  };
  draw();
  return box;
}

// ---------------------------------------------------------------- sections

const SECTIONS = [['general', 'General'], ['source', 'Source'], ['filter', 'Filter and transformer'], ['destinations', 'Destinations'], ['scripts', 'Scripts'], ['storage', 'Storage and attachments']];

/** A comma-separated text input for a list of strings; an empty list removes the key. */
function listField(obj, key, label, placeholder, hint, changed) {
  const input = h('input', { type: 'text', value: (get(obj, key) ?? []).join(', '), placeholder, spellcheck: 'false',
    oninput: () => { const items = input.value.split(',').map((t) => t.trim()).filter(Boolean); set(obj, key, items.length ? items : undefined); changed(); } });
  return h('div', { class: 'field' }, h('span', { class: 'label' }, label), input, hint ? h('span', { class: 'hint' }, hint) : null);
}

function delimitedSettings(model, ctx, changed) {
  const settings = model.delimited ?? {};
  const commit = () => { if (Object.keys(settings).length) model.delimited = settings; else delete model.delimited; changed(); };
  return [
    h('h4', {}, 'Delimited format'),
    h('p', { class: 'form-note' }, 'Type \\t for a tab and \\n or \\r\\n for line breaks. Address values as row[2].name or row[2].3; a bare column name reads the first record.'),
    fields(settings, [
      { key: 'columnSeparator', label: 'Column separator', placeholder: ',' },
      { key: 'recordSeparator', label: 'Record separator', placeholder: '\\n', hint: 'With \\n, CRLF line endings are read too.' },
      { key: 'quote', label: 'Quote character', placeholder: '"', hint: 'A quote inside a value is written twice.' },
      { key: 'header', label: 'The first record holds the column names', kind: 'bool' },
    ], ctx, commit),
    h('div', { class: 'form-grid' }, listField(settings, 'columnNames', 'Column names', 'mrn, name, ward', 'Use these names instead of, or without, a header row.', commit)),
  ];
}

function general(model, ctx, changed, redraw) {
  const type = model.dataType ?? 'hl7v2';
  return [
    fields(model, [
      { key: 'id', label: 'Id', required: true, readonly: !ctx.isNew, hint: ctx.isNew ? 'Lower-case letters, digits and dashes. It becomes the file name.' : 'The file name. Clone the channel to change it.' },
      { key: 'name', label: 'Name', required: true },
      { key: 'description', label: 'Description', wide: true },
    ], ctx, changed),
    fields(model, [
      { key: 'dataType', label: 'Message format', kind: 'select', options: DATA_TYPES, placeholder: 'HL7 v2',
        hint: type === 'x12' ? 'Delimiters are read from the ISA segment. Paths look like NM1[2]-03 or CLM-05-1.' : undefined },
      { key: 'enabled', label: 'Enabled', kind: 'bool', default: true },
    ], ctx, () => { changed(); if ((model.dataType ?? 'hl7v2') !== type) redraw(); }),
    fields(model, [
      { key: 'initialState', label: 'When deployed', kind: 'select', options: [['started', 'Start'], ['paused', 'Start paused (source closed)'], ['stopped', 'Stay stopped']], placeholder: 'Start',
        hint: 'Applies to an enabled channel. A redeploy keeps a running channel running.' },
    ], ctx, changed),
    h('div', { class: 'form-grid' },
      listField(model, 'tags', 'Tags', 'adt, lab', 'Alert rules can target tags.', changed),
      listField(model, 'dependsOn', 'Depends on', 'lab-archive', 'Channel ids deployed and started before this one, and stopped after it.', changed)),
    fields(model, [
      { key: 'processingThreads', label: 'Messages processed at once', kind: 'number', placeholder: '1',
        hint: 'Above 1, messages from the source run side by side and can finish out of order; each destination queue still sends in the order messages reached it. Keep 1 where order matters, as for ADT.' },
    ], ctx, changed),
    type === 'delimited' ? delimitedSettings(model, ctx, changed) : null,
  ];
}

function batchSettings(src, changed, redraw) {
  const batch = src.batch;
  const select = h('select', { id: 'f-batch', onchange: () => {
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
    h('h4', {}, 'Batch'),
    h('p', { class: 'form-note' }, 'Split one received payload into several messages. Each part is stored and processed on its own, in order, with a shared batchId you can search for. Delimited splitting uses the format set under General and repeats the header row in every part.'),
    h('div', { class: 'form-grid' }, h('div', { class: 'field' }, h('label', { for: 'f-batch', class: 'label' }, 'Split'), select)),
    extra.length ? fields(src, extra, {}, changed) : null,
  ];
}

function source(model, ctx, changed, redraw) {
  const src = model.source ?? (model.source = clone(SOURCES.mllp.template));
  const spec = SOURCES[src.type] ?? { fields: [] };
  const responders = [['', 'Automatic ACK'], ...(model.destinations ?? []).map((d) => [d.name, `Destination ${d.name}`]), ...(model.postprocessor ? [['postprocessor', 'Postprocessor']] : [])];
  return [
    h('div', { class: 'type-cards', role: 'radiogroup', 'aria-label': 'Source type' }, Object.entries(SOURCES).map(([t, s]) =>
      h('button', { type: 'button', role: 'radio', 'aria-checked': String(src.type === t), class: 'type-card', onclick: () => {
        if (src.type === t) return;
        model.source = retype(src, s.template, t === 'dicom' ? ['response'] : ['response', 'respondFrom', 'batch']);
        // a DICOM listener produces dicom messages; the object is then always kept as an attachment
        if (t === 'dicom') { model.dataType = 'dicom'; delete model.attachments; }
        changed(); redraw();
      } }, h('strong', {}, s.label), h('span', {}, s.blurb)))),
    src.type === 'channel' ? h('p', { class: 'form-note' }, 'Point a channel destination in another channel at ', h('code', {}, model.id), ' to send messages here.') : fields(src, spec.fields, ctx, changed),
    h('h4', {}, 'Response'),
    fields(src, [
      { key: 'response', label: 'Answer the sender', kind: 'select', options: [['afterProcessing', 'After processing'], ['onReceive', 'As soon as it is stored'], ['none', 'Never']], placeholder: 'after processing' },
      ...(src.type === 'dicom' ? [] : [{ key: 'respondFrom', label: 'Reply with', kind: 'select', options: responders.slice(1), placeholder: 'automatic ACK', hint: 'Forward a destination\'s reply, e.g. the ACK of the receiving system.' }]),
    ], ctx, changed),
    (model.dataType ?? 'hl7v2') === 'hl7v2' && src.type !== 'dicom' && src.response !== 'none' ? ackSettings(src, ctx, changed) : null,
    src.type === 'dicom'
      ? h('p', { class: 'form-note' }, 'The peer gets Success once the message is stored (as soon as it is stored) or processed, and Processing Failure when it errored. Each object is one message: its metadata as JSON (patientId, studyInstanceUid, modality, tags.<Keyword>) with the object kept as an attachment.')
      : batchSettings(src, changed, redraw),
  ];
}

/** Codes and texts of the generated ACK; left empty, the usual AA, AE and AR with the error as text are sent. */
function ackSettings(src, ctx, changed) {
  return h('div', {},
    h('h4', {}, 'Generated ACK'),
    fields(src, [
      { key: 'ack.acceptCode', label: 'Accept code', kind: 'select', options: [['AA', 'AA (original mode)'], ['CA', 'CA (enhanced mode)']], placeholder: 'AA' },
      { key: 'ack.errorCode', label: 'Error code', kind: 'select', options: [['AE', 'AE'], ['CE', 'CE']], placeholder: 'AE' },
      { key: 'ack.rejectCode', label: 'Reject code', kind: 'select', options: [['AR', 'AR'], ['CR', 'CR']], placeholder: 'AR', hint: 'Sent when the message cannot be parsed.' },
      { key: 'ack.acceptText', label: 'Accept text (MSA-3)', placeholder: 'empty' },
      { key: 'ack.errorText', label: 'Error text (MSA-3)', placeholder: 'the error', hint: 'The error itself still goes into ERR-8.' },
      { key: 'ack.rejectText', label: 'Reject text (MSA-3)', placeholder: 'the parser\'s message' },
      { key: 'ack.useMsh15', label: 'Follow the sender\'s MSH-15 (NE: no ACK, SU: only accepts, ER: only errors)', kind: 'bool' },
    ], ctx, changed));
}

const PATH_NOTES = {
  hl7v2: 'HL7 paths such as PID-5.1 or OBX[2]-5', json: 'dotted JSON paths such as patient.ids[0].value', xml: 'XPath such as /order/patient/@mrn',
  delimited: 'a record and a column such as row[2].name or row[2].3', x12: 'a segment, element and component such as NM1[2]-03 or CLM-05-1', raw: 'any name: raw text is read and written whole',
  dicom: 'dotted paths into the DICOM metadata such as patientId, modality or tags.InstitutionName',
};

function filterSection(model, ctx, changed) {
  const type = model.dataType ?? 'hl7v2';
  return [
    h('h4', {}, 'Filter'), h('p', { class: 'form-note' }, 'Filtered messages are stored with the reason and go nowhere.'),
    filterEditor(model, changed, type),
    h('h4', {}, 'Transformer'), h('p', { class: 'form-note' }, `Steps run in order. Fields use ${PATH_NOTES[type] ?? PATH_NOTES.hl7v2}.`),
    stepsEditor(model, 'transformer', ctx, changed, 'No steps: the message passes through unchanged.', true),
  ];
}

function destinations(model, ctx, changed, redraw, open) {
  const list = model.destinations ?? (model.destinations = []);
  const common = ['name', 'enabled', 'filter', 'transformer', 'queue', 'timeoutSeconds', 'outboundDataType', 'responseTransformer', 'waitForPrevious', 'reattach'];
  const items = list.map((d, i) => {
    const spec = DESTINATIONS[d.type] ?? { fields: [] };
    const type = h('select', { 'aria-label': 'Destination type', onchange: () => { list[i] = retype(d, DESTINATIONS[type.value].template, common); changed(); redraw(); } },
      Object.entries(DESTINATIONS).map(([t, s]) => h('option', { value: t, selected: d.type === t || null }, s.label)));
    const move = (delta) => { [list[i], list[i + delta]] = [list[i + delta], list[i]]; delete list[0].waitForPrevious; open.dest = i + delta; changed(); redraw(); };
    const details = h('details', { class: 'dest', open: open.dest === i || null, ontoggle: (e) => { if (e.target.open) open.dest = i; } },
      h('summary', {}, h('span', { class: 'dest-n' }, i + 1), h('strong', {}, d.name || '(no name)'), h('span', { class: 'muted' }, spec.label ?? d.type), d.enabled === false ? h('span', { class: 'tag' }, 'disabled') : null,
        d.queue?.mode === 'never' ? null : h('span', { class: 'tag' }, d.queue?.mode === 'always' ? 'queued' : 'queue on failure'),
        d.waitForPrevious && i > 0 ? h('span', { class: 'tag', title: 'Waits while the destination before it is queued' }, 'waits for previous') : null),
      h('div', { class: 'dest-body' },
        h('div', { class: 'dest-tools' }, type,
          h('button', { type: 'button', class: 'btn small', disabled: i === 0 || null, onclick: () => move(-1) }, 'Move up'),
          h('button', { type: 'button', class: 'btn small', disabled: i === list.length - 1 || null, onclick: () => move(1) }, 'Move down'),
          h('button', { type: 'button', class: 'btn small danger', onclick: () => { if (confirm(`Remove destination ${d.name}?`)) { list.splice(i, 1); if (list[0]) delete list[0].waitForPrevious; open.dest = -1; changed(); redraw(); } } }, 'Remove')),
        fields(d, [{ key: 'name', label: 'Name', required: true }, { key: 'enabled', label: 'Enabled', kind: 'bool', default: true }], ctx, () => { changed(); }),
        fields(d, spec.fields, ctx, changed),
        i > 0 || model.attachments ? h('h4', {}, 'Order and attachments') : null,
        i === 0 ? null : h('p', { class: 'form-note' }, 'Destinations run in list order and each sees the replies of those before it in responseMap. When the one before is queued, a destination normally goes ahead without its reply; with the option below it waits in its own queue until that one has been delivered or has given up, then runs its filter and transformer with the reply.'),
        fields(d, [
          ...(i > 0 ? [{ key: 'waitForPrevious', label: 'Wait for the destination before it', kind: 'bool' }] : []),
          ...(model.attachments ? [{ key: 'reattach', label: 'Put attachments back into the message when sending', kind: 'bool', default: true, hint: 'Off leaves the content out (the placeholder is removed), e.g. for a system that must not receive the documents.' }] : []),
        ], ctx, changed),
        h('h4', {}, 'Queue'),
        fields(d, [
          { key: 'queue.mode', label: 'Queue', kind: 'select', options: [['onFailure', 'When sending fails'], ['always', 'Always (answer first, send after)'], ['never', 'Never (fail the message)']], placeholder: 'when sending fails' },
          { key: 'queue.retryIntervalSeconds', label: 'Retry every (s)', kind: 'number', placeholder: '10' },
          { key: 'queue.maxRetries', label: 'Give up after', kind: 'number', placeholder: 'never', hint: 'Empty retries until it works: nothing is dropped silently.' },
          { key: 'queue.rotate', label: 'Let later messages pass a failing one', kind: 'bool', hint: 'A message waiting for its retry no longer holds the queue. Order is lost, so leave this off for ADT and orders.' },
          { key: 'timeoutSeconds', label: 'Timeout (s)', kind: 'number', placeholder: '30' },
          { key: 'outboundDataType', label: 'Send as', kind: 'select', options: DATA_TYPES, placeholder: 'same as channel' },
        ], ctx, changed),
        h('h4', {}, 'Filter'), filterEditor(d, changed, model.dataType ?? 'hl7v2'),
        h('h4', {}, 'Transformer'), stepsEditor(d, 'transformer', ctx, changed, 'Sends the channel\'s transformed message as it is.'),
        h('h4', {}, 'Response transformer'), h('p', { class: 'form-note' }, 'Runs on the reply (ACK, HTTP body). Save values to the response map, or throw to fail the delivery.'),
        stepsEditor(d, 'responseTransformer', ctx, changed, 'The reply is stored as received.')));
    return details;
  });
  const add = h('select', { 'aria-label': 'Add a destination', onchange: () => {
    if (!add.value) return;
    const t = clone(DESTINATIONS[add.value].template);
    let n = 1; while (list.some((d) => d.name === (n === 1 ? t.name : `${t.name}-${n}`))) n++;
    if (n > 1) t.name = `${t.name}-${n}`;
    list.push(t); open.dest = list.length - 1; changed(); redraw();
  } }, h('option', { value: '' }, 'Add a destination…'), Object.entries(DESTINATIONS).map(([t, s]) => h('option', { value: t }, s.label)));
  return [list.length ? null : h('p', { class: 'form-note' }, 'No destinations: messages are stored and go nowhere.'), items, h('div', { style: 'margin-top:10px' }, add)];
}

function scripts(model, ctx, changed) {
  const block = (key, title, text) => h('div', { class: 'script-block' }, h('h4', {}, title), h('p', { class: 'form-note' }, text),
    codeArea(model[key], (v) => { set(model, key, v || undefined); changed(); }, 6, title));
  return [
    h('p', { class: 'form-note' }, 'Global scripts (Templates and lookups page) run around these: the global deploy and preprocessor before the channel\'s, the global undeploy and postprocessor after it. Scripts read the configuration map with $cfg(\'key\').'),
    block('preprocessor', 'Preprocessor', 'Runs on the raw text before it is parsed. Return the text to use, e.g. to strip a vendor prefix.'),
    block('postprocessor', 'Postprocessor', 'Runs after every destination. responseMap holds their replies; return a string to reply with it (Reply with: Postprocessor).'),
    block('deployScript', 'Deploy', 'Runs once when the channel starts, e.g. to fill globalChannelMap.'),
    block('undeployScript', 'Undeploy', 'Runs when the channel stops.'),
  ];
}


const ATTACHMENT_HANDLERS = [['regex', 'Regular expression'], ['hl7', 'HL7: OBX-5 of type ED'], ['json', 'JSON path']];

function attachmentSettings(model, ctx, changed, redraw) {
  const type = model.dataType ?? 'hl7v2';
  if (type === 'dicom') {
    return [h('h4', {}, 'Attachments'),
      h('p', { class: 'form-note' }, 'A DICOM channel always keeps the object (pixel data included) in the attachment store, encrypted when data protection is on, and stores only its metadata in the message. A DICOM sender puts it back when it sends. Keep message content stored: the object belongs to the stored message.')];
  }
  const settings = model.attachments;
  const select = h('select', { id: 'f-attachments', onchange: () => {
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
    h('h4', {}, 'Attachments'),
    h('p', { class: 'form-note' }, 'Moves large content, such as a base64 PDF, out of the stored message into the attachment store (encrypted when data protection is on). The message keeps a ${attachment:id} token and destinations put the content back when they send. Attachments are deleted with their message.'),
    type === 'hl7v2' || !settings || settings.type !== 'hl7' ? null : h('p', { class: 'form-note warn' }, 'The HL7 handler needs the HL7 v2 message format.'),
    h('div', { class: 'form-grid' }, h('div', { class: 'field' }, h('label', { for: 'f-attachments', class: 'label' }, 'Extract'), select)),
    extra.length ? fields(settings, extra, ctx, changed) : null,
  ];
}
function storage(model, ctx, changed, redraw) {
  const box = h('div', { class: 'rules' });
  const draw = () => {
    const cols = model.metadata ?? [];
    const commit = () => { if (!cols.length) delete model.metadata; changed(); };
    fill(box, cols.map((c, i) => h('div', { class: 'rule' },
      h('input', { type: 'text', value: c.name, placeholder: 'mrn', 'aria-label': 'Column name', spellcheck: 'false', oninput: (e) => { c.name = e.target.value; changed(); } }),
      h('input', { type: 'text', value: c.field, placeholder: 'PID-3.1', 'aria-label': 'Field or template', spellcheck: 'false', oninput: (e) => { c.field = e.target.value; changed(); } }),
      h('label', { class: 'check', title: 'Holds patient data: masked for viewers and other masked roles' },
        h('input', { type: 'checkbox', checked: c.sensitive || null, onchange: (e) => { set(c, 'sensitive', e.target.checked || undefined); changed(); } }), 'sensitive'),
      h('button', { type: 'button', class: 'btn small icon-btn', 'aria-label': `Remove column ${c.name}`, onclick: () => { cols.splice(i, 1); commit(); draw(); } }, '✕'))),
    h('button', { type: 'button', class: 'btn small', onclick: () => { (model.metadata ??= []).push({ name: '', field: '' }); changed(); draw(); } }, 'Add column'));
  };
  draw();
  return [
    h('h4', {}, 'Metadata columns'),
    h('p', { class: 'form-note' }, 'Values saved with every message, shown in the message browser and searchable with meta.name=value. A field path, a map value or a template like ${PID-5.1} ${PID-5.2}. Mark columns that hold patient data as sensitive: they are masked for the roles set in Switchboard:Masking (viewers by default).'),
    box,
    h('h4', {}, 'Storage'),
    fields(model, [
      { key: 'storage.retainDays', label: 'Keep messages for (days)', kind: 'number', placeholder: '30', hint: '0 keeps them forever.' },
      { key: 'storage.retainContentDays', label: 'Keep content for (days)', kind: 'number', placeholder: '0', hint: 'Clears the message text, responses and maps sooner while status and metadata stay searchable. 0 keeps content as long as the message; must be less than the days above.' },
      { key: 'storage.storeContent', label: 'Store message content', kind: 'bool', default: true, hint: 'Off keeps only status and metadata, for channels carrying data you may not retain.' },
      { key: 'storage.keepErrors', label: 'Keep failed messages', kind: 'bool', hint: 'Failed messages are not pruned or cleared until they are reprocessed or removed.' },
    ], ctx, changed),
    attachmentSettings(model, ctx, changed, redraw),
  ];
}

/**
 * Renders the form into container. ctx: { channels: [{id, name}], lookups: [name], isNew, selfId }.
 * onChange is called after every edit with the (mutated) model.
 */
export function channelForm(container, model, ctx, onChange, initial = 'general') {
  ctx = { ...ctx, model };
  let section = initial;
  const open = { dest: 0 };
  const nav = h('div', { class: 'form-nav', role: 'tablist', 'aria-label': 'Channel sections' });
  const body = h('div', { class: 'form-body' });
  const changed = () => onChange(model);
  const redraw = () => {
    fill(nav, SECTIONS.map(([key, label]) => h('button', { type: 'button', role: 'tab', 'aria-selected': String(key === section), onclick: () => { section = key; redraw(); } },
      label, key === 'destinations' ? h('span', { class: 'n' }, (model.destinations ?? []).length) : null)));
    const content = {
      general: () => general(model, ctx, changed, redraw),
      source: () => source(model, ctx, changed, redraw),
      filter: () => filterSection(model, ctx, changed),
      destinations: () => destinations(model, ctx, changed, redraw, open),
      scripts: () => scripts(model, ctx, changed),
      storage: () => storage(model, ctx, changed, redraw),
    }[section]();
    fill(body, content);
  };
  redraw();
  fill(container, nav, body);
  return { show: (s) => { section = s; redraw(); } };
}
