using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Hl7;
using Switchboard.Storage;

namespace Switchboard.Tests;

/// <summary>Custom and raw framing, client mode, TLS and ACK control id checks on the TCP connectors.</summary>
public sealed class TcpTransportTests
{
    [Theory]
    [InlineData(TcpFraming.Custom, "02", "03")]
    [InlineData(TcpFraming.Custom, null, "0A")]
    [InlineData(TcpFraming.Raw, null, null)]
    public async Task A_sender_and_a_listener_with_the_same_framing_exchange_a_message_and_its_ack(TcpFraming framing, string? start, string? end)
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("listener", new MllpSource { Port = port, Host = "127.0.0.1", Framing = framing, StartBytes = start, EndBytes = end, RawPauseMilliseconds = 200 },
            Samples.Capture("copy")));
        await t.DeployAsync(Samples.Channel("sender", null, new MllpDestination
        {
            Name = "out", Host = "127.0.0.1", Port = port, Framing = framing, StartBytes = start, EndBytes = end, RawPauseMilliseconds = 200, ValidateControlId = true,
        }));

        // one message per line cannot carry HL7's carriage returns as separators and newlines at once; use one segment
        var message = end == "0A" ? "MSH|^~\\&|HIS|NORTH|EMR|NORTH|20270101120000||ADT^A01|L1|P|2.5" : Samples.Adt(controlId: "F1");
        var r = await t.SendAsync("sender", message);

        Assert.Equal(MessageStatus.Sent, r.Status);
        var received = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "listener" }, CancellationToken.None)).Items;
        Assert.Equal(message.TrimEnd('\r'), (await t.Store.GetAsync(Assert.Single(received).Id, CancellationToken.None))!.Raw!.TrimEnd('\r'));
    }

    [Fact]
    public async Task A_raw_listener_takes_everything_until_the_sender_closes()
    {
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("raw-in", new MllpSource { Port = port, Host = "127.0.0.1", Framing = TcpFraming.Raw, RawPauseMilliseconds = 5000 }, Samples.Capture("copy"))
            with { DataType = DataType.Raw });

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        var stream = client.GetStream();
        await stream.WriteAsync("first part "u8.ToArray());
        await stream.WriteAsync("and the rest"u8.ToArray());
        client.Client.Shutdown(SocketShutdown.Send);
        var reply = await new StreamReader(stream).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("OK", reply);
        var stored = Assert.Single((await t.Store.SearchAsync(new MessageQuery { ChannelId = "raw-in" }, CancellationToken.None)).Items);
        Assert.Equal("first part and the rest", (await t.Store.GetAsync(stored.Id, CancellationToken.None))!.Raw);
    }

    [Fact]
    public async Task A_client_mode_source_connects_out_reads_messages_and_answers_with_acks()
    {
        using var remote = new TcpListener(IPAddress.Loopback, 0);
        remote.Start();
        var port = ((IPEndPoint)remote.LocalEndpoint).Port;
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("pull", new MllpSource { Port = port, Host = "127.0.0.1", Mode = TcpMode.Client, ReconnectSeconds = 1 }, Samples.Capture("copy")));

        using var connection = await remote.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var stream = connection.GetStream();
        await stream.WriteAsync(Mllp.Frame(Samples.Adt(controlId: "C7"), Encoding.UTF8));
        var ack = await Mllp.ReadAsync(stream, Encoding.UTF8, 1 << 20, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(("AA", "C7"), (Hl7Message.Parse(ack!).Get("MSA-1"), Hl7Message.Parse(ack!).Get("MSA-2")));
        Assert.Equal("MLLP client to 127.0.0.1:" + port, t.Engine.Find("pull")!.SourceEndpoint);
    }

    [Fact]
    public async Task Mutual_tls_admits_only_a_client_with_the_pinned_certificate()
    {
        using var dir = new TempDirectory();
        var (serverPfx, serverFp) = Certificate(dir, "server");
        var (clientPfx, clientFp) = Certificate(dir, "client");
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("tls-in", new MllpSource
        {
            Port = port, Host = "127.0.0.1",
            Tls = new TcpTls { CertificatePath = serverPfx, CertificatePassword = "pw", RequireClientCertificate = true, TrustedFingerprints = [clientFp] },
        }, Samples.Capture("copy")));
        var withCertificate = new MllpDestination
        {
            Name = "out", Host = "127.0.0.1", Port = port, TimeoutSeconds = 5,
            Tls = new TcpTls { TrustedFingerprints = [serverFp], CertificatePath = clientPfx, CertificatePassword = "pw" },
        };
        await t.DeployAsync(Samples.Channel("tls-out", null, withCertificate));
        await t.DeployAsync(Samples.Channel("tls-anonymous", null, withCertificate with { Tls = new TcpTls { TrustedFingerprints = [serverFp] } }));
        await t.DeployAsync(Samples.Channel("tls-unpinned", null, withCertificate with { Tls = new TcpTls { CertificatePath = clientPfx, CertificatePassword = "pw" } }));

        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("tls-out", Samples.Adt(controlId: "T1"))).Status);
        Assert.Equal("MLLP/TLS 127.0.0.1:" + port, t.Engine.Find("tls-out")!.Destinations[0].Endpoint);

        // no client certificate: the listener ends the handshake
        Assert.Equal(MessageStatus.Queued, (await t.SendAsync("tls-anonymous", Samples.Adt(controlId: "T2"))).Status);
        // a self-signed server certificate that is neither trusted nor pinned
        var unpinned = await t.SendAsync("tls-unpinned", Samples.Adt(controlId: "T3"));
        Assert.Equal(MessageStatus.Queued, unpinned.Status);
        Assert.Contains("tls.trustedFingerprints", (await t.Store.GetAsync(unpinned.MessageId, CancellationToken.None))!.Destinations[0].Error, StringComparison.Ordinal);

        var stored = Assert.Single((await t.Store.SearchAsync(new MessageQuery { ChannelId = "tls-in" }, CancellationToken.None)).Items);
        var detail = await t.Store.GetAsync(stored.Id, CancellationToken.None);
        Assert.Equal("CN=client.north.example", detail!.SourceMap["clientCertificate"]?.ToString());
    }

    [Fact]
    public async Task An_ack_for_another_control_id_is_refused_when_control_ids_are_checked()
    {
        await using var receiver = new FakeReceiver();
        await using var t = await TestEngine.CreateAsync();
        var port = TestEngine.FreePort();
        using var liar = new TcpListener(IPAddress.Loopback, port);
        liar.Start();
        _ = Task.Run(async () =>
        {
            using var c = await liar.AcceptTcpClientAsync();
            var s = c.GetStream();
            while (await Mllp.ReadAsync(s, Encoding.UTF8, 1 << 20, CancellationToken.None) is { } text)
            {
                var ack = Acknowledgement.Create(Hl7Message.Parse(Samples.Adt(controlId: "SOMETHING-ELSE")), AckCode.Accept);
                await s.WriteAsync(Mllp.Frame(ack.ToString(), Encoding.UTF8));
            }
        });
        await t.DeployAsync(Samples.Channel("checked", null, new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = port, ValidateControlId = true }));
        await t.DeployAsync(Samples.Channel("unchecked", null, new MllpDestination { Name = "emr", Host = "127.0.0.1", Port = receiver.Port }));

        var r = await t.SendAsync("checked", Samples.Adt(controlId: "X1"));

        Assert.Equal(MessageStatus.Queued, r.Status);
        Assert.Contains("is for control id 'SOMETHING-ELSE', not 'X1'", (await t.Store.GetAsync(r.MessageId, CancellationToken.None))!.Destinations[0].Error, StringComparison.Ordinal);
        Assert.Equal(MessageStatus.Sent, (await t.SendAsync("unchecked", Samples.Adt(controlId: "X2"))).Status);
    }

    [Fact]
    public void Validation_covers_framing_client_mode_and_tls()
    {
        IReadOnlyList<string> Source(MllpSource s) => ChannelValidator.Validate(Samples.Channel("t", s), []);
        IReadOnlyList<string> Destination(MllpDestination d) => ChannelValidator.Validate(Samples.Channel("t", null, d), []);
        var listener = new MllpSource { Port = 7001 };
        var sender = new MllpDestination { Name = "out", Host = "emr.north.example", Port = 7002 };

        Assert.Empty(Source(listener with { Framing = TcpFraming.Custom, StartBytes = "0x02", EndBytes = "03" }));
        Assert.Contains(Source(listener with { Framing = TcpFraming.Custom, StartBytes = "02" }), e => e.Contains("endBytes is required", StringComparison.Ordinal));
        Assert.Contains(Source(listener with { Framing = TcpFraming.Custom, EndBytes = "zz" }), e => e.Contains("is not hex", StringComparison.Ordinal));
        Assert.Contains(Source(listener with { EndBytes = "03" }), e => e.Contains("only apply with custom framing", StringComparison.Ordinal));
        Assert.Contains(Source(listener with { Mode = TcpMode.Client }), e => e.Contains("set the host to connect to", StringComparison.Ordinal));
        Assert.Contains(Source(listener with { Tls = new TcpTls() }), e => e.Contains("certificatePath is required", StringComparison.Ordinal));
        Assert.Contains(Source(listener with { Tls = new TcpTls { CertificatePath = "x.pfx", TrustedFingerprints = ["AB"] } }), e => e.Contains("must be a SHA-256 hash", StringComparison.Ordinal));
        Assert.Contains(Destination(sender with { ValidateControlId = true, RequireAck = false }), e => e.Contains("validateControlId needs requireAck", StringComparison.Ordinal));
        Assert.Contains(Destination(sender with { Tls = new TcpTls { RequireClientCertificate = true } }), e => e.Contains("only applies to a listener", StringComparison.Ordinal));
        Assert.Contains(Destination(sender with { Framing = TcpFraming.Raw, RawPauseMilliseconds = 1 }), e => e.Contains("rawPauseMilliseconds", StringComparison.Ordinal));

        // a client-mode source does not occupy its port
        var client = Samples.Channel("a", new MllpSource { Port = 7001, Host = "hub.north.example", Mode = TcpMode.Client });
        Assert.Empty(ChannelValidator.Validate(Samples.Channel("b", listener), [client]));
    }

    private static (string Path, string Fingerprint) Certificate(TempDirectory dir, string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest($"CN={name}.north.example", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1"), new Oid("1.3.6.1.5.5.7.3.2")], false));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var path = Path.Combine(dir.Path, name + ".pfx");
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pfx, "pw"));
        return (path, Convert.ToHexString(SHA256.HashData(certificate.RawData)));
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("switchboard-tcp-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
