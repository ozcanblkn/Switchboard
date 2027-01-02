using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Switchboard.Channels;

namespace Switchboard.Pipeline;

/// <summary>
/// Variable scopes a message carries through the pipeline, named after the conventions integration engineers
/// already know: <c>sourceMap</c> (what the connector learned: remote address, file name), <c>channelMap</c>
/// (this message, this channel), <c>responseMap</c> (destination responses), <c>globalChannelMap</c> (this channel,
/// every message) and <c>globalMap</c> (every channel).
/// </summary>
public sealed class MessageMaps
{
    public MessageMaps(ConcurrentDictionary<string, object?> globalMap, ConcurrentDictionary<string, object?> globalChannelMap,
        IReadOnlyDictionary<string, object?>? sourceMap = null)
    {
        GlobalMap = globalMap;
        GlobalChannelMap = globalChannelMap;
        SourceMap = new Dictionary<string, object?>(sourceMap ?? new Dictionary<string, object?>(), StringComparer.Ordinal);
    }

    public Dictionary<string, object?> SourceMap { get; }
    public Dictionary<string, object?> ChannelMap { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, object?> ResponseMap { get; } = new(StringComparer.Ordinal);
    public ConcurrentDictionary<string, object?> GlobalChannelMap { get; }
    public ConcurrentDictionary<string, object?> GlobalMap { get; }

    /// <summary>The server's configuration map (<c>config/configuration.json</c>); read-only for scripts.</summary>
    public Scripting.ConfigurationMap? Configuration { get; init; }

    /// <summary>Looks a key up the way <c>$('key')</c> does: response, channel, source, global channel, then global.</summary>
    public object? Find(string key) =>
        ResponseMap.TryGetValue(key, out var v) ? v
        : ChannelMap.TryGetValue(key, out v) ? v
        : SourceMap.TryGetValue(key, out v) ? v
        : GlobalChannelMap.TryGetValue(key, out v) ? v
        : GlobalMap.TryGetValue(key, out v) ? v
        : null;

    public IDictionary<string, object?> Named(string map) => map.ToLowerInvariant() switch
    {
        "channel" or "channelmap" => ChannelMap,
        "response" or "responsemap" => ResponseMap,
        "source" or "sourcemap" => SourceMap,
        "globalchannel" or "globalchannelmap" => GlobalChannelMap,
        "global" or "globalmap" => GlobalMap,
        _ => throw new ArgumentException($"Unknown map '{map}'. Use channel, response, source, globalChannel or global.", nameof(map)),
    };
}

/// <summary>Everything a step needs to know about the message it is working on.</summary>
public sealed class MessageContext(ChannelDefinition channel, long messageId, MessageContent content, MessageMaps maps)
{
    public ChannelDefinition Channel { get; } = channel;
    public long MessageId { get; } = messageId;
    public MessageContent Content { get; set; } = content;
    public MessageMaps Maps { get; } = maps;
    public DateTimeOffset ReceivedAt { get; init; } = DateTimeOffset.UtcNow;
    public string? DestinationName { get; init; }

    /// <summary>The destinations the message still goes to; only the source filter and transformer may narrow it, so
    /// a destination's own context has none.</summary>
    public DestinationSet? DestinationSet { get; init; }

    /// <summary>Outbound text set by a destination script through <c>tmp</c>, when it emits something other than the
    /// (possibly modified) message itself, e.g. JSON built from an HL7 message.</summary>
    public string? Output { get; set; }

    public string Encoded => Output ?? Content.Serialize();

    public MessageContext ForDestination(string destination) =>
        new(Channel, MessageId, Content.Clone(), Maps) { ReceivedAt = ReceivedAt, DestinationName = destination };
}

/// <summary>
/// Expands <c>${...}</c> placeholders: <c>${PID-3.1}</c> (a path in the current message), <c>${channelMap.mrn}</c>
/// or just <c>${mrn}</c> (map lookup), <c>${messageId}</c>, <c>${channelId}</c>, <c>${uuid}</c>,
/// <c>${date:yyyyMMddHHmmss}</c>, <c>${receivedAt:o}</c>, <c>${env:NAME}</c> (secrets such as API tokens stay out of channel files)
/// and <c>${cfg:key}</c> (a value from the configuration map).
/// </summary>
public static partial class Template
{
    public static string Render(string template, MessageContext ctx, Func<string, string>? encode = null)
    {
        if (!template.Contains("${", StringComparison.Ordinal)) return template;
        return PlaceholderRegex().Replace(template, m =>
        {
            var value = Resolve(m.Groups[1].Value.Trim(), ctx);
            return encode is null ? value : encode(value);
        });
    }

    public static string Resolve(string key, MessageContext ctx)
    {
        switch (key)
        {
            case "messageId": return ctx.MessageId.ToString(CultureInfo.InvariantCulture);
            case "channelId": return ctx.Channel.Id;
            case "channelName": return ctx.Channel.Name;
            case "destination": return ctx.DestinationName ?? "";
            case "uuid": return Guid.NewGuid().ToString();
        }
        if (key.StartsWith("cfg:", StringComparison.Ordinal))
            return ctx.Maps.Configuration?.Get(key[4..]) ?? "";
        if (key.StartsWith("env:", StringComparison.Ordinal))
            return Environment.GetEnvironmentVariable(key[4..]) ?? "";
        if (key.StartsWith("date:", StringComparison.Ordinal))
            return DateTimeOffset.Now.ToString(key[5..], CultureInfo.InvariantCulture);
        if (key.StartsWith("receivedAt:", StringComparison.Ordinal))
            return ctx.ReceivedAt.ToLocalTime().ToString(key[11..], CultureInfo.InvariantCulture);

        var dot = key.IndexOf('.');
        if (dot > 0 && key[..dot].EndsWith("Map", StringComparison.Ordinal))
        {
            var map = ctx.Maps.Named(key[..dot]);
            return map.TryGetValue(key[(dot + 1)..], out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";
        }
        if (ctx.Maps.Find(key) is { } found) return Convert.ToString(found, CultureInfo.InvariantCulture) ?? "";
        try
        {
            return ctx.Content.Get(key);
        }
        catch (Exception ex) when (ex is FormatException or System.Xml.XPath.XPathException or ArgumentException)
        {
            return "";
        }
    }

    /// <summary>Expands only <c>${env:NAME}</c>, for settings that are not tied to a message (API keys, tokens).</summary>
    public static string ResolveEnvironment(string value) =>
        PlaceholderRegex().Replace(value, m => m.Groups[1].Value.StartsWith("env:", StringComparison.Ordinal)
            ? Environment.GetEnvironmentVariable(m.Groups[1].Value[4..]) ?? ""
            : m.Value);

    [GeneratedRegex(@"\$\{([^}]+)\}")]
    private static partial Regex PlaceholderRegex();
}
