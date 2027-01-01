using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Scripting;

namespace Switchboard.Connectors;

// ---------- HTTP

/// <summary>Maps <c>/in/{path}</c> to the channel that listens on it; the web host owns the actual socket.</summary>
public sealed class HttpSourceRegistry
{
    private readonly ConcurrentDictionary<string, (MessageHandler Handler, HttpSource Settings, string ChannelId)> _routes = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string path, out MessageHandler handler, out HttpSource settings)
    {
        if (_routes.TryGetValue(Normalize(path), out var r))
        {
            (handler, settings) = (r.Handler, r.Settings);
            return true;
        }
        (handler, settings) = (null!, null!);
        return false;
    }

    internal void Register(string channelId, HttpSource settings, MessageHandler handler)
    {
        var key = Normalize(settings.Path);
        if (!_routes.TryAdd(key, (handler, settings, channelId)) && _routes[key].ChannelId != channelId)
            throw new InvalidOperationException($"HTTP path /in/{key} is already used by channel '{_routes[key].ChannelId}'.");
        _routes[key] = (handler, settings, channelId);
    }

    internal void Unregister(HttpSource settings) => _routes.TryRemove(Normalize(settings.Path), out _);

    private static string Normalize(string path) => path.Trim('/');
}

public sealed class HttpSourceConnector(string channelId, HttpSource settings, HttpSourceRegistry registry) : ISourceConnector
{
    public string Endpoint => $"HTTP /in/{settings.Path.Trim('/')}";

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        registry.Register(channelId, settings, handler);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct)
    {
        registry.Unregister(settings);
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        registry.Unregister(settings);
        return ValueTask.CompletedTask;
    }
}

public sealed class HttpDestinationConnector(HttpDestination settings, HttpClient http) : IDestinationConnector
{
    // written to logs, so a password in the URL must not leak
    public string Endpoint => $"HTTP {settings.Method} {SecretRedactor.RedactUrl(settings.Url)}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var url = Template.Render(settings.Url, message.Context, Uri.EscapeDataString);
        using var request = new HttpRequestMessage(new HttpMethod(settings.Method), url);
        if (settings.Method is not ("GET" or "DELETE"))
            request.Content = new StringContent(message.Content, Encoding.UTF8, settings.ContentType);
        foreach (var (name, value) in settings.Headers)
            request.Headers.TryAddWithoutValidation(name, Template.Render(value, message.Context));

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
        try
        {
            using var response = await http.SendAsync(request, timeout.Token).ConfigureAwait(false);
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

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// ---------- files

/// <summary>Polls a directory. A file is read only once it has not changed for <see cref="FileSource.MinAgeSeconds"/>,
/// so a sender still writing it is never read half-way. Files are processed oldest first.</summary>
public sealed partial class FileSourceConnector(FileSource settings, ILogger logger) : ISourceConnector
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

    private async Task Poll(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        do
        {
            try
            {
                await ReadDirectory(handler, ct).ConfigureAwait(false);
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
                var messages = settings.SplitBatch ? SplitHl7(text) : [text];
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

    /// <summary>Splits on each MSH; FHS/BHS/BTS/FTS batch envelopes are dropped. Non-HL7 text comes back whole.</summary>
    public static IReadOnlyList<string> SplitHl7(string text)
    {
        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        var starts = MshRegex().Matches(normalized).Select(m => m.Index).ToList();
        if (starts.Count <= 1) return [text];
        var parts = new List<string>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : normalized.Length;
            var lines = normalized[starts[i]..end].Split('\r', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !l.StartsWith("BTS", StringComparison.Ordinal) && !l.StartsWith("FTS", StringComparison.Ordinal)
                         && !l.StartsWith("BHS", StringComparison.Ordinal) && !l.StartsWith("FHS", StringComparison.Ordinal));
            parts.Add(string.Join('\r', lines) + "\r");
        }
        return parts;
    }

    [GeneratedRegex(@"(?<=^|\r)MSH")]
    private static partial Regex MshRegex();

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
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(settings.Directory)) + Path.DirectorySeparatorChar;
        var path = Path.GetFullPath(Path.Combine(root, name));
        if (!path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) return SendResult.Permanent($"File name '{name}' leaves the target directory.");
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

public sealed class ScriptSourceConnector(ScriptSource settings, ChannelDefinition channel, ScriptHost scripts, MessageMaps maps, ILogger logger) : ISourceConnector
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

    private async Task Poll(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        try
        {
            do
            {
                IReadOnlyList<string> messages;
                try
                {
                    messages = scripts.RunSource(settings.Code, channel, maps, new ScriptLog());
                }
                catch (ScriptException ex)
                {
                    logger.LogError("[{Channel}] source script failed: {Error}", channel.Id, ex.Message);
                    continue;
                }
                foreach (var m in messages)
                {
                    try
                    {
                        await handler(new InboundMessage(m, new Dictionary<string, object?> { ["connector"] = "script" }), ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError("[{Channel}] could not accept a generated message: {Error}", channel.Id, ex.Message);
                    }
                }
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
