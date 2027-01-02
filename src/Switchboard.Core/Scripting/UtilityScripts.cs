using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Switchboard.Scripting;

// Pure helpers under the names Mirth scripts already use, so imported code that formats dates or tidies XML and JSON
// keeps working. They touch no files, network or engine state.

/// <summary>
/// <c>DateUtil</c>: dates with Java-style patterns (<c>yyyyMMddHHmmss</c>, <c>dd/MM/yyyy HH:mm</c>, <c>SSS</c>,
/// <c>EEE</c>, <c>a</c>, <c>Z</c>), as Mirth scripts write them.
/// </summary>
public sealed class DateUtilScript
{
    /// <summary>The supported member names, for the importer.</summary>
    public static readonly IReadOnlySet<string> Members = new HashSet<string>(StringComparer.Ordinal) { "getCurrentDate", "formatDate", "getDate", "convertDate" };

    public string GetCurrentDate(string pattern) => Format(pattern, DateTimeOffset.Now);

    /// <summary>Formats a JavaScript Date, or an ISO-8601 string.</summary>
    public string FormatDate(string pattern, object date) => Format(pattern, date switch
    {
        DateTime d => new DateTimeOffset(d.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(d, DateTimeKind.Local) : d).ToLocalTime(),
        DateTimeOffset o => o,
        string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture),
        _ => throw new ArgumentException("formatDate expects a Date or an ISO-8601 string."),
    });

    /// <summary>Parses text written with <paramref name="pattern"/> into a JavaScript Date.</summary>
    public DateTime GetDate(string pattern, string text) => Parse(pattern, text).LocalDateTime;

    public string ConvertDate(string inPattern, string outPattern, string text) => Format(outPattern, Parse(inPattern, text));

    private static string Format(string pattern, DateTimeOffset value) =>
        value.ToString(ToDotNet(pattern, value.Offset), CultureInfo.InvariantCulture);

    private static DateTimeOffset Parse(string pattern, string text)
    {
        var format = ToDotNet(pattern, null);
        if (DateTimeOffset.TryParseExact(text, format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var value)) return value;
        throw new FormatException($"'{text}' does not match the date pattern '{pattern}'.");
    }

    /// <summary>
    /// Translates a Java date pattern into a .NET custom format. Letters that mean the same stay; S becomes f, a
    /// becomes tt, E becomes ddd or dddd; Z (an offset such as +0300) is written as a literal when formatting.
    /// Letters .NET has no equivalent for are refused rather than silently formatted as something else.
    /// </summary>
    internal static string ToDotNet(string pattern, TimeSpan? offset)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < pattern.Length;)
        {
            var c = pattern[i];
            if (c == '\'')
            {
                // a quoted literal; '' inside or alone is a single quote
                var end = i + 1;
                var literal = new StringBuilder();
                while (end < pattern.Length)
                {
                    if (pattern[end] == '\'')
                    {
                        if (end + 1 < pattern.Length && pattern[end + 1] == '\'') { literal.Append('\''); end += 2; continue; }
                        break;
                    }
                    literal.Append(pattern[end++]);
                }
                if (end == i + 1 && end < pattern.Length) literal.Append('\''); // ''
                sb.Append(Literal(literal.ToString()));
                i = end + 1;
                continue;
            }
            var run = 1;
            while (i + run < pattern.Length && pattern[i + run] == c) run++;
            if (char.IsAsciiLetter(c))
            {
                sb.Append(c switch
                {
                    'y' => run == 2 ? "yy" : "yyyy",
                    'M' => new string('M', Math.Min(run, 4)),
                    'd' or 'H' or 'h' or 'm' or 's' => new string(c, Math.Min(run, 2)),
                    'S' => new string('f', Math.Min(run, 7)),
                    'a' => "tt",
                    'E' => run >= 4 ? "dddd" : "ddd",
                    'Z' when offset is { } o => Literal((o < TimeSpan.Zero ? "-" : "+") + o.ToString("hhmm", CultureInfo.InvariantCulture)),
                    'X' or 'Z' => "zzz",
                    _ => throw new FormatException($"The date pattern letter '{c}' is not supported; use y, M, d, H, h, m, s, S, a, E or Z."),
                });
            }
            else
            {
                sb.Append(Literal(new string(c, run)));
            }
            i += run;
        }
        // a lone letter would be read as a standard format (d is the short date)
        return sb.Length == 1 ? "%" + sb : sb.ToString();
    }

    private static string Literal(string text)
    {
        var sb = new StringBuilder();
        foreach (var ch in text) sb.Append('\\').Append(ch);
        return sb.ToString();
    }
}

/// <summary><c>XmlUtil</c>: indenting, escaping and unescaping XML text.</summary>
public sealed class XmlUtilScript
{
    public static readonly IReadOnlySet<string> Members = new HashSet<string>(StringComparer.Ordinal) { "prettyPrint", "encode", "decode" };

    public string PrettyPrint(string xml)
    {
        var doc = XDocument.Parse(xml, LoadOptions.None);
        var declaration = doc.Declaration is { } d ? d + "\n" : "";
        return declaration + doc.Root!.ToString(SaveOptions.None);
    }

    public string Encode(string text) => System.Security.SecurityElement.Escape(text) ?? "";

    public string Decode(string text)
    {
        var doc = new XmlDocument { XmlResolver = null };
        var node = doc.CreateElement("x");
        node.InnerXml = text.Replace("<", "&lt;", StringComparison.Ordinal);
        return node.InnerText;
    }
}

/// <summary><c>JsonUtil</c>: indenting JSON and escaping text for use inside a JSON string.</summary>
public sealed class JsonUtilScript
{
    public static readonly IReadOnlySet<string> Members = new HashSet<string>(StringComparer.Ordinal) { "prettyPrint", "escape" };

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public string PrettyPrint(string json) => (JsonNode.Parse(json) ?? throw new JsonException("The text is JSON null.")).ToJsonString(Indented);

    public string Escape(string text)
    {
        var quoted = JsonSerializer.Serialize(text, Indented);
        return quoted[1..^1];
    }
}
