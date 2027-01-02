using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Xml.XPath;
using Switchboard.Channels;
using Switchboard.Hl7;

namespace Switchboard.Pipeline;

/// <summary>
/// A message in its parsed form, with one addressing scheme per data type so filters, transformer steps and
/// templates work the same way everywhere: HL7 paths (<c>PID-5.1</c>), dotted JSON paths (<c>patient.ids[0].value</c>),
/// XPath for XML (<c>/order/patient/@mrn</c>), records and columns for delimited text (<c>row[2].name</c>) and
/// segments and elements for X12 (<c>NM1[2]-03</c>).
/// </summary>
public abstract class MessageContent
{
    public abstract DataType DataType { get; }

    public abstract string Get(string path);

    public abstract void Set(string path, string? value);

    public abstract MessageContent Clone();

    public abstract string Serialize();

    /// <summary>Short description for the message browser, e.g. "ADT^A01" or "json".</summary>
    public virtual string Summary => DataType.ToString().ToLowerInvariant();

    public virtual string? CorrelationId => null;

    /// <summary>How many repeats the position marked <c>*</c> has: <c>OBX[*]</c>, <c>PID-3[*]</c>, <c>PID-5.*</c>,
    /// <c>results[*]</c>, <c>/order/item[*]</c> or <c>row[*]</c>. Used by <c>forEach</c> rules and steps.</summary>
    public virtual int CountRepeats(string pattern) =>
        throw new InvalidOperationException($"forEach does not work on {DataType.ToString().ToLowerInvariant()} content.");

    /// <summary>The number of the first repeat in this data type's paths.</summary>
    public virtual int IndexBase => 1;

    /// <param name="delimited">Settings for delimited content; the other types ignore them.</param>
    public static MessageContent Parse(string text, DataType type, DelimitedSettings? delimited = null) => type switch
    {
        DataType.Hl7v2 => new Hl7Content(Hl7Message.Parse(text)),
        DataType.Json => new JsonContent(JsonNode.Parse(text) ?? throw new FormatException("JSON document is empty.")),
        DataType.Xml => new XmlContent(XDocument.Parse(text, LoadOptions.PreserveWhitespace)),
        DataType.Delimited => DelimitedContent.Parse(text, delimited),
        DataType.X12 => X12Content.Parse(text),
        DataType.Dicom => new DicomContent(JsonNode.Parse(text) ?? throw new FormatException("DICOM metadata document is empty.")),
        _ => new RawContent(text),
    };

    public override string ToString() => Serialize();
}

public sealed class Hl7Content(Hl7Message message) : MessageContent
{
    public Hl7Message Message { get; private set; } = message;

    public override DataType DataType => DataType.Hl7v2;

    public override string Get(string path) => Message.Get(path);

    public override void Set(string path, string? value) => Message.Set(path, value);

    public override MessageContent Clone() => new Hl7Content(Message.Clone());

    public override string Serialize() => Message.ToString();

    public override string Summary => Message.MessageType;

    public override string? CorrelationId => Message.ControlId is { Length: > 0 } id ? id : null;

    public override int CountRepeats(string pattern) => Message.CountRepeats(pattern);

    internal void Replace(Hl7Message message) => Message = message;
}

public partial class JsonContent(JsonNode root) : MessageContent
{
    public JsonNode Root { get; internal set; } = root;

    public override DataType DataType => DataType.Json;

    public override string Get(string path)
    {
        var node = Navigate(path, create: false);
        return node switch
        {
            null => "",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            JsonValue v => v.ToJsonString(),
            _ => node.ToJsonString(),
        };
    }

    public override void Set(string path, string? value)
    {
        var segments = Tokenize(path);
        if (segments.Count == 0) throw new ArgumentException("A JSON path needs at least one property name.", nameof(path));
        var parent = Navigate(segments[..^1], create: true)!;
        var last = segments[^1];
        JsonNode? node = value is null ? null : JsonValue.Create(value);
        if (last.Index is { } i)
        {
            var array = parent[last.Name] as JsonArray ?? (JsonArray)(parent[last.Name] = new JsonArray());
            while (array.Count <= i) array.Add(null);
            array[i] = node;
        }
        else
        {
            parent[last.Name] = node;
        }
    }

    public override MessageContent Clone() => new JsonContent(Root.DeepClone());

    /// <summary>The length of the array before <c>[*]</c>; zero when there is no array there.</summary>
    public override int CountRepeats(string pattern)
    {
        var star = pattern.IndexOf("[*]", StringComparison.Ordinal);
        if (star <= 0) throw new FormatException($"'{pattern}': put the index on an array, e.g. results[i].");
        return Find(pattern[..star]) is JsonArray array ? array.Count : 0;
    }

    public override int IndexBase => 0;

    public override string Serialize() => Root.ToJsonString(new JsonSerializerOptions { WriteIndented = false });

    private JsonNode? Navigate(string path, bool create) => Navigate(Tokenize(path), create);

    /// <summary>The node at a dotted path, or the root for an empty path; null when nothing is there.</summary>
    internal JsonNode? Find(string path) => path.Trim().Length == 0 ? Root : Navigate(path, create: false);

    private JsonNode? Navigate(List<(string Name, int? Index)> segments, bool create)
    {
        JsonNode? node = Root;
        foreach (var (name, index) in segments)
        {
            if (node is not JsonObject obj) return null;
            var next = obj[name];
            if (next is null && create) obj[name] = next = index is null ? new JsonObject() : new JsonArray();
            if (index is { } i)
            {
                if (next is not JsonArray arr) return null;
                while (create && arr.Count <= i) arr.Add(new JsonObject());
                next = i < arr.Count ? arr[i] : null;
            }
            node = next;
        }
        return node;
    }

    private static List<(string Name, int? Index)> Tokenize(string path) =>
        [.. path.TrimStart('$', '.').Split('.', StringSplitOptions.RemoveEmptyEntries).Select(part =>
        {
            var m = IndexRegex().Match(part);
            return m.Success ? (m.Groups[1].Value, (int?)int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : (part, null);
        })];

    [GeneratedRegex(@"^(.+)\[(\d+)\]$")]
    private static partial Regex IndexRegex();
}

public sealed class XmlContent(XDocument document) : MessageContent
{
    public XDocument Document { get; internal set; } = document;

    public override DataType DataType => DataType.Xml;

    public override string Get(string path)
    {
        var result = Document.XPathEvaluate(path);
        return result switch
        {
            IEnumerable<object> items => items.FirstOrDefault() switch
            {
                XElement e => e.Value,
                XAttribute a => a.Value,
                XText t => t.Value,
                _ => "",
            },
            string s => s,
            double d => d.ToString(CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            _ => "",
        };
    }

    public override void Set(string path, string? value)
    {
        var result = ((IEnumerable<object>)Document.XPathEvaluate(path)).FirstOrDefault();
        switch (result)
        {
            case XElement e: e.Value = value ?? ""; break;
            case XAttribute a: a.Value = value ?? ""; break;
            default: throw new InvalidOperationException($"XPath '{path}' selects nothing to set. Create the element in a script step first.");
        }
    }

    public override MessageContent Clone() => new XmlContent(new XDocument(Document));

    /// <summary>The number of nodes the XPath before <c>[*]</c> selects.</summary>
    public override int CountRepeats(string pattern)
    {
        var star = pattern.IndexOf("[*]", StringComparison.Ordinal);
        if (star <= 0) throw new FormatException($"'{pattern}': put the index on a node set, e.g. /order/item[i].");
        return Document.XPathEvaluate(pattern[..star]) is IEnumerable<object> nodes ? nodes.Count() : 0;
    }

    public override string Serialize() => Document.Declaration is null ? Document.ToString(SaveOptions.DisableFormatting) : Document.Declaration + Document.ToString(SaveOptions.DisableFormatting);

    public override string Summary => Document.Root?.Name.LocalName ?? "xml";
}

public sealed class RawContent(string text) : MessageContent
{
    public string Text { get; internal set; } = text;

    public override DataType DataType => DataType.Raw;

    /// <summary>Raw content has no structure; any path reads the whole text.</summary>
    public override string Get(string path) => Text;

    public override void Set(string path, string? value) => Text = value ?? "";

    public override MessageContent Clone() => new RawContent(Text);

    public override string Serialize() => Text;
}

/// <summary>The metadata document of a DICOM object (see <see cref="Connectors.DicomMetadata"/>). Paths are dotted JSON
/// paths such as <c>patientId</c> or <c>tags.InstitutionName</c>; scripts see a plain object.</summary>
public sealed class DicomContent(JsonNode root) : JsonContent(root)
{
    public override DataType DataType => DataType.Dicom;

    public override MessageContent Clone() => new DicomContent(Root.DeepClone());

    /// <summary>"DICOM CT", or the SOP class when there is no modality.</summary>
    public override string Summary =>
        Get("modality") is { Length: > 0 } modality ? $"DICOM {modality}" : Get("sopClass") is { Length: > 0 } sop ? $"DICOM {sop}" : "dicom";

    public override string? CorrelationId => Get("sopInstanceUid") is { Length: > 0 } uid ? uid : null;
}
