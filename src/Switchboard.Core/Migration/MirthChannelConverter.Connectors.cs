using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

internal sealed partial class MirthChannelConverter
{
    private const string EncodedData = "${message.encodedData}";
    private const string Soap12Namespace = "http://www.w3.org/2003/05/soap-envelope";

    // ---------------------------------------------------------------- sources

    private SourceDefinition? ConvertSource(XElement connector)
    {
        var transport = Text(connector, "transportName") ?? "unknown";
        var props = connector.Element("properties");
        var element = $"source ({transport})";
        switch (transport)
        {
            case "TCP Listener": return TcpListener(props, element);
            case "HTTP Listener": return HttpListener(props, element);
            case "Web Service Listener": return WebServiceListener(props, element);
            case "File Reader": return FileReader(props, element);
            case "Database Reader": return DatabaseReader(props, element);
            case "DICOM Listener": return DicomListener(props, element);
            case "Channel Reader": return new ChannelSource();
            case "JavaScript Reader":
                return new ScriptSource
                {
                    Code = Script(Text(props, "script") ?? "", element),
                    PollSeconds = PollSeconds(props, element) ?? 10,
                };
            default:
                Manual(element, $"Switchboard has no {transport} source, so the channel was not converted. Sources available: MLLP, HTTP, SOAP web service, file, SFTP, FTP, S3, database, DICOM, channel and JavaScript.");
                return null;
        }
    }

    private MllpSource? TcpListener(XElement? props, string element)
    {
        var (framing, start, end) = TcpFramingOf(props, element);
        var listener = props?.Element("listenerConnectorProperties");
        if (Text(props, "serverMode") == "false")
        {
            var remote = Text(props, "remoteAddress") ?? "";
            if (remote.Contains("${", StringComparison.Ordinal)) Warn(element, $"The remote address {remote} is a Mirth variable; replace it with the host name.");
            return new MllpSource
            {
                Mode = TcpMode.Client,
                Host = remote,
                Port = Port(Text(props, "remotePort"), element),
                ReconnectSeconds = Seconds(props, "reconnectInterval") is > 0 and var reconnect ? reconnect : 10,
                Encoding = Charset(props),
                IdleTimeoutSeconds = Seconds(props, "receiveTimeout", 0) ?? 0,
                Framing = framing,
                StartBytes = start,
                EndBytes = end,
            };
        }
        var source = new MllpSource
        {
            Host = Text(listener, "host") is { Length: > 0 } host && !host.Contains("${", StringComparison.Ordinal) ? host : "0.0.0.0",
            Port = Port(Text(listener, "port"), element),
            Encoding = Charset(props),
            MaxConnections = Int(props, "maxConnections") is > 0 and var max ? max : 100,
            IdleTimeoutSeconds = Seconds(props, "receiveTimeout", 0) ?? 0,
            Framing = framing,
            StartBytes = start,
            EndBytes = end,
        };
        if (Text(listener, "host")?.Contains("${", StringComparison.Ordinal) == true)
            Warn(element, $"The listener address {Text(listener, "host")} is a Mirth variable; Switchboard listens on 0.0.0.0.");
        return source;
    }

    /// <summary>An HTTP Listener keeps its own port and context path, so senders need no new address. A port that is a
    /// Mirth variable cannot be kept; that listener is served under /in/ on the server's port instead.</summary>
    private HttpSource HttpListener(XElement? props, string element)
    {
        var listener = props?.Element("listenerConnectorProperties");
        var path = (Text(props, "contextPath") ?? "").Trim().Trim('/');
        var portText = Text(listener, "port");
        int? port = int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is >= 1 and <= 65535 ? p : null;
        var hostText = Text(listener, "host");
        var host = hostText is { Length: > 0 } h && System.Net.IPAddress.TryParse(h, out _) ? h : "0.0.0.0";
        if (port is { } own)
        {
            if (hostText is { Length: > 0 } && hostText != host)
                Warn(element, $"The listener address {hostText} is not an IP address (or is a Mirth variable); Switchboard listens on 0.0.0.0.");
            Info(element, $"Listens on port {own} of its own at /{path}, as in Mirth. When Switchboard runs in a container, publish the port.");
        }
        else
        {
            if (path.Length == 0)
            {
                path = id;
                Warn(element, $"The listener had no context path; it is served at /in/{path}.");
            }
            Warn(element, $"The listener port '{portText}' is not a number (Mirth variables are not converted), so the channel is served under /in/{path} on the server's port. Set source.port to keep the old address.");
        }
        var (username, password) = ListenerAuthentication(props, element);
        var status = Text(props, "responseStatusCode") is { Length: > 0 } code ? Template(code, element) : null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in HeaderEntries(props?.Element("responseHeaders")))
            if (!key.Equals("Content-Type", StringComparison.OrdinalIgnoreCase)) headers[key] = Template(value, element);
        return new HttpSource
        {
            Path = path,
            Port = port,
            Host = host,
            ResponseContentType = Text(props, "responseContentType") is { Length: > 0 } ct ? Template(ct, element) : "text/plain",
            ResponseStatusCode = status,
            ResponseHeaders = headers,
            Username = username,
            Password = password,
        };
    }

    /// <summary>A Web Service Listener becomes a SOAP source that reads Mirth's default service (acceptMessage with the
    /// message in arg0) in Mirth's namespace, so clients built from Mirth's WSDL keep working after the address changes.</summary>
    private SoapSource WebServiceListener(XElement? props, string element)
    {
        var listener = props?.Element("listenerConnectorProperties");
        var service = Text(props, "serviceName") is { Length: > 0 } s ? s : "Mirth";
        var path = PathSegment().Replace(service, "-").Trim('-');
        if (path.Length == 0) path = id;
        Info(element, $"Mirth served the service at /services/{service} on port {Text(listener, "port")}. Switchboard serves it on its own port at /in/{path}, with the WSDL at /in/{path}?wsdl. Point the clients at the new address.");
        var className = Text(props, "className") ?? "";
        if (className.Length > 0 && !className.EndsWith("DefaultAcceptMessage", StringComparison.Ordinal))
            Manual(element, $"The listener used the custom web service class {className}. Switchboard reads the text of the <arg0> element; set messageElement to the element that carries the message, and operation and namespace to match the clients.");
        if (Text(props, "soapBinding") is "SOAP11HTTP" or "SOAP12HTTP")
            Info(element, "Mirth accepted one SOAP version only. Switchboard accepts SOAP 1.1 and 1.2 and answers in the version of the request.");

        // 3.x kept the users in parallel lists on the listener; later versions use the HTTP authentication plugins
        var (username, password) = ListenerAuthentication(props, element);
        var users = props?.Element("usernames")?.Elements("string").Select(e => e.Value).ToList() ?? [];
        if (username is null && users.Count > 0)
        {
            var passwords = props?.Element("passwords")?.Elements("string").Select(e => e.Value).ToList() ?? [];
            username = users[0];
            password = Secret(passwords.FirstOrDefault() ?? "", "SOURCE", element) ?? "";
            if (users.Count > 1)
                Warn(element, $"Mirth accepted {users.Count} users. Switchboard takes one user per source; only '{username}' was kept.");
        }
        return new SoapSource
        {
            Path = path,
            MessageElement = "arg0",
            Operation = "acceptMessage",
            Namespace = "http://ws.connectors.connect.mirth.com/",
            Username = username,
            Password = password,
        };
    }

    /// <summary>The Basic credentials of an HTTP authentication plugin, with the password moved to an environment
    /// variable. Other schemes (digest, JavaScript, OAuth 2.0, custom) are reported for a person to replace.</summary>
    private (string? Username, string? Password) ListenerAuthentication(XElement? props, string element)
    {
        var auth = props?.Element("pluginProperties")?.Elements().FirstOrDefault(e => e.Name.LocalName.Contains("HttpAuth", StringComparison.Ordinal) && !e.Name.LocalName.Contains("None", StringComparison.Ordinal));
        if (auth is null) return (null, null);
        if (!auth.Name.LocalName.Contains("BasicHttpAuth", StringComparison.Ordinal))
        {
            Manual(element, $"The listener required authentication ({auth.Name.LocalName}). Switchboard checks an API key (X-Api-Key), Basic credentials or bearer tokens; set apiKey, username and password (or passwordHash), or bearerTokens, and give them to the senders.");
            return (null, null);
        }
        var credentials = HeaderEntries(auth.Element("credentials")).ToList();
        if (Bool(auth, "useCredentialsVariable") || Bool(auth, "isUseCredentialsVariable") || credentials.Count == 0)
        {
            Manual(element, "The listener required Basic authentication with credentials that are not in the export. Set username and password (as ${env:NAME}) on the source.");
            return (null, null);
        }
        if (credentials.Count > 1)
            Warn(element, $"Mirth accepted {credentials.Count} users. Switchboard takes one user per source; only '{credentials[0].Key}' was kept.");
        return (credentials[0].Key, Secret(credentials[0].Value, "SOURCE", element) ?? "");
    }

    private SourceDefinition? FileReader(XElement? props, string element)
    {
        var scheme = (Text(props, "scheme") ?? "FILE").ToUpperInvariant();
        var pattern = Text(props, "fileFilter") is { Length: > 0 } f ? f : "*";
        if (Bool(props, "regex"))
        {
            Manual(element, $"The file filter '{pattern}' is a regular expression. Switchboard uses wildcard patterns such as *.hl7; replace it.");
            pattern = "*";
        }
        if (Bool(props, "directoryRecursion")) Warn(element, "Mirth read subdirectories too. Switchboard reads only the directory itself.");
        if (Bool(props, "binary")) Warn(element, "Files were read as binary. Switchboard reads them as text in the configured encoding.");
        var moveTo = Text(props, "moveToDirectory") is { Length: > 0 } m ? m : null;
        if (Text(props, "moveToFileName") is { Length: > 0 } rename)
            Warn(element, $"Mirth renamed read files to '{rename}'. Switchboard keeps the original name when it moves a file.");
        var action = Text(props, "afterProcessingAction") ?? "NONE";
        var poll = PollSeconds(props, element);
        var minAge = Bool(props, "checkFileAge") ? Seconds(props, "fileAge", 0) ?? 2 : 0;
        var split = Bool(props?.Element("sourceConnectorProperties"), "processBatch");
        var error = Text(props, "errorReadingAction") == "MOVE" && Text(props, "errorMoveToDirectory") is { Length: > 0 } e ? e : null;

        switch (scheme)
        {
            case "FILE":
            {
                var directory = Text(props, "host") ?? "";
                moveTo = AfterRead(action, moveTo, directory, element);
                return new FileSource
                {
                    Directory = directory,
                    Pattern = pattern,
                    PollSeconds = poll ?? 5,
                    MinAgeSeconds = minAge,
                    MoveTo = moveTo,
                    ErrorDirectory = error,
                    SplitBatch = split,
                    Encoding = Charset(props),
                };
            }
            case "SFTP":
            {
                var (connection, directory) = Sftp(props, "SOURCE", element);
                moveTo = AfterRead(action, moveTo, directory, element);
                if (error is not null) Warn(element, "Mirth moved unreadable files to an error directory. Switchboard's SFTP reader leaves them in place and reports the error.");
                return new SftpSource
                {
                    Connection = connection,
                    Directory = directory,
                    Pattern = pattern,
                    PollSeconds = poll ?? 10,
                    MinAgeSeconds = minAge,
                    MoveTo = moveTo,
                    SplitBatch = split,
                    Encoding = Charset(props),
                };
            }
            case "FTP":
            {
                var (connection, directory) = FtpConnection(props, "SOURCE", element);
                moveTo = AfterRead(action, moveTo, directory, element);
                if (error is not null) Warn(element, "Mirth moved unreadable files to an error directory. Switchboard's FTP reader leaves them in place and reports the error.");
                return new FtpSource
                {
                    Connection = connection,
                    Directory = directory,
                    Pattern = pattern,
                    PollSeconds = poll ?? 10,
                    MinAgeSeconds = minAge,
                    MoveTo = moveTo,
                    SplitBatch = split,
                    Encoding = Charset(props),
                };
            }
            case "S3":
            {
                var (connection, prefix) = S3Connection(props, "SOURCE", element);
                var s3Move = action switch
                {
                    "MOVE" when moveTo is not null => S3Prefix(moveTo, connection.Bucket, element),
                    "DELETE" => null,
                    _ => S3Aside(prefix, element),
                };
                if (error is not null) Warn(element, "Mirth moved unreadable objects elsewhere. Switchboard's S3 reader leaves them in place and reports the error.");
                return new S3Source
                {
                    Connection = connection,
                    Prefix = prefix,
                    Pattern = pattern,
                    PollSeconds = poll ?? 10,
                    MinAgeSeconds = minAge,
                    MoveTo = s3Move,
                    SplitBatch = split,
                    Encoding = Charset(props),
                };
            }
            case "SMB":
            {
                var directory = Unc(props, element);
                if (moveTo is not null || error is not null) Warn(element, "Check the move-to and error folders: they were turned into UNC paths the same way as the share.");
                moveTo = AfterRead(action, moveTo is null ? null : Unc(moveTo), directory, element);
                return new FileSource
                {
                    Directory = directory,
                    Pattern = pattern,
                    PollSeconds = poll ?? 5,
                    MinAgeSeconds = minAge,
                    MoveTo = moveTo,
                    ErrorDirectory = error is null ? null : Unc(error),
                    SplitBatch = split,
                    Encoding = Charset(props),
                };
            }
            default:
                Manual(element, $"Switchboard reads local and shared directories, SFTP, FTP and S3, not {scheme}, so the channel was not converted.");
                return null;
        }
    }

    private string? AfterRead(string action, string? moveTo, string directory, string element)
    {
        switch (action)
        {
            case "MOVE" when moveTo is not null: return moveTo;
            case "DELETE": return null;
            default:
                // Mirth left files in place; Switchboard would delete them, so move them aside instead of losing them
                var aside = directory.TrimEnd('/', '\\') + "/processed";
                Warn(element, $"Mirth left read files in place. Switchboard deletes or moves them after reading; they are now moved to {aside}.");
                return aside;
        }
    }

    private DatabaseSource? DatabaseReader(XElement? props, string element)
    {
        if (Bool(props, "useScript"))
        {
            Manual(element, "The reader runs JavaScript instead of SQL. Switchboard's database reader runs a query, and scripts have no database access, so the channel was not converted.");
            return null;
        }
        var (driver, connectionString) = Connection(props, "SOURCE", element);
        if (driver is null) return null;

        var updateMode = Text(props, "updateMode");
        string? afterRead = null;
        if (Text(props, "update") is { Length: > 0 } update && updateMode != "1")
        {
            afterRead = RowParameters().Replace(update, m => "@" + m.Groups[1].Value);
            if (updateMode == "2")
                Warn(element, "Mirth ran the update statement once after all rows. Switchboard runs it after each row, with that row's columns as @parameters; check that it still does the right thing.");
            if (Placeholder().IsMatch(afterRead))
                Manual(element, $"The update statement uses values that are not row columns: {string.Join(", ", Placeholder().Matches(afterRead).Select(x => x.Value).Distinct())}. Rewrite it with @column parameters.");
        }
        if (Bool(props, "aggregateResults"))
            Warn(element, "Mirth put all rows of a poll into one message. Switchboard makes one message per row.");
        if (_dataType != DataType.Json)
        {
            Warn(element, $"Mirth delivered each row as XML. Switchboard delivers the row as a JSON object, so the channel's data type is now json (it was {_dataType.ToString().ToLowerInvariant()}). Update filters and steps that read the row.");
            _dataType = DataType.Json;
        }
        return new DatabaseSource
        {
            Driver = driver.Value,
            ConnectionString = connectionString,
            Query = Text(props, "select") ?? "",
            AfterRead = afterRead,
            PollSeconds = PollSeconds(props, element) ?? 10,
        };
    }

    // ---------------------------------------------------------------- destinations

    private DestinationDefinition? ConvertDestination(XElement connector, string name)
    {
        var transport = Text(connector, "transportName") ?? "unknown";
        var props = connector.Element("properties");
        var element = $"destination '{name}' ({transport})";
        var suffix = "DEST_" + name;

        DestinationDefinition? destination = transport switch
        {
            "TCP Sender" => TcpSender(props, connector, name, element),
            "HTTP Sender" => HttpSender(props, name, element, suffix),
            "Web Service Sender" => WebServiceSender(props, name, element, suffix),
            "File Writer" => FileWriter(props, name, element, suffix),
            "Database Writer" => DatabaseWriter(props, name, element, suffix),
            "Channel Writer" => ChannelWriter(props, name, element),
            "SMTP Sender" => SmtpSender(props, name, element, suffix),
            "DICOM Sender" => DicomSender(props, name, element),
            "Document Writer" => DocumentWriter(props, name, element),
            "JavaScript Writer" => new ScriptDestination { Name = name, Code = Script(Text(props, "script") ?? "", element) },
            _ => null,
        };
        if (destination is null)
        {
            // the known connectors that can still be left out (WebDAV, an unsupported database) have said why
            if (transport is not ("File Writer" or "Database Writer" or "Channel Writer" or "DICOM Sender"))
                Manual(element, $"Switchboard has no {transport} destination; it was left out. Destinations available: MLLP, HTTP, SOAP web service, file, SFTP, FTP, S3, database, e-mail, DICOM, document, channel and JavaScript.");
            return null;
        }

        var scope = $"destination '{name}'";
        var transformer = connector.Element("transformer");
        var outbound = Text(transformer, "outboundDataType");
        DataType? outboundType = null;
        if (outbound is not null && DataTypeOf(outbound, $"{scope} transformer") is var t && t != _dataType) outboundType = t;

        return destination with
        {
            Enabled = !string.Equals(Text(connector, "enabled"), "false", StringComparison.OrdinalIgnoreCase),
            Queue = Queue(props?.Element("destinationConnectorProperties"), element),
            Filter = ConvertFilter(connector.Element("filter"), scope),
            Transformer = ConvertSteps(transformer, $"{scope} transformer"),
            ResponseTransformer = ConvertSteps(connector.Element("responseTransformer"), $"{scope} response transformer"),
            OutboundDataType = outboundType,
            Reattach = string.Equals(Text(props?.Element("destinationConnectorProperties"), "reattachAttachments"), "false", StringComparison.OrdinalIgnoreCase) ? false : null,
        };
    }

    private MllpDestination? TcpSender(XElement? props, XElement connector, string name, string element)
    {
        var (framing, start, end) = TcpFramingOf(props, element);
        MessageTemplate(Text(props, "template"), element);
        var host = Text(props, "remoteAddress") ?? "";
        if (host.Contains("${", StringComparison.Ordinal)) Warn(element, $"The remote address {host} is a Mirth variable; replace it with the host name.");
        var requireAck = !Bool(props, "ignoreResponse");
        // Mirth checks MSA-2 only when the destination validates responses and the HL7 response settings ask for it
        var validation = connector.Element("responseTransformer")?.Element("inboundProperties")?.Element("responseValidationProperties");
        var validateControlId = requireAck && Bool(props?.Element("destinationConnectorProperties"), "validateResponse") && Bool(validation, "validateMessageControlId");
        var successCodes = requireAck && Bool(props?.Element("destinationConnectorProperties"), "validateResponse") ? SuccessCodes(validation, element) : null;
        if (requireAck && framing != TcpFraming.Mllp && _dataType != DataType.Hl7v2)
            Warn(element, "The sender waits for a response, which Switchboard checks as an HL7 ACK. Set requireAck to false if the receiver answers with something else.");
        return new MllpDestination
        {
            Name = name,
            Host = host,
            Port = Port(Text(props, "remotePort"), element),
            Encoding = Charset(props),
            RequireAck = requireAck,
            ValidateControlId = validateControlId,
            SuccessCodes = successCodes,
            KeepConnectionOpen = Bool(props, "keepConnectionOpen"),
            TimeoutSeconds = Seconds(props, "responseTimeout") ?? 30,
            Framing = framing,
            StartBytes = start,
            EndBytes = end,
        };
    }

    /// <summary>The HL7 response validation's successful ACK codes, when they are not the AA and CA Switchboard accepts
    /// anyway. Mirth listed them comma-separated.</summary>
    private IReadOnlyList<string>? SuccessCodes(XElement? validation, string element)
    {
        if (Text(validation, "successfulACKCode") is not { Length: > 0 } text) return null;
        var codes = text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(c => c.ToUpperInvariant()).Distinct().ToList();
        if (codes.Any(c => c.Contains("${", StringComparison.Ordinal) || c.Length != 2))
        {
            Manual(element, $"The successful ACK codes '{text}' are not plain codes. Set successCodes by hand.");
            return null;
        }
        return codes.Order(StringComparer.Ordinal).SequenceEqual(["AA", "CA"]) ? null : codes;
    }

    private HttpDestination HttpSender(XElement? props, string name, string element, string suffix)
    {
        var url = Template(Text(props, "host") ?? "", element);
        MessageTemplate(Text(props, "content"), element);
        var authentication = HttpAuthentication.None;
        if (Bool(props, "useAuthentication"))
        {
            authentication = Text(props, "authenticationType") switch
            {
                "Digest" => HttpAuthentication.Digest,
                _ => HttpAuthentication.Basic,
            };
            if (authentication == HttpAuthentication.Basic && !Bool(props, "usePreemptiveAuthentication"))
                Info(element, "Mirth waited for the server to ask for Basic credentials; Switchboard sends them with every request.");
        }
        string? proxy = null;
        if (Bool(props, "useProxyServer"))
        {
            var address = Text(props, "proxyAddress");
            if (string.IsNullOrWhiteSpace(address)) Warn(element, "The sender used a proxy server without an address. Set proxy, or configure the proxy for the Switchboard process (HTTPS_PROXY).");
            else proxy = $"http://{address.Trim()}{(Text(props, "proxyPort") is { Length: > 0 } port ? ":" + port.Trim() : "")}";
        }
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in props?.Element("parameters")?.Elements("entry") ?? [])
        {
            var key = entry.Elements("string").FirstOrDefault()?.Value;
            var values = entry.Element("list") is { } list ? list.Elements("string").Select(s => s.Value).ToList() : entry.Elements("string").Skip(1).Select(s => s.Value).Take(1).ToList();
            if (string.IsNullOrEmpty(key) || values.Count == 0) continue;
            if (values.Count > 1) Warn(element, $"The query parameter '{key}' had {values.Count} values; only the first was kept. Add the others to the URL.");
            parameters[key] = Template(values[0], element);
        }
        if (Bool(props, "useParametersVariable"))
            Warn(element, "Mirth took the query parameters from a map variable. Switchboard sends the parameters listed on the destination; add them there.");
        if (Bool(props, "multipart")) Manual(element, "The sender posted multipart/form-data. Switchboard sends the message as the request body; build the multipart body in a transformer if the server needs it.");
        var binary = Bool(props, "dataTypeBinary");
        return new HttpDestination
        {
            Name = name,
            Url = url,
            Method = (Text(props, "method") ?? "post").ToUpperInvariant(),
            ContentType = Text(props, "contentType") is { Length: > 0 } ct ? ct : "application/hl7-v2",
            Headers = RequestHeaders(props, element, suffix),
            QueryParameters = parameters,
            Authentication = authentication,
            Username = authentication == HttpAuthentication.None ? null : Text(props, "username"),
            Password = authentication == HttpAuthentication.None ? null : Secret(Text(props, "password"), suffix, element),
            Proxy = proxy,
            Binary = binary,
            TimeoutSeconds = Seconds(props, "socketTimeout") ?? 30,
        };
    }

    private SoapDestination WebServiceSender(XElement? props, string name, string element, string suffix)
    {
        var location = Text(props, "locationURI") is { Length: > 0 } l ? l : null;
        var wsdl = Text(props, "wsdlUrl") ?? "";
        string url;
        if (location is not null)
        {
            url = Template(location, element);
        }
        else
        {
            url = Template(WsdlQuery().Replace(wsdl, ""), element);
            Warn(element, $"Mirth took the service address from the WSDL at {wsdl}. Switchboard does not read WSDLs; the address is now {url}. Check it against the WSDL's soap:address.");
        }

        var envelope = Text(props, "envelope") ?? "";
        string body;
        if (envelope.Trim().Length == 0)
        {
            body = "${messageXml}";
            Manual(element, "The sender had no envelope (Mirth built it from the WSDL at run time). Write the SOAP body in body, with ${message} where the message goes.");
        }
        else
        {
            // Mirth inserted the message as it was. Inside CDATA that is still right; elsewhere only XML content stays
            // well-formed, so other content is inserted escaped
            body = Cdata().Replace(envelope, c => c.Value.Replace(EncodedData, "${messageXml}", StringComparison.Ordinal))
                .Replace(EncodedData, _dataType == DataType.Xml ? "${messageXml}" : "${message}", StringComparison.Ordinal);
            if (Cdata().Matches(body).Any(c => Placeholder().Matches(c.Value).Any(p => p.Value != "${messageXml}")))
                Warn(element, "The envelope has ${...} values inside CDATA. Switchboard XML-escapes those values, so an & or < would appear escaped; move them out of the CDATA section.");
            body = Template(body, element);
        }
        var version = envelope.Contains(Soap12Namespace, StringComparison.Ordinal) ? SoapVersion.Soap12 : SoapVersion.Soap11;

        if (Bool(props, "useMtom") || props?.Element("attachmentNames")?.HasElements == true)
            Warn(element, "Mirth sent attachments (MTOM). Switchboard sends the envelope only; the attachments were left out.");
        if (Bool(props, "useHeadersVariable"))
            Warn(element, "Mirth took the HTTP headers from a map variable. Switchboard sends the headers listed on the destination; add them there.");
        if (Bool(props, "oneWay"))
            Info(element, "The operation is one-way. Switchboard waits for the HTTP reply either way; an empty 202 answer counts as delivered.");

        var authenticate = Bool(props, "useAuthentication");
        return new SoapDestination
        {
            Name = name,
            Url = url,
            Version = version,
            SoapAction = Text(props, "soapAction") is { Length: > 0 } action ? Template(action, element) : null,
            Body = body,
            Authentication = authenticate ? SoapAuthentication.Basic : SoapAuthentication.None,
            Username = authenticate ? Text(props, "username") : null,
            Password = authenticate ? Secret(Text(props, "password"), suffix, element) : null,
            Headers = RequestHeaders(props, element, suffix),
            TimeoutSeconds = Seconds(props, "socketTimeout") ?? 30,
        };
    }

    private Dictionary<string, string> RequestHeaders(XElement? props, string element, string suffix)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in HeaderEntries(props?.Element("headers")))
            headers[key] = IsCredentialHeader(key) ? HeaderSecret(key, value, suffix, element) : Template(value, element);
        return headers;
    }

    /// <summary>The entries of a Mirth map of headers or credentials: 3.x stores one string per key, 4.x a list of values.</summary>
    private static IEnumerable<KeyValuePair<string, string>> HeaderEntries(XElement? map)
    {
        foreach (var entry in map?.Elements("entry") ?? [])
        {
            var key = entry.Elements("string").FirstOrDefault()?.Value;
            var value = entry.Element("list") is { } list ? string.Join(",", list.Elements("string").Select(s => s.Value)) : entry.Elements("string").Skip(1).FirstOrDefault()?.Value;
            if (key is { Length: > 0 } && value is not null) yield return new(key, value);
        }
    }

    private DestinationDefinition? FileWriter(XElement? props, string name, string element, string suffix)
    {
        var scheme = (Text(props, "scheme") ?? "FILE").ToUpperInvariant();
        MessageTemplate(Text(props, "template"), element);
        if (Bool(props, "binary")) Warn(element, "The writer wrote binary data. Switchboard writes text in the configured encoding.");
        var fileName = Template(Text(props, "outputPattern") is { Length: > 0 } p ? p : "${messageId}.hl7", element);
        switch (scheme)
        {
            case "FILE":
                return new FileDestination
                {
                    Name = name,
                    Directory = Text(props, "host") ?? "",
                    FileName = fileName,
                    Append = Bool(props, "outputAppend"),
                    Encoding = Charset(props),
                };
            case "SFTP":
            {
                var (connection, directory) = Sftp(props, suffix, element);
                if (Bool(props, "outputAppend")) Warn(element, "Mirth appended to the remote file. Switchboard's SFTP writer writes one file per message.");
                return new SftpDestination { Name = name, Connection = connection, Directory = directory, FileName = fileName, Encoding = Charset(props) };
            }
            case "FTP":
            {
                var (connection, directory) = FtpConnection(props, suffix, element);
                if (Bool(props, "outputAppend")) Warn(element, "Mirth appended to the remote file. Switchboard's FTP writer writes one file per message.");
                return new FtpDestination { Name = name, Connection = connection, Directory = directory, FileName = fileName, Encoding = Charset(props) };
            }
            case "S3":
            {
                var (connection, prefix) = S3Connection(props, suffix, element);
                if (Bool(props, "outputAppend")) Warn(element, "Mirth appended to the object. S3 objects cannot be appended to; Switchboard writes one object per message.");
                return new S3Destination { Name = name, Connection = connection, Prefix = prefix, FileName = fileName, Encoding = Charset(props) };
            }
            case "SMB":
                return new FileDestination
                {
                    Name = name,
                    Directory = Unc(props, element),
                    FileName = fileName,
                    Append = Bool(props, "outputAppend"),
                    Encoding = Charset(props),
                };
            default:
                Manual(element, $"Switchboard writes to local and shared directories, SFTP, FTP and S3, not {scheme}; the destination was left out.");
                return null;
        }
    }

    private DatabaseDestination? DatabaseWriter(XElement? props, string name, string element, string suffix)
    {
        if (Bool(props, "useScript"))
        {
            Manual(element, "The writer runs JavaScript instead of SQL. Scripts in Switchboard have no database access; rewrite it as a parameterised statement. The destination was left out.");
            return null;
        }
        var (driver, connectionString) = Connection(props, suffix, element);
        if (driver is null) return null;

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        var unknown = new List<string>();
        // Mirth turns each ${...} into a JDBC parameter; Switchboard names them
        var statement = StatementParameter().Replace(Text(props, "query") ?? "", m =>
        {
            var key = m.Groups["key"].Value.Trim();
            string parameter, template;
            if (key == "message.messageId") (parameter, template) = ("messageId", "${messageId}");
            else if (key == "message.channelId") (parameter, template) = ("channelId", "${channelId}");
            else if (SimpleName().IsMatch(key)) (parameter, template) = (key, "${" + key + "}");
            else
            {
                unknown.Add("${" + key + "}");
                (parameter, template) = ($"p{parameters.Count + 1}", "${" + key + "}");
            }
            parameters[parameter] = template;
            return "@" + parameter;
        });
        if (unknown.Count > 0)
            Manual(element, $"{string.Join(", ", unknown.Distinct())} cannot be resolved by Switchboard. Put the value into channelMap in a transformer step and use ${{key}} in parameters.");
        return new DatabaseDestination { Name = name, Driver = driver.Value, ConnectionString = connectionString, Statement = statement, Parameters = parameters };
    }

    private ChannelDestination? ChannelWriter(XElement? props, string name, string element)
    {
        var target = Text(props, "channelId") ?? "none";
        if (target is "none" or "")
        {
            Warn(element, "The channel writer had no target channel; the destination was left out.");
            return null;
        }
        MessageTemplate(Text(props, "channelTemplate"), element);
        if (props?.Element("mapVariables")?.HasElements == true)
            Warn(element, "Mirth passed map variables to the target channel. Switchboard passes only the message; use router.routeMessage in a script or put the values into the message.");
        if (idsByMirthId.TryGetValue(target, out var channelId)) return new ChannelDestination { Name = name, ChannelId = channelId };
        Manual(element, $"The target channel {target} is not in this export. Set channelId to the id of the Switchboard channel that should receive the messages.");
        return new ChannelDestination { Name = name, ChannelId = target.ToLowerInvariant() };
    }

    private SmtpDestination SmtpSender(XElement? props, string name, string element, string suffix)
    {
        if (Text(props, "bcc") is { Length: > 0 }) Warn(element, "Blind copies (BCC) are not supported; the BCC addresses were left out.");
        if (props?.Element("attachments")?.HasElements == true)
            Warn(element, "Custom attachments were not converted. Set attachMessage to attach the message itself.");
        if (Bool(props, "html")) Info(element, "Mirth sent the body as HTML. Switchboard sends plain text.");
        var body = Text(props, "body");
        var security = (Text(props, "encryption") ?? "none").ToLowerInvariant() switch
        {
            "tls" => SmtpSecurity.StartTls,
            "ssl" => SmtpSecurity.SslOnConnect,
            _ => SmtpSecurity.None,
        };
        var authenticate = Bool(props, "authentication");
        return new SmtpDestination
        {
            Name = name,
            Host = Text(props, "smtpHost") ?? "",
            Port = int.TryParse(Text(props, "smtpPort"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) ? port : 25,
            Security = security,
            Username = authenticate && Text(props, "username") is { Length: > 0 } u ? u : null,
            Password = authenticate ? Secret(Text(props, "password"), suffix, element) : null,
            From = Template(Text(props, "from") ?? "", element),
            To = Template(Text(props, "to") ?? "", element),
            Cc = Text(props, "cc") is { Length: > 0 } cc ? Template(cc, element) : null,
            Subject = Template(Text(props, "subject") ?? "", element),
            Body = body is null or "" || body.Trim() == EncodedData ? null : Template(body, element),
            TimeoutSeconds = Seconds(props, "timeout") ?? 30,
        };
    }

    // ---------------------------------------------------------------- shared connector settings

    private QueueSettings Queue(XElement? props, string element)
    {
        var enabled = Bool(props, "queueEnabled");
        var sendFirst = Bool(props, "sendFirst");
        var retries = Int(props, "retryCount") ?? 0;
        var interval = Seconds(props, "retryIntervalMillis") ?? 10;
        if (Int(props, "threadCount") is > 1 and var threads)
            Info(element, $"Mirth sent with {threads} threads. Switchboard keeps one ordered queue per destination.");
        // Mirth only rotates with the queue switched on
        var rotate = Bool(props, "rotate") && enabled;

        if (!enabled)
        {
            if (retries == 0) return new QueueSettings { Mode = QueueMode.Never, RetryIntervalSeconds = interval };
            Info(element, $"Mirth retried {retries} times without a queue. Switchboard retries through the destination's queue ({retries + 1} attempts in all), so later messages wait behind a failing one.");
            return new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = interval, MaxRetries = retries + 1 };
        }
        if (retries > 0)
            Info(element, $"Mirth retried {retries} times before queueing. Switchboard queues on the first failure and retries from the queue until the message is delivered.");
        return new QueueSettings { Mode = sendFirst ? QueueMode.OnFailure : QueueMode.Always, RetryIntervalSeconds = interval, Rotate = rotate };
    }

    private (DatabaseDriver? Driver, string ConnectionString) Connection(XElement? props, string suffix, string element)
    {
        var password = Secret(Text(props, "password"), suffix, element);
        var jdbc = JdbcUrl.Convert(Text(props, "driver"), Text(props, "url"), Text(props, "username"), password);
        foreach (var note in jdbc.Notes) Warn(element, note);
        if (jdbc.Driver is null)
        {
            Manual(element, element.StartsWith("source", StringComparison.Ordinal)
                ? "The database is not supported, so the channel was not converted."
                : "The database is not supported; the destination was left out.");
            return (null, "");
        }
        if (jdbc.ConnectionString is null)
        {
            Manual(element, "Write the connection string by hand.");
            return (jdbc.Driver, "");
        }
        return (jdbc.Driver, jdbc.ConnectionString);
    }

    /// <summary>The File connector keeps host, port and path in one "host:port/path" field for remote schemes. Mirth
    /// reads it as a URI (sftp://host:port/path), so the path is absolute: "host/outgoing" means /outgoing, not ~/outgoing.</summary>
    private static (string Host, int Port, string Directory) RemoteAddress(XElement? props, int defaultPort)
    {
        var address = Text(props, "host") ?? "";
        var slash = address.IndexOf('/', StringComparison.Ordinal);
        var hostPort = slash >= 0 ? address[..slash] : address;
        var directory = slash >= 0 ? address[slash..] : ".";
        if (hostPort.LastIndexOf(':') is var colon and > 0 && int.TryParse(hostPort[(colon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p))
            return (hostPort[..colon], p, directory);
        return (hostPort, defaultPort, directory);
    }

    private (FtpConnection Connection, string Directory) FtpConnection(XElement? props, string suffix, string element)
    {
        var (host, port, directory) = RemoteAddress(props, 21);
        if (props?.Element("schemeProperties")?.Element("initialCommands")?.HasElements == true)
            Warn(element, "Mirth sent initial FTP commands after logging in. Switchboard does not; configure the server instead.");
        var anonymous = Bool(props, "anonymous");
        var connection = new FtpConnection
        {
            Host = host,
            Port = port == 21 ? 0 : port,
            Username = anonymous ? "anonymous" : Text(props, "username") ?? "",
            Password = anonymous ? null : Secret(Text(props, "password"), suffix, element),
            // Mirth's File connector defaults to passive mode
            Passive = Text(props, "passive") != "false",
        };
        Warn(element, "Mirth's FTP connection was unencrypted, and so is the converted one. Set connection.security to explicit or implicit if the server offers FTPS.");
        return (connection, directory);
    }

    /// <summary>For S3 the host field holds the bucket and, after the first slash, the key prefix.</summary>
    private (S3Connection Connection, string Prefix) S3Connection(XElement? props, string suffix, string element)
    {
        var address = (Text(props, "host") ?? "").Trim().Trim('/');
        var slash = address.IndexOf('/', StringComparison.Ordinal);
        var bucket = slash >= 0 ? address[..slash] : address;
        var prefix = slash >= 0 ? address[(slash + 1)..].Trim('/') : "";
        var scheme = props?.Element("schemeProperties");
        var defaultChain = Bool(scheme, "useDefaultCredentialProviderChain");
        if (Bool(scheme, "useTemporaryCredentials"))
            Warn(element, "Mirth requested temporary credentials from STS. Switchboard signs with the configured keys, or AWS_ACCESS_KEY_ID, AWS_SECRET_ACCESS_KEY and AWS_SESSION_TOKEN; set those.");
        if (scheme?.Element("customHeaders")?.HasElements == true)
            Warn(element, "Mirth sent custom headers with each S3 request. Switchboard does not.");
        if (defaultChain)
            Warn(element, "Mirth used the AWS default credential chain. Switchboard reads AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY from the environment, not instance roles or ~/.aws files; set them on the server.");
        var connection = new S3Connection
        {
            Bucket = bucket,
            Region = Text(scheme, "region") is { Length: > 0 } region ? region : null,
            AccessKeyId = defaultChain ? null : Text(props, "username") is { Length: > 0 } id ? id : null,
            SecretAccessKey = defaultChain ? null : Secret(Text(props, "password"), suffix, element),
        };
        return (connection, prefix.Length == 0 ? "" : prefix + "/");
    }

    private string S3Prefix(string moveTo, string bucket, string element)
    {
        var target = moveTo.Trim().Trim('/');
        if (target.StartsWith(bucket + "/", StringComparison.Ordinal)) return target[(bucket.Length + 1)..] + "/";
        Warn(element, $"Mirth moved read objects to '{moveTo}'. Switchboard moves them to a prefix in the same bucket; check source.moveTo.");
        return target + "/";
    }

    private string S3Aside(string prefix, string element)
    {
        var aside = prefix + "processed/";
        Warn(element, $"Mirth left read objects in place. Switchboard deletes or moves them after reading; they are now moved to {aside}.");
        return aside;
    }

    /// <summary>smb://server/share/path as the UNC path \\server\share\path. Switchboard opens it with the rights of the
    /// account it runs as; it has no SMB client of its own.</summary>
    private string Unc(XElement? props, string element)
    {
        var user = Text(props, "username");
        Warn(element, "Switchboard reads and writes SMB shares as ordinary folders: a UNC path on Windows, opened with the service account's rights, or a mounted share on Linux (change the directory to the mount point)."
            + (string.IsNullOrEmpty(user) ? "" : $" Mirth logged in as '{user}'; give the service account access instead. The password was not copied."));
        return Unc(Text(props, "host") ?? "");
    }

    private static string Unc(string address) =>
        @"\\" + string.Join('\\', address.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries));

    private (SftpConnection Connection, string Directory) Sftp(XElement? props, string suffix, string element)
    {
        var (host, port, directory) = RemoteAddress(props, 22);
        var scheme = props?.Element("schemeProperties");
        var keyAuth = Bool(scheme, "keyAuth");
        var checking = (Text(scheme, "hostKeyChecking") ?? "ask").ToLowerInvariant();
        if (checking == "no")
            Warn(element, "Mirth did not check the server's host key. trustAnyHostKey is set to keep that behaviour; pin hostKeyFingerprint before going live.");
        else
            Manual(element, "Set connection.hostKeyFingerprint to the server's SHA256 key fingerprint (ssh-keygen -l prints it). The first failed connection also names the key it saw.");

        var connection = new SftpConnection
        {
            Host = host,
            Port = port,
            Username = Text(props, "username") ?? "",
            Password = Secret(Text(props, "password"), suffix, element),
            PrivateKeyPath = keyAuth && Text(scheme, "keyFile") is { Length: > 0 } key ? key : null,
            PrivateKeyPassphrase = keyAuth ? Secret(Text(scheme, "passPhrase"), suffix + "_KEY", element) : null,
            TrustAnyHostKey = checking == "no",
        };
        return (connection, directory);
    }

    private int? PollSeconds(XElement? props, string element)
    {
        var poll = props?.Element("pollConnectorProperties");
        if (poll is null) return null;
        if (Text(poll, "pollingType") is { } type && type != "INTERVAL")
            Warn(element, $"Mirth polled on a schedule ({type.ToLowerInvariant()}). Switchboard polls at a fixed interval; pollSeconds keeps Mirth's interval setting.");
        return Seconds(poll, "pollingFrequency");
    }

    private int Port(string? text, string element)
    {
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)) return port;
        Manual(element, $"The port '{text}' is not a number (Mirth variables are not converted). Set the port.");
        return 0;
    }

    private void MessageTemplate(string? template, string element)
    {
        if (template is null || template.Trim() is "" or EncodedData) return;
        Manual(element, $"Mirth sent a custom template ({Shorten(template)}) instead of the encoded message. Build that content in the destination transformer and assign it to tmp.");
    }

    private static bool IsMllp(XElement? props)
    {
        var mode = props?.Element("transmissionModeProperties");
        return mode is null
            || Text(mode, "pluginPointName") == "MLLP"
            || (mode.Attribute("class")?.Value.Contains("MLLPMode", StringComparison.Ordinal) ?? false);
    }

    private static string ModeName(XElement? props) =>
        Text(props?.Element("transmissionModeProperties"), "pluginPointName") is { Length: > 0 } name ? name : "frame";

    /// <summary>MLLP with the standard bytes stays MLLP. Frame mode ("Basic"), or MLLP with other bytes, becomes custom
    /// framing; frame mode without an end byte reads until the peer closes or pauses, which is raw framing.</summary>
    private (TcpFraming Framing, string? Start, string? End) TcpFramingOf(XElement? props, string element)
    {
        var mode = props?.Element("transmissionModeProperties");
        var start = Text(mode, "startOfMessageBytes")?.Trim() ?? "";
        var end = Text(mode, "endOfMessageBytes")?.Trim() ?? "";
        if (IsMllp(props))
        {
            if (Bool(mode, "useMLLPv2"))
                Warn(element, "Mirth used MLLP release 2 (commit acknowledgements). Switchboard uses standard MLLP framing.");
            var standard = (start.Length == 0 || start.Equals("0B", StringComparison.OrdinalIgnoreCase)) && (end.Length == 0 || end.Equals("1C0D", StringComparison.OrdinalIgnoreCase));
            if (standard) return (TcpFraming.Mllp, null, null);
            Info(element, $"Mirth used MLLP with the frame bytes {start} ... {end}; they are kept as custom framing.");
            return (TcpFraming.Custom, start, end);
        }
        if (end.Length == 0)
        {
            Info(element, $"The {ModeName(props)} transmission mode has no end-of-message bytes, so a message ends when the peer closes the connection or pauses for rawPauseMilliseconds (1 s).");
            return (TcpFraming.Raw, null, null);
        }
        return (TcpFraming.Custom, start.Length > 0 ? start : null, end);
    }

    private static string Shorten(string text)
    {
        var flat = text.ReplaceLineEndings(" ").Trim();
        return flat.Length > 60 ? flat[..57] + "..." : flat;
    }

    // a column in an update statement: ${id}; quotes around it are dropped because the value becomes a parameter
    [GeneratedRegex(@"'?\$\{([A-Za-z_][\w]*)\}'?")]
    private static partial Regex RowParameters();

    [GeneratedRegex(@"'?\$\{(?<key>[^}]+)\}'?")]
    private static partial Regex StatementParameter();

    [GeneratedRegex(@"\?wsdl$", RegexOptions.IgnoreCase)]
    private static partial Regex WsdlQuery();

    [GeneratedRegex(@"<!\[CDATA\[.*?\]\]>", RegexOptions.Singleline)]
    private static partial Regex Cdata();

    // characters a source path cannot hold
    [GeneratedRegex(@"[^A-Za-z0-9/_-]+")]
    private static partial Regex PathSegment();
}
