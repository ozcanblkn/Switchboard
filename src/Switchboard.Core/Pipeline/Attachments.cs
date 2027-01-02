using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>Content taken out of a message. <see cref="Content"/> is the text exactly as it stood in the message
/// (a JSON string unescaped), so putting it back reproduces the original.</summary>
public sealed record ExtractedAttachment(string Id, string Content, string MimeType, bool Base64, bool Json = false);

/// <summary>A token names an attachment the message no longer carries, and the attachment store does not have it.</summary>
public sealed class AttachmentMissingException(string message) : Exception(message);

/// <summary>
/// Attachment handlers: take large content out of a message before it is stored, leaving
/// <c>${attachment:&lt;id&gt;}</c> in its place, and put it back when a destination sends the message.
/// </summary>
public static partial class Attachments
{
    public const string TokenPrefix = "${attachment:";
    public const string DefaultMimeType = "application/octet-stream";

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // HL7 ED type-of-data codes (HL7 table 0191) as media type families
    private static readonly Dictionary<string, string> Hl7Types = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AP"] = "application", ["IM"] = "image", ["AU"] = "audio", ["TX"] = "text", ["TEXT"] = "text", ["MULTIPART"] = "multipart",
    };

    public static string Token(string id) => TokenPrefix + id + "}";

    public static bool HasTokens(string? text) => text is not null && text.Contains(TokenPrefix, StringComparison.Ordinal);

    public static IReadOnlyList<string> TokenIds(string text) => [.. TokenRegex().Matches(text).Select(m => m.Groups[1].Value).Distinct()];

    public static bool IsAttachmentId(string id) => IdRegex().IsMatch(id);

    public static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));

    /// <summary>Applies a handler. Returns the content unchanged, and no attachments, when nothing qualifies.</summary>
    public static (string Content, IReadOnlyList<ExtractedAttachment> Attachments) Extract(string content, AttachmentSettings settings) => settings.Type switch
    {
        AttachmentHandler.Regex => ExtractRegex(content, settings),
        AttachmentHandler.Hl7 => ExtractHl7(content, settings),
        AttachmentHandler.Json => ExtractJson(content, settings),
        _ => (content, []),
    };

    /// <summary>Replaces every token with its attachment, or with nothing when <paramref name="include"/> is false.</summary>
    /// <exception cref="AttachmentMissingException">A token whose attachment <paramref name="find"/> does not know.</exception>
    public static string Reinsert(string text, Func<string, ExtractedAttachment?> find, bool include)
    {
        if (!HasTokens(text)) return text;
        return TokenRegex().Replace(text, m =>
        {
            if (!include) return "";
            var attachment = find(m.Groups[1].Value) ?? throw new AttachmentMissingException($"Attachment {m.Groups[1].Value} is missing from the attachment store.");
            return attachment.Json ? JsonSerializer.Serialize(attachment.Content, Relaxed)[1..^1] : attachment.Content;
        });
    }

    /// <summary>The bytes a download serves: base64 decoded, anything else as UTF-8 text.</summary>
    public static byte[] Decode(ExtractedAttachment attachment)
    {
        if (attachment.Base64)
        {
            var compact = WhitespaceRegex().Replace(attachment.Content, "");
            var buffer = new byte[compact.Length * 3 / 4 + 3];
            if (Convert.TryFromBase64String(compact, buffer, out var written)) return buffer[..written];
        }
        return Encoding.UTF8.GetBytes(attachment.Content);
    }

    private static bool Qualifies(string value, AttachmentSettings settings) =>
        value.Length > 0 && value.Length >= settings.MinSize && !TokenOnlyRegex().IsMatch(value);

    private static (string, IReadOnlyList<ExtractedAttachment>) ExtractRegex(string content, AttachmentSettings settings)
    {
        var regex = new Regex(settings.Pattern ?? "", RegexOptions.None, TimeSpan.FromSeconds(2));
        var found = new List<ExtractedAttachment>();
        var sb = new StringBuilder(content.Length);
        var position = 0;
        foreach (Match m in regex.Matches(content))
        {
            var group = m.Groups["data"] is { Success: true } named ? named : m.Groups.Count > 1 && m.Groups[1].Success ? m.Groups[1] : m.Groups[0];
            if (group.Index < position || !Qualifies(group.Value, settings)) continue;
            var attachment = new ExtractedAttachment(NewId(), group.Value, settings.MimeType ?? DefaultMimeType, settings.Base64);
            found.Add(attachment);
            sb.Append(content, position, group.Index - position).Append(Token(attachment.Id));
            position = group.Index + group.Length;
        }
        if (found.Count == 0) return (content, found);
        sb.Append(content, position, content.Length - position);
        return (sb.ToString(), found);
    }

    /// <summary>Works on the text rather than a parsed message, so everything but the data component stays byte for byte.</summary>
    private static (string, IReadOnlyList<ExtractedAttachment>) ExtractHl7(string content, AttachmentSettings settings)
    {
        var msh = content.IndexOf("MSH", StringComparison.Ordinal);
        if (msh < 0 || content.Length < msh + 8) return (content, []);
        char field = content[msh + 3], component = content[msh + 4], repetition = content[msh + 5];
        var found = new List<ExtractedAttachment>();
        var lines = LineRegex().Split(content); // separators are kept, at odd indexes
        for (var i = 0; i < lines.Length; i += 2)
        {
            var line = lines[i];
            if (!line.StartsWith("OBX" + field, StringComparison.Ordinal)) continue;
            var fields = line.Split(field);
            if (fields.Length < 6 || !string.Equals(fields[2].Split(component)[0], "ED", StringComparison.OrdinalIgnoreCase)) continue;
            var changed = false;
            var reps = fields[5].Split(repetition);
            for (var r = 0; r < reps.Length; r++)
            {
                var parts = reps[r].Split(component);
                if (parts.Length < 5 || !Qualifies(parts[4], settings)) continue;
                var attachment = new ExtractedAttachment(NewId(), parts[4], Hl7MimeType(parts[1], parts[2], settings.MimeType),
                    string.Equals(parts[3], "Base64", StringComparison.OrdinalIgnoreCase) || settings.Base64);
                found.Add(attachment);
                parts[4] = Token(attachment.Id);
                reps[r] = string.Join(component, parts);
                changed = true;
            }
            if (!changed) continue;
            fields[5] = string.Join(repetition, reps);
            lines[i] = string.Join(field, fields);
        }
        return found.Count == 0 ? (content, found) : (string.Concat(lines), found);
    }

    private static string Hl7MimeType(string type, string subtype, string? fallback)
    {
        if (type.Contains('/', StringComparison.Ordinal)) return type.ToLowerInvariant();
        if (type.Length > 0 && subtype.Length > 0)
            return $"{Hl7Types.GetValueOrDefault(type, type)}/{subtype}".ToLowerInvariant();
        return fallback ?? DefaultMimeType;
    }

    private static (string, IReadOnlyList<ExtractedAttachment>) ExtractJson(string content, AttachmentSettings settings)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            return (content, []); // the channel reports the parse error
        }
        if (root is null) return (content, []);
        var found = new List<ExtractedAttachment>();
        foreach (var node in Privacy.JsonPath.Parse(settings.Path ?? "$").Select(root).ToList())
        {
            if (node is not JsonValue value || !value.TryGetValue(out string? text) || !Qualifies(text, settings) || node.Parent is null) continue;
            var attachment = new ExtractedAttachment(NewId(), text, settings.MimeType ?? DefaultMimeType, settings.Base64, Json: true);
            found.Add(attachment);
            node.ReplaceWith(Token(attachment.Id));
        }
        return found.Count == 0 ? (content, found) : (root.ToJsonString(Relaxed), found);
    }

    /// <summary>A readable file name for a download, e.g. <c>message-42-1.pdf</c>.</summary>
    public static string FileName(long messageId, int position, string mimeType)
    {
        var subtype = mimeType.Split('/').ElementAtOrDefault(1)?.Split(';', '+')[0].Trim() ?? "";
        var extension = subtype switch
        {
            "" or "octet-stream" => "bin",
            "plain" => "txt",
            "jpeg" => "jpg",
            "dicom" => "dcm",
            _ when subtype.All(char.IsAsciiLetterOrDigit) && subtype.Length <= 8 => subtype,
            _ => "bin",
        };
        return string.Create(CultureInfo.InvariantCulture, $"message-{messageId}-{position}.{extension}");
    }

    [GeneratedRegex(@"\$\{attachment:([0-9a-f]{32})\}")]
    private static partial Regex TokenRegex();

    [GeneratedRegex(@"^\$\{attachment:[0-9a-f]{32}\}$")]
    private static partial Regex TokenOnlyRegex();

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdRegex();

    [GeneratedRegex(@"(\r\n|\r|\n)")]
    private static partial Regex LineRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
