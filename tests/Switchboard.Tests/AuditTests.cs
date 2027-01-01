using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Switchboard.Server.Audit;

namespace Switchboard.Tests;

public sealed class AuditTests
{
    private const string Orders = """
        {
          "id": "ward-orders",
          "name": "Ward orders",
          "dataType": "json",
          "source": { "type": "http", "path": "ward-orders" },
          "destinations": [{ "type": "script", "name": "accept", "code": "return 'ok';" }]
        }
        """;

    private static int Count(JsonElement dashboard, string id) =>
        dashboard.GetProperty("channels").EnumerateArray().Count(c => c.GetProperty("channel").GetProperty("id").GetString() == id);

    private static async Task<List<JsonElement>> AuditAsync(HttpClient admin, string query = "")
    {
        var page = await admin.GetFromJsonAsync<JsonElement>("/api/audit" + query);
        return [.. page.GetProperty("items").EnumerateArray()];
    }

    private static JsonElement Single(List<JsonElement> entries, string action) => entries.Single(e => e.GetProperty("action").GetString() == action);

    [Fact]
    public async Task Sign_ins_content_views_and_changes_are_recorded_with_who_what_and_which_filter()
    {
        using var app = new SwitchboardApp(("ward-orders", Orders));
        var failed = await app.CreateClient().PostAsJsonAsync("/api/auth/login", new { username = "intruder", password = "guess" });
        Assert.Equal(HttpStatusCode.Unauthorized, failed.StatusCode);
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => Count(d, "ward-orders") == 1);

        await app.CreateClient().PostAsync("/in/ward-orders", new StringContent("""{"patient":"MRN200417"}"""));
        var id = (await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=ward-orders")).GetProperty("items")[0].GetProperty("id").GetInt64();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync($"/api/messages/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/messages/export?channel=ward-orders&status=sent")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/messages/reprocess?channel=ward-orders", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/channels/ward-orders/stop", null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/channels/ward-orders", new StringContent(Orders, Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsync("/api/channels/lab-orders", new StringContent(Orders.Replace("ward-orders", "lab-orders"), Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/channels/ward-orders/clone", new { id = "ward-orders-test" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/lookups/wards", new { text = "ICU,Intensive care" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/config/export")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/users", new { username = "auditor", password = "reads the trail daily", role = "viewer" })).StatusCode);
        // refused and read-only requests leave no entry
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/channels/nothing/stop", null)).StatusCode);
        await admin.GetAsync("/api/dashboard");
        await admin.PostAsync("/api/auth/logout", null);

        admin = await app.LoginAsync();
        var entries = await AuditAsync(admin);

        var failure = Single(entries, AuditActions.SignInFailed);
        Assert.Equal("intruder", failure.GetProperty("user").GetString());
        Assert.False(failure.TryGetProperty("role", out _));
        var view = Single(entries, AuditActions.MessageView);
        Assert.Equal(id.ToString(System.Globalization.CultureInfo.InvariantCulture), view.GetProperty("target").GetString());
        Assert.Equal("admin", view.GetProperty("user").GetString());
        Assert.Equal("admin", view.GetProperty("role").GetString());
        Assert.Equal("channel=ward-orders&status=sent", Single(entries, AuditActions.MessageExport).GetProperty("detail").GetString());
        Assert.Equal("channel=ward-orders", Single(entries, AuditActions.MessageBulkReprocess).GetProperty("detail").GetString());
        Assert.Equal("ward-orders", Single(entries, AuditActions.ChannelStop).GetProperty("target").GetString());
        Assert.Equal("ward-orders", Single(entries, AuditActions.ChannelUpdate).GetProperty("target").GetString());
        Assert.Equal("lab-orders", Single(entries, AuditActions.ChannelCreate).GetProperty("target").GetString());
        Assert.Equal("as ward-orders-test", Single(entries, AuditActions.ChannelClone).GetProperty("detail").GetString());
        Assert.Equal("wards", Single(entries, AuditActions.LookupUpdate).GetProperty("target").GetString());
        Single(entries, AuditActions.ConfigExport);
        Assert.Equal("role viewer", Single(entries, AuditActions.UserCreate).GetProperty("detail").GetString());
        Single(entries, AuditActions.SignOut);
        Assert.Equal(2, entries.Count(e => e.GetProperty("action").GetString() == AuditActions.SignIn));
        Assert.DoesNotContain(entries, e => e.TryGetProperty("target", out var t) && t.GetString() == "nothing");
        // newest first
        Assert.Equal(AuditActions.SignIn, entries[0].GetProperty("action").GetString());
    }

    [Fact]
    public async Task The_audit_api_filters_pages_and_downloads_csv_for_admins_only()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/audit/export")).StatusCode);

        foreach (var name in new[] { "alpha", "bravo", "charlie" })
            await admin.PostAsJsonAsync("/api/users", new { username = name, password = "a sufficiently long one", role = "viewer" });
        await admin.PostAsync("/api/users/bravo/disable", null);

        var viewerEntries = await AuditAsync(admin, "?user=VIEWER");
        Assert.Equal(AuditActions.SignIn, Assert.Single(viewerEntries).GetProperty("action").GetString());
        Assert.Equal(4, (await AuditAsync(admin, "?action=user")).Count);
        Assert.Single(await AuditAsync(admin, "?action=user.disable"));
        Assert.Empty(await AuditAsync(admin, "?action=us"));
        Assert.Equal(2, (await AuditAsync(admin, "?target=bravo")).Count);
        Assert.Empty(await AuditAsync(admin, $"?to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("o"))}"));
        Assert.Equal(6, (await AuditAsync(admin, $"?from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddHours(-1).ToString("o"))}")).Count);

        var first = await admin.GetFromJsonAsync<JsonElement>("/api/audit?action=user&limit=3");
        Assert.Equal(3, first.GetProperty("items").GetArrayLength());
        Assert.Equal(365, first.GetProperty("retentionDays").GetInt32());
        var next = first.GetProperty("nextBefore").GetInt64();
        var second = await admin.GetFromJsonAsync<JsonElement>($"/api/audit?action=user&limit=3&before={next}");
        Assert.Equal("alpha", Assert.Single(second.GetProperty("items").EnumerateArray()).GetProperty("target").GetString());
        Assert.False(second.TryGetProperty("nextBefore", out _));

        var csv = await admin.GetAsync("/api/audit/export?action=user.create");
        Assert.Equal("text/csv", csv.Content.Headers.ContentType?.MediaType);
        var lines = (await csv.Content.ReadAsStringAsync()).TrimStart('\uFEFF').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("time,user,role,action,target,detail,address", lines[0]);
        Assert.Equal(4, lines.Length);
        Assert.EndsWith(",admin,admin,user.create,charlie,role viewer,", lines[1]);
        Assert.Equal("action=user.create", Single(await AuditAsync(admin, "?action=audit"), AuditActions.AuditExport).GetProperty("detail").GetString());

        var actions = await admin.GetFromJsonAsync<string[]>("/api/audit/actions");
        Assert.Contains(AuditActions.MessageView, actions!);
    }

    [Fact]
    public void Csv_fields_are_quoted_and_formulas_defused()
    {
        Assert.Equal("", AuditEndpoints.Csv(null));
        Assert.Equal("plain", AuditEndpoints.Csv("plain"));
        Assert.Equal("\"a, b\"", AuditEndpoints.Csv("a, b"));
        Assert.Equal("\"say \"\"hi\"\"\"", AuditEndpoints.Csv("say \"hi\""));
        Assert.Equal("\"'=HYPERLINK(\"\"x\"\")\"", AuditEndpoints.Csv("=HYPERLINK(\"x\")"));
        Assert.Equal("'-1", AuditEndpoints.Csv("-1"));
    }

    [Fact]
    public async Task Entries_cannot_be_changed_and_are_pruned_after_the_retention_period()
    {
        var dir = Path.Combine(Path.GetTempPath(), "switchboard-audit-" + Guid.NewGuid().ToString("N")[..8]);
        var path = Path.Combine(dir, "audit.db");
        var time = new ManualTime(new DateTimeOffset(2027, 1, 1, 8, 0, 0, TimeSpan.Zero));
        try
        {
            var log = new AuditLog(path, time: time);
            await log.AppendAsync(AuditActions.ChannelStop, "ayse", "operator", "adt-router", null, "10.20.0.7");
            time.Advance(TimeSpan.FromDays(40));
            await log.AppendAsync(AuditActions.ChannelStart, "ayse", "operator", "adt-router", null, "10.20.0.7");

            using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
            {
                c.Open();
                using var cmd = c.CreateCommand();
                cmd.CommandText = "UPDATE audit SET username = 'someone-else';";
                var ex = Assert.Throws<SqliteException>(() => cmd.ExecuteNonQuery());
                Assert.Contains("cannot be changed", ex.Message);
            }

            var range = await log.QueryAsync(new AuditQuery { From = new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), To = new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero) }, CancellationToken.None);
            Assert.Equal(AuditActions.ChannelStop, Assert.Single(range.Items).Action);

            Assert.Equal(0, await log.PruneAsync(0, CancellationToken.None));
            Assert.Equal(1, await log.PruneAsync(30, CancellationToken.None));
            var left = await log.QueryAsync(new AuditQuery(), CancellationToken.None);
            Assert.Equal(AuditActions.ChannelStart, Assert.Single(left.Items).Action);
            Assert.Equal("10.20.0.7", left.Items[0].Address);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task A_configuration_import_records_the_templates_lookups_and_alert_rules_it_wrote()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        var bundle = new
        {
            format = "switchboard-config",
            channels = Array.Empty<object>(),
            templates = new Dictionary<string, string> { ["mrn-format"] = "function mrn(x) { return x; }" },
            lookups = new Dictionary<string, string> { ["wards"] = "ICU,Intensive care" },
            alerts = new { rules = Array.Empty<object>() },
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/config/import", bundle)).StatusCode);

        var entry = (await admin.GetFromJsonAsync<JsonElement>($"/api/audit?action={AuditActions.ConfigImport}")).GetProperty("items")[0];
        Assert.Equal("channels: ; templates: mrn-format; lookups: wards; alert rules", entry.GetProperty("detail").GetString());
    }
}
