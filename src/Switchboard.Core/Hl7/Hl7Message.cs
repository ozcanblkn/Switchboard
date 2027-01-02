using System.Text;

namespace Switchboard.Hl7;

/// <summary>Delimiters declared in MSH-1 and MSH-2.</summary>
public sealed record Hl7Delimiters(char Field, char Component, char Repetition, char Escape, char SubComponent)
{
    public static readonly Hl7Delimiters Default = new('|', '^', '~', '\\', '&');

    public string EncodingCharacters => $"{Component}{Repetition}{Escape}{SubComponent}";
}

/// <summary>
/// A mutable HL7 v2 message. Fields are kept as their encoded text and split only when a path reaches
/// into them, so a message that is parsed and written back unchanged is byte-for-byte identical apart
/// from the segment terminator, which is always normalised to carriage return.
/// </summary>
public sealed class Hl7Message
{
    private readonly List<Hl7Segment> _segments;

    private Hl7Message(Hl7Delimiters delimiters, List<Hl7Segment> segments)
    {
        Delimiters = delimiters;
        _segments = segments;
    }

    public Hl7Delimiters Delimiters { get; }

    public IReadOnlyList<Hl7Segment> Segments => _segments;

    public string MessageType => Join(Get("MSH-9.1"), Get("MSH-9.2"));

    public string ControlId => Get("MSH-10");

    public string Version => Get("MSH-12");

    /// <summary>Parses a message. Accepts CR, LF or CRLF between segments and ignores blank lines.</summary>
    /// <exception cref="Hl7ParseException">The text does not start with a valid MSH segment.</exception>
    public static Hl7Message Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = text.Replace("\r\n", "\r").Replace('\n', '\r')
            .Split('\r', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("MSH", StringComparison.Ordinal) || lines[0].Length < 8)
            throw new Hl7ParseException("Message must start with an MSH segment.");

        var msh = lines[0];
        var delimiters = new Hl7Delimiters(msh[3], msh[4], msh[5], msh[6], msh[7]);
        if (new HashSet<char>([delimiters.Field, delimiters.Component, delimiters.Repetition, delimiters.Escape, delimiters.SubComponent]).Count != 5)
            throw new Hl7ParseException("MSH-1 and MSH-2 must declare five distinct delimiter characters.");

        var segments = new List<Hl7Segment>(lines.Length);
        foreach (var line in lines)
        {
            if (line.Length < 3) throw new Hl7ParseException($"Segment '{line}' is shorter than a segment id.");
            segments.Add(new Hl7Segment(line, delimiters));
        }
        return new Hl7Message(delimiters, segments);
    }

    public static bool TryParse(string text, out Hl7Message? message, out string? error)
    {
        try
        {
            message = Parse(text);
            error = null;
            return true;
        }
        catch (Hl7ParseException ex)
        {
            message = null;
            error = ex.Message;
            return false;
        }
    }

    public Hl7Message Clone() => Parse(ToString());

    /// <summary>Reads a value by path, e.g. <c>PID-5.1</c>, <c>OBX[2]-5</c>, <c>PID-3[2].1</c> or <c>PID-5-1</c>.
    /// Missing segments, fields or components read as an empty string.</summary>
    public string Get(string path)
    {
        var p = Hl7Path.Parse(path);
        var segment = FindSegment(p.Segment, p.SegmentOccurrence);
        if (segment is null) return "";
        if (p.Field is null) return segment.ToString();
        var raw = segment.GetField(p.Field.Value, p.Repetition, p.Component, p.SubComponent);
        return p.Component is null && raw.IndexOfAny([Delimiters.Component, Delimiters.Repetition, Delimiters.SubComponent]) >= 0
            ? raw
            : Hl7Escaping.Unescape(raw, Delimiters);
    }

    public bool Exists(string path)
    {
        var p = Hl7Path.Parse(path);
        return p.Field is null ? FindSegment(p.Segment, p.SegmentOccurrence) is not null : Get(path).Length > 0;
    }

    /// <summary>Writes a value by path. Setting a component or sub-component escapes delimiter characters in the value;
    /// setting a whole field takes the value as encoded text, so <c>Set("PID-5", "Doe^Jane")</c> sets two components.
    /// A missing segment is appended to the end of the message.</summary>
    public void Set(string path, string? value)
    {
        var p = Hl7Path.Parse(path);
        if (p.Field is null) throw new ArgumentException("Path must name a field, e.g. PID-5.", nameof(path));
        if (p.Segment == "MSH" && p.Field <= 2) throw new ArgumentException("MSH-1 and MSH-2 hold the delimiters and cannot be set.", nameof(path));

        var segment = FindSegment(p.Segment, p.SegmentOccurrence);
        if (segment is null)
        {
            while (_segments.Count(s => s.Name == p.Segment) < p.SegmentOccurrence)
                _segments.Add(segment = new Hl7Segment(p.Segment, Delimiters));
        }
        var text = value ?? "";
        if (p.Component is not null) text = Hl7Escaping.Escape(text, Delimiters);
        segment!.SetField(p.Field.Value, p.Repetition, p.Component, p.SubComponent, text);
    }

    /// <summary>How many repeats the position marked <c>*</c> has: segments (<c>OBX[*]</c>), field repetitions
    /// (<c>PID-3[*]</c>), components (<c>PID-5.*</c>) or sub-components (<c>PID-3.4.*</c>). An empty field has none.</summary>
    public int CountRepeats(string pattern)
    {
        var m = Hl7Path.RepeatPattern().Match(pattern.Trim());
        if (!m.Success || pattern.Count(c => c == '*') != 1)
            throw new FormatException($"'{pattern}' does not mark one repeat. Expected forms like OBX[i], PID-3[i] or PID-5.i.");
        static int N(System.Text.RegularExpressions.Group g) => g.Success ? int.Parse(g.Value, System.Globalization.CultureInfo.InvariantCulture) : 1;
        static bool Star(System.Text.RegularExpressions.Group g) => g.Value == "*";
        var name = m.Groups["seg"].Value.ToUpperInvariant();
        if (Star(m.Groups["occ"])) return Count(name);
        var segment = FindSegment(name, N(m.Groups["occ"]));
        if (segment is null || !m.Groups["field"].Success) return 0;
        var field = N(m.Groups["field"]);
        if (name == "MSH" && field <= 2) return 1; // the delimiters never repeat
        if (Star(m.Groups["rep"])) return Parts(segment.GetField(field, 1, null, null, whole: true), Delimiters.Repetition);
        var rep = N(m.Groups["rep"]);
        if (Star(m.Groups["comp"])) return Parts(segment.GetField(field, rep, null, null), Delimiters.Component);
        return Parts(segment.GetField(field, rep, N(m.Groups["comp"]), null), Delimiters.SubComponent);
    }

    private static int Parts(string text, char separator) => text.Length == 0 ? 0 : text.Count(c => c == separator) + 1;

    public IEnumerable<Hl7Segment> GetSegments(string name) => _segments.Where(s => s.Name == name);

    public int Count(string segmentName) => _segments.Count(s => s.Name == segmentName);

    /// <summary>Appends a segment, or inserts it after the last segment named <paramref name="after"/>.</summary>
    public Hl7Segment AddSegment(string text, string? after = null)
    {
        var segment = new Hl7Segment(text, Delimiters);
        if (segment.Name == "MSH") throw new ArgumentException("A message has exactly one MSH segment.", nameof(text));
        var index = after is null ? -1 : _segments.FindLastIndex(s => s.Name == after);
        if (index < 0) _segments.Add(segment); else _segments.Insert(index + 1, segment);
        return segment;
    }

    /// <summary>Removes every segment with the name, or only the given 1-based occurrence.</summary>
    public int RemoveSegments(string name, int? occurrence = null)
    {
        if (name == "MSH") throw new ArgumentException("MSH cannot be removed.", nameof(name));
        if (occurrence is null) return _segments.RemoveAll(s => s.Name == name);
        var target = FindSegment(name, occurrence.Value);
        return target is not null && _segments.Remove(target) ? 1 : 0;
    }

    public override string ToString() => string.Join('\r', _segments.Select(s => s.ToString())) + "\r";

    private Hl7Segment? FindSegment(string name, int occurrence)
    {
        var seen = 0;
        foreach (var s in _segments)
            if (s.Name == name && ++seen == occurrence) return s;
        return null;
    }

    private static string Join(string a, string b) => b.Length == 0 ? a : $"{a}^{b}";
}

/// <summary>One segment, stored as encoded field strings. Index 0 is the segment id.</summary>
public sealed class Hl7Segment
{
    private readonly List<string> _fields;
    private readonly Hl7Delimiters _d;

    internal Hl7Segment(string text, Hl7Delimiters delimiters)
    {
        _d = delimiters;
        if (text.StartsWith("MSH", StringComparison.Ordinal))
        {
            // MSH-1 is the field separator itself, so the split is offset by one
            var rest = text.Length > 4 ? text[4..].Split(delimiters.Field) : [];
            _fields = ["MSH", delimiters.Field.ToString(), .. rest];
        }
        else
        {
            _fields = [.. text.Split(delimiters.Field)];
        }
        if (_fields[0].Length != 3 || !_fields[0].All(char.IsAsciiLetterOrDigit))
            throw new Hl7ParseException($"'{_fields[0]}' is not a valid segment id.");
    }

    public string Name => _fields[0];

    /// <summary>Number of the last field present (MSH counts MSH-1 as a field, per the standard).</summary>
    public int FieldCount => _fields.Count - 1;

    internal string GetField(int field, int repetition, int? component, int? subComponent, bool whole = false)
    {
        if (field >= _fields.Count) return "";
        var text = _fields[field];
        if (whole || (Name == "MSH" && field <= 2)) return text;
        text = Pick(text, _d.Repetition, repetition);
        if (component is null) return text;
        text = Pick(text, _d.Component, component.Value);
        return subComponent is null ? text : Pick(text, _d.SubComponent, subComponent.Value);
    }

    internal void SetField(int field, int repetition, int? component, int? subComponent, string value)
    {
        while (_fields.Count <= field) _fields.Add("");
        var reps = Split(_fields[field], _d.Repetition, repetition);
        if (component is null)
        {
            reps[repetition - 1] = value;
        }
        else
        {
            var comps = Split(reps[repetition - 1], _d.Component, component.Value);
            if (subComponent is null)
            {
                comps[component.Value - 1] = value;
            }
            else
            {
                var subs = Split(comps[component.Value - 1], _d.SubComponent, subComponent.Value);
                subs[subComponent.Value - 1] = value;
                comps[component.Value - 1] = TrimJoin(subs, _d.SubComponent);
            }
            reps[repetition - 1] = TrimJoin(comps, _d.Component);
        }
        _fields[field] = TrimJoin(reps, _d.Repetition);
    }

    public override string ToString()
    {
        if (Name != "MSH") return TrimTrailing(string.Join(_d.Field, _fields), _d.Field);
        var sb = new StringBuilder("MSH").Append(_d.Field);
        sb.AppendJoin(_d.Field, _fields.Skip(2));
        return TrimTrailing(sb.ToString(), _d.Field, keep: 8);
    }

    private static string Pick(string text, char separator, int index)
    {
        var start = 0;
        for (var i = 1; i < index; i++)
        {
            var next = text.IndexOf(separator, start);
            if (next < 0) return "";
            start = next + 1;
        }
        var end = text.IndexOf(separator, start);
        return end < 0 ? text[start..] : text[start..end];
    }

    private static List<string> Split(string text, char separator, int minCount)
    {
        var parts = text.Length == 0 ? new List<string> { "" } : [.. text.Split(separator)];
        while (parts.Count < minCount) parts.Add("");
        return parts;
    }

    private static string TrimJoin(List<string> parts, char separator) => TrimTrailing(string.Join(separator, parts), separator);

    private static string TrimTrailing(string text, char separator, int keep = 0)
    {
        var end = text.Length;
        while (end > keep && text[end - 1] == separator) end--;
        return text[..end];
    }
}

public sealed class Hl7ParseException(string message) : FormatException(message);
