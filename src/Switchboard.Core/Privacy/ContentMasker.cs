using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;
using Switchboard.Hl7;

namespace Switchboard.Privacy;

/// <summary>
/// Hides patient data in message content while keeping its shape: HL7 v2 fields by path (PID-5), JSON values by
/// JSON path and XML nodes by XPath are replaced with <c>***</c>. Content in any other format cannot be masked field
/// by field and is hidden entirely, so the masker fails closed.
/// </summary>
public sealed partial class ContentMasker
{
    public const string Mask = "***";

    private readonly Dictionary<string, int[]> _hl7 = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<JsonPath> _json;
    private readonly List<XPathExpression> _xml;

    /// <exception cref="ArgumentException">A field, JSON path or XPath is not valid.</exception>
    public ContentMasker(IEnumerable<string> hl7Fields, IEnumerable<string>? jsonPaths = null, IEnumerable<string>? xpaths = null)
    {
        foreach (var field in hl7Fields)
        {
            Hl7Path path;
            try
            {
                path = Hl7Path.Parse(field);
            }
            catch (FormatException ex)
            {
                throw new ArgumentException($"Masked field '{field}': {ex.Message}", nameof(hl7Fields), ex);
            }
            if (path.Field is not { } number || path.Component is not null || path.SegmentOccurrence != 1 || path.Repetition != 1)
                throw new ArgumentException($"Masked field '{field}' must name a whole field, like PID-5.", nameof(hl7Fields));
            if (IsHeader(path.Segment) && number < 3)
                throw new ArgumentException($"Masked field '{field}' holds the delimiters and cannot be masked.", nameof(hl7Fields));
            _hl7[path.Segment] = [.. (_hl7.GetValueOrDefault(path.Segment) ?? []).Append(number).Distinct()];
        }
        _json = [.. (jsonPaths ?? []).Select(JsonPath.Parse)];
        _xml = [.. (xpaths ?? []).Select(x =>
        {
            try
            {
                return XPathExpression.Compile(x);
            }
            catch (XPathException ex)
            {
                throw new ArgumentException($"Masked XPath '{x}': {ex.Message}", nameof(xpaths), ex);
            }
        })];
    }

    /// <summary>
    /// True when a metadata field reads a masked HL7 field, as a path (<c>PID-5.1</c>) or inside a template
    /// (<c>${PID-5.1}, ${PID-5.2}</c>). Such a column shows the same patient data the content masking hides.
    /// </summary>
    public bool Reads(string field)
    {
        foreach (Match m in FieldReference().Matches(field))
        {
            if (_hl7.TryGetValue(m.Groups["seg"].Value, out var fields)
                && fields.Contains(int.Parse(m.Groups["field"].Value, CultureInfo.InvariantCulture)))
                return true;
        }
        return false;
    }

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<seg>[A-Z][A-Z0-9]{2})(?:\[\d+\])?-(?<field>\d+)")]
    private static partial Regex FieldReference();

    /// <summary>Starts masking one message: every value hidden in its content is remembered, so the same value can
    /// then be scrubbed from maps, script logs and errors that copied it.</summary>
    public MaskingScope Begin() => new(this);

    internal string MaskContent(string text, ISet<string> hidden)
    {
        var start = text.AsSpan().TrimStart("\uFEFF \t\r\n");
        if (start.StartsWith("MSH") || start.StartsWith("FHS") || start.StartsWith("BHS")) return MaskHl7(text, text.Length - start.Length, hidden);
        if (start.StartsWith("{") || start.StartsWith("[")) return MaskJson(text, hidden);
        if (start.StartsWith("<")) return MaskXml(text, hidden);
        return Mask;
    }

    private string MaskHl7(string text, int header, ISet<string> hidden)
    {
        // delimiters come from the header segment: MSH|^~\&
        if (text.Length < header + 5) return Mask;
        var fs = text[header + 3];
        var encoding = text.Substring(header + 4, Math.Min(4, text.Length - header - 4));
        var end = encoding.IndexOf(fs, StringComparison.Ordinal);
        if (end >= 0) encoding = encoding[..end];
        char At(int index, char fallback) => index < encoding.Length ? encoding[index] : fallback;
        // outermost first: repetition, component, sub-component (the escape character at index 2 is not a separator)
        var separators = new[] { At(1, '~'), At(0, '^'), At(3, '&') };

        var sb = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var next = text.IndexOfAny(['\r', '\n'], i);
            var segment = next < 0 ? text[i..] : text[i..next];
            sb.Append(MaskSegment(segment, fs, separators, hidden));
            if (next < 0) break;
            sb.Append(text[next]);
            i = next + 1;
        }
        return sb.ToString();
    }

    private string MaskSegment(string segment, char fs, char[] separators, ISet<string> hidden)
    {
        var name = segment.Split(fs, 2)[0];
        if (!_hl7.TryGetValue(name, out var numbers)) return segment;
        var fields = segment.Split(fs);
        // in header segments the field separator itself is field 1 (MSH-1, BHS-1), so field n sits one place to the left
        var offset = IsHeader(name) ? 1 : 0;
        foreach (var n in numbers)
        {
            var index = n - offset;
            if (index >= 1 && index < fields.Length && fields[index].Length > 0) fields[index] = MaskLeaves(fields[index], separators, 0, hidden);
        }
        return string.Join(fs, fields);
    }

    private static bool IsHeader(string segment) =>
        segment.Equals("MSH", StringComparison.OrdinalIgnoreCase) || segment.Equals("FHS", StringComparison.OrdinalIgnoreCase)
        || segment.Equals("BHS", StringComparison.OrdinalIgnoreCase);

    /// <summary>Masks every non-empty repetition, component and sub-component, keeping the delimiters.</summary>
    private static string MaskLeaves(string value, char[] separators, int level, ISet<string> hidden)
    {
        if (value.Length == 0) return value;
        Remember(value, hidden);
        if (level == separators.Length) return Mask;
        return string.Join(separators[level], value.Split(separators[level]).Select(part => MaskLeaves(part, separators, level + 1, hidden)));
    }

    private string MaskJson(string text, ISet<string> hidden)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return Mask;
        }
        if (root is null) return text;
        foreach (var path in _json)
        {
            foreach (var node in path.Select(root).ToList())
            {
                if (ReferenceEquals(node, root)) return JsonSerializer.Serialize(Mask);
                MaskJsonNode(node, hidden);
            }
        }
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = text.Contains('\n', StringComparison.Ordinal) });
    }

    private static void MaskJsonNode(JsonNode node, ISet<string> hidden)
    {
        switch (node)
        {
            case JsonValue value:
                Remember(value.ToString(), hidden);
                value.ReplaceWith(Mask);
                break;
            case JsonObject obj:
                foreach (var child in obj.Select(p => p.Value).OfType<JsonNode>().ToList()) MaskJsonNode(child, hidden);
                break;
            case JsonArray array:
                foreach (var child in array.OfType<JsonNode>().ToList()) MaskJsonNode(child, hidden);
                break;
        }
    }

    private string MaskXml(string text, ISet<string> hidden)
    {
        var doc = new XmlDocument { PreserveWhitespace = true, XmlResolver = null };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc.Load(reader);
        }
        catch (XmlException)
        {
            return Mask;
        }
        var navigator = doc.CreateNavigator()!;
        foreach (var xpath in _xml)
        {
            var matches = new List<XmlNode>();
            try
            {
                if (navigator.Evaluate(xpath) is XPathNodeIterator it)
                    while (it.MoveNext()) if (it.Current is IHasXmlNode { } n) matches.Add(n.GetNode());
            }
            catch (XPathException)
            {
                // e.g. a prefix the path needs is not declared: fail closed, as for content that cannot be parsed
                return Mask;
            }
            foreach (var node in matches) MaskXmlNode(node, hidden);
        }
        return doc.OuterXml;
    }

    private static void MaskXmlNode(XmlNode node, ISet<string> hidden)
    {
        switch (node)
        {
            case XmlAttribute attribute:
                if (attribute.Name == "xmlns" || attribute.Prefix == "xmlns") return;
                Remember(attribute.Value, hidden);
                attribute.Value = Mask;
                return;
            case XmlText or XmlCDataSection:
                if (string.IsNullOrWhiteSpace(node.Value)) return;
                Remember(node.Value, hidden);
                node.Value = Mask;
                return;
        }
        if (node.Attributes is { } attributes)
            foreach (var a in attributes.Cast<XmlAttribute>().ToList()) MaskXmlNode(a, hidden);
        foreach (var child in node.ChildNodes.Cast<XmlNode>().ToList()) MaskXmlNode(child, hidden);
    }

    // very short values (sex codes, "Y", "1") would blank out unrelated words when scrubbed from free text
    private static void Remember(string value, ISet<string> hidden)
    {
        var v = value.Trim();
        if (v.Length >= 3 && v != Mask) hidden.Add(v);
    }
}

/// <summary>
/// Masks one message and everything derived from it. Mask the structured content first (<see cref="Content"/>), then
/// scrub free text and maps (<see cref="Text"/>, <see cref="Map"/>): those can only hide the values the content
/// masking found.
/// </summary>
public sealed class MaskingScope
{
    private readonly ContentMasker _masker;
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);
    private Regex? _scrubber;
    private int _scrubberSize = -1;

    internal MaskingScope(ContentMasker masker) => _masker = masker;

    /// <summary>Values hidden so far.</summary>
    public IReadOnlyCollection<string> Hidden => _hidden;

    public string? Content(string? text) => string.IsNullOrEmpty(text) ? text : _masker.MaskContent(text, _hidden);

    /// <summary>Replaces hidden values that appear as whole words in free text (a log line, an error, a map value).</summary>
    public string? Text(string? text)
    {
        if (string.IsNullOrEmpty(text) || _hidden.Count == 0) return text;
        if (_scrubberSize != _hidden.Count)
        {
            var alternatives = string.Join('|', _hidden.OrderByDescending(v => v.Length).Select(Regex.Escape));
            _scrubber = new Regex($@"(?<![\p{{L}}\p{{N}}])(?:{alternatives})(?![\p{{L}}\p{{N}}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            _scrubberSize = _hidden.Count;
        }
        try
        {
            return _scrubber!.Replace(text, ContentMasker.Mask);
        }
        catch (RegexMatchTimeoutException)
        {
            return ContentMasker.Mask;
        }
    }

    public IReadOnlyDictionary<string, object?> Map(IReadOnlyDictionary<string, object?> map) =>
        map.ToDictionary(kv => kv.Key, kv => MapValue(kv.Value));

    // Scripts can put whole objects and arrays in a map, and the test bench returns them live rather than as stored
    // JSON text, so nested values are scrubbed too. A type this does not know is reduced to its scrubbed text form:
    // failing closed beats returning an object graph nobody looked into.
    private object? MapValue(object? value) => value switch
    {
        null or bool => value,
        string s => Text(s),
        IFormattable f => _hidden.Contains(f.ToString(null, CultureInfo.InvariantCulture)) ? ContentMasker.Mask : value,
        JsonElement e => e.ValueKind == JsonValueKind.String ? Text(e.GetString()) : Text(e.GetRawText()),
        IDictionary<string, object?> d => d.ToDictionary(kv => kv.Key, kv => MapValue(kv.Value)),
        IDictionary d => d.Keys.Cast<object>().ToDictionary(k => Convert.ToString(k, CultureInfo.InvariantCulture) ?? "", k => MapValue(d[k])),
        IEnumerable e => e.Cast<object?>().Select(MapValue).ToList(),
        _ => Text(Convert.ToString(value, CultureInfo.InvariantCulture)),
    };
}
