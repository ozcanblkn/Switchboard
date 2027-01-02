using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Source-level batch splitting: each splitter on its own, and parts stored and processed as messages.</summary>
public class BatchTests
{
    private static IReadOnlyList<string> Split(string text, BatchSettings batch, DelimitedSettings? delimited = null) =>
        BatchSplitter.Split(text, batch, delimited, (_, _) => throw new InvalidOperationException("no script expected"));

    // ---------------------------------------------------------------- splitters

    [Fact]
    public void Hl7_batches_split_on_msh_and_drop_the_envelope()
    {
        var parts = Split("FHS|^~\\&\rBHS|^~\\&\r" + Samples.Adt(controlId: "1") + Samples.Adt(controlId: "2") + "BTS|2\rFTS|1\r", new BatchSettings { Split = BatchSplit.Hl7 });
        Assert.Equal(["1", "2"], parts.Select(p => Hl7Message.Parse(p).ControlId));
        Assert.DoesNotContain(parts, p => p.Contains("BTS", StringComparison.Ordinal));
    }

    [Fact]
    public void Json_arrays_split_at_the_root_or_at_a_path()
    {
        Assert.Equal(["""{"mrn":"MRN1"}""", """{"mrn":"MRN2"}""", "7"],
            Split("""[{"mrn":"MRN1"},{"mrn":"MRN2"},7]""", new BatchSettings { Split = BatchSplit.JsonArray }));

        var nested = Split("""{"feed":{"entries":[{"id":1},{"id":2}]}}""", new BatchSettings { Split = BatchSplit.JsonArray, Path = "feed.entries" });
        Assert.Equal(["""{"id":1}""", """{"id":2}"""], nested);

        // an array of strings splits into the strings themselves, e.g. HL7 messages wrapped in JSON
        Assert.Equal(["MSH|^~\\&|A", "MSH|^~\\&|B"], Split("""["MSH|^~\\&|A","MSH|^~\\&|B"]""", new BatchSettings { Split = BatchSplit.JsonArray }));

        Assert.Throws<FormatException>(() => Split("""{"feed":{}}""", new BatchSettings { Split = BatchSplit.JsonArray, Path = "feed.entries" }));
        Assert.Throws<FormatException>(() => Split("not json", new BatchSettings { Split = BatchSplit.JsonArray }));
    }

    [Fact]
    public void Delimited_batches_split_per_record_and_repeat_the_header()
    {
        const string csv = "mrn,note\r\nMRN1,\"two\r\nlines\"\r\nMRN2,plain\r\n\r\n";
        var parts = Split(csv, new BatchSettings { Split = BatchSplit.Delimited }, new DelimitedSettings { Header = true });
        Assert.Equal(["mrn,note\r\nMRN1,\"two\r\nlines\"", "mrn,note\r\nMRN2,plain"], parts);

        var noHeader = Split("a|1\nb|2", new BatchSettings { Split = BatchSplit.Delimited }, new DelimitedSettings { ColumnSeparator = "|" });
        Assert.Equal(["a|1", "b|2"], noHeader);
    }

    [Fact]
    public void X12_interchanges_split_per_transaction_set_inside_their_envelope()
    {
        var parts = Split(DataTypeTests.Claim, new BatchSettings { Split = BatchSplit.X12 });
        Assert.Equal(2, parts.Count);
        foreach (var (part, n) in parts.Select((p, i) => (p, i + 1)))
        {
            var x12 = X12Content.Parse(part);
            Assert.Equal(["ISA", "GS", "ST", "NM1", "NM1", "CLM", "SE", "GE", "IEA"], x12.Segments.Select(s => s.Id));
            Assert.Equal($"000{n}", x12.Get("ST-02"));
            Assert.Equal("1", x12.Get("GE-01"));
            Assert.Equal("101", x12.Get("GE-02"));
            Assert.Equal("1", x12.Get("IEA-01"));
            Assert.Equal("000000101", x12.Get("IEA-02"));
        }
        Assert.Contains("NM1*IL*1*ROE*JOHN****MI*MEM1002~\n", parts[1], StringComparison.Ordinal);
        Assert.StartsWith(DataTypeTests.Claim[..DataTypeTests.Claim.IndexOf("ST*", StringComparison.Ordinal)], parts[1], StringComparison.Ordinal);

        Assert.Throws<FormatException>(() => Split(DataTypeTests.Claim.Replace("SE*5*0002~\n", "", StringComparison.Ordinal), new BatchSettings { Split = BatchSplit.X12 }));
    }

    // ---------------------------------------------------------------- pipeline

    [Fact]
    public async Task Each_part_is_stored_and_processed_in_order_with_a_shared_batch_id()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("feed", destinations: Samples.Capture()) with
        {
            DataType = DataType.Json,
            Source = new ChannelSource { Batch = new BatchSettings { Split = BatchSplit.JsonArray, Path = "entries" } },
            Metadata = [new MetadataColumn { Name = "mrn", Field = "mrn" }],
        });

        var r = await t.SendAsync("feed", """{"entries":[{"mrn":"MRN1"},{"mrn":"MRN2"},{"mrn":"MRN3"}]}""");
        Assert.NotNull(r.BatchId);
        Assert.Equal(3, r.BatchMessageIds!.Count);
        Assert.Equal(r.BatchMessageIds[^1], r.MessageId);

        var details = new List<MessageDetail>();
        foreach (var id in r.BatchMessageIds) details.Add((await t.Store.GetAsync(id, CancellationToken.None))!);
        Assert.Equal(["MRN1", "MRN2", "MRN3"], details.Select(d => d.Message.Metadata!["mrn"]));
        Assert.All(details, d => Assert.Equal(MessageStatus.Sent, d.Message.Status));
        Assert.All(details, d => Assert.Equal(r.BatchId, d.Message.Metadata!["batchId"]));
        Assert.Equal([0L, 1L, 2L], details.Select(d => Convert.ToInt64(d.SourceMap["batchIndex"], System.Globalization.CultureInfo.InvariantCulture)));
        Assert.All(details, d => Assert.Equal(3L, Convert.ToInt64(d.SourceMap["batchSize"], System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(details.Zip(details.Skip(1)).All(p => p.First.Message.Id < p.Second.Message.Id));
        Assert.Equal("""{"mrn":"MRN2"}""", details[1].Raw);

        var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "feed", Metadata = new Dictionary<string, string> { ["batchId"] = r.BatchId! } }, CancellationToken.None);
        Assert.Equal(3, page.Items.Count);
    }

    [Fact]
    public async Task A_failed_part_is_reported_and_the_rest_still_run()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("mllp-batch", destinations: Samples.Capture()) with
        {
            Source = new ChannelSource { Batch = new BatchSettings { Split = BatchSplit.Hl7 } },
            Transformer = [new ScriptStep { Code = "if (msg.get('MSH-10') === 'B2') throw new Error('bad part');" }],
        });

        var r = await t.SendAsync("mllp-batch", Samples.Adt(controlId: "B1") + Samples.Adt(controlId: "B2") + Samples.Adt(controlId: "B3"));
        Assert.Equal(MessageStatus.Error, r.Status);
        Assert.Equal("AE", Acknowledgement.Read(r.Response!)!.Value.Code);
        Assert.Contains("bad part", r.Error, StringComparison.Ordinal);
        var statuses = new List<MessageStatus>();
        foreach (var id in r.BatchMessageIds!) statuses.Add((await t.Store.GetAsync(id, CancellationToken.None))!.Message.Status);
        Assert.Equal([MessageStatus.Sent, MessageStatus.Error, MessageStatus.Sent], statuses);
    }

    [Fact]
    public async Task A_payload_that_cannot_be_split_is_stored_whole_as_an_error()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("bad-feed", destinations: Samples.Capture()) with
        {
            DataType = DataType.Json,
            Source = new ChannelSource { Batch = new BatchSettings { Split = BatchSplit.JsonArray } },
        });

        var r = await t.SendAsync("bad-feed", """{"not":"an array"}""");
        Assert.Equal(MessageStatus.Error, r.Status);
        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Equal("""{"not":"an array"}""", detail.Raw);
        Assert.Contains("Could not split the batch", detail.Message.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_script_splitter_returns_the_parts()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("script-split", destinations: Samples.Capture()) with
        {
            DataType = DataType.Raw,
            Source = new ChannelSource { Batch = new BatchSettings { Split = BatchSplit.Script, Code = "return message.split('##').map(function (s) { return s.trim(); });" } },
        });

        var r = await t.SendAsync("script-split", "first ## second ## third");
        var raws = new List<string?>();
        foreach (var id in r.BatchMessageIds!) raws.Add((await t.Store.GetAsync(id, CancellationToken.None))!.Raw);
        Assert.Equal(["first", "second", "third"], raws);
    }

    [Fact]
    public async Task Reprocessing_a_part_does_not_split_it_again()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("rows", destinations: Samples.Capture()) with
        {
            DataType = DataType.Delimited,
            Delimited = new DelimitedSettings { Header = true },
            Source = new ChannelSource { Batch = new BatchSettings { Split = BatchSplit.Delimited } },
        });

        var r = await t.SendAsync("rows", "mrn,ward\nMRN1,ICU\nMRN2,CCU\n");
        Assert.Equal(2, r.BatchMessageIds!.Count);
        var again = await t.Engine.ReprocessAsync(r.BatchMessageIds[1], CancellationToken.None);
        Assert.Null(again!.BatchId);
        Assert.Equal("mrn,ward\nMRN2,CCU", (await t.Store.GetAsync(again.MessageId, CancellationToken.None))!.Raw);
    }

    [Fact]
    public async Task A_file_source_with_a_batch_setting_splits_json_files()
    {
        await using var t = await TestEngine.CreateAsync();
        var inbox = Path.Combine(t.Directory, "in");
        Directory.CreateDirectory(inbox);
        var file = Path.Combine(inbox, "orders.json");
        await File.WriteAllTextAsync(file, """[{"order":"O1"},{"order":"O2"}]""");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));

        await t.DeployAsync(Samples.Channel("orders", new FileSource
        {
            Directory = inbox, Pattern = "*.json", PollSeconds = 1, MinAgeSeconds = 0,
            Batch = new BatchSettings { Split = BatchSplit.JsonArray },
        }, Samples.Capture()) with { DataType = DataType.Json, Metadata = [new MetadataColumn { Name = "order", Field = "order" }] });

        var deadline = DateTime.UtcNow.AddSeconds(10);
        MessagePage page;
        do
        {
            await Task.Delay(100);
            page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "orders" }, CancellationToken.None);
        }
        while (DateTime.UtcNow < deadline && page.Items.Count(m => m.Status == MessageStatus.Sent) < 2);

        Assert.Equal(["O1", "O2"], page.Items.OrderBy(m => m.Id).Select(m => m.Metadata!["order"]));
        Assert.Single(page.Items.Select(m => m.Metadata!["batchId"]).Distinct());
        Assert.Equal("orders.json", (await t.Store.GetAsync(page.Items[0].Id, CancellationToken.None))!.SourceMap["originalFilename"]);
    }

    [Fact]
    public void Batch_settings_are_validated()
    {
        static IReadOnlyList<string> Errors(BatchSettings batch) => ChannelValidator.Validate(Samples.Channel("b", new ChannelSource { Batch = batch }), []);

        Assert.Contains(Errors(new BatchSettings { Split = BatchSplit.Script }), e => e.Contains("source.batch.code is required", StringComparison.Ordinal));
        Assert.Contains(Errors(new BatchSettings { Split = BatchSplit.Script, Code = "return [" }), e => e.StartsWith("source.batch.code:", StringComparison.Ordinal));
        Assert.Contains(Errors(new BatchSettings { Split = BatchSplit.JsonArray, Path = "a..b" }), e => e.Contains("not a dotted JSON path", StringComparison.Ordinal));
        Assert.Contains(Errors(new BatchSettings { Split = BatchSplit.Hl7, Path = "entries" }), e => e.Contains("only applies to the jsonArray", StringComparison.Ordinal));
        Assert.Empty(Errors(new BatchSettings { Split = BatchSplit.JsonArray, Path = "$.bundle.items[0].list" }));
        Assert.Empty(Errors(new BatchSettings { Split = BatchSplit.X12 }));
    }
}
