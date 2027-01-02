using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Switchboard.Server.Audit;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Tests;

public sealed class StatisticsResetTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task SendAsync(TestEngine t, string channel, int count, string prefix)
    {
        for (var i = 0; i < count; i++) await t.SendAsync(channel, Samples.Adt(controlId: $"{prefix}{i}"));
    }

    [Fact]
    public async Task A_channel_reset_starts_current_counts_afresh_and_keeps_lifetime_totals_and_messages()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("adt", null, Samples.Capture("emr"), Samples.Capture("archive")));
        await SendAsync(t, "adt", 3, "A");
        await t.SendAsync("adt", "not hl7");

        var before = (await t.Store.StatisticsAsync(Ct))["adt"];
        Assert.Equal((4, 3, 1), (before.Received, before.Sent, before.Errored));
        Assert.Null(before.ResetAt);
        Assert.Equal(before.Received, before.Lifetime.Received);

        var at = DateTimeOffset.UtcNow;
        await t.Store.ResetStatisticsAsync("adt", null, at, Ct);
        var reset = (await t.Store.StatisticsAsync(Ct))["adt"];
        Assert.Equal((0, 0, 0, 0), (reset.Received, reset.Sent, reset.Filtered, reset.Errored));
        Assert.Equal(new StatisticsTotals(4, 0, 3, 1), reset.Lifetime);
        Assert.Equal(at.ToUnixTimeMilliseconds(), reset.ResetAt!.Value.ToUnixTimeMilliseconds());
        Assert.NotNull(reset.LastMessageAt);
        Assert.Equal(4, (await t.Store.SearchAsync(new MessageQuery { ChannelId = "adt" }, Ct)).Items.Count);

        var dests = await t.Store.DestinationStatisticsAsync("adt", Ct);
        Assert.Equal(0, dests["emr"].Sent);
        Assert.Equal(3, dests["emr"].Lifetime.Sent);
        Assert.NotNull(dests["emr"].ResetAt);

        await SendAsync(t, "adt", 2, "B");
        var after = (await t.Store.StatisticsAsync(Ct))["adt"];
        Assert.Equal((2, 2), (after.Received, after.Sent));
        Assert.Equal(6, after.Lifetime.Received);
        Assert.Equal(2, (await t.Store.DestinationStatisticsAsync("adt", Ct))["archive"].Sent);
    }

    [Fact]
    public async Task A_destination_reset_touches_only_that_destination_until_the_channel_is_reset()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("lab", null, Samples.Capture("emr"), Samples.Capture("archive")));
        await SendAsync(t, "lab", 2, "L");

        await t.Store.ResetStatisticsAsync("lab", "emr", DateTimeOffset.UtcNow, Ct);
        var dests = await t.Store.DestinationStatisticsAsync("lab", Ct);
        Assert.Equal(0, dests["emr"].Sent);
        Assert.NotNull(dests["emr"].ResetAt);
        Assert.Equal(2, dests["archive"].Sent);
        Assert.Null(dests["archive"].ResetAt);
        var channel = (await t.Store.StatisticsAsync(Ct))["lab"];
        Assert.Equal(2, channel.Received);
        Assert.Null(channel.ResetAt);

        await SendAsync(t, "lab", 1, "M");
        Assert.Equal(1, (await t.Store.DestinationStatisticsAsync("lab", Ct))["emr"].Sent);

        // the channel's later reset covers its destinations, and the older destination baseline goes
        var later = DateTimeOffset.UtcNow.AddSeconds(1);
        await t.Store.ResetStatisticsAsync("lab", null, later, Ct);
        dests = await t.Store.DestinationStatisticsAsync("lab", Ct);
        Assert.All(dests.Values, d => Assert.Equal(0, d.Sent));
        Assert.All(dests.Values, d => Assert.Equal(later.ToUnixTimeMilliseconds(), d.ResetAt!.Value.ToUnixTimeMilliseconds()));
        Assert.Equal(3, dests["emr"].Lifetime.Sent);
    }

    [Fact]
    public async Task Resetting_every_channel_covers_all_of_them_and_survives_a_restart()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("one", null, Samples.Capture()));
        await t.DeployAsync(Samples.Channel("two", null, Samples.Capture()));
        await SendAsync(t, "one", 2, "O");
        await SendAsync(t, "two", 3, "T");
        await t.Store.ResetStatisticsAsync("one", "capture", DateTimeOffset.UtcNow, Ct);

        await t.Store.ResetStatisticsAsync(null, null, DateTimeOffset.UtcNow, Ct);
        await SendAsync(t, "two", 1, "U");

        // a second store on the same file is what the engine sees after a restart
        using var reopened = new SqliteMessageStore(Path.Combine(t.Directory, "messages.db"));
        await reopened.InitializeAsync(Ct);
        var stats = await reopened.StatisticsAsync(Ct);
        Assert.Equal((0, 2), (stats["one"].Received, stats["one"].Lifetime.Received));
        Assert.Equal((1, 4), (stats["two"].Received, stats["two"].Lifetime.Received));
        Assert.NotNull(stats["one"].ResetAt);
        var one = (await reopened.DestinationStatisticsAsync("one", Ct))["capture"];
        Assert.Equal((0, 2), (one.Sent, one.Lifetime.Sent));
    }

    [Fact]
    public async Task A_channel_reset_before_it_stored_anything_still_reports_when_counting_started()
    {
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("quiet", null, Samples.Capture()));
        Assert.False((await t.Store.StatisticsAsync(Ct)).ContainsKey("quiet"));

        await t.Store.ResetStatisticsAsync("quiet", null, DateTimeOffset.UtcNow, Ct);
        var quiet = (await t.Store.StatisticsAsync(Ct))["quiet"];
        Assert.Equal((0, 0L), (quiet.Received, quiet.Lifetime.Received));
        Assert.NotNull(quiet.ResetAt);
        Assert.Null(quiet.LastMessageAt);

        await SendAsync(t, "quiet", 1, "Q");
        Assert.Equal(1, (await t.Store.StatisticsAsync(Ct))["quiet"].Received);
    }

    private const string Orders = """
        {
          "id": "ward-orders",
          "name": "Ward orders",
          "dataType": "json",
          "source": { "type": "http", "path": "ward-orders" },
          "destinations": [{ "type": "script", "name": "accept", "code": "return 'ok';" }]
        }
        """;

    private static JsonElement Entry(JsonElement dashboard, string id) =>
        dashboard.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("channel").GetProperty("id").GetString() == id);

    [Fact]
    public async Task The_api_resets_for_operators_records_the_reset_and_leaves_prometheus_counters_alone()
    {
        using var app = new SwitchboardApp(("ward-orders", Orders));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        for (var i = 0; i < 2; i++)
            (await app.CreateClient().PostAsync("/in/ward-orders", new StringContent($$"""{"patient":"MRN30010{{i}}"}"""))).EnsureSuccessStatusCode();

        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/channels/ward-orders/statistics/reset", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/statistics/reset", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/channels/no-such-channel/statistics/reset", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/channels/ward-orders/statistics/reset?destination=nowhere", null)).StatusCode);

        var automation = app.CreateClient();
        automation.DefaultRequestHeaders.Add("X-Api-Key", SwitchboardApp.OperatorKey);
        Assert.Equal(HttpStatusCode.OK, (await automation.PostAsync("/api/channels/ward-orders/statistics/reset?destination=accept", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await automation.PostAsync("/api/channels/ward-orders/statistics/reset", null)).StatusCode);

        var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/dashboard");
        var stats = Entry(dashboard, "ward-orders").GetProperty("stats");
        Assert.Equal(0, stats.GetProperty("received").GetInt64());
        Assert.Equal(2, stats.GetProperty("lifetime").GetProperty("received").GetInt64());
        Assert.Equal(JsonValueKind.String, stats.GetProperty("resetAt").ValueKind);
        Assert.Equal(0, dashboard.GetProperty("totals").GetProperty("sent").GetInt64());
        Assert.Equal(2, dashboard.GetProperty("totals").GetProperty("lifetime").GetProperty("sent").GetInt64());
        var destination = Entry(dashboard, "ward-orders").GetProperty("channel").GetProperty("destinations")[0].GetProperty("stats");
        Assert.Equal(2, destination.GetProperty("lifetime").GetProperty("sent").GetInt64());

        // counters must never go down, or rate() in Prometheus reads the reset as a restart
        var metrics = await app.CreateClient().GetStringAsync("/metrics");
        Assert.Contains("switchboard_messages_total{channel=\"ward-orders\",status=\"sent\"} 2", metrics);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/statistics/reset", null)).StatusCode);
        var audit = (await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=channel")).GetProperty("items").EnumerateArray().ToList();
        var resets = audit.Where(e => e.GetProperty("action").GetString() == AuditActions.StatisticsReset).ToList();
        Assert.Equal(2, resets.Count);
        Assert.Contains(resets, e => e.TryGetProperty("detail", out var d) && d.GetString() == "destination=accept");
        Assert.All(resets, e => Assert.Equal("ward-orders", e.GetProperty("target").GetString()));
        Assert.Single(audit, e => e.GetProperty("action").GetString() == AuditActions.StatisticsResetAll);

        var events = await admin.GetFromJsonAsync<JsonElement>("/api/events?channel=ward-orders");
        Assert.Contains("reset the statistics", events.ToString());
    }
}
