using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Switchboard.Channels;

/// <summary>
/// Masks values that look like credentials in channel definitions and alert rules before they are shown to people
/// who may read the configuration but not manage it. It works on JSON rather than on the typed model so it also
/// covers settings the model does not know about (custom headers, unknown connection string keys).
/// </summary>
/// <remarks>
/// A value that only references an environment variable, such as <c>${env:SMTP_PASSWORD}</c> or
/// <c>Bearer ${env:FHIR_TOKEN}</c>, is kept: it names where the secret lives, not the secret, and seeing it helps a
/// reader understand the setup. Secrets written into scripts cannot be recognised and are not masked.
/// </remarks>
public static partial class SecretRedactor
{
    public const string Mask = "[redacted]";

    // compared after lower-casing and dropping separators, so X-Api-Key, api_key and apiKey all become "xapikey"/"apikey"
    private static readonly string[] SecretSuffixes = ["password", "passwd", "pwd", "passphrase", "secret", "apikey", "token", "accesskey", "privatekey", "credential", "credentials", "bearertokens", "passwordhash"];
    private static readonly string[] SecretNames = ["authorization", "proxyauthorization", "cookie", "setcookie"];

    [GeneratedRegex(@"^\s*(?:[A-Za-z]+\s+)?(?:\$\{env:[A-Za-z_][A-Za-z0-9_]*\})+\s*$")]
    private static partial Regex EnvironmentReference();

    // user:password@ in any URL-shaped text. The password runs to the last @ of the authority, so an unencoded @ in
    // it cannot leave the rest of the password behind.
    [GeneratedRegex(@"(?<prefix>[A-Za-z][A-Za-z0-9+.\-]*://[^/?#\s:@]*:)(?<secret>[^/?#\s]+)(?=@)")]
    private static partial Regex UrlCredentials();

    [GeneratedRegex(@"(?<=[?&])(?<name>[^=&#\s]+)=(?<value>[^&#\s]*)")]
    private static partial Regex QueryParameter();

    // Password=...; Pwd='...'; as the ADO.NET connection strings of every supported driver write them, quoted values included
    [GeneratedRegex("""(?<prefix>(?:^|;)\s*(?:password|pwd|user password)\s*=\s*)(?<value>"(?:[^"]|"")*"|'(?:[^']|'')*'|[^;]*)""", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionStringPassword();

    /// <summary>True for property, header and parameter names that conventionally hold a credential.</summary>
    public static bool IsSecretName(string name)
    {
        var key = new string([.. name.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);
        return SecretNames.Contains(key) || SecretSuffixes.Any(s => key.EndsWith(s, StringComparison.Ordinal));
    }

    /// <summary>A redacted deep copy; the input is left untouched.</summary>
    public static JsonNode? Redact(JsonNode? node) => Walk(node?.DeepClone(), propertyName: null, inSecret: false);

    /// <summary>Redacts a JSON document and writes it back indented. Text that is not JSON is masked as a whole,
    /// since nothing inside it can be told apart.</summary>
    public static string RedactJson(string json)
    {
        try
        {
            return Redact(JsonNode.Parse(json))?.ToJsonString(Indented) ?? "null";
        }
        catch (System.Text.Json.JsonException)
        {
            return Mask;
        }
    }

    /// <summary>Masks the password in <c>scheme://user:password@host</c> and query parameters with secret names.</summary>
    public static string RedactUrl(string text)
    {
        if (!text.Contains("://", StringComparison.Ordinal)) return text;
        var result = UrlCredentials().Replace(text, m => IsReference(m.Groups["secret"].Value) ? m.Value : m.Groups["prefix"].Value + Mask);
        return QueryParameter().Replace(result, m => IsSecretName(m.Groups["name"].Value) && !IsReference(m.Groups["value"].Value)
            ? $"{m.Groups["name"].Value}={Mask}"
            : m.Value);
    }

    /// <summary>Masks the password of an ADO.NET or libpq key/value connection string, or of a URL-style one.</summary>
    public static string RedactConnectionString(string text) =>
        RedactUrl(ConnectionStringPassword().Replace(text, m =>
        {
            var value = m.Groups["value"].Value.Trim();
            return value.Length == 0 || IsReference(value.Trim('"', '\'')) ? m.Value : m.Groups["prefix"].Value + Mask;
        }));

    /// <summary>
    /// Keeps the scheme and host of a webhook URL and masks the rest: chat and paging services commonly put the token
    /// that authorizes a post in the path itself, where no parameter name gives it away.
    /// </summary>
    public static string RedactWebhookUrl(string url)
    {
        if (IsReference(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.PathAndQuery is "" or "/") return RedactUrl(url);
        return $"{uri.Scheme}://{uri.Authority}/{Mask}";
    }

    // inSecret carries a secret name down into containers: in { "credentials": { "user": "x", "pass": "y" } } the
    // inner names say nothing, but everything below "credentials" is secret
    private static JsonNode? Walk(JsonNode? node, string? propertyName, bool inSecret)
    {
        switch (node)
        {
            case JsonObject obj:
                var webhook = obj["type"] is JsonValue type && type.TryGetValue(out string? kind) && kind == "webhook";
                foreach (var name in obj.Select(kv => kv.Key).ToList())
                {
                    var replaced = webhook && name == "url" && obj[name] is JsonValue value && value.TryGetValue(out string? url)
                        ? JsonValue.Create(RedactWebhookUrl(url))
                        : Replacement(obj[name], name, inSecret);
                    if (replaced is not null) obj[name] = replaced;
                }
                break;
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                    if (Replacement(array[i], propertyName, inSecret) is { } replaced) array[i] = replaced;
                break;
            default:
                return Replacement(node, propertyName, inSecret) ?? node;
        }
        return node;
    }

    /// <summary>Redacts containers in place; returns a new node only when a value has to change.</summary>
    private static JsonNode? Replacement(JsonNode? node, string? propertyName, bool inSecret)
    {
        var secret = inSecret || (propertyName is not null && IsSecretName(propertyName));
        switch (node)
        {
            case JsonObject or JsonArray:
                Walk(node, propertyName, secret);
                return null;
            case JsonValue value when value.TryGetValue(out string? text):
                var redacted = RedactText(text, propertyName, secret);
                return redacted == text ? null : JsonValue.Create(redacted);
            case JsonValue when secret:
                // numbers and booleans under a secret name (a numeric PIN) are as sensitive as strings
                return JsonValue.Create(Mask);
            default:
                return null;
        }
    }

    private static string RedactText(string text, string? propertyName, bool secret)
    {
        if (text.Length == 0) return text;
        if (secret) return IsReference(text) ? text : Mask;
        if (propertyName is not null && propertyName.EndsWith("connectionString", StringComparison.OrdinalIgnoreCase)) return RedactConnectionString(text);
        return RedactUrl(text);
    }

    private static bool IsReference(string text) => EnvironmentReference().IsMatch(text);

    // relaxed escaping keeps non-ASCII names and URLs readable in the downloaded file
    private static readonly System.Text.Json.JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
}
