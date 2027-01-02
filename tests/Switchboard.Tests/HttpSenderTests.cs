using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Migration;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>HTTP sender authentication, query parameters, proxy and binary bodies against a local Kestrel server.</summary>
public sealed class HttpSenderTests
{
    [Fact]
    public async Task Basic_authentication_and_query_parameters_are_sent()
    {
        await using var server = await RecordingServer.StartAsync(_ => Results.Text("ok"));
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("http-basic", destinations: new HttpDestination
        {
            Name = "registry", Url = $"{server.Url}/patients?source=north",
            Authentication = HttpAuthentication.Basic, Username = "feed", Password = "s3cret",
            QueryParameters = new Dictionary<string, string> { ["mrn"] = "${PID-3.1}", ["name"] = "Doe & Sons" },
        }));

        var r = await t.SendAsync("http-basic", Samples.Adt());

        Assert.Equal(MessageStatus.Sent, r.Status);
        var request = Assert.Single(server.Requests);
        Assert.Equal("/patients?source=north&mrn=MRN1&name=Doe%20%26%20Sons", request.PathAndQuery);
        Assert.Equal("Basic " + Convert.ToBase64String("feed:s3cret"u8.ToArray()), request.Authorization);
        Assert.Equal("application/hl7-v2; charset=utf-8", request.ContentType);
    }

    [Fact]
    public async Task Digest_authentication_answers_the_challenge()
    {
        const string nonce = "7f3e1c";
        await using var server = await RecordingServer.StartAsync(http =>
        {
            var header = http.Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Digest ", StringComparison.Ordinal))
            {
                http.Response.Headers.WWWAuthenticate = $"Digest realm=\"north\", nonce=\"{nonce}\", qop=\"auth\", algorithm=MD5";
                return Results.StatusCode(401);
            }
            var p = DigestParts(header);
            var ha1 = Md5($"feed:north:s3cret");
            var ha2 = Md5($"{http.Request.Method}:{p["uri"]}");
            var expected = Md5($"{ha1}:{nonce}:{p["nc"]}:{p["cnonce"]}:{p["qop"]}:{ha2}");
            return p["username"] == "feed" && p["response"] == expected ? Results.Text("accepted") : Results.StatusCode(403);
        });
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("http-digest", destinations: new HttpDestination
        {
            Name = "registry", Url = $"{server.Url}/results", Authentication = HttpAuthentication.Digest, Username = "feed", Password = "s3cret",
            ContentType = "application/fhir+json; charset=utf-8",
        }));

        var r = await t.SendAsync("http-digest", Samples.Adt());

        Assert.Equal(MessageStatus.Sent, r.Status);
        var detail = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Equal("accepted", detail!.Destinations.Single().Response);
        // the first attempt carries no credentials; only the answer to the digest challenge does
        Assert.Equal(2, server.Requests.Count);
        Assert.Null(server.Requests.First().Authorization);
        Assert.Equal("application/fhir+json; charset=utf-8", server.Requests.Last().ContentType);
    }

    [Fact]
    public async Task A_proxy_receives_the_request_and_gets_its_own_credentials_after_a_challenge()
    {
        await using var proxy = await RecordingServer.StartAsync(http =>
        {
            if (http.Request.Headers.ProxyAuthorization.Count == 0)
            {
                http.Response.Headers.ProxyAuthenticate = "Basic realm=\"proxy\"";
                return Results.StatusCode(407);
            }
            return Results.Text("via proxy");
        });
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("http-proxy", destinations: new HttpDestination
        {
            Name = "partner", Url = "http://partner.north.example/inbound", Proxy = proxy.Url, ProxyUsername = "gateway", ProxyPassword = "pw",
        }));

        var r = await t.SendAsync("http-proxy", Samples.Adt());

        Assert.Equal(MessageStatus.Sent, r.Status);
        var last = proxy.Requests.Last();
        Assert.Equal("partner.north.example", last.Host);
        Assert.Equal("Basic " + Convert.ToBase64String("gateway:pw"u8.ToArray()), last.ProxyAuthorization);
    }

    [Fact]
    public async Task Binary_content_is_decoded_from_base64_and_bad_base64_is_a_permanent_error()
    {
        await using var server = await RecordingServer.StartAsync(_ => Results.Text("stored"));
        await using var t = await TestEngine.CreateAsync();
        var pdf = "%PDF-1.4 north"u8.ToArray();
        var channel = Samples.Channel("http-binary", destinations: new HttpDestination
        {
            Name = "documents", Url = $"{server.Url}/documents", ContentType = "application/pdf", Binary = true,
        }) with { DataType = DataType.Raw };
        await t.DeployAsync(channel);

        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("http-binary", Convert.ToBase64String(pdf))).Status);
        Assert.Equal(pdf, server.Requests.Single().Body);
        Assert.Equal("application/pdf", server.Requests.Single().ContentType);

        var bad = await t.SendAsync("http-binary", "not base64 at all!");
        Assert.Equal(MessageStatus.Error, bad.Status);
        var detail = await t.Store.GetAsync(bad.MessageId, CancellationToken.None);
        Assert.Contains("not base64", detail!.Destinations.Single().Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Validation_covers_credentials_proxy_binary_and_content_type()
    {
        IReadOnlyList<string> Errors(HttpDestination d) => ChannelValidator.Validate(Samples.Channel("t", null, d), []);
        var ok = new HttpDestination { Name = "api", Url = "https://api.north.example/in" };

        Assert.Empty(Errors(ok with { Authentication = HttpAuthentication.Digest, Username = "u", Password = "${env:API_PW}", Proxy = "http://proxy.north.example:3128" }));
        Assert.Contains(Errors(ok with { Authentication = HttpAuthentication.Basic }), e => e.Contains("username is required with basic", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { Authentication = HttpAuthentication.Basic, Username = "a:b", Password = "p" }), e => e.Contains("cannot contain ':'", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { Authentication = HttpAuthentication.Basic, Username = "u", Password = "p", Headers = new Dictionary<string, string> { ["Authorization"] = "x" } }),
            e => e.Contains("both set it", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { Proxy = "http://user:pw@proxy:3128" }), e => e.Contains("without credentials", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { ProxyUsername = "u" }), e => e.Contains("proxyUsername needs a proxy", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { Binary = true, Method = "GET" }), e => e.Contains("has no body", StringComparison.Ordinal));
        Assert.Contains(Errors(ok with { ContentType = "not a type" }), e => e.Contains("is not a media type", StringComparison.Ordinal));
    }

    [Fact]
    public void The_mirth_http_sender_keeps_authentication_parameters_proxy_and_binary()
    {
        const string destination = """
            <connector version="4.4.0">
              <metaDataId>1</metaDataId><name>Documents</name>
              <properties>
                <destinationConnectorProperties><queueEnabled>false</queueEnabled></destinationConnectorProperties>
                <host>https://docs.north.example/upload</host><method>post</method>
                <useProxyServer>true</useProxyServer><proxyAddress>proxy.north.example</proxyAddress><proxyPort>3128</proxyPort>
                <headers class="linked-hash-map"/>
                <parameters class="linked-hash-map">
                  <entry><string>mrn</string><list><string>${mrn}</string></list></entry>
                  <entry><string>tag</string><list><string>a</string><string>b</string></list></entry>
                </parameters>
                <useAuthentication>true</useAuthentication><authenticationType>Digest</authenticationType>
                <username>uploader</username><password>hunter2</password>
                <contentType>application/pdf</contentType><dataTypeBinary>true</dataTypeBinary>
                <multipart>false</multipart>
              </properties>
              <transportName>HTTP Sender</transportName>
            </connector>
            """;
        var channel = MirthImportTests.One(MirthImportTests.Channel("Document upload", "Channel Reader", "", destination));
        var http = Assert.IsType<HttpDestination>(channel.Definition!.Destinations.Single());

        Assert.Equal(HttpAuthentication.Digest, http.Authentication);
        Assert.Equal("uploader", http.Username);
        Assert.Equal("${env:DOCUMENT_UPLOAD_DEST_DOCUMENTS_PASSWORD}", http.Password);
        Assert.Equal("http://proxy.north.example:3128", http.Proxy);
        Assert.True(http.Binary);
        Assert.Equal("${mrn}", http.QueryParameters["mrn"]);
        Assert.Equal("a", http.QueryParameters["tag"]);
        Assert.Contains(channel.Findings, f => f.Message.Contains("'tag' had 2 values", StringComparison.Ordinal));
        Assert.DoesNotContain("hunter2", ChannelJson.Serialize(channel.Definition), StringComparison.Ordinal);
        Assert.Empty(ChannelValidator.Validate(channel.Definition, []));
    }

    private static Dictionary<string, string> DigestParts(string header) =>
        header["Digest ".Length..].Split(',', StringSplitOptions.TrimEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => p[1].Trim('"'), StringComparer.Ordinal);

    private static string Md5(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
}

public sealed record RecordedRequest(string Method, string Host, string PathAndQuery, string? Authorization, string? ProxyAuthorization, string? ContentType, byte[] Body);

/// <summary>A Kestrel server on a free loopback port that records every request and answers with the given handler.</summary>
public sealed class RecordingServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private RecordingServer(WebApplication app, string url)
    {
        _app = app;
        Url = url;
    }

    public string Url { get; }

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public static async Task<RecordingServer> StartAsync(Func<HttpContext, IResult> handler)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        RecordingServer? self = null;
        app.Run(async http =>
        {
            using var body = new MemoryStream();
            await http.Request.Body.CopyToAsync(body);
            var header = (string name) => http.Request.Headers.TryGetValue(name, out var v) ? v.ToString() : null;
            self!.Requests.Enqueue(new RecordedRequest(http.Request.Method, http.Request.Host.Host, http.Request.Path + http.Request.QueryString,
                header("Authorization"), header("Proxy-Authorization"), http.Request.ContentType, body.ToArray()));
            await handler(http).ExecuteAsync(http);
        });
        await app.StartAsync();
        var url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        self = new RecordingServer(app, url);
        return self;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
