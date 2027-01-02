using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Switchboard.Connectors;

/// <summary>AWS Signature Version 4 for requests signed in the Authorization header. Paths are encoded once, segment by
/// segment, and not normalised, which is what S3 expects (other AWS services double-encode; Switchboard only talks to S3).</summary>
public static class AwsSigV4
{
    public const string Algorithm = "AWS4-HMAC-SHA256";
    public const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    public sealed record Credentials(string AccessKeyId, string SecretAccessKey, string? SessionToken = null);

    /// <summary>A request to sign. <paramref name="Path"/> and the query are raw (not yet percent-encoded);
    /// <paramref name="Headers"/> must hold at least <c>host</c>.</summary>
    public sealed record Request(
        string Method,
        string Path,
        IReadOnlyList<KeyValuePair<string, string>> Query,
        IReadOnlyDictionary<string, string> Headers,
        string PayloadHash);

    public static string Hash(ReadOnlySpan<byte> payload) => Convert.ToHexStringLower(SHA256.HashData(payload));

    /// <summary>Returns the headers to send besides <c>host</c>: the request's own, <c>x-amz-date</c>,
    /// <c>x-amz-security-token</c> for temporary credentials, and <c>Authorization</c>.</summary>
    public static Dictionary<string, string> Sign(Request request, Credentials credentials, string region, string service, DateTimeOffset time)
    {
        var amzDate = time.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase) { ["x-amz-date"] = amzDate };
        if (credentials.SessionToken is { Length: > 0 } token) headers["x-amz-security-token"] = token;

        var signature = Signature(request with { Headers = headers }, credentials.SecretAccessKey, region, service, amzDate);
        var scope = $"{amzDate[..8]}/{region}/{service}/aws4_request";
        var result = new Dictionary<string, string>(headers, StringComparer.OrdinalIgnoreCase);
        result.Remove("host");
        result["Authorization"] = $"{Algorithm} Credential={credentials.AccessKeyId}/{scope}, SignedHeaders={SignedHeaders(headers)}, Signature={signature}";
        return result;
    }

    public static string Signature(Request request, string secretAccessKey, string region, string service, string amzDate)
    {
        var date = amzDate[..8];
        var key = Hmac(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), date);
        key = Hmac(key, region);
        key = Hmac(key, service);
        key = Hmac(key, "aws4_request");
        return Convert.ToHexStringLower(Hmac(key, StringToSign(request, region, service, amzDate)));
    }

    public static string StringToSign(Request request, string region, string service, string amzDate) =>
        $"{Algorithm}\n{amzDate}\n{amzDate[..8]}/{region}/{service}/aws4_request\n{Hash(Encoding.UTF8.GetBytes(CanonicalRequest(request)))}";

    public static string CanonicalRequest(Request request)
    {
        var headers = request.Headers
            .Select(h => (Name: h.Key.ToLowerInvariant(), Value: CollapseSpaces(h.Value.Trim())))
            .OrderBy(h => h.Name, StringComparer.Ordinal)
            .ToList();
        var sb = new StringBuilder();
        sb.Append(request.Method).Append('\n');
        sb.Append(EncodePath(request.Path)).Append('\n');
        sb.Append(CanonicalQuery(request.Query)).Append('\n');
        foreach (var (name, value) in headers) sb.Append(name).Append(':').Append(value).Append('\n');
        sb.Append('\n');
        sb.Append(string.Join(';', headers.Select(h => h.Name))).Append('\n');
        sb.Append(request.PayloadHash);
        return sb.ToString();
    }

    public static string CanonicalQuery(IEnumerable<KeyValuePair<string, string>> query) =>
        string.Join('&', query
            .Select(p => (Key: Encode(p.Key), Value: Encode(p.Value)))
            .OrderBy(p => p.Key, StringComparer.Ordinal).ThenBy(p => p.Value, StringComparer.Ordinal)
            .Select(p => p.Key + "=" + p.Value));

    /// <summary>Each segment percent-encoded as RFC 3986 unreserved characters; slashes kept.</summary>
    public static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Encode));

    /// <summary>Percent-encodes everything except A-Z, a-z, 0-9, '-', '.', '_' and '~', with upper-case hex.</summary>
    public static string Encode(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            if (b is >= (byte)'A' and <= (byte)'Z' or >= (byte)'a' and <= (byte)'z' or >= (byte)'0' and <= (byte)'9' or (byte)'-' or (byte)'.' or (byte)'_' or (byte)'~')
                sb.Append((char)b);
            else
                sb.Append('%').Append(b.ToString("X2", CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    private static string SignedHeaders(IReadOnlyDictionary<string, string> headers) =>
        string.Join(';', headers.Keys.Select(k => k.ToLowerInvariant()).OrderBy(k => k, StringComparer.Ordinal));

    private static string CollapseSpaces(string value)
    {
        if (!value.Contains("  ", StringComparison.Ordinal)) return value;
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
            if (c != ' ' || sb.Length == 0 || sb[^1] != ' ') sb.Append(c);
        return sb.ToString();
    }

    private static byte[] Hmac(byte[] key, string data) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
}
