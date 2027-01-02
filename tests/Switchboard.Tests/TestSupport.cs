using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Hl7;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Tests;

/// <summary>An engine with a throw-away SQLite store.</summary>
public sealed class TestEngine : IAsyncDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "switchboard-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteMessageStore _store;
    private readonly HttpClient _http;

    private TestEngine(ScriptLimits? limits, TimeProvider? time, HttpClient? http)
    {
        _http = http ?? new HttpClient();
        System.IO.Directory.CreateDirectory(_dir);
        _store = new SqliteMessageStore(Path.Combine(_dir, "messages.db"));
        Engine = new ChannelEngine(_store, new HttpSourceRegistry(), _http, limits ?? new ScriptLimits(), NullLoggerFactory.Instance, time,
            new AttachmentStore(Path.Combine(_dir, "attachments")));
    }

    public ChannelEngine Engine { get; }

    public IMessageStore Store => _store;

    public string Directory => _dir;

    /// <param name="http">Client for HTTP and S3 destinations; disposed with the engine.</param>
    public static async Task<TestEngine> CreateAsync(ScriptLimits? limits = null, TimeProvider? time = null, HttpClient? http = null)
    {
        var e = new TestEngine(limits, time, http);
        await e._store.InitializeAsync(CancellationToken.None);
        return e;
    }

    public async Task<ChannelRuntime> DeployAsync(ChannelDefinition channel)
    {
        await Engine.DeployAsync(channel, CancellationToken.None);
        var runtime = Engine.Find(channel.Id)!;
        Assert.True(runtime.State == ChannelState.Started, $"channel did not start: {runtime.LastError}");
        return runtime;
    }

    public Task<ProcessResult> SendAsync(string channelId, string message) => Engine.SendAsync(channelId, message, CancellationToken.None);

    public async Task<MessageDetail> WaitForAsync(long id, Func<MessageDetail, bool> condition, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        MessageDetail? last = null;
        while (DateTime.UtcNow < deadline)
        {
            last = await Store.GetAsync(id, CancellationToken.None);
            if (last is not null && condition(last)) return last;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Message {id} did not reach the expected state; last status {last?.Message.Status}, destinations " +
            string.Join(", ", last?.Destinations.Select(d => $"{d.Name}={d.Status}({d.Error})") ?? []));
    }

    public async ValueTask DisposeAsync()
    {
        await Engine.DisposeAsync();
        _store.Dispose();
        _http.Dispose();
        try
        {
            System.IO.Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    public static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}

/// <summary>A fake HL7 receiver (EMR, LIS) that records what it gets and answers with a configurable ACK code.</summary>
/// <summary>A clock the test moves by hand.</summary>
public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public override DateTimeOffset GetUtcNow() => _now;

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public void Advance(TimeSpan by) => _now += by;
}

public sealed class FakeReceiver : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public FakeReceiver(int port = 0)
    {
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync();
    }

    public int Port { get; }

    public List<string> Received { get; } = [];

    /// <summary>ACK code to answer with; a function lets a test change its mind per message.</summary>
    public Func<Hl7Message, string> Code { get; set; } = _ => AckCode.Accept;

    /// <summary>Awaited before each ACK is written, so a test can hold a sender mid-send.</summary>
    public Func<Hl7Message, Task> Gate { get; set; } = _ => Task.CompletedTask;

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                while (await Mllp.ReadAsync(stream, Encoding.UTF8, 1 << 20, _cts.Token) is { } text)
                {
                    var m = Hl7Message.Parse(text);
                    lock (Received) Received.Add(text);
                    await Gate(m);
                    var ack = Acknowledgement.Create(m, Code(m), Code(m) == AckCode.Accept ? null : "rejected by test");
                    await stream.WriteAsync(Mllp.Frame(ack.ToString(), Encoding.UTF8), _cts.Token);
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException)
            {
            }
        }
    }

    public string[] Snapshot()
    {
        lock (Received) return [.. Received];
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        _cts.Dispose();
    }
}

public static class Samples
{
    public static string Adt(string controlId = "1", string mrn = "MRN1", string ward = "ICU", string trigger = "A01", string name = "Doe^Jane") =>
        $"MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^{trigger}|{controlId}|P|2.5\r" +
        $"EVN|{trigger}|20270101120000\r" +
        $"PID|1||{mrn}^^^NORTH^MR||{name}||19800101|F\r" +
        $"PV1|1|I|{ward}^01^A\r";

    public static string Oru(string controlId = "9") =>
        $"MSH|^~\\&|LAB|NORTH|EMR|NORTH|20270101120000||ORU^R01|{controlId}|P|2.5\r" +
        "PID|1||MRN1^^^NORTH^MR||Doe^Jane\r" +
        "OBR|1|ORD1||CBC^Complete blood count\r" +
        "OBX|1|NM|718-7^Hemoglobin^LN||13.2|g/dL|12-16|N|||F\r" +
        "OBX|2|NM|777-3^Platelets^LN||95|10*3/uL|150-400|L|||F\r";

    public static ChannelDefinition Channel(string id, SourceDefinition? source = null, params DestinationDefinition[] destinations) => new()
    {
        Id = id,
        Name = id,
        Source = source ?? new ChannelSource(),
        Destinations = destinations,
    };

    public static ScriptDestination Capture(string name = "capture") =>
        new() { Name = name, Code = "globalMap.put(destinationName + ':' + messageId, msg.toString()); return 'ok';" };
}
