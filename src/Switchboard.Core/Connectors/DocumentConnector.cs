using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Connectors;

/// <summary>Writes each message as a PDF, HTML or text file, under a temporary name first and then renamed.</summary>
public sealed partial class DocumentDestinationConnector(DocumentDestination settings) : IDestinationConnector
{
    private static readonly char[] Invalid = [.. Path.GetInvalidFileNameChars().Where(c => c is not ('/' or '\\'))];

    public string Endpoint => Describe(settings);

    public static string Describe(DocumentDestination d) =>
        $"{d.Format.ToString().ToUpperInvariant()} {d.Directory.TrimEnd('/', '\\')}/{d.FileName}";

    public async Task<SendResult> SendAsync(OutboundMessage message, CancellationToken ct)
    {
        var name = Template.Render(settings.FileName, message.Context, v => new string([.. v.Select(c => Invalid.Contains(c) || c is '/' or '\\' ? '_' : c)]));
        if (FileDestinationConnector.Resolve(settings.Directory, name) is not { } path) return SendResult.Permanent($"File name '{name}' leaves the target directory.");
        byte[] bytes;
        try
        {
            bytes = Render(settings, message);
        }
        catch (RegexMatchTimeoutException)
        {
            return SendResult.Permanent("The HTML template took too long to convert to text.");
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".part";
            await File.WriteAllBytesAsync(temp, bytes, ct).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return SendResult.Ok(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SendResult.Transient(ex.Message);
        }
    }

    /// <summary>The document's bytes: PDF, or UTF-8 HTML or text.</summary>
    public static byte[] Render(DocumentDestination settings, OutboundMessage message)
    {
        var title = settings.Title is { Length: > 0 } t ? Template.Render(t, message.Context) : null;
        switch (settings.Format)
        {
            case DocumentFormat.Html:
                return Encoding.UTF8.GetBytes(Html(settings, message, title));
            case DocumentFormat.Text:
                var text = Text(settings, message);
                return Encoding.UTF8.GetBytes(title is null ? text : title + "\n\n" + text);
            default:
                return PdfTextWriter.Write(title, Text(settings, message), settings.PageSize, settings.FontSize, settings.Monospaced, DateTimeOffset.Now);
        }
    }

    private static string Text(DocumentDestination settings, OutboundMessage message)
    {
        if (settings.Template is not { } template) return message.Content;
        return settings.HtmlTemplate ? HtmlText.ToText(Fill(template, message, WebUtility.HtmlEncode)) : Fill(template, message, null);
    }

    private static string Html(DocumentDestination settings, OutboundMessage message, string? title)
    {
        string body;
        if (settings.Template is not { } template) body = Pre(message.Content);
        else if (!settings.HtmlTemplate) body = Pre(Fill(template, message, null));
        else
        {
            body = Fill(template, message, WebUtility.HtmlEncode);
            if (FullDocument().IsMatch(body)) return body; // the template is a whole page of its own
        }
        var heading = title is null ? "" : $"<h1>{WebUtility.HtmlEncode(title)}</h1>\n";
        return $$"""
            <!DOCTYPE html>
            <html>
            <head>
            <meta charset="utf-8">
            <title>{{WebUtility.HtmlEncode(title ?? "")}}</title>
            <style>body{font-family:system-ui,sans-serif;margin:2rem;line-height:1.4}pre{font-family:ui-monospace,Consolas,monospace;white-space:pre-wrap}</style>
            </head>
            <body>
            {{heading}}{{body}}
            </body>
            </html>

            """;
    }

    private static string Pre(string text) => "<pre>" + WebUtility.HtmlEncode(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')) + "</pre>";

    /// <summary>Expands the template; <c>${message}</c> is the outbound message. <paramref name="encode"/> escapes every
    /// value, the message included, so message content cannot inject markup into an HTML template.</summary>
    private static string Fill(string template, OutboundMessage message, Func<string, string>? encode) =>
        Placeholder().Replace(template, m =>
        {
            var key = m.Groups[1].Value.Trim();
            var value = key == "message" ? message.Content : Template.Resolve(key, message.Context);
            return encode is null ? value : encode(value);
        });

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"<html[\s>]", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex FullDocument();
}

/// <summary>Turns HTML into readable text: block elements and <c>br</c> become line breaks, table cells are separated by
/// tabs, list items get a dash, <c>pre</c> keeps its spacing, and entities are decoded. Styling is not kept.</summary>
public static partial class HtmlText
{
    public static string ToText(string html)
    {
        var text = Dropped().Replace(html.Replace("\u0001", "", StringComparison.Ordinal), "");
        // pre blocks go back in after the other lines are trimmed, so their spacing survives
        var blocks = new List<string>();
        text = PreBlock().Replace(text, m =>
        {
            blocks.Add(WebUtility.HtmlDecode(Tag().Replace(m.Groups[1].Value, "")).Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n'));
            return $"\u0001{blocks.Count - 1}\u0001";
        });
        text = Whitespace().Replace(text, " ");
        text = LineBreak().Replace(text, "\n");
        text = ListItem().Replace(text, "\n- ");
        text = CellEnd().Replace(text, "\t");
        text = RowEnd().Replace(text, "\n");
        text = Block().Replace(text, "\n\n");
        text = Tag().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        var lines = text.Split('\n').Select(l => l.TrimEnd(' ', '\t').TrimStart(' '));
        // a marker spelt as &#1; in the content decodes to a real one: out-of-range ones are dropped
        text = Marker().Replace(string.Join('\n', lines), m => int.TryParse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture, out var i) && i < blocks.Count ? "\n\n" + blocks[i] + "\n\n" : "");
        return BlankLines().Replace(text, "\n\n").Trim('\n');
    }

    [GeneratedRegex(@"<(script|style|head)\b[^>]*>.*?</\1\s*>|<!--.*?-->", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex Dropped();

    [GeneratedRegex(@"<pre\b[^>]*>(.*?)</pre\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline, 2000)]
    private static partial Regex PreBlock();

    [GeneratedRegex(@"\u0001(\d+)\u0001", RegexOptions.None, 2000)]
    private static partial Regex Marker();

    [GeneratedRegex(@"[ \t\r\n\f]+", RegexOptions.None, 2000)]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex LineBreak();

    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex ListItem();

    [GeneratedRegex(@"</t[dh]\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex CellEnd();

    [GeneratedRegex(@"</tr\s*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex RowEnd();

    // opening and closing tags of blocks both leave a blank line; runs of them collapse later
    [GeneratedRegex(@"</?(p|div|h[1-6]|table|ul|ol|blockquote|section|article|header|footer|hr)\b[^>]*>", RegexOptions.IgnoreCase, 2000)]
    private static partial Regex Block();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, 2000)]
    private static partial Regex Tag();

    [GeneratedRegex(@"\n{3,}", RegexOptions.None, 2000)]
    private static partial Regex BlankLines();
}
