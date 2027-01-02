using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

/// <summary>Converts one Mirth <c>&lt;channel&gt;</c> element. One instance per channel; it collects the findings as it goes.</summary>
/// <param name="configKeys">Keys of the configuration map in the same export: ${key} in a connector setting becomes ${cfg:key}.</param>
internal sealed partial class MirthChannelConverter(XElement channel, string id, IReadOnlyDictionary<string, string> idsByMirthId, IReadOnlySet<string>? configKeys = null)
{
    private readonly List<ImportFinding> _findings = [];
    private DataType _dataType = DataType.Hl7v2;

    public ImportedChannel Convert()
    {
        var name = Text(channel, "name") is { Length: > 0 } n ? n : id;
        var mirthId = Text(channel, "id") ?? "";
        var sourceConnector = channel.Element("sourceConnector")!;

        _dataType = DataTypeOf(Text(sourceConnector.Element("transformer"), "inboundDataType"), "channel");
        var sourceOutbound = Text(sourceConnector.Element("transformer"), "outboundDataType");
        if (sourceOutbound is not null && !string.Equals(sourceOutbound, Text(sourceConnector.Element("transformer"), "inboundDataType"), StringComparison.OrdinalIgnoreCase))
            Warn("source transformer", $"Mirth converted the message from {Text(sourceConnector.Element("transformer"), "inboundDataType")} to {sourceOutbound} in the source transformer. Switchboard keeps the channel's data type until a destination sets outboundDataType; check the destinations.");

        // everything is converted even when the source cannot be, so the report shows the whole job
        var source = ConvertSource(sourceConnector);
        var delimited = _dataType == DataType.Delimited ? DelimitedOf(sourceConnector.Element("transformer")?.Element("inboundProperties")) : null;
        if (_dataType == DataType.X12) X12Of(sourceConnector.Element("transformer")?.Element("inboundProperties"));
        if (source is not null && BatchOf(sourceConnector, source is FileSource or SftpSource) is { } batch)
            source = source switch
            {
                FileSource file => file with { Batch = batch, SplitBatch = false },
                SftpSource sftp => sftp with { Batch = batch, SplitBatch = false },
                _ => source with { Batch = batch },
            };
        var filter = ConvertFilter(sourceConnector.Element("filter"), "source");
        var transformer = ConvertSteps(sourceConnector.Element("transformer"), "source transformer");
        var destinationNames = DestinationNames();
        var destinations = channel.Element("destinationConnectors")?.Elements("connector")
            .Select(c => ConvertDestination(c, destinationNames[c]))
            .OfType<DestinationDefinition>()
            .ToList() ?? [];
        var deploy = ChannelScript("deployScript", "deploy script");
        var undeploy = ChannelScript("undeployScript", "undeploy script");
        var preprocessor = ChannelScript("preprocessingScript", "preprocessor");
        var postprocessor = ChannelScript("postprocessingScript", "postprocessor");
        if (source is not null)
            (source, postprocessor) = ApplyResponse(sourceConnector, source, destinationNames, postprocessor);
        if (source is not null && _dataType == DataType.Hl7v2 && source.Response != ResponseMode.None
            && AckOf(sourceConnector.Element("transformer")?.Element("inboundProperties")) is { } ack)
            source = source with { Ack = ack };
        var validation = source is not null && _dataType == DataType.Hl7v2 ? ValidationOf(sourceConnector.Element("transformer")?.Element("inboundProperties"), source.Response) : null;
        var metadata = Metadata();
        var storage = Storage();
        var initialState = ChannelProperties();
        var attachments = AttachmentsOf(storage.StoreContent);
        var threads = ProcessingThreads(sourceConnector);

        var definition = source is null ? null : new ChannelDefinition
        {
            Id = id,
            Name = name,
            Description = Text(channel, "description") is { Length: > 0 } d ? d : null,
            Enabled = Enabled(),
            DataType = _dataType,
            Delimited = delimited,
            Hl7Validation = validation,
            Source = source,
            Filter = filter,
            Transformer = transformer,
            Destinations = destinations,
            DeployScript = deploy,
            UndeployScript = undeploy,
            Preprocessor = preprocessor,
            Postprocessor = postprocessor,
            Metadata = metadata,
            Storage = storage,
            Attachments = attachments,
            ProcessingThreads = threads,
            InitialState = initialState,
        };

        return new ImportedChannel { MirthId = mirthId, Name = name, Id = id, Definition = definition, Findings = _findings };
    }

    // ---------------------------------------------------------------- channel level

    private bool Enabled()
    {
        // 3.5 and later keep the flag in exportData; older exports have it on the channel itself
        var flag = Text(channel.Element("exportData")?.Element("metadata"), "enabled") ?? Text(channel, "enabled");
        return !string.Equals(flag, "false", StringComparison.OrdinalIgnoreCase);
    }

    private ChannelInitialState ChannelProperties()
    {
        var props = channel.Element("properties");
        var initial = Text(props, "initialState") switch
        {
            "STOPPED" => ChannelInitialState.Stopped,
            "PAUSED" => ChannelInitialState.Paused,
            _ => ChannelInitialState.Started,
        };
        if (Bool(props, "encryptData"))
            Warn("channel", "Mirth encrypted this channel's stored messages. Switchboard does not encrypt the message store; use disk encryption, or set storage.storeContent to false.");
        return initial;
    }

    /// <summary>
    /// Mirth's attachment handler. A regular expression (Mirth keeps one or more under regex.pattern or regex.exp keys,
    /// with a media type under regex.mimetype) becomes the regex handler; "Entire Message" becomes a pattern that takes
    /// the whole message. JavaScript and custom handlers have no equivalent; dicom channels extract the object on their own.
    /// </summary>
    private AttachmentSettings? AttachmentsOf(bool storeContent)
    {
        var props = channel.Element("properties")?.Element("attachmentProperties");
        var type = Text(props, "type");
        if (type is null or "None") return null;
        const string element = "attachments";
        if (_dataType == DataType.Dicom)
        {
            Info(element, $"Mirth extracted attachments ({type}). A dicom channel always keeps the object as an attachment, so no handler is set.");
            return null;
        }
        if (!storeContent)
        {
            Info(element, $"Mirth extracted attachments ({type}), but the channel stores no content, so Switchboard has nothing to extract.");
            return null;
        }
        var entries = props?.Element("properties")?.Elements("entry")
            .Select(e => e.Elements().ToList()).Where(p => p.Count >= 2)
            .Select(p => (Key: p[0].Value, Value: p[1].Value)).ToList() ?? [];
        var mime = entries.FirstOrDefault(e => e.Key.StartsWith("regex.mimetype", StringComparison.OrdinalIgnoreCase)).Value;
        var mimeType = string.IsNullOrWhiteSpace(mime) ? null : mime.Trim();
        switch (type)
        {
            case "Regex":
                var patterns = entries.Where(e => (e.Key.StartsWith("regex.pattern", StringComparison.OrdinalIgnoreCase) || e.Key.StartsWith("regex.exp", StringComparison.OrdinalIgnoreCase))
                    && e.Value.Length > 0).Select(e => e.Value).ToList();
                if (patterns.Count == 0)
                {
                    Manual(element, "Mirth extracted attachments with a regular expression the export does not hold. Set attachments.pattern by hand.");
                    return null;
                }
                if (patterns.Count > 1)
                    Warn(element, $"Mirth used {patterns.Count} regular expressions; only the first was converted. Combine them into one pattern with |.");
                if (entries.Any(e => e.Key.StartsWith("regex.replace", StringComparison.OrdinalIgnoreCase) && e.Value.Length > 0))
                    Warn(element, "Mirth replaced text in the extracted content; Switchboard stores and puts it back unchanged.");
                Info(element, "The attachment handler was converted. Mirth's pattern is a Java regular expression; check it still matches.");
                return new AttachmentSettings { Type = AttachmentHandler.Regex, Pattern = patterns[0], MimeType = mimeType };
            case "Entire Message":
                Info(element, "Mirth stored the entire message as an attachment. The regex handler does the same with a pattern that matches the whole message.");
                return new AttachmentSettings { Type = AttachmentHandler.Regex, Pattern = @"^[\s\S]+$", MimeType = mimeType };
            default:
                Manual(element, $"Mirth extracted attachments with a {type} handler, which Switchboard does not have. Use the regex, hl7 (OBX-5 of type ED) or json handler.");
                return null;
        }
    }

    /// <summary>Mirth's maximum processing threads for the source.</summary>
    private int? ProcessingThreads(XElement sourceConnector)
    {
        var threads = Int(sourceConnector.Element("properties")?.Element("sourceConnectorProperties"), "processingThreads");
        if (threads is not > 1) return null;
        Info("source", $"Mirth processed up to {threads} messages at once; so does Switchboard (processingThreads). Messages can then finish out of order.");
        return Math.Min(threads.Value, 64);
    }
    private string? ChannelScript(string element, string label)
    {
        var code = Text(channel, element);
        if (code is null || IsNoOp(code)) return null;
        return Script(code, label);
    }

    private IReadOnlyList<MetadataColumn> Metadata()
    {
        var columns = new List<MetadataColumn>();
        foreach (var column in channel.Element("properties")?.Element("metaDataColumns")?.Elements("metaDataColumn") ?? [])
        {
            var mapping = Text(column, "mappingName") ?? "";
            var name = Text(column, "name") ?? mapping;
            // SOURCE and TYPE are Mirth's defaults; Switchboard stores the message type and source with every message anyway
            if (mapping is "mirth_source" or "mirth_type") continue;
            var columnName = ColumnName(name);
            if (columnName is null || mapping.Length == 0)
            {
                Warn($"metadata column '{name}'", "The column name or mapping could not be converted; add it to metadata by hand.");
                continue;
            }
            columns.Add(new MetadataColumn { Name = columnName, Field = "${" + mapping + "}" });
        }
        return columns;
    }

    private StorageSettings Storage()
    {
        var storage = new StorageSettings();
        var mode = Text(channel.Element("properties"), "messageStorageMode");
        if (mode is "METADATA" or "DISABLED")
        {
            storage = storage with { StoreContent = false };
            if (mode == "DISABLED")
                Info("storage", "Mirth stored nothing for this channel. Switchboard always keeps metadata (status, type, timings); content is switched off.");
        }
        var pruning = channel.Element("exportData")?.Element("metadata")?.Element("pruningSettings");
        if (pruning is not null)
        {
            var metadataDays = Int(pruning, "pruneMetaDataDays");
            var contentDays = Int(pruning, "pruneContentDays");
            storage = storage with { RetainDays = metadataDays ?? 0 };
            if (metadataDays is null) Info("storage", "Mirth kept this channel's messages indefinitely, so storage.retainDays is 0.");
            if (contentDays is { } c && c > 0 && c < (metadataDays ?? int.MaxValue) && storage.StoreContent)
                storage = storage with { RetainContentDays = c };
            // Mirth skips failed messages when pruning unless told otherwise
            if (string.Equals(Text(pruning, "pruneErroredMessages"), "false", StringComparison.OrdinalIgnoreCase) && storage.RetainDays > 0)
                storage = storage with { KeepErrors = true };
            if (string.Equals(Text(pruning, "archiveEnabled"), "true", StringComparison.OrdinalIgnoreCase))
                Info("storage", "Mirth archived this channel's messages before pruning them. Switchboard has no archiver; back up data/messages.db or export messages before they reach storage.retainDays.");
        }
        return storage;
    }

    private Dictionary<XElement, string> DestinationNames()
    {
        var names = new Dictionary<XElement, string>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in channel.Element("destinationConnectors")?.Elements("connector") ?? [])
        {
            var baseName = Text(c, "name") is { Length: > 0 } n ? n : $"destination {Text(c, "metaDataId")}";
            var name = baseName;
            for (var i = 2; !used.Add(name); i++) name = $"{baseName} {i}";
            if (name != baseName) Warn($"destination '{baseName}'", $"Another destination has the same name; this one is called '{name}'.");
            names[c] = name;
        }
        return names;
    }

    // ---------------------------------------------------------------- responses

    private (SourceDefinition Source, string? Postprocessor) ApplyResponse(XElement connector, SourceDefinition source, Dictionary<XElement, string> destinations, string? postprocessor)
    {
        if (source is not (MllpSource or WebSource)) return (source, postprocessor);
        var props = connector.Element("properties")?.Element("sourceConnectorProperties");
        var variable = Text(props, "responseVariable") ?? "";
        var afterProcessing = !string.Equals(Text(props, "respondAfterProcessing"), "false", StringComparison.OrdinalIgnoreCase);
        const string element = "source response";

        if (variable == "None") return (source with { Response = ResponseMode.None }, postprocessor);
        if (!afterProcessing || variable.Contains("Before processing", StringComparison.OrdinalIgnoreCase))
        {
            if (!variable.StartsWith("Auto-generate", StringComparison.OrdinalIgnoreCase) && variable.Length > 0)
                Warn(element, $"Mirth answered from '{variable}' without waiting for processing. Switchboard cannot do both; the sender now gets an ACK as soon as the message is stored.");
            return (source with { Response = ResponseMode.OnReceive }, postprocessor);
        }
        if (variable.Contains("After source transformer", StringComparison.OrdinalIgnoreCase))
        {
            Info(element, "Mirth acknowledged after the source transformer. Switchboard acknowledges after every destination has been sent or queued, and answers AE if one failed.");
            return (source with { Response = ResponseMode.AfterProcessing }, postprocessor);
        }
        if (variable.Length == 0 || variable.StartsWith("Auto-generate", StringComparison.OrdinalIgnoreCase))
            return (source with { Response = ResponseMode.AfterProcessing }, postprocessor);
        if (variable == "Postprocessor")
        {
            if (postprocessor is null) Warn(element, "Mirth responded from the postprocessor, but it has no code. Add a postprocessor that returns the response, or change respondFrom.");
            return (source with { Response = ResponseMode.AfterProcessing, RespondFrom = "postprocessor" }, postprocessor);
        }
        if (DestinationReference().Match(variable) is { Success: true } d)
        {
            var target = destinations.FirstOrDefault(kv => Text(kv.Key, "metaDataId") == d.Groups[1].Value).Value;
            if (target is not null) return (source with { Response = ResponseMode.AfterProcessing, RespondFrom = target }, postprocessor);
            Warn(element, $"Mirth responded from destination {d.Groups[1].Value}, which is not in the export. The channel now sends a generated ACK.");
            return (source with { Response = ResponseMode.AfterProcessing }, postprocessor);
        }
        // any other value is a response map key set by a script
        if (postprocessor is null)
        {
            Info(element, $"Mirth responded with the response map entry '{variable}'. A postprocessor that returns it was added, and respondFrom is 'postprocessor'.");
            return (source with { Response = ResponseMode.AfterProcessing, RespondFrom = "postprocessor" }, $"return responseMap.get({E4xRewriter.Quote(variable)});");
        }
        Manual(element, $"Mirth responded with the response map entry '{variable}'. Return responseMap.get('{variable}') from the postprocessor and set respondFrom to 'postprocessor'.");
        return (source with { Response = ResponseMode.AfterProcessing }, postprocessor);
    }

    // ---------------------------------------------------------------- scripts

    /// <summary>Rewrites what can be rewritten and records what a person still has to look at.</summary>
    private string Script(string code, string element)
    {
        var result = E4xRewriter.Rewrite(code);
        if (result.Rewrites > 0)
            Info(element, $"{result.Rewrites} E4X expression{(result.Rewrites == 1 ? " was" : "s were")} rewritten to Switchboard's API (msg.get, msg.set, msg.count or map calls). Review the script.");
        if (result.E4xLines.Count > 0)
        {
            var shown = string.Join("; ", result.E4xLines.Take(5).Select(l => $"line {l.Line}: {l.Text}"));
            var more = result.E4xLines.Count > 5 ? $" and {result.E4xLines.Count - 5} more" : "";
            Manual(element, $"Uses E4X, which Switchboard does not support. Rewrite with msg.get(path), msg.set(path, value) and msg.segments(name): {shown}{more}.");
        }
        if (result.MirthApis.Count > 0)
            Manual(element, $"Uses {string.Join(", ", result.MirthApis)}, which Switchboard's sandbox does not provide. Replace {(result.MirthApis.Count == 1 ? "it" : "them")} with a connector, a step or a code template.");
        return InIterator(result.Code);
    }

    /// <summary>Inside a converted HL7 iterator the index is a variable counted the way Switchboard's HL7 paths count,
    /// from 1, while Mirth scripts (and the rewritten <c>msg.get('OBX[' + (i + 1) + ']-5')</c>) expect it from 0. The
    /// script starts by counting it from 0 again, on its first line so error line numbers stay the same.</summary>
    private string InIterator(string code)
    {
        if (_dataType != DataType.Hl7v2) return code;
        var used = IndexVariables.Where(v => Regex.IsMatch(code, @"(?<![\w$.])" + Regex.Escape(v) + @"(?![\w$])")).ToList();
        return used.Count == 0 ? code : string.Concat(used.Select(v => $"{v} -= 1; ")) + "/* Mirth counted iterations from 0 */ " + code;
    }

    // a script that is only comments and "return" does nothing, whatever Mirth filled it with
    internal static bool IsNoOp(string code)
    {
        var stripped = Comments().Replace(code, "");
        stripped = Whitespace().Replace(stripped, "");
        return stripped is "" or "return;" or "return" or "returnmessage;" or "returnmessage";
    }

    // ---------------------------------------------------------------- templates and secrets

    /// <summary>Translates Mirth's ${...} variables in a connector setting to Switchboard placeholders.</summary>
    private string Template(string value, string element)
    {
        var unknown = new List<string>();
        var converted = Placeholder().Replace(value, m =>
        {
            var key = m.Groups[1].Value.Trim();
            if (key == "message.messageId") return "${messageId}";
            if (key == "message.channelId") return "${channelId}";
            if (key is "channelName" or "originalFilename") return m.Value;
            if (key == "UUID") return "${uuid}";
            if (configKeys?.Contains(key) == true) return "${cfg:" + key + "}";
            if (DateFormat().Match(key) is { Success: true } date) return "${date:" + JavaDateFormat(date.Groups[2].Value) + "}";
            if (MapsGet().Match(key) is { Success: true } map) return "${" + map.Groups[2].Value + "}";
            if (SimpleName().IsMatch(key)) return m.Value;
            unknown.Add(m.Value);
            return m.Value;
        });
        if (unknown.Count > 0)
            Warn(element, $"{string.Join(", ", unknown.Distinct())} {(unknown.Count == 1 ? "has" : "have")} no Switchboard equivalent. Use an HL7 path (${{PID-3.1}}), a map key, ${{messageId}}, ${{date:format}} or ${{env:NAME}}.");
        return converted;
    }

    /// <summary>Replaces a password from the export with an environment variable reference and asks for it.</summary>
    private string? Secret(string? password, string suffix, string element)
    {
        if (string.IsNullOrEmpty(password)) return null;
        if (password.StartsWith("${", StringComparison.Ordinal))
        {
            Warn(element, $"The password refers to the Mirth variable {password}. Set it as ${{env:NAME}}.");
            return password;
        }
        var name = EnvName($"{id}_{suffix}_PASSWORD");
        Warn(element, $"The password was not copied into the channel file. Set the environment variable {name} on the Switchboard server.");
        return "${env:" + name + "}";
    }

    /// <summary>A literal credential in an HTTP header (a Basic or Bearer value, an API key) is a password by another
    /// name: it is moved to an environment variable like one. Values that are already variables are translated.</summary>
    private string HeaderSecret(string header, string value, string suffix, string element)
    {
        if (value.Contains("${", StringComparison.Ordinal)) return Template(value, element);
        var name = EnvName($"{id}_{suffix}_{header}");
        Warn(element, $"The {header} header was not copied into the channel file. Set the environment variable {name} on the Switchboard server to its full value.");
        return "${env:" + name + "}";
    }

    private static bool IsCredentialHeader(string header) => CredentialHeader().IsMatch(header);

    private static string EnvName(string text) => NonEnv().Replace(text.ToUpperInvariant(), "_").Trim('_');

    // Java SimpleDateFormat and .NET agree on yyyy, MM, dd, HH, mm and ss; milliseconds and AM/PM differ
    private static string JavaDateFormat(string format) => format.Replace("SSS", "fff", StringComparison.Ordinal).Replace("a", "tt", StringComparison.Ordinal);

    // ---------------------------------------------------------------- data types

    private DataType DataTypeOf(string? mirth, string element)
    {
        switch (mirth?.ToUpperInvariant())
        {
            case null or "" or "HL7V2": return DataType.Hl7v2;
            case "JSON": return DataType.Json;
            case "XML": return DataType.Xml;
            case "RAW": return DataType.Raw;
            case "DELIMITED": return DataType.Delimited;
            case "EDI/X12" or "X12": return DataType.X12;
            case "DICOM":
                Warn(element, "Mirth presented DICOM objects as XML (elements such as tag00100020). Switchboard's dicom messages are JSON: patientId, studyInstanceUid, modality and tags.<Keyword>, e.g. tags.InstitutionName. Rewrite filters and steps that read DICOM attributes.");
                return DataType.Dicom;
            default:
                Warn(element, $"Switchboard has no {mirth} data type; raw is used. Parse the text in a script step.");
                return DataType.Raw;
        }
    }

    // ---------------------------------------------------------------- findings and XML helpers

    private void Info(string element, string message) => _findings.Add(new(FindingLevel.Info, element, message));
    private void Warn(string element, string message) => _findings.Add(new(FindingLevel.Warning, element, message));
    private void Manual(string element, string message) => _findings.Add(new(FindingLevel.Manual, element, message));

    private static string? Text(XElement? parent, string name) => parent?.Element(name)?.Value;

    private static bool Bool(XElement? parent, string name) => string.Equals(Text(parent, name), "true", StringComparison.OrdinalIgnoreCase);

    private static int? Int(XElement? parent, string name) =>
        int.TryParse(Text(parent, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : null;

    /// <summary>A millisecond setting as whole seconds, at least <paramref name="min"/>.</summary>
    private static int? Seconds(XElement? parent, string name, int min = 1) =>
        Int(parent, name) is { } ms ? Math.Max(min, (int)Math.Ceiling(ms / 1000.0)) : null;

    private static string Charset(XElement? props)
    {
        var charset = Text(props, "charsetEncoding");
        return charset is null or "" or "DEFAULT_ENCODING" ? "utf-8" : charset.ToLowerInvariant();
    }

    private static string? ColumnName(string name)
    {
        var sb = new StringBuilder();
        foreach (var c in name.ToLowerInvariant())
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_') sb.Append(c);
            else if (sb.Length > 0 && sb[^1] != '_') sb.Append('_');
        }
        var text = sb.ToString().Trim('_');
        if (text.Length == 0 || !char.IsAsciiLetter(text[0])) return null;
        return text.Length > 32 ? text[..32] : text;
    }

    [GeneratedRegex(@"^d(\d+)$")]
    private static partial Regex DestinationReference();

    [GeneratedRegex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^date\.get\(\s*(['""])(.+?)\1\s*\)$")]
    private static partial Regex DateFormat();

    [GeneratedRegex(@"^maps\.get\(\s*(['""])([\w.-]+)\1\s*\)$")]
    private static partial Regex MapsGet();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SimpleName();

    [GeneratedRegex("[^A-Z0-9]+")]
    private static partial Regex NonEnv();

    [GeneratedRegex(@"^(?:proxy-)?authorization$|api-?key|token|secret|password|signature", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialHeader();
}
