using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Switchboard.Tests;

public sealed class OperationsTests
{
    private const string Orders = """
        {
          "id": "orders-in",
          "name": "Orders in",
          "dataType": "json",
          "source": { "type": "http", "path": "orders" },
          "metadata": [ { "name": "ward", "field": "order.ward" } ],
          "destinations": [ { "type": "script", "name": "keep", "code": "if ($('fail')) throw new Error('rejected'); return 'ok';" } ]
        }
        """;

    private static async Task PostOrderAsync(HttpClient client, string id, string ward) =>
        (await client.PostAsync("/in/orders", new StringContent($$"""{ "order": { "id": "{{id}}", "ward": "{{ward}}" } }""", Encoding.UTF8, "application/json"))).EnsureSuccessStatusCode();

    private static async Task<SwitchboardApp> StartAsync()
    {
        var app = new SwitchboardApp(("orders-in", Orders));
        var client = await app.LoginAsync();
        await app.WaitForAsync(client, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        return app;
    }

    [Fact]
    public async Task Metadata_filters_export_and_bulk_reprocess_act_on_the_same_messages()
    {
        using var app = await StartAsync();
        var client = await app.LoginAsync();
        var anonymous = app.CreateClient();
        await PostOrderAsync(anonymous, "A1", "ICU");
        await PostOrderAsync(anonymous, "A2", "WARD-3");
        await PostOrderAsync(anonymous, "A3", "ICU");

        var icu = await client.GetFromJsonAsync<JsonElement>("/api/messages?meta.ward=ICU");
        // a name that cannot be a column is ignored, not passed into the JSON path
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/messages?meta.wa%22rd=ICU")).StatusCode);
        Assert.Equal(2, icu.GetProperty("items").GetArrayLength());
        Assert.Equal("ICU", icu.GetProperty("items")[0].GetProperty("metadata").GetProperty("ward").GetString());

        var ndjson = await client.GetStringAsync("/api/messages/export?format=ndjson&meta.ward=ICU");
        var lines = ndjson.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.All(lines, l => Assert.Equal("ICU", JsonDocument.Parse(l).RootElement.GetProperty("message").GetProperty("metadata").GetProperty("ward").GetString()));

        // refuses an unfiltered bulk reprocess, runs a filtered one
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/messages/reprocess", null)).StatusCode);
        var bulk = await (await client.PostAsync("/api/messages/reprocess?meta.ward=ICU", null)).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, bulk.GetProperty("reprocessed").GetInt32());
        Assert.Equal(4, (await client.GetFromJsonAsync<JsonElement>("/api/messages?meta.ward=ICU")).GetProperty("items").GetArrayLength());

        var throughput = await client.GetFromJsonAsync<JsonElement>("/api/throughput?hours=1");
        Assert.Equal(300, throughput.GetProperty("bucketSeconds").GetInt32());
        Assert.Equal(5, throughput.GetProperty("buckets").EnumerateArray().Sum(b => b.GetProperty("received").GetInt64()));
        var perChannel = await client.GetFromJsonAsync<JsonElement>("/api/throughput?hours=1&byChannel=true");
        Assert.True(perChannel.GetProperty("series").TryGetProperty("orders-in", out _));
    }

    [Fact]
    public async Task Viewers_can_not_reprocess_in_bulk_or_export_the_configuration()
    {
        using var app = await StartAsync();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/messages/reprocess?channel=orders-in", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/config/export")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/channels/orders-in/clone", new { id = "x" })).StatusCode);
    }

    [Fact]
    public async Task A_clone_starts_disabled_and_a_bundle_round_trips()
    {
        using var app = await StartAsync();
        var client = await app.LoginAsync();

        var clone = await client.PostAsJsonAsync("/api/channels/orders-in/clone", new { id = "orders-test" });
        Assert.Equal(HttpStatusCode.OK, clone.StatusCode);
        var copy = await app.WaitForAsync(client, "/api/channels/orders-test", c => c.GetProperty("status").ValueKind == JsonValueKind.Object);
        Assert.Equal("Orders in (copy)", copy.GetProperty("definition").GetProperty("name").GetString());
        Assert.False(copy.GetProperty("definition").GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/channels/orders-in/clone", new { id = "orders-test" })).StatusCode);

        var bundle = await client.GetStringAsync("/api/config/export");
        Assert.Contains("\"format\": \"switchboard-config\"", bundle);

        // the same bundle again: every channel exists
        var again = await client.PostAsync("/api/config/import", new StringContent(bundle, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Contains("orders-in, orders-test", await again.Content.ReadAsStringAsync());

        // a renamed channel from the bundle imports on its own
        var single = JsonDocument.Parse(bundle).RootElement.GetProperty("channels")[1].GetRawText().Replace("\"orders-test\"", "\"orders-new\"", StringComparison.Ordinal);
        var imported = await client.PostAsync("/api/config/import", new StringContent(single, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.True(File.Exists(Path.Combine(app.ChannelsDirectory, "orders-new.json")));

        // an invalid channel in a bundle writes nothing
        var broken = bundle.Replace("\"orders-test\"", "\"Bad Id\"", StringComparison.Ordinal);
        var rejected = await client.PostAsync("/api/config/import?overwrite=true", new StringContent(broken, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.False(File.Exists(Path.Combine(app.ChannelsDirectory, "Bad Id.json")));
    }

    [Fact]
    public async Task Alert_rules_are_validated_saved_and_tested_through_the_api()
    {
        using var app = await StartAsync();
        var client = await app.LoginAsync();

        var invalid = await client.PutAsJsonAsync("/api/alerts", new { text = """{ "alerts": [ { "id": "x", "condition": "error", "actions": [ { "type": "email", "to": "a@b.test" } ] } ] }""" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Contains("Switchboard:Smtp:Host", await invalid.Content.ReadAsStringAsync());

        var rules = """{ "alerts": [ { "id": "to-channel", "condition": "error", "channels": ["orders-in"], "actions": [ { "type": "channel", "channel": "orders-in" } ] } ] }""";
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync("/api/alerts", new { text = rules })).StatusCode);
        var state = await client.GetFromJsonAsync<JsonElement>("/api/alerts");
        Assert.Equal("to-channel", state.GetProperty("rules")[0].GetProperty("id").GetString());
        Assert.False(state.GetProperty("smtpConfigured").GetBoolean());

        // orders-in has an HTTP source, not a channel source: the delivery fails and says why
        var test = await (await client.PostAsync("/api/alerts/to-channel/test", null)).Content.ReadFromJsonAsync<JsonElement>();
        var delivery = test.GetProperty("deliveries")[0];
        Assert.False(delivery.GetProperty("ok").GetBoolean());
        Assert.Contains("does not have a channel source", delivery.GetProperty("error").GetString());
        Assert.Equal(1, (await client.GetFromJsonAsync<JsonElement>("/api/alerts")).GetProperty("history").GetArrayLength());
    }
}
