using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Scripting;

/// <summary>One value of the configuration map. A secret (flagged, or with a name like <c>lab.password</c>) is
/// redacted for readers who may not see credentials; <c>${env:NAME}</c> values are resolved when they are read.</summary>
public sealed record ConfigurationEntry
{
    public required string Key { get; init; }
    public string Value { get; init; } = "";
    public bool Secret { get; init; }
    public string? Description { get; init; }

    public bool IsSecret => Secret || SecretRedactor.IsSecretName(Key);
}

/// <summary>
/// <c>config/configuration.json</c>: settings that differ between servers (host names, ports, folders) kept out of
/// the channel files, so the same channels run on a test and a live server. Scripts read them with
/// <c>configurationMap.get(key)</c> or <c>$cfg(key)</c>, templates with <c>${cfg:key}</c>.
/// </summary>
/// <remarks>The file is a JSON object. A value is either a string, or an object with <c>value</c> and optionally
/// <c>secret</c> and <c>description</c>.</remarks>
public sealed partial class ConfigurationMap
{
    private volatile IReadOnlyDictionary<string, ConfigurationEntry> _entries = new Dictionary<string, ConfigurationEntry>();

    public IReadOnlyList<ConfigurationEntry> Entries => [.. _entries.Values.OrderBy(e => e.Key, StringComparer.Ordinal)];

    /// <summary>The value with <c>${env:NAME}</c> expanded, or null for an unknown key.</summary>
    public string? Get(string key) => _entries.TryGetValue(key, out var e) ? Template.ResolveEnvironment(e.Value) : null;

    public bool Contains(string key) => _entries.ContainsKey(key);

    public void Load(IEnumerable<ConfigurationEntry> entries) =>
        _entries = entries.GroupBy(e => e.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);

    public static IReadOnlyList<ConfigurationEntry> Parse(string json)
    {
        var node = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        if (node is not JsonObject obj) throw new JsonException("configuration.json must hold a JSON object of key: value pairs.");
        var entries = new List<ConfigurationEntry>();
        foreach (var (key, value) in obj)
        {
            entries.Add(value switch
            {
                JsonValue v when v.TryGetValue(out string? text) => new ConfigurationEntry { Key = key, Value = text },
                JsonValue v => new ConfigurationEntry { Key = key, Value = v.ToJsonString() },
                JsonObject o => new ConfigurationEntry
                {
                    Key = key,
                    Value = o["value"] is JsonValue ov ? ov.TryGetValue(out string? s) ? s : ov.ToJsonString() : "",
                    Secret = o["secret"] is JsonValue sv && sv.TryGetValue(out bool b) && b,
                    Description = o["description"] is JsonValue dv && dv.TryGetValue(out string? d) && d.Length > 0 ? d : null,
                },
                _ => throw new JsonException($"configuration.json: '{key}' must be a string or an object with a value."),
            });
        }
        return entries;
    }

    /// <summary>Plain entries are written as strings, the rest as objects, keys in order so diffs stay small.</summary>
    public static string Serialize(IEnumerable<ConfigurationEntry> entries)
    {
        var obj = new JsonObject();
        foreach (var e in entries.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!e.Secret && e.Description is null) obj[e.Key] = e.Value;
            else
            {
                var o = new JsonObject { ["value"] = e.Value };
                if (e.Secret) o["secret"] = true;
                if (e.Description is { } d) o["description"] = d;
                obj[e.Key] = o;
            }
        }
        return obj.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    public static IReadOnlyList<string> Validate(IEnumerable<ConfigurationEntry> entries)
    {
        var errors = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            if (!KeyRegex().IsMatch(e.Key)) errors.Add($"'{e.Key}': use 1–128 letters, digits, dots, dashes, underscores and colons.");
            else if (!seen.Add(e.Key)) errors.Add($"'{e.Key}' is used twice.");
        }
        return errors;
    }

    /// <summary>Secret values masked, unless they only reference an environment variable.</summary>
    public static IReadOnlyList<ConfigurationEntry> Redact(IEnumerable<ConfigurationEntry> entries) =>
        [.. entries.Select(e => e.IsSecret && e.Value.Length > 0 && !EnvironmentOnly().IsMatch(e.Value) ? e with { Value = SecretRedactor.Mask } : e)];

    /// <summary>Keeps the stored value of a secret that comes back redacted, so saving a redacted copy loses nothing.</summary>
    public static IReadOnlyList<ConfigurationEntry> Merge(IEnumerable<ConfigurationEntry> incoming, IReadOnlyList<ConfigurationEntry> current) =>
        [.. incoming.Select(e => e.Value == SecretRedactor.Mask && current.FirstOrDefault(c => c.Key == e.Key) is { } old ? e with { Value = old.Value } : e)];

    [GeneratedRegex(@"^[A-Za-z0-9_.:\-]{1,128}$")]
    private static partial Regex KeyRegex();

    [GeneratedRegex(@"^\s*(?:\$\{env:[A-Za-z_][A-Za-z0-9_]*\})+\s*$")]
    private static partial Regex EnvironmentOnly();
}

/// <summary>The optional scripts in <c>config/global/</c>, run for every channel around the channel's own.</summary>
public sealed record GlobalScriptSet
{
    public static readonly IReadOnlyList<string> Names = ["deploy", "undeploy", "preprocessor", "postprocessor"];

    /// <summary>Before each channel's deploy script, when the channel starts.</summary>
    public string? Deploy { get; init; }

    /// <summary>After each channel's undeploy script, when the channel stops.</summary>
    public string? Undeploy { get; init; }

    /// <summary>Before the channel's preprocessor, on the raw text.</summary>
    public string? Preprocessor { get; init; }

    /// <summary>After the channel's postprocessor.</summary>
    public string? Postprocessor { get; init; }

    public string? Get(string name) => name switch
    {
        "deploy" => Deploy,
        "undeploy" => Undeploy,
        "preprocessor" => Preprocessor,
        "postprocessor" => Postprocessor,
        _ => null,
    };

    /// <summary>Scripts that do not compile are left out and returned as errors by name.</summary>
    public static (GlobalScriptSet Scripts, IReadOnlyDictionary<string, string> Errors) FromSources(IReadOnlyDictionary<string, string> sources)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        string? Take(string name)
        {
            if (!sources.TryGetValue(name, out var code) || string.IsNullOrWhiteSpace(code)) return null;
            if (ScriptHost.Validate(code) is { } error)
            {
                errors[name] = error;
                return null;
            }
            return code;
        }
        var set = new GlobalScriptSet { Deploy = Take("deploy"), Undeploy = Take("undeploy"), Preprocessor = Take("preprocessor"), Postprocessor = Take("postprocessor") };
        return (set, errors);
    }
}

/// <summary>Holds the current global scripts; replaced as a whole when the files change.</summary>
public sealed class GlobalScripts
{
    private volatile GlobalScriptSet _current = new();

    public GlobalScriptSet Current { get => _current; set => _current = value; }
}
