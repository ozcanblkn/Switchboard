using System.Text.Json;
using System.Text.RegularExpressions;
using Switchboard.Hl7;
using Switchboard.Scripting;

namespace Switchboard.Channels;

/// <summary>A channel file that could not be loaded, shown in the UI instead of silently ignored.</summary>
public sealed record ChannelLoadError(string File, string Error);

/// <summary>
/// Configuration lives in plain files so it can be reviewed and versioned like code:
/// <c>channels/*.json</c>, <c>templates/*.js</c> (code templates), <c>lookups/*.csv</c>, <c>configuration.json</c> (the
/// configuration map) and <c>global/*.js</c> (global scripts).
/// </summary>
public sealed class ChannelRepository(string root)
{
    public string Root { get; } = Path.GetFullPath(root);
    public string ChannelsDirectory => Path.Combine(Root, "channels");
    public string TemplatesDirectory => Path.Combine(Root, "templates");
    public string LookupsDirectory => Path.Combine(Root, "lookups");
    public string AlertsFile => Path.Combine(Root, "alerts.json");
    public string ConfigurationFile => Path.Combine(Root, "configuration.json");
    public string GlobalScriptsDirectory => Path.Combine(Root, "global");

    /// <summary>The ports the server itself listens on; validation keeps channel listeners off them.</summary>
    public IReadOnlyCollection<int> ReservedPorts { get; init; } = [];

    public void EnsureCreated()
    {
        Directory.CreateDirectory(ChannelsDirectory);
        Directory.CreateDirectory(TemplatesDirectory);
        Directory.CreateDirectory(LookupsDirectory);
    }

    public (IReadOnlyList<ChannelDefinition> Channels, IReadOnlyList<ChannelLoadError> Errors) LoadChannels()
    {
        var channels = new List<ChannelDefinition>();
        var errors = new List<ChannelLoadError>();
        if (!Directory.Exists(ChannelsDirectory)) return (channels, errors);
        foreach (var file in Directory.EnumerateFiles(ChannelsDirectory, "*.json").Order(StringComparer.Ordinal))
        {
            try
            {
                var channel = ChannelJson.Deserialize(File.ReadAllText(file));
                if (!string.Equals(Path.GetFileNameWithoutExtension(file), channel.Id, StringComparison.Ordinal))
                    errors.Add(new ChannelLoadError(Path.GetFileName(file), $"File name must match the channel id '{channel.Id}'."));
                else
                    channels.Add(channel);
            }
            catch (Exception ex) when (ex is JsonException or IOException or NotSupportedException)
            {
                errors.Add(new ChannelLoadError(Path.GetFileName(file), ex.Message));
            }
        }
        return (channels, errors);
    }

    public ChannelDefinition? Load(string id)
    {
        var path = PathFor(id);
        return File.Exists(path) ? ChannelJson.Deserialize(File.ReadAllText(path)) : null;
    }

    public string? LoadText(string id) => File.Exists(PathFor(id)) ? File.ReadAllText(PathFor(id)) : null;

    public void Save(ChannelDefinition channel)
    {
        Directory.CreateDirectory(ChannelsDirectory);
        var path = PathFor(channel.Id);
        var temp = path + ".tmp";
        File.WriteAllText(temp, ChannelJson.Serialize(channel));
        File.Move(temp, path, overwrite: true);
    }

    public bool Delete(string id)
    {
        var path = PathFor(id);
        if (!File.Exists(path)) return false;
        File.Delete(path);
        return true;
    }

    public IReadOnlyDictionary<string, string> LoadTemplates() => ReadAll(TemplatesDirectory, "*.js");

    public IReadOnlyDictionary<string, string> LoadLookups() => ReadAll(LookupsDirectory, "*.csv");

    public void SaveTemplate(string name, string code) => WriteNamed(TemplatesDirectory, name, ".js", code);

    public void SaveLookup(string name, string csv) => WriteNamed(LookupsDirectory, name, ".csv", csv);

    public string? LoadAlertsText() => File.Exists(AlertsFile) ? File.ReadAllText(AlertsFile) : null;

    public void SaveAlerts(string json)
    {
        var temp = AlertsFile + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, AlertsFile, overwrite: true);
    }

    public string? LoadConfigurationText() => File.Exists(ConfigurationFile) ? File.ReadAllText(ConfigurationFile) : null;

    /// <summary>The configuration map; an absent file is an empty map.</summary>
    /// <exception cref="JsonException">The file is not a JSON object of key/value pairs.</exception>
    public IReadOnlyList<ConfigurationEntry> LoadConfiguration() =>
        LoadConfigurationText() is { } text ? ConfigurationMap.Parse(text) : [];

    public void SaveConfiguration(IEnumerable<ConfigurationEntry> entries)
    {
        Directory.CreateDirectory(Root);
        var temp = ConfigurationFile + ".tmp";
        File.WriteAllText(temp, ConfigurationMap.Serialize(entries));
        File.Move(temp, ConfigurationFile, overwrite: true);
    }

    /// <summary>deploy.js, undeploy.js, preprocessor.js and postprocessor.js from the global folder, by name.</summary>
    public IReadOnlyDictionary<string, string> LoadGlobalScripts() =>
        ReadAll(GlobalScriptsDirectory, "*.js").Where(kv => GlobalScriptSet.Names.Contains(kv.Key.ToLowerInvariant()))
            .ToDictionary(kv => kv.Key.ToLowerInvariant(), kv => kv.Value, StringComparer.Ordinal);

    /// <summary>Writes a global script; empty text deletes the file, which turns the script off.</summary>
    public void SaveGlobalScript(string name, string code)
    {
        if (!GlobalScriptSet.Names.Contains(name)) throw new ArgumentException($"'{name}' is not a global script: use {string.Join(", ", GlobalScriptSet.Names)}.", nameof(name));
        var path = Path.Combine(GlobalScriptsDirectory, name + ".js");
        if (string.IsNullOrWhiteSpace(code))
        {
            if (File.Exists(path)) File.Delete(path);
            return;
        }
        Directory.CreateDirectory(GlobalScriptsDirectory);
        File.WriteAllText(path, code);
    }

    private string PathFor(string id) => ChannelValidator.IsValidId(id)
        ? Path.Combine(ChannelsDirectory, id + ".json")
        : throw new ArgumentException($"'{id}' is not a valid channel id.", nameof(id));

    private static void WriteNamed(string dir, string name, string extension, string text)
    {
        if (!ChannelValidator.IsValidId(name)) throw new ArgumentException($"'{name}' is not a valid name: use lower-case letters, digits and dashes.", nameof(name));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, name + extension), text);
    }

    private static Dictionary<string, string> ReadAll(string dir, string pattern) =>
        Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, pattern).ToDictionary(f => Path.GetFileNameWithoutExtension(f), File.ReadAllText, StringComparer.OrdinalIgnoreCase)
            : [];
}

/// <summary>Checks a channel before it is saved or deployed, so mistakes surface in the editor and not at 3 a.m.</summary>
public static partial class ChannelValidator
{
    public static bool IsValidId(string id) => IdRegex().IsMatch(id);

    private static readonly string[] AckCodes = ["AA", "AE", "AR", "CA", "CE", "CR"];

    private static void CheckAck(AckSettings ack, ChannelDefinition c, List<string> errors)
    {
        if (c.DataType != DataType.Hl7v2) errors.Add("source.ack applies to hl7v2 channels only; other data types answer with the status or a destination's response.");
        if (c.Source.Response == ResponseMode.None) errors.Add("source.ack has no effect when source.response is none; remove it.");
        foreach (var (name, code, positive) in new[] { ("acceptCode", ack.AcceptCode, true), ("errorCode", ack.ErrorCode, false), ("rejectCode", ack.RejectCode, false) })
        {
            if (!AckCodes.Contains(code, StringComparer.Ordinal)) errors.Add($"source.ack.{name} '{code}' is not an HL7 acknowledgement code: use AA, AE, AR, CA, CE or CR.");
            else if (Hl7.AckCode.IsPositive(code) != positive) errors.Add($"source.ack.{name} '{code}' would tell the sender the opposite of what happened.");
        }
    }

    private static void CheckHl7Validation(Hl7Validation v, ChannelDefinition c, List<string> errors)
    {
        if (c.DataType != DataType.Hl7v2) errors.Add("hl7Validation applies to hl7v2 channels only.");
        if (c.Source.Response == ResponseMode.OnReceive)
            errors.Add("hl7Validation needs source.response afterProcessing or none: with onReceive the sender is acknowledged before the message is validated.");
        if (v.RejectWith is not (AckCode.Reject or AckCode.Error)) errors.Add($"hl7Validation.rejectWith '{v.RejectWith}': use AR or AE; source.ack maps them to enhanced-mode codes.");
        if (v.MaxFieldLength < 0) errors.Add("hl7Validation.maxFieldLength cannot be negative; 0 sets no limit.");
        foreach (var version in v.Versions.Where(x => !VersionRegex().IsMatch(x)))
            errors.Add($"hl7Validation.versions: '{version}' is not an HL7 version such as 2.3 or 2.5.1.");
        foreach (var (p, i) in v.Profiles.Select((p, i) => (p, i)))
        {
            var at = $"hl7Validation.profiles[{i}]";
            if (!Hl7Validator.IsMessageTypePattern(p.MessageType)) errors.Add($"{at}.messageType '{p.MessageType}': use a type such as ADT^A01, every event of a code such as ADT^*, or *.");
            if (p.Segments.Count == 0 && p.Fields.Count == 0) errors.Add($"{at}: list the segments or fields this message type must have.");
            foreach (var s in p.Segments.Where(s => !Hl7Validator.IsSegmentId(s))) errors.Add($"{at}.segments: '{s}' is not a segment id such as PV1 or ZPI.");
            foreach (var f in p.Fields.Where(f => !Hl7Path.IsPath(f) || !f.Contains('-', StringComparison.Ordinal))) errors.Add($"{at}.fields: '{f}' is not an HL7 field path such as PID-3.1.");
        }
    }

    [GeneratedRegex(@"^\d+(?:\.\d+){1,3}$")]
    private static partial Regex VersionRegex();

    /// <summary>A dependency on a channel that does not exist is allowed (it is ignored when ordering), so deleting a
    /// channel never takes the ones that named it down; a cycle is not, because there is no order to start it in.</summary>
    private static void CheckDependencies(ChannelDefinition c, IReadOnlyList<ChannelDefinition> rest, List<string> errors)
    {
        foreach (var (id, i) in c.DependsOn.Select((d, i) => (d, i)))
        {
            if (!IsValidId(id)) errors.Add($"dependsOn[{i}]: '{id}' is not a channel id.");
            else if (id == c.Id) errors.Add($"dependsOn[{i}]: a channel cannot depend on itself.");
        }
        if (c.DependsOn.Distinct(StringComparer.Ordinal).Count() != c.DependsOn.Count) errors.Add("dependsOn lists a channel more than once.");

        var byId = rest.GroupBy(o => o.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().DependsOn, StringComparer.Ordinal);
        byId[c.Id] = c.DependsOn;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var path = new Stack<string>();
        bool Reaches(string from)
        {
            if (!seen.Add(from)) return false;
            path.Push(from);
            foreach (var next in byId.GetValueOrDefault(from) ?? [])
                if (next == c.Id || Reaches(next)) return true;
            path.Pop();
            return false;
        }
        foreach (var dependency in c.DependsOn.Where(d => d != c.Id))
        {
            path.Clear();
            seen.Clear();
            if (Reaches(dependency))
            {
                errors.Add($"dependsOn: a cycle {string.Join(" → ", new[] { c.Id }.Concat(path.Reverse()).Append(c.Id))}; channels cannot depend on each other in a circle.");
                break;
            }
        }
    }

    /// <param name="reservedPorts">Ports the server itself listens on, which no channel may take.</param>
    public static IReadOnlyList<string> Validate(ChannelDefinition c, IEnumerable<ChannelDefinition> others, IReadOnlyCollection<int>? reservedPorts = null)
    {
        var errors = new List<string>();
        var rest = others.Where(o => o.Id != c.Id).ToList();

        if (!IsValidId(c.Id)) errors.Add("id: use 1–64 lower-case letters, digits and dashes, starting with a letter or digit.");
        if (string.IsNullOrWhiteSpace(c.Name)) errors.Add("name is required.");
        if (c.Group is { } group && (group.Length == 0 || group != group.Trim() || group.Length > 64 || group.Any(char.IsControl)))
            errors.Add("group: use 1–64 characters without leading or trailing spaces or control characters, or leave it out.");
        CheckDependencies(c, rest, errors);

        switch (c.Source)
        {
            case MllpSource s:
                if (s.Port is < 1 or > 65535) errors.Add("source.port must be between 1 and 65535.");
                // only two enabled channels can collide: a disabled copy of a listener can sit next to the original
                else if (s.Mode == TcpMode.Server) CheckListenPort(s.Port, c, rest, reservedPorts, errors);
                CheckEncoding(s.Encoding, "source.encoding", errors);
                CheckTcp(s.Framing, s.StartBytes, s.EndBytes, s.RawPauseMilliseconds, s.Tls, "source", errors);
                if (s.Mode == TcpMode.Client && (s.Host is "0.0.0.0" or "::" || string.IsNullOrWhiteSpace(s.Host)))
                    errors.Add("source.host: in client mode, set the host to connect to.");
                if (s.Mode == TcpMode.Client && s.ReconnectSeconds is < 1 or > 3600) errors.Add("source.reconnectSeconds must be between 1 and 3600.");
                if (s.Mode == TcpMode.Server && s.Tls is { } listenerTls && string.IsNullOrWhiteSpace(listenerTls.CertificatePath))
                    errors.Add("source.tls.certificatePath is required: a TLS listener presents a certificate.");
                if (s.Mode == TcpMode.Server && s.Tls is { TrustAnyCertificate: true }) errors.Add("source.tls.trustAnyCertificate only applies to a client; a listener checks client certificates with requireClientCertificate.");
                if (s.Mode == TcpMode.Client && s.Tls is { RequireClientCertificate: true }) errors.Add("source.tls.requireClientCertificate only applies to a listener.");
                break;
            case DicomSource dicom:
                if (dicom.Port is < 1 or > 65535) errors.Add("source.port must be between 1 and 65535.");
                else CheckListenPort(dicom.Port, c, rest, reservedPorts, errors);
                if (dicom.AeTitle.Length > 0) CheckAeTitle(dicom.AeTitle, "source.aeTitle", errors);
                foreach (var (title, i) in dicom.AllowedCallingAeTitles.Select((t, i) => (t, i)))
                    CheckAeTitle(title, $"source.allowedCallingAeTitles[{i}]", errors);
                foreach (var uid in dicom.SopClasses.Where(u => !UidRegex().IsMatch(u) || u.Length > 64))
                    errors.Add($"source.sopClasses: '{uid}' is not a UID (digits separated by dots, e.g. 1.2.840.10008.5.1.4.1.1.2).");
                if (dicom.MaxObjectMegabytes is < 1 or > 512) errors.Add("source.maxObjectMegabytes must be between 1 and 512.");
                if (dicom.MaxAssociations is < 1 or > 1000) errors.Add("source.maxAssociations must be between 1 and 1000.");
                if (c.DataType != DataType.Dicom) errors.Add("dataType must be dicom for a DICOM listener, so the object is kept as an attachment.");
                if (dicom.Batch is not null) errors.Add("source.batch does not apply to a DICOM listener: each stored object is one message.");
                if (dicom.RespondFrom is not null) errors.Add("source.respondFrom does not apply to a DICOM listener: the peer gets a C-STORE status.");
                break;
            case WebSource w:
                var ownPort = w is HttpSource { Port: not null };
                if (ownPort ? w.Path.Trim('/').Length > 0 && !PathRegex().IsMatch(w.Path.Trim('/')) : string.IsNullOrWhiteSpace(w.Path) || !PathRegex().IsMatch(w.Path.Trim('/')))
                    errors.Add("source.path: use letters, digits, dashes and slashes.");
                else if (!ownPort && c.Enabled && rest.Any(o => o.Enabled && o.Source is WebSource ow && ow is not HttpSource { Port: not null } && string.Equals(ow.Path.Trim('/'), w.Path.Trim('/'), StringComparison.OrdinalIgnoreCase)))
                    errors.Add($"source.path /in/{w.Path.Trim('/')} is already used by another channel.");
                CheckWebAuthentication(w, errors);
                if (w is HttpSource h)
                {
                    if (h.ResponseStatusCode is { Length: > 0 } status && !status.Contains("${", StringComparison.Ordinal)
                        && !(int.TryParse(status, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var code) && code is >= 100 and <= 599))
                        errors.Add($"source.responseStatusCode '{status}' must be a status code between 100 and 599, or a ${{...}} template.");
                    CheckHeaderNames(h.ResponseHeaders.Keys, "source.responseHeaders", errors, reserved: true);
                    if (h.Port is { } httpPort)
                    {
                        if (httpPort is < 1 or > 65535) errors.Add("source.port must be between 1 and 65535.");
                        else CheckListenPort(httpPort, c, rest, reservedPorts, errors);
                        if (!System.Net.IPAddress.TryParse(h.Host, out _)) errors.Add($"source.host '{h.Host}' must be an IP address to listen on, such as 0.0.0.0 or 127.0.0.1.");
                        if (h.Tls is { } tls)
                        {
                            if (string.IsNullOrWhiteSpace(tls.CertificatePath)) errors.Add("source.tls.certificatePath is required: an HTTPS listener presents a certificate.");
                        }
                    }
                    else if (h.Tls is not null)
                    {
                        errors.Add("source.tls only applies with source.port; under /in/ the server's own HTTPS settings apply.");
                    }
                }
                if (w is SoapSource soap)
                {
                    if (!IsXmlName(soap.Operation)) errors.Add($"source.operation '{soap.Operation}' is not an XML element name.");
                    if (soap.MessageElement is { Length: > 0 } element && !IsXmlName(element)) errors.Add($"source.messageElement '{element}' is not an XML element name.");
                    if (!Uri.TryCreate(soap.Namespace, UriKind.Absolute, out _)) errors.Add($"source.namespace '{soap.Namespace}' must be an absolute URI, e.g. urn:north:adt.");
                }
                break;
            case FileSource f:
                if (string.IsNullOrWhiteSpace(f.Directory)) errors.Add("source.directory is required.");
                CheckEncoding(f.Encoding, "source.encoding", errors);
                break;
            case ScriptSource s:
                CheckScript(s.Code, "source.code", errors);
                break;
            case DatabaseSource db:
                if (string.IsNullOrWhiteSpace(db.ConnectionString)) errors.Add("source.connectionString is required.");
                if (string.IsNullOrWhiteSpace(db.Query)) errors.Add("source.query is required.");
                if (db.MaxRows < 1) errors.Add("source.maxRows must be at least 1.");
                break;
            case SftpSource sf:
                CheckSftp(sf.Connection, "source.connection", errors);
                if (string.IsNullOrWhiteSpace(sf.Directory)) errors.Add("source.directory is required.");
                CheckEncoding(sf.Encoding, "source.encoding", errors);
                break;
            case FtpSource ft:
                CheckFtp(ft.Connection, "source.connection", errors);
                if (string.IsNullOrWhiteSpace(ft.Directory)) errors.Add("source.directory is required.");
                if (ft.MoveTo is { } ftpMove && ftpMove.TrimEnd('/') == ft.Directory.TrimEnd('/')) errors.Add("source.moveTo must differ from source.directory, or files would be read again.");
                CheckEncoding(ft.Encoding, "source.encoding", errors);
                break;
            case S3Source s3:
                CheckS3(s3.Connection, "source.connection", errors);
                CheckPrefix(s3.Prefix, "source.prefix", errors);
                if (s3.MoveTo is { } s3Move)
                {
                    CheckPrefix(s3Move, "source.moveTo", errors);
                    if (S3Folder(s3Move) == S3Folder(s3.Prefix)) errors.Add("source.moveTo must differ from source.prefix, or objects would be read again.");
                }
                if (s3.MinAgeSeconds < 0) errors.Add("source.minAgeSeconds cannot be negative.");
                CheckEncoding(s3.Encoding, "source.encoding", errors);
                break;
        }
        if (c.Source.RespondFrom is "postprocessor")
        {
            if (string.IsNullOrWhiteSpace(c.Postprocessor)) errors.Add("source.respondFrom is 'postprocessor' but the channel has no postprocessor.");
        }
        else if (c.Source.RespondFrom is { } rf && c.Destinations.All(d => d.Name != rf))
            errors.Add($"source.respondFrom: no destination named '{rf}'.");
        if (c.Source.Batch is { } batch) CheckBatch(batch, errors);
        if (c.Delimited is { } delimited) CheckDelimited(delimited, errors);
        if (c.DeployScript is { Length: > 0 }) CheckScript(c.DeployScript, "deployScript", errors);
        if (c.UndeployScript is { Length: > 0 }) CheckScript(c.UndeployScript, "undeployScript", errors);
        if (c.Preprocessor is { Length: > 0 }) CheckScript(c.Preprocessor, "preprocessor", errors);
        if (c.Postprocessor is { Length: > 0 }) CheckScript(c.Postprocessor, "postprocessor", errors);

        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (m, i) in c.Metadata.Select((m, i) => (m, i)))
        {
            if (!MetadataNameRegex().IsMatch(m.Name)) errors.Add($"metadata[{i}].name: use 1–32 letters, digits and underscores, starting with a letter.");
            else if (!columns.Add(m.Name)) errors.Add($"metadata[{i}].name '{m.Name}' is used twice.");
            if (string.IsNullOrWhiteSpace(m.Field)) errors.Add($"metadata[{i}].field is required.");
        }

        if (c.ProcessingThreads is { } threads && threads is < 1 or > 64) errors.Add("processingThreads must be between 1 and 64.");
        if (c.Source.Ack is { } ack) CheckAck(ack, c, errors);
        if (c.Hl7Validation is { } validation) CheckHl7Validation(validation, c, errors);
        if (c.Storage.RetainDays < 0) errors.Add("storage.retainDays cannot be negative.");
        if (c.Storage.RetainContentDays < 0) errors.Add("storage.retainContentDays cannot be negative.");
        else if (c.Storage.RetainContentDays > 0 && c.Storage.RetainDays > 0 && c.Storage.RetainContentDays >= c.Storage.RetainDays)
            errors.Add($"storage.retainContentDays ({c.Storage.RetainContentDays}) must be less than storage.retainDays ({c.Storage.RetainDays}); messages are deleted whole after retainDays.");
        else if (c.Storage.RetainContentDays > 0 && !c.Storage.StoreContent)
            errors.Add("storage.retainContentDays has no effect when storage.storeContent is false; remove it.");
        if (c.DataType == DataType.Dicom)
        {
            if (c.Attachments is not null) errors.Add("attachments: dicom channels always keep the object as an attachment; remove this setting.");
            if (!c.Storage.StoreContent) errors.Add("storage.storeContent must be true for dicom channels: the object is kept as an attachment of the stored message.");
        }
        else if (c.Attachments is { } attachments) CheckAttachments(attachments, c, errors);

        CheckFilter(c.Filter, "filter", c.DataType, errors);
        CheckSteps(c.Transformer, "transformer", c.DataType, errors, [.. c.Destinations.Select(d => d.Name)]);

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (d, i) in c.Destinations.Select((d, i) => (d, i)))
        {
            var at = $"destinations[{i}]";
            if (string.IsNullOrWhiteSpace(d.Name)) errors.Add($"{at}.name is required.");
            else if (!names.Add(d.Name)) errors.Add($"{at}.name '{d.Name}' is used twice.");
            if (d.Queue.RetryIntervalSeconds < 1) errors.Add($"{at}.queue.retryIntervalSeconds must be at least 1.");
            if (d.Queue.Rotate && d.Queue.Mode == QueueMode.Never) errors.Add($"{at}.queue.rotate has no effect when the destination never queues; remove it.");
            else if (d.Queue.Rotate && (d.WaitForPrevious || c.Destinations.Skip(i + 1).FirstOrDefault()?.WaitForPrevious == true))
                errors.Add($"{at}.queue.rotate cannot be used in a chain of destinations that wait for the one before: the chain depends on order.");
            if (d.TimeoutSeconds < 1) errors.Add($"{at}.timeoutSeconds must be at least 1.");
            if (d.WaitForPrevious && i == 0) errors.Add($"{at}.waitForPrevious: the first destination has no destination before it to wait for.");
            switch (d)
            {
                case MllpDestination m:
                    if (string.IsNullOrWhiteSpace(m.Host)) errors.Add($"{at}.host is required.");
                    if (m.Port is < 1 or > 65535) errors.Add($"{at}.port must be between 1 and 65535.");
                    CheckEncoding(m.Encoding, $"{at}.encoding", errors);
                    CheckTcp(m.Framing, m.StartBytes, m.EndBytes, m.RawPauseMilliseconds, m.Tls, at, errors);
                    if (m.Tls is { RequireClientCertificate: true }) errors.Add($"{at}.tls.requireClientCertificate only applies to a listener.");
                    if (m.ValidateControlId && !m.RequireAck) errors.Add($"{at}.validateControlId needs requireAck: without an ACK there is nothing to check.");
                    if (m.SuccessCodes is { } codes)
                    {
                        if (!m.RequireAck) errors.Add($"{at}.successCodes needs requireAck: without an ACK there is no code to accept.");
                        if (codes.Count == 0) errors.Add($"{at}.successCodes: list at least one code, or remove it to accept AA and CA.");
                        foreach (var code in codes.Where(c => !AckCodes.Contains(c, StringComparer.Ordinal)))
                            errors.Add($"{at}.successCodes: '{code}' is not an HL7 acknowledgement code: use AA, AE, AR, CA, CE or CR.");
                    }
                    break;
                case HttpDestination h:
                    if (!Uri.TryCreate(h.Url.Replace("${", "x", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
                        errors.Add($"{at}.url must be an absolute http(s) URL.");
                    CheckHttpDestination(h, at, errors);
                    break;
                case SoapDestination soap:
                    CheckSoap(soap, at, errors);
                    break;
                case FileDestination f:
                    if (string.IsNullOrWhiteSpace(f.Directory)) errors.Add($"{at}.directory is required.");
                    break;
                case ChannelDestination cd:
                    if (cd.ChannelId == c.Id) errors.Add($"{at}: a channel cannot route to itself.");
                    else if (rest.FirstOrDefault(o => o.Id == cd.ChannelId) is { } target && target.Source is not ChannelSource)
                        errors.Add($"{at}: channel '{cd.ChannelId}' must have a channel source to receive routed messages.");
                    break;
                case ScriptDestination s:
                    CheckScript(s.Code, $"{at}.code", errors);
                    break;
                case DatabaseDestination db:
                    if (string.IsNullOrWhiteSpace(db.ConnectionString)) errors.Add($"{at}.connectionString is required.");
                    if (string.IsNullOrWhiteSpace(db.Statement)) errors.Add($"{at}.statement is required.");
                    foreach (var name in db.Parameters.Keys.Where(k => !ParameterRegex().IsMatch(k)))
                        errors.Add($"{at}.parameters: '{name}' is not a valid parameter name (letters, digits, underscores).");
                    break;
                case SftpDestination sf:
                    CheckSftp(sf.Connection, $"{at}.connection", errors);
                    if (string.IsNullOrWhiteSpace(sf.Directory)) errors.Add($"{at}.directory is required.");
                    CheckEncoding(sf.Encoding, $"{at}.encoding", errors);
                    break;
                case FtpDestination ft:
                    CheckFtp(ft.Connection, $"{at}.connection", errors);
                    if (string.IsNullOrWhiteSpace(ft.Directory)) errors.Add($"{at}.directory is required.");
                    CheckEncoding(ft.Encoding, $"{at}.encoding", errors);
                    break;
                case S3Destination s3:
                    CheckS3(s3.Connection, $"{at}.connection", errors);
                    CheckPrefix(s3.Prefix, $"{at}.prefix", errors);
                    if (string.IsNullOrWhiteSpace(s3.FileName)) errors.Add($"{at}.fileName is required.");
                    if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(s3.ContentType, out _)) errors.Add($"{at}.contentType '{s3.ContentType}' is not a media type (e.g. text/plain).");
                    CheckEncoding(s3.Encoding, $"{at}.encoding", errors);
                    break;
                case SmtpDestination sm:
                    if (string.IsNullOrWhiteSpace(sm.Host)) errors.Add($"{at}.host is required.");
                    if (sm.Port is < 1 or > 65535) errors.Add($"{at}.port must be between 1 and 65535.");
                    if (string.IsNullOrWhiteSpace(sm.From)) errors.Add($"{at}.from is required.");
                    if (string.IsNullOrWhiteSpace(sm.To)) errors.Add($"{at}.to is required.");
                    break;
                case DicomDestination dd:
                    if (string.IsNullOrWhiteSpace(dd.Host)) errors.Add($"{at}.host is required.");
                    if (dd.Port is < 1 or > 65535) errors.Add($"{at}.port must be between 1 and 65535.");
                    CheckAeTitle(dd.CalledAeTitle, $"{at}.calledAeTitle", errors);
                    CheckAeTitle(dd.CallingAeTitle, $"{at}.callingAeTitle", errors);
                    break;
                case DocumentDestination doc:
                    if (string.IsNullOrWhiteSpace(doc.Directory)) errors.Add($"{at}.directory is required.");
                    if (string.IsNullOrWhiteSpace(doc.FileName)) errors.Add($"{at}.fileName is required.");
                    if (doc.FontSize is < 4 or > 72) errors.Add($"{at}.fontSize must be between 4 and 72 points.");
                    if (doc.HtmlTemplate && string.IsNullOrEmpty(doc.Template)) errors.Add($"{at}.htmlTemplate is set but there is no template.");
                    break;
            }
            CheckFilter(d.Filter, $"{at}.filter", c.DataType, errors);
            CheckSteps(d.Transformer, $"{at}.transformer", c.DataType, errors);
            CheckSteps(d.ResponseTransformer, $"{at}.responseTransformer", d.OutboundDataType ?? c.DataType, errors);
        }
        return errors;
    }

    /// <param name="scope">Index names bound by the forEach rules around these, each mapped to a sample value so paths
    /// that use them can be checked.</param>
    private static void CheckFilter(FilterDefinition? filter, string at, DataType type, List<string> errors, IReadOnlyDictionary<string, int>? scope = null) =>
        CheckRules(filter?.Rules ?? [], $"{at}.rules", type, errors, scope);

    private static void CheckRules(IReadOnlyList<FilterRule> rules, string at, DataType type, List<string> errors, IReadOnlyDictionary<string, int>? scope)
    {
        foreach (var (r, i) in rules.Select((r, i) => (r, i)))
        {
            var p = $"{at}[{i}]";
            if (r.Op != FilterOperator.ForEach && (r.Rules is not null || r.Index is not null || r.Match is not null || r.Mode is not null))
                errors.Add($"{p}: rules, index, match and mode belong to forEach rules.");
            if (r.Op == FilterOperator.ForEach)
            {
                if (r.Script is not null || r.Value is not null || r.Values is not null) errors.Add($"{p}: a forEach rule has no value, values or script; put them on its inner rules.");
                if (CheckForEach(r.Field, r.Index, p, type, errors, scope) is { } inner)
                {
                    if (r.Rules is not { Count: > 0 }) errors.Add($"{p}.rules: add at least one rule to check in each repeat.");
                    else CheckRules(r.Rules, $"{p}.rules", type, errors, inner);
                }
                continue;
            }
            if (r.Op == FilterOperator.Script || r.Script is not null)
            {
                if (r.Script is null) errors.Add($"{p}: a script rule needs 'script'.");
                else CheckScript(r.Script, $"{p}.script", errors);
                continue;
            }
            if (r.Field is null) errors.Add($"{p}.field is required.");
            else CheckPath(Pipeline.Iteration.BindPath(r.Field, scope, type), $"{p}.field", type, errors);
            if (r.Op is FilterOperator.In or FilterOperator.NotIn && (r.Values is null || r.Values.Count == 0)) errors.Add($"{p}.values is required for '{r.Op}'.");
            if (r.Op is FilterOperator.Equals or FilterOperator.NotEquals or FilterOperator.Contains or FilterOperator.StartsWith or FilterOperator.Matches && r.Value is null)
                errors.Add($"{p}.value is required for '{r.Op}'.");
            if (r.Op == FilterOperator.Matches && r.Value is not null) CheckRegex(r.Value, $"{p}.value", errors);
        }
    }

    /// <summary>Checks a forEach's path and index name; returns the scope for its inner rules or steps, or null when the
    /// iterator itself is broken and checking inside it would only repeat the error.</summary>
    private static IReadOnlyDictionary<string, int>? CheckForEach(string? field, string? index, string p, DataType type, List<string> errors, IReadOnlyDictionary<string, int>? scope)
    {
        var name = index ?? Pipeline.Iteration.DefaultIndex;
        var ok = true;
        if (!Pipeline.Iteration.Supports(type))
        {
            errors.Add($"{p}: forEach works on hl7v2, json, dicom, xml and delimited content, not {type.ToString().ToLowerInvariant()}.");
            return null;
        }
        if (!Pipeline.Iteration.IsIndexName(name))
        {
            errors.Add($"{p}.index '{name}': use a letter followed by up to 15 letters, digits or underscores.");
            return null;
        }
        if (scope?.ContainsKey(name) == true)
        {
            errors.Add($"{p}.index '{name}' is already the index of an enclosing forEach; give the inner one another name, e.g. j.");
            ok = false;
        }
        if (string.IsNullOrWhiteSpace(field))
        {
            errors.Add($"{p}.field is required: the repeating path, e.g. OBX[{name}].");
            return null;
        }
        var bound = Pipeline.Iteration.BindPath(field, scope, type);
        if (Pipeline.Iteration.Pattern(bound, name, type) is not { } pattern)
        {
            errors.Add($"{p}.field '{field}' must hold the index once where the repeat is, e.g. OBX[{name}], PID-3[{name}]{(type == DataType.Hl7v2 ? $", PID-5.{name}" : "")} or results[{name}].");
            return null;
        }
        switch (type)
        {
            case DataType.Hl7v2 when !Hl7Path.IsPath(pattern.Replace("*", "1", StringComparison.Ordinal)):
                errors.Add($"{p}.field '{field}' is not an HL7 path with the index in it (e.g. OBX[{name}], PID-3[{name}] or PID-5.{name}).");
                ok = false;
                break;
            case DataType.Delimited when !pattern.Trim().StartsWith("row[*]", StringComparison.Ordinal):
                errors.Add($"{p}.field '{field}': delimited content repeats by record only, e.g. row[{name}].");
                ok = false;
                break;
            case DataType.Json or DataType.Dicom or DataType.Xml when pattern.Trim().StartsWith("[*]", StringComparison.Ordinal):
                errors.Add($"{p}.field '{field}': name the array or node set before the index, e.g. results[{name}].");
                ok = false;
                break;
        }
        return ok ? Pipeline.Iteration.With(scope, name, 1) : null;
    }

    /// <param name="destinations">The channel's destination names when these are source transformer steps, the only place
    /// a destinationSet step may go.</param>
    private static void CheckSteps(IReadOnlyList<TransformStep> steps, string at, DataType type, List<string> errors, IReadOnlyCollection<string>? destinations = null, IReadOnlyDictionary<string, int>? scope = null)
    {
        foreach (var (s, i) in steps.Select((s, i) => (s, i)))
        {
            var p = $"{at}[{i}]";
            void Path(string path, string key) => CheckPath(Pipeline.Iteration.BindPath(path, scope, type), $"{p}.{key}", type, errors);
            switch (s)
            {
                case SetStep x: Path(x.Field, "field"); break;
                case CopyStep x:
                    Path(x.From, "from");
                    Path(x.To, "to");
                    break;
                case MapStep x:
                    Path(x.Field, "field");
                    if (x.Target is not null) Path(x.Target, "target");
                    if (x.Table is null && x.Lookup is null) errors.Add($"{p}: a map step needs 'table' or 'lookup'.");
                    break;
                case ReplaceStep x:
                    Path(x.Field, "field");
                    CheckRegex(x.Pattern, $"{p}.pattern", errors);
                    break;
                case RemoveSegmentStep x:
                    if (type != DataType.Hl7v2) errors.Add($"{p}: removeSegment only applies to HL7 v2 channels.");
                    else if (x.Segment.Length != 3) errors.Add($"{p}.segment must be a three-character segment id.");
                    break;
                case ToMapStep x:
                    Path(x.Field, "field");
                    if (x.Map is not ("channel" or "response" or "globalChannel" or "global")) errors.Add($"{p}.map must be channel, response, globalChannel or global.");
                    break;
                case ScriptStep x: CheckScript(x.Code, $"{p}.code", errors); break;
                case DestinationSetStep x:
                    if (destinations is null)
                    {
                        errors.Add($"{p}: a destinationSet step only works in the source transformer.");
                        break;
                    }
                    if (x.Action != DestinationSetAction.RemoveAll && x.Destinations.Count == 0) errors.Add($"{p}.destinations: name at least one destination.");
                    if (x.Action == DestinationSetAction.RemoveAll && x.Destinations.Count > 0) errors.Add($"{p}.destinations does not apply to removeAll.");
                    foreach (var name in x.Destinations.Where(n => !destinations.Contains(n)))
                        errors.Add($"{p}.destinations: no destination named '{name}'.");
                    CheckFilter(x.Filter, $"{p}.filter", type, errors, scope);
                    break;
                case ForEachStep x:
                    if (CheckForEach(x.Field, x.Index, p, type, errors, scope) is { } inner)
                    {
                        if (x.Steps.Count == 0) errors.Add($"{p}.steps: add at least one step to run for each repeat.");
                        else CheckSteps(x.Steps, $"{p}.steps", type, errors, destinations, inner);
                    }
                    break;
            }
        }
    }

    private static void CheckPath(string path, string at, DataType type, List<string> errors)
    {
        if (path.Contains("${", StringComparison.Ordinal)) return;
        switch (type)
        {
            case DataType.Hl7v2 when !Hl7Path.IsPath(path):
                errors.Add($"{at}: '{path}' is not an HL7 path (e.g. PID-5.1, OBX[2]-5; inside a forEach, OBX[i]-5 with the iterator's index).");
                break;
            case DataType.X12 when !Pipeline.X12Content.IsPath(path):
                errors.Add($"{at}: '{path}' is not an X12 path (e.g. NM1[2]-03, CLM-05-1).");
                break;
            case DataType.Delimited when !Pipeline.DelimitedContent.IsPath(path):
                errors.Add($"{at}: '{path}' is not a delimited path (e.g. row[2].name, row[1].3, name).");
                break;
        }
    }

    private static void CheckAttachments(AttachmentSettings a, ChannelDefinition c, List<string> errors)
    {
        switch (a.Type)
        {
            case AttachmentHandler.Regex:
                if (string.IsNullOrEmpty(a.Pattern)) errors.Add("attachments.pattern is required for the regex handler.");
                else CheckRegex(a.Pattern, "attachments.pattern", errors);
                break;
            case AttachmentHandler.Hl7:
                if (c.DataType != DataType.Hl7v2) errors.Add("attachments: the hl7 handler only applies to HL7 v2 channels.");
                break;
            case AttachmentHandler.Json:
                if (c.DataType is not (DataType.Json or DataType.Raw)) errors.Add("attachments: the json handler applies to JSON (or raw text) channels.");
                if (string.IsNullOrWhiteSpace(a.Path)) errors.Add("attachments.path is required for the json handler.");
                else
                {
                    try
                    {
                        Privacy.JsonPath.Parse(a.Path);
                    }
                    catch (ArgumentException ex)
                    {
                        errors.Add($"attachments.path: {ex.Message}");
                    }
                }
                break;
        }
        if (a.MimeType is { Length: > 0 } mime && !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(mime, out _))
            errors.Add($"attachments.mimeType '{mime}' is not a media type (e.g. application/pdf).");
        if (a.MinSize < 0) errors.Add("attachments.minSize cannot be negative.");
        if (!c.Storage.StoreContent) errors.Add("attachments: the channel does not store content (storage.storeContent is false), so there is nothing to extract.");
    }

    private static void CheckBatch(BatchSettings batch, List<string> errors)
    {
        switch (batch.Split)
        {
            case BatchSplit.Script:
                if (string.IsNullOrWhiteSpace(batch.Code)) errors.Add("source.batch.code is required for a script splitter.");
                else CheckScript(batch.Code, "source.batch.code", errors);
                break;
            case BatchSplit.JsonArray when batch.Path is { Length: > 0 } path && !JsonPathRegex().IsMatch(path.Trim()):
                errors.Add($"source.batch.path: '{path}' is not a dotted JSON path (e.g. entries or bundle.items[0].list).");
                break;
        }
        if (batch.Split != BatchSplit.JsonArray && batch.Path is not null) errors.Add("source.batch.path only applies to the jsonArray splitter.");
        if (batch.Split != BatchSplit.Script && batch.Code is not null) errors.Add("source.batch.code only applies to the script splitter.");
    }

    private static void CheckDelimited(DelimitedSettings d, List<string> errors)
    {
        var column = Pipeline.DelimitedFormat.Unescape(d.ColumnSeparator);
        var record = Pipeline.DelimitedFormat.Unescape(d.RecordSeparator);
        var quote = Pipeline.DelimitedFormat.Unescape(d.Quote);
        if (column.Length == 0) errors.Add("delimited.columnSeparator is required.");
        if (record.Length == 0) errors.Add("delimited.recordSeparator is required.");
        if (column.Length > 0 && column == record) errors.Add("delimited: the column and record separators must differ.");
        if (quote.Length > 0 && (column.Contains(quote, StringComparison.Ordinal) || record.Contains(quote, StringComparison.Ordinal)))
            errors.Add("delimited.quote must not be part of a separator.");
        if (d.ColumnNames.Any(string.IsNullOrWhiteSpace)) errors.Add("delimited.columnNames: every name needs at least one character.");
        else if (d.ColumnNames.Distinct(StringComparer.Ordinal).Count() != d.ColumnNames.Count) errors.Add("delimited.columnNames: a name is used twice.");
        if (d.ColumnNames.Any(n => n.Contains('.') || n.Contains('[') || n.Contains(']')))
            errors.Add("delimited.columnNames: names cannot contain '.', '[' or ']', which paths use.");
    }

    /// <summary>The TCP port a source listens on itself (not through the web host), or null.</summary>
    private static int? ListenPort(SourceDefinition source) => source switch
    {
        MllpSource { Mode: TcpMode.Server } m => m.Port,
        DicomSource d => d.Port,
        HttpSource { Port: { } port } => port,
        _ => null,
    };

    /// <summary>Only two enabled channels can collide: a disabled copy of a listener can sit next to the original. The
    /// port is compared whatever the listen address, because two addresses of one host rarely mean two interfaces on
    /// purpose, and the server's own ports are off limits to every channel.</summary>
    private static void CheckListenPort(int port, ChannelDefinition c, IReadOnlyList<ChannelDefinition> rest, IReadOnlyCollection<int>? reservedPorts, List<string> errors)
    {
        if (reservedPorts?.Contains(port) == true)
            errors.Add($"source.port {port} is the port of the Switchboard server itself (console, API and /in/ sources); choose another port.");
        else if (c.Enabled && rest.FirstOrDefault(o => o.Enabled && ListenPort(o.Source) == port) is { } owner)
            errors.Add($"source.port {port} is already used by channel '{owner.Id}'.");
    }

    private static void CheckWebAuthentication(WebSource w, List<string> errors)
    {
        var basic = !string.IsNullOrEmpty(w.Password) || !string.IsNullOrEmpty(w.PasswordHash);
        if (!string.IsNullOrEmpty(w.Password) && !string.IsNullOrEmpty(w.PasswordHash))
            errors.Add("source: set password or passwordHash for Basic authentication, not both.");
        if (string.IsNullOrEmpty(w.Username) == basic)
            errors.Add("source: set both username and password (or passwordHash) for Basic authentication, or neither.");
        else if (w.Username?.Contains(':', StringComparison.Ordinal) == true)
            errors.Add("source.username cannot contain ':' (Basic authentication separates user and password with it).");
        if (w.PasswordHash is { Length: > 0 } hash && !PasswordHashRegex().IsMatch(hash))
            errors.Add("source.passwordHash must be a PBKDF2 hash as 'hash-password' prints it (pbkdf2-sha256$iterations$salt$hash).");
        if (w.BearerTokens.Count > 0)
        {
            if (!string.IsNullOrEmpty(w.Username)) errors.Add("source: Basic credentials and bearer tokens both use the Authorization header; choose one.");
            foreach (var (token, i) in w.BearerTokens.Select((t, i) => (t, i)))
                if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
                    errors.Add($"source.bearerTokens[{i}] must be a token without spaces, or ${{env:NAME}}.");
        }
    }

    /// <summary>DICOM AE titles: 1 to 16 characters of the default character repertoire, no backslash, not only spaces.</summary>
    private static void CheckAeTitle(string title, string at, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > 16 || title.Any(ch => ch is < ' ' or > '~' or '\\'))
            errors.Add($"{at}: '{title}' is not an AE title (1 to 16 printable ASCII characters, no backslash).");
    }

    private static void CheckSftp(SftpConnection c, string at, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(c.Host)) errors.Add($"{at}.host is required.");
        if (c.Port is < 1 or > 65535) errors.Add($"{at}.port must be between 1 and 65535.");
        if (string.IsNullOrWhiteSpace(c.Username)) errors.Add($"{at}.username is required.");
        if (string.IsNullOrEmpty(c.Password) && string.IsNullOrEmpty(c.PrivateKeyPath)) errors.Add($"{at}: set a password or a privateKeyPath.");
        if (c.HostKeyFingerprint is null && !c.TrustAnyHostKey)
            errors.Add($"{at}.hostKeyFingerprint is required (SHA256:..., as 'ssh-keygen -l' prints it). Set trustAnyHostKey only for test servers.");
    }

    private static void CheckFtp(FtpConnection c, string at, List<string> errors)
    {
        if (string.IsNullOrWhiteSpace(c.Host)) errors.Add($"{at}.host is required.");
        if (c.Port is < 0 or > 65535) errors.Add($"{at}.port must be between 1 and 65535, or 0 for the default.");
        if (string.IsNullOrWhiteSpace(c.Username)) errors.Add($"{at}.username is required (use 'anonymous' for anonymous FTP).");
        if (c.Security == FtpSecurity.None && (c.CertificateFingerprint is not null || c.TrustAnyCertificate))
            errors.Add($"{at}: certificateFingerprint and trustAnyCertificate only apply with explicit or implicit TLS.");
        if (c.CertificateFingerprint is { } fp && Connectors.Ftp.Normalise(fp).Length != 64)
            errors.Add($"{at}.certificateFingerprint must be a SHA-256 hash: 64 hex digits, colons allowed.");
    }

    private static void CheckTcp(TcpFraming framing, string? startBytes, string? endBytes, int pauseMilliseconds, TcpTls? tls, string at, List<string> errors)
    {
        if (framing == TcpFraming.Custom)
        {
            byte[] start = [], end = [];
            try
            {
                start = Connectors.TcpFrame.ParseHex(startBytes);
            }
            catch (FormatException)
            {
                errors.Add($"{at}.startBytes '{startBytes}' is not hex, e.g. 0B or 1C 0D.");
            }
            try
            {
                end = Connectors.TcpFrame.ParseHex(endBytes);
                if (end.Length == 0) errors.Add($"{at}.endBytes is required with custom framing: the bytes that end a message, e.g. 03 or 0A.");
            }
            catch (FormatException)
            {
                errors.Add($"{at}.endBytes '{endBytes}' is not hex, e.g. 03 or 1C 0D.");
            }
            if (start.Length > 16 || end.Length > 16) errors.Add($"{at}: start and end bytes are limited to 16 bytes each.");
        }
        else if (startBytes is { Length: > 0 } || endBytes is { Length: > 0 })
        {
            errors.Add($"{at}: startBytes and endBytes only apply with custom framing.");
        }
        if (framing == TcpFraming.Raw && pauseMilliseconds is < 10 or > 60_000) errors.Add($"{at}.rawPauseMilliseconds must be between 10 and 60000.");
        if (tls is null) return;
        foreach (var (fp, i) in tls.TrustedFingerprints.Select((f, i) => (f, i)))
            if (Connectors.Ftp.Normalise(fp).Length != 64) errors.Add($"{at}.tls.trustedFingerprints[{i}] must be a SHA-256 hash: 64 hex digits, colons allowed.");
        if (tls.CertificatePassword is { Length: > 0 } && string.IsNullOrWhiteSpace(tls.CertificatePath))
            errors.Add($"{at}.tls.certificatePassword is set but certificatePath is not.");
    }

    private static void CheckHttpDestination(HttpDestination d, string at, List<string> errors)
    {
        if (d.Authentication != HttpAuthentication.None)
        {
            if (string.IsNullOrWhiteSpace(d.Username)) errors.Add($"{at}.username is required with {d.Authentication.ToString().ToLowerInvariant()} authentication.");
            else if (d.Authentication == HttpAuthentication.Basic && d.Username.Contains(':', StringComparison.Ordinal))
                errors.Add($"{at}.username cannot contain ':' (Basic authentication separates user and password with it).");
            if (string.IsNullOrEmpty(d.Password)) errors.Add($"{at}.password is required with {d.Authentication.ToString().ToLowerInvariant()} authentication.");
        }
        if (d.Authentication == HttpAuthentication.Basic && d.Headers.Keys.Any(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)))
            errors.Add($"{at}: remove the Authorization header or the Basic authentication; both set it.");
        if (d.Proxy is { Length: > 0 } proxy && !proxy.StartsWith("${env:", StringComparison.Ordinal)
            && !(Uri.TryCreate(proxy, UriKind.Absolute, out var p) && p.Scheme is "http" or "https" && string.IsNullOrEmpty(p.UserInfo)))
            errors.Add($"{at}.proxy must be an http(s) URL such as http://proxy.north.example:3128, without credentials (use proxyUsername and proxyPassword).");
        if (!string.IsNullOrEmpty(d.ProxyUsername) && string.IsNullOrEmpty(d.Proxy)) errors.Add($"{at}.proxyUsername needs a proxy.");
        if (d.QueryParameters.Keys.Any(string.IsNullOrWhiteSpace)) errors.Add($"{at}.queryParameters: a parameter needs a name.");
        if (d.Binary && d.Method is "GET" or "DELETE") errors.Add($"{at}.binary: a {d.Method} request has no body to send.");
        if (!System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(d.ContentType, out _)) errors.Add($"{at}.contentType '{d.ContentType}' is not a media type.");
    }

    private static void CheckSoap(SoapDestination d, string at, List<string> errors)
    {
        Uri? url = null;
        if (!Uri.TryCreate(d.Url.Replace("${", "x", StringComparison.Ordinal).Replace("}", "", StringComparison.Ordinal), UriKind.Absolute, out url) || url.Scheme is not ("http" or "https"))
            errors.Add($"{at}.url must be an absolute http(s) URL.");
        if (string.IsNullOrWhiteSpace(d.Body))
        {
            errors.Add($"{at}.body is required: the XML to send in the SOAP body, e.g. <submit xmlns=\"urn:north\"><hl7>${{message}}</hl7></submit>.");
        }
        else
        {
            // placeholders become text when rendered, so a body that parses with them replaced is well-formed when sent
            var sample = Placeholder().Replace(d.Body, "x");
            var header = d.Header is { Length: > 0 } h ? Placeholder().Replace(h, "x") : "";
            if (Connectors.Soap.TryParse(sample) is not { Root: { } root } || Connectors.Soap.VersionOf(root) is null)
            {
                var ns = Connectors.Soap.Namespace(d.Version).NamespaceName;
                try
                {
                    Connectors.Soap.Parse($"<soap:Envelope xmlns:soap=\"{ns}\"><soap:Header>{header}</soap:Header><soap:Body>{sample}</soap:Body></soap:Envelope>");
                }
                catch (System.Xml.XmlException ex)
                {
                    errors.Add($"{at}: the body and header must be well-formed XML: {ex.Message}");
                }
            }
        }
        if (d.Authentication != SoapAuthentication.None)
        {
            if (string.IsNullOrWhiteSpace(d.Username)) errors.Add($"{at}.username is required with {d.Authentication} authentication.");
            if (string.IsNullOrEmpty(d.Password)) errors.Add($"{at}.password is required with {d.Authentication} authentication.");
        }
        if (d.ResponseElement is { Length: > 0 } element && !IsXmlName(element)) errors.Add($"{at}.responseElement '{element}' is not an XML element name.");
        CheckHeaderNames(d.Headers.Keys, $"{at}.headers", errors, reserved: false);
        if (d.CertificateFingerprint is { } fp && Connectors.Ftp.Normalise(fp).Length != 64)
            errors.Add($"{at}.certificateFingerprint must be a SHA-256 hash: 64 hex digits, colons allowed.");
        if (url is { Scheme: "http" } && (d.CertificateFingerprint is not null || d.TrustAnyCertificate || d.ClientCertificatePath is not null))
            errors.Add($"{at}: certificate settings only apply to an https URL.");
        if (d.ClientCertificatePassword is { Length: > 0 } && d.ClientCertificatePath is null)
            errors.Add($"{at}.clientCertificatePassword is set but clientCertificatePath is not.");
    }

    /// <param name="reserved">Also refuse headers the server writes itself, such as Content-Type and Content-Length.</param>
    private static void CheckHeaderNames(IEnumerable<string> names, string at, List<string> errors, bool reserved)
    {
        foreach (var name in names)
        {
            if (!HeaderNameRegex().IsMatch(name)) errors.Add($"{at}: '{name}' is not a valid header name.");
            else if (reserved && name.ToLowerInvariant() is "content-type" or "content-length" or "transfer-encoding" or "connection")
                errors.Add($"{at}: '{name}' is set by the server{(name.Equals("content-type", StringComparison.OrdinalIgnoreCase) ? "; use responseContentType" : "")}.");
        }
    }

    private static bool IsXmlName(string name)
    {
        try
        {
            System.Xml.XmlConvert.VerifyNCName(name);
            return true;
        }
        catch (System.Xml.XmlException)
        {
            return false;
        }
    }

    private static void CheckS3(S3Connection c, string at, List<string> errors)
    {
        // DNS-compatible names only: they work with both virtual-host and path-style addressing
        if (!BucketRegex().IsMatch(c.Bucket) || c.Bucket.Contains("..", StringComparison.Ordinal))
            errors.Add($"{at}.bucket: use 3–63 lower-case letters, digits, dots and dashes, starting and ending with a letter or digit.");
        if (c.Region is { } region && !RegionRegex().IsMatch(region)) errors.Add($"{at}.region '{region}' is not a region name (e.g. eu-west-1, or what the S3-compatible service expects).");
        if (c.Endpoint is { } endpoint && (!Uri.TryCreate(endpoint, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Query.Length > 0))
            errors.Add($"{at}.endpoint must be an absolute http(s) URL without a query, e.g. https://minio.example.org:9000.");
        if (string.IsNullOrEmpty(c.AccessKeyId) != string.IsNullOrEmpty(c.SecretAccessKey))
            errors.Add($"{at}: set both accessKeyId and secretAccessKey, or neither to read them from the environment.");
        if (c.SessionToken is { Length: > 0 } && string.IsNullOrEmpty(c.AccessKeyId))
            errors.Add($"{at}.sessionToken needs the accessKeyId and secretAccessKey it was issued with.");
    }

    private static void CheckPrefix(string prefix, string at, List<string> errors)
    {
        if (prefix.StartsWith('/')) errors.Add($"{at}: S3 keys do not start with '/'; write '{prefix.TrimStart('/')}'.");
        if (prefix.Split('/').Any(part => part is "." or "..")) errors.Add($"{at}: '.' and '..' are not folders in S3.");
        if (prefix.Contains('\\')) errors.Add($"{at}: use '/' to separate folders.");
    }

    private static string S3Folder(string prefix) => Connectors.S3Client.Folder(prefix);

    private static void CheckScript(string code, string at, List<string> errors)
    {
        if (ScriptHost.Validate(code) is { } error) errors.Add($"{at}: {error}");
    }

    private static void CheckRegex(string pattern, string at, List<string> errors)
    {
        try
        {
            _ = new Regex(pattern, RegexOptions.None, TimeSpan.FromMilliseconds(250));
        }
        catch (ArgumentException ex)
        {
            errors.Add($"{at}: invalid regular expression: {ex.Message}");
        }
    }

    private static void CheckEncoding(string name, string at, List<string> errors)
    {
        try
        {
            _ = System.Text.Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            errors.Add($"{at}: unknown encoding '{name}'.");
        }
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")]
    private static partial Regex BucketRegex();

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,62}$")]
    private static partial Regex RegionRegex();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9/_-]*$")]
    private static partial Regex PathRegex();

    [GeneratedRegex(@"^pbkdf2-sha256\$\d+\$[A-Za-z0-9+/=]+\$[A-Za-z0-9+/=]+$")]
    private static partial Regex PasswordHashRegex();

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,31}$")]
    private static partial Regex MetadataNameRegex();

    [GeneratedRegex(@"^\$?\.?[^.\[\]]+(?:\[\d+\])?(?:\.[^.\[\]]+(?:\[\d+\])?)*$")]
    private static partial Regex JsonPathRegex();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
    private static partial Regex ParameterRegex();

    // an RFC 9110 token
    [GeneratedRegex(@"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$")]
    private static partial Regex HeaderNameRegex();

    [GeneratedRegex(@"\$\{[^}]+\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^(0|[1-9][0-9]*)(\.(0|[1-9][0-9]*))+$")]
    private static partial Regex UidRegex();
}
