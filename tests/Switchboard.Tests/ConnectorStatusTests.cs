using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;

namespace Switchboard.Tests;

public sealed class ConnectorActivityTests
{
    private static readonly DateTimeOffset Start = new(2027, 1, 2, 9, 0, 0, TimeSpan.Zero);

    private static (ConnectorActivity Activity, ManualTime Time) Create(string name = "source")
    {
        var time = new ManualTime(Start);
        return (new ConnectorActivity(name, new ConnectionLog(), time), time);
    }

    [Fact]
    public void A_listener_counts_its_connections_and_is_receiving_while_a_message_is_processed()
    {
        var (a, time) = Create();
        Assert.Equal(ConnectorState.Idle, a.Snapshot().State);

        a.Listening(true, "MLLP 0.0.0.0:6661");
        Assert.Equal(ConnectorState.Listening, a.Snapshot().State);

        time.Advance(TimeSpan.FromSeconds(5));
        a.Connected("10.0.0.5:51000");
        a.Connected("10.0.0.6:51001");
        var connected = a.Snapshot();
        Assert.Equal((ConnectorState.Connected, 2, "Connected (2 connections)"), (connected.State, connected.Connections, connected.Text));
        Assert.Equal(Start.AddSeconds(5), connected.Since);

        a.ReceiveStarted();
        Assert.Equal(ConnectorState.Receiving, a.Snapshot().State);
        a.ReceiveFinished();
        a.Disconnected("10.0.0.5:51000");
        Assert.Equal("Connected (1 connection)", a.Snapshot().Text);
        a.Disconnected("10.0.0.6:51001", "idle timeout");
        Assert.Equal(ConnectorState.Listening, a.Snapshot().State);

        a.Reset();
        Assert.Equal(ConnectorState.Idle, a.Snapshot().State);
        var events = a.Log.Snapshot();
        Assert.Equal(["closed", "disconnected", "disconnected", "connected", "connected", "listening"], events.Select(e => e.Kind));
        Assert.Equal(("10.0.0.6:51001", "idle timeout"), (events[1].Peer, events[1].Detail));
        Assert.All(events, e => Assert.Equal("source", e.Connector));
    }

    [Fact]
    public void A_destination_reports_sending_waiting_errors_and_its_queue()
    {
        var (a, _) = Create("EMR");
        a.SendStarted();
        Assert.Equal(ConnectorState.Sending, a.Snapshot().State);
        a.WaitingForResponse();
        Assert.Equal((ConnectorState.WaitingForResponse, "Waiting for response"), (a.Snapshot().State, a.Snapshot().Text));
        a.SendFinished(TimeSpan.FromMilliseconds(12));
        Assert.Equal(ConnectorState.Idle, a.Snapshot().State);

        // a queue outranks idle, but not an error
        Assert.Equal((ConnectorState.Queued, "Queued (3)"), (a.Snapshot(queued: 3).State, a.Snapshot(queued: 3).Text));
        a.SendStarted();
        a.SendFailed(retrying: true, "AE: Patient Doe^Jane unknown");
        var failed = a.Snapshot(queued: 3);
        Assert.Equal((ConnectorState.Error, "AE: Patient Doe^Jane unknown"), (failed.State, failed.Error));

        a.SendStarted();
        a.SendFinished(TimeSpan.FromMilliseconds(8));
        Assert.Null(a.Snapshot().Error);

        var events = a.Log.Snapshot();
        Assert.Equal(["send finished", "send started", "send failed", "send started", "send finished", "send started"], events.Select(e => e.Kind));
        Assert.Equal("will retry", events[2].Detail);
        // a receiver's rejection can quote the message, so its text stays out of the log
        Assert.DoesNotContain(events, e => (e.Detail ?? "").Contains("Doe", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_poll_is_reported_with_the_number_of_messages_or_its_error()
    {
        var (a, _) = Create();
        MessageHandler handler = (_, _) => Task.FromResult<string?>(null);

        await a.PollAsync(handler, async h =>
        {
            Assert.Equal(ConnectorState.Polling, a.Snapshot().State);
            await h(new InboundMessage("one", new Dictionary<string, object?>()), CancellationToken.None);
            await h(new InboundMessage("two", new Dictionary<string, object?>()), CancellationToken.None);
        });
        Assert.Equal(ConnectorState.Idle, a.Snapshot().State);
        Assert.Equal("2 messages", a.Log.Snapshot()[0].Detail);

        await Assert.ThrowsAsync<IOException>(() => a.PollAsync(handler, _ => throw new IOException("share not mounted")));
        Assert.Equal((ConnectorState.Error, "share not mounted"), (a.Snapshot().State, a.Snapshot().Error));
        Assert.Equal("poll failed", a.Log.Snapshot()[0].Kind);

        await a.PollAsync(handler, _ => Task.CompletedTask);
        Assert.Equal(ConnectorState.Idle, a.Snapshot().State);
    }

    [Fact]
    public void The_log_keeps_the_most_recent_events_only()
    {
        var log = new ConnectionLog();
        for (var i = 0; i < ConnectionLog.Capacity + 50; i++) log.Add(new ConnectionEvent(Start.AddSeconds(i), "source", "connected", $"peer {i}"));
        var events = log.Snapshot();
        Assert.Equal(ConnectionLog.Capacity, events.Count);
        Assert.Equal($"peer {ConnectionLog.Capacity + 49}", events[0].Peer);
        Assert.Equal("peer 50", events[^1].Peer);
    }
}

public sealed class ChannelConnectionStatusTests
{
    [Fact]
    public async Task Status_shows_the_mllp_listener_its_connections_and_the_destination_connection()
    {
        await using var receiver = new FakeReceiver();
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        var runtime = await t.DeployAsync(Samples.Channel("adt", new MllpSource { Host = "127.0.0.1", Port = port },
            new MllpDestination { Name = "EMR", Host = "127.0.0.1", Port = receiver.Port }));

        var status = await t.Engine.StatusAsync(runtime, CancellationToken.None);
        Assert.Equal(ConnectorState.Listening, status.SourceConnection!.State);
        Assert.Equal(ConnectorState.Idle, status.Destinations[0].Connection!.State);

        await using (var sender = new MllpTestClient(port))
        {
            await sender.SendAsync(Samples.Adt(controlId: "C-1", name: "Yilmaz^Ayse"));
            status = await t.Engine.StatusAsync(runtime, CancellationToken.None);
            Assert.Equal((ConnectorState.Connected, 1), (status.SourceConnection!.State, status.SourceConnection.Connections));
            // the MLLP sender keeps its connection open between messages
            Assert.Equal(ConnectorState.Connected, status.Destinations[0].Connection!.State);
        }
        await WaitAsync(() => runtime.SourceActivity.Snapshot().State == ConnectorState.Listening);

        var events = runtime.ConnectionLog.Snapshot();
        Assert.Contains(events, e => e is { Connector: "source", Kind: "connected" } && e.Peer!.StartsWith("127.0.0.1:", StringComparison.Ordinal));
        Assert.Contains(events, e => e is { Connector: "source", Kind: "disconnected" });
        Assert.Contains(events, e => e is { Connector: "EMR", Kind: "connected", Peer: var peer } && peer == $"127.0.0.1:{receiver.Port}");
        Assert.Contains(events, e => e is { Connector: "EMR", Kind: "send finished" });
        Assert.DoesNotContain(events, e => $"{e.Peer} {e.Detail}".Contains("Yilmaz", StringComparison.Ordinal) || $"{e.Peer} {e.Detail}".Contains("C-1", StringComparison.Ordinal));

        await runtime.PauseAsync(CancellationToken.None);
        Assert.Equal(ConnectorState.Idle, runtime.SourceActivity.Snapshot().State);
        Assert.Equal("closed", runtime.ConnectionLog.Snapshot()[0].Kind);
    }

    [Fact]
    public async Task A_destination_that_cannot_connect_shows_the_error_and_its_queue()
    {
        await using var t = await TestEngine.CreateAsync();
        var runtime = await t.DeployAsync(Samples.Channel("q", null, new MllpDestination
        {
            Name = "down", Host = "127.0.0.1", Port = TestEngine.FreePort(), TimeoutSeconds = 1,
            Queue = new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 60 },
        }));
        var result = await t.SendAsync("q", Samples.Adt());
        Assert.Equal(Storage.MessageStatus.Queued, result.Status);

        var status = await t.Engine.StatusAsync(runtime, CancellationToken.None);
        var connection = status.Destinations[0].Connection!;
        Assert.Equal(ConnectorState.Error, connection.State);
        Assert.NotNull(connection.Error);
        Assert.Equal("will retry", runtime.ConnectionLog.Snapshot().First(e => e.Kind == "send failed").Detail);
    }

    [Fact]
    public async Task A_file_reader_reports_its_polls()
    {
        await using var t = await TestEngine.CreateAsync();
        var inbox = Path.Combine(t.Directory, "in");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "a.hl7"), Samples.Adt());
        var runtime = await t.DeployAsync(Samples.Channel("files", new FileSource { Directory = inbox, Pattern = "*.hl7", PollSeconds = 1, MinAgeSeconds = 0 }, Samples.Capture()));

        await WaitAsync(() => runtime.ConnectionLog.Snapshot().Any(e => e is { Kind: "poll finished", Detail: "1 message" }));
        Assert.Contains(runtime.ConnectionLog.Snapshot(), e => e.Kind == "poll started");
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(25);
        }
    }
}
