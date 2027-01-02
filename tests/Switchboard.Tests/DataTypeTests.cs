using System.Text.Json.Nodes;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>The delimited and X12 data types: parsing, paths, round trips, scripts and validation.</summary>
public class DataTypeTests
{
    private const string Csv = "mrn,name,ward\r\nMRN1,\"Doe, Jane\",ICU\r\nMRN2,\"Roe \"\"JR\"\"\",CCU\r\n";

    private static readonly DelimitedSettings WithHeader = new() { Header = true };

    internal const string Claim =
        "ISA*00*          *00*          *ZZ*NORTHHIS       *ZZ*PAYER01        *270101*1200*^*00501*000000101*0*P*:~\n" +
        "GS*HC*NORTHHIS*PAYER01*20270101*1200*101*X*005010X222A1~\n" +
        "ST*837*0001*005010X222A1~\n" +
        "NM1*41*2*NORTH GENERAL*****46*NORTH01~\n" +
        "NM1*IL*1*DOE*JANE****MI*MEM1001~\n" +
        "CLM*PAT1001*150***11:B:1*Y*A*Y*Y~\n" +
        "SE*5*0001~\n" +
        "ST*837*0002*005010X222A1~\n" +
        "NM1*41*2*NORTH GENERAL*****46*NORTH01~\n" +
        "NM1*IL*1*ROE*JOHN****MI*MEM1002~\n" +
        "CLM*PAT1002*90***11:B:1*Y*A*Y*Y~\n" +
        "SE*5*0002~\n" +
        "GE*2*101~\n" +
        "IEA*1*000000101~\n";

    // ---------------------------------------------------------------- delimited

    [Fact]
    public void Delimited_paths_address_records_by_column_name_or_position()
    {
        var content = DelimitedContent.Parse(Csv, WithHeader);

        Assert.Equal(["mrn", "name", "ward"], content.ColumnNames);
        Assert.Equal(2, content.Rows.Count);
        Assert.Equal("Doe, Jane", content.Get("row[1].name"));
        Assert.Equal("Roe \"JR\"", content.Get("row[2].name"));
        Assert.Equal("CCU", content.Get("row[2].3"));
        Assert.Equal("MRN1", content.Get("mrn"));          // a bare column reads the first record
        Assert.Equal("MRN1", content.Get("row.mrn"));
        Assert.Equal("", content.Get("row[9].mrn"));
        Assert.Equal("", content.Get("row[1].missing"));
        Assert.Equal("MRN2,\"Roe \"\"JR\"\"\",CCU", content.Get("row[2]"));
        Assert.Throws<FormatException>(() => content.Get("row[0].mrn"));
    }

    [Fact]
    public void Untouched_delimited_content_is_serialised_exactly_as_received()
    {
        var content = DelimitedContent.Parse(Csv, WithHeader);
        Assert.Equal(Csv, content.Serialize());
        Assert.Equal(Csv, content.Clone().Serialize());
    }

    [Fact]
    public void Setting_a_value_quotes_where_needed_and_keeps_the_line_endings()
    {
        var content = DelimitedContent.Parse(Csv, WithHeader);
        content.Set("row[1].ward", "ICU; bed 4");
        content.Set("row[2].name", "Roe, John");
        content.Set("row[3].1", "MRN3");

        Assert.Equal("mrn,name,ward\r\nMRN1,\"Doe, Jane\",ICU; bed 4\r\nMRN2,\"Roe, John\",CCU\r\nMRN3\r\n", content.Serialize());
        Assert.Throws<InvalidOperationException>(() => content.Set("row[1].bed", "4"));
    }

    [Fact]
    public void Custom_separators_and_column_names_are_honoured()
    {
        var settings = new DelimitedSettings { ColumnSeparator = "|", RecordSeparator = "\\n", Quote = "", ColumnNames = ["code", "text"] };
        var content = DelimitedContent.Parse("A01|Admit \"now\"\nA03|Discharge\n", settings);

        Assert.Equal("Admit \"now\"", content.Get("row[1].text"));
        Assert.Equal("A03", content.Get("row[2].code"));
        content.Set("row[2].text", "Discharge home");
        Assert.Equal("A01|Admit \"now\"\nA03|Discharge home\n", content.Serialize());
    }

    [Fact]
    public void Tab_separated_values_can_be_configured_with_an_escape()
    {
        var content = DelimitedContent.Parse("MRN1\tDoe\nMRN2\tRoe", new DelimitedSettings { ColumnSeparator = "\\t" });
        Assert.Equal("Roe", content.Get("row[2].2"));
    }

    [Fact]
    public void Quoted_values_may_span_lines_and_an_unclosed_quote_is_an_error()
    {
        var content = DelimitedContent.Parse("id,note\n1,\"first line\nsecond line\"\n2,plain\n", WithHeader);
        Assert.Equal("first line\nsecond line", content.Get("row[1].note"));
        Assert.Equal("plain", content.Get("row[2].note"));

        Assert.Throws<FormatException>(() => DelimitedContent.Parse("id,note\n1,\"never closed\n", WithHeader));
    }

    [Fact]
    public void Delimited_records_convert_to_json_objects_or_arrays()
    {
        var objects = DelimitedContent.Parse(Csv, WithHeader).ToJson();
        Assert.Equal(2, objects.Count);
        Assert.Equal(["mrn", "name", "ward"], objects[0]!.AsObject().Select(p => p.Key));
        Assert.Equal("Doe, Jane", objects[0]!["name"]!.GetValue<string>());
        Assert.Equal("Roe \"JR\"", objects[1]!["name"]!.GetValue<string>());

        var arrays = DelimitedContent.Parse("1,2\n3,4\n", null).ToJson();
        Assert.Equal("""[["1","2"],["3","4"]]""", arrays.ToJsonString());
    }

    [Fact]
    public async Task Delimited_channels_run_filters_steps_scripts_and_metadata()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("census", destinations: Samples.Capture()) with
        {
            DataType = DataType.Delimited,
            Delimited = WithHeader,
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "row[1].ward", Op = FilterOperator.In, Values = ["ICU", "CCU"] }] },
            Transformer =
            [
                new SetStep { Field = "row[1].ward", Value = "${row[1].ward}-NORTH" },
                new ScriptStep { Code = "channelMap.put('count', msg.count()); channelMap.put('json', JSON.stringify(msg.toJson()[0])); msg.set('row[2].mrn', 'MRN9');" },
            ],
            Metadata = [new MetadataColumn { Name = "mrn", Field = "row[1].mrn" }],
        });

        var r = await t.SendAsync("census", Csv);
        Assert.Equal(MessageStatus.Sent, r.Status);
        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Equal("mrn,name,ward\r\nMRN1,\"Doe, Jane\",ICU-NORTH\r\nMRN9,\"Roe \"\"JR\"\"\",CCU\r\n", detail.Transformed);
        Assert.Equal("MRN1", detail.Message.Metadata!["mrn"]);
        Assert.Equal(2, Convert.ToInt32(detail.ChannelMap["count"], System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("MRN1", JsonNode.Parse((string)detail.ChannelMap["json"]!)!["mrn"]!.GetValue<string>());
        Assert.Equal("delimited", detail.Message.Summary);

        var filtered = await t.SendAsync("census", "mrn,name,ward\nMRN3,Poe,ER\n");
        Assert.Equal(MessageStatus.Filtered, filtered.Status);
    }

    // ---------------------------------------------------------------- X12

    [Fact]
    public void X12_delimiters_come_from_the_isa_segment()
    {
        var x12 = X12Content.Parse(Claim);
        Assert.Equal(('*', ':', '~'), (x12.ElementSeparator, x12.ComponentSeparator, x12.SegmentTerminator));
        Assert.Equal("X12 837", x12.Summary);
        Assert.Equal("000000101", x12.CorrelationId);

        var other = X12Content.Parse(Claim.Replace('*', '|').Replace(':', '>').Replace("~\n", "'"));
        Assert.Equal(('|', '>', '\''), (other.ElementSeparator, other.ComponentSeparator, other.SegmentTerminator));
        Assert.Equal("ROE", other.Get("NM1[4]-03"));
    }

    [Fact]
    public void X12_paths_address_segments_elements_and_components()
    {
        var x12 = X12Content.Parse(Claim);
        Assert.Equal("DOE", x12.Get("NM1[2]-03"));
        Assert.Equal("DOE", x12.Get("NM1[2]-3"));
        Assert.Equal("11", x12.Get("CLM-05-1"));
        Assert.Equal("B", x12.Get("CLM-05.2"));
        Assert.Equal("NORTHHIS       ", x12.Get("ISA-06"));
        Assert.Equal("SE*5*0001", x12.Get("SE"));
        Assert.Equal("", x12.Get("NM1[9]-03"));
        Assert.Equal("", x12.Get("CLM-20"));
        Assert.Equal(4, x12.Count("NM1"));
        Assert.Throws<FormatException>(() => x12.Get("PID.5.1"));
    }

    [Fact]
    public void X12_round_trips_unchanged_and_edits_keep_the_delimiters_and_line_breaks()
    {
        var x12 = X12Content.Parse(Claim);
        Assert.Equal(Claim, x12.Serialize());

        x12.Set("NM1[2]-04", "JANET");
        x12.Set("CLM-05-3", "7");
        x12.Set("CLM-12", "P");
        var edited = x12.Serialize();
        Assert.Contains("NM1*IL*1*DOE*JANET****MI*MEM1001~\n", edited, StringComparison.Ordinal);
        Assert.Contains("CLM*PAT1001*150***11:B:7*Y*A*Y*Y***P~\n", edited, StringComparison.Ordinal);
        Assert.Equal(Claim.Length + 5, edited.Length);
        Assert.Throws<InvalidOperationException>(() => x12.Set("REF-02", "x"));
    }

    [Fact]
    public void Content_that_is_not_x12_is_rejected()
    {
        Assert.Throws<FormatException>(() => X12Content.Parse("MSH|^~\\&|HIS"));
        Assert.Throws<FormatException>(() => X12Content.Parse("ISA*00*short~"));
    }

    [Fact]
    public async Task X12_channels_run_steps_and_scripts_with_the_path_api()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("claims", destinations: Samples.Capture()) with
        {
            DataType = DataType.X12,
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "ST-01", Value = "837" }] },
            Transformer =
            [
                new CopyStep { From = "NM1[2]-09", To = "NM1[2]-08" },
                new ScriptStep { Code = "channelMap.put('members', msg.count('NM1')); msg.set('CLM-02', '175'); channelMap.put('first', msg.segments('CLM')[0]);" },
            ],
            Metadata = [new MetadataColumn { Name = "member", Field = "NM1[2]-09" }],
        });

        var r = await t.SendAsync("claims", Claim);
        Assert.Equal(MessageStatus.Sent, r.Status);
        var detail = (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!;
        Assert.Contains("NM1*IL*1*DOE*JANE****MEM1001*MEM1001~", detail.Transformed, StringComparison.Ordinal);
        Assert.Equal("CLM*PAT1001*175***11:B:1*Y*A*Y*Y", detail.ChannelMap["first"]);
        Assert.Equal("MEM1001", detail.Message.Metadata!["member"]);
        Assert.Equal("X12 837", detail.Message.Summary);
        Assert.Equal("000000101", detail.Message.CorrelationId);
    }

    [Fact]
    public void Masking_hides_delimited_and_x12_content_entirely()
    {
        // neither format can be masked field by field, so a masked role sees none of it rather than all of it
        var masker = new Privacy.ContentMasker(["PID-5"]);
        Assert.Equal(Privacy.ContentMasker.Mask, masker.Begin().Content(Csv));
        Assert.Equal(Privacy.ContentMasker.Mask, masker.Begin().Content(Claim));
    }

    // ---------------------------------------------------------------- validation

    [Fact]
    public void Paths_are_checked_against_the_channel_data_type()
    {
        var x12 = Samples.Channel("x") with { DataType = DataType.X12, Transformer = [new SetStep { Field = "PID-5.1.2.3", Value = "" }] };
        Assert.Contains(ChannelValidator.Validate(x12, []), e => e.Contains("is not an X12 path", StringComparison.Ordinal));

        var csv = Samples.Channel("c") with { DataType = DataType.Delimited, Transformer = [new SetStep { Field = "row[1]..name", Value = "" }] };
        Assert.Contains(ChannelValidator.Validate(csv, []), e => e.Contains("is not a delimited path", StringComparison.Ordinal));

        var good = Samples.Channel("g") with { DataType = DataType.Delimited, Transformer = [new SetStep { Field = "row[2].name", Value = "" }, new CopyStep { From = "mrn", To = "row[1].3" }] };
        Assert.Empty(ChannelValidator.Validate(good, []));
    }

    [Fact]
    public void Delimited_settings_are_validated()
    {
        var channel = Samples.Channel("c") with
        {
            DataType = DataType.Delimited,
            Delimited = new DelimitedSettings { ColumnSeparator = ",", RecordSeparator = ",", ColumnNames = ["a", "a.b", "a"] },
        };
        var errors = ChannelValidator.Validate(channel, []);
        Assert.Contains(errors, e => e.Contains("must differ", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("used twice", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("cannot contain", StringComparison.Ordinal));
    }

    [Fact]
    public void New_data_types_survive_the_channel_file()
    {
        var channel = Samples.Channel("c") with { DataType = DataType.Delimited, Delimited = new DelimitedSettings { ColumnSeparator = "\\t", Header = true } };
        var json = ChannelJson.Serialize(channel);
        Assert.Contains("\"dataType\": \"delimited\"", json, StringComparison.Ordinal);
        var read = ChannelJson.Deserialize(json).Delimited!;
        Assert.Equal(("\\t", "\n", "\"", true), (read.ColumnSeparator, read.RecordSeparator, read.Quote, read.Header));
        Assert.Equal(DataType.X12, ChannelJson.Deserialize("""{ "id": "x", "name": "x", "dataType": "x12", "source": { "type": "channel" } }""").DataType);
    }
}
