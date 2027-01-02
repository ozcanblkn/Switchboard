using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>A request the SOAP listener cannot take: not XML, not an envelope, or without the element it reads.</summary>
public sealed class SoapRequestException(string message, SoapVersion version) : Exception(message)
{
    public SoapVersion Version { get; } = version;
}

/// <summary>
/// SOAP 1.1 and 1.2 envelopes, faults and the listener's WSDL, built on plain XML. The engine only wraps and unwraps
/// messages; it never binds them to types, so a SOAP stack would add weight and nothing else.
/// </summary>
public static partial class Soap
{
    public static readonly XNamespace Soap11 = "http://schemas.xmlsoap.org/soap/envelope/";
    public static readonly XNamespace Soap12 = "http://www.w3.org/2003/05/soap-envelope";
    private static readonly XNamespace Wsse = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd";
    private const string PasswordText = "http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-username-token-profile-1.0#PasswordText";

    // envelopes come from the network: no DTDs, so no entity expansion and no external references
    private static readonly XmlReaderSettings ReaderSettings = new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    public static XNamespace Namespace(SoapVersion version) => version == SoapVersion.Soap12 ? Soap12 : Soap11;

    public static string ContentType(SoapVersion version) =>
        version == SoapVersion.Soap12 ? "application/soap+xml; charset=utf-8" : "text/xml; charset=utf-8";

    public static XDocument Parse(string xml)
    {
        using var reader = XmlReader.Create(new StringReader(xml), ReaderSettings);
        return XDocument.Load(reader);
    }

    public static SoapVersion? VersionOf(XElement root) =>
        root.Name == Soap11 + "Envelope" ? SoapVersion.Soap11
        : root.Name == Soap12 + "Envelope" ? SoapVersion.Soap12
        : null;

    /// <summary>The message an element carries: its text, or the XML inside it when it has child elements.</summary>
    public static string Content(XElement element) =>
        element.HasElements ? string.Concat(element.Nodes().Select(Serialize)) : element.Value;

    public sealed record Request(SoapVersion Version, string Message, XName Operation);

    /// <summary>Reads a request envelope. Without <paramref name="messageElement"/> the message is the first element in
    /// the body, as XML; with it, the content of the first element of that local name anywhere in the body.</summary>
    /// <param name="fallback">Version to answer in when the request is not an envelope at all.</param>
    public static Request ReadRequest(string body, string? messageElement, SoapVersion fallback)
    {
        XDocument doc;
        try
        {
            doc = Parse(body);
        }
        catch (XmlException ex)
        {
            throw new SoapRequestException($"The request is not well-formed XML: {ex.Message}", fallback);
        }
        if (VersionOf(doc.Root!) is not { } version)
            throw new SoapRequestException($"The request is not a SOAP 1.1 or 1.2 envelope (the root element is {doc.Root!.Name.LocalName}).", fallback);
        var ns = Namespace(version);
        var soapBody = doc.Root!.Element(ns + "Body") ?? throw new SoapRequestException("The envelope has no Body.", version);
        var operation = soapBody.Elements().FirstOrDefault() ?? throw new SoapRequestException("The SOAP body is empty.", version);
        if (messageElement is not { Length: > 0 })
            return new Request(version, Serialize(operation), operation.Name);
        var element = soapBody.Descendants().FirstOrDefault(e => e.Name.LocalName == messageElement)
            ?? throw new SoapRequestException($"The SOAP body has no <{messageElement}> element.", version);
        return new Request(version, Content(element), operation.Name);
    }

    /// <summary>The reply: <c>&lt;{operation}Response&gt;&lt;return&gt;text&lt;/return&gt;</c> in the operation's namespace,
    /// or the response itself in the body when <paramref name="asXml"/> is set and it is well-formed XML.</summary>
    public static string Response(SoapVersion version, XName operation, string response, bool asXml)
    {
        object content;
        if (asXml && TryParse(response) is { } xml)
        {
            content = xml.Root!;
        }
        else
        {
            var wrapper = new XElement(operation.Namespace + (operation.LocalName + "Response"), new XElement("return", response));
            if (operation.Namespace != XNamespace.None) wrapper.Add(new XAttribute(XNamespace.Xmlns + "ns", operation.NamespaceName));
            content = wrapper;
        }
        return Envelope(version, content);
    }

    /// <param name="sender">The caller's fault (Client in 1.1, Sender in 1.2) rather than the service's.</param>
    /// <param name="detail">Put into the fault detail, e.g. the negative acknowledgement the channel produced.</param>
    public static string Fault(SoapVersion version, bool sender, string reason, string? detail)
    {
        var ns = Namespace(version);
        var responseDetail = detail is null ? null : new XElement("response", detail);
        var fault = version == SoapVersion.Soap12
            ? new XElement(ns + "Fault",
                new XElement(ns + "Code", new XElement(ns + "Value", sender ? "soap:Sender" : "soap:Receiver")),
                new XElement(ns + "Reason", new XElement(ns + "Text", new XAttribute(XNamespace.Xml + "lang", "en"), reason)),
                responseDetail is null ? null : new XElement(ns + "Detail", responseDetail))
            : new XElement(ns + "Fault",
                new XElement("faultcode", sender ? "soap:Client" : "soap:Server"),
                new XElement("faultstring", reason),
                responseDetail is null ? null : new XElement("detail", responseDetail));
        return Envelope(version, fault);
    }

    /// <summary>HTTP status for a fault: SOAP 1.2 answers a Sender fault with 400, everything else is 500.</summary>
    public static int FaultStatus(SoapVersion version, bool sender) => version == SoapVersion.Soap12 && sender ? 400 : 500;

    public sealed record FaultInfo(string Code, string Reason, bool Retryable);

    /// <summary>The fault in a response envelope, or null. Server and Receiver faults may clear up and are retried;
    /// Client, Sender, MustUnderstand and VersionMismatch faults will fail again.</summary>
    public static FaultInfo? ReadFault(XDocument doc)
    {
        if (doc.Root is null || VersionOf(doc.Root) is not { } version) return null;
        var ns = Namespace(version);
        var fault = doc.Root.Element(ns + "Body")?.Element(ns + "Fault");
        if (fault is null) return null;
        string code, reason;
        if (version == SoapVersion.Soap12)
        {
            code = fault.Element(ns + "Code")?.Element(ns + "Value")?.Value.Trim() ?? "";
            reason = fault.Element(ns + "Reason")?.Elements(ns + "Text").FirstOrDefault()?.Value.Trim() ?? "";
        }
        else
        {
            // some services qualify the children, though the specification leaves them unqualified
            code = fault.Elements().FirstOrDefault(e => e.Name.LocalName == "faultcode")?.Value.Trim() ?? "";
            reason = fault.Elements().FirstOrDefault(e => e.Name.LocalName == "faultstring")?.Value.Trim() ?? "";
        }
        var local = code.Contains(':', StringComparison.Ordinal) ? code[(code.IndexOf(':', StringComparison.Ordinal) + 1)..] : code;
        var retryable = local.StartsWith("Server", StringComparison.Ordinal) || local.StartsWith("Receiver", StringComparison.Ordinal);
        return new FaultInfo(code.Length > 0 ? code : "(no code)", reason.Length > 0 ? reason : "(no reason given)", retryable);
    }

    /// <summary>Adds a WS-Security UsernameToken with a text password as the first header entry.</summary>
    public static void AddUsernameToken(XDocument doc, SoapVersion version, string username, string password)
    {
        var ns = Namespace(version);
        var header = doc.Root!.Element(ns + "Header");
        if (header is null)
        {
            header = new XElement(ns + "Header");
            doc.Root.AddFirst(header);
        }
        header.AddFirst(new XElement(Wsse + "Security",
            new XAttribute(XNamespace.Xmlns + "wsse", Wsse.NamespaceName),
            new XAttribute(ns + "mustUnderstand", version == SoapVersion.Soap12 ? "true" : "1"),
            new XElement(Wsse + "UsernameToken",
                new XElement(Wsse + "Username", username),
                new XElement(Wsse + "Password", new XAttribute("Type", PasswordText), password))));
    }

    /// <summary>A WSDL 1.1 document for the listener: one document/literal operation, bound to SOAP 1.1 and 1.2.</summary>
    public static string Wsdl(SoapSource source, string address)
    {
        XNamespace wsdl = "http://schemas.xmlsoap.org/wsdl/";
        XNamespace soap = "http://schemas.xmlsoap.org/wsdl/soap/";
        XNamespace soap12 = "http://schemas.xmlsoap.org/wsdl/soap12/";
        XNamespace xs = "http://www.w3.org/2001/XMLSchema";
        XNamespace tns = source.Namespace;
        const string service = "MessageService";
        var op = source.Operation;
        // without a message element any XML is accepted as the operation's content
        var request = source.MessageElement is { Length: > 0 } element
            ? new XElement(xs + "sequence", new XElement(xs + "element", new XAttribute("name", element), new XAttribute("type", "xs:string")))
            : new XElement(xs + "sequence", new XElement(xs + "any", new XAttribute("processContents", "skip"), new XAttribute("minOccurs", "0"), new XAttribute("maxOccurs", "unbounded")));

        XElement Binding(string name, XNamespace binding) =>
            new(wsdl + "binding", new XAttribute("name", name), new XAttribute("type", $"tns:{service}PortType"),
                new XElement(binding + "binding", new XAttribute("transport", "http://schemas.xmlsoap.org/soap/http"), new XAttribute("style", "document")),
                new XElement(wsdl + "operation", new XAttribute("name", op),
                    new XElement(binding + "operation", new XAttribute("soapAction", "")),
                    new XElement(wsdl + "input", new XElement(binding + "body", new XAttribute("use", "literal"))),
                    new XElement(wsdl + "output", new XElement(binding + "body", new XAttribute("use", "literal")))));

        var doc = new XElement(wsdl + "definitions",
            new XAttribute(XNamespace.Xmlns + "wsdl", wsdl.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "soap", soap.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "soap12", soap12.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xs", xs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "tns", tns.NamespaceName),
            new XAttribute("name", service), new XAttribute("targetNamespace", tns.NamespaceName),
            new XElement(wsdl + "types",
                new XElement(xs + "schema", new XAttribute("targetNamespace", tns.NamespaceName), new XAttribute("elementFormDefault", "unqualified"),
                    new XElement(xs + "element", new XAttribute("name", op), new XElement(xs + "complexType", request)),
                    new XElement(xs + "element", new XAttribute("name", op + "Response"),
                        new XElement(xs + "complexType", new XElement(xs + "sequence",
                            new XElement(xs + "element", new XAttribute("name", "return"), new XAttribute("type", "xs:string"), new XAttribute("minOccurs", "0"))))))),
            new XElement(wsdl + "message", new XAttribute("name", op + "Request"),
                new XElement(wsdl + "part", new XAttribute("name", "parameters"), new XAttribute("element", $"tns:{op}"))),
            new XElement(wsdl + "message", new XAttribute("name", op + "Response"),
                new XElement(wsdl + "part", new XAttribute("name", "parameters"), new XAttribute("element", $"tns:{op}Response"))),
            new XElement(wsdl + "portType", new XAttribute("name", $"{service}PortType"),
                new XElement(wsdl + "operation", new XAttribute("name", op),
                    new XElement(wsdl + "input", new XAttribute("message", $"tns:{op}Request")),
                    new XElement(wsdl + "output", new XAttribute("message", $"tns:{op}Response")))),
            Binding($"{service}Soap11", soap),
            Binding($"{service}Soap12", soap12),
            new XElement(wsdl + "service", new XAttribute("name", service),
                new XElement(wsdl + "port", new XAttribute("name", $"{service}Soap11"), new XAttribute("binding", $"tns:{service}Soap11"),
                    new XElement(soap + "address", new XAttribute("location", address))),
                new XElement(wsdl + "port", new XAttribute("name", $"{service}Soap12"), new XAttribute("binding", $"tns:{service}Soap12"),
                    new XElement(soap12 + "address", new XAttribute("location", address)))));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Serialize(doc);
    }

    internal static XDocument? TryParse(string text)
    {
        if (!text.TrimStart().StartsWith('<')) return null;
        try
        {
            return Parse(text);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    // carriage returns are written as &#xD; so they survive the reader at the other end, which would turn them into
    // line feeds; HL7 segments are separated by them
    private static readonly XmlWriterSettings WriterSettings = new()
    {
        OmitXmlDeclaration = true,
        ConformanceLevel = ConformanceLevel.Fragment,
        NewLineHandling = NewLineHandling.Entitize,
    };

    /// <summary>Writes a node without indentation, with the namespace declarations it needs and carriage returns kept.</summary>
    public static string Serialize(XNode node)
    {
        var text = new StringBuilder();
        using (var writer = XmlWriter.Create(text, WriterSettings)) node.WriteTo(writer);
        return text.ToString();
    }

    private static string Envelope(SoapVersion version, object content)
    {
        var ns = Namespace(version);
        return Serialize(new XElement(ns + "Envelope", new XAttribute(XNamespace.Xmlns + "soap", ns.NamespaceName), new XElement(ns + "Body", content)));
    }
}

/// <summary>Posts an envelope built from the body template and reports a SOAP Fault as a failed send.</summary>
public sealed partial class SoapDestinationConnector(SoapDestination settings, HttpClient http) : IDestinationConnector
{
    private readonly Lock _lock = new();
    private HttpClient? _own;

    public string Endpoint => $"SOAP {SecretRedactor.RedactUrl(settings.Url)}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        string envelope;
        SoapVersion version;
        try
        {
            (envelope, version) = Build(message);
        }
        catch (XmlException ex)
        {
            return SendResult.Permanent($"The SOAP envelope is not well-formed XML: {ex.Message}");
        }

        HttpClient client;
        try
        {
            client = Client();
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            // a missing or unreadable certificate file is fixed on the server, so the message waits for it
            return SendResult.Transient($"Could not load the client certificate {settings.ClientCertificatePath}: {ex.Message}");
        }

        var url = Template.Render(settings.Url, message.Context, Uri.EscapeDataString);
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(envelope, Encoding.UTF8) };
        var action = settings.SoapAction is { } a ? Template.Render(a, message.Context) : "";
        if (version == SoapVersion.Soap12)
        {
            var type = new MediaTypeHeaderValue("application/soap+xml") { CharSet = "utf-8" };
            if (action.Length > 0) type.Parameters.Add(new NameValueHeaderValue("action", Quote(action)));
            request.Content.Headers.ContentType = type;
        }
        else
        {
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("text/xml") { CharSet = "utf-8" };
            request.Headers.TryAddWithoutValidation("SOAPAction", Quote(action));
        }
        if (settings.Authentication == SoapAuthentication.Basic)
        {
            var pair = $"{Template.ResolveEnvironment(settings.Username ?? "")}:{Template.ResolveEnvironment(settings.Password ?? "")}";
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }
        foreach (var (name, value) in settings.Headers)
            request.Headers.TryAddWithoutValidation(name, Template.Render(value, message.Context));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return Interpret(response.StatusCode, response.ReasonPhrase, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.Transient($"No response within {settings.TimeoutSeconds} s.");
        }
        catch (HttpRequestException ex)
        {
            // refused certificates land here too; like a refused login they are retried until someone fixes them
            return SendResult.Transient(ex.InnerException is { } inner ? $"{ex.Message} {inner.Message}" : ex.Message);
        }
    }

    internal SendResult Interpret(HttpStatusCode status, string? reason, string body)
    {
        var doc = Soap.TryParse(body);
        if (doc is not null && Soap.ReadFault(doc) is { } fault)
        {
            var error = $"SOAP fault {fault.Code}: {fault.Reason}";
            return fault.Retryable ? SendResult.Transient(error, body) : SendResult.Permanent(error, body);
        }
        if ((int)status is < 200 or > 299)
        {
            var error = $"HTTP {(int)status} {reason}";
            return status is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)status >= 500
                ? SendResult.Transient(error, body)
                : SendResult.Permanent(error, body);
        }
        if (settings.ResponseElement is not { Length: > 0 } name) return SendResult.Ok(body);
        var ns = doc?.Root is { } root && Soap.VersionOf(root) is { } version ? Soap.Namespace(version) : null;
        var element = ns is null ? null : doc!.Root!.Element(ns + "Body")?.Descendants().FirstOrDefault(e => e.Name.LocalName == name);
        return element is null
            ? SendResult.Permanent($"The response has no <{name}> element in its SOAP body.", body)
            : SendResult.Ok(Soap.Content(element));
    }

    /// <summary>The envelope to post. A body template that is a whole envelope is sent as it is, in its own SOAP
    /// version; anything else is wrapped in an envelope of the configured version.</summary>
    internal (string Envelope, SoapVersion Version) Build(OutboundMessage message)
    {
        var body = Render(settings.Body, message);
        var header = settings.Header is { Length: > 0 } h ? Render(h, message) : "";
        XDocument doc;
        SoapVersion version;
        if (Soap.TryParse(body) is { } whole && Soap.VersionOf(whole.Root!) is { } own)
        {
            (doc, version) = (whole, own);
            if (header.Length > 0)
            {
                var ns = Soap.Namespace(version);
                var entries = Soap.Parse($"<h xmlns:soap=\"{ns.NamespaceName}\">{header}</h>").Root!.Nodes().ToList();
                var target = doc.Root!.Element(ns + "Header");
                if (target is null)
                {
                    target = new XElement(ns + "Header");
                    doc.Root.AddFirst(target);
                }
                target.Add(entries);
            }
        }
        else
        {
            version = settings.Version;
            var ns = Soap.Namespace(version).NamespaceName;
            var head = header.Length > 0 ? $"<soap:Header>{header}</soap:Header>" : "";
            doc = Soap.Parse($"<soap:Envelope xmlns:soap=\"{ns}\">{head}<soap:Body>{body}</soap:Body></soap:Envelope>");
        }
        if (settings.Authentication == SoapAuthentication.UsernameToken)
            Soap.AddUsernameToken(doc, version, Template.ResolveEnvironment(settings.Username ?? ""), Template.ResolveEnvironment(settings.Password ?? ""));
        return (Soap.Serialize(doc.Root!), version);
    }

    /// <summary>Expands placeholders with their values XML-escaped, so a value cannot break or inject markup;
    /// <c>${messageXml}</c> is the one that is inserted as it is.</summary>
    private static string Render(string template, OutboundMessage message) =>
        Placeholder().Replace(template, m => m.Groups[1].Value.Trim() switch
        {
            "message" => Escape(message.Content),
            "messageXml" => XmlDeclaration().Replace(message.Content, ""),
            var key => Escape(Template.Resolve(key, message.Context)),
        });

    // a carriage return is written as a reference: XML readers turn a literal one into a line feed, and HL7 needs it
    private static string Escape(string value) => (SecurityElement.Escape(value) ?? "").Replace("\r", "&#xD;", StringComparison.Ordinal);

    private static string Quote(string value) => "\"" + value.Replace("\"", "", StringComparison.Ordinal) + "\"";

    private HttpClient Client()
    {
        if (settings.CertificateFingerprint is null && !settings.TrustAnyCertificate && settings.ClientCertificatePath is null) return http;
        lock (_lock)
        {
            if (_own is not null) return _own;
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            if (settings.ClientCertificatePath is { } path)
            {
                var password = settings.ClientCertificatePassword is { } p ? Template.ResolveEnvironment(p) : null;
                handler.SslOptions.ClientCertificates = [X509CertificateLoader.LoadPkcs12FromFile(path, password)];
            }
            if (settings.CertificateFingerprint is not null || settings.TrustAnyCertificate)
                handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                    errors == SslPolicyErrors.None
                    || settings.TrustAnyCertificate
                    || (settings.CertificateFingerprint is { } pinned && certificate is not null
                        && string.Equals(Ftp.Normalise(pinned), Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), StringComparison.Ordinal));
            return _own = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    public ValueTask DisposeAsync()
    {
        _own?.Dispose();
        return ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\s*<\?xml[^>]*\?>")]
    private static partial Regex XmlDeclaration();
}
