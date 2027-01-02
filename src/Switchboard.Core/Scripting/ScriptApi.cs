using System.Globalization;
using Microsoft.Extensions.Logging;
using Switchboard.Hl7;
using Switchboard.Pipeline;

namespace Switchboard.Scripting;

// The objects below are what scripts see. Member lookup is case-insensitive, so scripts call them in the usual
// JavaScript style: msg.get('PID-5.1'), channelMap.put('mrn', x), logger.info('...').

/// <summary><c>msg</c> for HL7 v2 channels.</summary>
public sealed class Hl7Script(Hl7Message message)
{
    internal Hl7Message Message { get; } = message;

    public string Get(string path) => Message.Get(path);

    public Hl7Script Set(string path, object? value)
    {
        Message.Set(path, Convert.ToString(value, CultureInfo.InvariantCulture));
        return this;
    }

    public bool Exists(string path) => Message.Exists(path);

    public int Count(string segment) => Message.Count(segment);

    /// <summary>The segments with this name as text, e.g. <c>msg.segments('OBX').length</c>.</summary>
    public string[] Segments(string name) => [.. Message.GetSegments(name).Select(s => s.ToString())];

    public string[] SegmentNames() => [.. Message.Segments.Select(s => s.Name)];

    public Hl7Script AddSegment(string text, string? after = null)
    {
        Message.AddSegment(text, after);
        return this;
    }

    public int RemoveSegment(string name, int? occurrence = null) => Message.RemoveSegments(name, occurrence);

    public string Type() => Message.MessageType;

    public string ControlId() => Message.ControlId;

    public override string ToString() => Message.ToString();
}

/// <summary><c>msg</c> for XML channels: XPath in, XPath out.</summary>
public sealed class XmlScript(XmlContent content)
{
    public string Get(string xpath) => content.Get(xpath);

    public XmlScript Set(string xpath, object? value)
    {
        content.Set(xpath, Convert.ToString(value, CultureInfo.InvariantCulture));
        return this;
    }

    public override string ToString() => content.Serialize();
}

/// <summary>channelMap, responseMap, sourceMap, globalChannelMap and globalMap.</summary>
public sealed class MapScript(IDictionary<string, object?> map)
{
    public object? Get(string key)
    {
        lock (map) return map.TryGetValue(key, out var v) ? v : null;
    }

    public object? Put(string key, object? value)
    {
        lock (map)
        {
            map.TryGetValue(key, out var previous);
            map[key] = value;
            return previous;
        }
    }

    public bool ContainsKey(string key)
    {
        lock (map) return map.ContainsKey(key);
    }

    public bool Remove(string key)
    {
        lock (map) return map.Remove(key);
    }

    public string[] Keys()
    {
        lock (map) return [.. map.Keys];
    }
}

public sealed class LoggerScript(ILogger logger, ScriptLog log, string channelId)
{
    public void Debug(object? text) => Write("debug", text);
    public void Info(object? text) => Write("info", text);
    public void Warn(object? text) => Write("warn", text);
    public void Error(object? text) => Write("error", text);

    // Scripts routinely log message content (a patient name, an MRN). The line is kept with the message, where
    // encryption and masking protect it; the server log only gets it at Debug, whatever level the script asked for,
    // so content never reaches a production log by default.
    private void Write(string name, object? text)
    {
        var s = Convert.ToString(text, CultureInfo.InvariantCulture) ?? "";
        log.Add(name, s);
        logger.Log(LogLevel.Debug, "[{Channel}] {Level}: {ScriptMessage}", channelId, name, s);
    }
}

public sealed class RouterScript(IChannelRouter router, MessageContext ctx)
{
    /// <summary>Sends a message into another channel (which must have a channel source) and returns its response.</summary>
    public string? RouteMessage(string channelId, object? message)
    {
        var text = message switch
        {
            Hl7Script h => h.ToString(),
            _ => Convert.ToString(message, CultureInfo.InvariantCulture) ?? "",
        };
        var sourceMap = new Dictionary<string, object?>
        {
            ["sourceChannelId"] = ctx.Channel.Id,
            ["sourceMessageId"] = ctx.MessageId,
        };
        // scripts are synchronous; the routed channel runs on the thread pool and this waits for its response
        return Task.Run(() => router.RouteAsync(channelId, text, sourceMap, CancellationToken.None)).GetAwaiter().GetResult();
    }
}

/// <summary><c>hl7</c>: build and take apart messages inside scripts.</summary>
public sealed class Hl7Helpers
{
    public Hl7Script Parse(string text) => new(Hl7Message.Parse(text));

    public string Escape(string value) => Hl7Escaping.Escape(value, Hl7Delimiters.Default);

    public string Unescape(string value) => Hl7Escaping.Unescape(value, Hl7Delimiters.Default);

    /// <summary>HL7 DTM for now (or for an ISO-8601 string), e.g. 20270101123000.</summary>
    public string Timestamp(string? iso = null) =>
        (iso is null ? DateTimeOffset.Now : DateTimeOffset.Parse(iso, CultureInfo.InvariantCulture)).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);

    /// <summary>Converts an HL7 DTM (yyyyMMdd[HHmm[ss]]) to ISO-8601, or returns "" if it is not one.</summary>
    public string ToIso(string dtm)
    {
        string[] formats = ["yyyyMMddHHmmss", "yyyyMMddHHmm", "yyyyMMdd"];
        var core = dtm.Split('.', '+', '-')[0];
        return DateTime.TryParseExact(core, formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
            ? d.ToString(core.Length == 8 ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
            : "";
    }
}

/// <summary>Code tables in <c>lookups/&lt;name&gt;.csv</c>, two columns: code,value. A header row starting with # is skipped.</summary>
public sealed class LookupTables
{
    private volatile IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> _tables =
        new Dictionary<string, IReadOnlyDictionary<string, string>>();

    public IReadOnlyCollection<string> Names => [.. _tables.Keys];

    public string? Find(string table, string key) =>
        _tables.TryGetValue(table, out var t) && t.TryGetValue(key, out var v) ? v : null;

    public IReadOnlyDictionary<string, string>? Get(string table) => _tables.TryGetValue(table, out var t) ? t : null;

    public void Load(IReadOnlyDictionary<string, string> csvByName)
    {
        var tables = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, csv) in csvByName)
        {
            var rows = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in csv.Split('\n'))
            {
                var l = line.TrimEnd('\r');
                if (l.Length == 0 || l.StartsWith('#')) continue;
                var comma = l.IndexOf(',');
                if (comma <= 0) continue;
                rows[l[..comma].Trim()] = l[(comma + 1)..].Trim().Trim('"');
            }
            tables[name] = rows;
        }
        _tables = tables;
    }
}

/// <summary><c>msg</c> for delimited channels: <c>msg.get('row[2].name')</c>, <c>msg.count()</c>, <c>msg.toJson()</c>.</summary>
public sealed class DelimitedScript(DelimitedContent content, Jint.Engine engine)
{
    internal DelimitedContent Content { get; } = content;

    public string Get(string path) => Content.Get(path);

    public DelimitedScript Set(string path, object? value)
    {
        Content.Set(path, Convert.ToString(value, CultureInfo.InvariantCulture));
        return this;
    }

    public bool Exists(string path) => Content.Get(path).Length > 0;

    /// <summary>Number of records, not counting the header row.</summary>
    public int Count() => Content.Rows.Count;

    public string[] Columns() => [.. Content.ColumnNames];

    /// <summary>The records as JavaScript objects keyed by column name (arrays when the columns have no names).</summary>
    public Jint.Native.JsValue ToJson() => new Jint.Native.Json.JsonParser(engine).Parse(Content.ToJson().ToJsonString());

    public override string ToString() => Content.Serialize();
}

/// <summary><c>msg</c> for X12 channels: <c>msg.get('NM1[2]-03')</c>, <c>msg.set('CLM-05-1', '11')</c>.</summary>
public sealed class X12Script(X12Content content)
{
    internal X12Content Content { get; } = content;

    public string Get(string path) => Content.Get(path);

    public X12Script Set(string path, object? value)
    {
        Content.Set(path, Convert.ToString(value, CultureInfo.InvariantCulture));
        return this;
    }

    public bool Exists(string path) => Content.Exists(path);

    public int Count(string segment) => Content.Count(segment);

    /// <summary>The segments with this id as text, without their terminators.</summary>
    public string[] Segments(string id) => [.. Content.Segments.Where(s => s.Id == id).Select(Content.Text)];

    public string[] SegmentNames() => [.. Content.Segments.Select(s => s.Id)];

    public override string ToString() => Content.Serialize();
}

/// <summary><c>configurationMap</c>: the server's configuration map, read-only. <c>${env:NAME}</c> values come back resolved.</summary>
public sealed class ConfigurationMapScript(ConfigurationMap? map)
{
    public string? Get(string key) => map?.Get(key);

    public bool ContainsKey(string key) => map?.Contains(key) == true;

    public string[] Keys() => map is null ? [] : [.. map.Entries.Select(e => e.Key)];
}

/// <summary><c>destinationSet</c> in the source filter and transformer: <c>destinationSet.remove('archive')</c>,
/// <c>destinationSet.removeAllExcept(['lab', 'emr'])</c>. Destinations are named, or numbered from 1 as in Mirth.</summary>
public sealed class DestinationSetScript(DestinationSet set)
{
    public bool Remove(object? destinations) => set.Remove(set.Resolve(destinations));

    public bool RemoveAllExcept(object? destinations) => set.RemoveAllExcept(set.Resolve(destinations));

    public bool RemoveAll() => set.RemoveAll();

    public bool Contains(object? destination) => set.Resolve(destination) is [var name] && set.Contains(name);

    public string[] Names() => [.. set.All.Where(set.Contains)];
}
