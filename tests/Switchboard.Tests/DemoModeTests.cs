using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Switchboard.Channels;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;
using Switchboard.Storage.Sqlite;

namespace Switchboard.Tests;

public sealed class SecretRedactorTests
{
    [Theory]
    [InlineData("password", true)]
    [InlineData("privateKeyPassphrase", true)]
    [InlineData("Authorization", true)]
    [InlineData("X-Api-Key", true)]
    [InlineData("api_key", true)]
    [InlineData("X-Auth-Token", true)]
    [InlineData("clientSecret", true)]
    [InlineData("privateKeyPath", false)]
    [InlineData("key", false)]
    [InlineData("username", false)]
    [InlineData("maxTokens", false)]
    public void Recognises_secret_names(string name, bool secret) => Assert.Equal(secret, SecretRedactor.IsSecretName(name));

    [Fact]
    public void Masks_passwords_in_urls_and_secret_query_parameters()
    {
        Assert.Equal("https://svc:[redacted]@emr.north.example/api?ward=ICU&token=[redacted]",
            SecretRedactor.RedactUrl("https://svc:s3cret@emr.north.example/api?ward=ICU&token=abc123"));
        Assert.Equal("http://emr.north.example/fhir/Patient?identifier=${PID-3.1}",
            SecretRedactor.RedactUrl("http://emr.north.example/fhir/Patient?identifier=${PID-3.1}"));
        Assert.Equal("https://emr.north.example/?api_key=${env:EMR_KEY}", SecretRedactor.RedactUrl("https://emr.north.example/?api_key=${env:EMR_KEY}"));
    }

    [Theory]
    [InlineData("Server=db;Database=lab;User Id=sb;Password=hunter2;", "Server=db;Database=lab;User Id=sb;Password=[redacted];")]
    [InlineData("Host=db;Pwd='a;b''c';Database=lab", "Host=db;Pwd=[redacted];Database=lab")]
    [InlineData("Host=db;Password=${env:LAB_DB_PASSWORD}", "Host=db;Password=${env:LAB_DB_PASSWORD}")]
    [InlineData("Data Source=out/lab-results.db", "Data Source=out/lab-results.db")]
    [InlineData("postgres://sb:hunter2@db/lab", "postgres://sb:[redacted]@db/lab")]
    public void Masks_connection_string_passwords(string input, string expected) => Assert.Equal(expected, SecretRedactor.RedactConnectionString(input));

    [Fact]
    public void Redacts_a_channel_definition_without_touching_the_original()
    {
        var node = JsonNode.Parse("""
            {
              "id": "results-out",
              "transformer": [{ "type": "toMap", "key": "mrn", "field": "PID-3.1" }],
              "destinations": [
                { "type": "http", "name": "emr", "url": "https://svc:pw@emr.north.example/in",
                  "headers": { "Authorization": "Basic c3ZjOnB3", "X-Trace": "on", "X-Api-Key": "Bearer ${env:EMR_TOKEN}" } },
                { "type": "database", "name": "db", "connectionString": "Server=db;Password=pw2" },
                { "type": "smtp", "name": "mail", "password": "pw3", "username": "alerts" },
                { "type": "sftp", "name": "drop", "connection": { "host": "sftp.north.example", "password": "${env:SFTP_PASSWORD}", "privateKeyPassphrase": 1234 } }
              ]
            }
            """)!;
        var before = node.ToJsonString();

        var redacted = SecretRedactor.Redact(node)!.ToJsonString();

        Assert.Equal(before, node.ToJsonString());
        foreach (var secret in new[] { ":pw@", "c3ZjOnB3", "pw2", "pw3" }) Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("\"X-Trace\":\"on\"", redacted, StringComparison.Ordinal);
        Assert.Contains("\"key\":\"mrn\"", redacted, StringComparison.Ordinal);
        Assert.Contains("\"username\":\"alerts\"", redacted, StringComparison.Ordinal);
        // an environment reference says where the secret lives, not what it is
        Assert.Contains("${env:SFTP_PASSWORD}", redacted, StringComparison.Ordinal);
        Assert.Contains("Bearer ${env:EMR_TOKEN}", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("1234", redacted, StringComparison.Ordinal);
    }

    [Theory]
    // an unencoded @ in the password must not leave its tail visible
    [InlineData("https://svc:p@ss@emr.north.example/in", "https://svc:[redacted]@emr.north.example/in")]
    [InlineData("https://svc:${env:EMR_PASSWORD}@emr.north.example/in", "https://svc:${env:EMR_PASSWORD}@emr.north.example/in")]
    [InlineData("mllp://emr.north.example:2575", "mllp://emr.north.example:2575")]
    public void Masks_the_whole_password_of_a_url(string input, string expected) => Assert.Equal(expected, SecretRedactor.RedactUrl(input));

    [Fact]
    public void Masks_everything_below_a_secret_name()
    {
        var redacted = SecretRedactor.Redact(JsonNode.Parse("""
            { "credentials": { "user": "svc", "pass": "hunter2", "pins": [1234] }, "apiKey": ["k-1", "${env:K2}"] }
            """))!.ToJsonString();

        foreach (var secret in new[] { "svc", "hunter2", "1234", "k-1" }) Assert.DoesNotContain(secret, redacted, StringComparison.Ordinal);
        Assert.Contains("${env:K2}", redacted, StringComparison.Ordinal);
    }

    [Theory]
    // the token that authorizes a post is often the path itself
    [InlineData("https://hooks.north.example/services/T01/B02/xyzzy", "https://hooks.north.example/[redacted]")]
    [InlineData("https://pager.north.example:8443/notify?routing=abc", "https://pager.north.example:8443/[redacted]")]
    [InlineData("https://pager.north.example/", "https://pager.north.example/")]
    [InlineData("${env:PAGER_WEBHOOK}", "${env:PAGER_WEBHOOK}")]
    public void Masks_the_path_of_webhook_urls(string url, string expected)
    {
        var rule = new JsonObject { ["actions"] = new JsonArray(new JsonObject { ["type"] = "webhook", ["url"] = url }, new JsonObject { ["type"] = "channel", ["url"] = url }) };

        var actions = SecretRedactor.Redact(rule)!["actions"]!.AsArray();

        Assert.Equal(expected, actions[0]!["url"]!.GetValue<string>());
        // only webhook actions get the stricter treatment
        Assert.Equal(url, actions[1]!["url"]!.GetValue<string>());
    }

    [Fact]
    public void Text_that_is_not_json_is_masked_whole() => Assert.Equal(SecretRedactor.Mask, SecretRedactor.RedactJson("{ password: hunter2"));
}

public sealed class DemoModeTests
{
    private const string Banner = "Public demo with synthetic data. Changes are disabled.";

    private static readonly string Secrets = $$"""
        {
          "id": "lab-out",
          "name": "Lab results out",
          "enabled": false,
          "source": { "type": "mllp", "port": {{TestEngine.FreePort()}} },
          "destinations": [
            { "type": "http", "name": "emr", "url": "https://svc:url-secret@emr.north.example/results",
              "headers": { "Authorization": "Bearer header-secret" } },
            { "type": "database", "name": "archive", "driver": "sqlite", "connectionString": "Data Source=lab.db;Password=db-secret",
              "statement": "INSERT INTO results (raw) VALUES (@raw)", "parameters": { "raw": "${message}" } },
            { "type": "smtp", "name": "mail", "host": "mail.north.example", "username": "lab", "password": "${env:SMTP_PASSWORD}",
              "from": "lab@north.example", "to": "ward@north.example" }
          ]
        }
        """;

    private const string Inbox = """
        {
          "id": "inbox",
          "name": "Inbox",
          "dataType": "raw",
          "source": { "type": "channel" },
          "destinations": [{ "type": "script", "name": "keep", "code": "return 'ok';" }]
        }
        """;

    private const string Alerts = """
        {
          "alerts": [
            { "id": "paging", "condition": "error", "actions": [
              { "type": "webhook", "url": "https://pager.north.example/hook/path-secret", "headers": { "Authorization": "Bearer pager-secret" } } ] }
          ]
        }
        """;

    private static WebApplicationFactory<Program> Demo(SwitchboardApp app, params (string Key, string Value)[] settings) =>
        app.WithWebHostBuilder(b =>
        {
            b.UseSetting("Switchboard:Demo:Enabled", "true");
            foreach (var (key, value) in settings) b.UseSetting("Switchboard:Demo:" + key, value);
        });

    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> factory, string user, string password)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user, password })).EnsureSuccessStatusCode();
        return client;
    }

    private static async Task SendAsync(WebApplicationFactory<Program> factory, int count)
    {
        var automation = factory.CreateClient();
        automation.DefaultRequestHeaders.Add(ApiKeyHandler.Header, SwitchboardApp.OperatorKey);
        var deadline = DateTime.UtcNow.AddSeconds(10);
        for (var i = 0; i < count; i++)
        {
            while (true)
            {
                var res = await automation.PostAsJsonAsync("/api/channels/inbox/messages", new { message = $"synthetic message {i}" });
                if (res.IsSuccessStatusCode) break;
                // the channel is still deploying right after start-up
                if (DateTime.UtcNow > deadline) throw new TimeoutException(await res.Content.ReadAsStringAsync());
                await Task.Delay(100);
            }
        }
    }

    [Fact]
    public async Task Visitor_is_signed_in_as_a_read_only_viewer_and_can_read_the_console()
    {
        using var app = new SwitchboardApp(("inbox", Inbox));
        using var demo = Demo(app);
        await SendAsync(demo, 1);
        var visitor = demo.CreateClient();

        var me = await visitor.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("demo", me.GetProperty("username").GetString());
        Assert.Equal("viewer", me.GetProperty("role").GetString());
        Assert.Equal(Banner, me.GetProperty("demo").GetProperty("banner").GetString());

        foreach (var url in new[] { "/api/dashboard", "/api/messages", "/api/channels/inbox", "/api/events", "/api/alerts", "/api/throughput", "/api/templates", "/api/lookups" })
            Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync(url)).StatusCode);
        var page = await visitor.GetFromJsonAsync<JsonElement>("/api/messages?channel=inbox");
        var id = page.GetProperty("items")[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync($"/api/messages/{id}")).StatusCode);

        // the whole configuration, templates and lookups included, is for administrators only
        Assert.Equal(HttpStatusCode.Forbidden, (await visitor.GetAsync("/api/config/export")).StatusCode);
    }

    [Fact]
    public async Task Without_demo_mode_nobody_is_signed_in_automatically()
    {
        using var app = new SwitchboardApp();
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/api/auth/me")).StatusCode);
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        var me = await viewer.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.False(me.TryGetProperty("demo", out _));
    }

    // Routes that accept a write verb but change nothing on the server.
    private static readonly string[] HarmlessWrites = ["/api/auth/login", "/api/auth/logout", "/api/channels/validate"];

    // Routes any signed-in user may call for their own account; they refuse the demo visitor themselves.
    private static readonly string[] SelfService = ["/api/auth/password"];

    [Fact]
    public async Task Every_mutating_endpoint_requires_an_operator_or_administrator()
    {
        using var app = new SwitchboardApp(("inbox", Inbox));
        using var demo = Demo(app);
        var visitor = demo.CreateClient();
        await visitor.GetAsync("/api/auth/me"); // builds the host

        var writes = demo.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Select(e => (Endpoint: e, Methods: e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? []))
            .Where(e => e.Methods.Any(m => m is not ("GET" or "HEAD")))
            .Select(e => (e.Endpoint, Route: "/" + e.Endpoint.RoutePattern.RawText!.TrimStart('/'), e.Methods))
            .Where(e => !HarmlessWrites.Contains(e.Route) && !e.Route.StartsWith("/in/", StringComparison.Ordinal))
            .ToList();
        Assert.True(writes.Count >= 15, $"Only {writes.Count} mutating endpoints found; the enumeration is probably broken.");

        foreach (var (endpoint, route, methods) in writes)
        {
            var policies = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Select(a => a.Policy).ToList();
            Assert.True(SelfService.Contains(route) || policies.Contains(Roles.CanOperate) || policies.Contains(Roles.CanAdminister), $"{route} can be called by viewers");

            var url = Regex.Replace(route, @"\{[^}]+\}", "1");
            foreach (var method in methods.Where(m => m is not ("GET" or "HEAD")))
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
                var res = await visitor.SendAsync(request);
                Assert.True(res.StatusCode == HttpStatusCode.Forbidden, $"{method} {url} answered {(int)res.StatusCode} to the demo visitor");
            }
        }
    }

    [Fact]
    public async Task Inbound_http_sources_are_closed_on_a_demo()
    {
        using var app = new SwitchboardApp();
        using var demo = Demo(app);
        var res = await demo.CreateClient().PostAsync("/in/orders", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    [Fact]
    public async Task Administrators_still_sign_in_on_a_demo_and_keep_their_role()
    {
        using var app = new SwitchboardApp(("inbox", Inbox));
        using var demo = Demo(app);
        var admin = await SignInAsync(demo, "admin", SwitchboardApp.AdminPassword);

        var me = await admin.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("admin", me.GetProperty("role").GetString());
        Assert.False(me.TryGetProperty("demo", out _));
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/config/export")).StatusCode);

        // signing out turns the session back into a visitor instead of locking the console
        await admin.PostAsync("/api/auth/logout", null);
        me = await admin.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("demo", me.GetProperty("username").GetString());
    }

    [Fact]
    public async Task Visitor_reads_stay_out_of_the_audit_trail_but_administrator_actions_are_recorded()
    {
        using var app = new SwitchboardApp(("inbox", Inbox));
        using var demo = Demo(app);
        var visitor = demo.CreateClient();
        var admin = await SignInAsync(demo, "admin", SwitchboardApp.AdminPassword);

        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/api/messages/export?channel=inbox")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/messages/export?channel=inbox")).StatusCode);

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=message.export");
        var entry = Assert.Single(page.GetProperty("items").EnumerateArray());
        Assert.Equal("admin", entry.GetProperty("user").GetString());
    }

    [Fact]
    public async Task Secrets_are_redacted_for_viewers_but_not_for_administrators()
    {
        using var app = new SwitchboardApp(("lab-out", Secrets), ("inbox", Inbox));
        File.WriteAllText(Path.Combine(app.Root, "config", "alerts.json"), Alerts);
        using var demo = Demo(app);
        var admin = await SignInAsync(demo, "admin", SwitchboardApp.AdminPassword);
        var visitor = demo.CreateClient();
        // a signed-in viewer on an ordinary instance gets the same treatment as the demo visitor
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        string[] secrets = ["url-secret", "header-secret", "db-secret"];

        foreach (var url in new[] { "/api/channels/lab-out", "/api/channels/lab-out/export" })
        {
            var full = await admin.GetStringAsync(url);
            Assert.All(secrets, s => Assert.Contains(s, full, StringComparison.Ordinal));
            foreach (var reader in new[] { visitor, viewer })
            {
                var redacted = await reader.GetStringAsync(url);
                Assert.All(secrets, s => Assert.DoesNotContain(s, redacted, StringComparison.Ordinal));
                Assert.Contains(SecretRedactor.Mask, redacted, StringComparison.Ordinal);
                Assert.Contains("${env:SMTP_PASSWORD}", redacted, StringComparison.Ordinal);
                Assert.Contains("emr.north.example", redacted, StringComparison.Ordinal);
            }
        }

        var adminAlerts = await app.WaitForAsync(admin, "/api/alerts", a => a.GetProperty("rules").GetArrayLength() == 1);
        Assert.Contains("pager-secret", adminAlerts.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("path-secret", adminAlerts.GetRawText(), StringComparison.Ordinal);
        var visitorAlerts = (await visitor.GetFromJsonAsync<JsonElement>("/api/alerts")).GetRawText();
        Assert.DoesNotContain("pager-secret", visitorAlerts, StringComparison.Ordinal);
        Assert.DoesNotContain("path-secret", visitorAlerts, StringComparison.Ordinal);
        Assert.Contains("pager.north.example", visitorAlerts, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Visitors_get_smaller_pages_and_downloads()
    {
        using var app = new SwitchboardApp(("inbox", Inbox));
        using var demo = Demo(app, ("MaxPageSize", "2"), ("MaxExportMessages", "3"));
        await SendAsync(demo, 5);
        var visitor = demo.CreateClient();
        var admin = await SignInAsync(demo, "admin", SwitchboardApp.AdminPassword);

        var page = await visitor.GetFromJsonAsync<JsonElement>("/api/messages?channel=inbox&limit=500");
        Assert.Equal(2, page.GetProperty("items").GetArrayLength());
        Assert.Equal(5, (await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=inbox&limit=500")).GetProperty("items").GetArrayLength());

        static int Lines(string text) => text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.Equal(3, Lines(await visitor.GetStringAsync("/api/messages/export?format=ndjson&channel=inbox")));
        Assert.Equal(5, Lines(await admin.GetStringAsync("/api/messages/export?format=ndjson&channel=inbox")));
    }

    [Fact]
    public async Task Visitor_traffic_is_rate_limited_per_address_but_signed_in_users_are_not()
    {
        using var app = new SwitchboardApp();
        using var demo = Demo(app, ("ReadsPerMinute", "5"), ("ExportsPerMinute", "1"));
        var visitor = demo.CreateClient();
        var admin = await SignInAsync(demo, "admin", SwitchboardApp.AdminPassword);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++) statuses.Add((await visitor.GetAsync("/api/events")).StatusCode);
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.OK));
        var limited = await visitor.GetAsync("/api/events");
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.True(limited.Headers.RetryAfter is not null, "429 without Retry-After");

        // downloads have their own, smaller allowance
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/api/messages/export")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await visitor.GetAsync("/api/messages/export")).StatusCode);

        for (var i = 0; i < 10; i++) Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/events")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await visitor.GetAsync("/health/live")).StatusCode);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void Rate_limits_group_ipv6_clients_by_network(string address, string key) =>
        Assert.Equal(key, DemoMode.ClientKey(IPAddress.Parse(address)));

    [Fact]
    public void Demo_retention_overrides_channel_retention()
    {
        var now = new DateTimeOffset(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
        var keepForever = new StorageSettings { RetainDays = 0 };
        var month = new StorageSettings { RetainDays = 30 };

        Assert.Null(Pruner.Cutoff(keepForever, new DemoOptions(), now));
        Assert.Equal(now.AddDays(-30), Pruner.Cutoff(month, new DemoOptions(), now));
        Assert.Equal(now.AddHours(-6), Pruner.Cutoff(keepForever, new DemoOptions { Enabled = true, ResetHours = 6 }, now));
        Assert.Equal(now.AddHours(-6), Pruner.Cutoff(month, new DemoOptions { Enabled = true, ResetHours = 6 }, now));

        Assert.Equal(TimeSpan.FromMinutes(60), Pruner.Interval(new SwitchboardOptions()));
        Assert.Equal(TimeSpan.FromMinutes(Pruner.DemoIntervalMinutes), Pruner.Interval(new SwitchboardOptions { Demo = new DemoOptions { Enabled = true } }));
    }

    [Fact]
    public async Task Store_prunes_old_events()
    {
        var path = Path.Combine(Path.GetTempPath(), $"switchboard-events-{Guid.NewGuid():N}.db");
        try
        {
            using (var store = new SqliteMessageStore(path))
            {
                await store.InitializeAsync(CancellationToken.None);
                await store.AddEventAsync("info", null, "Channel deployed", CancellationToken.None);
                await store.AddEventAsync("warn", "inbox", "Queue cleared", CancellationToken.None);

                Assert.Equal(0, await store.PruneEventsAsync(DateTimeOffset.UtcNow.AddHours(-1), CancellationToken.None));
                Assert.Equal(2, await store.PruneEventsAsync(DateTimeOffset.UtcNow.AddSeconds(1), CancellationToken.None));
                Assert.Empty(await store.EventsAsync(null, 10, CancellationToken.None));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" }) File.Delete(f);
        }
    }
}
