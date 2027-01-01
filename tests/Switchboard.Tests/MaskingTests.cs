using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Switchboard.Privacy;
using Switchboard.Scripting;

namespace Switchboard.Tests;

public sealed class MaskingTests
{
    private static readonly string[] Fields = ["PID-5", "PID-7", "PID-11", "NK1-2"];

    private static string Adt(string name = "Doe^Jane") =>
        "MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A01|C-7|P|2.5\r" +
        $"PID|1||MRN7^^^NORTH^MR||{name}~Roe^Janet||19800101|F|||12 Elm St^^Northtown^^10001\r" +
        "NK1|1|Doe^John|SPO\r" +
        "PV1|1|I|ICU^01^A\r";

    [Fact]
    public void Hl7_fields_are_masked_component_by_component_and_everything_else_is_kept()
    {
        var scope = new ContentMasker(Fields).Begin();

        var masked = scope.Content(Adt())!;

        var segments = masked.Split('\r');
        Assert.Equal(Adt().Split('\r')[0], segments[0]);
        Assert.Equal("PID|1||MRN7^^^NORTH^MR||***^***~***^***||***|F|||***^^***^^***", segments[1]);
        Assert.Equal("NK1|1|***^***|SPO", segments[2]);
        Assert.Equal("PV1|1|I|ICU^01^A", segments[3]);
        Assert.Equal(Adt().Split('|').Length, masked.Split('|').Length);
        Assert.Contains("Doe", scope.Hidden);
        Assert.Contains("19800101", scope.Hidden);
    }

    [Fact]
    public void Values_found_in_the_content_are_scrubbed_from_maps_and_free_text()
    {
        var scope = new ContentMasker(Fields).Begin();
        scope.Content(Adt());

        Assert.Equal("admitting *** *** to ICU", scope.Text("admitting Jane Doe to ICU"));
        Assert.Equal("Doeville stays", scope.Text("Doeville stays"));
        var map = scope.Map(new Dictionary<string, object?> { ["name"] = "Doe^Jane", ["mrn"] = "MRN7", ["born"] = 19800101L, ["n"] = null });
        Assert.Equal("***", map["name"]);
        Assert.Equal("MRN7", map["mrn"]);
        Assert.Equal("***", map["born"]);
        Assert.Null(map["n"]);
    }

    [Fact]
    public void Objects_and_arrays_in_maps_are_scrubbed_value_by_value()
    {
        var scope = new ContentMasker(Fields).Begin();
        scope.Content(Adt());

        // the shapes a script object and array take when the test bench returns the channel map live
        var map = scope.Map(new Dictionary<string, object?>
        {
            ["patient"] = new Dictionary<string, object?> { ["family"] = "Doe", ["given"] = new object?[] { "Jane", "Sam" }, ["ward"] = "ICU" },
            ["born"] = new List<object?> { 19800101L },
        });

        var patient = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(map["patient"]);
        Assert.Equal("***", patient["family"]);
        Assert.Equal(["***", "Sam"], Assert.IsAssignableFrom<IEnumerable<object?>>(patient["given"]));
        Assert.Equal("ICU", patient["ward"]);
        Assert.Equal(["***"], Assert.IsAssignableFrom<IEnumerable<object?>>(map["born"]));
    }

    [Fact]
    public void Fields_of_batch_header_segments_are_counted_like_msh()
    {
        var batch = "BHS|^~\\&|HIS|NORTH|EMR|NORTH|20270101||Doe batch\r" + Adt() + "BTS|1\r";

        var masked = new ContentMasker(["BHS-9"]).Begin().Content(batch)!;

        Assert.StartsWith("BHS|^~\\&|HIS|NORTH|EMR|NORTH|20270101||***\r", masked);
    }

    [Fact]
    public void Json_and_xml_are_masked_by_path_and_other_formats_are_hidden_entirely()
    {
        var masker = new ContentMasker(Fields, ["$..name", "$.patient.birthDate"], ["//patient/name", "//patient/@dob"]);

        var json = masker.Begin().Content("""{"resourceType":"Patient","patient":{"id":"p1","birthDate":"1980-01-01","name":[{"family":"Doe","given":["Jane"]}]}}""")!;
        var node = JsonDocument.Parse(json).RootElement.GetProperty("patient");
        Assert.Equal("p1", node.GetProperty("id").GetString());
        Assert.Equal("***", node.GetProperty("birthDate").GetString());
        Assert.Equal("***", node.GetProperty("name")[0].GetProperty("family").GetString());
        Assert.Equal("***", node.GetProperty("name")[0].GetProperty("given")[0].GetString());

        var xml = masker.Begin().Content("<order id=\"o1\"><patient dob=\"1980-01-01\"><name><family>Doe</family></name><ward>ICU</ward></patient></order>");
        Assert.Equal("<order id=\"o1\"><patient dob=\"***\"><name><family>***</family></name><ward>ICU</ward></patient></order>", xml);

        Assert.Equal("***", masker.Begin().Content("Doe,Jane,19800101"));
        Assert.Equal("***", masker.Begin().Content("{ not json"));
    }

    [Theory]
    [InlineData("PID-5.1")]
    [InlineData("MSH-2")]
    [InlineData("BHS-1")]
    [InlineData("not a path")]
    public void Invalid_field_rules_are_rejected(string field) =>
        Assert.Throws<ArgumentException>(() => new ContentMasker([field]));

    [Theory]
    [InlineData("name")]
    [InlineData("$.a[?(@.x)]")]
    public void Unsupported_json_paths_are_rejected(string path) =>
        Assert.Throws<ArgumentException>(() => new ContentMasker([], [path]));

    [Fact]
    public void Script_log_lines_reach_the_server_log_only_at_debug_level()
    {
        var server = new CapturingLogger();
        var perMessage = new ScriptLog();
        var logger = new LoggerScript(server, perMessage, "adt-in");

        logger.Info("admitted Doe^Jane");
        logger.Error("could not route Doe^Jane");

        Assert.Equal(["info", "error"], perMessage.Entries.Select(e => e.Level));
        Assert.All(server.Levels, l => Assert.Equal(LogLevel.Debug, l));
        Assert.Equal(2, server.Levels.Count);
    }

    private sealed class CapturingLogger : ILogger
    {
        public List<LogLevel> Levels { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private const string AdtChannel = """
        {
          "id": "adt-in",
          "name": "ADT in",
          "source": { "type": "http", "path": "adt" },
          "transformer": [
            { "type": "toMap", "key": "patientName", "field": "PID-5" },
            { "type": "script", "code": "logger.info('admitted ' + msg.get('PID-5.2') + ' ' + msg.get('PID-5.1'));" },
            { "type": "script", "code": "channelMap.put('patient', { family: msg.get('PID-5.1'), given: [msg.get('PID-5.2')] });" }
          ],
          "metadata": [
            { "name": "mrn", "field": "PID-3.1" },
            { "name": "family", "field": "PID-5.1", "sensitive": true },
            { "name": "patient", "field": "${PID-5.1}, ${PID-5.2}" }
          ],
          "destinations": [
            { "type": "script", "name": "log", "code": "return 'ok';" }
          ]
        }
        """;

    private static async Task<long> PostAsync(SwitchboardApp app, HttpClient admin)
    {
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").GetArrayLength() == 1);
        var res = await app.CreateClient().PostAsync("/in/adt", new StringContent(Adt(), Encoding.UTF8, "text/plain"));
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var page = await app.WaitForAsync(admin, "/api/messages?channel=adt-in", p => p.GetProperty("items").GetArrayLength() == 1);
        return page.GetProperty("items")[0].GetProperty("id").GetInt64();
    }

    [Theory]
    [InlineData("PID-5", true)]
    [InlineData("PID-5.1", true)]
    [InlineData("${PID-5.1}, ${PID-5.2}", true)]
    [InlineData("${PID-3.1}/${PID-7}", true)]
    [InlineData("NK1[2]-2.1", true)]
    [InlineData("PID-3.1", false)]
    [InlineData("PV1-3.1", false)]
    [InlineData("PID-51", false)]
    [InlineData("XPID-5", false)]
    [InlineData("ward", false)]
    public void Knows_which_metadata_fields_read_masked_data(string field, bool reads) =>
        Assert.Equal(reads, new ContentMasker(Fields).Reads(field));

    [Fact]
    public async Task Viewers_get_masked_content_and_sensitive_metadata_while_admins_see_everything()
    {
        using var app = new SwitchboardApp(("adt-in", AdtChannel));
        var admin = await app.LoginAsync();
        var id = await PostAsync(app, admin);
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);

        var full = await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{id}");
        Assert.Contains("Doe^Jane", full.GetProperty("raw").GetString());
        Assert.Equal("Doe", full.GetProperty("message").GetProperty("metadata").GetProperty("family").GetString());
        Assert.False((await admin.GetFromJsonAsync<JsonElement>("/api/data-protection")).GetProperty("masked").GetBoolean());

        var masked = await viewer.GetFromJsonAsync<JsonElement>($"/api/messages/{id}");
        var text = masked.ToString();
        Assert.DoesNotContain("Doe", text);
        Assert.DoesNotContain("Jane", text);
        Assert.Contains("PID|1||MRN7^^^NORTH^MR||***^***~***^***||***|F", masked.GetProperty("raw").GetString());
        Assert.Contains("NK1|1|***^***|SPO", masked.GetProperty("transformed").GetString());
        Assert.Equal("***", masked.GetProperty("channelMap").GetProperty("patientName").GetString());
        Assert.Equal("info admitted *** ***", $"{masked.GetProperty("log")[0].GetProperty("level").GetString()} {masked.GetProperty("log")[0].GetProperty("text").GetString()}");
        var metadata = masked.GetProperty("message").GetProperty("metadata");
        Assert.Equal("MRN7", metadata.GetProperty("mrn").GetString());
        Assert.Equal("***", metadata.GetProperty("family").GetString());
        // not marked sensitive, but it reads PID-5, which is masked
        Assert.Equal("***", metadata.GetProperty("patient").GetString());
        Assert.True((await viewer.GetFromJsonAsync<JsonElement>("/api/data-protection")).GetProperty("masked").GetBoolean());

        var list = await viewer.GetFromJsonAsync<JsonElement>("/api/messages?channel=adt-in");
        Assert.Equal("***", list.GetProperty("items")[0].GetProperty("metadata").GetProperty("family").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/messages?channel=adt-in&meta.family=Doe")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/messages?channel=adt-in&meta.patient=Doe")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync("/api/messages?channel=adt-in&meta.mrn=MRN7")).StatusCode);

        var export = await viewer.GetStringAsync("/api/messages/export?channel=adt-in&format=ndjson");
        Assert.Contains("MRN7", export);
        Assert.DoesNotContain("Doe", export);
    }

    [Fact]
    public async Task Masked_roles_search_by_control_id_only_so_a_name_cannot_be_matched_behind_the_mask()
    {
        using var app = new SwitchboardApp(("adt-in", AdtChannel));
        var admin = await app.LoginAsync();
        await PostAsync(app, admin);
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        static int Count(JsonElement page) => page.GetProperty("items").GetArrayLength();

        Assert.Equal(1, Count(await admin.GetFromJsonAsync<JsonElement>("/api/messages?q=Doe")));
        Assert.Equal(0, Count(await viewer.GetFromJsonAsync<JsonElement>("/api/messages?q=Doe")));
        Assert.Equal(1, Count(await viewer.GetFromJsonAsync<JsonElement>("/api/messages?q=C-7")));
        Assert.Empty(await viewer.GetStringAsync("/api/messages/export?q=Doe&format=ndjson"));

        var state = await viewer.GetFromJsonAsync<JsonElement>("/api/data-protection");
        Assert.False(state.GetProperty("fullTextSearch").GetBoolean());
        Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/data-protection")).GetProperty("fullTextSearch").GetBoolean());
    }

    [Fact]
    public async Task Masked_roles_are_configurable_and_cover_the_test_bench()
    {
        using var app = new SwitchboardApp(("adt-in", AdtChannel)) { Settings = { ["Switchboard:Masking:Roles:0"] = "operator" } };
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);
        var operatorKey = app.CreateClient();
        operatorKey.DefaultRequestHeaders.Add("X-Api-Key", SwitchboardApp.OperatorKey);

        var channel = JsonDocument.Parse(AdtChannel).RootElement;
        var res = await operatorKey.PostAsJsonAsync("/api/channels/test", new { channel, message = Adt() });
        var result = await res.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("Doe", result.ToString());
        Assert.Contains("MRN7", result.GetProperty("source").GetProperty("output").GetString());

        var id = await PostAsync(app, await app.LoginAsync());
        Assert.Contains("Doe^Jane", (await viewer.GetFromJsonAsync<JsonElement>($"/api/messages/{id}")).GetProperty("raw").GetString());
    }

    [Fact]
    public async Task With_a_key_configured_content_is_encrypted_and_the_console_is_told_search_is_limited()
    {
        using var app = new SwitchboardApp(("adt-in", AdtChannel)) { Settings = { ["Switchboard:Encryption:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) } };
        var admin = await app.LoginAsync();
        var id = await PostAsync(app, admin);

        var state = await admin.GetFromJsonAsync<JsonElement>("/api/data-protection");
        Assert.True(state.GetProperty("encryption").GetProperty("enabled").GetBoolean());
        Assert.False(state.GetProperty("fullTextSearch").GetBoolean());
        Assert.Contains("Doe^Jane", (await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{id}")).GetProperty("raw").GetString());
        Assert.Empty((await admin.GetFromJsonAsync<JsonElement>("/api/messages?q=Doe")).GetProperty("items").EnumerateArray());
        Assert.Single((await admin.GetFromJsonAsync<JsonElement>("/api/messages?q=C-7")).GetProperty("items").EnumerateArray());

        // move everything from the write-ahead log into the database file, then read the file as an attacker would
        var db = Path.Combine(app.Root, "data", "messages.db");
        await using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={db};Pooling=False"))
        {
            await c.OpenAsync();
            await using var checkpoint = c.CreateCommand();
            checkpoint.CommandText = "PRAGMA wal_checkpoint(FULL);";
            await checkpoint.ExecuteNonQueryAsync();
        }
        await using var stream = new FileStream(db, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var file = await reader.ReadToEndAsync();
        Assert.Contains("enc1:", file);
        Assert.DoesNotContain("Doe^Jane", file);
    }
}
