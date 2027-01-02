using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Switchboard.Hl7;

/// <summary>
/// A parsed field path. Accepted forms: <c>PID</c>, <c>PID-5</c>, <c>PID-5.1</c>, <c>PID-5.1.2</c>,
/// <c>OBX[2]-5</c>, <c>PID-3[2].1</c>, and the Terser style <c>PID-5-1</c>. All indexes are 1-based.
/// </summary>
public sealed partial record Hl7Path(string Segment, int SegmentOccurrence, int? Field, int Repetition, int? Component, int? SubComponent)
{
    private static readonly ConcurrentDictionary<string, Hl7Path> Cache = new(StringComparer.Ordinal);

    public static Hl7Path Parse(string path) => Cache.GetOrAdd(path.Trim(), static p =>
    {
        var m = PathRegex().Match(p);
        if (!m.Success) throw new FormatException($"'{p}' is not a valid HL7 path. Expected forms like PID-5.1, OBX[2]-5 or PID-3[2].1.");
        static int? N(Group g) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : null;
        var path = new Hl7Path(m.Groups["seg"].Value.ToUpperInvariant(), N(m.Groups["occ"]) ?? 1, N(m.Groups["field"]),
            N(m.Groups["rep"]) ?? 1, N(m.Groups["comp"]), N(m.Groups["sub"]));
        if (path.SegmentOccurrence < 1 || path.Field < 1 || path.Repetition < 1 || path.Component < 1 || path.SubComponent < 1)
            throw new FormatException($"'{p}': HL7 indexes start at 1.");
        return path;
    });

    public static bool IsPath(string text) => PathRegex().IsMatch(text.Trim());

    public override string ToString()
    {
        var sb = new StringBuilder(Segment);
        if (SegmentOccurrence > 1) sb.Append('[').Append(SegmentOccurrence).Append(']');
        if (Field is null) return sb.ToString();
        sb.Append('-').Append(Field);
        if (Repetition > 1) sb.Append('[').Append(Repetition).Append(']');
        if (Component is not null) sb.Append('.').Append(Component);
        if (SubComponent is not null) sb.Append('.').Append(SubComponent);
        return sb.ToString();
    }

    [GeneratedRegex(@"^(?<seg>[A-Za-z][A-Za-z0-9]{2})(?:\[(?<occ>\d+)\])?(?:-(?<field>\d+)(?:\[(?<rep>\d+)\])?(?:[.-](?<comp>\d+)(?:[.-](?<sub>\d+))?)?)?$")]
    private static partial Regex PathRegex();

    /// <summary>A path where one index is <c>*</c>, as <see cref="Hl7Message.CountRepeats"/> reads it.</summary>
    [GeneratedRegex(@"^(?<seg>[A-Za-z][A-Za-z0-9]{2})(?:\[(?<occ>\d+|\*)\])?(?:-(?<field>\d+)(?:\[(?<rep>\d+|\*)\])?(?:[.-](?<comp>\d+|\*)(?:[.-](?<sub>\d+|\*))?)?)?$")]
    internal static partial Regex RepeatPattern();
}

/// <summary>HL7 v2 escape sequences (chapter 2.7): \F\ \S\ \T\ \R\ \E\ and \Xhh..\.</summary>
public static class Hl7Escaping
{
    public static string Escape(string value, Hl7Delimiters d)
    {
        if (value.IndexOfAny([d.Field, d.Component, d.Repetition, d.Escape, d.SubComponent, '\r', '\n']) < 0) return value;
        var sb = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c == d.Escape) sb.Append(d.Escape).Append('E').Append(d.Escape);
            else if (c == d.Field) sb.Append(d.Escape).Append('F').Append(d.Escape);
            else if (c == d.Component) sb.Append(d.Escape).Append('S').Append(d.Escape);
            else if (c == d.SubComponent) sb.Append(d.Escape).Append('T').Append(d.Escape);
            else if (c == d.Repetition) sb.Append(d.Escape).Append('R').Append(d.Escape);
            else if (c == '\r') sb.Append(d.Escape).Append("X0D").Append(d.Escape);
            else if (c == '\n') sb.Append(d.Escape).Append("X0A").Append(d.Escape);
            else sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Unescape(string value, Hl7Delimiters d)
    {
        if (value.IndexOf(d.Escape) < 0) return value;
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            var end = c == d.Escape ? value.IndexOf(d.Escape, i + 1) : -1;
            if (end < 0)
            {
                sb.Append(c);
                continue;
            }
            var code = value[(i + 1)..end];
            switch (code)
            {
                case "F": sb.Append(d.Field); break;
                case "S": sb.Append(d.Component); break;
                case "T": sb.Append(d.SubComponent); break;
                case "R": sb.Append(d.Repetition); break;
                case "E": sb.Append(d.Escape); break;
                case ".br": sb.Append('\n'); break;
                default:
                    if (code.Length > 1 && code[0] == 'X' && code.Length % 2 == 1 && TryHex(code[1..], out var text)) sb.Append(text);
                    else sb.Append(value, i, end - i + 1); // unknown sequence (formatting, charset): keep as is
                    break;
            }
            i = end;
        }
        return sb.ToString();
    }

    private static bool TryHex(string hex, out string text)
    {
        try
        {
            text = Encoding.Latin1.GetString(Convert.FromHexString(hex));
            return true;
        }
        catch (FormatException)
        {
            text = "";
            return false;
        }
    }
}
