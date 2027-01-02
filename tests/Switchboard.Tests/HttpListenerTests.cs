using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Switchboard.Channels;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

/// <summary>HTTP sources on a port of their own: a real Kestrel listener per channel, next to the in-memory host.</summary>
public sealed class HttpListenerTests
{
    private static string Channel(string id, int port, string extra = "", string path = "lab") => $$"""
        { "id": "{{id}}", "name": "Lab {{id}}", "dataType": "raw",
          "source": { "type": "http", "host": "127.0.0.1", "port": {{port}}, "path": "{{path}}", "respondFrom": "reply" {{extra}} },
          "destinations": [{ "type": "script", "name": "reply",
            "code": "return [sourceMap.get('method'), sourceMap.get('path'), sourceMap.get('queryParameters')['ward'], sourceMap.get('headers')['X-Trace'], sourceMap.get('headers')['Authorization'] || ''].join('|');" }] }
        """;

    private static async Task<HttpClient> DeployedAsync(SwitchboardApp app, string id)
    {
        var admin = await app.LoginAsync();
        await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").EnumerateArray()
            .Any(c => c.GetProperty("channel").GetProperty("id").GetString() == id && c.GetProperty("channel").GetProperty("state").GetString() == "started"));
        return admin;
    }

    [Fact]
    public async Task A_source_with_a_port_listens_there_with_its_context_path_and_passes_the_request_to_scripts()
    {
        var port = TestEngine.FreePort();
        using var app = new SwitchboardApp(("lab-own", Channel("lab-own", port, """, "bearerTokens": ["north-token-1", "north-token-2"] """)));
        var admin = await DeployedAsync(app, "lab-own");
        using var partner = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        Assert.Equal(HttpStatusCode.Unauthorized, (await partner.PostAsync("/lab", new StringContent("x"))).StatusCode);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/lab/results?ward=ICU") { Content = new StringContent("OBX|1") };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "north-token-2");
        request.Headers.Add("X-Trace", "t-42");
        var res = await partner.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        // the credential reaches neither the script nor the stored sourceMap
        Assert.Equal($"POST|/lab/results|ICU|t-42|{SecretRedactor.Mask}", await res.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.NotFound, (await partner.PostAsync("/other", new StringContent("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await partner.GetAsync("/lab")).StatusCode);
        // the console and the API are not reachable on the partner's port
        Assert.Equal(HttpStatusCode.NotFound, (await partner.GetAsync("/api/dashboard")).StatusCode);
        // and the channel is not under /in/ on the main port
        Assert.Equal(HttpStatusCode.NotFound, (await app.CreateClient().PostAsync("/in/lab", new StringContent("x"))).StatusCode);

        var page = await admin.GetFromJsonAsync<JsonElement>("/api/messages?channel=lab-own");
        var detail = await admin.GetFromJsonAsync<JsonElement>($"/api/messages/{page.GetProperty("items")[0].GetProperty("id").GetInt64()}");
        Assert.DoesNotContain("north-token", detail.GetProperty("sourceMap").GetRawText(), StringComparison.Ordinal);
        Assert.Equal("127.0.0.1", detail.GetProperty("sourceMap").GetProperty("remoteAddress").GetString());

        var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/dashboard");
        var channel = dashboard.GetProperty("channels")[0].GetProperty("channel");
        Assert.Equal($"HTTP 127.0.0.1:{port}/lab", channel.GetProperty("source").GetString());
        Assert.Equal("listening", channel.GetProperty("sourceConnection").GetProperty("state").GetString());

        // stopping the channel closes the port
        (await admin.PostAsync("/api/channels/lab-own/stop", null)).EnsureSuccessStatusCode();
        await Assert.ThrowsAsync<HttpRequestException>(() => partner.PostAsync("/lab", new StringContent("x")));
    }

    [Fact]
    public async Task Basic_authentication_accepts_a_password_hash()
    {
        var port = TestEngine.FreePort();
        var hash = Passwords.Hash("lab password");
        using var app = new SwitchboardApp(("lab-basic", Channel("lab-basic", port, $$""", "username": "lis", "passwordHash": "{{hash}}" """, path: "")));
        await DeployedAsync(app, "lab-basic");
        using var partner = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        HttpRequestMessage Post(string credentials) => new(HttpMethod.Post, "/anything?ward=A")
        {
            Content = new StringContent("x"),
            Headers = { Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials))) },
        };
        var wrong = await partner.SendAsync(Post("lis:wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.StartsWith("Basic", wrong.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Unauthorized, (await partner.SendAsync(Post("other:lab password"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await partner.SendAsync(Post("lis:lab password"))).StatusCode);
        // the second request is served from the verified set, not a fresh key derivation
        Assert.Equal(HttpStatusCode.OK, (await partner.SendAsync(Post("lis:lab password"))).StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Https_with_a_pfx_or_pem_certificate(bool pem)
    {
        var port = TestEngine.FreePort();
        var dir = Path.Combine(Path.GetTempPath(), "switchboard-tls-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=lab.north.example.org", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        string tls;
        if (pem)
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "cert.pem"), cert.ExportCertificatePem());
            await File.WriteAllTextAsync(Path.Combine(dir, "key.pem"), rsa.ExportPkcs8PrivateKeyPem());
            tls = JsonSerializer.Serialize(new { certificatePath = Path.Combine(dir, "cert.pem"), keyPath = Path.Combine(dir, "key.pem") });
        }
        else
        {
            await File.WriteAllBytesAsync(Path.Combine(dir, "cert.pfx"), cert.Export(X509ContentType.Pkcs12, "pfx secret"));
            tls = JsonSerializer.Serialize(new { certificatePath = Path.Combine(dir, "cert.pfx"), certificatePassword = "pfx secret" });
        }
        try
        {
            using var app = new SwitchboardApp(("lab-tls", Channel("lab-tls", port, $""", "tls": {tls} """)));
            var admin = await DeployedAsync(app, "lab-tls");
            var dashboard = await admin.GetFromJsonAsync<JsonElement>("/api/dashboard");
            Assert.Equal($"HTTPS 127.0.0.1:{port}/lab", dashboard.GetProperty("channels")[0].GetProperty("channel").GetProperty("source").GetString());

            string? presented = null;
            using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, c, _, _) => { presented = c?.Subject; return true; } };
            using var partner = new HttpClient(handler);
            var res = await partner.PostAsync($"https://127.0.0.1:{port}/lab", new StringContent("x"));
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal("CN=lab.north.example.org", presented);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task A_port_taken_by_another_program_fails_the_channel_with_a_clear_error()
    {
        using var squatter = new TcpListener(IPAddress.Loopback, 0);
        squatter.Start();
        var port = ((IPEndPoint)squatter.LocalEndpoint).Port;
        using var app = new SwitchboardApp(("lab-taken", Channel("lab-taken", port)));
        var admin = await app.LoginAsync();

        var dashboard = await app.WaitForAsync(admin, "/api/dashboard", d => d.GetProperty("channels").EnumerateArray()
            .Any(c => c.GetProperty("channel").GetProperty("state").GetString() == "failed"));
        var error = dashboard.GetProperty("channels")[0].GetProperty("channel").GetProperty("lastError").GetString();
        Assert.Contains($"Port {port} on 127.0.0.1 is already in use", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_connection_log_and_connector_states_are_served_by_the_api()
    {
        var port = TestEngine.FreePort();
        using var app = new SwitchboardApp(("lab-log", Channel("lab-log", port)));
        var admin = await DeployedAsync(app, "lab-log");

        var log = await admin.GetFromJsonAsync<JsonElement>("/api/channels/lab-log/connections");
        Assert.Equal(200, log.GetProperty("capacity").GetInt32());
        var first = log.GetProperty("events")[0];
        Assert.Equal(("source", "listening"), (first.GetProperty("connector").GetString(), first.GetProperty("kind").GetString()));
        Assert.True(first.TryGetProperty("at", out _));

        var channel = await admin.GetFromJsonAsync<JsonElement>("/api/channels/lab-log");
        var source = channel.GetProperty("status").GetProperty("sourceConnection");
        Assert.Equal(("listening", "Listening", 0), (source.GetProperty("state").GetString(), source.GetProperty("text").GetString(), source.GetProperty("connections").GetInt32()));
        Assert.True(source.TryGetProperty("since", out _));
        var destination = channel.GetProperty("status").GetProperty("destinations")[0].GetProperty("connection");
        Assert.Equal("idle", destination.GetProperty("state").GetString());

        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync("/api/channels/nothing/connections")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync("/api/channels/lab-log/connections")).StatusCode);
    }
}

public sealed class HttpListenerValidationTests
{
    private static ChannelDefinition Http(string id, HttpSource source) => Samples.Channel(id, source, Samples.Capture());

    private static IReadOnlyList<string> Errors(ChannelDefinition c, params ChannelDefinition[] others) => ChannelValidator.Validate(c, others, [8080]);

    [Fact]
    public void Ports_may_not_collide_with_other_listeners_or_the_server()
    {
        var own = Http("lab", new HttpSource { Port = 8090 });
        Assert.Empty(Errors(own));
        Assert.Contains("source.port 8090 is already used by channel 'lab'.", Errors(Http("lab2", new HttpSource { Port = 8090, Path = "other" }), own));
        Assert.Contains("source.port 8090 is already used by channel 'lab'.", Errors(Samples.Channel("adt", new MllpSource { Port = 8090 }), own));
        Assert.Contains(Errors(Http("main", new HttpSource { Port = 8080 })), e => e.StartsWith("source.port 8080 is the port of the Switchboard server itself", StringComparison.Ordinal));
        Assert.Contains(Errors(Samples.Channel("adt", new MllpSource { Port = 8080 })), e => e.StartsWith("source.port 8080 is the port of the Switchboard server itself", StringComparison.Ordinal));
        // a source on its own port does not take the /in/ path of the same name
        Assert.Empty(Errors(Http("shared", new HttpSource { Path = "lab" }), Http("lab", new HttpSource { Port = 8090, Path = "lab" })));
        Assert.Contains("source.port must be between 1 and 65535.", Errors(Http("lab", new HttpSource { Port = 70000 })));
        Assert.Contains(Errors(Http("lab", new HttpSource { Port = 8090, Host = "lab.north.example.org" })), e => e.StartsWith("source.host", StringComparison.Ordinal));
    }

    [Fact]
    public void Paths_tls_and_authentication_are_checked()
    {
        Assert.Contains("source.path: use letters, digits, dashes and slashes.", Errors(Http("lab", new HttpSource())));
        Assert.DoesNotContain("source.path: use letters, digits, dashes and slashes.", Errors(Http("lab", new HttpSource { Port = 8090 })));
        Assert.Contains(Errors(Http("lab", new HttpSource { Path = "lab", Tls = new ListenerTls { CertificatePath = "c.pfx" } })), e => e.StartsWith("source.tls only applies with source.port", StringComparison.Ordinal));
        Assert.Contains(Errors(Http("lab", new HttpSource { Port = 8090, Tls = new ListenerTls { CertificatePath = "" } })), e => e.StartsWith("source.tls.certificatePath is required", StringComparison.Ordinal));

        Assert.Contains(Errors(Http("lab", new HttpSource { Path = "lab", Username = "lis", PasswordHash = "plain text" })), e => e.StartsWith("source.passwordHash must be a PBKDF2 hash", StringComparison.Ordinal));
        Assert.Empty(Errors(Http("lab", new HttpSource { Path = "lab", Username = "lis", PasswordHash = Passwords.Hash("x") })));
        Assert.Contains(Errors(Http("lab", new HttpSource { Path = "lab", Username = "lis", Password = "a", PasswordHash = Passwords.Hash("x") })), e => e.Contains("not both", StringComparison.Ordinal));
        Assert.Contains(Errors(Http("lab", new HttpSource { Path = "lab", Username = "lis", Password = "a", BearerTokens = ["t"] })), e => e.Contains("choose one", StringComparison.Ordinal));
        Assert.Contains(Errors(Http("lab", new HttpSource { Path = "lab", BearerTokens = ["two words"] })), e => e.StartsWith("source.bearerTokens[0]", StringComparison.Ordinal));
        Assert.Empty(Errors(Http("lab", new HttpSource { Path = "lab", BearerTokens = ["${env:LAB_TOKEN}"] })));
    }

    [Fact]
    public void Bearer_tokens_and_password_hashes_are_redacted_for_readers()
    {
        var json = ChannelJson.Serialize(Http("lab", new HttpSource { Path = "lab", Username = "lis", PasswordHash = Passwords.Hash("x"), BearerTokens = ["plain-token", "${env:LAB_TOKEN}"] }));
        var redacted = SecretRedactor.RedactJson(json);
        Assert.DoesNotContain("plain-token", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("pbkdf2", redacted, StringComparison.Ordinal);
        Assert.Contains("${env:LAB_TOKEN}", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void Server_ports_are_read_from_the_settings_kestrel_reads()
    {
        IReadOnlyCollection<int> Ports(params (string Key, string Value)[] settings) =>
            ServerPorts.From(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build());

        Assert.Equal([8080, 8443], Ports(("urls", "http://+:8080;https://*:8443")).Order());
        Assert.Equal([80], Ports(("urls", "http://localhost")));
        Assert.Equal([9000, 9443], Ports(("http_ports", "9000"), ("https_ports", "9443")).Order());
        Assert.Equal([7000], Ports(("Kestrel:Endpoints:Main:Url", "http://0.0.0.0:7000")));
        Assert.Equal([5000], Ports());
    }
}
