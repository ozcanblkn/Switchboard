using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>
/// Splits one received payload into the messages it holds, for a source's <c>batch</c> setting. Every splitter keeps
/// the parts in the order they appear; a payload that cannot be split throws <see cref="FormatException"/>.
/// </summary>
public static partial class BatchSplitter
{
    public const string BatchIdKey = "batchId";
    public const string BatchIndexKey = "batchIndex";
    public const string BatchSizeKey = "batchSize";

    /// <param name="script">Runs a script splitter; only called for <see cref="BatchSplit.Script"/>.</param>
    public static IReadOnlyList<string> Split(string text, BatchSettings batch, DelimitedSettings? delimited, Func<string, string, IReadOnlyList<string>> script) =>
        batch.Split switch
        {
            BatchSplit.Hl7 => SplitHl7(text),
            BatchSplit.JsonArray => SplitJsonArray(text, batch.Path),
            BatchSplit.Delimited => SplitDelimited(text, delimited),
            BatchSplit.X12 => SplitX12(text),
            BatchSplit.Script => script(batch.Code ?? throw new FormatException("A script splitter needs code."), text),
            _ => [text],
        };

    /// <summary>Splits on each MSH; FHS/BHS/BTS/FTS batch envelopes are dropped. Non-HL7 text comes back whole.</summary>
    public static IReadOnlyList<string> SplitHl7(string text)
    {
        var normalized = text.Replace("\r\n", "\r").Replace('\n', '\r');
        var starts = MshRegex().Matches(normalized).Select(m => m.Index).ToList();
        if (starts.Count <= 1) return [text];
        var parts = new List<string>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var end = i + 1 < starts.Count ? starts[i + 1] : normalized.Length;
            var lines = normalized[starts[i]..end].Split('\r', StringSplitOptions.RemoveEmptyEntries)
                .Where(l => !l.StartsWith("BTS", StringComparison.Ordinal) && !l.StartsWith("FTS", StringComparison.Ordinal)
                         && !l.StartsWith("BHS", StringComparison.Ordinal) && !l.StartsWith("FHS", StringComparison.Ordinal));
            parts.Add(string.Join('\r', lines) + "\r");
        }
        return parts;
    }

    /// <summary>One part per array element, as compact JSON. An element that is a JSON string becomes its text, so an
    /// array of HL7 messages splits into the messages themselves.</summary>
    public static IReadOnlyList<string> SplitJsonArray(string text, string? path)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new FormatException($"The payload is not JSON: {ex.Message}", ex);
        }
        var node = root is null ? null : new JsonContent(root).Find(path ?? "");
        if (node is not JsonArray array)
            throw new FormatException(string.IsNullOrWhiteSpace(path) ? "The payload is not a JSON array." : $"'{path}' is not a JSON array.");
        return [.. array.Select(e => e switch
        {
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            null => "null",
            _ => e.ToJsonString(),
        })];
    }

    /// <summary>One part per record, cut from the original text so quoting is kept as it was; with a header row,
    /// every part starts with it.</summary>
    public static IReadOnlyList<string> SplitDelimited(string text, DelimitedSettings? settings)
    {
        var format = new DelimitedFormat(settings ?? new DelimitedSettings());
        var records = format.Read(text);
        var separator = format.Record == "\n" && text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : format.Record;
        string? header = null;
        if (format.Settings.Header && records.Count > 0)
        {
            header = text[records[0].Start..records[0].End];
            records.RemoveAt(0);
        }
        return [.. records.Select(r => header is null ? text[r.Start..r.End] : header + separator + text[r.Start..r.End])];
    }

    /// <summary>One interchange per transaction set: ISA, GS, the ST..SE segments, GE and IEA. GE-01 and IEA-01 are set
    /// to 1 to match; control numbers are kept, so each part can still be traced to the interchange it came from.</summary>
    public static IReadOnlyList<string> SplitX12(string text)
    {
        var x12 = X12Content.Parse(text);
        var parts = new List<string>();
        X12Segment? isa = null, gs = null, iea = null;
        foreach (var s in x12.Segments)
        {
            if (s.Id == "ISA") isa = s;
            else if (s.Id == "IEA") iea = s;
        }
        if (isa is null) throw new FormatException("The interchange has no ISA segment.");

        List<X12Segment>? set = null;
        var sets = new List<(X12Segment Gs, List<X12Segment> Segments)>();
        var groupEnds = new Dictionary<X12Segment, X12Segment>(ReferenceEqualityComparer.Instance);
        foreach (var s in x12.Segments)
        {
            switch (s.Id)
            {
                case "GS":
                    gs = s;
                    break;
                case "ST":
                    if (gs is null) throw new FormatException("A transaction set (ST) appears outside a functional group (GS).");
                    set = [s];
                    break;
                case "SE":
                    if (set is null) throw new FormatException("An SE segment has no matching ST.");
                    set.Add(s);
                    sets.Add((gs!, set));
                    set = null;
                    break;
                case "GE":
                    if (gs is not null) groupEnds[gs] = s;
                    gs = null;
                    break;
                default:
                    set?.Add(s);
                    break;
            }
        }
        if (set is not null) throw new FormatException("A transaction set (ST) is not closed by an SE segment.");
        if (sets.Count == 0) throw new FormatException("The interchange holds no transaction sets (ST to SE).");

        foreach (var (group, segments) in sets)
        {
            var sb = new StringBuilder(x12.Prefix);
            void Append(X12Segment s) => sb.Append(x12.Text(s)).Append(x12.Terminator(s));
            Append(isa);
            Append(group);
            foreach (var s in segments) Append(s);
            var ge = groupEnds.GetValueOrDefault(group);
            Append(WithFirst(ge ?? new X12Segment(["GE", "", Element(group, 6)], isa.Suffix), "1"));
            Append(WithFirst(iea ?? new X12Segment(["IEA", "", Element(isa, 13)], isa.Suffix), "1"));
            parts.Add(sb.ToString());
        }
        return parts;
    }

    private static X12Segment WithFirst(X12Segment s, string value)
    {
        var elements = new List<string>(s.Elements);
        while (elements.Count < 2) elements.Add("");
        elements[1] = value;
        return s with { Elements = elements };
    }

    private static string Element(X12Segment s, int index) => index < s.Elements.Count ? s.Elements[index] : "";

    [GeneratedRegex(@"(?<=^|\r)MSH")]
    private static partial Regex MshRegex();
}
