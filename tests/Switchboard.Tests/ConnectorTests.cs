using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Data.Sqlite;
using Switchboard.Channels;
using Switchboard.Storage;

namespace Switchboard.Tests;

public class DatabaseConnectorTests
{
    private static async Task ExecAsync(string cs, string sql)
    {
        await using var c = new SqliteConnection(cs);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(string cs, string sql)
    {
        await using var c = new SqliteConnection(cs);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    private static string Database(TestEngine t) => $"Data Source={Path.Combine(t.Directory, "interface.db")};Pooling=False";

    [Fact]
    public async Task Database_reader_turns_rows_into_messages_and_marks_them_processed()
    {
        await using var t = await TestEngine.CreateAsync();
        var cs = Database(t);
        await ExecAsync(cs, "CREATE TABLE outbox (id INTEGER PRIMARY KEY, hl7 TEXT NOT NULL, processed INTEGER NOT NULL DEFAULT 0);");
        await ExecAsync(cs, $"INSERT INTO outbox (hl7) VALUES ('{Samples.Adt(controlId: "DB1")}'), ('{Samples.Adt(controlId: "DB2")}');");

        await t.DeployAsync(Samples.Channel("db-in", new DatabaseSource
        {
            Driver = DatabaseDriver.Sqlite,
            ConnectionString = cs,
            Query = "SELECT id, hl7 FROM outbox WHERE processed = 0 ORDER BY id",
            MessageColumn = "hl7",
            AfterRead = "UPDATE outbox SET processed = 1 WHERE id = @id",
            PollSeconds = 1,
        }, Samples.Capture()));

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (Convert.ToInt64(await ScalarAsync(cs, "SELECT COUNT(*) FROM outbox WHERE processed = 1")) < 2 && DateTime.UtcNow < deadline) await Task.Delay(100);

        var page = await t.Store.SearchAsync(new MessageQuery { ChannelId = "db-in" }, CancellationToken.None);
        Assert.Equal(["DB2", "DB1"], page.Items.Select(m => m.CorrelationId));
        Assert.Equal(2L, await ScalarAsync(cs, "SELECT COUNT(*) FROM outbox WHERE processed = 1"));
        var detail = await t.Store.GetAsync(page.Items[1].Id, CancellationToken.None);
        Assert.Equal("database", detail!.SourceMap["connector"]?.ToString());
    }

    [Fact]
    public async Task Without_a_message_column_each_row_becomes_a_json_object()
    {
        await using var t = await TestEngine.CreateAsync();
        var cs = Database(t);
        await ExecAsync(cs, "CREATE TABLE orders (id INTEGER PRIMARY KEY, mrn TEXT, test TEXT, done INTEGER DEFAULT 0); INSERT INTO orders (mrn, test) VALUES ('MRN7', 'CBC');");

        await t.DeployAsync(Samples.Channel("db-json", new DatabaseSource
        {
            Driver = DatabaseDriver.Sqlite, ConnectionString = cs, PollSeconds = 1,
            Query = "SELECT id, mrn, test FROM orders WHERE done = 0", AfterRead = "UPDATE orders SET done = 1 WHERE id = @id",
        }, Samples.Capture()) with
        {
            DataType = DataType.Json,
            Transformer = [new ToMapStep { Key = "mrn", Field = "mrn" }],
        });

        MessageSummary? message = null;
        for (var i = 0; i < 100 && message?.Status != MessageStatus.Sent; i++, await Task.Delay(100))
            message = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "db-json" }, CancellationToken.None)).Items.FirstOrDefault();

        var detail = await t.Store.GetAsync(message!.Id, CancellationToken.None);
        Assert.Equal("MRN7", detail!.ChannelMap["mrn"]?.ToString());
        Assert.Contains("\"test\":\"CBC\"", detail.Raw);
    }

    [Fact]
    public async Task Database_writer_uses_parameters_and_classifies_failures()
    {
        await using var t = await TestEngine.CreateAsync();
        var cs = Database(t);
        await ExecAsync(cs, "CREATE TABLE admissions (control_id TEXT PRIMARY KEY, mrn TEXT NOT NULL, name TEXT, message TEXT);");

        await t.DeployAsync(Samples.Channel("db-out", destinations: new DatabaseDestination
        {
            Name = "warehouse",
            Driver = DatabaseDriver.Sqlite,
            ConnectionString = cs,
            Statement = "INSERT INTO admissions (control_id, mrn, name, message) VALUES (@id, @mrn, @name, @message)",
            Parameters = new Dictionary<string, string> { ["id"] = "${MSH-10}", ["mrn"] = "${PID-3.1}", ["name"] = "${PID-5.1}" },
        }));

        // a name with a quote in it would break SQL built by string concatenation
        var ok = await t.SendAsync("db-out", Samples.Adt(controlId: "W1", name: "O'Brien^Sean"));
        Assert.Equal(MessageStatus.Sent, ok.Status);
        Assert.Equal("O'Brien", await ScalarAsync(cs, "SELECT name FROM admissions WHERE control_id = 'W1'"));
        Assert.StartsWith("MSH|", (string)(await ScalarAsync(cs, "SELECT message FROM admissions WHERE control_id = 'W1'"))!);

        // the same control id again violates the primary key: the statement is wrong for this message, retrying will not help
        var duplicate = await t.SendAsync("db-out", Samples.Adt(controlId: "W1"));
        Assert.Equal(MessageStatus.Error, duplicate.Status);
        Assert.Equal(0, await t.Store.QueueDepthAsync("db-out", "warehouse", CancellationToken.None));
    }

    [Fact]
    public async Task An_unreachable_database_queues_the_message()
    {
        await using var t = await TestEngine.CreateAsync();
        var missing = Path.Combine(t.Directory, "no-such-dir", "x.db");
        await t.DeployAsync(Samples.Channel("db-down", destinations: new DatabaseDestination
        {
            Name = "warehouse", Driver = DatabaseDriver.Sqlite, ConnectionString = $"Data Source={missing};Mode=ReadWrite",
            Statement = "INSERT INTO t VALUES (@message)",
        }));

        var r = await t.SendAsync("db-down", Samples.Adt());

        Assert.Equal(MessageStatus.Queued, r.Status);
    }

    [Fact]
    public void Connection_strings_are_described_without_credentials()
    {
        var d = new DatabaseDestination { Name = "x", Driver = DatabaseDriver.SqlServer, Statement = "x", ConnectionString = "Server=sql01;Database=Integration;User Id=sb;Password=secret" };
        var text = Connectors.ConnectorFactory.DescribeDestination(d);
        Assert.Equal("Database sqlserver sql01/Integration", text);
        Assert.DoesNotContain("secret", text);
    }

    [Fact]
    public async Task A_mysql_destination_that_cannot_connect_is_queued_and_described_without_credentials()
    {
        await using var t = await TestEngine.CreateAsync();
        var d = new DatabaseDestination
        {
            Name = "warehouse", Driver = DatabaseDriver.MySql,
            ConnectionString = $"Server=127.0.0.1;Port={TestEngine.FreePort()};Database=north;User ID=sb;Password=secret;Connection Timeout=2",
            Statement = "INSERT INTO admissions (control_id) VALUES (@id)",
            Parameters = new Dictionary<string, string> { ["id"] = "${MSH-10}" },
        };
        await t.DeployAsync(Samples.Channel("mysql-down", destinations: d));

        var r = await t.SendAsync("mysql-down", Samples.Adt());

        Assert.Equal(MessageStatus.Queued, r.Status);
        Assert.Equal("Database mysql 127.0.0.1/north", Connectors.ConnectorFactory.DescribeDestination(d));
    }
}

public class SmtpConnectorTests
{
    [Fact]
    public async Task Smtp_destination_sends_a_templated_mail_with_the_message_attached()
    {
        await using var smtp = new FakeSmtpServer();
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("mail", destinations: new SmtpDestination
        {
            Name = "ward-clerk",
            Host = "127.0.0.1", Port = smtp.Port, Security = SmtpSecurity.None,
            From = "switchboard@hospital.test", To = "clerk@hospital.test, ${PV1-3.1}@hospital.test",
            Subject = "Admission ${PID-5.1} (${MSH-10})",
            Body = "Patient ${PID-3.1} admitted to ${PV1-3.1}.",
            AttachMessage = true, AttachmentName = "${MSH-10}.hl7",
        }));

        var r = await t.SendAsync("mail", Samples.Adt(controlId: "M1", ward: "ICU"));

        Assert.Equal(MessageStatus.Sent, r.Status);
        var mail = Assert.Single(smtp.Messages);
        Assert.Equal(["<clerk@hospital.test>", "<ICU@hospital.test>"], mail.Recipients);
        Assert.Contains("Subject: Admission Doe (M1)", mail.Data);
        Assert.Contains("Patient MRN1 admitted to ICU.", mail.Data);
        Assert.Contains("M1.hl7", mail.Data);
    }

    [Fact]
    public async Task A_rejected_recipient_is_a_permanent_failure_and_a_down_server_is_retried()
    {
        await using var smtp = new FakeSmtpServer { Reject = "nobody@hospital.test" };
        await using var t = await TestEngine.CreateAsync();
        var down = TestEngine.FreePort();
        await t.DeployAsync(Samples.Channel("mail-fail", destinations:
        [
            new SmtpDestination { Name = "rejected", Host = "127.0.0.1", Port = smtp.Port, Security = SmtpSecurity.None, From = "sb@hospital.test", To = "nobody@hospital.test" },
            new SmtpDestination { Name = "down", Host = "127.0.0.1", Port = down, Security = SmtpSecurity.None, From = "sb@hospital.test", To = "a@hospital.test", TimeoutSeconds = 2 },
        ]));

        var r = await t.SendAsync("mail-fail", Samples.Adt());

        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Equal(MessageStatus.Error, d!.Destinations.Single(x => x.Name == "rejected").Status);
        Assert.Contains("550", d.Destinations.Single(x => x.Name == "rejected").Error);
        Assert.Equal(MessageStatus.Queued, d.Destinations.Single(x => x.Name == "down").Status);
    }
}

/// <summary>Just enough SMTP to accept mail from MailKit without TLS or authentication.</summary>
public sealed class FakeSmtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public FakeSmtpServer()
    {
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync();
    }

    public int Port { get; }

    public string? Reject { get; init; }

    public List<(List<string> Recipients, string Data)> Messages { get; } = [];

    private async Task AcceptAsync()
    {
        try
        {
            while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync(_cts.Token));
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            await using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 fake ESMTP");
            var recipients = new List<string>();
            try
            {
                while (await reader.ReadLineAsync(_cts.Token) is { } line)
                {
                    var verb = line.Split(' ', 2)[0].ToUpperInvariant();
                    switch (verb)
                    {
                        case "EHLO" or "HELO": await writer.WriteLineAsync("250 fake"); break;
                        case "MAIL": recipients.Clear(); await writer.WriteLineAsync("250 OK"); break;
                        case "RCPT":
                            var address = line[(line.IndexOf(':') + 1)..].Trim();
                            if (Reject is not null && address.Contains(Reject, StringComparison.OrdinalIgnoreCase)) await writer.WriteLineAsync("550 5.1.1 No such user");
                            else { recipients.Add(address); await writer.WriteLineAsync("250 OK"); }
                            break;
                        case "DATA":
                            await writer.WriteLineAsync("354 End with .");
                            var data = new StringBuilder();
                            while (await reader.ReadLineAsync(_cts.Token) is { } l && l != ".") data.AppendLine(l);
                            lock (Messages) Messages.Add(([.. recipients], data.ToString()));
                            await writer.WriteLineAsync("250 queued");
                            break;
                        case "QUIT": await writer.WriteLineAsync("221 bye"); return;
                        default: await writer.WriteLineAsync("250 OK"); break;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
    }
}

/// <summary>Runs against a real SFTP server when SWITCHBOARD_SFTP is set to host:port (user "sb", password "sb",
/// with a writable "upload" directory), for example: docker run -p 2222:22 atmoz/sftp sb:sb:::upload</summary>
public class SftpConnectorTests
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("SWITCHBOARD_SFTP");

    private static SftpConnection Connection(bool trust = true)
    {
        var parts = Server!.Split(':');
        return new SftpConnection { Host = parts[0], Port = int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), Username = "sb", Password = "sb", TrustAnyHostKey = trust };
    }

    [Fact]
    public async Task Sftp_destination_uploads_and_sftp_source_reads_it_back()
    {
        if (Server is null) return;
        await using var t = await TestEngine.CreateAsync();
        var folder = "upload/" + Guid.NewGuid().ToString("N")[..8];
        await t.DeployAsync(Samples.Channel("sftp-out", destinations: new SftpDestination
        {
            Name = "partner", Connection = Connection(), Directory = folder, FileName = "${date:yyyyMMdd}/${MSH-10}.hl7",
        }));
        await t.DeployAsync(Samples.Channel("sftp-in", new SftpSource
        {
            Connection = Connection(), Directory = folder + "/" + DateTime.Now.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture),
            PollSeconds = 1, MinAgeSeconds = 0, MoveTo = folder + "/done",
        }, Samples.Capture()));

        var sent = await t.SendAsync("sftp-out", Samples.Adt(controlId: "SF1"));
        Assert.Equal(MessageStatus.Sent, sent.Status);

        MessageSummary? received = null;
        for (var i = 0; i < 100 && received?.Status != MessageStatus.Sent; i++, await Task.Delay(100))
            received = (await t.Store.SearchAsync(new MessageQuery { ChannelId = "sftp-in" }, CancellationToken.None)).Items.FirstOrDefault();
        Assert.Equal(MessageStatus.Sent, received?.Status);
        Assert.Equal("SF1", received!.CorrelationId);
    }

    [Fact]
    public async Task An_unknown_host_key_is_refused_and_named()
    {
        if (Server is null) return;
        await using var t = await TestEngine.CreateAsync();
        await t.DeployAsync(Samples.Channel("sftp-key", destinations: new SftpDestination { Name = "partner", Connection = Connection(trust: false), Directory = "upload" }));

        var r = await t.SendAsync("sftp-key", Samples.Adt());

        var d = await t.Store.GetAsync(r.MessageId, CancellationToken.None);
        Assert.Equal(MessageStatus.Queued, r.Status);
        Assert.Contains("presented host key SHA256:", d!.Destinations[0].Error);
    }
}
