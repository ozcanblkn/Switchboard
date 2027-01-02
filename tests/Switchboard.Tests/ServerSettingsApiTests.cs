using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Switchboard.Tests;

/// <summary>The configuration map, global scripts and attachment downloads through the API.</summary>
public sealed class ServerSettingsApiTests
{
    private const string ConfigChannel = """
        {
          "id": "cfg-in",
          "name": "Configuration in",
          "dataType": "raw",
          "source": { "type": "http", "path": "cfg", "respondFrom": "reply" },
          "destinations": [
            { "type": "script", "name": "reply", "code": "return $cfg('facility') + ':' + msg.toString();" }
          ]
        }
        """;

    private const string DocumentChannel = """
        {
          "id": "docs-in",
          "name": "Documents in",
          "source": { "type": "http", "path": "docs" },
          "attachments": { "type": "hl7" },
          "destinations": [
            { "type": "script", "name": "log", "code": "return 'ok';" }
          ]
        }
        """;

    private static readonly string Pdf = Convert.ToBase64String(Encoding.ASCII.GetBytes("%PDF-1.4 fictional letter"));

    private static string Oru() =>
        "MSH|^~\\&|DOC|NORTH|EMR|NORTH|20270101120000||ORU^R01|D-7|P|2.5\r" +
        "PID|1||MRN7^^^NORTH^MR||Doe^Jane\r" +
        $"OBX|1|ED|PDF^Letter||NORTH^AP^PDF^Base64^{Pdf}||||||F\r";

    [Fact]
    public async Task Admins_edit_the_configuration_map_channels_read_it_and_secrets_stay_hidden_from_others()
    {
        using var app = new SwitchboardApp(("cfg-in", ConfigChannel));
        var admin = await app.LoginAsync();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);

        var put = await admin.PutAsJsonAsync("/api/configuration", new
        {
            entries = new object[]
            {
                new { key = "facility", value = "NORTH", description = "Sending facility" },
                new { key = "lis.apiToken", value = "tok-fictional" },
            },
        });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        Assert.Contains("\"lis.apiToken\": \"tok-fictional\"", await File.ReadAllTextAsync(Path.Combine(app.Root, "config", "configuration.json")));

        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        var res = await app.CreateClient().PostAsync("/in/cfg", new StringContent("hello", Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("NORTH:hello", await res.Content.ReadAsStringAsync());

        static Dictionary<string, string?> Values(JsonElement json) =>
            json.GetProperty("entries").EnumerateArray().ToDictionary(e => e.GetProperty("key").GetString()!, e => e.GetProperty("value").GetString());
        Assert.Equal("tok-fictional", Values(await admin.GetFromJsonAsync<JsonElement>("/api/configuration"))["lis.apiToken"]);
        var seen = Values(await viewer.GetFromJsonAsync<JsonElement>("/api/configuration"));
        Assert.Equal("NORTH", seen["facility"]);
        Assert.Equal("[redacted]", seen["lis.apiToken"]);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PutAsJsonAsync("/api/configuration", new { entries = Array.Empty<object>() })).StatusCode);
        var invalid = await admin.PutAsJsonAsync("/api/configuration", new { entries = new[] { new { key = "has space", value = "x" } } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Global_scripts_are_validated_saved_and_removed_when_emptied()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        var path = Path.Combine(app.Root, "config", "global", "preprocessor.js");

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync("/api/global-scripts/preprocessor", new { text = "return (;" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync("/api/global-scripts/other", new { text = "return 1;" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/global-scripts/preprocessor", new { text = "return message.trim();" })).StatusCode);
        Assert.Equal("return message.trim();", await File.ReadAllTextAsync(path));

        var list = await admin.GetFromJsonAsync<JsonElement>("/api/global-scripts");
        Assert.Equal(["deploy", "undeploy", "preprocessor", "postprocessor"], list.EnumerateArray().Select(s => s.GetProperty("name").GetString()));
        Assert.Equal("return message.trim();", list[2].GetProperty("code").GetString());

        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/global-scripts/preprocessor", new { text = "" })).StatusCode);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Attachments_are_listed_for_everyone_and_downloaded_only_by_unmasked_roles()
    {
        using var app = new SwitchboardApp(("docs-in", DocumentChannel));
        var admin = await app.LoginAsync();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        Assert.Equal(HttpStatusCode.OK, (await app.CreateClient().PostAsync("/in/docs", new StringContent(Oru(), Encoding.UTF8, "text/plain"))).StatusCode);
        var page = await app.WaitForAsync(admin, "/api/messages?channel=docs-in", p => p.GetProperty("items").GetArrayLength() == 1);
        var id = page.GetProperty("items")[0].GetProperty("id").GetInt64();

        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{id}");
        Assert.DoesNotContain(Pdf, detail.GetProperty("raw").GetString());

        var list = await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{id}/attachments");
        Assert.True(list.GetProperty("downloadable").GetBoolean());
        var attachment = list.GetProperty("attachments").EnumerateArray().Single();
        Assert.Equal("application/pdf", attachment.GetProperty("mimeType").GetString());
        var attachmentId = attachment.GetProperty("id").GetString();

        var download = await admin.GetAsync($"/api/messages/{id}/attachments/{attachmentId}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("application/pdf", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal($"message-{id}-1.pdf", download.Content.Headers.ContentDisposition!.FileName);
        Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(await download.Content.ReadAsByteArrayAsync()));

        Assert.False((await viewer.GetFromJsonAsync<JsonElement>($"/api/messages/{id}/attachments")).GetProperty("downloadable").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/messages/{id}/attachments/{attachmentId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/messages/{id}/attachments/{new string('0', 32)}")).StatusCode);
    }

    [Fact]
    public async Task The_configuration_bundle_carries_the_configuration_map_and_global_scripts()
    {
        using var source = new SwitchboardApp();
        var admin = await source.LoginAsync();
        await admin.PutAsJsonAsync("/api/configuration", new { entries = new[] { new { key = "facility", value = "NORTH" } } });
        await admin.PutAsJsonAsync("/api/global-scripts/deploy", new { text = "globalMap.put('site', $cfg('facility'));" });
        var bundle = await admin.GetStringAsync("/api/config/export");

        using var target = new SwitchboardApp();
        var other = await target.LoginAsync();
        var imported = await other.PostAsync("/api/config/import", new StringContent(bundle, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.OK, imported.StatusCode);
        Assert.Equal("NORTH", (await other.GetFromJsonAsync<JsonElement>("/api/configuration")).GetProperty("entries")[0].GetProperty("value").GetString());
        Assert.Equal("globalMap.put('site', $cfg('facility'));", await File.ReadAllTextAsync(Path.Combine(target.Root, "config", "global", "deploy.js")));

        var broken = bundle.Replace("\"deploy\":", "\"redeploy\":", StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await other.PostAsync("/api/config/import?overwrite=true", new StringContent(broken, Encoding.UTF8, "application/json"))).StatusCode);
    }
}
