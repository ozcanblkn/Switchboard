using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Hl7;

namespace Switchboard.Connectors;

/// <summary>TCP listener, MLLP by default. Each connection is served on its own task; messages on one connection are
/// processed strictly in order, which is what senders expect when they wait for each ACK before the next message.
/// In client mode it connects out to the remote host instead and reads what that side sends.</summary>
public sealed class MllpSourceConnector(MllpSource settings, ILogger logger) : ISourceConnector, IReportsActivity
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly TcpFrame _frame = TcpFrame.Create(settings.Framing, settings.StartBytes, settings.EndBytes, settings.RawPauseMilliseconds);
    private TcpListener? _listener;
    private X509Certificate2? _certificate;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private readonly HashSet<Task> _connections = [];
    private int _open;

    public string Endpoint => $"{Protocol(settings.Framing, settings.Tls)} {(settings.Mode == TcpMode.Client ? "client to " : "")}{settings.Host}:{settings.Port}";

    public int OpenConnections => Volatile.Read(ref _open);

    public ConnectorActivity? Activity { get; set; }

    internal static string Protocol(TcpFraming framing, TcpTls? tls) =>
        (framing == TcpFraming.Mllp ? "MLLP" : "TCP") + (tls is null ? "" : "/TLS");

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (settings.Tls is { } tls)
        {
            _certificate = TcpSecurity.LoadCertificate(tls);
            if (_certificate is null && settings.Mode == TcpMode.Server) throw new InvalidOperationException("A TLS listener needs tls.certificatePath.");
        }
        if (settings.Mode == TcpMode.Client)
        {
            _acceptLoop = ClientLoop(handler, _cts.Token);
            return Task.CompletedTask;
        }
        _listener = new TcpListener(IPAddress.Parse(settings.Host), settings.Port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Activity?.Listening(true, Endpoint);
        _acceptLoop = AcceptLoop(handler, _cts.Token);
        return Task.CompletedTask;
    }

    private async Task AcceptLoop(MessageHandler handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException && ct.IsCancellationRequested)
            {
                return;
            }
            if (OpenConnections >= settings.MaxConnections)
            {
                logger.LogWarning("{Endpoint}: refusing {Remote}, {Max} connections already open", Endpoint, client.Client.RemoteEndPoint, settings.MaxConnections);
                client.Dispose();
                continue;
            }
            var task = Serve(client, handler, ct);
            lock (_connections) _connections.Add(task);
            _ = task.ContinueWith(t => { lock (_connections) _connections.Remove(t); }, TaskScheduler.Default);
        }
    }

    /// <summary>Client mode: one connection to the remote side, opened again after it drops or fails.</summary>
    private async Task ClientLoop(MessageHandler handler, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(settings.Host, settings.Port, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or IOException)
            {
                client.Dispose();
                logger.LogWarning("{Endpoint}: could not connect: {Error}", Endpoint, ex.Message);
                Activity?.Failed($"Could not connect to {settings.Host}:{settings.Port}: {ex.Message}");
                if (!await DelayAsync(ct).ConfigureAwait(false)) return;
                continue;
            }
            catch (OperationCanceledException)
            {
                client.Dispose();
                return;
            }
            await Serve(client, handler, ct).ConfigureAwait(false);
            if (!await DelayAsync(ct).ConfigureAwait(false)) return;
        }
    }

    private async Task<bool> DelayAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, settings.ReconnectSeconds)), ct).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task Serve(TcpClient client, MessageHandler handler, CancellationToken ct)
    {
        Interlocked.Increment(ref _open);
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        logger.LogInformation("{Endpoint}: connection {Direction} {Remote}", Endpoint, settings.Mode == TcpMode.Client ? "to" : "from", remote);
        Activity?.Connected(remote);
        string? ended = null;
        Stream? stream = null;
        try
        {
            using (client)
            {
                stream = client.GetStream();
                if (settings.Tls is { } tls)
                {
                    using var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    handshake.CancelAfter(TimeSpan.FromSeconds(30));
                    stream = settings.Mode == TcpMode.Client
                        ? await TcpSecurity.AuthenticateAsClientAsync(stream, tls, settings.Host, _certificate, handshake.Token).ConfigureAwait(false)
                        : await TcpSecurity.AuthenticateAsServerAsync(stream, tls, _certificate!, handshake.Token).ConfigureAwait(false);
                }
                var reader = new TcpReader(stream, _frame, _encoding, settings.MaxMessageBytes, ct);
                while (!ct.IsCancellationRequested)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (settings.IdleTimeoutSeconds > 0) idle.CancelAfter(TimeSpan.FromSeconds(settings.IdleTimeoutSeconds));
                    var message = await reader.ReadAsync(idle.Token).ConfigureAwait(false);
                    if (message is null) break;
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["remoteAddress"] = remote,
                        ["localPort"] = settings.Mode == TcpMode.Client ? ((IPEndPoint?)client.Client.LocalEndPoint)?.Port : settings.Port,
                        ["connector"] = settings.Framing == TcpFraming.Mllp ? "mllp" : "tcp",
                    };
                    if (stream is System.Net.Security.SslStream { RemoteCertificate: { } peer }) sourceMap["clientCertificate"] = peer.Subject;
                    var response = await handler(new InboundMessage(message, sourceMap), ct).ConfigureAwait(false);
                    if (response is not null)
                    {
                        await stream.WriteAsync(_frame.Wrap(response, _encoding), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("{Endpoint}: closing idle connection {Remote}", Endpoint, remote);
            ended = "idle timeout";
        }
        catch (AuthenticationException ex)
        {
            logger.LogWarning("{Endpoint}: TLS with {Remote} failed: {Error}", Endpoint, remote, ex.Message);
            ended = $"TLS failed: {ex.Message}";
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or OperationCanceledException or ObjectDisposedException)
        {
            if (!ct.IsCancellationRequested) logger.LogWarning("{Endpoint}: connection {Remote} ended: {Error}", Endpoint, remote, ex.Message);
            if (!ct.IsCancellationRequested) ended = ex.Message;
        }
        finally
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            Interlocked.Decrement(ref _open);
            Activity?.Disconnected(remote, ended);
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        if (_cts is null) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener?.Stop();
        Task[] open;
        lock (_connections) open = [.. _connections];
        try
        {
            await Task.WhenAll([.. open, _acceptLoop ?? Task.CompletedTask]).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            logger.LogWarning("{Endpoint}: {Count} connections did not close within 5 s", Endpoint, open.Length);
        }
        _cts.Dispose();
        _cts = null;
        _certificate?.Dispose();
        _certificate = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

/// <summary>TCP sender, MLLP by default. Keeps one connection open per destination and reconnects on the next send
/// after a failure. Sends are serialised: MLLP has no request ids, so the only safe way to pair an ACK with its
/// message is one at a time.</summary>
public sealed class MllpDestinationConnector(MllpDestination settings, ILogger logger) : IDestinationConnector, IReportsActivity
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly TcpFrame _frame = TcpFrame.Create(settings.Framing, settings.StartBytes, settings.EndBytes, settings.RawPauseMilliseconds);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _client;
    private Stream? _stream;
    private TcpReader? _reader;
    private CancellationTokenSource? _connection;
    private X509Certificate2? _certificate;

    public string Endpoint => $"{MllpSourceConnector.Protocol(settings.Framing, settings.Tls)} {settings.Host}:{settings.Port}";

    public ConnectorActivity? Activity { get; set; }

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            if (settings.Tls is { CertificatePath: { Length: > 0 } path } tls && _certificate is null)
            {
                try
                {
                    _certificate = TcpSecurity.LoadCertificate(tls);
                }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
                {
                    // fixed on the server, so the message waits in the queue for it
                    return SendResult.Transient($"Could not load the client certificate {path}: {ex.Message}");
                }
            }
            try
            {
                var (stream, reader) = await ConnectAsync(timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(_frame.Wrap(message.Content, _encoding), timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                if (!settings.RequireAck)
                {
                    if (!settings.KeepConnectionOpen) Disconnect();
                    return SendResult.Ok(null);
                }
                Activity?.WaitingForResponse();
                var response = await reader.ReadAsync(timeout.Token).ConfigureAwait(false);
                if (!settings.KeepConnectionOpen) Disconnect();
                if (response is null)
                {
                    Disconnect();
                    return SendResult.Transient("Connection closed before an ACK was received.");
                }
                return Interpret(response, message.Content);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Disconnect();
                return SendResult.Transient($"No ACK within {settings.TimeoutSeconds} s.");
            }
            catch (AuthenticationException ex)
            {
                Disconnect();
                return SendResult.Transient(ex.Message);
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException)
            {
                Disconnect();
                return SendResult.Transient($"{Endpoint}: {ex.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private SendResult Interpret(string response, string sent)
    {
        if (Acknowledgement.Read(response) is not { } ack) return SendResult.Transient("Response is not an HL7 ACK.", response);
        if (settings.ValidateControlId && Hl7Message.TryParse(sent, out var original, out _) && Hl7Message.TryParse(response, out var reply, out _)
            && !string.Equals(reply!.Get("MSA-2"), original!.ControlId, StringComparison.Ordinal))
        {
            // the connection is out of step; a fresh one cannot deliver a stale ACK
            Disconnect();
            return SendResult.Transient($"The ACK is for control id '{reply.Get("MSA-2")}', not '{original.ControlId}'.", response);
        }
        if (settings.SuccessCodes is { } accepted ? accepted.Contains(ack.Code, StringComparer.Ordinal) : AckCode.IsPositive(ack.Code)) return SendResult.Ok(response);
        // a positive code the channel does not accept will not change on a retry
        if (settings.SuccessCodes is { } listed && AckCode.IsPositive(ack.Code))
            return SendResult.Permanent($"{ack.Code} is not one of the accepted codes ({string.Join(", ", listed)}).", response);
        var error = $"{ack.Code}{(ack.Text.Length > 0 ? ": " + ack.Text : "")}";
        return AckCode.IsPermanentFailure(ack.Code) ? SendResult.Permanent(error, response) : SendResult.Transient(error, response);
    }

    private async Task<(Stream, TcpReader)> ConnectAsync(CancellationToken ct)
    {
        if (_client is { Connected: true } && _stream is not null && _reader is not null) return (_stream, _reader);
        Disconnect();
        var client = new TcpClient { NoDelay = true };
        Stream? stream = null;
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, ct).ConfigureAwait(false);
            stream = client.GetStream();
            if (settings.Tls is { } tls)
            {
                stream = await TcpSecurity.AuthenticateAsClientAsync(stream, tls, settings.Host, _certificate, ct).ConfigureAwait(false);
            }
        }
        catch
        {
            if (stream is not null) await stream.DisposeAsync().ConfigureAwait(false);
            client.Dispose();
            throw;
        }
        logger.LogInformation("{Endpoint}: connected", Endpoint);
        Activity?.Connected($"{settings.Host}:{settings.Port}");
        _client = client;
        _stream = stream;
        _connection = new CancellationTokenSource();
        _reader = new TcpReader(stream, _frame, _encoding, 10 * 1024 * 1024, _connection.Token);
        return (stream, _reader);
    }

    private void Disconnect()
    {
        if (_client is not null) Activity?.Disconnected($"{settings.Host}:{settings.Port}");
        _connection?.Cancel();
        _connection?.Dispose();
        _stream?.Dispose();
        _client?.Dispose();
        _connection = null;
        _reader = null;
        _stream = null;
        _client = null;
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        _gate.Dispose();
        _certificate?.Dispose();
        return ValueTask.CompletedTask;
    }
}
