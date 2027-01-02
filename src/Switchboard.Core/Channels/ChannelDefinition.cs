using System.Text.Json;
using System.Text.Json.Serialization;

namespace Switchboard.Channels;

/// <summary>
/// A channel as stored in <c>channels/&lt;id&gt;.json</c>: one source, an optional filter and transformer, and
/// one or more destinations, each with its own filter, transformer and queue.
/// </summary>
public sealed record ChannelDefinition
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool Enabled { get; init; } = true;
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>The folder the console lists the channel under (Mirth's channel group). Unlike tags, a channel is in at
    /// most one group, and the engine does nothing with it.</summary>
    public string? Group { get; init; }

    /// <summary>How inbound content is parsed: hl7v2, json, xml, raw, delimited, x12 or dicom.</summary>
    public DataType DataType { get; init; } = DataType.Hl7v2;

    /// <summary>Separators, quoting and column names for delimited content; defaults to comma-separated without a header.</summary>
    public DelimitedSettings? Delimited { get; init; }

    /// <summary>Strict checks on received HL7 v2 messages, after the preprocessor; messages that fail them are rejected
    /// and stored as errors with every violation listed. HL7 v2 channels only.</summary>
    public Hl7Validation? Hl7Validation { get; init; }

    public required SourceDefinition Source { get; init; }
    public FilterDefinition? Filter { get; init; }
    public IReadOnlyList<TransformStep> Transformer { get; init; } = [];
    public IReadOnlyList<DestinationDefinition> Destinations { get; init; } = [];

    /// <summary>JavaScript run once when the channel is deployed (set up globalMap entries, lookup tables).</summary>
    public string? DeployScript { get; init; }

    /// <summary>JavaScript run when the channel is stopped or undeployed (flush state, release resources).</summary>
    public string? UndeployScript { get; init; }

    /// <summary>JavaScript run on the raw text before it is parsed. <c>message</c> holds the text; return the text to
    /// process, or nothing to keep it unchanged. Typical uses: strip a vendor header, fix a broken segment terminator.</summary>
    public string? Preprocessor { get; init; }

    /// <summary>JavaScript run after every destination has been processed, with each destination's response in
    /// <c>responseMap</c>. Its return value is sent to the sender when <c>respondFrom</c> is <c>postprocessor</c>.</summary>
    public string? Postprocessor { get; init; }

    /// <summary>Values extracted from every message after the source transformer, shown as columns in the message
    /// browser and searchable, e.g. MRN, visit number or ward.</summary>
    public IReadOnlyList<MetadataColumn> Metadata { get; init; } = [];

    public StorageSettings Storage { get; init; } = new();

    /// <summary>Moves large embedded content (a PDF in OBX-5, a base64 image in a JSON document) out of the stored
    /// message into the attachment store, leaving a token that destinations replace with the content when they send.</summary>
    public AttachmentSettings? Attachments { get; init; }

    /// <summary>How many messages the channel processes at once; null or 1 processes them one at a time, in the order
    /// they arrive. More threads raise throughput, but messages can finish out of order: each destination still
    /// delivers in the order messages reached it, which is no longer the order they were received.</summary>
    public int? ProcessingThreads { get; init; }

    /// <summary>What an enabled channel does when it is deployed: <c>started</c> (the default), <c>paused</c> (queues
    /// and workers run, the source does not accept messages until someone starts it) or <c>stopped</c>. A redeploy of
    /// a channel that is running keeps it running.</summary>
    public ChannelInitialState InitialState { get; init; } = ChannelInitialState.Started;

    /// <summary>Ids of channels this one needs, typically the channels it routes to. They are deployed and started
    /// before it and stopped after it; nothing else is enforced.</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];
}

public enum ChannelInitialState { Started, Paused, Stopped }

public enum AttachmentHandler
{
    /// <summary>Every match of <see cref="AttachmentSettings.Pattern"/>; a group named <c>data</c>, or else group 1,
    /// narrows what is taken out.</summary>
    Regex,
    /// <summary>The data component (OBX-5.5) of every OBX whose value type (OBX-2) is ED.</summary>
    Hl7,
    /// <summary>Every string the JSON path <see cref="AttachmentSettings.Path"/> selects.</summary>
    Json,
}

/// <summary>An attachment handler. Extracted content is stored next to the message store, encrypted when message
/// encryption is on, and deleted with its message.</summary>
public sealed record AttachmentSettings
{
    public required AttachmentHandler Type { get; init; }

    /// <summary>For <c>regex</c>.</summary>
    public string? Pattern { get; init; }

    /// <summary>For <c>json</c>: a JSON path such as <c>$.document.data</c> or <c>$..content</c>.</summary>
    public string? Path { get; init; }

    /// <summary>Media type of what is extracted. The HL7 handler reads it from OBX-5.2 and OBX-5.3 and uses this only
    /// when they are empty.</summary>
    public string? MimeType { get; init; }

    /// <summary>The extracted text is base64, so a download decodes it. The HL7 handler reads this from OBX-5.4.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Base64 { get; init; }

    /// <summary>Content shorter than this many characters stays in the message.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MinSize { get; init; }
}

/// <summary><c>dicom</c> is the JSON document a DICOM listener builds from a received object: its metadata, read with
/// dotted paths like JSON, and the object itself, which is always kept as an attachment.</summary>
public enum DataType { Hl7v2, Json, Xml, Raw, Delimited, X12, Dicom }

/// <summary>
/// Delimited text such as CSV or pipe-separated extracts. <c>\t</c>, <c>\n</c> and <c>\r</c> written as two characters
/// are read as tab, line feed and carriage return, so separators can be typed into a form. A quote inside a quoted
/// value is escaped by doubling it.
/// </summary>
public sealed record DelimitedSettings
{
    public string ColumnSeparator { get; init; } = ",";

    /// <summary>Between records. With a line feed, CRLF line endings are read too and written back as they came.</summary>
    public string RecordSeparator { get; init; } = "\n";

    /// <summary>Encloses values that contain a separator; empty turns quoting off.</summary>
    public string Quote { get; init; } = "\"";

    /// <summary>The first record holds the column names.</summary>
    public bool Header { get; init; }

    /// <summary>Column names to use instead of (or without) a header row.</summary>
    public IReadOnlyList<string> ColumnNames { get; init; } = [];
}

/// <summary>A custom column: <c>field</c> is an HL7 path, JSON or XML path, map key, or a ${...} template.</summary>
public sealed record MetadataColumn
{
    public required string Name { get; init; }
    public required string Field { get; init; }

    /// <summary>Holds patient data (a name, a birth date): masked for the roles in Switchboard:Masking.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Sensitive { get; init; }
}

public sealed record StorageSettings
{
    /// <summary>Messages older than this are pruned. 0 keeps them forever.</summary>
    public int RetainDays { get; init; } = 30;

    /// <summary>Content (raw, transformed, responses, maps, logs) of messages older than this is cleared while their
    /// metadata stays searchable until <see cref="RetainDays"/>. 0 keeps content as long as the message.</summary>
    public int RetainContentDays { get; init; }

    /// <summary>Failed messages are kept whole, past both retention periods, until someone reprocesses or removes them.</summary>
    public bool KeepErrors { get; init; }

    /// <summary>When false only metadata (status, type, control id, timings) is kept, not the content.
    /// Useful for high-volume channels carrying data you are not allowed to retain.</summary>
    public bool StoreContent { get; init; } = true;
}

/// <summary>
/// Strict HL7 v2 checks. Without it a channel takes any text the parser can read: an MSH first, five distinct
/// delimiters and three-character segment ids. With it, a received message must also have MSH-9, MSH-10 and MSH-12,
/// only one MSH, upper-case segment ids, the segments its type needs and whatever the profiles add.
/// </summary>
public sealed record Hl7Validation
{
    /// <summary>MSH-12 values accepted, e.g. <c>2.3</c>, <c>2.5.1</c>; empty accepts any version.</summary>
    public IReadOnlyList<string> Versions { get; init; } = [];

    /// <summary>The longest a field may be, in characters of its encoded text; 0 sets no limit.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int MaxFieldLength { get; init; }

    /// <summary>Check the built-in table of segments common ADT, ORU, ORM, SIU, MDM and ACK messages need.</summary>
    public bool RequiredSegments { get; init; } = true;

    /// <summary>Line feeds and CRLF between segments are read as carriage returns (the default). False makes anything
    /// but a carriage return between segments a violation, for senders that must follow the standard to the letter.</summary>
    public bool ConvertLineBreaks { get; init; } = true;

    /// <summary>The ACK for a message that fails: <c>AR</c> (reject, the default) or <c>AE</c> (error); the channel's
    /// <c>source.ack</c> codes replace them as for any other ACK.</summary>
    public string RejectWith { get; init; } = "AR";

    /// <summary>Segments and fields particular message types must have, on top of the built-in table.</summary>
    public IReadOnlyList<Hl7Profile> Profiles { get; init; } = [];
}

/// <summary>What messages of one type must carry: <c>messageType</c> is <c>ADT^A01</c>, <c>ADT^*</c> (or <c>ADT</c>) for
/// every trigger event of a message code, or <c>*</c> for every message.</summary>
public sealed record Hl7Profile
{
    public required string MessageType { get; init; }

    /// <summary>Segment ids that must appear at least once.</summary>
    public IReadOnlyList<string> Segments { get; init; } = [];

    /// <summary>HL7 paths that must have a value, e.g. <c>PID-3.1</c> or <c>PV1-3</c>.</summary>
    public IReadOnlyList<string> Fields { get; init; } = [];
}

// ---------- sources

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(MllpSource), "mllp")]
[JsonDerivedType(typeof(HttpSource), "http")]
[JsonDerivedType(typeof(SoapSource), "soap")]
[JsonDerivedType(typeof(FileSource), "file")]
[JsonDerivedType(typeof(ChannelSource), "channel")]
[JsonDerivedType(typeof(ScriptSource), "script")]
[JsonDerivedType(typeof(DatabaseSource), "database")]
[JsonDerivedType(typeof(SftpSource), "sftp")]
[JsonDerivedType(typeof(FtpSource), "ftp")]
[JsonDerivedType(typeof(S3Source), "s3")]
[JsonDerivedType(typeof(DicomSource), "dicom")]
public abstract record SourceDefinition
{
    /// <summary>When the sender gets its response (ACK for MLLP, body for HTTP).</summary>
    public ResponseMode Response { get; init; } = ResponseMode.AfterProcessing;

    /// <summary>Destination whose response is returned to the sender instead of a generated ACK.</summary>
    public string? RespondFrom { get; init; }

    /// <summary>Splits one received payload into several messages before anything is stored.</summary>
    public BatchSettings? Batch { get; init; }

    /// <summary>How generated HL7 ACKs look: codes, MSA-3 texts and whether MSH-15 decides when one is sent.</summary>
    public AckSettings? Ack { get; init; }
}

/// <summary>
/// Shapes the ACKs Switchboard generates for HL7 v2 channels. Receivers that expect enhanced-mode codes (CA, CE, CR),
/// a fixed MSA-3 text or no ACK when MSH-15 says so can be met without a script.
/// </summary>
public sealed record AckSettings
{
    public string AcceptCode { get; init; } = "AA";
    public string ErrorCode { get; init; } = "AE";
    public string RejectCode { get; init; } = "AR";

    /// <summary>MSA-3 of a positive ACK; empty when null.</summary>
    public string? AcceptText { get; init; }

    /// <summary>MSA-3 of an error ACK instead of the error itself, which still goes into ERR-8.</summary>
    public string? ErrorText { get; init; }

    /// <summary>MSA-3 of a reject ACK (a message that could not be parsed) instead of the parser's message.</summary>
    public string? RejectText { get; init; }

    /// <summary>Follow the sender's MSH-15: NE sends no ACK, SU only positive ones, ER only errors, AL or empty always.</summary>
    public bool UseMsh15 { get; init; }
}

public enum BatchSplit
{
    /// <summary>One message per MSH; FHS, BHS, BTS and FTS envelope segments are dropped.</summary>
    Hl7,
    /// <summary>One message per element of a JSON array: the document itself, or the array at <see cref="BatchSettings.Path"/>.</summary>
    JsonArray,
    /// <summary>One message per record, read with the channel's delimited settings; a header row is repeated in every message.</summary>
    Delimited,
    /// <summary>One message per transaction set (ST to SE), each inside a copy of its ISA and GS envelope.</summary>
    X12,
    /// <summary>A script gets the payload as <c>message</c> and returns an array of strings.</summary>
    Script,
}

/// <summary>Each part is stored and processed as a message of its own, in order, with the same <c>batchId</c> in its
/// metadata and sourceMap, its position in <c>batchIndex</c> (from 0) and the number of parts in <c>batchSize</c>.</summary>
public sealed record BatchSettings
{
    public required BatchSplit Split { get; init; }

    /// <summary>For <c>jsonArray</c>: dotted path to the array, e.g. <c>entries</c> or <c>bundle.items</c>. Empty splits the document itself.</summary>
    public string? Path { get; init; }

    /// <summary>For <c>script</c>: JavaScript that returns the parts.</summary>
    public string? Code { get; init; }
}

public enum ResponseMode
{
    /// <summary>Acknowledge as soon as the message is stored, before filters and destinations run.</summary>
    OnReceive,
    /// <summary>Acknowledge after every destination has been sent or queued; AE if any destination failed.</summary>
    AfterProcessing,
    /// <summary>Send nothing back.</summary>
    None,
}

public sealed record MllpSource : SourceDefinition
{
    /// <summary>The address to listen on; in client mode, the host to connect to.</summary>
    public string Host { get; init; } = "0.0.0.0";
    public required int Port { get; init; }
    public string Encoding { get; init; } = "utf-8";
    public int MaxMessageBytes { get; init; } = 10 * 1024 * 1024;
    public int MaxConnections { get; init; } = 100;
    /// <summary>Close a connection that has been idle this long; 0 keeps it open.</summary>
    public int IdleTimeoutSeconds { get; init; } = 0;

    /// <summary>How messages are delimited on the connection; MLLP unless the sender uses something else.</summary>
    public TcpFraming Framing { get; init; } = TcpFraming.Mllp;
    /// <summary>For <c>custom</c> framing: hex bytes before and after each message, such as <c>02</c> and <c>03</c>.
    /// The start may be empty for protocols that only mark the end, such as <c>0A</c> for one message per line.</summary>
    public string? StartBytes { get; init; }
    public string? EndBytes { get; init; }
    /// <summary>For <c>raw</c> framing: a message ends when the sender closes the connection or pauses this long.</summary>
    public int RawPauseMilliseconds { get; init; } = 1000;

    /// <summary><c>server</c> listens on <see cref="Host"/>:<see cref="Port"/>; <c>client</c> connects out to it and
    /// reads the messages the remote side sends, reconnecting after <see cref="ReconnectSeconds"/>.</summary>
    public TcpMode Mode { get; init; } = TcpMode.Server;
    public int ReconnectSeconds { get; init; } = 10;

    public TcpTls? Tls { get; init; }
}

public enum TcpFraming
{
    /// <summary>&lt;VT&gt; message &lt;FS&gt;&lt;CR&gt;.</summary>
    Mllp,
    /// <summary>The bytes in <c>startBytes</c> and <c>endBytes</c>.</summary>
    Custom,
    /// <summary>No frame: everything until the peer closes the connection or pauses.</summary>
    Raw,
}

public enum TcpMode { Server, Client }

/// <summary>
/// TLS on a TCP connection. A listener presents <see cref="CertificatePath"/> and, with
/// <see cref="RequireClientCertificate"/>, accepts only clients whose certificate is trusted or pinned in
/// <see cref="TrustedFingerprints"/>. A sender (or a client-mode source) checks the server against the operating
/// system's trust store or the pinned fingerprints, and presents <see cref="CertificatePath"/> when the server asks
/// for a client certificate.
/// </summary>
public sealed record TcpTls
{
    /// <summary>A PKCS#12 (.pfx) file with the private key.</summary>
    public string? CertificatePath { get; init; }
    /// <summary>Usually <c>${env:NAME}</c>.</summary>
    public string? CertificatePassword { get; init; }
    public bool RequireClientCertificate { get; init; }
    /// <summary>SHA-256 hashes of peer certificates to accept even when they do not chain to a trusted root.</summary>
    public IReadOnlyList<string> TrustedFingerprints { get; init; } = [];
    /// <summary>The name the server certificate must carry; the host by default.</summary>
    public string? ServerName { get; init; }
    /// <summary>Accept any server certificate. Test systems only.</summary>
    public bool TrustAnyCertificate { get; init; }
}

/// <summary>A source that accepts HTTP requests: the HTTP and SOAP listeners. The checks are optional; every one that
/// is set must pass. Basic credentials and bearer tokens both travel in the Authorization header, so a source takes
/// one or the other.</summary>
public abstract record WebSource : SourceDefinition
{
    /// <summary>Served under <c>/in/{path}</c> on the server's own port. For an HTTP source with a port of its own
    /// this is the context path on that port instead, and may be empty for the root.</summary>
    public string Path { get; init; } = "";
    /// <summary>When set, callers must send it in the X-Api-Key header. May reference an environment variable as ${env:NAME}.</summary>
    public string? ApiKey { get; init; }
    /// <summary>With <see cref="Password"/> or <see cref="PasswordHash"/>: callers must authenticate with HTTP Basic.</summary>
    public string? Username { get; init; }
    /// <summary>May reference an environment variable as ${env:NAME}.</summary>
    public string? Password { get; init; }
    /// <summary>A PBKDF2 hash as <c>hash-password</c> prints it, so the password itself need not be written down anywhere.</summary>
    public string? PasswordHash { get; init; }
    /// <summary>Callers must send <c>Authorization: Bearer</c> with one of these tokens. Each may be ${env:NAME}.</summary>
    public IReadOnlyList<string> BearerTokens { get; init; } = [];

    // written out because a list compares by reference, and a definition read back from its file must equal the original
    public virtual bool Equals(WebSource? other) =>
        other is not null && base.Equals(other) && Path == other.Path && ApiKey == other.ApiKey && Username == other.Username
        && Password == other.Password && PasswordHash == other.PasswordHash && BearerTokens.SequenceEqual(other.BearerTokens);

    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Path, ApiKey, Username, Password, PasswordHash, BearerTokens.Count);
}

public sealed record HttpSource : WebSource
{
    /// <summary>Template, e.g. <c>${responseContentType}</c>; rendered against the processed message.</summary>
    public string ResponseContentType { get; init; } = "text/plain";
    /// <summary>Template for the status code, e.g. <c>${httpStatus}</c> set by a postprocessor. Empty, or a value that is
    /// not a status code, answers 200 (202 when there is no response).</summary>
    public string? ResponseStatusCode { get; init; }
    /// <summary>Extra response headers; values are templates.</summary>
    public IReadOnlyDictionary<string, string> ResponseHeaders { get; init; } = new Dictionary<string, string>();

    /// <summary>Listen on this port with a listener of the channel's own, started and stopped with the channel, instead
    /// of under /in/ on the server's port. Senders that cannot change their URL keep the address they had.</summary>
    public int? Port { get; init; }
    /// <summary>The address the channel's own listener binds to.</summary>
    public string Host { get; init; } = "0.0.0.0";
    /// <summary>HTTPS on the channel's own listener.</summary>
    public ListenerTls? Tls { get; init; }
}

/// <summary>The certificate an HTTPS listener presents: a PKCS#12 (.pfx) file, or a PEM certificate with its key in
/// <see cref="KeyPath"/>. Every value may be ${env:NAME}.</summary>
public sealed record ListenerTls
{
    public required string CertificatePath { get; init; }
    /// <summary>The PEM private key. Set it for a PEM certificate; leave it empty for a .pfx file.</summary>
    public string? KeyPath { get; init; }
    /// <summary>The .pfx password, or the password of an encrypted PEM key.</summary>
    public string? CertificatePassword { get; init; }
}

/// <summary>
/// Accepts SOAP 1.1 and 1.2 envelopes and answers in the caller's version: the channel's response inside
/// <c>&lt;{operation}Response&gt;&lt;return&gt;</c>, or a SOAP Fault when the message failed.
/// </summary>
public sealed record SoapSource : WebSource
{
    /// <summary>Local name of the element in the body whose content becomes the message: its text, or the XML inside it
    /// when it has child elements. Empty takes the first element in the body, as XML.</summary>
    public string? MessageElement { get; init; }
    /// <summary>Operation named in the WSDL.</summary>
    public string Operation { get; init; } = "acceptMessage";
    /// <summary>Target namespace of the WSDL.</summary>
    public string Namespace { get; init; } = "urn:switchboard:ws";
    /// <summary>Serve a WSDL describing the operation at <c>/in/{path}?wsdl</c>.</summary>
    public bool Wsdl { get; init; } = true;
    /// <summary>Answer with a SOAP Fault when the message errored, with the channel response in the fault detail.
    /// When false the response is returned normally, as an HTTP source would.</summary>
    public bool FaultOnError { get; init; } = true;
    /// <summary>Put the response into the body as XML instead of as text in <c>&lt;return&gt;</c>. A response that is
    /// not well-formed XML is still sent as text.</summary>
    public bool ResponseXml { get; init; }
}

public sealed record FileSource : SourceDefinition
{
    public required string Directory { get; init; }
    public string Pattern { get; init; } = "*.hl7";
    public int PollSeconds { get; init; } = 5;
    /// <summary>Files modified more recently than this are still being written and are skipped.</summary>
    public int MinAgeSeconds { get; init; } = 2;
    /// <summary>Where read files go; null deletes them.</summary>
    public string? MoveTo { get; init; }
    public string? ErrorDirectory { get; init; }
    /// <summary>Split a file holding several HL7 messages (batch, FHS/BHS or back-to-back MSH) into one message each.
    /// Ignored when the source has a <see cref="SourceDefinition.Batch"/> setting, which then does the splitting.</summary>
    public bool SplitBatch { get; init; } = true;
    public string Encoding { get; init; } = "utf-8";
}

/// <summary>Receives messages routed from other channels (channel destinations or <c>router.routeMessage</c>).</summary>
public sealed record ChannelSource : SourceDefinition;

/// <summary>Polls a script; each string it returns (or each element of a returned array) becomes a message.</summary>
public sealed record ScriptSource : SourceDefinition
{
    public required string Code { get; init; }
    public int PollSeconds { get; init; } = 10;
}

/// <summary><c>mySql</c> also serves MariaDB.</summary>
public enum DatabaseDriver { SqlServer, Postgres, Sqlite, MySql }

/// <summary>Polls a query. Each row becomes a message: the value of <see cref="MessageColumn"/>, or the whole row as a
/// JSON object. After a row has been accepted, <see cref="AfterRead"/> runs with the row's columns as <c>@name</c>
/// parameters, typically to mark the row as processed.</summary>
public sealed record DatabaseSource : SourceDefinition
{
    public required DatabaseDriver Driver { get; init; }
    /// <summary>May reference environment variables as ${env:NAME}, so passwords stay out of the file.</summary>
    public required string ConnectionString { get; init; }
    public required string Query { get; init; }
    public string? MessageColumn { get; init; }
    public string? AfterRead { get; init; }
    public int PollSeconds { get; init; } = 10;
    /// <summary>Rows taken per poll; the rest wait for the next one.</summary>
    public int MaxRows { get; init; } = 100;
}

/// <summary>SSH file transfer. The server's key is checked against <see cref="HostKeyFingerprint"/>
/// (SHA256, as <c>ssh-keygen -l</c> prints it); without one the connection is refused and the error names the key it saw.</summary>
public sealed record SftpConnection
{
    public required string Host { get; init; }
    public int Port { get; init; } = 22;
    public required string Username { get; init; }
    public string? Password { get; init; }
    public string? PrivateKeyPath { get; init; }
    public string? PrivateKeyPassphrase { get; init; }
    public string? HostKeyFingerprint { get; init; }
    /// <summary>Skip host key checking. Only for test servers.</summary>
    public bool TrustAnyHostKey { get; init; }
}

public sealed record SftpSource : SourceDefinition
{
    public required SftpConnection Connection { get; init; }
    public required string Directory { get; init; }
    public string Pattern { get; init; } = "*.hl7";
    public int PollSeconds { get; init; } = 10;
    public int MinAgeSeconds { get; init; } = 2;
    /// <summary>Remote directory read files are moved to; null deletes them.</summary>
    public string? MoveTo { get; init; }
    /// <summary>As for the file reader; ignored when <see cref="SourceDefinition.Batch"/> is set.</summary>
    public bool SplitBatch { get; init; } = true;
    public string Encoding { get; init; } = "utf-8";
}

public enum FtpSecurity
{
    /// <summary>Plain FTP: the password and the data travel unencrypted.</summary>
    None,
    /// <summary>FTPS with AUTH TLS on the normal port (usually 21).</summary>
    Explicit,
    /// <summary>FTPS with TLS from the first byte (usually port 990).</summary>
    Implicit,
}

/// <summary>FTP or FTPS. With TLS the server certificate must pass the operating system's checks, or match
/// <see cref="CertificateFingerprint"/> (the SHA-256 hash of a self-signed certificate).</summary>
public sealed record FtpConnection
{
    public required string Host { get; init; }
    /// <summary>0 uses 21, or 990 for implicit TLS.</summary>
    public int Port { get; init; }
    public string Username { get; init; } = "anonymous";
    public string? Password { get; init; }
    public FtpSecurity Security { get; init; } = FtpSecurity.None;
    /// <summary>Passive mode (EPSV, then PASV): the client opens the data connection, which works through NAT and most firewalls.</summary>
    public bool Passive { get; init; } = true;
    /// <summary>SHA-256 of the server certificate as hex, with or without colons.</summary>
    public string? CertificateFingerprint { get; init; }
    /// <summary>Accept any server certificate. Only for test servers.</summary>
    public bool TrustAnyCertificate { get; init; }
}

public sealed record FtpSource : SourceDefinition
{
    public required FtpConnection Connection { get; init; }
    public required string Directory { get; init; }
    public string Pattern { get; init; } = "*.hl7";
    public int PollSeconds { get; init; } = 10;
    public int MinAgeSeconds { get; init; } = 2;
    /// <summary>Remote directory read files are moved to; null deletes them.</summary>
    public string? MoveTo { get; init; }
    public bool SplitBatch { get; init; } = true;
    public string Encoding { get; init; } = "utf-8";
}

/// <summary>Amazon S3 or an S3-compatible store such as MinIO. Credentials left empty are read from the
/// AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY and AWS_SESSION_TOKEN environment variables.</summary>
public sealed record S3Connection
{
    public required string Bucket { get; init; }
    /// <summary>Null reads AWS_REGION, then AWS_DEFAULT_REGION, then uses us-east-1.</summary>
    public string? Region { get; init; }
    /// <summary>Base URL of an S3-compatible service, e.g. <c>https://minio.example.org:9000</c>. Null uses AWS.</summary>
    public string? Endpoint { get; init; }
    /// <summary>Address the bucket as <c>endpoint/bucket/key</c> instead of <c>bucket.endpoint/key</c>; most MinIO setups need it.</summary>
    public bool PathStyle { get; init; }
    public string? AccessKeyId { get; init; }
    public string? SecretAccessKey { get; init; }
    public string? SessionToken { get; init; }
}

/// <summary>Polls the objects directly under <see cref="Prefix"/> (as if it were a folder; deeper keys are ignored),
/// oldest first. An object is moved or deleted only after every message in it has been accepted.</summary>
public sealed record S3Source : SourceDefinition
{
    public required S3Connection Connection { get; init; }
    /// <summary>Key prefix read like a folder, e.g. <c>inbound/</c>. Empty reads the top of the bucket.</summary>
    public string Prefix { get; init; } = "";
    public string Pattern { get; init; } = "*.hl7";
    public int PollSeconds { get; init; } = 10;
    /// <summary>S3 objects appear whole, so no age is needed; set it when the writer replaces objects in quick succession.</summary>
    public int MinAgeSeconds { get; init; }
    /// <summary>Prefix read objects are copied to before they are deleted; null only deletes them.</summary>
    public string? MoveTo { get; init; }
    public bool SplitBatch { get; init; } = true;
    public string Encoding { get; init; } = "utf-8";
}

/// <summary>A DICOM C-STORE SCP. Each stored object becomes one message (data type <c>dicom</c>): its metadata as JSON,
/// with the object kept as an attachment. C-ECHO is answered too. The storing peer gets Success once the message is
/// stored (<c>onReceive</c>) or processed, and Processing Failure when the message errored.</summary>
public sealed record DicomSource : SourceDefinition
{
    public string Host { get; init; } = "0.0.0.0";
    public required int Port { get; init; }
    /// <summary>The AE title peers must call. Empty accepts any called AE title.</summary>
    public string AeTitle { get; init; } = "SWITCHBOARD";
    /// <summary>Calling AE titles allowed to associate; empty allows any.</summary>
    public IReadOnlyList<string> AllowedCallingAeTitles { get; init; } = [];
    /// <summary>Storage SOP class UIDs to accept; empty accepts every storage class.</summary>
    public IReadOnlyList<string> SopClasses { get; init; } = [];
    /// <summary>Objects larger than this are refused with Out of Resources.</summary>
    public int MaxObjectMegabytes { get; init; } = 256;
    public int MaxAssociations { get; init; } = 50;
}

// ---------- destinations

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(MllpDestination), "mllp")]
[JsonDerivedType(typeof(HttpDestination), "http")]
[JsonDerivedType(typeof(SoapDestination), "soap")]
[JsonDerivedType(typeof(FileDestination), "file")]
[JsonDerivedType(typeof(ChannelDestination), "channel")]
[JsonDerivedType(typeof(ScriptDestination), "script")]
[JsonDerivedType(typeof(DatabaseDestination), "database")]
[JsonDerivedType(typeof(SftpDestination), "sftp")]
[JsonDerivedType(typeof(FtpDestination), "ftp")]
[JsonDerivedType(typeof(S3Destination), "s3")]
[JsonDerivedType(typeof(SmtpDestination), "smtp")]
[JsonDerivedType(typeof(DicomDestination), "dicom")]
[JsonDerivedType(typeof(DocumentDestination), "document")]
public abstract record DestinationDefinition
{
    public required string Name { get; init; }
    public bool Enabled { get; init; } = true;
    public FilterDefinition? Filter { get; init; }
    public IReadOnlyList<TransformStep> Transformer { get; init; } = [];
    /// <summary>Data type the destination emits; defaults to the channel's.</summary>
    public DataType? OutboundDataType { get; init; }
    public QueueSettings Queue { get; init; } = new();
    public int TimeoutSeconds { get; init; } = 30;

    /// <summary>Steps run on the receiver's response after a successful send. The response is the message
    /// (<c>msg</c>); steps can copy values into maps, rewrite it, or throw to mark the send as failed.</summary>
    public IReadOnlyList<TransformStep> ResponseTransformer { get; init; } = [];

    /// <summary>Waits while the destination before it is queued: this one then goes into its own queue and runs once
    /// that one has been delivered or has given up, so its filter and transformer can read the earlier response from
    /// <c>responseMap</c>. When the earlier destination is sent or fails at once, this one runs straight after it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WaitForPrevious { get; init; }

    /// <summary>Put extracted attachments back into the message before sending it; null means true. False sends the
    /// message without them (the tokens are removed).</summary>
    public bool? Reattach { get; init; }
}

public sealed record MllpDestination : DestinationDefinition
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    public string Encoding { get; init; } = "utf-8";
    /// <summary>Wait for an ACK and treat AE/AR as failures.</summary>
    public bool RequireAck { get; init; } = true;
    public bool KeepConnectionOpen { get; init; } = true;

    /// <summary>With <see cref="RequireAck"/>: the ACK's MSA-2 must equal the message's control id (MSH-10), so a
    /// late ACK for an earlier message is never taken for this one.</summary>
    public bool ValidateControlId { get; init; }

    /// <summary>With <see cref="RequireAck"/>: the MSA-1 codes that count as delivered; null means <c>AA</c> and <c>CA</c>.
    /// Any other code fails the send: <c>AR</c>, <c>CR</c> and a positive code left off the list for good (a retry would get
    /// the same answer), <c>AE</c> and <c>CE</c> to be retried.</summary>
    public IReadOnlyList<string>? SuccessCodes { get; init; }

    /// <summary>See <see cref="MllpSource.Framing"/>. With <c>raw</c>, a response ends when the receiver closes the
    /// connection or pauses for <see cref="RawPauseMilliseconds"/>.</summary>
    public TcpFraming Framing { get; init; } = TcpFraming.Mllp;
    public string? StartBytes { get; init; }
    public string? EndBytes { get; init; }
    public int RawPauseMilliseconds { get; init; } = 1000;

    public TcpTls? Tls { get; init; }
}

public sealed record HttpDestination : DestinationDefinition
{
    /// <summary>May contain ${...} placeholders, e.g. <c>https://emr/api/patients/${PID-3.1}</c>.</summary>
    public required string Url { get; init; }
    public string Method { get; init; } = "POST";
    public string ContentType { get; init; } = "application/hl7-v2";
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    /// <summary>Added to the URL's query string after the ones already in it; values are rendered, then escaped.</summary>
    public IReadOnlyDictionary<string, string> QueryParameters { get; init; } = new Dictionary<string, string>();

    /// <summary>Basic sends the credentials with every request; digest answers the server's challenge.</summary>
    public HttpAuthentication Authentication { get; init; } = HttpAuthentication.None;
    public string? Username { get; init; }
    /// <summary>Usually <c>${env:NAME}</c>.</summary>
    public string? Password { get; init; }

    /// <summary>An HTTP proxy for this destination only, such as <c>http://proxy.north.example:3128</c>; otherwise the
    /// process-wide proxy settings (HTTPS_PROXY) apply.</summary>
    public string? Proxy { get; init; }
    public string? ProxyUsername { get; init; }
    public string? ProxyPassword { get; init; }

    /// <summary>The outbound message is base64 and is sent decoded, as bytes: a PDF or an image taken from the message.</summary>
    public bool Binary { get; init; }
}

public enum HttpAuthentication { None, Basic, Digest }

public enum SoapVersion { Soap11, Soap12 }

public enum SoapAuthentication
{
    None,
    /// <summary>HTTP Basic authentication.</summary>
    Basic,
    /// <summary>A WS-Security UsernameToken header with the password as text.</summary>
    UsernameToken,
}

/// <summary>
/// Calls a SOAP web service. <see cref="Body"/> is rendered with <c>${message}</c> (the outbound message, XML-escaped),
/// <c>${messageXml}</c> (inserted as it is) and the usual placeholders, whose values are XML-escaped. A SOAP Fault in the
/// response fails the send with the fault string.
/// </summary>
public sealed record SoapDestination : DestinationDefinition
{
    /// <summary>The service endpoint; may contain ${...} placeholders.</summary>
    public required string Url { get; init; }
    public SoapVersion Version { get; init; } = SoapVersion.Soap11;
    /// <summary>Sent as the SOAPAction header (1.1) or the action parameter of the content type (1.2). Template.</summary>
    public string? SoapAction { get; init; }
    /// <summary>Content of the SOAP body, or a whole envelope, which is then sent as it is apart from the security header.</summary>
    public required string Body { get; init; }
    /// <summary>XML placed in the SOAP header; template.</summary>
    public string? Header { get; init; }
    public SoapAuthentication Authentication { get; init; } = SoapAuthentication.None;
    public string? Username { get; init; }
    /// <summary>May reference an environment variable as ${env:NAME}.</summary>
    public string? Password { get; init; }
    /// <summary>Extra HTTP headers; values are templates.</summary>
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    /// <summary>Local name of the response element whose content is stored as the response; empty stores the whole envelope.</summary>
    public string? ResponseElement { get; init; }
    /// <summary>SHA-256 of the server certificate as hex, for a self-signed certificate.</summary>
    public string? CertificateFingerprint { get; init; }
    /// <summary>Accept any server certificate. Only for test servers.</summary>
    public bool TrustAnyCertificate { get; init; }
    /// <summary>PKCS#12 file (.pfx or .p12) with a client certificate and its key, for services that require mutual TLS.</summary>
    public string? ClientCertificatePath { get; init; }
    public string? ClientCertificatePassword { get; init; }
}

public sealed record FileDestination : DestinationDefinition
{
    public required string Directory { get; init; }
    /// <summary>File name template, e.g. <c>${MSH-10}.hl7</c> or <c>${date:yyyyMMdd}/${messageId}.json</c>.</summary>
    public string FileName { get; init; } = "${messageId}.hl7";
    public bool Append { get; init; }
    public string Encoding { get; init; } = "utf-8";
}

public sealed record ChannelDestination : DestinationDefinition
{
    public required string ChannelId { get; init; }
}

/// <summary>Runs JavaScript as the destination. Its return value is stored as the response; throwing fails the send.</summary>
public sealed record ScriptDestination : DestinationDefinition
{
    public required string Code { get; init; }
}

public sealed record DatabaseDestination : DestinationDefinition
{
    public required DatabaseDriver Driver { get; init; }
    public required string ConnectionString { get; init; }
    /// <summary>A parameterised statement, e.g. <c>INSERT INTO results (mrn, code, value) VALUES (@mrn, @code, @value)</c>.</summary>
    public required string Statement { get; init; }
    /// <summary>Parameter name (without @) to a template such as <c>${PID-3.1}</c>. Values are always sent as
    /// parameters, never spliced into the SQL.</summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
}

public sealed record SftpDestination : DestinationDefinition
{
    public required SftpConnection Connection { get; init; }
    public required string Directory { get; init; }
    public string FileName { get; init; } = "${messageId}.hl7";
    public string Encoding { get; init; } = "utf-8";
}

/// <summary>Uploads each message as a file under a temporary name, then renames it, like the SFTP writer.</summary>
public sealed record FtpDestination : DestinationDefinition
{
    public required FtpConnection Connection { get; init; }
    public required string Directory { get; init; }
    public string FileName { get; init; } = "${messageId}.hl7";
    public string Encoding { get; init; } = "utf-8";
}

/// <summary>Writes each message as one object. A PUT is atomic in S3, so no temporary key is used.</summary>
public sealed record S3Destination : DestinationDefinition
{
    public required S3Connection Connection { get; init; }
    public string Prefix { get; init; } = "";
    /// <summary>Key template below the prefix; '/' makes sub-prefixes.</summary>
    public string FileName { get; init; } = "${messageId}.hl7";
    public string ContentType { get; init; } = "text/plain";
    public string Encoding { get; init; } = "utf-8";
}

public enum SmtpSecurity { Auto, StartTls, SslOnConnect, None }

/// <summary>Sends the message, or a text built from it, by e-mail.</summary>
public sealed record SmtpDestination : DestinationDefinition
{
    public required string Host { get; init; }
    public int Port { get; init; } = 587;
    public SmtpSecurity Security { get; init; } = SmtpSecurity.Auto;
    public string? Username { get; init; }
    public string? Password { get; init; }
    public required string From { get; init; }
    /// <summary>Comma-separated addresses; templates allowed.</summary>
    public required string To { get; init; }
    public string? Cc { get; init; }
    public string Subject { get; init; } = "Message ${messageId} from ${channelName}";
    /// <summary>Body template; null sends the message itself.</summary>
    public string? Body { get; init; }
    /// <summary>Also attach the message as a file.</summary>
    public bool AttachMessage { get; init; }
    public string AttachmentName { get; init; } = "message-${messageId}.txt";
}

/// <summary>A DICOM C-STORE SCU. It sends the DICOM object the message carries (the <c>object</c> field of a dicom
/// message, put back from the attachment store) exactly as it was received; edits to the metadata are not written into it.</summary>
public sealed record DicomDestination : DestinationDefinition
{
    public required string Host { get; init; }
    public required int Port { get; init; }
    /// <summary>The AE title of the receiving SCP.</summary>
    public required string CalledAeTitle { get; init; }
    /// <summary>The AE title Switchboard calls with.</summary>
    public string CallingAeTitle { get; init; } = "SWITCHBOARD";
}

public enum DocumentFormat { Pdf, Html, Text }

public enum PageSize { A4, Letter }

/// <summary>Writes each message as a document: a PDF, an HTML page or plain text. The content is
/// <see cref="Template"/> rendered against the message, or else the outbound message itself.</summary>
public sealed record DocumentDestination : DestinationDefinition
{
    public required string Directory { get; init; }
    /// <summary>File name template; subfolders are created.</summary>
    public string FileName { get; init; } = "${messageId}.pdf";
    public DocumentFormat Format { get; init; } = DocumentFormat.Pdf;
    /// <summary>Text with ${...} placeholders, where <c>${message}</c> is the outbound message. Null writes the message itself.</summary>
    public string? Template { get; init; }
    /// <summary>The template is HTML. HTML output keeps it, with placeholder values escaped; PDF and text output turn it
    /// into text (block elements become line breaks, tags are dropped), so layout and styling are not kept.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HtmlTemplate { get; init; }
    /// <summary>Heading at the top of the document, also the PDF and HTML title; template.</summary>
    public string? Title { get; init; }
    public PageSize PageSize { get; init; } = PageSize.A4;
    /// <summary>Font size of the PDF text in points.</summary>
    public int FontSize { get; init; } = 10;
    /// <summary>Courier keeps the columns of HL7 and fixed-width text aligned; false uses Helvetica.</summary>
    public bool Monospaced { get; init; } = true;
}

public sealed record QueueSettings
{
    public QueueMode Mode { get; init; } = QueueMode.OnFailure;
    public int RetryIntervalSeconds { get; init; } = 10;
    /// <summary>0 retries forever, which is the right default for clinical data: a message is never silently dropped.</summary>
    public int MaxRetries { get; init; } = 0;

    /// <summary>A message that failed and waits for its retry lets the messages behind it go first, instead of holding
    /// the queue. Delivery order is then no longer guaranteed, so leave it off for ADT and orders.</summary>
    public bool Rotate { get; init; }
}

public enum QueueMode
{
    /// <summary>Send inline; a failure marks the destination as errored.</summary>
    Never,
    /// <summary>Send inline; on a transient failure queue the message and retry in order.</summary>
    OnFailure,
    /// <summary>Always queue; a background worker sends. The source is answered without waiting.</summary>
    Always,
}

// ---------- filters

public sealed record FilterDefinition
{
    public FilterMode Mode { get; init; } = FilterMode.All;
    public IReadOnlyList<FilterRule> Rules { get; init; } = [];
}

public enum FilterMode { All, Any }

/// <summary>One condition. <c>field</c> is an HL7 path (or a dotted JSON path, or a ${...} template);
/// <c>script</c> is JavaScript returning a boolean.</summary>
/// <remarks>With <c>op: forEach</c>, <c>field</c> is a repeating path with the index name where the repeat is
/// (<c>OBX[i]</c>, <c>PID-3[i]</c>, <c>PID-5.i</c>, <c>results[i]</c>, <c>/order/item[i]</c>), and <see cref="Rules"/> are
/// checked once per repeat with the index bound in their paths, templates and scripts.</remarks>
public sealed record FilterRule
{
    public string? Name { get; init; }
    public string? Field { get; init; }
    public FilterOperator Op { get; init; } = FilterOperator.Equals;
    public string? Value { get; init; }
    public IReadOnlyList<string>? Values { get; init; }
    public string? Script { get; init; }
    public bool Negate { get; init; }

    /// <summary>For <c>forEach</c>: the index name the inner rules use; <c>i</c> when empty. A nested iterator needs a
    /// name of its own.</summary>
    public string? Index { get; init; }

    /// <summary>For <c>forEach</c>: <c>any</c> (the default) passes when one repeat passes, <c>all</c> when every repeat
    /// does. With no repeats at all, <c>all</c> passes and <c>any</c> fails.</summary>
    public FilterMode? Match { get; init; }

    /// <summary>For <c>forEach</c>: how the inner rules of one repeat combine; <c>all</c> when empty.</summary>
    public FilterMode? Mode { get; init; }

    /// <summary>For <c>forEach</c>: the rules checked in each repeat.</summary>
    public IReadOnlyList<FilterRule>? Rules { get; init; }
}

public enum FilterOperator { Equals, NotEquals, In, NotIn, Contains, StartsWith, Matches, Exists, NotExists, Script, ForEach }

// ---------- transformer steps

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type", UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FailSerialization)]
[JsonDerivedType(typeof(SetStep), "set")]
[JsonDerivedType(typeof(CopyStep), "copy")]
[JsonDerivedType(typeof(MapStep), "map")]
[JsonDerivedType(typeof(ReplaceStep), "replace")]
[JsonDerivedType(typeof(RemoveSegmentStep), "removeSegment")]
[JsonDerivedType(typeof(ToMapStep), "toMap")]
[JsonDerivedType(typeof(ScriptStep), "script")]
[JsonDerivedType(typeof(DestinationSetStep), "destinationSet")]
[JsonDerivedType(typeof(ForEachStep), "forEach")]
public abstract record TransformStep
{
    public string? Name { get; init; }
    public bool Enabled { get; init; } = true;
}

/// <summary>Sets a field to a value; the value may contain ${...} placeholders.</summary>
public sealed record SetStep : TransformStep
{
    public required string Field { get; init; }
    public string Value { get; init; } = "";
}

public sealed record CopyStep : TransformStep
{
    public required string From { get; init; }
    public required string To { get; init; }
}

/// <summary>Translates a code through an inline table or a lookup file in <c>lookups/&lt;name&gt;.csv</c>.</summary>
public sealed record MapStep : TransformStep
{
    public required string Field { get; init; }
    public string? Target { get; init; }
    public IReadOnlyDictionary<string, string>? Table { get; init; }
    public string? Lookup { get; init; }
    /// <summary>Value for codes not in the table; null leaves the field unchanged.</summary>
    public string? Default { get; init; }
}

public sealed record ReplaceStep : TransformStep
{
    public required string Field { get; init; }
    public required string Pattern { get; init; }
    public string Replacement { get; init; } = "";
}

public sealed record RemoveSegmentStep : TransformStep
{
    public required string Segment { get; init; }
}

/// <summary>Copies a field into channelMap (or responseMap) so later steps, destinations and file names can use it.</summary>
public sealed record ToMapStep : TransformStep
{
    public required string Key { get; init; }
    public required string Field { get; init; }
    public string Map { get; init; } = "channel";
}

public sealed record ScriptStep : TransformStep
{
    public required string Code { get; init; }
}

public enum DestinationSetAction
{
    /// <summary>Take the listed destinations out.</summary>
    Remove,
    /// <summary>Keep only the listed destinations.</summary>
    RemoveAllExcept,
    /// <summary>Send the message nowhere; it is stored with every destination filtered.</summary>
    RemoveAll,
}

/// <summary>Narrows the destinations this message goes to, when <see cref="Filter"/> accepts it (or always, without
/// one). Only for the source transformer: it routes one feed to some of its destinations without a filter on each.</summary>
public sealed record DestinationSetStep : TransformStep
{
    public DestinationSetAction Action { get; init; } = DestinationSetAction.Remove;
    public IReadOnlyList<string> Destinations { get; init; } = [];
    public FilterDefinition? Filter { get; init; }
}

/// <summary>Runs <see cref="Steps"/> once for each repeat of <see cref="Field"/>, a path with the index name where the
/// repeat is (<c>OBX[i]</c>, <c>PID-3[i]</c>, <c>PID-5.i</c>, <c>results[i]</c>, <c>/order/item[i]</c>). The inner steps
/// use the index in their paths (<c>OBX[i]-5</c>), in templates (<c>${i}</c>) and, in scripts, as a variable. The repeats
/// are counted once, before the first inner step runs.</summary>
public sealed record ForEachStep : TransformStep
{
    public required string Field { get; init; }

    /// <summary>The index name; <c>i</c> when empty. A nested iterator needs a name of its own.</summary>
    public string? Index { get; init; }

    public IReadOnlyList<TransformStep> Steps { get; init; } = [];
}

public static class ChannelJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    public static ChannelDefinition Deserialize(string json) =>
        JsonSerializer.Deserialize<ChannelDefinition>(json, Options) ?? throw new JsonException("Channel file is empty.");

    public static string Serialize(ChannelDefinition channel) => JsonSerializer.Serialize(channel, Options);
}
