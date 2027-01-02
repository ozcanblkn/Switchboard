using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Switchboard.Migration;

/// <summary>A line of script that still needs a person: it uses E4X or an API Switchboard does not have.</summary>
public sealed record ScriptLine(int Line, string Text);

/// <summary>What <see cref="E4xRewriter.Rewrite"/> did to a script.</summary>
public sealed record ScriptRewrite
{
    public required string Code { get; init; }
    /// <summary>Number of expressions rewritten to the path API or to map calls.</summary>
    public int Rewrites { get; init; }
    /// <summary>Lines that still use E4X after the rewrite.</summary>
    public IReadOnlyList<ScriptLine> E4xLines { get; init; } = [];
    /// <summary>Mirth-only objects and functions the script uses, e.g. <c>DatabaseConnectionFactory</c>.</summary>
    public IReadOnlyList<string> MirthApis { get; init; } = [];
}

/// <summary>
/// Rewrites the common E4X idioms of Mirth scripts to Switchboard's path API. Only patterns whose meaning is certain
/// are changed; everything else is left as written and reported, because a wrong automatic rewrite in a clinical
/// interface is worse than an honest "please rewrite this line".
/// </summary>
/// <remarks>
/// Rewritten:
/// <list type="bullet">
/// <item><c>msg['PID']['PID.3']['PID.3.1'].toString()</c> becomes <c>msg.get('PID-3.1')</c>, and <c>msg.PID['PID.3']</c> is read the same way;</item>
/// <item><c>msg['PID']['PID.8'] = 'F';</c> (a whole statement on one line) becomes <c>msg.set('PID-8', 'F');</c>;</item>
/// <item>segment and repetition indexes, literal or a variable: <c>msg['OBX'][i]['OBX.5']</c> addresses <c>'OBX[' + (i + 1) + ']-5'</c>;</item>
/// <item><c>msg['OBX'].length()</c> becomes <c>msg.count('OBX')</c>;</item>
/// <item><c>$c('k')</c>, <c>$c('k', v)</c> and the same for <c>$gc</c>, <c>$g</c>, <c>$r</c>, <c>$s</c> become map calls;</item>
/// <item><c>UUIDGenerator.getUUID()</c> becomes <c>uuid()</c>.</item>
/// </list>
/// A bare reference without <c>.toString()</c> is an XML list in Mirth, not a string, so it is left alone.
/// </remarks>
public static partial class E4xRewriter
{
    private const string Ident = @"[A-Za-z_$][\w$]*";

    // msg['SEG'][i]['SEG.n'][r]['SEG.n.m']['SEG.n.m.s'], quotes either kind, indexes optional; msg.SEG is the same
    // E4X property access as msg['SEG'] (the field names hold a dot, so they are always in brackets)
    private const string Reference =
        @"\bmsg\s*(?:\[\s*(?<q>['""])(?<seg>[A-Z][A-Z0-9]{2})\k<q>\s*\]|\.\s*(?<seg>[A-Z][A-Z0-9]{2})\b)" +
        @"(?:\s*\[\s*(?<segIdx>\d+|" + Ident + @")\s*\])?" +
        @"(?:\s*\[\s*(?<q2>['""])\k<seg>\.(?<field>\d+)\k<q2>\s*\]" +
        @"(?:\s*\[\s*(?<repIdx>\d+|" + Ident + @")\s*\])?" +
        @"(?:\s*\[\s*(?<q3>['""])\k<seg>\.\k<field>\.(?<comp>\d+)\k<q3>\s*\]" +
        @"(?:\s*\[\s*(?<q4>['""])\k<seg>\.\k<field>\.\k<comp>\.(?<sub>\d+)\k<q4>\s*\])?)?)";

    /// <summary>Converts a field reference as the rule builder and mapper write it (with or without
    /// <c>.toString()</c>) to an HL7 path, or returns null when it is anything else.</summary>
    public static string? ToPath(string expression)
    {
        var m = WholeReferenceRegex().Match(expression.Trim());
        if (!m.Success || !m.Groups["field"].Success) return null;
        var parts = PathParts(m);
        return parts.All(p => p.Literal) ? string.Concat(parts.Select(p => p.Text)) : null;
    }

    /// <summary>Like <see cref="ToPath(string)"/>, inside Mirth iterators: an index that is one of
    /// <paramref name="indexVariables"/> becomes the same placeholder in the path, so
    /// <c>msg['OBX'][i]['OBX.5']['OBX.5.1']</c> becomes <c>OBX[i]-5.1</c>. Mirth counts iterations from 0 and
    /// Switchboard's HL7 indexes from 1, so both address the same repeat.</summary>
    public static string? ToPath(string expression, IReadOnlyCollection<string> indexVariables)
    {
        if (indexVariables.Count == 0) return ToPath(expression);
        var m = WholeReferenceRegex().Match(expression.Trim());
        if (!m.Success || !m.Groups["field"].Success) return null;
        return Bound(PathParts(m), indexVariables);
    }

    /// <summary>Converts the target of a Mirth iterator to a forEach path with <paramref name="variable"/> where the
    /// repeat is: <c>msg['OBX']</c> becomes <c>OBX[i]</c>, <c>msg['PID']['PID.3']</c> becomes <c>PID-3[i]</c> and,
    /// inside another iterator, <c>msg['OBX'][j]['OBX.5']</c> becomes <c>OBX[j]-5[i]</c>. Null for anything else,
    /// components included, which E4X does not repeat.</summary>
    public static string? ToIteratorTarget(string expression, string variable, IReadOnlyCollection<string> indexVariables)
    {
        // a whole segment list is not a field reference, which always names a field
        if (SegmentListRegex().Match(expression.Trim()) is { Success: true } list) return $"{list.Groups["seg"].Value}[{variable}]";
        var m = WholeReferenceRegex().Match(expression.Trim());
        if (!m.Success || m.Groups["comp"].Success) return null;
        if (m.Groups["field"].Success ? m.Groups["repIdx"].Success : m.Groups["segIdx"].Success) return null;
        return Bound(PathParts(m), indexVariables) is { } path ? $"{path}[{variable}]" : null;
    }

    private static string? Bound(List<Part> parts, IReadOnlyCollection<string> indexVariables)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Count; i++)
        {
            if (parts[i].Literal) { sb.Append(parts[i].Text); continue; }
            // AddIndex wrote "[", "(name + 1)", "]"; the placeholder replaces all three
            var name = IndexVariableRegex().Match(parts[i].Text) is { Success: true } v ? v.Groups[1].Value : null;
            if (name is null || !indexVariables.Contains(name)) return null;
            sb.Length--;
            sb.Append('[').Append(name).Append(']');
            i++;
        }
        return sb.ToString();
    }

    /// <summary>Parses a JavaScript string literal such as <c>'ADT'</c> or <c>"A01"</c>; null when the text is not one.</summary>
    public static string? StringLiteral(string expression)
    {
        var m = StringLiteralRegex().Match(expression.Trim());
        if (!m.Success) return null;
        var body = m.Groups["body"].Value;
        var sb = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] != '\\' || i == body.Length - 1)
            {
                sb.Append(body[i]);
                continue;
            }
            var c = body[++i];
            sb.Append(c switch { 'n' => '\n', 'r' => '\r', 't' => '\t', _ => c });
        }
        return sb.ToString();
    }

    public static string Quote(string value) =>
        "'" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "\\'", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "'";

    public static ScriptRewrite Rewrite(string code)
    {
        var count = 0;
        var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            if (IsComment(lines[i])) continue;
            var assignment = AssignmentRegex().Match(lines[i]);
            if (assignment.Success && assignment.Groups["field"].Success)
            {
                var value = RewriteValues(assignment.Groups["rhs"].Value, ref count);
                lines[i] = $"{assignment.Groups["indent"].Value}msg.set({PathExpression(assignment)}, {value});{assignment.Groups["tail"].Value}";
                count++;
                continue;
            }
            lines[i] = RewriteValues(lines[i], ref count);
        }
        var rewritten = string.Join('\n', lines);
        return new ScriptRewrite
        {
            Code = rewritten,
            Rewrites = count,
            E4xLines = FindE4x(rewritten),
            MirthApis = FindMirthApis(rewritten),
        };
    }

    /// <summary>Lines that use E4X: XML property access on <c>msg</c> or <c>tmp</c>, XML literals, <c>for each</c>,
    /// descendant and attribute axes, and the XML methods.</summary>
    public static IReadOnlyList<ScriptLine> FindE4x(string code)
    {
        var lines = code.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        return [.. lines.Select((text, i) => new ScriptLine(i + 1, text.Trim()))
            .Where(l => !IsComment(l.Text) && E4xRegex().IsMatch(l.Text))];
    }

    /// <summary>Mirth objects the sandbox does not provide, and members of the ones it does (DateUtil, XmlUtil,
    /// JsonUtil) that it does not implement, such as <c>DateUtil.getDate</c> being fine but <c>XmlUtil.toJson</c> not.</summary>
    public static IReadOnlyList<string> FindMirthApis(string code) =>
        [.. MirthApiRegex().Matches(code).Select(m => m.Groups["api"].Value.TrimEnd('(', '.', ' '))
            .Concat(UtilityMemberRegex().Matches(code).Where(m => !Supported(m.Groups["object"].Value).Contains(m.Groups["member"].Value))
                .Select(m => $"{m.Groups["object"].Value}.{m.Groups["member"].Value}"))
            .Distinct(StringComparer.Ordinal)];

    private static IReadOnlySet<string> Supported(string utility) => utility switch
    {
        "DateUtil" => Scripting.DateUtilScript.Members,
        "XmlUtil" => Scripting.XmlUtilScript.Members,
        _ => Scripting.JsonUtilScript.Members,
    };

    private static string RewriteValues(string line, ref int count)
    {
        var n = 0;
        line = ToStringRegex().Replace(line, m =>
        {
            if (!m.Groups["field"].Success) return m.Value;
            n++;
            return $"msg.get({PathExpression(m)})";
        });
        line = LengthRegex().Replace(line, m =>
        {
            n++;
            return $"msg.count('{m.Groups["seg"].Value}')";
        });
        line = MapShortcutRegex().Replace(line, m =>
        {
            n++;
            var map = m.Groups["map"].Value switch
            {
                "c" => "channelMap",
                "gc" => "globalChannelMap",
                "g" => "globalMap",
                "r" => "responseMap",
                _ => "sourceMap",
            };
            return m.Groups["end"].Value == ")" ? $"{map}.get({m.Groups["key"].Value})" : $"{map}.put({m.Groups["key"].Value},";
        });
        line = UuidRegex().Replace(line, _ =>
        {
            n++;
            return "uuid()";
        });
        count += n;
        return line;
    }

    private readonly record struct Part(string Text, bool Literal);

    private static List<Part> PathParts(Match m)
    {
        var parts = new List<Part> { new(m.Groups["seg"].Value, true) };
        AddIndex(parts, m.Groups["segIdx"]);
        if (m.Groups["field"].Success)
        {
            parts.Add(new("-" + m.Groups["field"].Value, true));
            AddIndex(parts, m.Groups["repIdx"]);
            if (m.Groups["comp"].Success) parts.Add(new("." + m.Groups["comp"].Value, true));
            if (m.Groups["sub"].Success) parts.Add(new("." + m.Groups["sub"].Value, true));
        }
        return parts;
    }

    // E4X indexes from 0, HL7 paths from 1; the first occurrence needs no index at all
    private static void AddIndex(List<Part> parts, Group index)
    {
        if (!index.Success) return;
        if (int.TryParse(index.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
        {
            if (n > 0) parts.Add(new($"[{n + 1}]", true));
            return;
        }
        parts.Add(new("[", true));
        parts.Add(new($"({index.Value} + 1)", false));
        parts.Add(new("]", true));
    }

    private static string PathExpression(Match m)
    {
        var sb = new StringBuilder();
        var literal = new StringBuilder();
        foreach (var part in PathParts(m))
        {
            if (part.Literal)
            {
                literal.Append(part.Text);
                continue;
            }
            sb.Append('\'').Append(literal).Append("' + ").Append(part.Text).Append(" + ");
            literal.Clear();
        }
        sb.Append('\'').Append(literal).Append('\'');
        return sb.ToString();
    }

    private static bool IsComment(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("//", StringComparison.Ordinal) || t.StartsWith("/*", StringComparison.Ordinal) || t.StartsWith('*');
    }

    [GeneratedRegex("^" + Reference + @"(?:\s*\.\s*toString\s*\(\s*\))?$")]
    private static partial Regex WholeReferenceRegex();

    [GeneratedRegex(Reference + @"\s*\.\s*toString\s*\(\s*\)")]
    private static partial Regex ToStringRegex();

    // only a complete statement on one line: anything spanning lines is left for a person
    [GeneratedRegex(@"^(?<indent>\s*)" + Reference + @"\s*=(?!=)\s*(?<rhs>[^;]+?)\s*;(?<tail>\s*(?://.*)?)$")]
    private static partial Regex AssignmentRegex();

    [GeneratedRegex(@"\bmsg\s*(?:\[\s*(?<q>['""])(?<seg>[A-Z][A-Z0-9]{2})\k<q>\s*\]|\.\s*(?<seg>[A-Z][A-Z0-9]{2}))\s*\.\s*length\s*\(\s*\)")]
    private static partial Regex LengthRegex();

    [GeneratedRegex(@"(?<![\w$])\$(?<map>gc|c|g|r|s)\(\s*(?<key>'[^'\\\r\n]*'|""[^""\\\r\n]*"")\s*(?<end>\)|,)")]
    private static partial Regex MapShortcutRegex();

    [GeneratedRegex(@"\bUUIDGenerator\s*\.\s*getUUID\s*\(\s*\)")]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"^msg\s*(?:\[\s*(?<q>['""])(?<seg>[A-Z][A-Z0-9]{2})\k<q>\s*\]|\.\s*(?<seg>[A-Z][A-Z0-9]{2}))$")]
    private static partial Regex SegmentListRegex();

    [GeneratedRegex(@"^\((\w+) \+ 1\)$")]
    private static partial Regex IndexVariableRegex();

    [GeneratedRegex(@"^(?<q>['""])(?<body>(?:\\.|(?!\k<q>).)*)\k<q>$")]
    private static partial Regex StringLiteralRegex();

    [GeneratedRegex(@"\b(?:msg|tmp)\s*(?:\[|\.\.|\.\s*[A-Z][A-Z0-9]{2}\b)|\bnew\s+XML(?:List)?\s*\(|\bfor\s+each\s*\(|\bdelete\s+(?:msg|tmp)\b|\.@[A-Za-z*]|\w\.\.[A-Za-z*]" +
        @"|\.\s*(?:children|descendants|elements|appendChild|prependChild|insertChildAfter|insertChildBefore|text|length|toXMLString|localName|attributes)\s*\(\s*\)" +
        @"|(?:=|\breturn|\()\s*<[A-Za-z][\w.:-]*[\s>/]")]
    private static partial Regex E4xRegex();

    [GeneratedRegex(@"(?<api>\$(?:co|secrets)\s*\(|\b(?:DatabaseConnectionFactory|FileUtil|SerializerFactory|SMTPConnectionFactory|HTTPUtil|AttachmentUtil|ChannelUtil|ContextFactory|ResponseFactory|VMRouter|NCPDPUtil|DICOMUtil|Status|connectorMessage|connectorMap|replacer|alerts|importPackage|importClass|Packages|createSegment|createSegmentAfter|getArrayOrXmlLength)\b(?=\s*[.(])|\b(?:java|javax|org\.apache|com\.mirth)\s*\.)")]
    private static partial Regex MirthApiRegex();

    [GeneratedRegex(@"\b(?<object>DateUtil|XmlUtil|JsonUtil)\s*\.\s*(?<member>[A-Za-z_]\w*)")]
    private static partial Regex UtilityMemberRegex();
}
