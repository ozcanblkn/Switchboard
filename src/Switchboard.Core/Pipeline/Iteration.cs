using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>
/// The index placeholders of <c>forEach</c> rules and steps. An iterator names its index (<c>i</c> by default) and
/// writes it where the repeat is: <c>OBX[i]</c> (segments), <c>PID-3[i]</c> (field repetitions), <c>PID-5.i</c>
/// (components, HL7 only), <c>results[i]</c> (JSON arrays), <c>/order/item[i]</c> (XML node sets) or <c>row[i]</c>
/// (delimited records). Inside it the same forms, and <c>${i}</c> in templates, are replaced with the current index,
/// counted the way the data type's own paths count: from 1, except JSON and DICOM paths, which count from 0.
/// </summary>
public static partial class Iteration
{
    public const string DefaultIndex = "i";

    private static readonly ConcurrentDictionary<string, Regex> Regexes = new(StringComparer.Ordinal);

    public static bool IsIndexName(string name) => IndexNameRegex().IsMatch(name);

    /// <summary>Data types whose content can count repeats.</summary>
    public static bool Supports(DataType type) => type is DataType.Hl7v2 or DataType.Json or DataType.Dicom or DataType.Xml or DataType.Delimited;

    /// <summary>The path with its own index replaced by <c>*</c>, the form <see cref="MessageContent.CountRepeats"/> reads, or
    /// null when the index is not in the path exactly once.</summary>
    public static string? Pattern(string path, string index, DataType type)
    {
        var bracket = Bracket(index);
        var matches = bracket.Matches(path).Count;
        var component = type == DataType.Hl7v2 ? Component(index) : null;
        var components = component?.Matches(path).Count ?? 0;
        if (matches + components != 1) return null;
        return matches == 1 ? bracket.Replace(path, "[*]") : component!.Replace(path, ".*");
    }

    /// <summary>Replaces the bound indexes wherever they appear in a path, or in a field reference that is a template.</summary>
    public static string BindPath(string text, IReadOnlyDictionary<string, int>? indexes, DataType type)
    {
        if (indexes is null || indexes.Count == 0) return text;
        foreach (var (name, value) in indexes)
        {
            var v = value.ToString(CultureInfo.InvariantCulture);
            text = Bracket(name).Replace(text, $"[{v}]");
            if (type == DataType.Hl7v2) text = Component(name).Replace(text, "." + v);
            text = text.Replace("${" + name + "}", v, StringComparison.Ordinal);
        }
        return text;
    }

    /// <summary>For values that are templates: <c>${i}</c> becomes the index, and paths inside other placeholders are
    /// bound, so <c>${OBX[i]-5}</c> reads the current repeat; the rest of the text is left alone.</summary>
    public static string BindTemplate(string text, IReadOnlyDictionary<string, int>? indexes, DataType type)
    {
        if (indexes is null || indexes.Count == 0 || !text.Contains("${", StringComparison.Ordinal)) return text;
        return PlaceholderRegex().Replace(text, m =>
        {
            var key = m.Groups[1].Value.Trim();
            return indexes.TryGetValue(key, out var v) ? v.ToString(CultureInfo.InvariantCulture) : "${" + BindPath(m.Groups[1].Value, indexes, type) + "}";
        });
    }

    public static IReadOnlyDictionary<string, int> With(IReadOnlyDictionary<string, int>? indexes, string name, int value)
    {
        var next = indexes is null ? new Dictionary<string, int>(StringComparer.Ordinal) : new Dictionary<string, int>(indexes, StringComparer.Ordinal);
        next[name] = value;
        return next;
    }

    // [i] with optional spaces; an index name never collides with a number, so [2] is left alone
    private static Regex Bracket(string name) => Regexes.GetOrAdd("[" + name, static (_, n) => new Regex(@"\[\s*" + Regex.Escape(n) + @"\s*\]", RegexOptions.CultureInvariant), name);

    // .i after a field, repetition or component number: PID-5.i, PID-3[2].i, PID-5.1.i
    private static Regex Component(string name) => Regexes.GetOrAdd("." + name, static (_, n) => new Regex(@"(?<=[\d\]])\." + Regex.Escape(n) + @"(?![A-Za-z0-9_])", RegexOptions.CultureInvariant), name);

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,15}$")]
    private static partial Regex IndexNameRegex();

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex PlaceholderRegex();
}
