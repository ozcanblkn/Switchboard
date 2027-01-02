using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Switchboard.Server.Migration;

namespace Switchboard.Tests;

/// <summary>The Mirth import through the API (preview, then save) and the command line.</summary>
public sealed class MirthImportServerTests
{
    private static StringContent Xml(string text) => new(text, Encoding.UTF8, "application/xml");

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string fixture)
    {
        var res = await client.PostAsync("/api/import/mirth", Xml(MirthImportTests.Fixture(fixture)));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static JsonElement Channel(JsonElement preview, string id) =>
        preview.GetProperty("channels").EnumerateArray().Single(c => c.GetProperty("id").GetString() == id);

    [Fact]
    public async Task Preview_converts_without_saving_and_reports_findings_and_validation()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();

        var preview = await PreviewAsync(client, "mirth-server-export.xml");

        Assert.Equal(7, preview.GetProperty("channels").GetArrayLength());
        var router = Channel(preview, "lab-results-router");
        Assert.Equal("Lab Results Router", router.GetProperty("name").GetString());
        Assert.Equal("http", router.GetProperty("definition").GetProperty("source").GetProperty("type").GetString());
        Assert.Contains(router.GetProperty("findings").EnumerateArray(), f => f.GetProperty("level").GetString() == "manual");
        Assert.Equal(0, router.GetProperty("errors").GetArrayLength());
        Assert.False(router.GetProperty("exists").GetBoolean());

        Assert.Equal("dicom", Channel(preview, "imaging-gateway").GetProperty("definition").GetProperty("source").GetProperty("type").GetString());
        Assert.Contains("hostKeyFingerprint", Channel(preview, "sftp-pickup").GetProperty("errors")[0].GetString(), StringComparison.Ordinal);
        Assert.Equal("north-helpers", preview.GetProperty("templates")[0].GetProperty("name").GetString());
        Assert.Equal("lab-errors", preview.GetProperty("alerts")[0].GetProperty("id").GetString());

        Assert.Empty(Directory.GetFiles(app.ChannelsDirectory));
    }

    [Fact]
    public async Task Selected_channels_are_saved_disabled_and_deployed()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();
        var preview = await PreviewAsync(client, "mirth-server-export.xml");
        var selected = new[] { "lab-results-router", "lab-archive" }.Select(id => Channel(preview, id).GetProperty("definition")).ToArray();

        var res = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = selected, disable = true });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.True(File.Exists(Path.Combine(app.ChannelsDirectory, "lab-results-router.json")));
        var saved = Switchboard.Channels.ChannelJson.Deserialize(await File.ReadAllTextAsync(Path.Combine(app.ChannelsDirectory, "lab-archive.json")));
        Assert.False(saved.Enabled);
        await app.WaitForAsync(client, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 2);

        // a second save of the same channel needs overwrite
        var again = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = selected[..1] });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        var overwrite = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = selected[..1], overwrite = true, disable = true });
        Assert.Equal(HttpStatusCode.OK, overwrite.StatusCode);
    }

    [Fact]
    public async Task The_configuration_map_of_a_server_export_is_saved_without_replacing_existing_keys()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();
        await client.PutAsJsonAsync("/api/configuration", new { entries = new[] { new { key = "labHost", value = "kept.example.org" }, new { key = "other", value = "x" } } });
        var preview = await PreviewAsync(client, "mirth-server-export.xml");
        var configuration = preview.GetProperty("configuration");
        Assert.Equal("labHost", configuration[0].GetProperty("key").GetString());

        var res = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = Array.Empty<object>(), configuration });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(0, (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("configuration").GetInt32());

        var replaced = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = Array.Empty<object>(), configuration, overwrite = true });
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        var entries = (await client.GetFromJsonAsync<JsonElement>("/api/configuration")).GetProperty("entries").EnumerateArray()
            .ToDictionary(e => e.GetProperty("key").GetString()!, e => e.GetProperty("value").GetString());
        Assert.Equal("lis.north.example", entries["labHost"]);
        Assert.Equal("x", entries["other"]);
    }


    [Fact]
    public async Task Code_templates_and_alert_rules_are_saved_with_their_channels()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();
        var preview = await PreviewAsync(client, "mirth-server-export.xml");
        var channels = new[] { "lab-results-router", "lab-archive" }.Select(id => Channel(preview, id).GetProperty("definition")).ToArray();
        // e-mail needs SMTP settings this test server does not have, so keep the channel action only
        var alerts = JsonSerializer.Deserialize<JsonElement>(preview.GetProperty("alerts").GetRawText().Replace(
            """{"type":"email","to":"lab-oncall@north.example.org"},""", "", StringComparison.Ordinal));

        var refused = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels, disable = true, alerts = preview.GetProperty("alerts") });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Switchboard:Smtp:Host", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var res = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels, disable = true, templates = preview.GetProperty("templates"), alerts });

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("north-helpers", body.GetProperty("templates")[0].GetString());
        Assert.Equal(1, body.GetProperty("alerts").GetInt32());
        Assert.Contains("function formatMrn", await File.ReadAllTextAsync(Path.Combine(app.Root, "config", "templates", "north-helpers.js")), StringComparison.Ordinal);
        var rules = (await client.GetFromJsonAsync<JsonElement>("/api/alerts")).GetProperty("rules");
        Assert.Equal("lab-errors", rules[0].GetProperty("id").GetString());
    }
    [Fact]
    public async Task Preview_with_disable_validates_the_channels_as_the_save_will_store_them()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();
        var port = TestEngine.FreePort();
        var running = new Switchboard.Channels.ChannelDefinition
        {
            Id = "adt-running",
            Name = "ADT already on Switchboard",
            Source = new Switchboard.Channels.MllpSource { Host = "127.0.0.1", Port = port },
            Destinations = [new Switchboard.Channels.ScriptDestination { Name = "Out", Code = "return 'ok';" }],
        };
        var put = await client.PutAsync("/api/channels/adt-running", new StringContent(Switchboard.Channels.ChannelJson.Serialize(running), Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);
        var export = $"""
            <channel version="4.4.0">
              <id>0c1d2e3f-4a5b-4c6d-8e7f-901a2b3c4d5e</id>
              <name>ADT from Mirth</name>
              <sourceConnector>
                <properties>
                  <listenerConnectorProperties><host>0.0.0.0</host><port>{port}</port></listenerConnectorProperties>
                  <transmissionModeProperties><pluginPointName>MLLP</pluginPointName></transmissionModeProperties>
                </properties>
                <transportName>TCP Listener</transportName>
              </sourceConnector>
              <destinationConnectors/>
            </channel>
            """;

        async Task<JsonElement> ErrorsAsync(string query)
        {
            var res = await client.PostAsync("/api/import/mirth" + query, Xml(export));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return Channel(await res.Content.ReadFromJsonAsync<JsonElement>(), "adt-from-mirth").GetProperty("errors");
        }

        Assert.Contains($"source.port {port} is already used by channel 'adt-running'", (await ErrorsAsync(""))[0].GetString(), StringComparison.Ordinal);
        Assert.Equal(0, (await ErrorsAsync("?disable=true")).GetArrayLength());
    }

    [Fact]
    public async Task Invalid_channels_are_refused_and_nothing_is_saved()
    {
        using var app = new SwitchboardApp();
        var client = await app.LoginAsync();
        var preview = await PreviewAsync(client, "mirth-server-export.xml");
        var selected = new[] { "inbound-files", "sftp-pickup" }.Select(id => Channel(preview, id).GetProperty("definition")).ToArray();

        var res = await client.PostAsJsonAsync("/api/import/mirth/save", new { channels = selected });

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        var problem = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("hostKeyFingerprint", problem.GetProperty("errors").GetProperty("sftp-pickup")[0].GetString(), StringComparison.Ordinal);
        Assert.Empty(Directory.GetFiles(app.ChannelsDirectory));
    }

    [Fact]
    public async Task Import_is_for_admins_and_rejects_files_that_are_not_mirth_exports()
    {
        using var app = new SwitchboardApp();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync("/api/import/mirth", Xml(MirthImportTests.Fixture("mirth-adt-channel.xml")))).StatusCode);

        var anonymous = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync("/api/import/mirth", Xml("<channel/>"))).StatusCode);

        var admin = await app.LoginAsync();
        var res = await admin.PostAsync("/api/import/mirth", Xml("{\"not\": \"xml\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
        Assert.Contains("not valid XML", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        var empty = await admin.PostAsJsonAsync("/api/import/mirth/save", new { channels = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    [Fact]
    public async Task Exports_over_the_size_limit_are_refused_before_they_are_read()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        var content = new ByteArrayContent(new byte[33 * 1024 * 1024]);
        content.Headers.ContentType = new("application/xml");

        var res = await admin.PostAsync("/api/import/mirth", content);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, res.StatusCode);
        Assert.Contains("larger than 32 MB", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public void Command_line_writes_channel_files_and_prints_the_report()
    {
        var root = Path.Combine(Path.GetTempPath(), "switchboard-mirth-" + Guid.NewGuid().ToString("N")[..8]);
        var export = Path.Combine(root, "export.xml");
        var output = Path.Combine(root, "channels");
        Directory.CreateDirectory(root);
        File.WriteAllText(export, MirthImportTests.Fixture("mirth-server-export.xml"));
        try
        {
            var stdout = new StringWriter();
            var code = MirthImportCommand.Run([export, "--out", output, "--disable"], stdout, new StringWriter());

            Assert.Equal(0, code);
            Assert.Equal(7, Directory.GetFiles(output, "*.json").Length);
            Assert.All(Directory.GetFiles(output, "*.json"), f => Assert.False(Switchboard.Channels.ChannelJson.Deserialize(File.ReadAllText(f)).Enabled));
            Assert.Contains("7 of 7 channels converted", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains($"Wrote 7 channel files to {Path.GetFullPath(output)}.", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("Wrote server/configuration.json, server/templates/north-helpers.js, server/alerts.json;", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("\"id\": \"lab-errors\"", File.ReadAllText(Path.Combine(output, "server", "alerts.json")));
            Assert.Contains("\"labHost\": \"lis.north.example\"", File.ReadAllText(Path.Combine(output, "server", "configuration.json")));

            // existing files are kept unless --force
            var second = new StringWriter();
            MirthImportCommand.Run([export, "--out", output], second, new StringWriter());
            Assert.Contains("Wrote 0 channel files", second.ToString(), StringComparison.Ordinal);
            Assert.Contains("Run again with --force", second.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Command_line_explains_usage_and_unreadable_files()
    {
        var error = new StringWriter();
        Assert.Equal(2, MirthImportCommand.Run([], new StringWriter(), error));
        Assert.Contains("Usage: Switchboard.Server import-mirth", error.ToString(), StringComparison.Ordinal);

        error = new StringWriter();
        Assert.Equal(1, MirthImportCommand.Run([Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".xml")], new StringWriter(), error));
        Assert.StartsWith("Could not import", error.ToString(), StringComparison.Ordinal);
    }
}
