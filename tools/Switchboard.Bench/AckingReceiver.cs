using System.Net;
using System.Net.Sockets;
using System.Text;
using Switchboard.Hl7;

namespace Switchboard.Bench;

/// <summary>
/// Stands in for the downstream system (an EMR): accepts MLLP connections on a free loopback port and answers every
/// message with AA. It does as little as possible so the numbers describe the engine, not the receiver.
/// </summary>
public sealed class AckingReceiver : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _connections = [];
    private readonly Task _accept;
    private long _received;

    public AckingReceiver()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _accept = AcceptAsync();
    }

    public int Port { get; }

    public long Received => Interlocked.Read(ref _received);

    /// <summary>Waits until <paramref name="count"/> messages have arrived in total, polling briefly. Returns false
    /// when <paramref name="timeout"/> passes first.</summary>
    public async Task<bool> WaitForAsync(long count, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (Received < count)
        {
            if (DateTime.UtcNow > deadline) return false;
            await Task.Delay(5, ct).ConfigureAwait(false);
        }
        return true;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                client.NoDelay = true;
                lock (_connections) _connections.Add(ServeAsync(client));
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        await using (var stream = new BufferedStream(client.GetStream(), 8192))
        {
            try
            {
                while (await Mllp.ReadAsync(stream, Encoding.UTF8, 1 << 20, _cts.Token).ConfigureAwait(false) is { } text)
                {
                    var ack = Acknowledgement.Create(Hl7Message.Parse(text), AckCode.Accept);
                    Interlocked.Increment(ref _received);
                    await stream.WriteAsync(Mllp.Frame(ack.ToString(), Encoding.UTF8), _cts.Token).ConfigureAwait(false);
                    await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        await _accept.ConfigureAwait(false);
        Task[] open;
        lock (_connections) open = [.. _connections];
        await Task.WhenAll(open).ConfigureAwait(false);
        _cts.Dispose();
    }
}
