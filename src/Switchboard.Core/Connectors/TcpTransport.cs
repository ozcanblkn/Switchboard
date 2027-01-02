using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>How messages are delimited on a TCP connection: MLLP, custom start and end bytes, or none.</summary>
public sealed class TcpFrame
{
    private TcpFrame(TcpFraming framing, byte[] start, byte[] end, int pauseMilliseconds)
    {
        Framing = framing;
        Start = start;
        End = end;
        PauseMilliseconds = pauseMilliseconds;
    }

    public TcpFraming Framing { get; }
    public byte[] Start { get; }
    public byte[] End { get; }
    public int PauseMilliseconds { get; }

    public static readonly TcpFrame Mllp = new(TcpFraming.Mllp, [Hl7.Mllp.StartBlock], [Hl7.Mllp.EndBlock, Hl7.Mllp.CarriageReturn], 0);

    public static TcpFrame Create(TcpFraming framing, string? startBytes, string? endBytes, int pauseMilliseconds) => framing switch
    {
        TcpFraming.Custom => new(framing, ParseHex(startBytes), ParseHex(endBytes), 0),
        TcpFraming.Raw => new(framing, [], [], Math.Max(10, pauseMilliseconds)),
        _ => Mllp,
    };

    public byte[] Wrap(string message, Encoding encoding)
    {
        var payload = encoding.GetBytes(message);
        var framed = new byte[Start.Length + payload.Length + End.Length];
        Start.CopyTo(framed, 0);
        payload.CopyTo(framed, Start.Length);
        End.CopyTo(framed, Start.Length + payload.Length);
        return framed;
    }

    /// <summary>"0B", "1C 0D", "0x02" or "1C:0D"; throws <see cref="FormatException"/> for anything else.</summary>
    public static byte[] ParseHex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var digits = new string([.. text.Replace("0x", "", StringComparison.OrdinalIgnoreCase).Where(c => !char.IsWhiteSpace(c) && c is not (':' or ',' or '-'))]);
        return Convert.FromHexString(digits);
    }
}

/// <summary>
/// Reads framed messages from one connection. It buffers on its own and never cancels a read in progress: a read
/// that outlasts an idle timeout or a raw-mode pause stays pending and delivers its bytes to the next call, so the
/// stream (an <see cref="SslStream"/> in particular) is never left in an undefined state.
/// </summary>
public sealed class TcpReader(Stream stream, TcpFrame frame, Encoding encoding, int maxBytes, CancellationToken connection)
{
    private const int EndOfStream = -1;
    private const int Paused = -2;
    private readonly byte[] _buffer = new byte[8192];
    private int _position;
    private int _length;
    private Task<int>? _pending;

    /// <summary>The next message, or null when the peer closed the connection first.</summary>
    /// <exception cref="OperationCanceledException"><paramref name="idle"/> was cancelled while waiting.</exception>
    /// <exception cref="InvalidDataException">The message exceeds the size limit.</exception>
    public async Task<string?> ReadAsync(CancellationToken idle)
    {
        var message = new MemoryStream();
        if (frame.Framing == TcpFraming.Raw)
        {
            while (true)
            {
                var b = await NextAsync(idle, message.Length > 0).ConfigureAwait(false);
                if (b == EndOfStream || b == Paused) return message.Length > 0 ? encoding.GetString(message.GetBuffer(), 0, (int)message.Length) : null;
                Append(message, b);
            }
        }

        var start = frame.Start;
        var end = frame.End;
        var matched = 0;
        // wait for the start sequence; anything before it is line noise or a keep-alive
        while (matched < start.Length)
        {
            var b = await NextAsync(idle, false).ConfigureAwait(false);
            if (b == EndOfStream) return null;
            matched = b == start[matched] ? matched + 1 : b == start[0] ? 1 : 0;
        }
        while (true)
        {
            var b = await NextAsync(message.Length == 0 && start.Length == 0 ? idle : CancellationToken.None, false).ConfigureAwait(false);
            if (b == EndOfStream) return null;
            // MLLP: a new start block before the end means the previous frame was abandoned
            if (frame.Framing == TcpFraming.Mllp && b == start[0])
            {
                message.SetLength(0);
                continue;
            }
            Append(message, b);
            if (EndsWith(message, end))
                return encoding.GetString(message.GetBuffer(), 0, (int)message.Length - end.Length);
        }
    }

    private void Append(MemoryStream message, int b)
    {
        if (message.Length >= maxBytes + frame.End.Length) throw new InvalidDataException($"Message exceeds {maxBytes} bytes.");
        message.WriteByte((byte)b);
    }

    private static bool EndsWith(MemoryStream message, byte[] end)
    {
        if (message.Length < end.Length) return false;
        var buffer = message.GetBuffer();
        var offset = (int)message.Length - end.Length;
        for (var i = 0; i < end.Length; i++)
            if (buffer[offset + i] != end[i]) return false;
        return true;
    }

    private async ValueTask<int> NextAsync(CancellationToken idle, bool pause)
    {
        if (_position < _length) return _buffer[_position++];
        if (_pending is null)
        {
            _pending = stream.ReadAsync(_buffer.AsMemory(), connection).AsTask();
            // a read still pending when the connection is closed fails with nobody waiting for it
            _ = _pending.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
        if (pause)
        {
            try
            {
                await _pending.WaitAsync(TimeSpan.FromMilliseconds(frame.PauseMilliseconds), connection).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                return Paused;
            }
        }
        else if (idle.CanBeCanceled)
        {
            await _pending.WaitAsync(idle).ConfigureAwait(false);
        }
        var n = await _pending.ConfigureAwait(false);
        _pending = null;
        if (n == 0) return EndOfStream;
        _position = 0;
        _length = n;
        return _buffer[_position++];
    }
}

/// <summary>TLS handshakes for the TCP connectors.</summary>
public static class TcpSecurity
{
    public static X509Certificate2? LoadCertificate(TcpTls tls) =>
        tls.CertificatePath is { Length: > 0 } path
            ? X509CertificateLoader.LoadPkcs12FromFile(path, tls.CertificatePassword is { } p ? Template.ResolveEnvironment(p) : null)
            : null;

    public static async Task<SslStream> AuthenticateAsServerAsync(Stream inner, TcpTls tls, X509Certificate2 certificate, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate,
                ClientCertificateRequired = tls.RequireClientCertificate,
                RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    !tls.RequireClientCertificate || (peer is not null && (errors == SslPolicyErrors.None || Pinned(tls, peer))),
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static async Task<SslStream> AuthenticateAsClientAsync(Stream inner, TcpTls tls, string host, X509Certificate2? certificate, CancellationToken ct)
    {
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = tls.ServerName ?? host,
                ClientCertificates = certificate is null ? null : [certificate],
                RemoteCertificateValidationCallback = (_, peer, _, errors) =>
                    errors == SslPolicyErrors.None || tls.TrustAnyCertificate || (peer is not null && Pinned(tls, peer)),
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch (AuthenticationException ex)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw new AuthenticationException($"TLS with {host} failed: {ex.Message} Install the server's issuer, or pin its certificate in tls.trustedFingerprints.", ex);
        }
        catch
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool Pinned(TcpTls tls, X509Certificate peer)
    {
        var hash = Convert.ToHexString(SHA256.HashData(peer.GetRawCertData()));
        return tls.TrustedFingerprints.Any(f => string.Equals(Ftp.Normalise(f), hash, StringComparison.Ordinal));
    }
}
