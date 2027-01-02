using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

public sealed class S3Exception(HttpStatusCode status, string? code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string? Code { get; } = code;

    /// <summary>Throttling, server errors, and credentials or buckets that may yet be fixed: worth retrying.</summary>
    public bool Retryable => Status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
        || (int)Status >= 500 || Code is "NoCredentials";
}

public sealed record S3Object(string Key, long Size, DateTime LastModified);

/// <summary>The handful of S3 calls the connectors need, signed with <see cref="AwsSigV4"/> over a plain HttpClient.</summary>
public sealed class S3Client(S3Connection settings, HttpClient http, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public string Region => settings.Region is { Length: > 0 } r ? r
        : Environment.GetEnvironmentVariable("AWS_REGION") is { Length: > 0 } env ? env
        : Environment.GetEnvironmentVariable("AWS_DEFAULT_REGION") is { Length: > 0 } fallback ? fallback
        : "us-east-1";

    /// <summary>The URL of a key (raw, not encoded) in the bucket; an empty key addresses the bucket itself.</summary>
    public Uri UrlOf(string key, IReadOnlyList<KeyValuePair<string, string>> query, out string signedPath)
    {
        var baseUri = new Uri(settings.Endpoint is { Length: > 0 } e ? e.TrimEnd('/') : $"https://s3.{Region}.amazonaws.com");
        var basePath = Uri.UnescapeDataString(baseUri.AbsolutePath.TrimEnd('/'));
        var host = settings.PathStyle ? baseUri.Host : settings.Bucket + "." + baseUri.Host;
        signedPath = settings.PathStyle ? $"{basePath}/{settings.Bucket}/{key}" : $"{basePath}/{key}";
        // built as a string: UriBuilder would escape the '%' of an already encoded path a second time
        var authority = baseUri.IsDefaultPort ? host : $"{host}:{baseUri.Port}";
        var queryString = query.Count == 0 ? "" : "?" + AwsSigV4.CanonicalQuery(query);
        return new Uri($"{baseUri.Scheme}://{authority}{AwsSigV4.EncodePath(signedPath)}{queryString}");
    }

    public async Task<IReadOnlyList<S3Object>> ListAsync(string prefix, CancellationToken ct)
    {
        var objects = new List<S3Object>();
        string? token = null;
        do
        {
            var query = new List<KeyValuePair<string, string>> { new("list-type", "2"), new("prefix", prefix), new("delimiter", "/") };
            if (token is not null) query.Add(new("continuation-token", token));
            using var response = await SendAsync(HttpMethod.Get, "", query, null, null, null, ct).ConfigureAwait(false);
            var xml = XDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            foreach (var item in xml.Descendants().Where(e => e.Name.LocalName == "Contents"))
            {
                var key = Child(item, "Key") ?? "";
                var size = long.TryParse(Child(item, "Size"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
                var modified = DateTime.TryParse(Child(item, "LastModified"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var m) ? m : DateTime.MinValue;
                objects.Add(new S3Object(key, size, modified));
            }
            token = Child(xml.Root, "IsTruncated") == "true" ? Child(xml.Root, "NextContinuationToken") : null;
        }
        while (token is not null);
        return objects;
    }

    public async Task<byte[]> GetAsync(string key, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, key, [], null, null, null, ct).ConfigureAwait(false);
        return await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            using var _ = await SendAsync(HttpMethod.Head, key, [], null, null, null, ct).ConfigureAwait(false);
            return true;
        }
        catch (S3Exception ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public async Task PutAsync(string key, byte[] content, string contentType, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Put, key, [], content, contentType, null, ct).ConfigureAwait(false);
    }

    public async Task CopyAsync(string sourceKey, string targetKey, CancellationToken ct)
    {
        var source = AwsSigV4.EncodePath($"/{settings.Bucket}/{sourceKey}");
        using var response = await SendAsync(HttpMethod.Put, targetKey, [], null, null, new Dictionary<string, string> { ["x-amz-copy-source"] = source }, ct).ConfigureAwait(false);
        // a copy can fail after the 200 status line has been sent; the body then holds an <Error>
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (body.Contains("<Error>", StringComparison.Ordinal)) throw Error(HttpStatusCode.InternalServerError, body);
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        using var _ = await SendAsync(HttpMethod.Delete, key, [], null, null, null, ct).ConfigureAwait(false);
    }

    private AwsSigV4.Credentials Credentials()
    {
        var id = Resolve(settings.AccessKeyId, "AWS_ACCESS_KEY_ID");
        var secret = Resolve(settings.SecretAccessKey, "AWS_SECRET_ACCESS_KEY");
        // a session token only belongs with the key it was issued for: do not mix one from the environment into configured keys
        var token = settings.AccessKeyId is { Length: > 0 } ? Resolve(settings.SessionToken, null) : Resolve(settings.SessionToken, "AWS_SESSION_TOKEN");
        if (id is null || secret is null)
            throw new S3Exception(HttpStatusCode.Unauthorized, "NoCredentials", "No S3 credentials: set accessKeyId and secretAccessKey, or AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY on the server.");
        return new AwsSigV4.Credentials(id, secret, token);
    }

    private static string? Resolve(string? configured, string? variable)
    {
        var value = configured is { Length: > 0 } ? Template.ResolveEnvironment(configured) : variable is null ? null : Environment.GetEnvironmentVariable(variable);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string key, IReadOnlyList<KeyValuePair<string, string>> query,
        byte[]? body, string? contentType, IReadOnlyDictionary<string, string>? extra, CancellationToken ct)
    {
        var credentials = Credentials();
        var url = UrlOf(key, query, out var signedPath);
        var payloadHash = AwsSigV4.Hash(body ?? []);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["host"] = url.IsDefaultPort ? url.Host : $"{url.Host}:{url.Port}",
            ["x-amz-content-sha256"] = payloadHash,
        };
        foreach (var (name, value) in extra ?? new Dictionary<string, string>()) headers[name] = value;

        var signed = AwsSigV4.Sign(new AwsSigV4.Request(method.Method, signedPath, query, headers, payloadHash), credentials, Region, "s3", _time.GetUtcNow());
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType ?? "application/octet-stream");
        }
        foreach (var (name, value) in signed) request.Headers.TryAddWithoutValidation(name, value);

        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        finally
        {
            request.Dispose();
        }
        if (response.IsSuccessStatusCode) return response;
        using (response)
            throw Error(response.StatusCode, method == HttpMethod.Head ? "" : await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
    }

    private static S3Exception Error(HttpStatusCode status, string body)
    {
        string? code = null, message = null;
        try
        {
            if (body.Length > 0)
            {
                var root = XDocument.Parse(body).Root;
                code = Child(root, "Code");
                message = Child(root, "Message");
            }
        }
        catch (System.Xml.XmlException)
        {
        }
        return new S3Exception(status, code, $"S3 {(int)status} {code ?? status.ToString()}{(message is null ? "" : ": " + message)}");
    }

    private static string? Child(XElement? element, string name) => element?.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    public static string Describe(S3Connection c, string prefix) =>
        $"S3 {(c.Endpoint is { Length: > 0 } e ? e.TrimEnd('/') + " " : "")}{c.Bucket}/{prefix}";

    /// <summary>A prefix read as a folder: no leading slash, one trailing slash, or empty for the top of the bucket.</summary>
    public static string Folder(string? prefix)
    {
        var p = (prefix ?? "").Trim().Trim('/');
        return p.Length == 0 ? "" : p + "/";
    }

    public static bool IsConnectionProblem(Exception ex) =>
        ex is HttpRequestException or TimeoutException or IOException || (ex is S3Exception s && s.Retryable);
}

/// <summary>Polls a bucket prefix, oldest object first. An object is copied to <see cref="S3Source.MoveTo"/> (when set)
/// and deleted only after every message in it has been accepted.</summary>
public sealed class S3SourceConnector(S3Source settings, HttpClient http, ILogger logger) : ISourceConnector, IReportsActivity
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly Regex _pattern = RemoteFiles.Glob(settings.Pattern);
    private readonly S3Client _s3 = new(settings.Connection, http);
    private readonly string _prefix = S3Client.Folder(settings.Prefix);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => S3Client.Describe(settings.Connection, _prefix + settings.Pattern);

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = PollAsync(handler, _cts.Token);
        return Task.CompletedTask;
    }

    public ConnectorActivity? Activity { get; set; }

    private async Task PollAsync(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        try
        {
            do
            {
                try
                {
                    await Activity.PollAsync(handler, h => ReadAsync(h, ct)).ConfigureAwait(false);
                }
                catch (Exception ex) when (S3Client.IsConnectionProblem(ex) || ex is S3Exception or System.Xml.XmlException)
                {
                    logger.LogWarning("{Endpoint}: {Error}", Endpoint, ex.Message);
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>One poll: what the timer runs, callable on its own.</summary>
    public async Task ReadAsync(MessageHandler handler, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-settings.MinAgeSeconds);
        var objects = (await _s3.ListAsync(_prefix, ct).ConfigureAwait(false))
            .Select(o => (Object: o, Name: o.Key[_prefix.Length..]))
            .Where(o => o.Name.Length > 0 && _pattern.IsMatch(o.Name) && o.Object.LastModified <= cutoff)
            .OrderBy(o => o.Object.LastModified).ThenBy(o => o.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var (obj, name) in objects)
        {
            ct.ThrowIfCancellationRequested();
            var text = _encoding.GetString(await _s3.GetAsync(obj.Key, ct).ConfigureAwait(false));
            var messages = settings.SplitBatch && settings.Batch is null ? BatchSplitter.SplitHl7(text) : [text];
            try
            {
                foreach (var (message, i) in messages.Select((m, i) => (m, i)))
                {
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["originalFilename"] = name,
                        ["fileDirectory"] = _prefix,
                        ["fileSize"] = obj.Size,
                        ["batchIndex"] = i,
                        ["bucket"] = settings.Connection.Bucket,
                        ["key"] = obj.Key,
                        ["connector"] = "s3",
                    };
                    await handler(new InboundMessage(message, sourceMap), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("{Endpoint}: {Key} left in place: {Error}", Endpoint, obj.Key, ex.Message);
                return;
            }

            if (settings.MoveTo is not null)
            {
                var folder = S3Client.Folder(settings.MoveTo);
                var target = folder + name;
                if (await _s3.ExistsAsync(target, ct).ConfigureAwait(false)) target = folder + RemoteFiles.Stamped(name);
                await _s3.CopyAsync(obj.Key, target, ct).ConfigureAwait(false);
            }
            await _s3.DeleteAsync(obj.Key, ct).ConfigureAwait(false);
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

/// <summary>Writes each message as one object. Throttling, server errors and credential or bucket problems are
/// retried from the queue; a request S3 rejects as malformed is not.</summary>
public sealed class S3DestinationConnector(S3Destination settings, HttpClient http) : IDestinationConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly S3Client _s3 = new(settings.Connection, http);
    private readonly string _prefix = S3Client.Folder(settings.Prefix);

    public string Endpoint => S3Client.Describe(settings.Connection, _prefix + settings.FileName);

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        if (RemoteFiles.RenderName(settings.FileName, message.Context, out var name) is { } invalid) return SendResult.Permanent(invalid);
        var key = _prefix + name;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            await _s3.PutAsync(key, _encoding.GetBytes(message.Content), settings.ContentType, timeout.Token).ConfigureAwait(false);
            return SendResult.Ok($"s3://{settings.Connection.Bucket}/{key}");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.Transient($"No response within {settings.TimeoutSeconds} s.");
        }
        catch (S3Exception ex)
        {
            return ex.Retryable ? SendResult.Transient(ex.Message) : SendResult.Permanent(ex.Message);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return SendResult.Transient(ex.Message);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
