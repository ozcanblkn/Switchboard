using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Storage;

namespace Switchboard.Tests;

public class PipelineTests
{
    [Fact]
    public async Task Filter_and_transformer_steps_shape_the_message_and_every_stage_is_stored()
    {
        await using var t = await TestEngine.CreateAsync();
        t.Engine.Lookups.Load(new Dictionary<string, string> { ["wards"] = "# code,name\nICU,Intensive Care\nCCU,Coronary Care\n" });
        await t.DeployAsync(Samples.Channel("adt") with
        {
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.1", Value = "ADT" }, new FilterRule { Field = "MSH-9.2", Op = FilterOperator.In, Values = ["A01", "A02"] }] },
            Transformer =
            [
                new MapStep { Field = "PV1-3.1", Target = "PV1-3.9", Lookup = "wards" },
                new SetStep { Field = "MSH-3", Value = "SWITCHBOARD" },
                new CopyStep { From = "PID-3.1", To = "PID-2" },
                new ReplaceStep { Field = "PID-5.1", Pattern = "^(.).*$", Replacement = "$1***" },
                new ToMapStep { Key = "mrn", Field = "PID-3.1" },
            ],
            Destinations = [Samples.Capture()],
        });

        var sent = await t.SendAsync("adt", Samples.Adt(trigger: "A01"));
        Assert.Equal(MessageStatus.Sent, sent.Status);
        Assert.Equal("AA", Acknowledgement.Read(sent.Response!)!.Value.Code);

        var detail = await t.Store.GetAsync(sent.MessageId, CancellationToken.None);
        var transformed = Hl7Message.Parse(detail!.Transformed!);
        Assert.Equal("Intensive Care", transformed.Get("PV1-3.9"));
        Assert.Equal("SWITCHBOARD", transformed.Get("MSH-3"));
        Assert.Equal("MRN1", transformed.Get("PID-2"));
        Assert.Equal("D***", transformed.Get("PID-5.1"));
        Assert.Equal("MRN1", detail.ChannelMap["mrn"]);
        Assert.Equal("ADT^A01", detail.Message.Summary);
        Assert.Equal("1", detail.Message.CorrelationId);
        Assert.Equal(Samples.Adt(trigger: "A01"), detail.Raw);
        Assert.Equal(MessageStatus.Sent, Assert.Single(detail.Destinations).Status);

        var filtered = await t.SendAsync("adt", Samples.Adt(controlId: "2", trigger: "A08"));
        Assert.Equal(MessageStatus.Filtered, filtered.Status);
        Assert.Equal("AA", Acknowledgement.Read(filtered.Response!)!.Value.Code); // accepted, just not routed
        var why = await t.Store.GetAsync(filtered.MessageId, CancellationToken.None);
        Assert.Equal("Rule 2 failed: MSH-9.2 in [A01, A02]", why!.FilterReason);
        Assert.Empty(why.Destinations);
    }

    [Fact]
    public async Task Each_destination_has_its_own_filter_and_transformer_on_its_own_copy()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("fanout") with
        {
            Destinations =
            [
                Samples.Capture("emr") with { Transformer = [new SetStep { Field = "MSH-5", Value = "EMR" }] },
                Samples.Capture("lab") with
                {
                    Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.1", Value = "ORU" }] },
                },
                Samples.Capture("archive") with { Transformer = [new SetStep { Field = "MSH-5", Value = "ARCHIVE" }] },
            ],
        });
        var r = await t.SendAsync("fanout", Samples.Adt());
        var d = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!.Destinations;
        Assert.Equal([MessageStatus.Sent, MessageStatus.Filtered, MessageStatus.Sent], d.Select(x => x.Status));
        Assert.Equal("EMR", Hl7Message.Parse(d[0].Encoded!).Get("MSH-5"));
        Assert.Equal("ARCHIVE", Hl7Message.Parse(d[2].Encoded!).Get("MSH-5")); // the emr change did not leak
        Assert.Equal("Rule 1 failed: MSH-9.1 = 'ORU'", d[1].FilterReason);
        Assert.Equal(MessageStatus.Sent, r.Status);
    }

    [Fact]
    public async Task Unparseable_messages_are_stored_as_errors_and_rejected()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("strict", destinations: Samples.Capture()));
        var r = await t.SendAsync("strict", "this is not HL7");
        Assert.Equal(MessageStatus.Error, r.Status);
        Assert.Equal("AR", Acknowledgement.Read(r.Response!)!.Value.Code);
        var stored = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Equal("this is not HL7", stored!.Raw);
        Assert.StartsWith("Could not parse as Hl7v2", stored.Message.Error);
    }

    [Fact]
    public async Task Mllp_in_mllp_out_with_the_receivers_ack_returned_to_the_sender()
    {
        await using var t = await TestEngine.CreateAsync();
        await using var emr = new FakeReceiver();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("adt-in", new MllpSource { Host = "127.0.0.1", Port = port, RespondFrom = "emr" },
            new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = emr.Port }));

        await using var sender = new MllpTestClient(port);
        var ack = await sender.SendAsync(Samples.Adt(controlId: "C42"));
        Assert.Equal(("AA", ""), Acknowledgement.Read(ack));
        Assert.Equal("C42", Hl7Message.Parse(ack).Get("MSA-2"));
        Assert.Single(emr.Snapshot());

        emr.Code = _ => AckCode.Reject;
        var rejected = await sender.SendAsync(Samples.Adt(controlId: "C43"));
        Assert.Equal("AR", Acknowledgement.Read(rejected)!.Value.Code); // the receiver's own AR comes back
    }

    [Fact]
    public async Task A_receiver_outage_queues_messages_and_delivers_them_in_order_afterwards()
    {
        await using var t = await TestEngine.CreateAsync();
        var emrPort = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("queued", destinations: new MllpDestination
        {
            Name = "emr", Host = "127.0.0.1", Port = emrPort, TimeoutSeconds = 2,
            Queue = new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 1 },
        }));

        var ids = new List<long>();
        for (var i = 1; i <= 5; i++)
        {
            var r = await t.SendAsync("queued", Samples.Adt(controlId: $"Q{i}"));
            Assert.Equal(MessageStatus.Queued, r.Status);
            Assert.Equal("AA", Acknowledgement.Read(r.Response!)!.Value.Code); // queued = the engine took responsibility
            ids.Add(r.MessageId);
        }
        Assert.Equal(5, await t.Store.QueueDepthAsync("queued", "emr", CancellationToken.None));

        await using var emr = new FakeReceiver(emrPort);
        foreach (var id in ids) await t.WaitForAsync(id, d => d.Message.Status == MessageStatus.Sent);
        Assert.Equal(["Q1", "Q2", "Q3", "Q4", "Q5"], emr.Snapshot().Select(m => Hl7Message.Parse(m).ControlId));
        Assert.Equal(0, await t.Store.QueueDepthAsync("queued", "emr", CancellationToken.None));
        var first = await t.Store.GetAsync(ids[0], CancellationToken.None);
        Assert.True(first!.Destinations[0].Attempts >= 2);
    }

    [Fact]
    public async Task A_permanent_rejection_is_not_retried_and_does_not_block_the_queue()
    {
        await using var t = await TestEngine.CreateAsync();
        await using var emr = new FakeReceiver { Code = m => m.ControlId == "BAD" ? AckCode.Reject : AckCode.Accept };
        await t.DeployAsync(Samples.Channel("ar", destinations: new MllpDestination
        {
            Name = "emr", Host = "127.0.0.1", Port = emr.Port, Queue = new QueueSettings { Mode = QueueMode.Always, RetryIntervalSeconds = 1 },
        }));
        var bad = await t.SendAsync("ar", Samples.Adt(controlId: "BAD"));
        var good = await t.SendAsync("ar", Samples.Adt(controlId: "GOOD"));
        var b = await t.WaitForAsync(bad.MessageId, d => d.Message.Status == MessageStatus.Error);
        await t.WaitForAsync(good.MessageId, d => d.Message.Status == MessageStatus.Sent);
        Assert.Equal(1, b.Destinations[0].Attempts);
        Assert.StartsWith("AR", b.Destinations[0].Error);
    }

    [Fact]
    public async Task Max_retries_turns_a_queued_message_into_an_error()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("limited", destinations: new MllpDestination
        {
            Name = "emr", Host = "127.0.0.1", Port = TestEngine.FreePort(), TimeoutSeconds = 1,
            Queue = new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 1, MaxRetries = 2 },
        }));
        var r = await t.SendAsync("limited", Samples.Adt());
        var d = await t.WaitForAsync(r.MessageId, x => x.Message.Status == MessageStatus.Error);
        Assert.Equal(2, d.Destinations[0].Attempts);
    }

    [Fact]
    public async Task Acknowledge_on_receive_processes_later_and_recovers_after_a_restart()
    {
        await using var t = await TestEngine.CreateAsync();
        var channel = Samples.Channel("fast-ack", destinations: Samples.Capture()) with { Source = new ChannelSource { Response = ResponseMode.OnReceive } };
        await t.DeployAsync(channel);
        var r = await t.SendAsync("fast-ack", Samples.Adt());
        Assert.Equal("AA", Acknowledgement.Read(r.Response!)!.Value.Code);
        await t.WaitForAsync(r.MessageId, d => d.Message.Status == MessageStatus.Sent);

        // simulate a crash between the ACK and processing: a message left in Received is picked up on the next start
        await t.Engine.StopAsync("fast-ack", CancellationToken.None);
        var orphan = await t.Store.InsertAsync(new NewMessage("fast-ack", DateTimeOffset.UtcNow, Samples.Adt(controlId: "ORPHAN"), new Dictionary<string, object?>(), true), CancellationToken.None);
        await t.Engine.DeployAsync(channel, CancellationToken.None);
        await t.WaitForAsync(orphan, d => d.Message.Status == MessageStatus.Sent);
    }

    [Fact]
    public async Task Channels_route_to_each_other_and_the_chain_is_traceable()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("archive", destinations: Samples.Capture()));
        await t.DeployAsync(Samples.Channel("front", destinations: new ChannelDestination { Name = "to-archive", ChannelId = "archive" }));
        var r = await t.SendAsync("front", Samples.Adt());
        Assert.Equal(MessageStatus.Sent, r.Status);
        var archived = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "archive" }, CancellationToken.None)).Items.Single();
        var detail = await t.Store.GetAsync(archived.Id, CancellationToken.None);
        Assert.Equal("front", detail!.SourceMap["sourceChannelId"]);
        Assert.Equal(r.MessageId, detail.SourceMap["sourceMessageId"]);
    }

    [Fact]
    public async Task Reprocess_runs_a_stored_message_again_and_links_back()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("rp", destinations: Samples.Capture()));
        var first = await t.SendAsync("rp", Samples.Adt());
        var again = await t.Engine.ReprocessAsync(first.MessageId, CancellationToken.None);
        Assert.NotEqual(first.MessageId, again!.MessageId);
        var detail = await t.Store.GetAsync(again.MessageId, CancellationToken.None);
        Assert.Equal(first.MessageId, detail!.SourceMap["reprocessedFrom"]);
    }

    [Fact]
    public async Task Metadata_only_storage_keeps_status_but_not_content()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("private", destinations: Samples.Capture()) with { Storage = new StorageSettings { StoreContent = false } });
        var r = await t.SendAsync("private", Samples.Adt());
        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Equal(MessageStatus.Sent, d!.Message.Status);
        Assert.Equal("ADT^A01", d.Message.Summary);
        Assert.Null(d.Raw);
        Assert.Null(d.Transformed);
        Assert.Null(d.Destinations[0].Encoded);
    }

    [Fact]
    public async Task File_reader_and_writer_move_files_through_the_channel()
    {
        await using var t = await TestEngine.CreateAsync();
        var inbox = Path.Combine(t.Directory, "in");
        var done = Path.Combine(t.Directory, "done");
        var outbox = Path.Combine(t.Directory, "out");
        Directory.CreateDirectory(inbox);
        await File.WriteAllTextAsync(Path.Combine(inbox, "batch.hl7"),
            "FHS|^~\\&\rBHS|^~\\&\r" + Samples.Adt(controlId: "F1") + Samples.Adt(controlId: "F2", mrn: "MRN2") + "BTS|2\rFTS|1\r");
        File.SetLastWriteTimeUtc(Path.Combine(inbox, "batch.hl7"), DateTime.UtcNow.AddMinutes(-1));

        await t.DeployAsync(Samples.Channel("files",
            new FileSource { Directory = inbox, PollSeconds = 1, MinAgeSeconds = 0, MoveTo = done },
            new FileDestination { Name = "out", Directory = outbox, FileName = "${PID-3.1}/${MSH-10}.hl7" }));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline && !File.Exists(Path.Combine(outbox, "MRN2", "F2.hl7"))) await Task.Delay(100);
        Assert.True(File.Exists(Path.Combine(outbox, "MRN1", "F1.hl7")));
        Assert.True(File.Exists(Path.Combine(outbox, "MRN2", "F2.hl7")));
        Assert.True(File.Exists(Path.Combine(done, "batch.hl7")));
        Assert.Equal("F1", Hl7Message.Parse(await File.ReadAllTextAsync(Path.Combine(outbox, "MRN1", "F1.hl7"))).ControlId);
    }

    [Fact]
    public async Task File_names_built_from_message_data_cannot_escape_the_directory()
    {
        await using var t = await TestEngine.CreateAsync();
        var outbox = Path.Combine(t.Directory, "out");
        await t.DeployAsync(Samples.Channel("evil", destinations: new FileDestination { Name = "out", Directory = outbox, FileName = "${PID-3.1}.hl7" }));
        var r = await t.SendAsync("evil", Samples.Adt(mrn: "../../../pwned"));
        Assert.Equal(MessageStatus.Sent, r.Status);
        var written = Assert.Single(Directory.GetFiles(t.Directory, "*pwned*", SearchOption.AllDirectories));
        Assert.Equal(Path.GetFullPath(outbox), Path.GetDirectoryName(written)); // separators in the value became underscores
    }

    [Fact]
    public async Task Search_finds_messages_by_content_channel_and_status_with_keyset_paging()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("s1", destinations: Samples.Capture()));
        for (var i = 0; i < 12; i++) await t.SendAsync("s1", Samples.Adt(controlId: $"S{i}", mrn: $"MRN{i}", name: i == 7 ? "Yılmaz^Ayşe" : "Doe^Jane"));
        await t.SendAsync("s1", "garbage");

        var byName = await t.Store.SearchAsync(new MessageQuery { Text = "Ayşe" }, CancellationToken.None);
        Assert.Equal("S7", Assert.Single(byName.Items).CorrelationId);
        var byMrn = await t.Store.SearchAsync(new MessageQuery { Text = "MRN11" }, CancellationToken.None);
        Assert.Equal("S11", Assert.Single(byMrn.Items).CorrelationId);
        var errors = await t.Store.SearchAsync(new MessageQuery { Status = MessageStatus.Error }, CancellationToken.None);
        Assert.Single(errors.Items);

        var page1 = await t.Store.SearchAsync(new MessageQuery { ChannelId = "s1", Limit = 5 }, CancellationToken.None);
        var page2 = await t.Store.SearchAsync(new MessageQuery { ChannelId = "s1", Limit = 5, Before = page1.NextBefore }, CancellationToken.None);
        Assert.Equal(5, page1.Items.Count);
        Assert.True(page2.Items[0].Id < page1.Items[^1].Id);

        var stats = await t.Store.StatisticsAsync(CancellationToken.None);
        Assert.Equal(13, stats["s1"].Received);
        Assert.Equal(12, stats["s1"].Sent);
        Assert.Equal(1, stats["s1"].Errored);
    }

    [Fact]
    public async Task Pruning_removes_old_messages_but_never_queued_ones()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("p", destinations: new MllpDestination
        {
            Name = "down", Host = "127.0.0.1", Port = TestEngine.FreePort(), TimeoutSeconds = 1,
            Queue = new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 60 },
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-10", Value = "KEEP" }] },
        }));
        await t.SendAsync("p", Samples.Adt(controlId: "OLD"));
        var queued = await t.SendAsync("p", Samples.Adt(controlId: "KEEP"));
        Assert.Equal(MessageStatus.Queued, queued.Status);
        var pruned = await t.Store.PruneAsync("p", DateTimeOffset.UtcNow.AddMinutes(1), keepErrors: false, CancellationToken.None);
        Assert.Equal(1, pruned);
        Assert.NotNull(await t.Store.GetAsync(queued.MessageId, CancellationToken.None));
    }
}

/// <summary>A sender that waits for each ACK, like a real HIS.</summary>
public sealed class MllpTestClient(int port) : IAsyncDisposable
{
    private readonly System.Net.Sockets.TcpClient _client = new("127.0.0.1", port);

    public async Task<string> SendAsync(string message)
    {
        var stream = _client.GetStream();
        await stream.WriteAsync(Mllp.Frame(message, System.Text.Encoding.UTF8));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await Mllp.ReadAsync(stream, System.Text.Encoding.UTF8, 1 << 20, timeout.Token) ?? throw new IOException("connection closed");
    }

    public ValueTask DisposeAsync()
    {
        _client.Dispose();
        return ValueTask.CompletedTask;
    }
}
