using System.Text;
using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Destination chains, attachments, the configuration map, global scripts and processing threads.</summary>
public sealed class PipelineParityTests
{
    private static readonly string Pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 fictional discharge letter for NORTH"));

    private static string OruWithDocument(string controlId = "D-1") =>
        $"MSH|^~\\&|DOC|NORTH|EMR|NORTH|20270101120000||ORU^R01|{controlId}|P|2.5\r" +
        "PID|1||MRN9^^^NORTH^MR||Roe^Sam\r" +
        "OBR|1|ORD9||DS^Discharge summary\r" +
        "OBX|1|TX|NOTE^Note||Stable on discharge\r" +
        $"OBX|2|ED|PDF^Letter||NORTH^AP^PDF^Base64^{Pdf}||||||F\r";

    private static MllpDestination Mllp(string name, int port, QueueSettings? queue = null) =>
        new() { Name = name, Host = "127.0.0.1", Port = port, Queue = queue ?? new QueueSettings() };

    // ---------------------------------------------------------------- destination chains

    [Fact]
    public async Task Destinations_run_in_order_and_see_earlier_replies_in_the_response_map()
    {
        await using var t = await TestEngine.CreateAsync();
        await using var emr = new FakeReceiver();
        await t.DeployAsync(Samples.Channel("chain-inline", null,
            Mllp("emr", emr.Port),
            new ScriptDestination { Name = "audit", WaitForPrevious = true, Code = "return responseMap.get('emr') ? 'saw ack' : 'no ack';" }));

        var r = await t.SendAsync("chain-inline", Samples.Adt(controlId: "C-1"));

        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Equal(MessageStatus.Sent, detail.Destinations[0].Status);
        Assert.Equal("saw ack", detail.Destinations[1].Response);
    }

    [Fact]
    public async Task A_chained_destination_waits_while_the_one_before_it_is_queued_and_then_reads_its_reply()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("chain-queued", null,
            Mllp("emr", port, new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 1 }),
            new ScriptDestination
            {
                Name = "audit", WaitForPrevious = true,
                Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.1", Op = FilterOperator.Equals, Value = "ADT" }] },
                Code = "return 'after ' + (responseMap.get('emr') ? 'ack' : 'nothing');",
            },
            new ScriptDestination { Name = "independent", Code = "return 'sent';" }));

        // nothing listens yet, so emr queues and audit waits behind it; independent does not wait
        var r = await t.SendAsync("chain-queued", Samples.Adt(controlId: "C-2"));
        var first = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Equal(MessageStatus.Queued, first.Destinations[0].Status);
        Assert.Equal(MessageStatus.Queued, first.Destinations[1].Status);
        Assert.True(first.Destinations[1].WaitingForPrevious);
        Assert.Equal(MessageStatus.Sent, first.Destinations[2].Status);

        await using var emr = new FakeReceiver(port);
        var done = await t.WaitForAsync(r.MessageId, d => d.Destinations[1].Status != MessageStatus.Queued);

        Assert.Equal(MessageStatus.Sent, done.Destinations[0].Status);
        Assert.Equal(MessageStatus.Sent, done.Destinations[1].Status);
        Assert.False(done.Destinations[1].WaitingForPrevious);
        Assert.Equal("after ack", done.Destinations[1].Response);
        Assert.Single(emr.Snapshot());
    }

    [Fact]
    public async Task A_chained_destination_runs_after_the_one_before_it_gives_up()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("chain-gave-up", null,
            Mllp("emr", port, new QueueSettings { Mode = QueueMode.OnFailure, RetryIntervalSeconds = 1, MaxRetries = 2 }),
            new ScriptDestination { Name = "fallback", WaitForPrevious = true, Code = "return responseMap.get('emr') ? 'delivered' : 'emr gave up';" }));

        var r = await t.SendAsync("chain-gave-up", Samples.Adt(controlId: "C-3"));
        var done = await t.WaitForAsync(r.MessageId, d => d.Destinations[1].Status != MessageStatus.Queued);

        Assert.Equal(MessageStatus.Error, done.Destinations[0].Status);
        Assert.Equal(MessageStatus.Sent, done.Destinations[1].Status);
        Assert.Equal("emr gave up", done.Destinations[1].Response);
    }

    [Fact]
    public async Task Later_messages_queue_behind_a_waiting_one_so_order_is_kept()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await using var archive = new FakeReceiver();
        await t.DeployAsync(Samples.Channel("chain-order", null,
            Mllp("emr", port, new QueueSettings { RetryIntervalSeconds = 1 }),
            Mllp("archive", archive.Port, new QueueSettings { Mode = QueueMode.Never }) with { WaitForPrevious = true }));

        var first = await t.SendAsync("chain-order", Samples.Adt(controlId: "O-1"));
        var second = await t.SendAsync("chain-order", Samples.Adt(controlId: "O-2"));
        var stored = (await t.Store.GetAsync(second.MessageId, CancellationToken.None))!;
        Assert.Equal(MessageStatus.Queued, stored.Destinations[1].Status);

        await using var emr = new FakeReceiver(port);
        await t.WaitForAsync(second.MessageId, d => d.Destinations[1].Status == MessageStatus.Sent);

        Assert.Equal(["O-1", "O-2"], archive.Snapshot().Select(m => Hl7Message.Parse(m).Get("MSH-10")));
        Assert.Equal(MessageStatus.Sent, (await t.Store.GetAsync(first.MessageId, CancellationToken.None))!.Destinations[1].Status);
    }

    [Fact]
    public async Task A_version_2_store_gains_the_waiting_column()
    {
        var path = Path.Combine(Path.GetTempPath(), "switchboard-tests", Guid.NewGuid().ToString("N") + ".db");
        using (var store = new Switchboard.Storage.Sqlite.SqliteMessageStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            await using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE destinations DROP COLUMN waiting; PRAGMA user_version = 2;";
            await cmd.ExecuteNonQueryAsync();
        }
        using (var store = new Switchboard.Storage.Sqlite.SqliteMessageStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            var id = await store.InsertAsync(new NewMessage("c", DateTimeOffset.UtcNow, "x", new Dictionary<string, object?>(), true), CancellationToken.None);
            await store.SaveDestinationAsync(new DestinationRecord
            {
                MessageId = id, ChannelId = "c", Index = 1, Name = "b", Status = MessageStatus.Queued, WaitingForPrevious = true, Encoded = "x",
            }, true, CancellationToken.None);
            Assert.True((await store.GetAsync(id, CancellationToken.None))!.Destinations.Single().WaitingForPrevious);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    [Fact]
    public void The_first_destination_cannot_wait_for_a_previous_one()
    {
        var channel = Samples.Channel("v", null, Samples.Capture("a") with { WaitForPrevious = true }, Samples.Capture("b") with { WaitForPrevious = true });

        var errors = ChannelValidator.Validate(channel, []);

        Assert.Equal(["destinations[0].waitForPrevious: the first destination has no destination before it to wait for."], errors);
    }

    // ---------------------------------------------------------------- attachments

    [Fact]
    public void Hl7_handler_moves_base64_ed_data_out_and_keeps_everything_else()
    {
        var (content, found) = Attachments.Extract(OruWithDocument(), new AttachmentSettings { Type = AttachmentHandler.Hl7 });

        var attachment = Assert.Single(found);
        Assert.Equal(Pdf, attachment.Content);
        Assert.Equal("application/pdf", attachment.MimeType);
        Assert.True(attachment.Base64);
        Assert.Contains($"OBX|2|ED|PDF^Letter||NORTH^AP^PDF^Base64^{Attachments.Token(attachment.Id)}||||||F\r", content);
        Assert.Contains("OBX|1|TX|NOTE^Note||Stable on discharge\r", content);
        Assert.Equal(OruWithDocument(), Attachments.Reinsert(content, id => id == attachment.Id ? attachment : null, include: true));
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(Attachments.Decode(attachment)));
    }

    [Fact]
    public void Regex_and_json_handlers_extract_what_they_match()
    {
        var xml = "<doc><title>Letter</title><data>QUJD</data></doc>";
        var (text, fromRegex) = Attachments.Extract(xml, new AttachmentSettings { Type = AttachmentHandler.Regex, Pattern = "<data>(?<data>[^<]+)</data>", Base64 = true });
        Assert.Equal("QUJD", Assert.Single(fromRegex).Content);
        Assert.Equal($"<doc><title>Letter</title><data>{Attachments.Token(fromRegex[0].Id)}</data></doc>", text);

        var json = """{"patient":"MRN9","documents":[{"content":"line one\nline \"two\""},{"content":"x"}]}""";
        var (doc, fromJson) = Attachments.Extract(json, new AttachmentSettings { Type = AttachmentHandler.Json, Path = "$.documents[*].content", MinSize = 2 });
        var attachment = Assert.Single(fromJson);
        Assert.Equal("line one\nline \"two\"", attachment.Content);
        Assert.Contains("\"x\"", doc);
        Assert.Equal(json, Attachments.Reinsert(doc, _ => attachment, include: true));
    }

    [Fact]
    public async Task Attachments_are_stored_apart_sent_whole_and_left_out_where_the_destination_says_so()
    {
        await using var t = await TestEngine.CreateAsync();
        await using var emr = new FakeReceiver();
        await using var archive = new FakeReceiver();
        await t.DeployAsync(Samples.Channel("docs", null, Mllp("emr", emr.Port), Mllp("archive", archive.Port) with { Reattach = false }) with
        {
            Attachments = new AttachmentSettings { Type = AttachmentHandler.Hl7 },
        });

        var r = await t.SendAsync("docs", OruWithDocument());

        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.DoesNotContain(Pdf, detail.Raw);
        Assert.Contains(Attachments.TokenPrefix, detail.Raw);
        Assert.Contains(Attachments.TokenPrefix, detail.Destinations[0].Encoded);
        var listed = Assert.Single(await t.Engine.Attachments!.ListAsync("docs", r.MessageId, CancellationToken.None));
        Assert.Equal("application/pdf", listed.MimeType);

        Assert.Contains(Pdf, Assert.Single(emr.Snapshot()));
        var archived = Assert.Single(archive.Snapshot());
        Assert.DoesNotContain(Pdf, archived);
        Assert.DoesNotContain(Attachments.TokenPrefix, archived);
        Assert.Contains("OBX|2|ED|PDF^Letter||NORTH^AP^PDF^Base64^||||||F", archived);

        // a reprocessed message gets its own copy, so pruning the original cannot break it
        var again = await t.Engine.ReprocessAsync(r.MessageId, CancellationToken.None);
        Assert.Single(await t.Engine.Attachments.ListAsync("docs", again!.MessageId, CancellationToken.None));
        Assert.Equal(2, emr.Snapshot().Count(m => m.Contains(Pdf, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task The_attachment_store_encrypts_content_and_prunes_attachments_of_deleted_messages()
    {
        var root = Path.Combine(Path.GetTempPath(), "switchboard-tests", "attachments-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new AttachmentStore(root, new ContentCipher(new byte[32]));
            var attachment = new ExtractedAttachment(Attachments.NewId(), Pdf, "application/pdf", true);
            var old = DateTimeOffset.UtcNow.AddDays(-40);
            await store.SaveAsync("docs", 1, old, [attachment], CancellationToken.None);
            await store.SaveAsync("docs", 2, old, [attachment with { Id = Attachments.NewId() }], CancellationToken.None);

            var file = Directory.GetFiles(Path.Combine(root, "docs", "1"), "*.dat").Single();
            Assert.DoesNotContain(Pdf, await File.ReadAllTextAsync(file));
            Assert.Equal(Pdf, (await store.ReadAsync("docs", 1, attachment.Id, CancellationToken.None))!.Content);

            // message 1 is gone from the message store, message 2 is kept
            var pruned = await store.PruneAsync("docs", DateTimeOffset.UtcNow.AddDays(-30), (id, _) => Task.FromResult(id == 2), CancellationToken.None);

            Assert.Equal(1, pruned);
            Assert.False(Directory.Exists(Path.Combine(root, "docs", "1")));
            Assert.True(Directory.Exists(Path.Combine(root, "docs", "2")));
            Assert.Null(await new AttachmentStore(root).ReadAsync("docs", 1, attachment.Id, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(AttachmentHandler.Regex, DataType.Hl7v2, null, null, true, "attachments.pattern is required for the regex handler.")]
    [InlineData(AttachmentHandler.Hl7, DataType.Json, null, null, true, "attachments: the hl7 handler only applies to HL7 v2 channels.")]
    [InlineData(AttachmentHandler.Json, DataType.Json, null, "$.document.content", false, "attachments: the channel does not store content (storage.storeContent is false), so there is nothing to extract.")]
    public void Attachment_settings_are_validated(AttachmentHandler type, DataType dataType, string? pattern, string? path, bool storeContent, string expected)
    {
        var channel = Samples.Channel("v", null, Samples.Capture()) with
        {
            DataType = dataType,
            Attachments = new AttachmentSettings { Type = type, Pattern = pattern, Path = path },
            Storage = new StorageSettings { StoreContent = storeContent },
        };

        Assert.Contains(expected, ChannelValidator.Validate(channel, []));
    }

    // ---------------------------------------------------------------- configuration map

    [Fact]
    public void Configuration_json_accepts_plain_and_described_entries_and_redacts_secrets()
    {
        var entries = ConfigurationMap.Parse("""
            {
              "labHost": "lis.north.example.org",
              "lab.apiToken": "tok-123",
              "archiveDir": { "value": "/data/archive", "description": "Where letters go" },
              "signingKey": { "value": "${env:SIGNING_KEY}", "secret": true }
            }
            """);

        Assert.Empty(ConfigurationMap.Validate(entries));
        var redacted = ConfigurationMap.Redact(entries).ToDictionary(e => e.Key, e => e.Value);
        Assert.Equal("lis.north.example.org", redacted["labHost"]);
        Assert.Equal("[redacted]", redacted["lab.apiToken"]);
        Assert.Equal("${env:SIGNING_KEY}", redacted["signingKey"]);

        // a value left redacted in an edit keeps what the file had
        var merged = ConfigurationMap.Merge(ConfigurationMap.Redact(entries), entries).ToDictionary(e => e.Key, e => e.Value);
        Assert.Equal("tok-123", merged["lab.apiToken"]);

        var reparsed = ConfigurationMap.Parse(ConfigurationMap.Serialize(entries));
        Assert.Equal(entries.OrderBy(e => e.Key, StringComparer.Ordinal), reparsed);
        Assert.NotEmpty(ConfigurationMap.Validate([new ConfigurationEntry { Key = "bad key" }]));
    }

    [Fact]
    public async Task Scripts_and_templates_read_the_configuration_map()
    {
        await using var t = await TestEngine.CreateAsync();
        t.Engine.Configuration.Load([new ConfigurationEntry { Key = "facility", Value = "NORTH-2" }, new ConfigurationEntry { Key = "ward.default", Value = "ICU" }]);
        await t.DeployAsync(Samples.Channel("cfg", null, new ScriptDestination
        {
            Name = "out",
            Code = "return $cfg('facility') + '/' + configurationMap.get('ward.default') + '/' + $('facility') + '/' + configurationMap.containsKey('missing');",
        }) with
        {
            Transformer = [new SetStep { Field = "MSH-4", Value = "${cfg:facility}" }],
        });

        var r = await t.SendAsync("cfg", Samples.Adt());

        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Equal("NORTH-2/ICU/NORTH-2/false", detail.Destinations[0].Response);
        Assert.Equal("NORTH-2", Hl7Message.Parse(detail.Transformed!).Get("MSH-4"));
    }

    // ---------------------------------------------------------------- global scripts

    [Fact]
    public async Task Global_scripts_run_around_the_channel_scripts()
    {
        await using var t = await TestEngine.CreateAsync();
        t.Engine.GlobalScripts.Current = new GlobalScriptSet
        {
            Deploy = "globalMap.put('order', (globalMap.get('order') || '') + 'G');",
            Preprocessor = "return message.replace('WARD-A', 'WARD-B');",
            Postprocessor = "globalMap.put('post', (globalMap.get('post') || '') + 'G'); return 'global reply';",
        };
        await t.DeployAsync(Samples.Channel("glob", new ChannelSource { RespondFrom = "postprocessor" }, Samples.Capture()) with
        {
            DeployScript = "globalMap.put('order', globalMap.get('order') + 'C');",
            Preprocessor = "return message.replace('WARD-B', 'WARD-C');",
            Postprocessor = "globalMap.put('post', 'C'); return null;",
        });

        var r = await t.SendAsync("glob", Samples.Adt(ward: "WARD-A"));

        Assert.Equal("GC", t.Engine.GlobalMap["order"]);
        Assert.Equal("CG", t.Engine.GlobalMap["post"]);
        Assert.Equal("global reply", r.Response);
        Assert.Contains("PV1|1|I|WARD-C^01^A", (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!.Transformed);
    }

    [Fact]
    public void Global_scripts_that_do_not_parse_are_reported_by_name()
    {
        var (scripts, errors) = GlobalScriptSet.FromSources(new Dictionary<string, string> { ["deploy"] = "var x = ;", ["preprocessor"] = "return message;" });

        Assert.Null(scripts.Deploy);
        Assert.Equal("return message;", scripts.Preprocessor);
        Assert.Equal(["deploy"], errors.Keys);
    }

    // ---------------------------------------------------------------- processing threads

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task Processing_threads_let_a_message_finish_while_another_is_still_being_sent(int threads, bool overtakes)
    {
        await using var t = await TestEngine.CreateAsync();
        await using var slow = new FakeReceiver();
        var release = new TaskCompletionSource();
        var held = new TaskCompletionSource();
        slow.Gate = m => { if (m.Get("MSH-10") == "P-1") { held.TrySetResult(); return release.Task; } return Task.CompletedTask; };
        await t.DeployAsync(Samples.Channel("threads", null,
            Mllp("slow", slow.Port, new QueueSettings { Mode = QueueMode.Never }) with
            {
                Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-10", Op = FilterOperator.Equals, Value = "P-1" }] },
            },
            Samples.Capture()) with { ProcessingThreads = threads == 1 ? null : threads });

        var first = t.SendAsync("threads", Samples.Adt(controlId: "P-1"));
        await held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var second = t.SendAsync("threads", Samples.Adt(controlId: "P-2"));

        var finished = await Task.WhenAny(second, Task.Delay(overtakes ? 10000 : 700));
        Assert.Equal(overtakes, finished == second);
        Assert.False(first.IsCompleted);

        release.SetResult();
        Assert.Equal(MessageStatus.Sent, (await first).Status);
        Assert.Equal(MessageStatus.Sent, (await second).Status);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65)]
    public void Processing_threads_are_validated(int threads)
    {
        var channel = Samples.Channel("v", null, Samples.Capture()) with { ProcessingThreads = threads };

        Assert.Contains("processingThreads must be between 1 and 64.", ChannelValidator.Validate(channel, []));
    }
}
