using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

internal sealed partial class MirthChannelConverter
{
    private const string EncodedData = "${message.encodedData}";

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
            case "File Reader": return FileReader(props, element);
            case "Database Reader": return DatabaseReader(props, element);
            case "Channel Reader": return new ChannelSource();
            case "JavaScript Reader":
                return new ScriptSource
                {
                    Code = Script(Text(props, "script") ?? "", element),
                    PollSeconds = PollSeconds(props, element) ?? 10,
                };
            default:
                Manual(element, $"Switchboard has no {transport} source, so the channel was not converted. Sources available: MLLP, HTTP, file, SFTP, FTP, S3, database, channel and JavaScript.");
                return null;
        }
    }

    private MllpSource? TcpListener(XElement? props, string element)
    {
        if (!IsMllp(props))
        {
            Manual(element, $"The listener uses the {ModeName(props)} transmission mode. Switchboard listens with MLLP only, so the channel was not converted.");
            return null;
        }
        if (Text(props, "serverMode") == "false")
        {
            Manual(element, "The listener connects out to the sender (client mode). Switchboard only accepts connections, so the channel was not converted.");
            return null;
        }
        MllpFraming(props, element);
        var listener = props?.Element("listenerConnectorProperties");
        var source = new MllpSource
        {
            Host = Text(listener, "host") is { Length: > 0 } host && !host.Contains("${", StringComparison.Ordinal) ? host : "0.0.0.0",
            Port = Port(Text(listener, "port"), element),
            Encoding = Charset(props),
            MaxConnections = Int(props, "maxConnections") is > 0 and var max ? max : 100,
            IdleTimeoutSeconds = Seconds(props, "receiveTimeout", 0) ?? 0,
        };
        if (Text(listener, "host")?.Contains("${", StringComparison.Ordinal) == true)
            Warn(element, $"The listener address {Text(listener, "host")} is a Mirth variable; Switchboard listens on 0.0.0.0.");
        return source;
    }

    private HttpSource HttpListener(XElement? props, string element)
    {
        var listener = props?.Element("listenerConnectorProperties");
        var path = (Text(props, "contextPath") ?? "").Trim().Trim('/');
        if (path.Length == 0)
        {
            path = id;
            Warn(element, $"The listener had no context path; it is served at /in/{path}.");
        }
        Info(element, $"Switchboard serves HTTP sources on its own port under /in/{path}, not on port {Text(listener, "port")}. Point the senders at the new address.");
        var auth = props?.Element("pluginProperties")?.Elements().FirstOrDefault(e => e.Name.LocalName.Contains("HttpAuth", StringComparison.Ordinal) && !e.Name.LocalName.Contains("None", StringComparison.Ordinal));
        if (auth is not null)
            Manual(element, $"The listener required authentication ({auth.Name.LocalName}). Set apiKey (sent as X-Api-Key) and give the key to the senders.");
        return new HttpSource
        {
            Path = path,
            ResponseContentType = Text(props, "responseContentType") is { Length: > 0 } ct ? ct : "text/plain",
        };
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
            "TCP Sender" => TcpSender(props, name, element),
            "HTTP Sender" => HttpSender(props, name, element, suffix),
            "File Writer" => FileWriter(props, name, element, suffix),
            "Database Writer" => DatabaseWriter(props, name, element, suffix),
            "Channel Writer" => ChannelWriter(props, name, element),
            "SMTP Sender" => SmtpSender(props, name, element, suffix),
            "JavaScript Writer" => new ScriptDestination { Name = name, Code = Script(Text(props, "script") ?? "", element) },
            _ => null,
        };
        if (destination is null)
        {
            // the known connectors that can still be left out (raw TCP, WebDAV, an unsupported database) have said why
            if (transport is not ("TCP Sender" or "File Writer" or "Database Writer" or "Channel Writer"))
                Manual(element, $"Switchboard has no {transport} destination; it was left out. Destinations available: MLLP, HTTP, file, SFTP, FTP, S3, database, e-mail, channel and JavaScript.");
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
        };
    }

    private MllpDestination? TcpSender(XElement? props, string name, string element)
    {
        if (!IsMllp(props))
        {
            Manual(element, $"The sender uses the {ModeName(props)} transmission mode. Switchboard sends with MLLP only; the destination was left out.");
            return null;
        }
        MllpFraming(props, element);
        MessageTemplate(Text(props, "template"), element);
        var host = Text(props, "remoteAddress") ?? "";
        if (host.Contains("${", StringComparison.Ordinal)) Warn(element, $"The remote address {host} is a Mirth variable; replace it with the host name.");
        return new MllpDestination
        {
            Name = name,
            Host = host,
            Port = Port(Text(props, "remotePort"), element),
            Encoding = Charset(props),
            RequireAck = !Bool(props, "ignoreResponse"),
            KeepConnectionOpen = Bool(props, "keepConnectionOpen"),
            TimeoutSeconds = Seconds(props, "responseTimeout") ?? 30,
        };
    }

    private HttpDestination HttpSender(XElement? props, string name, string element, string suffix)
    {
        var url = Template(Text(props, "host") ?? "", element);
        MessageTemplate(Text(props, "content"), element);
        if (Bool(props, "useAuthentication"))
            Manual(element, $"The sender used {Text(props, "authenticationType") ?? "HTTP"} authentication. Add an Authorization header with the credentials from ${{env:NAME}}.");
        if (Bool(props, "useProxyServer")) Warn(element, "The sender used a proxy server. Configure the proxy for the Switchboard process (HTTPS_PROXY).");
        if (props?.Element("parameters")?.HasElements == true)
            Warn(element, "Query parameters were not converted. Add them to the URL.");
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in props?.Element("headers")?.Elements("entry") ?? [])
        {
            var key = entry.Elements("string").FirstOrDefault()?.Value;
            // 3.x stores one string per header, 4.x a list of values
            var value = entry.Element("list") is { } list ? string.Join(",", list.Elements("string").Select(s => s.Value)) : entry.Elements("string").Skip(1).FirstOrDefault()?.Value;
            if (key is { Length: > 0 } && value is not null) headers[key] = IsCredentialHeader(key) ? HeaderSecret(key, value, suffix, element) : Template(value, element);
        }
        return new HttpDestination
        {
            Name = name,
            Url = url,
            Method = (Text(props, "method") ?? "post").ToUpperInvariant(),
            ContentType = Text(props, "contentType") is { Length: > 0 } ct ? ct : "application/hl7-v2",
            Headers = headers,
            TimeoutSeconds = Seconds(props, "socketTimeout") ?? 30,
        };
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
        if (Bool(props, "rotate"))
            Info(element, "Mirth rotated failed messages to the back of the queue. Switchboard keeps strict order and retries the first message until it succeeds.");

        if (!enabled)
        {
            if (retries == 0) return new QueueSettings { Mode = QueueMode.Never, RetryIntervalSeconds = interval };
            Info(element, $"Mirth retried {retries} times without a queue. Switchboard retries through the destination's queue ({retries + 1} attempts in all), so later messages wait behind a failing one.");
            return new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = interval, MaxRetries = retries + 1 };
        }
        if (retries > 0)
            Info(element, $"Mirth retried {retries} times before queueing. Switchboard queues on the first failure and retries from the queue until the message is delivered.");
        return new QueueSettings { Mode = sendFirst ? QueueMode.OnFailure : QueueMode.Always, RetryIntervalSeconds = interval };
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

    private void MllpFraming(XElement? props, string element)
    {
        var mode = props?.Element("transmissionModeProperties");
        if (Bool(mode, "useMLLPv2"))
            Warn(element, "Mirth used MLLP release 2 (commit acknowledgements). Switchboard uses standard MLLP framing.");
        var start = Text(mode, "startOfMessageBytes");
        var end = Text(mode, "endOfMessageBytes");
        if ((start is not null && !start.Equals("0B", StringComparison.OrdinalIgnoreCase)) || (end is not null && !end.Equals("1C0D", StringComparison.OrdinalIgnoreCase)))
            Warn(element, $"Mirth used non-standard frame bytes ({start} ... {end}). Switchboard uses 0B ... 1C0D.");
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
}
