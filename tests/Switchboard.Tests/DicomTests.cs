using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FellowOakDicom;
using FellowOakDicom.IO.Buffer;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Synthetic DICOM objects: a fictional patient, random pixel data and UIDs under the UUID-derived 2.25 root.</summary>
internal static class DicomSamples
{
    public static DicomFile Ct(string patientId = "MRN100001", string modality = "CT", int size = 64)
    {
        var dataset = new DicomDataset(DicomTransferSyntax.ExplicitVRLittleEndian)
        {
            { DicomTag.SOPClassUID, DicomUID.CTImageStorage },
            { DicomTag.SOPInstanceUID, DicomUIDGenerator.GenerateDerivedFromUUID() },
            { DicomTag.StudyInstanceUID, DicomUIDGenerator.GenerateDerivedFromUUID() },
            { DicomTag.SeriesInstanceUID, DicomUIDGenerator.GenerateDerivedFromUUID() },
            { DicomTag.PatientID, patientId },
            { DicomTag.PatientName, "Doe^Jane" },
            { DicomTag.PatientBirthDate, "19800101" },
            { DicomTag.PatientSex, "F" },
            { DicomTag.AccessionNumber, "ACC1001" },
            { DicomTag.Modality, modality },
            { DicomTag.StudyDate, "20270101" },
            { DicomTag.StudyDescription, "Chest" },
            { DicomTag.InstitutionName, "NORTH" },
            { DicomTag.SamplesPerPixel, (ushort)1 },
            { DicomTag.PhotometricInterpretation, "MONOCHROME2" },
            { DicomTag.Rows, (ushort)size },
            { DicomTag.Columns, (ushort)size },
            { DicomTag.BitsAllocated, (ushort)16 },
            { DicomTag.BitsStored, (ushort)12 },
            { DicomTag.HighBit, (ushort)11 },
            { DicomTag.PixelRepresentation, (ushort)0 },
        };
        var pixels = new byte[size * size * 2];
        new Random(7).NextBytes(pixels);
        dataset.Add(new DicomOtherWord(DicomTag.PixelData, new MemoryByteBuffer(pixels)));
        return new DicomFile(dataset);
    }

    public static async Task<DicomStatus?> StoreAsync(int port, string callingAe, string calledAe, DicomFile file)
    {
        DicomStatus? status = null;
        var client = DicomClientFactory.Create("127.0.0.1", port, false, callingAe, calledAe);
        await client.AddRequestAsync(new DicomCStoreRequest(file) { OnResponseReceived = (_, r) => status = r.Status });
        await client.SendAsync();
        return status;
    }
}

public sealed class DicomTests
{
    private static ChannelDefinition Listener(string id, int port, string ae = "SWITCHBOARD", params DestinationDefinition[] destinations) => new()
    {
        Id = id,
        Name = id,
        DataType = DataType.Dicom,
        Source = new DicomSource { Host = "127.0.0.1", Port = port, AeTitle = ae },
        Destinations = destinations,
    };

    private static async Task<MessageDetail> OnlyMessageAsync(TestEngine t, string channelId, Func<MessageDetail, bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = channelId }, CancellationToken.None);
            if (page.Items.Count > 0 && await t.Store.GetAsync(page.Items[0].Id, CancellationToken.None) is { } detail && until(detail)) return detail;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"No finished message on {channelId}.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public void Metadata_has_the_headline_attributes_and_the_text_tags_but_no_pixel_data()
    {
        var file = DicomSamples.Ct();
        var doc = DicomMetadata.Describe(file, part10: null);

        Assert.Equal("MRN100001", (string?)doc["patientId"]);
        Assert.Equal("Doe^Jane", (string?)doc["patientName"]);
        Assert.Equal("CT", (string?)doc["modality"]);
        Assert.Equal("ACC1001", (string?)doc["accessionNumber"]);
        Assert.Equal(file.Dataset.GetString(DicomTag.StudyInstanceUID), (string?)doc["studyInstanceUid"]);
        Assert.Equal(DicomUID.CTImageStorage.UID, (string?)doc["sopClassUid"]);
        Assert.Equal("CT Image Storage", (string?)doc["sopClass"]);
        Assert.Equal(DicomTransferSyntax.ExplicitVRLittleEndian.UID.UID, (string?)doc["transferSyntaxUid"]);
        var tags = doc["tags"]!.AsObject();
        Assert.Equal("NORTH", (string?)tags["InstitutionName"]);
        Assert.Equal("64", (string?)tags["Rows"]);
        Assert.False(tags.ContainsKey("PixelData"));
        Assert.Null(doc["object"]);
        Assert.Equal("message-7-1.dcm", Attachments.FileName(7, 1, DicomMetadata.MimeType));
    }

    [Fact]
    public void A_dicom_message_reads_like_json_and_summarises_as_its_modality()
    {
        var content = MessageContent.Parse(DicomMetadata.Describe(DicomSamples.Ct(modality: "MR"), null).ToJsonString(), DataType.Dicom);

        Assert.IsType<DicomContent>(content);
        Assert.Equal("DICOM MR", content.Summary);
        Assert.Equal("NORTH", content.Get("tags.InstitutionName"));
        Assert.IsType<DicomContent>(content.Clone());
        Assert.Equal(content.Get("sopInstanceUid"), content.CorrelationId);
    }

    [Fact]
    public async Task Objects_are_stored_with_the_object_as_an_attachment_and_sent_on_unchanged()
    {
        await using var t = await TestEngine.CreateAsync();
        var gatewayPort = TestEngine.FreePort();
        var pacsPort = TestEngine.FreePort();
        await t.DeployAsync(Listener("pacs", pacsPort, "NORTH_PACS") with { Metadata = [new MetadataColumn { Name = "accession", Field = "accessionNumber" }] });
        await t.DeployAsync(Listener("gateway", gatewayPort, "NORTH_GW",
            new DicomDestination { Name = "pacs", Host = "127.0.0.1", Port = pacsPort, CalledAeTitle = "NORTH_PACS", CallingAeTitle = "NORTH_GW" }) with
        {
            Source = new DicomSource { Host = "127.0.0.1", Port = gatewayPort, AeTitle = "NORTH_GW", AllowedCallingAeTitles = ["NORTH_CT"] },
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "modality", Value = "CT" }] },
        });
        var file = DicomSamples.Ct(size: 256);
        var original = DicomMetadata.Encode(file);

        Assert.Equal(DicomStatus.Success, await DicomSamples.StoreAsync(gatewayPort, "NORTH_CT", "NORTH_GW", file));

        var gateway = await OnlyMessageAsync(t, "gateway", m => m.Message.Status == MessageStatus.Sent);
        Assert.Equal("DICOM CT", gateway.Message.Summary);
        Assert.Equal("NORTH_CT", gateway.SourceMap["callingAe"]?.ToString());
        // the stored text holds the metadata and a token, not 170 KB of base64 pixel data
        Assert.True(gateway.Raw!.Length < 8000, $"raw message is {gateway.Raw.Length} characters");
        Assert.Matches(@"""object"":""\$\{attachment:[0-9a-f]{32}\}""", gateway.Raw);
        Assert.StartsWith("C-STORE Success", gateway.Destinations.Single().Response, StringComparison.Ordinal);
        var attachment = Assert.Single(await t.Engine.Attachments!.ListAsync("gateway", gateway.Message.Id, CancellationToken.None));
        // the listener writes its own file meta group, so the size is close to the original but not equal
        Assert.Equal("application/dicom", attachment.MimeType);
        Assert.InRange(attachment.Size, original.Length - 256, original.Length + 256);

        var pacs = await OnlyMessageAsync(t, "pacs", m => m.Message.Status != MessageStatus.Received);
        Assert.Equal("ACC1001", pacs.Message.Metadata!["accession"]);
        Assert.Equal("NORTH_GW", pacs.SourceMap["callingAe"]?.ToString());
        var received = await t.Engine.Attachments.ReadAsync("pacs", pacs.Message.Id,
            Assert.Single(await t.Engine.Attachments.ListAsync("pacs", pacs.Message.Id, CancellationToken.None)).Id, CancellationToken.None);
        var copy = DicomFile.Open(new MemoryStream(Attachments.Decode(received!)));
        Assert.Equal(file.Dataset.GetString(DicomTag.SOPInstanceUID), copy.Dataset.GetString(DicomTag.SOPInstanceUID));
        Assert.Equal(file.Dataset.GetValues<byte>(DicomTag.PixelData), copy.Dataset.GetValues<byte>(DicomTag.PixelData));
    }

    [Fact]
    public async Task Echo_succeeds_and_wrong_ae_titles_are_refused()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Listener("echo", port, "NORTH_GW") with
        {
            Source = new DicomSource { Host = "127.0.0.1", Port = port, AeTitle = "NORTH_GW", AllowedCallingAeTitles = ["NORTH_CT"] },
        });

        var ok = await Dicom.EchoAsync("127.0.0.1", port, "NORTH_CT", "NORTH_GW", 10, CancellationToken.None);
        Assert.True(ok.Success, ok.Error);
        Assert.StartsWith("C-ECHO Success", ok.Response, StringComparison.Ordinal);

        var wrongCalled = await Dicom.EchoAsync("127.0.0.1", port, "NORTH_CT", "OTHER", 10, CancellationToken.None);
        Assert.False(wrongCalled.Success);
        Assert.True(wrongCalled.Retryable);
        Assert.Contains("refused the association", wrongCalled.Error, StringComparison.Ordinal);
        Assert.Contains("CalledAENotRecognized", wrongCalled.Error, StringComparison.Ordinal);

        var wrongCalling = await Dicom.EchoAsync("127.0.0.1", port, "NORTH_MR", "NORTH_GW", 10, CancellationToken.None);
        Assert.Contains("CallingAENotRecognized", wrongCalling.Error, StringComparison.Ordinal);

        var nobody = await Dicom.EchoAsync("127.0.0.1", TestEngine.FreePort(), "NORTH_CT", "NORTH_GW", 3, CancellationToken.None);
        Assert.False(nobody.Success);
        Assert.True(nobody.Retryable);
    }

    [Fact]
    public async Task A_message_that_fails_answers_processing_failure()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Listener("failing", port, "SWITCHBOARD",
            new DicomDestination { Name = "down", Host = "127.0.0.1", Port = TestEngine.FreePort(), CalledAeTitle = "PACS", TimeoutSeconds = 3, Queue = new QueueSettings { Mode = QueueMode.Never } }));

        var status = await DicomSamples.StoreAsync(port, "NORTH_CT", "SWITCHBOARD", DicomSamples.Ct());

        Assert.Equal(DicomStatus.ProcessingFailure, status);
        var message = await OnlyMessageAsync(t, "failing", m => m.Message.Status == MessageStatus.Error);
        Assert.Equal(MessageStatus.Error, message.Destinations.Single().Status);
    }

    [Fact]
    public async Task Sop_classes_outside_the_list_are_not_accepted()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Listener("mr-only", port) with
        {
            Source = new DicomSource { Host = "127.0.0.1", Port = port, SopClasses = [DicomUID.MRImageStorage.UID] },
        });

        // the presentation context for CT is rejected, so the request never reaches the channel
        Assert.NotEqual(DicomStatus.Success, await DicomSamples.StoreAsync(port, "NORTH_CT", "SWITCHBOARD", DicomSamples.Ct()));
        var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "mr-only" }, CancellationToken.None);
        Assert.Empty(page.Items);
    }

    [Fact]
    public async Task A_dicom_sender_refuses_messages_without_an_object()
    {
        var channel = Listener("x", 1);
        var sender = new DicomDestinationConnector(new DicomDestination { Name = "pacs", Host = "127.0.0.1", Port = 1, CalledAeTitle = "PACS" });
        OutboundMessage Message(string text) =>
            new(text, new MessageContext(channel, 1, MessageContent.Parse("{}", DataType.Json), new MessageMaps(new(), new())));

        var noObject = await sender.SendAsync(Message("""{"patientId":"MRN1"}"""), CancellationToken.None);
        Assert.False(noObject.Retryable);
        Assert.Contains("no DICOM object", noObject.Error, StringComparison.Ordinal);
        var notDicom = await sender.SendAsync(Message("""{"object":"aGVsbG8="}"""), CancellationToken.None);
        Assert.False(notDicom.Retryable);
        Assert.Contains("not a DICOM file", notDicom.Error, StringComparison.Ordinal);
        var hl7 = await sender.SendAsync(Message(Samples.Adt()), CancellationToken.None);
        Assert.Contains("not a DICOM metadata document", hl7.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0x0000, true, false)]
    [InlineData(0xB000, true, false)]
    [InlineData(0xA700, false, true)]
    [InlineData(0x0110, false, true)]
    [InlineData(0x0122, false, false)]
    [InlineData(0xA900, false, false)]
    [InlineData(0xC000, false, false)]
    public void Statuses_map_to_delivered_retry_or_give_up(int code, bool success, bool retry)
    {
        var result = Dicom.Interpret("C-STORE", DicomStatus.Lookup((ushort)code));
        Assert.Equal((success, retry), (result.Success, result.Retryable));
        Assert.True(Dicom.Interpret("C-STORE", null).Retryable);
    }

    [Fact]
    public void Validation_covers_ae_titles_ports_data_type_and_storage()
    {
        IReadOnlyList<string> Errors(ChannelDefinition c, params ChannelDefinition[] others) => ChannelValidator.Validate(c, others);
        var good = Listener("dicom-in", 11112, "NORTH_GW", new DicomDestination { Name = "pacs", Host = "pacs", Port = 104, CalledAeTitle = "NORTH_PACS" });
        Assert.Empty(Errors(good));
        Assert.Empty(Errors(good with { Source = new DicomSource { Port = 11112, AeTitle = "" } }));

        Assert.Contains(Errors(good with { DataType = DataType.Hl7v2 }), e => e.StartsWith("dataType must be dicom", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, AeTitle = "A_TITLE_LONGER_THAN_16" } }), e => e.StartsWith("source.aeTitle", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, AllowedCallingAeTitles = ["BAD\\AE"] } }), e => e.StartsWith("source.allowedCallingAeTitles[0]", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, SopClasses = ["ct"] } }), e => e.StartsWith("source.sopClasses", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, MaxObjectMegabytes = 0 } }), e => e.StartsWith("source.maxObjectMegabytes", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, RespondFrom = "pacs" } }), e => e.StartsWith("source.respondFrom does not apply", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Source = new DicomSource { Port = 11112, Batch = new BatchSettings { Split = BatchSplit.JsonArray } } }), e => e.StartsWith("source.batch does not apply", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Storage = new StorageSettings { StoreContent = false } }), e => e.StartsWith("storage.storeContent must be true", StringComparison.Ordinal));
        Assert.Contains(Errors(good with { Attachments = new AttachmentSettings { Type = AttachmentHandler.Json, Path = "$.object" } }), e => e.StartsWith("attachments: dicom channels", StringComparison.Ordinal));

        var mllp = Samples.Channel("adt", new MllpSource { Port = 11112 });
        Assert.Contains(Errors(good, mllp), e => e == "source.port 11112 is already used by channel 'adt'.");
        Assert.Contains(Errors(mllp, good), e => e == "source.port 11112 is already used by channel 'dicom-in'.");

        var badSender = good with { Destinations = [new DicomDestination { Name = "pacs", Host = "", Port = 0, CalledAeTitle = " ", CallingAeTitle = "ÇAĞRI" }] };
        var errors = Errors(badSender);
        Assert.Contains("destinations[0].host is required.", errors);
        Assert.Contains("destinations[0].port must be between 1 and 65535.", errors);
        Assert.Contains(errors, e => e.StartsWith("destinations[0].calledAeTitle", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("destinations[0].callingAeTitle", StringComparison.Ordinal));
    }

    [Fact]
    public void Dicom_connectors_round_trip_through_channel_json()
    {
        var channel = Listener("round", 11112, "NORTH_GW", new DicomDestination { Name = "pacs", Host = "pacs", Port = 104, CalledAeTitle = "NORTH_PACS" }) with
        {
            Source = new DicomSource { Port = 11112, AeTitle = "NORTH_GW", AllowedCallingAeTitles = ["NORTH_CT"], SopClasses = [DicomUID.CTImageStorage.UID] },
        };
        var json = ChannelJson.Serialize(channel);

        Assert.Contains("\"dataType\": \"dicom\"", json, StringComparison.Ordinal);
        var back = ChannelJson.Deserialize(json);
        var source = Assert.IsType<DicomSource>(back.Source);
        Assert.Equal(["NORTH_CT"], source.AllowedCallingAeTitles);
        Assert.Equal("NORTH_PACS", Assert.IsType<DicomDestination>(back.Destinations.Single()).CalledAeTitle);
    }

    [Fact]
    public async Task The_console_echo_check_is_for_administrators_and_reports_the_answer()
    {
        var port = TestEngine.FreePort();
        var channel = ChannelJson.Serialize(Listener("modality-in", port, "NORTH_GW"));
        using var app = new SwitchboardApp(("modality-in", channel));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").EnumerateArray()
            .Any(c => c.GetProperty("channel").GetProperty("state").GetString() == "started"));

        var ok = await (await admin.PostAsJsonAsync("/api/dicom/echo", new { host = "127.0.0.1", port, calledAeTitle = "NORTH_GW" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(ok.GetProperty("success").GetBoolean(), ok.ToString());
        var refused = await (await admin.PostAsJsonAsync("/api/dicom/echo", new { host = "127.0.0.1", port, calledAeTitle = "OTHER" })).Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(refused.GetProperty("success").GetBoolean());
        Assert.Contains("CalledAENotRecognized", refused.GetProperty("error").GetString(), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/dicom/echo", new { host = "", port = 0, calledAeTitle = "" })).StatusCode);
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/dicom/echo", new { host = "127.0.0.1", port, calledAeTitle = "NORTH_GW" })).StatusCode);
    }

    [Fact]
    public void Default_masking_hides_the_patient_in_dicom_metadata()
    {
        var masker = new Switchboard.Privacy.ContentMasker(Switchboard.Server.Security.MaskingOptions.DefaultFields, Switchboard.Server.Security.MaskingOptions.DefaultJsonPaths);
        var doc = DicomMetadata.Describe(DicomSamples.Ct(), null).ToJsonString();

        var masked = JsonNode.Parse(masker.Begin().Content(doc)!)!;

        Assert.Equal("***", (string?)masked["patientName"]);
        Assert.Equal("***", (string?)masked["patientBirthDate"]);
        Assert.Equal("***", (string?)masked["tags"]!["PatientName"]);
        Assert.Equal("***", (string?)masked["tags"]!["PatientBirthDate"]);
        Assert.Equal("MRN100001", (string?)masked["patientId"]);
        Assert.Equal("CT", (string?)masked["modality"]);
    }
}
