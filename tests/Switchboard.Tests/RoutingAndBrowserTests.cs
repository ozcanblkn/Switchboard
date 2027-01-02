using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Switchboard.Channels;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Destination sets, reprocessing to chosen destinations, removing messages and the richer message search.</summary>
public sealed class RoutingAndBrowserTests
{
    private static ChannelDefinition Router(string id, IReadOnlyList<TransformStep>? transformer = null) => Samples.Channel(id, null,
        Samples.Capture("emr"), Samples.Capture("lab"), Samples.Capture("archive")) with { Transformer = transformer ?? [] };

    // ---------------------------------------------------------------- destination set

    [Fact]
    public async Task A_source_script_takes_destinations_out_of_the_set_and_they_are_recorded_as_filtered()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Router("set-script", [new ScriptStep
        {
            Code = "if (msg.get('MSH-9.1') == 'ORU') destinationSet.removeAllExcept(['lab', 3]); else destinationSet.remove('lab');",
        }]));

        var oru = await t.Store.GetAsync((await t.SendAsync("set-script", Samples.Oru("S-1"))).MessageId, CancellationToken.None);
        var adt = await t.Store.GetAsync((await t.SendAsync("set-script", Samples.Adt("S-2"))).MessageId, CancellationToken.None);

        Assert.Equal([MessageStatus.Filtered, MessageStatus.Sent, MessageStatus.Sent], oru!.Destinations.Select(d => d.Status));
        Assert.Equal("Removed from the destination set", oru.Destinations[0].FilterReason);
        Assert.Equal([MessageStatus.Sent, MessageStatus.Filtered, MessageStatus.Sent], adt!.Destinations.Select(d => d.Status));
        Assert.Equal(MessageStatus.Sent, adt.Message.Status);
    }

    [Fact]
    public async Task A_destination_set_step_applies_only_when_its_filter_matches()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Router("set-step", [new DestinationSetStep
        {
            Action = DestinationSetAction.RemoveAllExcept,
            Destinations = ["archive"],
            Filter = new FilterDefinition { Rules = [new FilterRule { Field = "MSH-9.2", Value = "A08" }] },
        }]));

        var update = await t.Store.GetAsync((await t.SendAsync("set-step", Samples.Adt("T-1", trigger: "A08"))).MessageId, CancellationToken.None);
        var admit = await t.Store.GetAsync((await t.SendAsync("set-step", Samples.Adt("T-2"))).MessageId, CancellationToken.None);

        Assert.Equal([MessageStatus.Filtered, MessageStatus.Filtered, MessageStatus.Sent], update!.Destinations.Select(d => d.Status));
        Assert.All(admit!.Destinations, d => Assert.Equal(MessageStatus.Sent, d.Status));
        var test = t.Engine.Test(Router("set-step", [new DestinationSetStep { Action = DestinationSetAction.Remove, Destinations = ["emr"] }]), Samples.Adt());
        Assert.Equal("Removed from the destination set", test.Destinations[0].FilterReason);
    }

    [Fact]
    public void The_validator_keeps_destination_set_steps_in_the_source_transformer_and_checks_their_names()
    {
        var channel = Router("set-invalid", [new DestinationSetStep { Destinations = ["pharmacy"] }]) with
        {
            Destinations = [Samples.Capture("emr") with { Transformer = [new DestinationSetStep { Action = DestinationSetAction.RemoveAll }] }],
        };
        var problems = ChannelValidator.Validate(channel, []);
        Assert.Contains(problems, p => p.Contains("no destination named 'pharmacy'", StringComparison.Ordinal));
        Assert.Contains(problems, p => p.StartsWith("destinations[0].transformer[0]: a destinationSet step only works in the source transformer", StringComparison.Ordinal));

        var json = ChannelJson.Serialize(Router("set-json", [new DestinationSetStep { Action = DestinationSetAction.RemoveAllExcept, Destinations = ["lab"] }]));
        Assert.Contains("\"type\": \"destinationSet\"", json, StringComparison.Ordinal);
        Assert.Contains("\"action\": \"removeAllExcept\"", json, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- reprocess

    [Fact]
    public async Task Reprocessing_to_one_destination_as_a_new_message_leaves_the_others_out()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Router("rp-new"));
        var first = await t.SendAsync("rp-new", Samples.Adt("R-1"));

        var again = await t.Engine.ReprocessAsync(first.MessageId, ["lab"], overwrite: false, CancellationToken.None);

        var detail = (await t.Store.GetAsync(again!.MessageId, CancellationToken.None))!;
        Assert.NotEqual(first.MessageId, again.MessageId);
        Assert.Equal([MessageStatus.Filtered, MessageStatus.Sent, MessageStatus.Filtered], detail.Destinations.Select(d => d.Status));
        Assert.Equal("Not selected for reprocessing", detail.Destinations[0].FilterReason);
        await Assert.ThrowsAsync<ReprocessException>(() => t.Engine.ReprocessAsync(first.MessageId, ["pharmacy"], false, CancellationToken.None));

        // a later plain reprocess of the new message goes everywhere again: the old selection is not inherited
        var third = await t.Engine.ReprocessAsync(again.MessageId, CancellationToken.None);
        Assert.All((await t.Store.GetAsync(third!.MessageId, CancellationToken.None))!.Destinations, d => Assert.Equal(MessageStatus.Sent, d.Status));
    }

    [Fact]
    public async Task Overwriting_reprocesses_in_place_and_keeps_what_unselected_destinations_recorded()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("rp-over", null,
            Samples.Capture("emr"),
            new ScriptDestination { Name = "lab", Code = "if (!globalMap.get('labUp')) throw new Error('lab offline'); return 'lab ok';", Queue = new QueueSettings { Mode = QueueMode.Never } }));
        var first = await t.SendAsync("rp-over", Samples.Adt("O-1"));
        var before = (await t.Store.GetAsync(first.MessageId, CancellationToken.None))!;
        Assert.Equal(MessageStatus.Error, before.Message.Status);

        t.Engine.GlobalMap["labUp"] = true;
        var result = await t.Engine.ReprocessAsync(first.MessageId, ["lab"], overwrite: true, CancellationToken.None);

        Assert.Equal(first.MessageId, result!.MessageId);
        var after = (await t.Store.GetAsync(first.MessageId, CancellationToken.None))!;
        Assert.Equal(MessageStatus.Sent, after.Message.Status);
        Assert.Equal(before.Destinations[0].SentAt, after.Destinations[0].SentAt);
        Assert.Equal("lab ok", after.Destinations[1].Response);
        Assert.Null(after.Destinations[1].Error);
        Assert.False(after.SourceMap.ContainsKey("reprocessedFrom"));
        var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "rp-over" }, CancellationToken.None);
        Assert.Single(page.Items);
    }

    [Fact]
    public async Task A_message_with_a_queued_delivery_can_not_be_overwritten_or_removed()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("rp-queued", null,
            new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = port, Queue = new QueueSettings { RetryIntervalSeconds = 60 } }));
        var queued = await t.SendAsync("rp-queued", Samples.Adt("Q-1"));
        Assert.Equal(MessageStatus.Queued, queued.Status);

        await Assert.ThrowsAsync<ReprocessException>(() => t.Engine.ReprocessAsync(queued.MessageId, null, overwrite: true, CancellationToken.None));
        Assert.Empty(await t.Store.DeleteAsync([queued.MessageId], CancellationToken.None));
        Assert.True(await t.Store.ExistsAsync(queued.MessageId, CancellationToken.None));
    }

    // ---------------------------------------------------------------- remove and search

    [Fact]
    public async Task Removing_deletes_messages_and_their_deliveries()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Router("remove-me"));
        var a = await t.SendAsync("remove-me", Samples.Adt("D-1"));
        var b = await t.SendAsync("remove-me", Samples.Adt("D-2"));

        Assert.Equal([a.MessageId], await t.Store.DeleteAsync([a.MessageId], CancellationToken.None));

        Assert.Null(await t.Store.GetAsync(a.MessageId, CancellationToken.None));
        Assert.NotNull(await t.Store.GetAsync(b.MessageId, CancellationToken.None));
        Assert.Equal(1, (await t.Store.DestinationStatisticsAsync("remove-me", CancellationToken.None))["emr"].Sent);
    }

    [Fact]
    public async Task Search_finds_messages_by_error_delivery_content_type_and_size()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("search-more", null,
            Samples.Capture("emr"),
            new ScriptDestination { Name = "lab", Code = "if (msg.get('PID-3.1') == 'MRN7') throw new Error('lab refused MRN7'); return 'accepted ' + msg.get('MSH-10');", Queue = new QueueSettings { Mode = QueueMode.Never } })
            with { Transformer = [new SetStep { Field = "PV1-3.1", Value = "TRANSFORMEDWARD" }] });
        var ok = await t.SendAsync("search-more", Samples.Adt("F-1", mrn: "MRN1"));
        var failed = await t.SendAsync("search-more", Samples.Adt("F-2", mrn: "MRN7", name: "Longername^Patricia^Alexandra"));

        async Task<long[]> Find(MessageQuery q) => [.. (await t.Store.SearchAsync(q with { ChannelId = "search-more" }, CancellationToken.None)).Items.Select(m => m.Id)];

        Assert.Equal([failed.MessageId], await Find(new MessageQuery { Error = "refused mrn7" }));
        Assert.Equal([failed.MessageId], await Find(new MessageQuery { Destination = "lab", DestinationStatus = MessageStatus.Error }));
        Assert.Equal([ok.MessageId], await Find(new MessageQuery { Destination = "lab", DestinationStatus = MessageStatus.Sent }));
        Assert.Equal(2, (await Find(new MessageQuery { Text = "TRANSFORMEDWARD", ContentType = SearchContent.Transformed })).Length);
        Assert.Empty(await Find(new MessageQuery { Text = "TRANSFORMEDWARD", ContentType = SearchContent.Raw }));
        Assert.Equal([ok.MessageId], await Find(new MessageQuery { Text = "accepted F-1", ContentType = SearchContent.Response }));
        var small = Samples.Adt("F-1", mrn: "MRN1").Length;
        Assert.Equal([ok.MessageId], await Find(new MessageQuery { MaxSize = small }));
        Assert.Equal([failed.MessageId], await Find(new MessageQuery { MinSize = small + 1 }));
    }

    [Fact]
    public async Task The_api_reprocesses_to_chosen_destinations_and_removes_messages_for_administrators_only()
    {
        const string orders = """
            {
              "id": "orders-rm",
              "name": "Orders",
              "dataType": "json",
              "source": { "type": "http", "path": "orders-rm" },
              "destinations": [
                { "type": "script", "name": "keep", "code": "return 'ok';" },
                { "type": "script", "name": "copy", "code": "return 'copied';" }
              ]
            }
            """;
        using var app = new SwitchboardApp(("orders-rm", orders));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        var anonymous = app.CreateClient();
        for (var i = 0; i < 3; i++)
            (await anonymous.PostAsync("/in/orders-rm", new StringContent($$"""{ "order": { "id": "R{{i}}" } }""", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();
        var items = (await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=orders-rm")).GetProperty("items");
        var newest = items[0].GetProperty("id").GetInt64();

        var reprocessed = await (await admin.PostAsync($"/api/messages/{newest}/reprocess?reprocessTo=copy&overwrite=true", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(newest, reprocessed.GetProperty("messageId").GetInt64());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/messages/{newest}/reprocess?reprocessTo=nowhere", null)).StatusCode);

        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.DeleteAsync($"/api/messages/{newest}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/messages/remove?channel=orders-rm", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/messages/remove", null)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.DeleteAsync($"/api/messages/{newest}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/messages/{newest}")).StatusCode);
        var removed = await (await admin.PostAsync("/api/messages/remove?channel=orders-rm", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, removed.GetProperty("removed").GetInt32());
        Assert.Equal(0, (await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=orders-rm")).GetProperty("items").GetArrayLength());

        var audit = await admin.GetFromJsonAsync<JsonElement>("/api/audit?limit=50");
        var actions = audit.GetProperty("items").EnumerateArray().Select(e => e.GetProperty("action").GetString()).ToList();
        Assert.Contains("message.remove", actions);
        Assert.Contains("message.bulk-remove", actions);
        var reprocess = audit.GetProperty("items").EnumerateArray().First(e => e.GetProperty("action").GetString() == "message.reprocess");
        Assert.Equal("reprocessTo=copy&overwrite=true", reprocess.GetProperty("detail").GetString());
    }
}
