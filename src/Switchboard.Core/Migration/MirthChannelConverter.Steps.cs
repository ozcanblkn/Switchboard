using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Switchboard.Channels;

namespace Switchboard.Migration;

internal sealed partial class MirthChannelConverter
{
    // ---------------------------------------------------------------- filters

    private FilterDefinition? ConvertFilter(XElement? filter, string scope)
    {
        if (filter is null) return null;
        if (filter.Element("rules")?.HasElements == true)
        {
            Manual($"{scope} filter", "The filter is in the format used before Mirth 3.5 and was not converted. Export the channel from Mirth 3.5 or later, or write the rules by hand.");
            return null;
        }
        var elements = Ordered(filter.Element("elements"));
        if (elements.Count == 0) return null;

        var rules = new List<FilterRule>();
        var operators = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (rule, index) in elements.Select((r, i) => (r, i + 1)))
        {
            var name = Text(rule, "name") is { Length: > 0 } n ? n : null;
            var element = $"{scope} filter rule {index}{(name is null ? "" : $" '{name}'")}";
            if (string.Equals(Text(rule, "enabled"), "false", StringComparison.OrdinalIgnoreCase))
            {
                Info(element, "The rule was disabled in Mirth and was left out.");
                continue;
            }
            // the first rule's operator joins it to nothing
            if (rules.Count > 0 && Text(rule, "operator") is "AND" or "OR") operators.Add(Text(rule, "operator")!);

            var kind = rule.Name.LocalName;
            if (kind.EndsWith("RuleBuilderRule", StringComparison.Ordinal)) rules.Add(RuleBuilderRule(rule, name, element));
            else if (kind.EndsWith("JavaScriptRule", StringComparison.Ordinal))
                rules.Add(new FilterRule { Name = name, Op = FilterOperator.Script, Script = Script(Text(rule, "script") ?? "return true;", element) });
            else Manual(element, $"The {Plugin(kind)} rule type is not supported and was left out. Write an equivalent script rule.");
        }
        if (rules.Count == 0) return null;

        var mode = operators.Count == 1 && operators.Contains("OR") ? FilterMode.Any : FilterMode.All;
        if (operators.Count > 1)
            Manual($"{scope} filter", "The rules mix AND and OR, which Switchboard cannot express in one rule list; they are combined with AND. Merge them into a script rule if the mixture matters.");
        return new FilterDefinition { Mode = mode, Rules = rules };
    }

    private FilterRule RuleBuilderRule(XElement rule, string? name, string element)
    {
        var field = Text(rule, "field") ?? "";
        var condition = Text(rule, "condition") ?? "EQUALS";
        var rawValues = rule.Element("values")?.Elements().Select(v => v.Value).ToList() ?? [];
        var literals = rawValues.Select(E4xRewriter.StringLiteral).ToList();
        var path = _dataType == DataType.Hl7v2 ? E4xRewriter.ToPath(field) : null;

        if (path is not null && literals.All(l => l is not null))
        {
            var values = literals.Select(l => l!).ToList();
            FilterRule? declarative = (condition, values.Count) switch
            {
                ("EXISTS", _) => new FilterRule { Field = path, Op = FilterOperator.Exists },
                ("NOT_EXIST", _) => new FilterRule { Field = path, Op = FilterOperator.NotExists },
                ("EQUALS", 1) => new FilterRule { Field = path, Op = FilterOperator.Equals, Value = values[0] },
                ("EQUALS", > 1) => new FilterRule { Field = path, Op = FilterOperator.In, Values = values },
                ("NOT_EQUAL", 1) => new FilterRule { Field = path, Op = FilterOperator.NotEquals, Value = values[0] },
                ("NOT_EQUAL", > 1) => new FilterRule { Field = path, Op = FilterOperator.NotIn, Values = values },
                ("CONTAINS", 1) => new FilterRule { Field = path, Op = FilterOperator.Contains, Value = values[0] },
                ("NOT_CONTAIN", 1) => new FilterRule { Field = path, Op = FilterOperator.Contains, Value = values[0], Negate = true },
                _ => null,
            };
            if (declarative is not null) return declarative with { Name = name };
        }

        // anything the declarative rules cannot say becomes the equivalent script, reviewed like any other script
        var subject = path is not null ? $"msg.get('{path}')" : field;
        var script = RuleScript(condition, subject, rawValues);
        if (script is null)
        {
            Manual(element, $"The condition {condition} is not supported. Write a script rule.");
            return new FilterRule { Name = name, Op = FilterOperator.Script, Script = "return false;" };
        }
        Info(element, "The rule was converted to a script rule because its field or values are not plain HL7 paths and strings.");
        return new FilterRule { Name = name, Op = FilterOperator.Script, Script = Script(script, element) };
    }

    private static string? RuleScript(string condition, string subject, IReadOnlyList<string> values)
    {
        var list = "[" + string.Join(", ", values) + "]";
        return condition switch
        {
            "EXISTS" => $"return String({subject}).length > 0;",
            "NOT_EXIST" => $"return String({subject}).length == 0;",
            "EQUALS" => $"var value = String({subject});\nreturn {list}.some(function (v) {{ return value == v; }});",
            "NOT_EQUAL" => $"var value = String({subject});\nreturn !{list}.some(function (v) {{ return value == v; }});",
            "CONTAINS" => $"var value = String({subject});\nreturn {list}.some(function (v) {{ return value.indexOf(v) >= 0; }});",
            "NOT_CONTAIN" => $"var value = String({subject});\nreturn !{list}.some(function (v) {{ return value.indexOf(v) >= 0; }});",
            _ => null,
        };
    }

    // ---------------------------------------------------------------- transformers

    private IReadOnlyList<TransformStep> ConvertSteps(XElement? transformer, string scope)
    {
        if (transformer is null) return [];
        if (transformer.Element("steps")?.HasElements == true)
        {
            Manual(scope, "The transformer is in the format used before Mirth 3.5 and was not converted. Export the channel from Mirth 3.5 or later, or write the steps by hand.");
            return [];
        }
        if (Text(transformer, "outboundTemplate") is { Length: > 0 } && scope.EndsWith(" transformer", StringComparison.Ordinal) && !scope.Contains("response", StringComparison.Ordinal))
            Warn(scope, "The transformer has an outbound message template. Switchboard has none: build the outgoing message in a script step and assign it to tmp.");

        var steps = new List<TransformStep>();
        foreach (var (step, index) in Ordered(transformer.Element("elements")).Select((s, i) => (s, i + 1)))
        {
            var name = Text(step, "name") is { Length: > 0 } n ? n : null;
            var element = $"{scope} step {index}{(name is null ? "" : $" '{name}'")}";
            var enabled = !string.Equals(Text(step, "enabled"), "false", StringComparison.OrdinalIgnoreCase);
            var kind = step.Name.LocalName;
            IEnumerable<TransformStep> converted;
            if (kind.EndsWith("MapperStep", StringComparison.Ordinal)) converted = [MapperStep(step, element)];
            else if (kind.EndsWith("MessageBuilderStep", StringComparison.Ordinal)) converted = MessageBuilderStep(step, element);
            else if (kind.EndsWith("JavaScriptStep", StringComparison.Ordinal)) converted = [new ScriptStep { Code = Script(Text(step, "script") ?? "", element) }];
            else
            {
                Manual(element, $"The {Plugin(kind)} step type is not supported and was left out. Write an equivalent script step.");
                continue;
            }
            steps.AddRange(converted.Select(s => s with { Name = name, Enabled = enabled }));
        }
        return steps;
    }

    private TransformStep MapperStep(XElement step, string element)
    {
        var variable = Text(step, "variable") ?? "";
        var mapping = Text(step, "mapping") ?? "";
        var defaultValue = Text(step, "defaultValue") ?? "";
        var replacements = Replacements(step);
        var (map, mapObject) = (Text(step, "scope") ?? "CHANNEL") switch
        {
            "RESPONSE" => ("response", "responseMap"),
            "GLOBAL" => ("global", "globalMap"),
            "GLOBAL_CHANNEL" => ("globalChannel", "globalChannelMap"),
            "CONNECTOR" => ("channel", "channelMap"),
            _ => ("channel", "channelMap"),
        };
        if (Text(step, "scope") == "CONNECTOR")
            Info(element, "Mirth stored the value in the connector map. Switchboard has no connector map; it goes into channelMap.");

        var path = _dataType == DataType.Hl7v2 ? E4xRewriter.ToPath(mapping) : null;
        if (path is not null && IsEmptyDefault(defaultValue) && replacements.Count == 0)
            return new ToMapStep { Key = variable, Field = path, Map = map };

        var code = new StringBuilder();
        code.Append("var value = ").Append(path is not null ? $"msg.get('{path}')" : mapping).Append(";\n");
        AppendValueHandling(code, defaultValue, replacements);
        code.Append(mapObject).Append(".put(").Append(E4xRewriter.Quote(variable)).Append(", value);");
        if (path is not null) Info(element, "The mapping has a default value or replacements, so it was converted to a script step.");
        return new ScriptStep { Code = Script(code.ToString(), element) };
    }

    private IEnumerable<TransformStep> MessageBuilderStep(XElement step, string element)
    {
        var target = Text(step, "messageSegment") ?? "";
        var mapping = Text(step, "mapping") ?? "";
        var defaultValue = Text(step, "defaultValue") ?? "";
        var replacements = Replacements(step);
        var targetPath = _dataType == DataType.Hl7v2 ? E4xRewriter.ToPath(target) : null;

        if (targetPath is not null && IsEmptyDefault(defaultValue))
        {
            TransformStep? main = null;
            if (E4xRewriter.StringLiteral(mapping) is { } literal && !literal.Contains("${", StringComparison.Ordinal))
                main = new SetStep { Field = targetPath, Value = literal };
            else if (E4xRewriter.ToPath(mapping) is { } from)
                main = new CopyStep { From = from, To = targetPath };
            else if (MapRead().Match(mapping.Trim()) is { Success: true } read)
                main = new SetStep { Field = targetPath, Value = "${" + read.Groups["key"].Value + "}" };

            var literalReplacements = replacements.Select(r => (Pattern: E4xRewriter.StringLiteral(r.Pattern), Replacement: E4xRewriter.StringLiteral(r.Replacement))).ToList();
            if (main is not null && literalReplacements.All(r => r.Pattern is not null && r.Replacement is not null))
            {
                // Mirth applies replacements as global regular expressions, which is what a replace step does;
                // reading a field into itself only to run replacements needs no copy step
                var replaces = literalReplacements.Select(r => new ReplaceStep { Field = targetPath, Pattern = r.Pattern!, Replacement = r.Replacement! });
                return main is CopyStep { From: var from } && from == targetPath && literalReplacements.Count > 0 ? [.. replaces] : [main, .. replaces];
            }
        }

        var code = new StringBuilder();
        code.Append("var value = ").Append(E4xRewriter.ToPath(mapping) is { } p && _dataType == DataType.Hl7v2 ? $"msg.get('{p}')" : mapping).Append(";\n");
        AppendValueHandling(code, defaultValue, replacements);
        if (targetPath is not null) code.Append("msg.set('").Append(targetPath).Append("', value);");
        else code.Append(target).Append(" = value;");
        return [new ScriptStep { Code = Script(code.ToString(), element) }];
    }

    // the order of Mirth's validate(): an empty value takes the default first, then the replacements run on the result,
    // so a replacement that empties a value does not bring the default back, and replacements also apply to the default
    private static void AppendValueHandling(StringBuilder code, string defaultValue, IReadOnlyList<(string Pattern, string Replacement)> replacements)
    {
        if (!IsEmptyDefault(defaultValue))
            code.Append("if (value === undefined || value === null || String(value) === '') value = ").Append(defaultValue).Append(";\n");
        foreach (var (pattern, replacement) in replacements)
            code.Append("value = String(value).replace(new RegExp(").Append(pattern).Append(", 'g'), ").Append(replacement).Append(");\n");
    }

    private static List<(string Pattern, string Replacement)> Replacements(XElement step) =>
        [.. (step.Element("replacements")?.Elements() ?? [])
            .Select(pair => (Pattern: Text(pair, "left") ?? "", Replacement: Text(pair, "right") ?? ""))
            .Where(r => r.Pattern.Length > 0)];

    private static bool IsEmptyDefault(string value) => value.Trim() is "" or "''" or "\"\"";

    private static List<XElement> Ordered(XElement? elements) =>
        [.. (elements?.Elements() ?? []).OrderBy(e => Int(e, "sequenceNumber") ?? 0)];

    // com.mirth.connect.plugins.xsltstep.XsltStep -> XsltStep
    private static string Plugin(string elementName) => elementName[(elementName.LastIndexOf('.') + 1)..];

    // $('key'), $c('key'), channelMap.get('key') and the like: read a map value
    [GeneratedRegex(@"^(?:\$|\$c|\$co|\$r|\$g|\$gc|\$s|(?:channel|response|global|globalChannel|source)Map\.get)\(\s*(['""])(?<key>[\w.-]+)\1\s*\)(?:\.toString\(\))?$")]
    private static partial Regex MapRead();
}
