using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Server.Security;
using Switchboard.Storage;

namespace Switchboard.Server.Api;

/// <summary>
/// The HTTP and SOAP sources under <c>/in/{path}</c>. They sit outside the console's authentication: each source
/// checks its own API key or Basic credentials, when it has any.
/// </summary>
public static class InboundEndpoints
{
    public static void MapInboundSources(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/in/{**path}", ["POST", "PUT"], async (string path, HttpRequest request, HttpSourceRegistry registry, CancellationToken ct) =>
        {
            if (!registry.TryGet(path, out var handler, out var settings)) return Results.NotFound();
            if (Authorise(settings, request) is { } denied) return denied;
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);
            var sourceMap = new Dictionary<string, object?>
            {
                ["connector"] = settings is SoapSource ? "soap" : "http",
                ["remoteAddress"] = request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                ["method"] = request.Method,
                ["path"] = path,
                ["contentType"] = request.ContentType,
                ["query"] = request.QueryString.Value,
            };
            return settings switch
            {
                SoapSource soap => await ReceiveSoapAsync(soap, handler, body, sourceMap, request, ct),
                HttpSource http => await ReceiveHttpAsync(http, handler, body, sourceMap, request, ct),
                _ => Results.NotFound(),
            };
        }).AllowAnonymous().DisableAntiforgery();

        app.MapGet("/in/{**path}", (string path, HttpRequest request, HttpSourceRegistry registry) =>
        {
            if (!registry.TryGet(path, out _, out var settings) || settings is not SoapSource { Wsdl: true } soap || !request.Query.ContainsKey("wsdl"))
                return Results.NotFound();
            if (Authorise(settings, request) is { } denied) return denied;
            var address = $"{request.Scheme}://{request.Host}{request.PathBase}/in/{path.Trim('/')}";
            return Results.Text(Soap.Wsdl(soap, address), "text/xml; charset=utf-8");
        }).AllowAnonymous();
    }

    private static async Task<IResult> ReceiveHttpAsync(HttpSource http, MessageHandler handler, string body, Dictionary<string, object?> sourceMap,
        HttpRequest request, CancellationToken ct)
    {
        var outcome = new InboundOutcome();
        string? response;
        try
        {
            response = await handler(new InboundMessage(body, sourceMap) { Parent = CallerTrace(request), Outcome = outcome }, ct);
        }
        catch (ChannelUnavailableException ex)
        {
            return Results.Problem(ex.Message, statusCode: 503);
        }
        var status = StatusCode(http.ResponseStatusCode is { Length: > 0 } code ? outcome.Render(code) : null) ?? (response is null ? 202 : 200);
        foreach (var (name, value) in http.ResponseHeaders)
        {
            // a value taken from the message must not be able to start a header of its own
            var rendered = outcome.Render(value).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "", StringComparison.Ordinal);
            if (rendered.Length > 0) request.HttpContext.Response.Headers[name] = rendered;
        }
        if (response is null) return Results.StatusCode(status);
        var contentType = outcome.Render(http.ResponseContentType);
        return Results.Text(response, MediaTypeHeaderValue.TryParse(contentType, out _) ? contentType : "text/plain", statusCode: status);
    }

    private static async Task<IResult> ReceiveSoapAsync(SoapSource soap, MessageHandler handler, string body, Dictionary<string, object?> sourceMap,
        HttpRequest request, CancellationToken ct)
    {
        var declared = request.ContentType?.StartsWith("application/soap+xml", StringComparison.OrdinalIgnoreCase) == true ? SoapVersion.Soap12 : SoapVersion.Soap11;
        Soap.Request envelope;
        try
        {
            envelope = Soap.ReadRequest(body, soap.MessageElement, declared);
        }
        catch (SoapRequestException ex)
        {
            return SoapResult(ex.Version, Soap.Fault(ex.Version, sender: true, ex.Message, null), Soap.FaultStatus(ex.Version, sender: true));
        }
        var version = envelope.Version;
        sourceMap["soapVersion"] = version == SoapVersion.Soap12 ? "1.2" : "1.1";
        sourceMap["soapAction"] = SoapAction(request);
        sourceMap["operation"] = envelope.Operation.LocalName;

        var outcome = new InboundOutcome();
        string? response;
        try
        {
            response = await handler(new InboundMessage(envelope.Message, sourceMap) { Parent = CallerTrace(request), Outcome = outcome }, ct);
        }
        catch (ChannelUnavailableException ex)
        {
            return SoapResult(version, Soap.Fault(version, sender: false, ex.Message, null), StatusCodes.Status503ServiceUnavailable);
        }
        if (soap.FaultOnError && outcome.Status == MessageStatus.Error)
            return SoapResult(version, Soap.Fault(version, sender: false, outcome.Error ?? "The message could not be processed.", response), 500);
        // nothing to answer (response "none"): a one-way operation, acknowledged at the HTTP level only
        if (response is null) return Results.StatusCode(StatusCodes.Status202Accepted);
        return SoapResult(version, Soap.Response(version, envelope.Operation, response, soap.ResponseXml), 200);
    }

    private static IResult SoapResult(SoapVersion version, string envelope, int status) =>
        Results.Text(envelope, Soap.ContentType(version), statusCode: status);

    /// <summary>SOAPAction header (1.1) or the action parameter of the content type (1.2), without quotes.</summary>
    private static string? SoapAction(HttpRequest request)
    {
        if (request.Headers.TryGetValue("SOAPAction", out var header)) return header.ToString().Trim('"');
        if (MediaTypeHeaderValue.TryParse(request.ContentType, out var type))
            return type.Parameters.FirstOrDefault(p => p.Name.Equals("action", StringComparison.OrdinalIgnoreCase))?.Value?.Trim('"');
        return null;
    }

    private static int? StatusCode(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var code) && code is >= 100 and <= 599 ? code : null;

    /// <summary>Checks the source's API key and Basic credentials. Values are compared as hashes in constant time, so
    /// neither the content nor the length of a secret can be learned from response times.</summary>
    private static IResult? Authorise(WebSource source, HttpRequest request)
    {
        if (source.ApiKey is { Length: > 0 } key && !Same(Template.ResolveEnvironment(key), request.Headers[ApiKeyHandler.Header].ToString()))
            return Results.Unauthorized();
        if (source.Username is { Length: > 0 } username)
        {
            var expected = $"{Template.ResolveEnvironment(username)}:{Template.ResolveEnvironment(source.Password ?? "")}";
            if (!Same(expected, BasicCredentials(request)))
            {
                request.HttpContext.Response.Headers.WWWAuthenticate = "Basic realm=\"switchboard\", charset=\"UTF-8\"";
                return Results.Unauthorized();
            }
        }
        return null;
    }

    private static string BasicCredentials(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return "";
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
        }
        catch (FormatException)
        {
            return "";
        }
    }

    private static bool Same(string expected, string given) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(expected)), SHA256.HashData(Encoding.UTF8.GetBytes(given)));

    /// <summary>The sender's W3C trace context. When ASP.NET Core created a request span it already continues the
    /// caller's trace and the message span becomes its child; otherwise the header is the only link.</summary>
    private static System.Diagnostics.ActivityContext? CallerTrace(HttpRequest request) =>
        System.Diagnostics.Activity.Current is null
        && System.Diagnostics.ActivityContext.TryParse(request.Headers.TraceParent, request.Headers.TraceState, isRemote: true, out var parent)
            ? parent
            : null;
}
