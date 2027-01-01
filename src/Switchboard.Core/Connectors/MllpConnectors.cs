using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Hl7;

namespace Switchboard.Connectors;

/// <summary>MLLP listener. Each connection is served on its own task; messages on one connection are processed
/// strictly in order, which is what senders expect when they wait for each ACK before the next message.</summary>
public sealed class MllpSourceConnector(MllpSource settings, ILogger logger) : ISourceConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private readonly HashSet<Task> _connections = [];
    private int _open;

    public string Endpoint => $"MLLP {settings.Host}:{settings.Port}";

    public int OpenConnections => Volatile.Read(ref _open);

    public Task StartAsync(MessageHandler handler, CancellationToken ct)
    {
        _cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _listener = new TcpListener(IPAddress.Parse(settings.Host), settings.Port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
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

    private async Task Serve(TcpClient client, MessageHandler handler, CancellationToken ct)
    {
        Interlocked.Increment(ref _open);
        var remote = client.Client.RemoteEndPoint?.ToString() ?? "?";
        logger.LogInformation("{Endpoint}: connection from {Remote}", Endpoint, remote);
        try
        {
            using (client)
            await using (var stream = new BufferedStream(client.GetStream(), 8192))
            {
                while (!ct.IsCancellationRequested)
                {
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    if (settings.IdleTimeoutSeconds > 0) idle.CancelAfter(TimeSpan.FromSeconds(settings.IdleTimeoutSeconds));
                    var message = await Mllp.ReadAsync(stream, _encoding, settings.MaxMessageBytes, idle.Token).ConfigureAwait(false);
                    if (message is null) break;
                    var sourceMap = new Dictionary<string, object?>
                    {
                        ["remoteAddress"] = remote,
                        ["localPort"] = settings.Port,
                        ["connector"] = "mllp",
                    };
                    var response = await handler(new InboundMessage(message, sourceMap), ct).ConfigureAwait(false);
                    if (response is not null)
                    {
                        await stream.WriteAsync(Mllp.Frame(response, _encoding), ct).ConfigureAwait(false);
                        await stream.FlushAsync(ct).ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("{Endpoint}: closing idle connection from {Remote}", Endpoint, remote);
        }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or OperationCanceledException)
        {
            if (!ct.IsCancellationRequested) logger.LogWarning("{Endpoint}: connection from {Remote} ended: {Error}", Endpoint, remote, ex.Message);
        }
        finally
        {
            Interlocked.Decrement(ref _open);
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
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None).ConfigureAwait(false);
}

/// <summary>MLLP sender. Keeps one connection open per destination and reconnects on the next send after a failure.
/// Sends are serialised: MLLP has no request ids, so the only safe way to pair an ACK with its message is one at a time.</summary>
public sealed class MllpDestinationConnector(MllpDestination settings, ILogger logger) : IDestinationConnector
{
    private readonly Encoding _encoding = TextEncodings.Get(settings.Encoding);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private TcpClient? _client;
    private Stream? _stream;

    public string Endpoint => $"MLLP {settings.Host}:{settings.Port}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            try
            {
                var stream = await ConnectAsync(timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(Mllp.Frame(message.Content, _encoding), timeout.Token).ConfigureAwait(false);
                await stream.FlushAsync(timeout.Token).ConfigureAwait(false);
                if (!settings.RequireAck)
                {
                    if (!settings.KeepConnectionOpen) Disconnect();
                    return SendResult.Ok(null);
                }
                var response = await Mllp.ReadAsync(stream, _encoding, 10 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                if (!settings.KeepConnectionOpen) Disconnect();
                if (response is null)
                {
                    Disconnect();
                    return SendResult.Transient("Connection closed before an ACK was received.");
                }
                return Interpret(response);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                Disconnect();
                return SendResult.Transient($"No ACK within {settings.TimeoutSeconds} s.");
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

    private static SendResult Interpret(string response)
    {
        if (Acknowledgement.Read(response) is not { } ack) return SendResult.Transient("Response is not an HL7 ACK.", response);
        if (AckCode.IsPositive(ack.Code)) return SendResult.Ok(response);
        var error = $"{ack.Code}{(ack.Text.Length > 0 ? ": " + ack.Text : "")}";
        return AckCode.IsPermanentFailure(ack.Code) ? SendResult.Permanent(error, response) : SendResult.Transient(error, response);
    }

    private async Task<Stream> ConnectAsync(CancellationToken ct)
    {
        if (_client is { Connected: true } && _stream is not null) return _stream;
        Disconnect();
        var client = new TcpClient { NoDelay = true };
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, ct).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }
        logger.LogInformation("{Endpoint}: connected", Endpoint);
        _client = client;
        _stream = new BufferedStream(client.GetStream(), 8192);
        return _stream;
    }

    private void Disconnect()
    {
        _stream?.Dispose();
        _client?.Dispose();
        _stream = null;
        _client = null;
    }

    public ValueTask DisposeAsync()
    {
        Disconnect();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
