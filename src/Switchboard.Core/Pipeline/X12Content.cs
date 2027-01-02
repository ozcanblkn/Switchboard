using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>
/// An X12 interchange. The element separator, component separator and segment terminator are read from the ISA
/// segment, so any delimiters the sender chose work. Paths are segment, occurrence, element and component, the
/// last three from 1: <c>NM1[2]-03</c>, <c>CLM-05-1</c> (or <c>CLM-05.1</c>), <c>ISA-06</c>. This is a reader and
/// writer, not a validator: envelope counts and control numbers are left as they are, and untouched content
/// serialises to exactly the text that came in.
/// </summary>
public sealed partial class X12Content : MessageContent
{
    private readonly string _original;
    private readonly string _prefix;
    private readonly bool _terminated;
    private bool _dirty;

    private X12Content(string original, string prefix, char element, char component, char terminator, List<X12Segment> segments, bool terminated)
    {
        _original = original;
        _prefix = prefix;
        ElementSeparator = element;
        ComponentSeparator = component;
        SegmentTerminator = terminator;
        Segments = segments;
        _terminated = terminated;
    }

    public override DataType DataType => DataType.X12;

    public char ElementSeparator { get; }
    public char ComponentSeparator { get; }
    public char SegmentTerminator { get; }

    public List<X12Segment> Segments { get; }

    /// <exception cref="FormatException">The text does not start with a complete ISA segment.</exception>
    public static X12Content Parse(string text)
    {
        var start = 0;
        while (start < text.Length && (char.IsWhiteSpace(text[start]) || text[start] == '\uFEFF')) start++;
        if (string.CompareOrdinal(text, start, "ISA", 0, 3) != 0 || text.Length < start + 4)
            throw new FormatException("X12 content must start with an ISA segment.");

        // ISA has 16 elements; the component separator is ISA-16 and the segment terminator follows it. Counting
        // separators instead of using fixed offsets also accepts senders that do not pad ISA to 106 characters.
        var element = text[start + 3];
        var at = start + 3;
        for (var n = 1; n < 16; n++)
        {
            at = text.IndexOf(element, at + 1);
            if (at < 0) throw new FormatException("The ISA segment is incomplete: it needs 16 elements.");
        }
        if (at + 2 >= text.Length) throw new FormatException("The ISA segment is incomplete: no component separator and segment terminator.");
        var component = text[at + 1];
        var terminator = text[at + 2];
        if (component == element || terminator == element || terminator == component)
            throw new FormatException("The ISA segment uses the same character for two different delimiters.");

        var segments = new List<X12Segment>();
        var pos = start;
        var terminated = true;
        while (pos < text.Length)
        {
            var end = text.IndexOf(terminator, pos);
            var body = end < 0 ? text[pos..] : text[pos..end];
            var next = end < 0 ? text.Length : end + 1;
            var suffixStart = next;
            while (next < text.Length && text[next] is '\r' or '\n' && text[next] != terminator) next++;
            if (end < 0) terminated = body.Length == 0;
            if (body.Length > 0) segments.Add(new X12Segment([.. body.Split(element)], text[suffixStart..next]));
            else if (segments.Count > 0 && suffixStart < next) segments[^1] = segments[^1] with { Suffix = segments[^1].Suffix + text[suffixStart..next] };
            pos = next;
        }
        return new X12Content(text, text[..start], element, component, terminator, segments, terminated);
    }

    public override string Get(string path)
    {
        var p = ParsePath(path);
        if (Find(p.Segment, p.Occurrence) is not { } segment) return "";
        if (p.Element is not { } e) return string.Join(ElementSeparator, segment.Elements);
        if (e >= segment.Elements.Count) return "";
        var value = segment.Elements[e];
        if (p.Component is not { } c) return value;
        var parts = value.Split(ComponentSeparator);
        return c <= parts.Length ? parts[c - 1] : "";
    }

    public override void Set(string path, string? value)
    {
        var p = ParsePath(path);
        var segment = Find(p.Segment, p.Occurrence)
            ?? throw new InvalidOperationException($"There is no {p.Segment} segment number {p.Occurrence} to set. Add it in a script step first.");
        value ??= "";
        if (p.Element is not { } e)
        {
            var elements = value.Split(ElementSeparator);
            if (!string.Equals(elements[0], p.Segment, StringComparison.Ordinal)) throw new InvalidOperationException($"A whole {p.Segment} segment must start with '{p.Segment}'.");
            segment.Elements.Clear();
            segment.Elements.AddRange(elements);
        }
        else
        {
            while (segment.Elements.Count <= e) segment.Elements.Add("");
            if (p.Component is not { } c)
            {
                segment.Elements[e] = value;
            }
            else
            {
                var parts = segment.Elements[e].Split(ComponentSeparator).ToList();
                while (parts.Count < c) parts.Add("");
                parts[c - 1] = value;
                segment.Elements[e] = string.Join(ComponentSeparator, parts);
            }
        }
        _dirty = true;
    }

    public bool Exists(string path) => Get(path).Length > 0;

    public int Count(string segment) => Segments.Count(s => s.Id == segment);

    public override MessageContent Clone()
    {
        var copy = new X12Content(_original, _prefix, ElementSeparator, ComponentSeparator, SegmentTerminator,
            [.. Segments.Select(s => s with { Elements = [.. s.Elements] })], _terminated);
        copy._dirty = _dirty;
        return copy;
    }

    public override string Serialize()
    {
        if (!_dirty) return _original;
        var sb = new StringBuilder(_original.Length + 16).Append(_prefix);
        for (var i = 0; i < Segments.Count; i++)
        {
            sb.AppendJoin(ElementSeparator, Segments[i].Elements);
            if (i < Segments.Count - 1 || _terminated) sb.Append(SegmentTerminator);
            sb.Append(Segments[i].Suffix);
        }
        return sb.ToString();
    }

    /// <summary>"X12 837" from the first transaction set header, or "X12" without one.</summary>
    public override string Summary => Find("ST", 1) is { Elements.Count: > 1 } st && st.Elements[1].Length > 0 ? "X12 " + st.Elements[1] : "X12";

    /// <summary>The interchange control number, ISA-13.</summary>
    public override string? CorrelationId => Find("ISA", 1) is { Elements.Count: > 13 } isa && isa.Elements[13].Trim() is { Length: > 0 } n ? n : null;

    /// <summary>Text of one segment with the original delimiters, without its terminator.</summary>
    internal string Text(X12Segment segment) => string.Join(ElementSeparator, segment.Elements);

    internal string Terminator(X12Segment segment) => SegmentTerminator + segment.Suffix;

    internal string Prefix => _prefix;

    public static bool IsPath(string path) => PathRegex().IsMatch(path.Trim());

    private X12Segment? Find(string id, int occurrence)
    {
        var seen = 0;
        foreach (var s in Segments)
            if (s.Id == id && ++seen == occurrence) return s;
        return null;
    }

    private static (string Segment, int Occurrence, int? Element, int? Component) ParsePath(string path)
    {
        var m = PathRegex().Match(path.Trim());
        if (!m.Success) throw new FormatException($"'{path}' is not an X12 path. Expected forms like NM1[2]-03, CLM-05-1 or ISA-06.");
        static int? N(Group g) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : null;
        var occurrence = N(m.Groups["occ"]) ?? 1;
        var element = N(m.Groups["el"]);
        var component = N(m.Groups["comp"]);
        if (occurrence < 1 || element < 1 || component < 1) throw new FormatException($"'{path}': X12 positions start at 1.");
        return (m.Groups["seg"].Value.ToUpperInvariant(), occurrence, element, component);
    }

    [GeneratedRegex(@"^(?<seg>[A-Za-z][A-Za-z0-9]{1,2})(?:\[(?<occ>\d+)\])?(?:-(?<el>\d{1,2})(?:[-.](?<comp>\d{1,2}))?)?$")]
    private static partial Regex PathRegex();
}

/// <summary>One segment: its elements, the first being the segment id, and the line break that followed its terminator.</summary>
public sealed record X12Segment(List<string> Elements, string Suffix)
{
    public string Id => Elements[0];
}
