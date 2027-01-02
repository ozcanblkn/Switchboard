using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Switchboard.Tests;

/// <summary>A small plain-FTP server over a local directory, passive mode only: enough of RFC 959 and RFC 3659
/// (MLSD, SIZE, MDTM) for the FTP connectors. It records every command so tests can check the order of operations.</summary>
public sealed class FakeFtpServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly List<string> _commands = [];

    public FakeFtpServer(string root, string user = "north", string password = "secret")
    {
        Root = Path.GetFullPath(root);
        User = user;
        Password = password;
        Directory.CreateDirectory(Root);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync();
    }

    public string Root { get; }
    public string User { get; }
    public string Password { get; }
    public int Port { get; }

    public string[] Commands()
    {
        lock (_commands) return [.. _commands];
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                _ = ServeAsync(client);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var reader = new StreamReader(stream, Encoding.UTF8);
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\r\n", AutoFlush = true };
        var cwd = "/";
        var loggedIn = false;
        TcpListener? passive = null;
        string? renameFrom = null;
        var ct = _cts.Token;

        async Task Reply(string line) => await writer.WriteLineAsync(line.AsMemory(), ct);

        async Task<Stream?> DataAsync()
        {
            if (passive is null) return null;
            var data = await passive.AcceptTcpClientAsync(ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), ct);
            passive.Stop();
            passive = null;
            return new DataStream(data);
        }

        try
        {
            await Reply("220 Fake FTP ready");
            while (await reader.ReadLineAsync(ct) is { } line)
            {
                var space = line.IndexOf(' ', StringComparison.Ordinal);
                var verb = (space < 0 ? line : line[..space]).ToUpperInvariant();
                var arg = space < 0 ? "" : line[(space + 1)..];
                lock (_commands) _commands.Add(verb == "PASS" ? "PASS ***" : line);

                if (!loggedIn && verb is not ("USER" or "PASS" or "QUIT" or "FEAT" or "SYST" or "OPTS"))
                {
                    await Reply("530 Please log in");
                    continue;
                }
                var path = Resolve(cwd, arg);
                var local = Local(path);
                switch (verb)
                {
                    case "USER": await Reply(arg == User ? "331 Password required" : "530 Unknown user"); break;
                    case "PASS":
                        loggedIn = arg == Password;
                        await Reply(loggedIn ? "230 Logged in" : "530 Login incorrect");
                        break;
                    case "SYST": await Reply("215 UNIX Type: L8"); break;
                    case "FEAT":
                        await Reply("211-Features:");
                        await Reply(" MLST type*;size*;modify*;");
                        await Reply(" SIZE");
                        await Reply(" MDTM");
                        await Reply(" EPSV");
                        await Reply(" UTF8");
                        await Reply("211 End");
                        break;
                    case "OPTS": await Reply("200 OK"); break;
                    case "TYPE": await Reply("200 Type set"); break;
                    case "NOOP": await Reply("200 OK"); break;
                    case "PWD": await Reply($"257 \"{cwd}\" is the current directory"); break;
                    case "CWD":
                        if (Directory.Exists(local))
                        {
                            cwd = path;
                            await Reply("250 OK");
                        }
                        else await Reply("550 No such directory");
                        break;
                    case "EPSV" or "PASV":
                        passive?.Stop();
                        passive = new TcpListener(IPAddress.Loopback, 0);
                        passive.Start();
                        var port = ((IPEndPoint)passive.LocalEndpoint).Port;
                        await Reply(verb == "EPSV"
                            ? $"229 Entering Extended Passive Mode (|||{port}|)"
                            : $"227 Entering Passive Mode (127,0,0,1,{port / 256},{port % 256})");
                        break;
                    case "MLSD":
                    {
                        var dir = arg.Length == 0 ? Local(cwd) : local;
                        if (!Directory.Exists(dir))
                        {
                            await Reply("550 No such directory");
                            break;
                        }
                        await Reply("150 Listing");
                        await using (var data = await DataAsync())
                        {
                            var sb = new StringBuilder();
                            foreach (var d in new DirectoryInfo(dir).EnumerateDirectories())
                                sb.Append(CultureInfo.InvariantCulture, $"type=dir;modify={d.LastWriteTimeUtc:yyyyMMddHHmmss}; {d.Name}\r\n");
                            foreach (var f in new DirectoryInfo(dir).EnumerateFiles())
                                sb.Append(CultureInfo.InvariantCulture, $"type=file;size={f.Length};modify={f.LastWriteTimeUtc:yyyyMMddHHmmss}; {f.Name}\r\n");
                            await data!.WriteAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct);
                        }
                        await Reply("226 Done");
                        break;
                    }
                    case "SIZE":
                        await Reply(File.Exists(local) ? $"213 {new FileInfo(local).Length}" : "550 No such file");
                        break;
                    case "MDTM":
                        await Reply(File.Exists(local) ? $"213 {File.GetLastWriteTimeUtc(local):yyyyMMddHHmmss}" : "550 No such file");
                        break;
                    case "RETR":
                        if (!File.Exists(local))
                        {
                            await Reply("550 No such file");
                            break;
                        }
                        await Reply("150 Sending");
                        await using (var data = await DataAsync())
                            await data!.WriteAsync(await File.ReadAllBytesAsync(local, ct), ct);
                        await Reply("226 Done");
                        break;
                    case "STOR":
                        if (!Directory.Exists(Path.GetDirectoryName(local)))
                        {
                            await Reply("553 No such directory");
                            break;
                        }
                        await Reply("150 Receiving");
                        await using (var data = await DataAsync())
                        await using (var file = File.Create(local))
                            await data!.CopyToAsync(file, ct);
                        await Reply("226 Stored");
                        break;
                    case "DELE":
                        if (File.Exists(local))
                        {
                            File.Delete(local);
                            await Reply("250 Deleted");
                        }
                        else await Reply("550 No such file");
                        break;
                    case "MKD":
                        if (Directory.Exists(local)) await Reply("550 Exists");
                        else
                        {
                            Directory.CreateDirectory(local);
                            await Reply($"257 \"{path}\" created");
                        }
                        break;
                    case "RNFR":
                        renameFrom = File.Exists(local) ? local : null;
                        await Reply(renameFrom is null ? "550 No such file" : "350 Ready");
                        break;
                    case "RNTO":
                        // like IIS: refuse to replace an existing file, so the connector has to clear the way
                        if (renameFrom is null || File.Exists(local)) await Reply("550 Cannot rename");
                        else
                        {
                            File.Move(renameFrom, local);
                            await Reply("250 Renamed");
                        }
                        renameFrom = null;
                        break;
                    case "QUIT":
                        await Reply("221 Bye");
                        return;
                    default:
                        await Reply("502 Not implemented");
                        break;
                }
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException or TimeoutException)
        {
        }
        finally
        {
            passive?.Stop();
        }
    }

    private static string Resolve(string cwd, string arg)
    {
        if (arg.Length == 0) return cwd;
        var combined = arg.StartsWith('/') ? arg : cwd.TrimEnd('/') + "/" + arg;
        var parts = new List<string>();
        foreach (var part in combined.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..")
            {
                if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                continue;
            }
            parts.Add(part);
        }
        return "/" + string.Join('/', parts);
    }

    private string Local(string path) => Path.Combine(Root, path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        _listener.Stop();
        await _loop;
        _cts.Dispose();
    }

    /// <summary>The data connection's stream, closing the connection with it.</summary>
    private sealed class DataStream(TcpClient client) : Stream
    {
        private readonly NetworkStream _inner = client.GetStream();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _inner.ReadAsync(buffer, cancellationToken);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _inner.WriteAsync(buffer, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                client.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
