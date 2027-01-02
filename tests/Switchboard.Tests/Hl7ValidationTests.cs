using Switchboard.Channels;
using Switchboard.Hl7;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Strict HL7 validation of received messages, and the MLLP sender's accepted ACK codes.</summary>
public sealed class Hl7ValidationTests
{
    private static IReadOnlyList<string> Check(string message, Hl7Validation? rules = null) =>
        Hl7Validator.Check(message, Hl7Message.Parse(message), rules ?? new Hl7Validation());

    [Fact]
    public void A_complete_message_passes() => Assert.Empty(Check(Samples.Adt()));

    [Fact]
    public void Msh_9_10_and_12_are_required()
    {
        Assert.Equal(["MSH-9.1 (message code) is empty", "MSH-10 (message control id) is empty", "MSH-12 (version) is empty"],
            Check("MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||||P|\rEVN|A01\r"));
        Assert.Contains("MSH-9.2 (trigger event) is empty", Check(Samples.Adt().Replace("ADT^A01", "ADT", StringComparison.Ordinal)));
        // an ACK has no trigger event in older versions
        Assert.Empty(Check("MSH|^~\\&|EMR|NORTH|HIS|NORTH|20270101120000||ACK|A1|P|2.3\rMSA|AA|1\r"));
    }

    [Fact]
    public void Versions_can_be_limited()
    {
        var rules = new Hl7Validation { Versions = ["2.3", "2.5.1"] };
        Assert.Equal(["version 2.5 is not accepted (accepted: 2.3, 2.5.1)"], Check(Samples.Adt(), rules));
        Assert.Empty(Check(Samples.Adt().Replace("|P|2.5", "|P|2.5.1^NORTH", StringComparison.Ordinal), rules)); // MSH-12.1 is the version id
    }

    [Fact]
    public void Segment_ids_must_be_upper_case_and_msh_must_not_repeat()
    {
        var violations = Check(Samples.Adt() + "zpi|1\r1AB|x\rMSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A01|2|P|2.5\r");
        Assert.Equal([
            "segment 5 id 'zpi' is not three upper-case letters or digits starting with a letter",
            "segment 6 id '1AB' is not three upper-case letters or digits starting with a letter",
            "segment 7 is a second MSH; split batches before they reach the channel",
        ], violations);
    }

    [Fact]
    public void Field_lengths_are_checked_only_when_a_limit_is_set()
    {
        var message = Samples.Adt(name: new string('A', 30) + "^Jane");
        Assert.Empty(Check(message));
        Assert.Equal(["PID-5 in segment 3 is 35 characters, more than 20"], Check(message, new Hl7Validation { MaxFieldLength = 20 }));
    }

    [Fact]
    public void The_built_in_table_names_missing_segments_and_can_be_turned_off()
    {
        var noVisit = Samples.Adt().Replace("PV1|1|I|ICU^01^A\r", "", StringComparison.Ordinal);
        Assert.Equal(["ADT^A01 needs a PV1 segment"], Check(noVisit));
        Assert.Empty(Check(noVisit, new Hl7Validation { RequiredSegments = false }));
        Assert.Equal(["ORU^R01 needs a OBR segment"], Check(Samples.Oru().Replace("OBR|1|ORD1||CBC^Complete blood count\r", "", StringComparison.Ordinal)));
        Assert.Empty(Check(Samples.Oru()));
        Assert.Empty(Check(Samples.Adt(trigger: "A99").Replace("PV1|1|I|ICU^01^A\r", "", StringComparison.Ordinal))); // not in the table
    }

    [Fact]
    public void Profiles_add_segments_and_fields_per_message_type()
    {
        var rules = new Hl7Validation
        {
            Profiles =
            [
                new Hl7Profile { MessageType = "ADT^*", Fields = ["PID-3.1", "PV1-3.1", "PID-7"] },
                new Hl7Profile { MessageType = "ADT^A01", Segments = ["ZPI", "NK1"] },
                new Hl7Profile { MessageType = "ORU", Segments = ["OBX"] },
                new Hl7Profile { MessageType = "*", Fields = ["MSH-4"] },
            ],
        };
        Assert.Equal(["ADT^A01 needs a ZPI segment (profile ADT^A01)", "ADT^A01 needs a NK1 segment (profile ADT^A01)"], Check(Samples.Adt(), rules));
        Assert.Equal(["PV1-3.1 is empty (profile ADT^*)", "MSH-4 is empty (profile *)"],
            Check(Samples.Adt(trigger: "A08", ward: "").Replace("|HIS|NORTH|", "|HIS||", StringComparison.Ordinal), rules));
        Assert.True(Hl7Validator.Matches("ADT", "ADT", "A03"));
        Assert.False(Hl7Validator.Matches("ADT^A01", "ADT", "A03"));
        Assert.False(Hl7Validator.Matches("ORU^*", "ADT", "A01"));
    }

    [Fact]
    public void Line_feeds_between_segments_are_read_unless_the_channel_asks_for_carriage_returns()
    {
        var lf = Samples.Adt().Replace('\r', '\n');
        Assert.Empty(Check(lf));
        Assert.Equal(["segments are separated by line feeds; HL7 requires a carriage return"], Check(lf, new Hl7Validation { ConvertLineBreaks = false }));
        Assert.Empty(Check(Samples.Adt(), new Hl7Validation { ConvertLineBreaks = false }));
    }

    [Fact]
    public async Task An_invalid_message_is_rejected_stored_as_an_error_and_never_reaches_a_destination()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("strict", null, Samples.Capture()) with { Hl7Validation = new Hl7Validation { Versions = ["2.5"] } });

        var ok = await t.SendAsync("strict", Samples.Adt());
        Assert.Equal(MessageStatus.Sent, ok.Status);

        var bad = await t.SendAsync("strict", Samples.Adt(controlId: "").Replace("PV1|1|I|ICU^01^A\r", "", StringComparison.Ordinal));
        Assert.Equal(MessageStatus.Error, bad.Status);
        const string reason = "HL7 validation failed: MSH-10 (message control id) is empty; ADT^A01 needs a PV1 segment.";
        Assert.Equal(reason, bad.Error);
        var ack = Hl7Message.Parse(bad.Response!);
        Assert.Equal("AR", ack.Get("MSA-1"));
        Assert.Equal(reason, ack.Get("ERR-8")); // MSA-3 is cut at 80 characters, ERR-8 keeps the whole list
        var stored = (await t.Store.GetAsync(bad.MessageId, CancellationToken.None))!;
        Assert.Equal((MessageStatus.Error, reason, "ADT^A01"), (stored.Message.Status, stored.Message.Error, stored.Message.Summary));
        Assert.Empty(stored.Destinations);
    }

    [Fact]
    public async Task The_reject_code_can_be_ae_and_goes_through_the_channel_ack_codes()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("ae", null, Samples.Capture()) with { Hl7Validation = new Hl7Validation { RejectWith = "AE" } });
        await t.DeployAsync(Samples.Channel("cr", new ChannelSource { Ack = new AckSettings { RejectCode = "CR" } }, Samples.Capture()) with { Hl7Validation = new Hl7Validation() });
        await t.DeployAsync(Samples.Channel("quiet", new ChannelSource { Response = ResponseMode.None }, Samples.Capture()) with { Hl7Validation = new Hl7Validation() });
        var noVersion = Samples.Adt().Replace("|P|2.5", "|P|", StringComparison.Ordinal);

        Assert.Equal("AE", Acknowledgement.Read((await t.SendAsync("ae", noVersion)).Response!)!.Value.Code);
        Assert.Equal("CR", Acknowledgement.Read((await t.SendAsync("cr", noVersion)).Response!)!.Value.Code);
        var quiet = await t.SendAsync("quiet", noVersion);
        Assert.Equal((MessageStatus.Error, (string?)null), (quiet.Status, quiet.Response));
    }

    [Fact]
    public async Task Validation_runs_on_the_text_the_preprocessor_returns()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("fixed", null, Samples.Capture()) with
        {
            Hl7Validation = new Hl7Validation { ConvertLineBreaks = false },
            Preprocessor = "return message.replace(/\\n/g, '\\r');",
        });
        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("fixed", Samples.Adt().Replace('\r', '\n'))).Status);
    }

    private static IReadOnlyList<string> Errors(ChannelDefinition channel) => ChannelValidator.Validate(channel, []);

    [Fact]
    public void Validation_settings_are_checked()
    {
        var channel = Samples.Channel("v", null, Samples.Capture());
        Assert.Empty(Errors(channel with { Hl7Validation = new Hl7Validation { Versions = ["2.3", "2.5.1"], MaxFieldLength = 200, Profiles = [new Hl7Profile { MessageType = "ADT^*", Segments = ["ZPI"], Fields = ["PID-3.1"] }] } }));

        Assert.Contains("hl7Validation applies to hl7v2 channels only.", Errors(channel with { DataType = DataType.Json, Hl7Validation = new Hl7Validation() }));
        Assert.Contains(Errors(channel with { Source = new ChannelSource { Response = ResponseMode.OnReceive }, Hl7Validation = new Hl7Validation() }),
            e => e.StartsWith("hl7Validation needs source.response afterProcessing or none", StringComparison.Ordinal));
        var bad = Errors(channel with
        {
            Hl7Validation = new Hl7Validation
            {
                RejectWith = "CR", MaxFieldLength = -1, Versions = ["v2"],
                Profiles = [new Hl7Profile { MessageType = "adt a01", Segments = ["pv1"], Fields = ["PID"] }, new Hl7Profile { MessageType = "ORU^R01" }],
            },
        });
        Assert.Equal([
            "hl7Validation.rejectWith 'CR': use AR or AE; source.ack maps them to enhanced-mode codes.",
            "hl7Validation.maxFieldLength cannot be negative; 0 sets no limit.",
            "hl7Validation.versions: 'v2' is not an HL7 version such as 2.3 or 2.5.1.",
            "hl7Validation.profiles[0].messageType 'adt a01': use a type such as ADT^A01, every event of a code such as ADT^*, or *.",
            "hl7Validation.profiles[0].segments: 'pv1' is not a segment id such as PV1 or ZPI.",
            "hl7Validation.profiles[0].fields: 'PID' is not an HL7 field path such as PID-3.1.",
            "hl7Validation.profiles[1]: list the segments or fields this message type must have.",
        ], bad);
    }

    // ---------------------------------------------------------------- MLLP sender: accepted codes

    [Fact]
    public async Task The_sender_counts_the_listed_codes_as_delivered()
    {
        await using var receiver = new FakeReceiver { Code = _ => AckCode.Error };
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("lenient", null, new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = receiver.Port, SuccessCodes = ["AA", "AE"] }));
        await t.DeployAsync(Samples.Channel("default", null, new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = receiver.Port }));
        await t.DeployAsync(Samples.Channel("enhanced", null, new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = receiver.Port, SuccessCodes = ["CA"] }));

        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("lenient", Samples.Adt(controlId: "S1"))).Status);
        Assert.Equal(MessageStatus.Queued, (await t.SendAsync("default", Samples.Adt(controlId: "S2"))).Status); // AE is retried

        receiver.Code = _ => AckCode.Accept;
        var onlyCa = await t.SendAsync("enhanced", Samples.Adt(controlId: "S3"));
        Assert.Equal(MessageStatus.Error, onlyCa.Status);
        var detail = (await t.Store.GetAsync(onlyCa.MessageId, CancellationToken.None))!;
        Assert.Equal("AA is not one of the accepted codes (CA).", detail.Destinations.Single().Error);
    }

    [Fact]
    public void Success_codes_are_checked()
    {
        var sender = new MllpDestination { Name = "emr", Host = "emr.north.example", Port = 6670 };
        Assert.Empty(Errors(Samples.Channel("s", null, sender with { SuccessCodes = ["AA", "CA", "AE"] })));
        Assert.Contains("destinations[0].successCodes: 'OK' is not an HL7 acknowledgement code: use AA, AE, AR, CA, CE or CR.", Errors(Samples.Channel("s", null, sender with { SuccessCodes = ["AA", "OK"] })));
        Assert.Contains("destinations[0].successCodes: list at least one code, or remove it to accept AA and CA.", Errors(Samples.Channel("s", null, sender with { SuccessCodes = [] })));
        Assert.Contains("destinations[0].successCodes needs requireAck: without an ACK there is no code to accept.", Errors(Samples.Channel("s", null, sender with { RequireAck = false, SuccessCodes = ["AA"] })));
    }

    // ---------------------------------------------------------------- Mirth importer

    private const string Listener = """
        <listenerConnectorProperties><host>0.0.0.0</host><port>6661</port></listenerConnectorProperties>
        <sourceConnectorProperties><responseVariable>Auto-generate (Destinations completed)</responseVariable><respondAfterProcessing>true</respondAfterProcessing></sourceConnectorProperties>
        <transmissionModeProperties><pluginPointName>MLLP</pluginPointName></transmissionModeProperties>
        """;

    private static string WithInbound(string xml, string inbound)
    {
        var index = xml.IndexOf("</outboundDataType></transformer>", StringComparison.Ordinal) + "</outboundDataType>".Length;
        return xml.Insert(index, inbound);
    }

    [Fact]
    public void Mirth_strict_validation_becomes_hl7_validation()
    {
        const string inbound = """
            <inboundProperties class="com.mirth.connect.plugins.datatypes.hl7v2.HL7v2DataTypeProperties" version="4.4.0">
              <serializationProperties class="com.mirth.connect.plugins.datatypes.hl7v2.HL7v2SerializationProperties" version="4.4.0">
                <handleRepetitions>true</handleRepetitions><useStrictParser>true</useStrictParser><useStrictValidation>true</useStrictValidation>
                <segmentDelimiter>\r</segmentDelimiter><convertLineBreaks>false</convertLineBreaks>
              </serializationProperties>
            </inboundProperties>
            """;
        var channel = MirthImportTests.One(WithInbound(MirthImportTests.Channel("Strict", "TCP Listener", Listener), inbound));

        Assert.Equal(new Hl7Validation { ConvertLineBreaks = false }, channel.Definition!.Hl7Validation! with { Versions = [], Profiles = [] });
        Assert.Contains(channel.Findings, f => f.Level == Migration.FindingLevel.Warning && f.Element == "HL7 v2 data type" && f.Message.Contains("HAPI", StringComparison.Ordinal));
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));

        var lenient = MirthImportTests.One(WithInbound(MirthImportTests.Channel("Lenient", "TCP Listener", Listener), inbound.Replace("<useStrictValidation>true", "<useStrictValidation>false", StringComparison.Ordinal)));
        Assert.Null(lenient.Definition!.Hl7Validation);

        var early = Listener.Replace("<respondAfterProcessing>true", "<respondAfterProcessing>false", StringComparison.Ordinal);
        var onReceive = MirthImportTests.One(WithInbound(MirthImportTests.Channel("Early", "TCP Listener", early), inbound));
        Assert.Null(onReceive.Definition!.Hl7Validation);
        Assert.Contains(onReceive.Findings, f => f.Level == Migration.FindingLevel.Manual && f.Element == "HL7 v2 data type");
    }

    [Theory]
    [InlineData("AA,CA", true, null)]
    [InlineData("AA", true, "AA")]
    [InlineData("AA, AE ,ca", true, "AA,AE,CA")]
    [InlineData("AA,AE", false, null)]
    public void Mirth_successful_ack_codes_become_success_codes(string codes, bool validate, string? expected)
    {
        var destination = $"""
            <connector>
              <metaDataId>1</metaDataId><name>EMR</name>
              <properties>
                <destinationConnectorProperties><queueEnabled>false</queueEnabled><validateResponse>{validate.ToString().ToLowerInvariant()}</validateResponse></destinationConnectorProperties>
                <transmissionModeProperties><pluginPointName>MLLP</pluginPointName></transmissionModeProperties>
                <remoteAddress>emr.north.example</remoteAddress><remotePort>7200</remotePort>
              </properties>
              <responseTransformer><inboundProperties><responseValidationProperties><successfulACKCode>{codes}</successfulACKCode></responseValidationProperties></inboundProperties></responseTransformer>
              <transportName>TCP Sender</transportName>
            </connector>
            """;
        var sender = Assert.IsType<MllpDestination>(MirthImportTests.One(MirthImportTests.Channel("Out", "Channel Reader", "", destination)).Definition!.Destinations.Single());
        Assert.Equal(expected, sender.SuccessCodes is null ? null : string.Join(",", sender.SuccessCodes));
    }

    [Fact]
    public void Validation_settings_survive_a_json_round_trip()
    {
        var channel = Samples.Channel("rt") with { Hl7Validation = new Hl7Validation { Versions = ["2.5"], RejectWith = "AE", Profiles = [new Hl7Profile { MessageType = "ADT^A01", Fields = ["PV1-3"] }] } };
        var back = ChannelJson.Deserialize(ChannelJson.Serialize(channel));
        Assert.Equal(("AE", "PV1-3", "2.5"), (back.Hl7Validation!.RejectWith, back.Hl7Validation.Profiles[0].Fields[0], back.Hl7Validation.Versions[0]));
        Assert.True(back.Hl7Validation.RequiredSegments && back.Hl7Validation.ConvertLineBreaks);
        var minimal = ChannelJson.Deserialize("""{ "id": "m", "name": "m", "source": { "type": "channel" }, "hl7Validation": {} }""").Hl7Validation!;
        Assert.Equal(("AR", true, true, 0), (minimal.RejectWith, minimal.RequiredSegments, minimal.ConvertLineBreaks, minimal.MaxFieldLength));
    }
}
