using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>An e-mail to send: used by the SMTP destination and by alerts.</summary>
public sealed record MailMessage(string From, IReadOnlyList<string> To, IReadOnlyList<string> Cc, string Subject, string Body,
    string? AttachmentName = null, string? Attachment = null);

/// <summary>SMTP server settings shared by destinations and alerts.</summary>
public sealed record MailServer(string Host, int Port, SmtpSecurity Security, string? Username, string? Password, int TimeoutSeconds = 30);

public static class Mailer
{
    public static async Task SendAsync(MailServer server, MailMessage mail, CancellationToken ct)
    {
        var message = new MimeMessage { Subject = mail.Subject };
        message.From.Add(MailboxAddress.Parse(mail.From));
        foreach (var to in mail.To) message.To.Add(MailboxAddress.Parse(to));
        foreach (var cc in mail.Cc) message.Cc.Add(MailboxAddress.Parse(cc));
        var body = new BodyBuilder { TextBody = mail.Body };
        if (mail.Attachment is not null)
            body.Attachments.Add(mail.AttachmentName ?? "message.txt", Encoding.UTF8.GetBytes(mail.Attachment), new ContentType("text", "plain") { Charset = "utf-8" });
        message.Body = body.ToMessageBody();

        using var client = new SmtpClient { Timeout = server.TimeoutSeconds * 1000 };
        var security = server.Security switch
        {
            SmtpSecurity.StartTls => SecureSocketOptions.StartTls,
            SmtpSecurity.SslOnConnect => SecureSocketOptions.SslOnConnect,
            SmtpSecurity.None => SecureSocketOptions.None,
            _ => SecureSocketOptions.Auto,
        };
        await client.ConnectAsync(server.Host, server.Port, security, ct).ConfigureAwait(false);
        if (server.Username is { Length: > 0 } user)
            await client.AuthenticateAsync(user, Template.ResolveEnvironment(server.Password ?? ""), ct).ConfigureAwait(false);
        await client.SendAsync(message, ct).ConfigureAwait(false);
        await client.DisconnectAsync(quit: true, ct).ConfigureAwait(false);
    }

    public static IReadOnlyList<string> Addresses(string? list) =>
        list is null ? [] : [.. list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}

/// <summary>Sends each message by e-mail. A 5xx reply to a recipient or the message is permanent; connection,
/// TLS, authentication and 4xx problems are retried.</summary>
public sealed class SmtpDestinationConnector(SmtpDestination settings) : IDestinationConnector
{
    public string Endpoint => $"SMTP {settings.Host}:{settings.Port} to {settings.To}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var ctx = message.Context;
        var to = Mailer.Addresses(Template.Render(settings.To, ctx));
        if (to.Count == 0) return SendResult.Permanent("No recipient: 'to' rendered empty.");
        // HL7 separates segments with CR only; mail clients need CRLF to show one segment per line
        var content = message.Content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Replace("\n", "\r\n", StringComparison.Ordinal);
        var mail = new MailMessage(
            Template.Render(settings.From, ctx), to, Mailer.Addresses(settings.Cc is null ? null : Template.Render(settings.Cc, ctx)),
            Template.Render(settings.Subject, ctx),
            settings.Body is null ? content : Template.Render(settings.Body, ctx),
            settings.AttachMessage ? Template.Render(settings.AttachmentName, ctx) : null,
            settings.AttachMessage ? message.Content : null);
        var server = new MailServer(settings.Host, settings.Port, settings.Security, settings.Username, settings.Password, settings.TimeoutSeconds);
        try
        {
            await Mailer.SendAsync(server, mail, ct).ConfigureAwait(false);
            return SendResult.Ok($"Sent to {string.Join(", ", to)}");
        }
        catch (SmtpCommandException ex) when ((int)ex.StatusCode >= 500)
        {
            return SendResult.Permanent($"SMTP {(int)ex.StatusCode}: {ex.Message}");
        }
        catch (ParseException ex)
        {
            return SendResult.Permanent($"Invalid address: {ex.Message}");
        }
        catch (Exception ex) when (ex is SmtpCommandException or SmtpProtocolException or AuthenticationException or SslHandshakeException
                                       or ServiceNotConnectedException or SocketException or IOException or TimeoutException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return SendResult.Transient(ex.Message);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
