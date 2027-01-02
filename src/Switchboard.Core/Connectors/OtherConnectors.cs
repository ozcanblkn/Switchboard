using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Scripting;

namespace Switchboard.Connectors;

// ---------- HTTP

/// <summary>Opens a listener of a channel's own for an HTTP source with a port. The web host implements it, since
/// the core has no HTTP server of its own; disposing the result closes the port.</summary>
public interface IHttpListenerFactory
{
    Task<IAsyncDisposable> StartAsync(string channelId, HttpSource settings, MessageHandler handler, CancellationToken ct);
}

/// <summary>Maps <c>/in/{path}</c> to the channel that listens on it (an HTTP or SOAP source); the web host owns the
/// actual socket. Sources with a port of their own go to <see cref="Listeners"/> instead.</summary>
public sealed class HttpSourceRegistry
{
    private readonly ConcurrentDictionary<string, (MessageHandler Handler, WebSource Settings, string ChannelId)> _routes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Opens the listeners of sources with their own port; null where the host cannot (an embedded engine).</summary>
    public IHttpListenerFactory? Listeners { get; set; }

    public bool TryGet(string path, out MessageHandler handler, out WebSource settings)
    {
        if (_routes.TryGetValue(Normalize(path), out var r))
        {
            (handler, settings) = (r.Handler, r.Settings);
            return true;
        }
        (handler, settings) = (null!, null!);
        return false;
    }

    internal void Register(string channelId, WebSource settings, MessageHandler handler)
    {
        var key = Normalize(settings.Path);
        if (!_routes.TryAdd(key, (handler, settings, channelId)) && _routes[key].ChannelId != channelId)
            throw new InvalidOperationException($"Path /in/{key} is already used by channel '{_routes[key].ChannelId}'.");
        _routes[key] = (handler, settings, channelId);
    }

    internal void Unregister(WebSource settings) => _routes.TryRemove(Normalize(settings.Path), out _);

    private static string Normalize(string path) => path.Trim('/');
}

public sealed class HttpSourceConnector(string channelId, WebSource settings, HttpSourceRegistry registry) : ISourceConnector, IReportsActivity
{
    private IAsyncDisposable? _own;

    public string Endpoint => Describe(settings);

    public ConnectorActivity? Activity { get; set; }

    public static string Describe(WebSource source) => source switch
    {
        HttpSource { Port: { } port } h => $"{(h.Tls is null ? "HTTP" : "HTTPS")} {h.Host}:{port}/{h.Path.Trim('/')}",
        _ => $"{(source is SoapSource ? "SOAP" : "HTTP")} /in/{source.Path.Trim('/')}",
    };

    public async Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        if (settings is HttpSource { Port: not null } own)
        {
            var listeners = registry.Listeners ?? throw new InvalidOperationException("This host cannot open an HTTP listener on a port of its own; remove source.port to serve the channel under /in/.");
            _own = await listeners.StartAsync(channelId, own, handler, ct).ConfigureAwait(false);
        }
        else
        {
            registry.Register(channelId, settings, handler);
        }
        Activity?.Listening(true, Endpoint);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_own is not null)
        {
            await _own.DisposeAsync().ConfigureAwait(false);
            _own = null;
        }
        else
        {
            registry.Unregister(settings);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

public sealed class HttpDestinationConnector(HttpDestination settings, HttpClient http) : IDestinationConnector
{
    private readonly Lock _lock = new();
    private HttpClient? _own;

    // written to logs, so a password in the URL must not leak
    public string Endpoint => $"HTTP {settings.Method} {SecretRedactor.RedactUrl(settings.Url)}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var url = WithQuery(Template.Render(settings.Url, message.Context, Uri.EscapeDataString), settings.QueryParameters, message.Context);
        using var request = new HttpRequestMessage(new HttpMethod(settings.Method), url);
        if (settings.Method is not ("GET" or "DELETE"))
        {
            if (settings.Binary)
            {
                byte[] bytes;
                try
                {
                    bytes = Convert.FromBase64String(message.Content.Trim());
                }
                catch (FormatException)
                {
                    return SendResult.Permanent("The destination sends binary content, but the message is not base64.");
                }
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(settings.ContentType);
            }
            else
            {
                // parsed rather than passed as a media type, so a content type with parameters is accepted
                var type = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(settings.ContentType);
                type.CharSet ??= "utf-8";
                request.Content = new StringContent(message.Content, Encoding.UTF8);
                request.Content.Headers.ContentType = type;
            }
        }
        if (settings.Authentication == HttpAuthentication.Basic)
        {
            var pair = $"{Template.ResolveEnvironment(settings.Username ?? "")}:{Template.ResolveEnvironment(settings.Password ?? "")}";
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(pair)));
        }
        foreach (var (name, value) in settings.Headers)
            request.Headers.TryAddWithoutValidation(name, Template.Render(value, message.Context));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var response = await Client().SendAsync(request, timeout.Token).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return SendResult.Ok(body);
            var error = $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}";
            // 408, 429 and 5xx are the receiver's problem and may clear up; other 4xx mean the request itself is wrong
            return response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500
                ? SendResult.Transient(error, body)
                : SendResult.Permanent(error, body);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return SendResult.Transient($"No response within {settings.TimeoutSeconds} s.");
        }
        catch (HttpRequestException ex)
        {
            return SendResult.Transient(ex.Message);
        }
    }

    internal static string WithQuery(string url, IReadOnlyDictionary<string, string> parameters, MessageContext context)
    {
        if (parameters.Count == 0) return url;
        var query = new StringBuilder();
        foreach (var (name, template) in parameters)
        {
            if (query.Length > 0) query.Append('&');
            query.Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(Template.Render(template, context)));
        }
        var fragment = url.IndexOf('#', StringComparison.Ordinal);
        var (head, tail) = fragment < 0 ? (url, "") : (url[..fragment], url[fragment..]);
        var separator = !head.Contains('?', StringComparison.Ordinal) ? "?" : head.EndsWith('?') || head.EndsWith('&') ? "" : "&";
        return head + separator + query + tail;
    }

    // the shared client serves the common case; digest and a proxy need a handler of their own
    private HttpClient Client()
    {
        if (settings.Authentication != HttpAuthentication.Digest && string.IsNullOrEmpty(settings.Proxy)) return http;
        lock (_lock)
        {
            if (_own is not null) return _own;
            var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
            if (settings.Authentication == HttpAuthentication.Digest)
                handler.Credentials = new DigestOnly(new NetworkCredential(Template.ResolveEnvironment(settings.Username ?? ""), Template.ResolveEnvironment(settings.Password ?? "")));
            if (!string.IsNullOrEmpty(settings.Proxy))
            {
                var proxy = new WebProxy(new Uri(Template.ResolveEnvironment(settings.Proxy)));
                if (!string.IsNullOrEmpty(settings.ProxyUsername))
                    proxy.Credentials = new NetworkCredential(Template.ResolveEnvironment(settings.ProxyUsername), Template.ResolveEnvironment(settings.ProxyPassword ?? ""));
                handler.Proxy = proxy;
                handler.UseProxy = true;
            }
            return _own = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    /// <summary>Offers the credentials to a digest challenge only, so a server asking for Basic or NTLM never gets them.</summary>
    private sealed class DigestOnly(NetworkCredential credential) : ICredentials
    {
        public NetworkCredential? GetCredential(Uri uri, string authType) =>
            string.Equals(authType, "Digest", StringComparison.OrdinalIgnoreCase) ? credential : null;
    }

    public ValueTask DisposeAsync()
    {
        _own?.Dispose();
        return ValueTask.CompletedTask;
    }
}

// ---------- files

/// <summary>Polls a directory. A file is read only once it has not changed for <see cref="FileSource.MinAgeSeconds"/>,
/// so a sender still writing it is never read half-way. Files are processed oldest first.</summary>
public sealed class FileSourceConnector(FileSource settings, ILogger logger) : ISourceConnector, IReportsActivity
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => $"File {Path.Combine(settings.Directory, settings.Pattern)}";

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        Directory.CreateDirectory(settings.Directory);
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Poll(handler, _cts.Token);
        return Task.CompletedTask;
    }

    public ConnectorActivity? Activity { get; set; }

    private async Task Poll(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        do
        {
            try
            {
                await Activity.PollAsync(handler, h => ReadDirectory(h, ct)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("{Endpoint}: {Error}", Endpoint, ex.Message);
            }
        }
        while (await WaitAsync(timer, ct).ConfigureAwait(false));
    }

    internal async Task ReadDirectory(MessageHandler handler, CancellationToken ct)
    {
        var cutoff = DateTime.UtcNow.AddSeconds(-settings.MinAgeSeconds);
        var files = new DirectoryInfo(settings.Directory).EnumerateFiles(settings.Pattern)
            .Where(f => f.LastWriteTimeUtc <= cutoff)
            .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var text = await File.ReadAllTextAsync(file.FullName, _encoding, ct).ConfigureAwait(false);
                var messages = settings.SplitBatch && settings.Batch is null ? BatchSplitter.SplitHl7(text) : [text];
                foreach (var (message, i) in messages.Select((m, i) => (m, i)))
                {
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["originalFilename"] = file.Name,
                        ["fileDirectory"] = file.DirectoryName,
                        ["fileSize"] = file.Length,
                        ["batchIndex"] = i,
                        ["connector"] = "file",
                    };
                    await handler(new InboundMessage(message, sourceMap), ct).ConfigureAwait(false);
                }
                Complete(file, settings.MoveTo);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                logger.LogError("{Endpoint}: could not read {File}: {Error}", Endpoint, file.Name, ex.Message);
                if (settings.ErrorDirectory is not null) Complete(file, settings.ErrorDirectory);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // the channel could not take the message (stopping, store unavailable): leave the file for the next poll
                logger.LogWarning("{Endpoint}: {File} left in place: {Error}", Endpoint, file.Name, ex.Message);
                return;
            }
        }
    }

    private static void Complete(FileInfo file, string? moveTo)
    {
        if (moveTo is null)
        {
            file.Delete();
            return;
        }
        Directory.CreateDirectory(moveTo);
        var target = Path.Combine(moveTo, file.Name);
        if (File.Exists(target)) target = Path.Combine(moveTo, $"{Path.GetFileNameWithoutExtension(file.Name)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}{file.Extension}");
        file.MoveTo(target);
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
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

public sealed class FileDestinationConnector(FileDestination settings) : IDestinationConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private static readonly char[] Invalid = [.. Path.GetInvalidFileNameChars().Where(c => c is not ('/' or '\\'))];

    public string Endpoint => $"File {Path.Combine(settings.Directory, settings.FileName)}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var name = Template.Render(settings.FileName, message.Context, v => new string([.. v.Select(c => Invalid.Contains(c) || c is '/' or '\\' ? '_' : c)]));
        if (Resolve(settings.Directory, name) is not { } path) return SendResult.Permanent($"File name '{name}' leaves the target directory.");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (settings.Append)
            {
                await File.AppendAllTextAsync(path, message.Content, _encoding, ct).ConfigureAwait(false);
            }
            else
            {
                // write then rename, so a reader polling the directory never sees a partial file
                var temp = path + ".part";
                await File.WriteAllTextAsync(temp, message.Content, _encoding, ct).ConfigureAwait(false);
                File.Move(temp, path, overwrite: true);
            }
            return SendResult.Ok(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SendResult.Transient(ex.Message);
        }
    }

    /// <summary>The full path of <paramref name="name"/> inside <paramref name="directory"/>, or null when it would land
    /// outside. Works for local folders, UNC paths (<c>\\server\share\in</c>) on Windows and mounted shares on Linux.</summary>
    public static string? Resolve(string directory, string name)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, name));
        return path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? path : null;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// ---------- channel to channel, scripts

public sealed class ChannelDestinationConnector(ChannelDestination settings, IChannelRouter router) : IDestinationConnector
{
    public string Endpoint => $"Channel {settings.ChannelId}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var sourceMap = new Dictionary<string, object?>
        {
            ["sourceChannelId"] = message.Context.Channel.Id,
            ["sourceMessageId"] = message.Context.MessageId,
            ["connector"] = "channel",
        };
        try
        {
            return SendResult.Ok(await router.RouteAsync(settings.ChannelId, message.Content, sourceMap, ct).ConfigureAwait(false));
        }
        catch (ChannelUnavailableException ex)
        {
            return SendResult.Transient(ex.Message);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class ChannelUnavailableException(string message) : Exception(message);

public sealed class ScriptDestinationConnector(ScriptDestination settings, ScriptHost scripts) : IDestinationConnector
{
    public string Endpoint => "JavaScript";

    public Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var log = new ScriptLog();
        try
        {
            return Task.FromResult(SendResult.Ok(scripts.RunDestination(settings.Code, message.Context, log)));
        }
        catch (ScriptException ex)
        {
            return Task.FromResult(SendResult.Transient(ex.Message));
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class ScriptSourceConnector(ScriptSource settings, ChannelDefinition channel, ScriptHost scripts, MessageMaps maps, ILogger logger) : ISourceConnector, IReportsActivity
{
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => $"JavaScript every {settings.PollSeconds} s";

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = Poll(handler, _cts.Token);
        return Task.CompletedTask;
    }

    public ConnectorActivity? Activity { get; set; }

    private async Task Poll(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        try
        {
            do
            {
                IReadOnlyList<string> messages;
                Activity?.PollStarted();
                try
                {
                    messages = scripts.RunSource(settings.Code, channel, maps, new ScriptLog());
                }
                catch (ScriptException ex)
                {
                    logger.LogError("[{Channel}] source script failed: {Error}", channel.Id, ex.Message);
                    Activity?.PollFailed(ex.Message);
                    continue;
                }
                var accepted = 0;
                foreach (var m in messages)
                {
                    try
                    {
                        await handler(new InboundMessage(m, new Dictionary<string, object?> { ["connector"] = "script" }), ct).ConfigureAwait(false);
                        accepted++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError("[{Channel}] could not accept a generated message: {Error}", channel.Id, ex.Message);
                    }
                }
                Activity?.PollFinished(accepted);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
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
