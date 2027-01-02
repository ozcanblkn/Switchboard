using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Hl7;

/// <summary>
/// The checks behind <see cref="Hl7Validation"/>. It reports every violation it finds rather than the first, so a sender
/// fixing a feed sees the whole list in one rejected message.
/// </summary>
public static partial class Hl7Validator
{
    /// <summary>Segments the common message types cannot do without, from the abstract message definitions of HL7 v2.3
    /// to 2.5.1. Kept small on purpose: segments that are optional in some versions (PID in ORU and ORM, PV1 in some
    /// ADT events) are left out, because a false rejection stops a feed.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> BuiltIn = new Dictionary<string, string[]>(StringComparer.Ordinal)
    {
        ["ADT^A01"] = ["EVN", "PID", "PV1"], ["ADT^A02"] = ["EVN", "PID", "PV1"], ["ADT^A03"] = ["EVN", "PID", "PV1"],
        ["ADT^A04"] = ["EVN", "PID", "PV1"], ["ADT^A05"] = ["EVN", "PID", "PV1"], ["ADT^A06"] = ["EVN", "PID", "PV1"],
        ["ADT^A07"] = ["EVN", "PID", "PV1"], ["ADT^A08"] = ["EVN", "PID", "PV1"], ["ADT^A11"] = ["EVN", "PID", "PV1"],
        ["ADT^A12"] = ["EVN", "PID", "PV1"], ["ADT^A13"] = ["EVN", "PID", "PV1"], ["ADT^A28"] = ["EVN", "PID", "PV1"],
        ["ADT^A31"] = ["EVN", "PID", "PV1"], ["ADT^A34"] = ["EVN", "PID", "MRG"], ["ADT^A40"] = ["EVN", "PID", "MRG"],
        ["ORU^R01"] = ["OBR"],
        ["ORM^O01"] = ["ORC"],
        ["SIU^S12"] = ["SCH"], ["SIU^S13"] = ["SCH"], ["SIU^S14"] = ["SCH"], ["SIU^S15"] = ["SCH"], ["SIU^S17"] = ["SCH"],
        ["MDM^T02"] = ["EVN", "PID", "PV1", "TXA"], ["MDM^T04"] = ["EVN", "PID", "PV1", "TXA"],
        ["ACK"] = ["MSA"],
    };

    /// <param name="raw">The text as the parser got it, for the segment separator check.</param>
    public static IReadOnlyList<string> Check(string raw, Hl7Message message, Hl7Validation rules)
    {
        var violations = new List<string>();
        if (!rules.ConvertLineBreaks && raw.Contains('\n', StringComparison.Ordinal))
            violations.Add("segments are separated by line feeds; HL7 requires a carriage return");

        var code = message.Get("MSH-9.1");
        var trigger = message.Get("MSH-9.2");
        if (code.Length == 0) violations.Add("MSH-9.1 (message code) is empty");
        else if (trigger.Length == 0 && code != "ACK") violations.Add("MSH-9.2 (trigger event) is empty");
        if (message.ControlId.Length == 0) violations.Add("MSH-10 (message control id) is empty");
        var version = message.Get("MSH-12.1");
        if (version.Length == 0) violations.Add("MSH-12 (version) is empty");
        else if (rules.Versions.Count > 0 && !rules.Versions.Contains(version, StringComparer.Ordinal))
            violations.Add($"version {version} is not accepted (accepted: {string.Join(", ", rules.Versions)})");

        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (segment, i) in message.Segments.Select((s, i) => (s, i + 1)))
        {
            present.Add(segment.Name);
            if (!SegmentIdRegex().IsMatch(segment.Name)) violations.Add($"segment {i} id '{segment.Name}' is not three upper-case letters or digits starting with a letter");
            else if (segment.Name == "MSH" && i > 1) violations.Add($"segment {i} is a second MSH; split batches before they reach the channel");
            if (rules.MaxFieldLength <= 0) continue;
            for (var f = segment.Name == "MSH" ? 3 : 1; f <= segment.FieldCount; f++)
            {
                var length = segment.GetField(f, 1, null, null, whole: true).Length;
                if (length > rules.MaxFieldLength) violations.Add($"{segment.Name}-{f} in segment {i} is {length} characters, more than {rules.MaxFieldLength}");
            }
        }

        var type = trigger.Length == 0 ? code : $"{code}^{trigger}";
        if (rules.RequiredSegments && BuiltIn.TryGetValue(type, out var needed))
            foreach (var name in needed.Where(n => !present.Contains(n))) violations.Add($"{type} needs a {name} segment");
        foreach (var profile in rules.Profiles.Where(p => Matches(p.MessageType, code, trigger)))
        {
            foreach (var name in profile.Segments.Where(n => !present.Contains(n))) violations.Add($"{type} needs a {name} segment (profile {profile.MessageType})");
            foreach (var path in profile.Fields.Where(p => !message.Exists(p))) violations.Add($"{path} is empty (profile {profile.MessageType})");
        }
        return violations;
    }

    /// <summary>"ADT^A01", "ADT^*" or "ADT" (every trigger event of ADT), or "*".</summary>
    public static bool Matches(string pattern, string code, string trigger)
    {
        var p = pattern.Trim();
        if (p == "*") return true;
        var caret = p.IndexOf('^', StringComparison.Ordinal);
        if (caret < 0) return p == code;
        return p[..caret] == code && (p[(caret + 1)..] is "*" or "" || p[(caret + 1)..] == trigger);
    }

    public static bool IsMessageTypePattern(string pattern) => MessageTypeRegex().IsMatch(pattern.Trim());

    public static bool IsSegmentId(string id) => SegmentIdRegex().IsMatch(id);

    [GeneratedRegex("^[A-Z][A-Z0-9]{2}$")]
    private static partial Regex SegmentIdRegex();

    [GeneratedRegex(@"^(?:\*|[A-Z][A-Z0-9]{2}(?:\^(?:\*|[A-Z0-9]{3}))?)$")]
    private static partial Regex MessageTypeRegex();
}
