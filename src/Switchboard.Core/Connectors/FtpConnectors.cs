using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using FluentFTP;
using FluentFTP.Exceptions;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

public static class Ftp
{
    public static int PortOf(FtpConnection c) => c.Port > 0 ? c.Port : c.Security == FtpSecurity.Implicit ? 990 : 21;

    public static AsyncFtpClient Create(FtpConnection c, TimeSpan timeout)
    {
        var ms = (int)timeout.TotalMilliseconds;
        var config = new FtpConfig
        {
            EncryptionMode = c.Security switch
            {
                FtpSecurity.Explicit => FtpEncryptionMode.Explicit,
                FtpSecurity.Implicit => FtpEncryptionMode.Implicit,
                _ => FtpEncryptionMode.None,
            },
            DataConnectionType = c.Passive ? FtpDataConnectionType.AutoPassive : FtpDataConnectionType.AutoActive,
            ConnectTimeout = ms,
            ReadTimeout = ms,
            DataConnectionConnectTimeout = ms,
            DataConnectionReadTimeout = ms,
            // checked in the handler below, so a pinned self-signed certificate can be accepted
            ValidateAnyCertificate = false,
            // MLSD and MDTM report UTC; only plain LIST output is in the server's local time
            TimeConversion = FtpDate.ServerTime,
        };
        var password = c.Password is null ? "" : Template.ResolveEnvironment(c.Password);
        var client = new AsyncFtpClient(c.Host, c.Username, password, PortOf(c), config);
        client.ValidateCertificate += (_, e) =>
            e.Accept = c.TrustAnyCertificate
                || e.PolicyErrors == System.Net.Security.SslPolicyErrors.None
                || (c.CertificateFingerprint is { } pinned && e.Certificate is not null && SameFingerprint(pinned, e.Certificate.GetRawCertData()));
        return client;
    }

    public static async Task<AsyncFtpClient> ConnectAsync(FtpConnection c, TimeSpan timeout, CancellationToken ct)
    {
        var client = Create(c, timeout);
        try
        {
            await client.Connect(ct).ConfigureAwait(false);
            return client;
        }
        catch (Exception ex) when (IsCertificateProblem(ex))
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw new AuthenticationException($"{c.Host} presented a certificate that is not trusted. Install its issuer, or set certificateFingerprint to its SHA-256 hash.", ex);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static bool SameFingerprint(string expected, byte[] certificate) =>
        string.Equals(Normalise(expected), Convert.ToHexString(SHA256.HashData(certificate)), StringComparison.Ordinal);

    public static string Normalise(string fingerprint) =>
        new([.. fingerprint.Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase).Where(char.IsAsciiHexDigit).Select(char.ToUpperInvariant)]);

    private static bool IsCertificateProblem(Exception ex) =>
        ex is FtpInvalidCertificateException || ex is AuthenticationException || ex.InnerException is FtpInvalidCertificateException or AuthenticationException;

    public static string Describe(FtpConnection c, string directory) =>
        $"{(c.Security == FtpSecurity.None ? "FTP" : "FTPS")} {c.Username}@{c.Host}:{PortOf(c)}{(directory.StartsWith('/') ? "" : "/")}{directory}";

    /// <summary>Network, login and server refusals that may clear up: the message waits and the poll tries again.</summary>
    public static bool IsConnectionProblem(Exception ex) =>
        ex is FtpException or SocketException or IOException or TimeoutException or AuthenticationException;
}

/// <summary>Polls a remote directory over FTP or FTPS, oldest file first, with the same rules as the SFTP reader:
/// files younger than <c>minAgeSeconds</c> are skipped, and a file is moved or deleted only after every message in it
/// has been accepted.</summary>
public sealed class FtpSourceConnector(FtpSource settings, ILogger logger) : ISourceConnector, IReportsActivity
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly Regex _pattern = RemoteFiles.Glob(settings.Pattern);
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public string Endpoint => Ftp.Describe(settings.Connection, settings.Directory);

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
                catch (Exception ex) when (Ftp.IsConnectionProblem(ex))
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
        await using var client = await Ftp.ConnectAsync(settings.Connection, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
        var cutoff = DateTime.UtcNow.AddSeconds(-settings.MinAgeSeconds);
        var files = (await client.GetListing(settings.Directory, FtpListOption.Modify, ct).ConfigureAwait(false))
            .Where(f => f.Type == FtpObjectType.File && _pattern.IsMatch(f.Name) && f.Modified <= cutoff)
            .OrderBy(f => f.Modified).ThenBy(f => f.Name, StringComparer.Ordinal)
            .ToList();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var path = RemoteFiles.Join(settings.Directory, file.Name);
            var text = _encoding.GetString(await client.DownloadBytes(path, ct).ConfigureAwait(false));
            var messages = settings.SplitBatch && settings.Batch is null ? BatchSplitter.SplitHl7(text) : [text];
            try
            {
                foreach (var (message, i) in messages.Select((m, i) => (m, i)))
                {
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["originalFilename"] = file.Name,
                        ["fileDirectory"] = settings.Directory,
                        ["fileSize"] = file.Size,
                        ["batchIndex"] = i,
                        ["remoteHost"] = settings.Connection.Host,
                        ["connector"] = "ftp",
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
                if (!await client.DirectoryExists(moveTo, ct).ConfigureAwait(false)) await client.CreateDirectory(moveTo, true, ct).ConfigureAwait(false);
                var target = RemoteFiles.Join(moveTo, file.Name);
                if (await client.FileExists(target, ct).ConfigureAwait(false)) target = RemoteFiles.Join(moveTo, RemoteFiles.Stamped(file.Name));
                await client.Rename(path, target, ct).ConfigureAwait(false);
            }
            else
            {
                await client.DeleteFile(path, ct).ConfigureAwait(false);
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

/// <summary>Uploads each message under a temporary name and renames it once complete, so a reader on the other side
/// never picks up half a file. Connection, login and server errors are retried from the queue.</summary>
public sealed class FtpDestinationConnector(FtpDestination settings) : IDestinationConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly SemaphoreSlim _lock = new(1, 1);
    private AsyncFtpClient? _client;

    public string Endpoint => Ftp.Describe(settings.Connection, settings.Directory);

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        if (RemoteFiles.RenderName(settings.FileName, message.Context, out var name) is { } invalid) return SendResult.Permanent(invalid);

        await _lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not { IsConnected: true })
            {
                if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
                _client = null;
                _client = await Ftp.ConnectAsync(settings.Connection, TimeSpan.FromSeconds(settings.TimeoutSeconds), ct).ConfigureAwait(false);
            }
            var path = RemoteFiles.Join(settings.Directory, name);
            var temp = path + ".part";
            var status = await _client.UploadBytes(_encoding.GetBytes(message.Content), temp, FtpRemoteExists.Overwrite, createRemoteDir: true, token: ct).ConfigureAwait(false);
            if (status != FtpStatus.Success) return SendResult.Transient($"Upload of {temp} did not complete.");
            // RNTO over an existing file fails on some servers (IIS among them), so clear the way first
            if (await _client.FileExists(path, ct).ConfigureAwait(false)) await _client.DeleteFile(path, ct).ConfigureAwait(false);
            await _client.Rename(temp, path, ct).ConfigureAwait(false);
            return SendResult.Ok(path);
        }
        catch (Exception ex) when (Ftp.IsConnectionProblem(ex))
        {
            if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
            _client = null;
            return SendResult.Transient(ex.Message);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
        _lock.Dispose();
    }
}
