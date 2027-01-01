using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Switchboard.Connectors;
using Switchboard.Hl7;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Bench;

/// <summary>
/// Runs one scenario end to end in this process: a fresh SQLite store in a temporary folder, a channel engine with
/// the scenario's channel, a receiver that ACKs, and <see cref="BenchOptions.Connections"/> MLLP clients that each
/// send a message, wait for its ACK and send the next, the way a real sender behaves.
/// </summary>
public static class BenchmarkHarness
{
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromMinutes(5);

    /// <exception cref="ArgumentException"><paramref name="scenario"/> is not one of <see cref="Scenarios.All"/>.</exception>
    public static async Task<BenchResult> RunAsync(string scenario, BenchOptions options, CancellationToken ct)
    {
        if (!Scenarios.All.Contains(scenario)) throw new ArgumentException($"Unknown scenario '{scenario}'.", nameof(scenario));
        var dir = Path.Combine(Path.GetTempPath(), "switchboard-bench", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var store = new SqliteMessageStore(Path.Combine(dir, "messages.db"));
        using var http = new HttpClient();
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await using var receiver = new AckingReceiver();
            await using var engine = new ChannelEngine(store, new HttpSourceRegistry(), http, new ScriptLimits(), NullLoggerFactory.Instance);
            var port = FreePort();
            var channel = Scenarios.Build(scenario, port, receiver.Port);
            await engine.DeployAsync(channel, ct).ConfigureAwait(false);
            if (engine.Find(channel.Id) is not { State: ChannelState.Started })
                throw new InvalidOperationException($"The benchmark channel did not start: {engine.Find(channel.Id)?.LastError}");

            var clients = new List<MllpClient>(options.Connections);
            try
            {
                for (var i = 0; i < options.Connections; i++) clients.Add(await MllpClient.ConnectAsync(port, ct).ConfigureAwait(false));

                // warm-up: JIT, script cache, SQLite page cache and connection pool, TCP connections, then let a queue drain
                await DriveAsync(clients, options.Warmup, firstSequence: 0, latencies: null, ct).ConfigureAwait(false);
                if (!await receiver.WaitForAsync(options.Warmup, DrainTimeout, ct).ConfigureAwait(false))
                    throw new TimeoutException("The receiver did not get the warm-up messages.");

                var latencies = new long[options.Messages];
                var started = Stopwatch.GetTimestamp();
                var errors = await DriveAsync(clients, options.Messages, firstSequence: options.Warmup, latencies, ct).ConfigureAwait(false);
                var elapsed = Stopwatch.GetElapsedTime(started);

                double? drain = null;
                if (scenario == Scenarios.Queued)
                {
                    // ACKs only say the message is stored; delivery finishes when the queue worker has sent everything
                    if (!await receiver.WaitForAsync(options.Warmup + options.Messages, DrainTimeout, ct).ConfigureAwait(false))
                        throw new TimeoutException($"The queue did not drain within {DrainTimeout.TotalMinutes} minutes.");
                    drain = Stopwatch.GetElapsedTime(started).TotalSeconds;
                }

                return new BenchResult(scenario, options.Messages, options.Connections, options.Warmup, elapsed.TotalSeconds,
                    options.Messages / elapsed.TotalSeconds, LatencySummary.FromTicks(latencies, Stopwatch.Frequency), errors,
                    receiver.Received - options.Warmup, drain);
            }
            finally
            {
                foreach (var c in clients) c.Dispose();
            }
        }
        finally
        {
            store.Dispose();
            try
            {
                Directory.Delete(dir, recursive: true);
            }
            catch (IOException)
            {
                // SQLite may still hold the WAL file for a moment on Windows; the folder is under the temp directory
            }
        }
    }

    /// <summary>Sends <paramref name="count"/> messages over all clients at once. Each client takes the next sequence
    /// number from a shared counter, so a slow connection does not hold back the others. Returns how many ACKs
    /// were not AA.</summary>
    private static async Task<int> DriveAsync(List<MllpClient> clients, int count, long firstSequence, long[]? latencies, CancellationToken ct)
    {
        var next = -1;
        var errors = 0;
        await Task.WhenAll(clients.Select(client => Task.Run(async () =>
        {
            int i;
            while ((i = Interlocked.Increment(ref next)) < count)
            {
                var frame = Mllp.Frame(SyntheticAdt.Create(firstSequence + i), Encoding.UTF8);
                var sent = Stopwatch.GetTimestamp();
                var ack = await client.SendAsync(frame, ct).ConfigureAwait(false);
                var took = Stopwatch.GetTimestamp() - sent;
                if (latencies is not null) latencies[i] = took;
                if (!ack.Contains("\rMSA|AA|", StringComparison.Ordinal)) Interlocked.Increment(ref errors);
            }
        }, ct))).ConfigureAwait(false);
        return errors;
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class MllpClient : IDisposable
    {
        private readonly TcpClient _tcp;
        private readonly BufferedStream _stream;

        private MllpClient(TcpClient tcp)
        {
            _tcp = tcp;
            _stream = new BufferedStream(tcp.GetStream(), 8192);
        }

        public static async Task<MllpClient> ConnectAsync(int port, CancellationToken ct)
        {
            var tcp = new TcpClient { NoDelay = true };
            await tcp.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
            return new MllpClient(tcp);
        }

        public async Task<string> SendAsync(byte[] frame, CancellationToken ct)
        {
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            return await Mllp.ReadAsync(_stream, Encoding.UTF8, 1 << 20, ct).ConfigureAwait(false)
                ?? throw new IOException("The engine closed the connection before it sent an ACK.");
        }

        public void Dispose()
        {
            _stream.Dispose();
            _tcp.Dispose();
        }
    }
}
