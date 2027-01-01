using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Channel-level scripts and per-destination response handling.</summary>
public class ChannelScriptTests
{
    [Fact]
    public async Task Preprocessor_repairs_raw_text_before_it_is_parsed()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("pre", destinations: Samples.Capture()) with
        {
            // a sender that prefixes every message with a vendor banner and ends segments with \n
            Preprocessor = "return message.substring(message.indexOf('MSH')).replace(/\\n/g, '\\r');",
        });

        var r = await t.SendAsync("pre", "VENDOR-HEADER v2\n" + Samples.Adt().Replace('\r', '\n'));

        Assert.Equal(MessageStatus.Sent, r.Status);
        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.StartsWith("VENDOR-HEADER", d!.Raw); // what arrived is kept as it arrived
        Assert.Equal("MRN1", Hl7Message.Parse(d.Transformed!).Get("PID-3.1"));
    }

    [Fact]
    public async Task A_failing_preprocessor_errors_the_message_with_an_AE()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("pre-fail", destinations: Samples.Capture()) with { Preprocessor = "throw new Error('no banner');" });

        var r = await t.SendAsync("pre-fail", Samples.Adt());

        Assert.Equal(MessageStatus.Error, r.Status);
        Assert.Contains("Preprocessor", r.Error);
        Assert.Equal("AE", Acknowledgement.Read(r.Response!)!.Value.Code);
    }

    [Fact]
    public async Task Postprocessor_sees_every_response_and_can_answer_the_sender()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("post", new ChannelSource { RespondFrom = "postprocessor" },
            new ScriptDestination { Name = "a", Code = "return 'A-OK';" },
            new ScriptDestination { Name = "b", Code = "return 'B-OK';" }) with
        {
            Postprocessor = "return responseMap.get('a') + '+' + responseMap.get('b');",
        });

        var r = await t.SendAsync("post", Samples.Adt());

        Assert.Equal("A-OK+B-OK", r.Response);
    }

    [Fact]
    public void Respond_from_postprocessor_requires_a_postprocessor()
    {
        var channel = Samples.Channel("post-missing", new ChannelSource { RespondFrom = "postprocessor" }, Samples.Capture());
        Assert.Contains(ChannelValidator.Validate(channel, []), e => e.Contains("no postprocessor", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Undeploy_script_runs_when_the_channel_stops()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("undeploy", destinations: Samples.Capture()) with { UndeployScript = "globalMap.put('stopped', 'yes');" });

        await t.Engine.StopAsync("undeploy", CancellationToken.None);

        Assert.Equal("yes", t.Engine.GlobalMap["stopped"]);
    }

    [Fact]
    public async Task Metadata_columns_are_stored_and_searchable()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("meta", destinations: Samples.Capture()) with
        {
            Transformer = [new ToMapStep { Key = "event", Field = "MSH-9.2" }],
            Metadata =
            [
                new MetadataColumn { Name = "mrn", Field = "PID-3.1" },
                new MetadataColumn { Name = "ward", Field = "${PV1-3.1}/${PV1-3.2}" },
                new MetadataColumn { Name = "event", Field = "event" },
            ],
        });

        await t.SendAsync("meta", Samples.Adt(controlId: "1", mrn: "MRN100", ward: "ICU"));
        var second = await t.SendAsync("meta", Samples.Adt(controlId: "2", mrn: "MRN200", ward: "ER", trigger: "A03"));

        var page = await t.Store.SearchAsync(new MessageQuery { Metadata = new Dictionary<string, string> { ["mrn"] = "MRN200" } }, CancellationToken.None);
        var hit = Assert.Single(page.Items);
        Assert.Equal(second.MessageId, hit.Id);
        Assert.Equal("ER/01", hit.Metadata!["ward"]);
        Assert.Equal("A03", hit.Metadata["event"]);
    }

    [Fact]
    public void Metadata_names_are_validated()
    {
        var channel = Samples.Channel("bad-meta", destinations: Samples.Capture()) with
        {
            Metadata = [new MetadataColumn { Name = "1st", Field = "PID-3.1" }, new MetadataColumn { Name = "mrn", Field = "" }],
        };
        var errors = ChannelValidator.Validate(channel, []);
        Assert.Contains(errors, e => e.StartsWith("metadata[0].name", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("metadata[1].field", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_version_1_store_is_upgraded_in_place()
    {
        var path = Path.Combine(Path.GetTempPath(), "switchboard-tests", Guid.NewGuid().ToString("N") + ".db");
        using (var store = new Switchboard.Storage.Sqlite.SqliteMessageStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            await using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
            await c.OpenAsync();
            await using var cmd = c.CreateCommand();
            cmd.CommandText = "ALTER TABLE messages DROP COLUMN metadata; PRAGMA user_version = 1;";
            await cmd.ExecuteNonQueryAsync();
        }
        using (var store = new Switchboard.Storage.Sqlite.SqliteMessageStore(path))
        {
            await store.InitializeAsync(CancellationToken.None);
            var id = await store.InsertAsync(new NewMessage("c", DateTimeOffset.UtcNow, "x", new Dictionary<string, object?>(), true), CancellationToken.None);
            await store.CompleteSourceAsync(id, new SourceResult { Status = MessageStatus.Filtered, Metadata = new Dictionary<string, string> { ["mrn"] = "M1" } }, true, CancellationToken.None);
            Assert.Equal("M1", (await store.GetAsync(id, CancellationToken.None))!.Message.Metadata!["mrn"]);
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(path);
    }

    [Fact]
    public async Task Response_transformer_reads_the_ack_into_maps()
    {
        await using var t = await TestEngine.CreateAsync();
        await using var emr = new FakeReceiver();
        await t.DeployAsync(Samples.Channel("resp", new ChannelSource { RespondFrom = "postprocessor" },
            new MllpDestination
            {
                Name = "emr", Host = "127.0.0.1", Port = emr.Port,
                ResponseTransformer = [new ToMapStep { Key = "ackControlId", Field = "MSA-2" }],
            }) with
        {
            Postprocessor = "return 'EMR acknowledged ' + $('ackControlId');",
        });

        var r = await t.SendAsync("resp", Samples.Adt(controlId: "C-77"));

        Assert.Equal("EMR acknowledged C-77", r.Response);
    }

    [Fact]
    public async Task A_response_transformer_that_throws_fails_the_delivery_permanently()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("resp-fail", destinations: new ScriptDestination
        {
            Name = "lis",
            Code = "return '{\"accepted\":false,\"reason\":\"unknown test code\"}';",
            OutboundDataType = DataType.Json,
            ResponseTransformer = [new ScriptStep { Code = "if (!msg.accepted) throw new Error(msg.reason);" }],
        }));

        var r = await t.SendAsync("resp-fail", Samples.Adt());

        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        var lis = Assert.Single(d!.Destinations);
        Assert.Equal(MessageStatus.Error, lis.Status);
        Assert.Contains("unknown test code", lis.Error);
        Assert.Equal(0, await t.Store.QueueDepthAsync("resp-fail", "lis", CancellationToken.None));
    }
}
