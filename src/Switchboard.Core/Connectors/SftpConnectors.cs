using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Renci.SshNet;
using Renci.SshNet.Common;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

internal static class Sftp
{
    public static SftpClient Connect(SftpConnection c, TimeSpan timeout)
    {
        var methods = new List<AuthenticationMethod>();
        if (c.PrivateKeyPath is { Length: > 0 } key)
        {
            var passphrase = c.PrivateKeyPassphrase is null ? null : Template.ResolveEnvironment(c.PrivateKeyPassphrase);
            methods.Add(new PrivateKeyAuthenticationMethod(c.Username, new PrivateKeyFile(key, passphrase)));
        }
        if (c.Password is { Length: > 0 } password)
            methods.Add(new PasswordAuthenticationMethod(c.Username, Template.ResolveEnvironment(password)));

        var client = new SftpClient(new ConnectionInfo(c.Host, c.Port, c.Username, [.. methods]) { Timeout = timeout });
        string? seen = null;
        client.HostKeyReceived += (_, e) =>
        {
            seen = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = c.TrustAnyHostKey || (c.HostKeyFingerprint is { } expected && Same(expected, e.FingerPrintSHA256));
        };
        try
        {
            client.Connect();
            return client;
        }
        catch (SshConnectionException) when (seen is not null && !c.TrustAnyHostKey)
        {
            client.Dispose();
            throw new SshConnectionException(c.HostKeyFingerprint is null
                ? $"{c.Host} presented host key {seen}. Check it with the server's administrator and set hostKeyFingerprint to it."
                : $"{c.Host} presented host key {seen}, not the configured {c.HostKeyFingerprint}.");
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    private static bool Same(string expected, string actualBase64) =>
        string.Equals(expected.Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase).TrimEnd('='), actualBase64.TrimEnd('='), StringComparison.Ordinal);

    public static string Describe(SftpConnection c, string directory) => $"SFTP {c.Username}@{c.Host}:{c.Port}{(directory.StartsWith('/') ? "" : "/")}{directory}";

    /// <summary>A shell glob (<c>*.hl7</c>, <c>ORU_??.txt</c>) as an anchored regex.</summary>
    public static Regex Glob(string pattern) =>
        new("^" + Regex.Escape(pattern).Replace(@"\*", ".*", StringComparison.Ordinal).Replace(@"\?", ".", StringComparison.Ordinal) + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static string Join(string directory, string name) => directory.TrimEnd('/') + "/" + name;

    public static bool IsConnectionProblem(Exception ex) =>
        ex is SshException or SocketException or IOException or TimeoutException or ProxyException;
}

/// <summary>Polls a remote directory over SFTP, oldest file first. Files younger than <c>minAgeSeconds</c> are still
/// being written and are skipped. A file is moved or deleted only after every message in it has been accepted.</summary>
public sealed class SftpSourceConnector(SftpSource settings, ILogger logger) : ISourceConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly Regex _pattern = Sftp.Glob(settings.Pattern);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => Sftp.Describe(settings.Connection, settings.Directory);

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loop = PollAsync(handler, _cts.Token);
        return Task.CompletedTask;
    }

    private async Task PollAsync(MessageHandler handler, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, settings.PollSeconds)));
        try
        {
            do
            {
                try
                {
                    await Task.Run(() => ReadAsync(handler, ct), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (Sftp.IsConnectionProblem(ex) || ex is SftpPathNotFoundException or SftpPermissionDeniedException)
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

    private async Task ReadAsync(MessageHandler handler, CancellationToken ct)
    {
        using var client = Sftp.Connect(settings.Connection, TimeSpan.FromSeconds(30));
        var cutoff = DateTime.UtcNow.AddSeconds(-settings.MinAgeSeconds);
        var files = client.ListDirectory(settings.Directory)
            .Where(f => f.IsRegularFile && _pattern.IsMatch(f.Name) && f.LastWriteTimeUtc <= cutoff)
            .OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var text = client.ReadAllText(file.FullName, _encoding);
            var messages = settings.SplitBatch && settings.Batch is null ? BatchSplitter.SplitHl7(text) : [text];
            try
            {
                foreach (var (message, i) in messages.Select((m, i) => (m, i)))
                {
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["originalFilename"] = file.Name,
                        ["fileDirectory"] = settings.Directory,
                        ["fileSize"] = file.Length,
                        ["batchIndex"] = i,
                        ["remoteHost"] = settings.Connection.Host,
                        ["connector"] = "sftp",
                    };
                    await handler(new InboundMessage(message, sourceMap), ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("{Endpoint}: {File} left in place: {Error}", Endpoint, file.Name, ex.Message);
                return;
            }

            if (settings.MoveTo is { } moveTo)
            {
                if (!client.Exists(moveTo)) client.CreateDirectory(moveTo);
                var target = Sftp.Join(moveTo, file.Name);
                if (client.Exists(target)) target = Sftp.Join(moveTo, $"{Path.GetFileNameWithoutExtension(file.Name)}.{DateTime.UtcNow:yyyyMMddHHmmssfff}{Path.GetExtension(file.Name)}");
                client.RenameFile(file.FullName, target);
            }
            else
            {
                client.DeleteFile(file.FullName);
            }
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

/// <summary>Uploads each message as a file: written under a temporary name, then renamed, so a reader on the other
/// side never picks up a half-written file. Connection and login problems are retried, so messages wait in the queue
/// while credentials or a firewall are fixed.</summary>
public sealed class SftpDestinationConnector(SftpDestination settings) : IDestinationConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private SftpClient? _client;

    public string Endpoint => Sftp.Describe(settings.Connection, settings.Directory);

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var name = Template.Render(settings.FileName, message.Context, v => Regex.Replace(v, @"[/\\:*?""<>|\x00-\x1f]", "_", RegexOptions.None, TimeSpan.FromMilliseconds(100)));
        if (name.Split('/').Any(part => part is ".." or "") || name.StartsWith('/'))
            return SendResult.Permanent($"File name '{name}' leaves the target directory.");

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Upload(name, message.Content), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Sftp.IsConnectionProblem(ex) || ex is SftpPermissionDeniedException or SftpPathNotFoundException)
        {
            _client?.Dispose();
            _client = null;
            return SendResult.Transient(ex.Message);
        }
        finally
        {
            _lock.Release();
        }
    }

    private SendResult Upload(string name, string content)
    {
        if (_client is not { IsConnected: true })
        {
            _client?.Dispose();
            _client = Sftp.Connect(settings.Connection, TimeSpan.FromSeconds(settings.TimeoutSeconds));
        }
        var path = Sftp.Join(settings.Directory, name);
        EnsureDirectory(_client, path[..path.LastIndexOf('/')]);
        var temp = path + ".part";
        using (var stream = new MemoryStream(_encoding.GetBytes(content)))
            _client.UploadFile(stream, temp, canOverride: true);
        if (_client.Exists(path)) _client.DeleteFile(path);
        _client.RenameFile(temp, path);
        return SendResult.Ok(path);
    }

    private static void EnsureDirectory(SftpClient client, string directory)
    {
        if (directory.Length == 0 || client.Exists(directory)) return;
        var slash = directory.LastIndexOf('/');
        if (slash > 0) EnsureDirectory(client, directory[..slash]);
        client.CreateDirectory(directory);
    }

    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _lock.Dispose();
        return ValueTask.CompletedTask;
    }
}
