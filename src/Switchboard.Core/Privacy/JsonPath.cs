using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchboard.Privacy;

/// <summary>
/// The part of JSONPath that selecting values to mask needs: <c>$.a.b</c>, <c>$['a']</c>, <c>$.a[0]</c>,
/// <c>$.a[*]</c>, <c>$.*</c> and recursive descent <c>$..name</c>. Filters and slices are not supported.
/// </summary>
public sealed partial class JsonPath
{
    private readonly List<(bool Descend, string? Name, int? Index)> _steps;

    private JsonPath(string text, List<(bool, string?, int?)> steps)
    {
        Text = text;
        _steps = steps;
    }

    public string Text { get; }

    /// <exception cref="ArgumentException">The path is not in the supported subset.</exception>
    public static JsonPath Parse(string text)
    {
        var path = text.Trim();
        if (!path.StartsWith('$')) throw new ArgumentException($"JSON path '{text}' must start with $.", nameof(text));
        var steps = new List<(bool, string?, int?)>();
        var position = 1;
        while (position < path.Length)
        {
            var m = StepRegex().Match(path, position);
            if (!m.Success || m.Index != position)
                throw new ArgumentException($"JSON path '{text}' is not supported at position {position + 1}. Use forms like $.patient.name, $..birthDate or $.items[*].id.", nameof(text));
            var descend = m.Groups["dots"].Value == "..";
            if (m.Groups["index"].Success) steps.Add((descend, null, int.Parse(m.Groups["index"].Value, CultureInfo.InvariantCulture)));
            else
            {
                var name = m.Groups["name"].Success ? m.Groups["name"].Value : m.Groups["quoted"].Value;
                steps.Add((descend, name == "*" ? null : name, null));
            }
            position += m.Length;
        }
        return new JsonPath(path, steps);
    }

    public IEnumerable<JsonNode> Select(JsonNode root)
    {
        IEnumerable<JsonNode> current = [root];
        foreach (var (descend, name, index) in _steps)
        {
            var from = descend ? current.SelectMany(SelfAndDescendants) : current;
            current = from.SelectMany(node => Children(node, name, index)).Distinct(ReferenceEqualityComparer.Instance).Cast<JsonNode>().ToList();
        }
        return current;
    }

    private static IEnumerable<JsonNode> Children(JsonNode node, string? name, int? index)
    {
        switch (node)
        {
            case JsonObject obj when index is null:
                if (name is null) return obj.Select(p => p.Value).OfType<JsonNode>();
                return obj.TryGetPropertyValue(name, out var child) && child is not null ? [child] : [];
            case JsonArray array:
                if (index is { } i) return i < array.Count && array[i] is { } item ? [item] : [];
                return name is null ? array.OfType<JsonNode>() : [];
            default:
                return [];
        }
    }

    private static IEnumerable<JsonNode> SelfAndDescendants(JsonNode node)
    {
        yield return node;
        IEnumerable<JsonNode?> children = node switch
        {
            JsonObject obj => obj.Select(p => p.Value),
            JsonArray array => array,
            _ => [],
        };
        foreach (var child in children.OfType<JsonNode>())
            foreach (var d in SelfAndDescendants(child)) yield return d;
    }

    public override string ToString() => Text;

    // .name  ..name  .*  ..*  [0]  [*]  ['name']  ["name"], each bracket form optionally after ..
    [GeneratedRegex("""\G(?:(?<dots>\.\.?)(?<name>\*|[A-Za-z_$][\w$-]*)|(?<dots>\.\.)?\[(?:(?<index>\d+)|(?<name>\*)|'(?<quoted>[^']*)'|"(?<quoted>[^"]*)")\])""")]
    private static partial Regex StepRegex();
}
