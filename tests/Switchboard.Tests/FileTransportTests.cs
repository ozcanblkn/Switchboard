using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Signature Version 4 against the published AWS test suite (aws-sig-v4-test-suite, as kept in
/// awslabs/aws-c-auth) and the worked example in the S3 API reference.</summary>
public class AwsSigV4Tests
{
    private static readonly AwsSigV4.Credentials Suite = new("AKIDEXAMPLE", "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY");
    private static readonly DateTimeOffset SuiteTime = new(2015, 8, 30, 12, 36, 0, TimeSpan.Zero);

    private static AwsSigV4.Request Request(string method, string path, (string, string)[]? query = null, (string, string)[]? headers = null)
    {
        var all = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Host"] = "example.amazonaws.com" };
        foreach (var (name, value) in headers ?? []) all[name] = value;
        return new AwsSigV4.Request(method, path, [.. (query ?? []).Select(q => new KeyValuePair<string, string>(q.Item1, q.Item2))], all, AwsSigV4.EmptyPayloadHash);
    }

    private static string SignatureOf(string authorization) => authorization[(authorization.IndexOf("Signature=", StringComparison.Ordinal) + 10)..];

    [Theory]
    [InlineData("get-vanilla", "GET", "/", "", "5fa00fa31553b73ebf1942676e86291e8372ff2a2260956d9b8aae1d763fbf31")]
    [InlineData("get-vanilla-query-order-key-case", "GET", "/", "Param2=value2&Param1=value1", "b97d918cfa904a5beff61c982a1b6f458b799221646efd99d3219ec94cdf2500")]
    [InlineData("get-unreserved", "GET", "/-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", "", "07ef7494c76fa4850883e2b006601f940f8a34d404d0cfa977f52a65bbf5f24f")]
    [InlineData("get-utf8", "GET", "/\u1234", "", "8318018e0b0f223aa2bbf98705b62bb787dc9c0e678f255a891fd03141be5d85")]
    [InlineData("get-vanilla-query-unreserved", "GET", "/", "-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz=-._~0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", "9c3e54bfcdf0b19771a7f523ee5669cdf59bc7cc0884027167c21bb143a40197")]
    [InlineData("post-vanilla-query", "POST", "/", "Param1=value1", "28038455d6de14eafc1f9222cf5aa6f1a96197d7deb8263271d420d138af7f11")]
    public void Matches_the_aws_test_suite(string vector, string method, string path, string query, string signature)
    {
        var pairs = query.Length == 0 ? [] : query.Split('&').Select(p => p.Split('=')).Select(p => (p[0], p[1])).ToArray();

        var headers = AwsSigV4.Sign(Request(method, path, pairs), Suite, "us-east-1", "service", SuiteTime);

        Assert.True(signature == SignatureOf(headers["Authorization"]), vector);
        Assert.Equal("20150830T123600Z", headers["x-amz-date"]);
        Assert.False(headers.ContainsKey("host"));
    }

    [Fact]
    public void Headers_are_sorted_lower_cased_and_trimmed_like_the_suite()
    {
        var sorted = AwsSigV4.Sign(Request("POST", "/", headers: [("My-Header1", "value1")]), Suite, "us-east-1", "service", SuiteTime);
        var trimmed = AwsSigV4.Sign(Request("GET", "/", headers: [("My-Header1", " value1"), ("My-Header2", " \"a   b   c\"")]), Suite, "us-east-1", "service", SuiteTime);

        Assert.Equal("c5410059b04c1ee005303aed430f6e6645f61f4dc9e1461ec8f8916fdf18852c", SignatureOf(sorted["Authorization"]));
        Assert.Equal("acc3ed3afb60bb290fc8d2dd0098b9911fcaa05412b367055dee359757a9c736", SignatureOf(trimmed["Authorization"]));
        Assert.Contains("SignedHeaders=host;my-header1;my-header2;x-amz-date,", trimmed["Authorization"], StringComparison.Ordinal);
    }

    [Fact]
    public void A_session_token_is_signed_and_sent()
    {
        var credentials = Suite with { SessionToken = "6e86291e8372ff2a2260956d9b8aae1d763fbf315fa00fa31553b73ebf194267" };

        var headers = AwsSigV4.Sign(Request("GET", "/"), credentials, "us-east-1", "service", SuiteTime);

        Assert.Equal("07ec1639c89043aa0e3e2de82b96708f198cceab042d4a97044c66dd9f74e7f8", SignatureOf(headers["Authorization"]));
        Assert.Equal(credentials.SessionToken, headers["x-amz-security-token"]);
    }

    [Fact]
    public void Canonical_request_and_string_to_sign_match_the_suite()
    {
        var request = Request("GET", "/") with
        {
            Headers = new Dictionary<string, string> { ["Host"] = "example.amazonaws.com", ["X-Amz-Date"] = "20150830T123600Z" },
        };

        Assert.Equal("GET\n/\n\nhost:example.amazonaws.com\nx-amz-date:20150830T123600Z\n\nhost;x-amz-date\n" + AwsSigV4.EmptyPayloadHash, AwsSigV4.CanonicalRequest(request));
        Assert.Equal("AWS4-HMAC-SHA256\n20150830T123600Z\n20150830/us-east-1/service/aws4_request\nbb579772317eb040ac9ed261061d46c1f17a8133879d6129b6e1c25292927e63",
            AwsSigV4.StringToSign(request, "us-east-1", "service", "20150830T123600Z"));
    }

    [Fact]
    public void Matches_the_s3_get_object_example()
    {
        var request = new AwsSigV4.Request("GET", "/test.txt", [],
            new Dictionary<string, string>
            {
                ["Host"] = "examplebucket.s3.amazonaws.com",
                ["Range"] = "bytes=0-9",
                ["x-amz-content-sha256"] = AwsSigV4.EmptyPayloadHash,
            }, AwsSigV4.EmptyPayloadHash);

        var headers = AwsSigV4.Sign(request, new AwsSigV4.Credentials("AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY"), "us-east-1", "s3",
            new DateTimeOffset(2013, 5, 24, 0, 0, 0, TimeSpan.Zero));

        Assert.Equal("AWS4-HMAC-SHA256 Credential=AKIAIOSFODNN7EXAMPLE/20130524/us-east-1/s3/aws4_request, SignedHeaders=host;range;x-amz-content-sha256;x-amz-date, " +
            "Signature=f0e8bdb87c964420e857bd35b5d6ed310bd44f0170aba48dd91039c6036bdb41", headers["Authorization"]);
    }

    [Theory]
    [InlineData("in/ADT 01+x.hl7", "in/ADT%2001%2Bx.hl7")]
    [InlineData("a/b/c~d_e-f.g", "a/b/c~d_e-f.g")]
    [InlineData("ü/ç", "%C3%BC/%C3%A7")]
    public void Paths_keep_slashes_and_encode_everything_else_once(string path, string expected) =>
        Assert.Equal(expected, AwsSigV4.EncodePath(path));
}

/// <summary>An in-memory S3 that checks every request's signature with the same secret.</summary>
public sealed class FakeS3 : HttpMessageHandler
{
    public const string AccessKey = "AKIDNORTHEXAMPLE";
    public const string SecretKey = "north/secret/key/for/tests";

    public ConcurrentDictionary<string, (byte[] Body, DateTime Modified, string? ContentType)> Objects { get; } = new();
    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
    public HttpStatusCode? FailWith { get; set; }

    /// <summary>Resolves the bucket and key from the request: virtual-host style unless the path starts with the bucket.</summary>
    public string Bucket { get; init; } = "north-hl7";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Enqueue(request);
        if (FailWith is { } status) return new HttpResponseMessage(status) { Content = new StringContent($"<Error><Code>Test</Code><Message>failing on purpose</Message></Error>") };

        var uri = request.RequestUri!;
        var rawPath = Uri.UnescapeDataString(uri.AbsolutePath);
        var key = uri.Host.StartsWith(Bucket + ".", StringComparison.Ordinal) ? rawPath.TrimStart('/') : rawPath.TrimStart('/')[(Bucket.Length + 1)..];
        var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
        if (!SignatureIsValid(request, rawPath, body)) return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("<Error><Code>SignatureDoesNotMatch</Code></Error>") };

        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
        if (request.Method == HttpMethod.Get && query["list-type"] == "2")
        {
            var prefix = query["prefix"] ?? "";
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?><ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\"><IsTruncated>false</IsTruncated>");
            foreach (var (k, v) in Objects.Where(o => o.Key.StartsWith(prefix, StringComparison.Ordinal) && !o.Key[prefix.Length..].Contains('/')).OrderBy(o => o.Key, StringComparer.Ordinal))
                sb.Append($"<Contents><Key>{System.Security.SecurityElement.Escape(k)}</Key><LastModified>{v.Modified:yyyy-MM-ddTHH:mm:ss.fffZ}</LastModified><Size>{v.Body.Length}</Size></Contents>");
            sb.Append("</ListBucketResult>");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(sb.ToString()) };
        }
        if (request.Method == HttpMethod.Get)
            return Objects.TryGetValue(key, out var o) ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(o.Body) } : NotFound();
        if (request.Method == HttpMethod.Head)
            return Objects.ContainsKey(key) ? new HttpResponseMessage(HttpStatusCode.OK) : new HttpResponseMessage(HttpStatusCode.NotFound);
        if (request.Method == HttpMethod.Delete)
        {
            Objects.TryRemove(key, out _);
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Put && request.Headers.TryGetValues("x-amz-copy-source", out var sources))
        {
            var source = Uri.UnescapeDataString(sources.Single()).TrimStart('/')[(Bucket.Length + 1)..];
            if (!Objects.TryGetValue(source, out var s)) return NotFound();
            Objects[key] = s with { Modified = DateTime.UtcNow };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<CopyObjectResult><ETag>\"x\"</ETag></CopyObjectResult>") };
        }
        if (request.Method == HttpMethod.Put)
        {
            Objects[key] = (body, DateTime.UtcNow, request.Content?.Headers.ContentType?.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
        return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
    }

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound) { Content = new StringContent("<Error><Code>NoSuchKey</Code><Message>The specified key does not exist.</Message></Error>") };

    private static bool SignatureIsValid(HttpRequestMessage request, string rawPath, byte[] body)
    {
        var authorization = request.Headers.TryGetValues("Authorization", out var a) ? a.Single() : "";
        var signedHeaders = authorization.Split("SignedHeaders=")[1].Split(',')[0].Split(';');
        var amzDate = request.Headers.GetValues("x-amz-date").Single();
        var hash = request.Headers.GetValues("x-amz-content-sha256").Single();
        if (hash != Convert.ToHexStringLower(SHA256.HashData(body))) return false;
        var headers = signedHeaders.ToDictionary(h => h, h => h == "host"
            ? (request.RequestUri!.IsDefaultPort ? request.RequestUri.Host : $"{request.RequestUri.Host}:{request.RequestUri.Port}")
            : request.Headers.GetValues(h).Single());
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var pairs = query.AllKeys.Select(k => new KeyValuePair<string, string>(k!, query[k]!)).ToList();
        var region = authorization.Split("Credential=")[1].Split('/')[2];
        var expected = AwsSigV4.Signature(new AwsSigV4.Request(request.Method.Method, rawPath, pairs, headers, hash), SecretKey, region, "s3", amzDate);
        return authorization.EndsWith("Signature=" + expected, StringComparison.Ordinal) && authorization.Contains($"Credential={AccessKey}/", StringComparison.Ordinal);
    }
}

public class S3ConnectorTests
{
    private static S3Connection Connection(bool pathStyle = false, string? endpoint = null) => new()
    {
        Bucket = "north-hl7", Region = "eu-west-1", Endpoint = endpoint, PathStyle = pathStyle,
        AccessKeyId = FakeS3.AccessKey, SecretAccessKey = FakeS3.SecretKey,
    };

    private static OutboundMessage Message(string controlId) => Outbound.Adt(controlId);

    [Theory]
    [InlineData(false, null, "https://north-hl7.s3.eu-west-1.amazonaws.com/in/a%20b.hl7")]
    [InlineData(true, null, "https://s3.eu-west-1.amazonaws.com/north-hl7/in/a%20b.hl7")]
    [InlineData(true, "http://minio.example.org:9000", "http://minio.example.org:9000/north-hl7/in/a%20b.hl7")]
    [InlineData(false, "https://storage.example.org/", "https://north-hl7.storage.example.org/in/a%20b.hl7")]
    public void Urls_follow_the_addressing_style(bool pathStyle, string? endpoint, string expected)
    {
        var s3 = new S3Client(Connection(pathStyle, endpoint), new HttpClient());

        Assert.Equal(expected, s3.UrlOf("in/a b.hl7", [], out _).AbsoluteUri);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData("inbound", "inbound/")]
    [InlineData("/inbound/adt/", "inbound/adt/")]
    public void A_prefix_is_read_as_a_folder(string prefix, string expected) => Assert.Equal(expected, S3Client.Folder(prefix));

    [Fact]
    public async Task Destination_puts_one_signed_object_per_message_under_the_prefix()
    {
        var s3 = new FakeS3();
        await using var destination = new S3DestinationConnector(new S3Destination
        {
            Name = "archive", Connection = Connection(), Prefix = "hl7", FileName = "${MSH-9.1}/${MSH-10}.hl7", ContentType = "application/hl7-v2",
        }, new HttpClient(s3));

        var result = await destination.SendAsync(Message("S3A"), CancellationToken.None);

        Assert.True(result.Success, result.Error);
        Assert.Equal("s3://north-hl7/hl7/ADT/S3A.hl7", result.Response);
        var stored = s3.Objects["hl7/ADT/S3A.hl7"];
        Assert.Equal(Samples.Adt(controlId: "S3A"), Encoding.UTF8.GetString(stored.Body));
        Assert.Equal("application/hl7-v2", stored.ContentType);
    }

    [Fact]
    public async Task Throttling_and_missing_credentials_are_retried_but_a_bad_request_is_not()
    {
        var s3 = new FakeS3 { FailWith = HttpStatusCode.ServiceUnavailable };
        await using var destination = new S3DestinationConnector(new S3Destination { Name = "archive", Connection = Connection() }, new HttpClient(s3));
        var unavailable = await destination.SendAsync(Message("1"), CancellationToken.None);
        s3.FailWith = HttpStatusCode.BadRequest;
        var rejected = await destination.SendAsync(Message("2"), CancellationToken.None);

        var variable = "SWITCHBOARD_TEST_S3_" + Guid.NewGuid().ToString("N");
        await using var noKeys = new S3DestinationConnector(new S3Destination
        {
            Name = "archive", Connection = Connection() with { AccessKeyId = "${env:" + variable + "}", SecretAccessKey = "${env:" + variable + "}" },
        }, new HttpClient(new FakeS3()));
        var missing = await noKeys.SendAsync(Message("3"), CancellationToken.None);

        Assert.True(unavailable.Retryable);
        Assert.Contains("503", unavailable.Error, StringComparison.Ordinal);
        Assert.False(rejected.Success);
        Assert.False(rejected.Retryable);
        Assert.True(missing.Retryable);
        Assert.Contains("No S3 credentials", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Destination_refuses_a_key_that_climbs_out_of_the_prefix()
    {
        await using var destination = new S3DestinationConnector(new S3Destination { Name = "archive", Connection = Connection(), FileName = "../${MSH-10}.hl7" }, new HttpClient(new FakeS3()));

        var result = await destination.SendAsync(Message("1"), CancellationToken.None);

        Assert.False(result.Retryable);
        Assert.Contains("leaves the target directory", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Source_reads_matching_objects_oldest_first_moves_them_and_ignores_deeper_keys()
    {
        var s3 = new FakeS3();
        var now = DateTime.UtcNow;
        s3.Objects["in/b.hl7"] = (Encoding.UTF8.GetBytes(Samples.Adt(controlId: "B")), now.AddMinutes(-1), null);
        s3.Objects["in/a.hl7"] = (Encoding.UTF8.GetBytes(Samples.Adt(controlId: "A")), now.AddMinutes(-2), null);
        s3.Objects["in/notes.txt"] = (Encoding.UTF8.GetBytes("not HL7"), now.AddMinutes(-3), null);
        s3.Objects["in/done/old.hl7"] = (Encoding.UTF8.GetBytes(Samples.Adt(controlId: "OLD")), now.AddMinutes(-4), null);
        var source = new S3SourceConnector(new S3Source { Connection = Connection(pathStyle: true, endpoint: "http://minio.example.org:9000"), Prefix = "in", MoveTo = "in/done/" },
            new HttpClient(s3), NullLogger.Instance);
        var received = new List<InboundMessage>();

        await source.ReadAsync((m, _) => { received.Add(m); return Task.FromResult<string?>(null); }, CancellationToken.None);

        Assert.Equal(["A", "B"], received.Select(m => m.Content.Split('|')[9]));
        Assert.Equal("a.hl7", received[0].SourceMap["originalFilename"]);
        Assert.Equal("in/a.hl7", received[0].SourceMap["key"]);
        Assert.Equal("s3", received[0].SourceMap["connector"]);
        Assert.Equal(["in/done/a.hl7", "in/done/b.hl7", "in/done/old.hl7", "in/notes.txt"], s3.Objects.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Source_leaves_an_object_in_place_when_the_channel_cannot_take_it()
    {
        var s3 = new FakeS3();
        s3.Objects["a.hl7"] = (Encoding.UTF8.GetBytes(Samples.Adt()), DateTime.UtcNow.AddMinutes(-1), null);
        var source = new S3SourceConnector(new S3Source { Connection = Connection() }, new HttpClient(s3), NullLogger.Instance);

        await source.ReadAsync((_, _) => throw new InvalidOperationException("store unavailable"), CancellationToken.None);

        Assert.True(s3.Objects.ContainsKey("a.hl7"));
    }

    [Fact]
    public async Task Source_and_destination_work_together_in_the_engine()
    {
        var s3 = new FakeS3();
        s3.Objects["inbound/adt.hl7"] = (Encoding.UTF8.GetBytes(Samples.Adt(controlId: "S3E")), DateTime.UtcNow.AddMinutes(-1), null);
        var engineHttp = new HttpClient(s3);
        await using var t = await TestEngine.CreateAsync(http: engineHttp);
        await t.DeployAsync(Samples.Channel("s3-in", new S3Source { Connection = Connection(), Prefix = "inbound/", PollSeconds = 1 },
            new S3Destination { Name = "archive", Connection = Connection(), Prefix = "archive/" }));

        MessageSummary? message = null;
        for (var i = 0; i < 100 && message?.Status != MessageStatus.Sent; i++, await Task.Delay(100))
            message = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "s3-in" }, CancellationToken.None)).Items.FirstOrDefault();

        Assert.Equal(MessageStatus.Sent, message?.Status);
        Assert.Equal("S3E", message!.CorrelationId);
        Assert.False(s3.Objects.ContainsKey("inbound/adt.hl7"));
        Assert.Single(s3.Objects.Keys, k => k.StartsWith("archive/", StringComparison.Ordinal));
    }
}

/// <summary>Runs against a real S3-compatible store when SWITCHBOARD_S3 is set to an endpoint with an existing
/// bucket "switchboard" and the keys in AWS_ACCESS_KEY_ID and AWS_SECRET_ACCESS_KEY, for example MinIO:
/// docker run -p 9000:9000 -e MINIO_ROOT_USER=north -e MINIO_ROOT_PASSWORD=north-secret minio/minio server /data</summary>
public class S3LiveTests
{
    private static readonly string? Endpoint = Environment.GetEnvironmentVariable("SWITCHBOARD_S3");

    [Fact]
    public async Task Writes_lists_reads_moves_and_deletes_against_a_real_store()
    {
        if (Endpoint is null) return;
        using var http = new HttpClient();
        var connection = new S3Connection { Bucket = "switchboard", Endpoint = Endpoint, PathStyle = true };
        var folder = "run-" + Guid.NewGuid().ToString("N")[..8] + "/";
        await using var destination = new S3DestinationConnector(new S3Destination { Name = "d", Connection = connection, Prefix = folder, FileName = "${MSH-10} +x.hl7" }, http);
        var sent = await destination.SendAsync(Outbound.Adt("LIVE"), CancellationToken.None);
        Assert.True(sent.Success, sent.Error);

        var source = new S3SourceConnector(new S3Source { Connection = connection, Prefix = folder, Pattern = "*.hl7", MoveTo = folder + "done/" }, http, NullLogger.Instance);
        var received = new List<InboundMessage>();
        await source.ReadAsync((m, _) => { received.Add(m); return Task.FromResult<string?>(null); }, CancellationToken.None);

        Assert.Equal("LIVE +x.hl7", Assert.Single(received).SourceMap["originalFilename"]);
        var s3 = new S3Client(connection, http);
        Assert.Equal([folder + "done/LIVE +x.hl7"], (await s3.ListAsync(folder + "done/", CancellationToken.None)).Select(o => o.Key));
        Assert.Empty(await s3.ListAsync(folder, CancellationToken.None));
        await s3.DeleteAsync(folder + "done/LIVE +x.hl7", CancellationToken.None);
    }
}

public class FtpConnectorTests
{
    private static string TempDir() => Path.Combine(Path.GetTempPath(), "switchboard-ftp", Guid.NewGuid().ToString("N"));

    private static FtpConnection Connection(FakeFtpServer server) => new() { Host = "127.0.0.1", Port = server.Port, Username = server.User, Password = server.Password };

    private static OutboundMessage Message(string controlId) => Outbound.Adt(controlId);

    [Fact]
    public async Task Destination_uploads_under_a_temporary_name_then_renames_over_an_existing_file()
    {
        var root = TempDir();
        await using var server = new FakeFtpServer(root);
        Directory.CreateDirectory(Path.Combine(root, "inbound", "ADT"));
        await File.WriteAllTextAsync(Path.Combine(root, "inbound", "ADT", "F1.hl7"), "older copy");
        await using var destination = new FtpDestinationConnector(new FtpDestination
        {
            Name = "partner", Connection = Connection(server), Directory = "/inbound", FileName = "${MSH-9.1}/${MSH-10}.hl7",
        });

        var first = await destination.SendAsync(Message("F1"), CancellationToken.None);
        var second = await destination.SendAsync(Message("F2"), CancellationToken.None);

        Assert.True(first.Success, first.Error);
        Assert.True(second.Success, second.Error);
        Assert.Equal(Samples.Adt(controlId: "F1"), await File.ReadAllTextAsync(Path.Combine(root, "inbound", "ADT", "F1.hl7")));
        Assert.Equal(Samples.Adt(controlId: "F2"), await File.ReadAllTextAsync(Path.Combine(root, "inbound", "ADT", "F2.hl7")));
        Assert.Empty(Directory.GetFiles(root, "*.part", SearchOption.AllDirectories));
        var commands = server.Commands();
        var stor = Array.FindIndex(commands, c => c == "STOR /inbound/ADT/F1.hl7.part");
        var rename = Array.FindIndex(commands, c => c == "RNTO /inbound/ADT/F1.hl7");
        Assert.True(stor >= 0 && rename > stor, string.Join(" | ", commands));
        Assert.Equal(1, commands.Count(c => c.StartsWith("USER", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Destination_queues_the_message_when_the_login_is_refused()
    {
        await using var server = new FakeFtpServer(TempDir());
        await using var destination = new FtpDestinationConnector(new FtpDestination
        {
            Name = "partner", Connection = Connection(server) with { Password = "wrong" }, Directory = "/", TimeoutSeconds = 5,
        });

        var result = await destination.SendAsync(Message("1"), CancellationToken.None);

        Assert.False(result.Success);
        Assert.True(result.Retryable);
    }

    [Fact]
    public async Task Source_reads_old_enough_matching_files_oldest_first_and_moves_them()
    {
        var root = TempDir();
        await using var server = new FakeFtpServer(root);
        var outbound = Path.Combine(root, "outbound");
        Directory.CreateDirectory(outbound);
        void Write(string name, string content, int minutesAgo)
        {
            var path = Path.Combine(outbound, name);
            File.WriteAllText(path, content);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(-minutesAgo));
        }
        Write("second.hl7", Samples.Adt(controlId: "S2"), 5);
        Write("first.hl7", Samples.Adt(controlId: "S1"), 10);
        Write("fresh.hl7", Samples.Adt(controlId: "S3"), 0);
        Write("readme.txt", "ignored", 10);
        var source = new FtpSourceConnector(new FtpSource { Connection = Connection(server), Directory = "/outbound", MinAgeSeconds = 60, MoveTo = "/outbound/done" },
            NullLogger.Instance);
        var received = new List<InboundMessage>();

        await source.ReadAsync((m, _) => { received.Add(m); return Task.FromResult<string?>(null); }, CancellationToken.None);

        Assert.Equal(["S1", "S2"], received.Select(m => m.Content.Split('|')[9]));
        Assert.Equal("ftp", received[0].SourceMap["connector"]);
        Assert.Equal("first.hl7", received[0].SourceMap["originalFilename"]);
        Assert.Equal(["first.hl7", "second.hl7"], Directory.GetFiles(Path.Combine(outbound, "done")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(["fresh.hl7", "readme.txt"], Directory.GetFiles(outbound).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Source_deletes_read_files_without_a_move_target_and_keeps_them_when_the_channel_fails()
    {
        var root = TempDir();
        await using var server = new FakeFtpServer(root);
        await File.WriteAllTextAsync(Path.Combine(root, "a.hl7"), Samples.Adt());
        File.SetLastWriteTimeUtc(Path.Combine(root, "a.hl7"), DateTime.UtcNow.AddMinutes(-1));
        var source = new FtpSourceConnector(new FtpSource { Connection = Connection(server), Directory = "/" }, NullLogger.Instance);

        await source.ReadAsync((_, _) => throw new InvalidOperationException("store unavailable"), CancellationToken.None);
        Assert.True(File.Exists(Path.Combine(root, "a.hl7")));

        await source.ReadAsync((_, _) => Task.FromResult<string?>(null), CancellationToken.None);
        Assert.False(File.Exists(Path.Combine(root, "a.hl7")));
    }

    [Fact]
    public async Task Ftp_destination_and_source_work_together_in_the_engine()
    {
        var root = TempDir();
        await using var server = new FakeFtpServer(root);
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("ftp-out", destinations: new FtpDestination { Name = "partner", Connection = Connection(server), Directory = "/drop" }));
        await t.DeployAsync(Samples.Channel("ftp-in", new FtpSource { Connection = Connection(server), Directory = "/drop", PollSeconds = 1, MinAgeSeconds = 0 }, Samples.Capture()));

        var sent = await t.SendAsync("ftp-out", Samples.Adt(controlId: "FE1"));
        Assert.Equal(MessageStatus.Sent, sent.Status);

        MessageSummary? received = null;
        for (var i = 0; i < 100 && received?.Status != MessageStatus.Sent; i++, await Task.Delay(100))
            received = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "ftp-in" }, CancellationToken.None)).Items.FirstOrDefault();
        Assert.Equal(MessageStatus.Sent, received?.Status);
        Assert.Equal("FE1", received!.CorrelationId);
    }

    [Theory]
    [InlineData(FtpSecurity.None, 0, 21)]
    [InlineData(FtpSecurity.Explicit, 0, 21)]
    [InlineData(FtpSecurity.Implicit, 0, 990)]
    [InlineData(FtpSecurity.Implicit, 2990, 2990)]
    public void Default_ports_follow_the_security_mode(FtpSecurity security, int port, int expected) =>
        Assert.Equal(expected, Ftp.PortOf(new FtpConnection { Host = "ftp.north.example", Port = port, Security = security }));

    [Fact]
    public void A_pinned_certificate_fingerprint_matches_with_or_without_colons()
    {
        var der = Encoding.ASCII.GetBytes("not really a certificate, only bytes to hash");
        var hex = Convert.ToHexString(SHA256.HashData(der));
        var colons = string.Join(':', Enumerable.Range(0, 32).Select(i => hex.Substring(i * 2, 2))).ToLowerInvariant();

        Assert.True(Ftp.SameFingerprint(hex, der));
        Assert.True(Ftp.SameFingerprint(colons, der));
        Assert.False(Ftp.SameFingerprint(new string('0', 64), der));
    }
}

/// <summary>Runs against a real FTPS server when SWITCHBOARD_FTPS is set to host:port (explicit TLS, user "north",
/// password "north", writable home directory), for example a vsftpd container with a self-signed certificate.</summary>
public class FtpsLiveTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("SWITCHBOARD_FTPS");

    [Fact]
    public async Task Uploads_and_reads_back_over_explicit_tls()
    {
        if (Server is null) return;
        var parts = Server.Split(':');
        var connection = new FtpConnection
        {
            Host = parts[0], Port = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), Username = "north", Password = "north",
            Security = FtpSecurity.Explicit, TrustAnyCertificate = true,
        };
        var folder = "run" + Guid.NewGuid().ToString("N")[..8];
        await using var destination = new FtpDestinationConnector(new FtpDestination { Name = "d", Connection = connection, Directory = folder });
        var sent = await destination.SendAsync(Outbound.Adt("TLS"), CancellationToken.None);
        Assert.True(sent.Success, sent.Error);

        var source = new FtpSourceConnector(new FtpSource { Connection = connection, Directory = folder, MinAgeSeconds = 0 }, NullLogger.Instance);
        var received = new List<InboundMessage>();
        await source.ReadAsync((m, _) => { received.Add(m); return Task.FromResult<string?>(null); }, CancellationToken.None);
        Assert.Equal(Samples.Adt(controlId: "TLS"), Assert.Single(received).Content);
    }

    [Fact]
    public async Task A_self_signed_certificate_is_refused_unless_trusted()
    {
        if (Server is null) return;
        var parts = Server.Split(':');
        var connection = new FtpConnection
        {
            Host = parts[0], Port = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), Username = "north", Password = "north",
            Security = FtpSecurity.Explicit,
        };
        await using var destination = new FtpDestinationConnector(new FtpDestination { Name = "d", Connection = connection, Directory = "untrusted", TimeoutSeconds = 10 });

        var result = await destination.SendAsync(Outbound.Adt("TLS"), CancellationToken.None);

        Assert.True(result.Retryable);
        Assert.Contains("certificate that is not trusted", result.Error, StringComparison.Ordinal);
    }
}

public class FileTransportValidationTests
{
    private static IReadOnlyList<string> Errors(SourceDefinition source) => ChannelValidator.Validate(Samples.Channel("t", source), []);

    private static IReadOnlyList<string> Errors(DestinationDefinition destination) => ChannelValidator.Validate(Samples.Channel("t", null, destination), []);

    [Fact]
    public void A_complete_ftp_and_s3_channel_is_valid()
    {
        Assert.Empty(Errors(new FtpSource { Connection = new FtpConnection { Host = "ftp.north.example", Username = "north", Password = "${env:FTP_PASSWORD}" }, Directory = "/out", MoveTo = "/out/done" }));
        Assert.Empty(Errors(new FtpDestination { Name = "d", Connection = new FtpConnection { Host = "ftp.north.example", Security = FtpSecurity.Implicit, CertificateFingerprint = new string('a', 64) }, Directory = "in" }));
        Assert.Empty(Errors(new S3Source { Connection = new S3Connection { Bucket = "north-hl7" }, Prefix = "in/", MoveTo = "in/done/" }));
        Assert.Empty(Errors(new S3Destination { Name = "d", Connection = new S3Connection { Bucket = "north.hl7-archive", Region = "eu-central-1", Endpoint = "https://minio.example.org:9000", PathStyle = true, AccessKeyId = "north", SecretAccessKey = "${env:MINIO_SECRET}" } }));
    }

    [Theory]
    [InlineData("", 0, "north", FtpSecurity.None, null, false, "host is required")]
    [InlineData("ftp.north.example", 70000, "north", FtpSecurity.None, null, false, "port must be between")]
    [InlineData("ftp.north.example", 21, "", FtpSecurity.None, null, false, "username is required")]
    [InlineData("ftp.north.example", 21, "north", FtpSecurity.None, null, true, "only apply with explicit or implicit TLS")]
    [InlineData("ftp.north.example", 21, "north", FtpSecurity.Explicit, "SHA256:abc", false, "64 hex digits")]
    public void Ftp_connection_problems_are_reported(string host, int port, string user, FtpSecurity security, string? fingerprint, bool trustAny, string error)
    {
        var errors = Errors(new FtpSource
        {
            Connection = new FtpConnection { Host = host, Port = port, Username = user, Security = security, CertificateFingerprint = fingerprint, TrustAnyCertificate = trustAny },
            Directory = "/out",
        });

        Assert.Contains(errors, e => e.StartsWith("source.connection", StringComparison.Ordinal) && e.Contains(error, StringComparison.Ordinal));
    }

    [Fact]
    public void Ftp_source_cannot_move_files_back_into_the_folder_it_reads()
    {
        Assert.Contains(Errors(new FtpSource { Connection = new FtpConnection { Host = "h" }, Directory = "/out/", MoveTo = "/out" }), e => e.Contains("moveTo must differ", StringComparison.Ordinal));
        Assert.Contains(Errors(new FtpSource { Connection = new FtpConnection { Host = "h" }, Directory = " " }), e => e == "source.directory is required.");
    }

    [Theory]
    [InlineData("North-HL7", null, null, null, null, "bucket: use 3–63")]
    [InlineData("ab", null, null, null, null, "bucket: use 3–63")]
    [InlineData("north..hl7", null, null, null, null, "bucket: use 3–63")]
    [InlineData("north-hl7", "EU West", null, null, null, "is not a region name")]
    [InlineData("north-hl7", null, "ftp://minio.example.org", null, null, "endpoint must be an absolute http(s) URL")]
    [InlineData("north-hl7", null, null, "north", null, "set both accessKeyId and secretAccessKey")]
    [InlineData("north-hl7", null, null, null, "secret", "set both accessKeyId and secretAccessKey")]
    public void S3_connection_problems_are_reported(string bucket, string? region, string? endpoint, string? key, string? secret, string error)
    {
        var errors = Errors(new S3Destination { Name = "d", Connection = new S3Connection { Bucket = bucket, Region = region, Endpoint = endpoint, AccessKeyId = key, SecretAccessKey = secret } });

        Assert.Contains(errors, e => e.StartsWith("destinations[0].connection", StringComparison.Ordinal) && e.Contains(error, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/inbound/", null, "do not start with '/'")]
    [InlineData("in/../out/", null, "'.' and '..' are not folders")]
    [InlineData("in\\adt", null, "use '/' to separate folders")]
    [InlineData("in/", "in", "moveTo must differ from source.prefix")]
    public void S3_prefixes_are_checked(string prefix, string? moveTo, string error) =>
        Assert.Contains(Errors(new S3Source { Connection = new S3Connection { Bucket = "north-hl7" }, Prefix = prefix, MoveTo = moveTo }), e => e.Contains(error, StringComparison.Ordinal));

    [Fact]
    public void S3_destination_needs_a_media_type_and_a_session_token_needs_its_keys()
    {
        Assert.Contains(Errors(new S3Destination { Name = "d", Connection = new S3Connection { Bucket = "north-hl7" }, ContentType = "not a type" }), e => e.Contains("is not a media type", StringComparison.Ordinal));
        Assert.Contains(Errors(new S3Destination { Name = "d", Connection = new S3Connection { Bucket = "north-hl7", SessionToken = "t" } }), e => e.Contains("sessionToken needs", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"\\fileserver\hl7\in")]
    [InlineData("//fileserver/hl7/in")]
    [InlineData("/mnt/hl7/in")]
    public void File_connectors_accept_share_paths(string directory)
    {
        Assert.Empty(Errors(new FileSource { Directory = directory }));
        Assert.Empty(Errors(new FileDestination { Name = "d", Directory = directory }));
    }

    [Fact]
    public void File_names_resolve_inside_a_unc_share_on_windows_and_a_mounted_share_elsewhere()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"\\fileserver\hl7\out\2027\a.hl7", FileDestinationConnector.Resolve(@"\\fileserver\hl7\out", "2027/a.hl7"));
            Assert.Equal(@"\\fileserver\hl7\out\a.hl7", FileDestinationConnector.Resolve(@"\\fileserver\hl7\out\", "a.hl7"));
            Assert.Null(FileDestinationConnector.Resolve(@"\\fileserver\hl7\out", "../secret/a.hl7"));
        }
        else
        {
            Assert.Equal("/mnt/hl7/out/2027/a.hl7", FileDestinationConnector.Resolve("/mnt/hl7/out", "2027/a.hl7"));
            Assert.Null(FileDestinationConnector.Resolve("/mnt/hl7/out", "../secret/a.hl7"));
        }
    }

    [Fact]
    public void Ftp_and_s3_channels_round_trip_through_json()
    {
        var json = """
            {
              "id": "transfers", "name": "Transfers",
              "source": { "type": "ftp", "connection": { "host": "ftp.north.example", "security": "explicit", "passive": false }, "directory": "/out" },
              "destinations": [ { "type": "s3", "name": "archive", "connection": { "bucket": "north-hl7", "pathStyle": true, "endpoint": "https://minio.example.org" }, "prefix": "hl7/" } ]
            }
            """;

        var channel = ChannelJson.Deserialize(json);
        var again = ChannelJson.Deserialize(ChannelJson.Serialize(channel));

        var source = Assert.IsType<FtpSource>(again.Source);
        Assert.Equal((FtpSecurity.Explicit, false, "anonymous"), (source.Connection.Security, source.Connection.Passive, source.Connection.Username));
        var s3 = Assert.IsType<S3Destination>(Assert.Single(again.Destinations));
        Assert.True(s3.Connection.PathStyle);
        Assert.Equal("hl7/", s3.Prefix);
    }
}

internal static class Outbound
{
    /// <summary>An ADT as a destination receives it, outside a running engine.</summary>
    public static OutboundMessage Adt(string controlId)
    {
        var hl7 = Samples.Adt(controlId: controlId);
        var context = new MessageContext(Samples.Channel("out"), 1, MessageContent.Parse(hl7, DataType.Hl7v2, null), new MessageMaps(new(), new()));
        return new OutboundMessage(hl7, context);
    }
}

public class FileTransportRedactionTests
{
    [Theory]
    [InlineData("password", true)]
    [InlineData("secretAccessKey", true)]
    [InlineData("sessionToken", true)]
    [InlineData("accessKeyId", false)]
    [InlineData("certificateFingerprint", false)]
    public void Ftp_and_s3_credentials_are_redacted_for_non_admins(string name, bool secret) => Assert.Equal(secret, SecretRedactor.IsSecretName(name));
}
