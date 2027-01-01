using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

/// <summary>Runs the real host in memory: configuration folder, authentication, roles, API and HTTP sources.</summary>
public sealed class SwitchboardApp : WebApplicationFactory<Program>
{
    public const string AdminPassword = "correct horse battery";
    public const string ViewerPassword = "viewer password 1";
    public const string OperatorKey = "operator-key-0123456789abcdef";

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "switchboard-server-" + Guid.NewGuid().ToString("N")[..8]);

    public string ChannelsDirectory => Path.Combine(Root, "config", "channels");

    public string DataDirectory => Path.Combine(Root, "data");

    /// <summary>False leaves Switchboard:Users empty, so the server creates its first admin in users.json.</summary>
    public bool ConfigurationUsers { get; init; } = true;

    /// <summary>More settings (Switchboard:Oidc:..., Switchboard:Encryption:Key, ...), applied after the defaults.</summary>
    public Dictionary<string, string?> Settings { get; } = [];

    /// <summary>Changes to the services after the host has registered its own, such as a static OIDC configuration.</summary>
    public Action<IServiceCollection>? TestServices { get; init; }

    public SwitchboardApp(params (string Id, string Json)[] channels)
    {
        System.IO.Directory.CreateDirectory(ChannelsDirectory);
        foreach (var (id, json) in channels) File.WriteAllText(Path.Combine(ChannelsDirectory, id + ".json"), json);
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // UseSetting, not ConfigureAppConfiguration: Program reads these before the host is built
        builder.UseEnvironment("Testing");
        builder.UseSetting("Switchboard:ConfigDirectory", Path.Combine(Root, "config"));
        builder.UseSetting("Switchboard:DataDirectory", DataDirectory);
        if (ConfigurationUsers)
        {
            builder.UseSetting("Switchboard:Users:0:Username", "admin");
            builder.UseSetting("Switchboard:Users:0:PasswordHash", Passwords.Hash(AdminPassword));
            builder.UseSetting("Switchboard:Users:0:Role", "admin");
            builder.UseSetting("Switchboard:Users:1:Username", "viewer");
            builder.UseSetting("Switchboard:Users:1:PasswordHash", Passwords.Hash(ViewerPassword));
            builder.UseSetting("Switchboard:Users:1:Role", "viewer");
        }
        builder.UseSetting("Switchboard:ApiKeys:0:Name", "ci");
        builder.UseSetting("Switchboard:ApiKeys:0:Key", OperatorKey);
        builder.UseSetting("Switchboard:ApiKeys:0:Role", "operator");
        foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        if (TestServices is not null) builder.ConfigureTestServices(TestServices);
    }

    public async Task<HttpClient> LoginAsync(string user = "admin", string password = AdminPassword)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        var res = await client.PostAsJsonAsync("/api/auth/login", new { username = user, password });
        res.EnsureSuccessStatusCode();
        return client;
    }

    public async Task<JsonElement> WaitForAsync(HttpClient client, string url, Func<JsonElement, bool> until)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (true)
        {
            var json = await client.GetFromJsonAsync<JsonElement>(url);
            if (until(json)) return json;
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"{url}: {json}");
            await Task.Delay(100);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try { System.IO.Directory.Delete(Root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public sealed class ServerTests
{
    private const string Echo = """
        {
          "id": "orders-in",
          "name": "Orders in",
          "dataType": "json",
          "source": { "type": "http", "path": "orders", "respondFrom": "reply", "responseContentType": "application/json" },
          "filter": { "rules": [{ "field": "order.status", "op": "notEquals", "value": "test" }] },
          "transformer": [{ "type": "toMap", "key": "orderId", "field": "order.id" }],
          "destinations": [
            { "type": "script", "name": "reply", "code": "return JSON.stringify({ accepted: $('orderId') });" }
          ]
        }
        """;

    private static int Count(JsonElement dashboard, string id) =>
        dashboard.GetProperty("channels").EnumerateArray().Count(c => c.GetProperty("channel").GetProperty("id").GetString() == id);

    [Fact]
    public async Task Api_requires_authentication_but_health_metrics_and_console_do_not()
    {
        using var app = new SwitchboardApp();
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/dashboard")).StatusCode);
        // Prometheus scrapers do not log in; metrics carry channel ids and counts, no message content
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/metrics")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        var index = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        Assert.Equal("nosniff", index.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("frame-ancestors 'none'", index.Headers.GetValues("Content-Security-Policy").Single());

        var wrong = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "nope" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
    }

    [Fact]
    public async Task Login_shows_deployed_channels_and_the_ready_probe_turns_green()
    {
        using var app = new SwitchboardApp(("orders-in", Echo));
        var client = await app.LoginAsync();

        var me = await client.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("admin", me.GetProperty("role").GetString());
        var dashboard = await app.WaitForAsync(client, "/api/dashboard", d => Count(d, "orders-in") == 1);
        Assert.Equal("started", dashboard.GetProperty("channels")[0].GetProperty("channel").GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task Http_source_runs_the_channel_and_answers_from_a_destination()
    {
        using var app = new SwitchboardApp(("orders-in", Echo));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 1);
        var anonymous = app.CreateClient();

        var res = await anonymous.PostAsync("/in/orders", new StringContent("""{"order":{"id":"A-17","status":"new"}}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("""{"accepted":"A-17"}""", await res.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.PostAsync("/in/nothing-here", new StringContent("{}"))).StatusCode);

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=orders-in");
        var message = page.GetProperty("items")[0];
        Assert.Equal("sent", message.GetProperty("status").GetString());
        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{message.GetProperty("id").GetInt64()}");
        Assert.Equal("A-17", detail.GetProperty("channelMap").GetProperty("orderId").GetString());
        Assert.Equal("http", detail.GetProperty("sourceMap").GetProperty("connector").GetString());

        var search = await admin.GetFromJsonAsync<JsonElement>("/api/messages?q=A-17");
        Assert.Single(search.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Viewers_read_operators_operate_only_admins_change_configuration()
    {
        using var app = new SwitchboardApp(("orders-in", Echo));
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        await app.WaitForAsync(viewer, "/api/dashboard", d => Count(d, "orders-in") == 1);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/channels/orders-in/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsync("/api/channels/orders-in", new StringContent(Echo, Encoding.UTF8, "application/json"))).StatusCode);

        var key = app.CreateClient();
        key.DefaultRequestHeaders.Add("X-Api-Key", SwitchboardApp.OperatorKey);
        var sent = await key.PostAsJsonAsync("/api/channels/orders-in/messages", new { message = """{"order":{"id":"K-1","status":"new"}}""" });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        var result = await sent.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("sent", result.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await key.DeleteAsync("/api/channels/orders-in")).StatusCode);

        var badKey = app.CreateClient();
        badKey.DefaultRequestHeaders.Add("X-Api-Key", "not-a-real-key-at-all-0000");
        Assert.Equal(HttpStatusCode.Unauthorized, (await badKey.GetAsync("/api/dashboard")).StatusCode);
    }

    [Fact]
    public async Task Saving_a_channel_validates_writes_the_file_and_deploys_it()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();

        var invalid = await admin.PostAsync("/api/channels/validate", new StringContent(Echo.Replace("return JSON", "return JSON("), Encoding.UTF8, "application/json"));
        var verdict = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(verdict.GetProperty("valid").GetBoolean());
        Assert.Contains("destinations[0].code: Line 1", verdict.GetProperty("errors")[0].GetString());

        var mismatch = await admin.PutAsync("/api/channels/other-id", new StringContent(Echo, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);

        var saved = await admin.PutAsync("/api/channels/orders-in", new StringContent(Echo, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.True(File.Exists(Path.Combine(app.ChannelsDirectory, "orders-in.json")));
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 1);

        var deleted = await admin.DeleteAsync("/api/channels/orders-in");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 0);
    }

    [Fact]
    public async Task Files_dropped_into_the_config_folder_are_deployed_and_bad_ones_reported()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 0);

        File.WriteAllText(Path.Combine(app.ChannelsDirectory, "orders-in.json"), Echo);
        File.WriteAllText(Path.Combine(app.ChannelsDirectory, "half-written.json"), "{ \"id\": ");

        var dashboard = await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 1 && d.GetProperty("problems").GetArrayLength() == 1);
        Assert.Equal("half-written.json", dashboard.GetProperty("problems")[0].GetProperty("file").GetString());
    }

    [Fact]
    public async Task A_broken_edit_keeps_the_running_channel_on_its_last_good_definition()
    {
        using var app = new SwitchboardApp(("orders-in", Echo));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 1);

        File.WriteAllText(Path.Combine(app.ChannelsDirectory, "orders-in.json"), Echo[..40]);
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("problems").GetArrayLength() == 1);

        var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/dashboard");
        Assert.Equal(1, Count(dashboard, "orders-in"));
        var res = await app.CreateClient().PostAsync("/in/orders", new StringContent("""{"order":{"id":"B-1","status":"new"}}"""));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        File.Delete(Path.Combine(app.ChannelsDirectory, "orders-in.json"));
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 0 && d.GetProperty("problems").GetArrayLength() == 0);
    }

    [Fact]
    public async Task Test_bench_runs_an_unsaved_definition_without_storing_anything()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();

        var channel = JsonDocument.Parse(Echo).RootElement;
        var res = await admin.PostAsJsonAsync("/api/channels/test", new { channel, message = """{"order":{"id":"T-9","status":"test"}}""" });
        var result = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(result.GetProperty("source").GetProperty("accepted").GetBoolean());
        Assert.Contains("order.status", result.GetProperty("source").GetProperty("filterReason").GetString());

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/messages");
        Assert.Empty(page.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Metrics_expose_per_channel_counters_in_prometheus_format()
    {
        using var app = new SwitchboardApp(("orders-in", Echo));
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "orders-in") == 1);
        await app.CreateClient().PostAsync("/in/orders", new StringContent("""{"order":{"id":"M-1","status":"new"}}"""));

        var text = await app.CreateClient().GetStringAsync("/metrics");
        Assert.Contains("# TYPE switchboard_messages_total counter", text);
        Assert.Contains("switchboard_messages_total{channel=\"orders-in\",status=\"sent\"} 1", text);
        Assert.Contains("switchboard_channel_up{channel=\"orders-in\"} 1", text);
    }
}
