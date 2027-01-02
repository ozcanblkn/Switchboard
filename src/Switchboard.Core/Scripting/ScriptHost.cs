using System.Collections.Concurrent;
using System.Globalization;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Jint.Runtime.Interop;
using Microsoft.Extensions.Logging;
using Switchboard.Channels;
using Switchboard.Pipeline;

namespace Switchboard.Scripting;

public sealed record ScriptLimits
{
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(5);
    public long MemoryBytes { get; init; } = 64 * 1024 * 1024;
    public int RecursionDepth { get; init; } = 256;
}

/// <summary>Routes a message into another channel; implemented by the engine.</summary>
public interface IChannelRouter
{
    Task<string?> RouteAsync(string channelId, string content, IReadOnlyDictionary<string, object?> sourceMap, CancellationToken ct);
}

/// <summary>One log line written by a script, kept for the message record and the test bench.</summary>
public sealed record ScriptLogEntry(DateTimeOffset At, string Level, string Text);

public sealed class ScriptLog
{
    private readonly List<ScriptLogEntry> _entries = [];

    public IReadOnlyList<ScriptLogEntry> Entries => _entries;

    internal void Add(string level, string text)
    {
        if (_entries.Count < 500) _entries.Add(new ScriptLogEntry(DateTimeOffset.UtcNow, level, text));
    }
}

/// <summary>A script failed: syntax error, runtime error, or it ran into a limit.</summary>
public sealed class ScriptException(string message, int? line = null, Exception? inner = null) : Exception(message, inner)
{
    public int? Line { get; } = line;
}

/// <summary>
/// Runs user JavaScript in a sandboxed Jint engine: no CLR or file system access, no reflection, and hard limits
/// on time, memory and recursion, so a bad script fails its own message instead of taking the engine down.
/// A fresh engine per execution keeps messages isolated from each other; parsed scripts are cached.
/// </summary>
public sealed class ScriptHost(ScriptLimits limits, CodeTemplateLibrary templates, LookupTables lookups, IChannelRouter router, ILogger logger)
{
    private static readonly ConcurrentDictionary<string, Prepared<Acornima.Ast.Script>> PreparedCache = new();

    // stateless, so one instance serves every script
    private static readonly DateUtilScript DateUtil = new();
    private static readonly XmlUtilScript XmlUtil = new();
    private static readonly JsonUtilScript JsonUtil = new();

    private const string Wrapper = "(function(){\n";
    private const string WrapperEnd = "\n})()";

    /// <summary>Runs a filter rule script; it must return a boolean (truthy values count as true).</summary>
    /// <param name="indexes">The indexes of the <c>forEach</c> rules around this one, defined as variables.</param>
    public bool EvaluateFilter(string code, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes = null) =>
        Run(code, ctx, log, (engine, result) => TypeConverter.ToBoolean(result), Define(indexes));

    /// <summary>Runs a transformer step. The script changes <c>msg</c> in place, or assigns a new value to it.</summary>
    /// <param name="indexes">The indexes of the <c>forEach</c> steps around this one, defined as variables.</param>
    public void Transform(string code, MessageContext ctx, ScriptLog log, IReadOnlyDictionary<string, int>? indexes = null) =>
        Run<object?>(code, ctx, log, (engine, _) =>
        {
            ReadBack(engine, ctx);
            return null;
        }, Define(indexes));

    private static Action<Engine>? Define(IReadOnlyDictionary<string, int>? indexes) =>
        indexes is null || indexes.Count == 0 ? null : engine =>
        {
            foreach (var (name, value) in indexes) engine.SetValue(name, value);
        };

    /// <summary>Runs a script destination; its return value becomes the stored response.</summary>
    public string? RunDestination(string code, MessageContext ctx, ScriptLog log) =>
        Run(code, ctx, log, (engine, result) => result.IsUndefined() || result.IsNull() ? null : ToText(engine, result));

    /// <summary>Runs a polling source script; returns the messages it produced.</summary>
    public IReadOnlyList<string> RunSource(string code, ChannelDefinition channel, MessageMaps maps, ScriptLog log) =>
        Run(code, new MessageContext(channel, 0, new RawContent(""), maps), log, (engine, result) => result switch
        {
            _ when result.IsUndefined() || result.IsNull() => [],
            JsArray array => [.. array.Select(v => ToText(engine, v)).Where(s => s.Length > 0)],
            _ => ToText(engine, result) is { Length: > 0 } s ? [s] : (IReadOnlyList<string>)[],
        });

    /// <summary>Runs a channel's deploy script; only the global maps are in scope.</summary>
    public void RunDeploy(string code, ChannelDefinition channel, MessageMaps maps, ScriptLog log) =>
        Run<object?>(code, new MessageContext(channel, 0, new RawContent(""), maps), log, (_, _) => null);

    /// <summary>Runs a channel preprocessor on the raw text. Returns the text to process: the script's return value,
    /// or <c>message</c> as the script left it.</summary>
    public string RunPreprocessor(string code, ChannelDefinition channel, MessageMaps maps, string raw, ScriptLog log) =>
        Run(code, new MessageContext(channel, 0, new RawContent(raw), maps), log, (engine, result) =>
            result.IsUndefined() || result.IsNull() ? ToText(engine, engine.GetValue("message")) : ToText(engine, result),
            engine => engine.SetValue("message", raw));

    /// <summary>Runs a source's batch splitter on the received text, held in <c>message</c>. It returns an array of
    /// strings (objects are sent as JSON); a single string is one message, and empty parts are dropped.</summary>
    public IReadOnlyList<string> RunSplitter(string code, ChannelDefinition channel, MessageMaps maps, string raw, ScriptLog log) =>
        Run(code, new MessageContext(channel, 0, new RawContent(raw), maps), log, (engine, result) => result switch
        {
            _ when result.IsUndefined() || result.IsNull() => throw new ScriptException("The splitter returned nothing; return an array of strings."),
            JsArray array => [.. array.Select(v => ToText(engine, v)).Where(s => s.Length > 0)],
            _ => ToText(engine, result) is { Length: > 0 } s ? [s] : (IReadOnlyList<string>)[],
        }, engine => engine.SetValue("message", raw));

    /// <summary>Runs a channel postprocessor after all destinations; returns its return value, if any.</summary>
    public string? RunPostprocessor(string code, MessageContext ctx, ScriptLog log) =>
        Run(code, ctx, log, (engine, result) => result.IsUndefined() || result.IsNull() ? null : ToText(engine, result));

    /// <summary>Checks that a script compiles, without running it.</summary>
    public static string? Validate(string code)
    {
        try
        {
            Prepare(code);
            return null;
        }
        catch (ScriptException ex)
        {
            return ex.Message;
        }
    }

    private T Run<T>(string code, MessageContext ctx, ScriptLog log, Func<Engine, JsValue, T> read, Action<Engine>? setup = null)
    {
        var script = Prepare(code);
        var engine = CreateEngine(ctx, log);
        setup?.Invoke(engine);
        try
        {
            foreach (var template in templates.Prepared) engine.Execute(template);
            var result = engine.Evaluate(script);
            return read(engine, result);
        }
        catch (JavaScriptException ex)
        {
            var line = ex.Location.Start.Line - 1;
            throw new ScriptException($"Line {line}: {ex.Error}", line, ex);
        }
        catch (TimeoutException ex)
        {
            throw new ScriptException($"Script exceeded the {limits.Timeout.TotalSeconds:0.#} s time limit.", inner: ex);
        }
        catch (MemoryLimitExceededException ex)
        {
            throw new ScriptException($"Script exceeded the {limits.MemoryBytes / 1024 / 1024} MB memory limit.", inner: ex);
        }
        catch (RecursionDepthOverflowException ex)
        {
            throw new ScriptException($"Script exceeded the recursion limit ({limits.RecursionDepth}).", inner: ex);
        }
        catch (Exception ex) when (ex is JintException or InvalidOperationException or ArgumentException or FormatException)
        {
            throw new ScriptException(ex.Message, inner: ex);
        }
    }

    private static Prepared<Acornima.Ast.Script> Prepare(string code) => PreparedCache.GetOrAdd(code, static c =>
    {
        try
        {
            return Engine.PrepareScript(Wrapper + c + WrapperEnd);
        }
        catch (Exception ex) when (ex is Acornima.ParseErrorException or JintException)
        {
            var parse = ex as Acornima.ParseErrorException ?? ex.InnerException as Acornima.ParseErrorException;
            if (parse is null) throw new ScriptException($"Syntax error: {ex.Message}", inner: ex);
            var line = parse.LineNumber - 1; // the first line is the function wrapper
            throw new ScriptException($"Line {line}: {parse.Description}", line, ex);
        }
    });

    private Engine CreateEngine(MessageContext ctx, ScriptLog log)
    {
        var engine = new Engine(o =>
        {
            o.TimeoutInterval(limits.Timeout);
            o.LimitMemory(limits.MemoryBytes);
            o.LimitRecursion(limits.RecursionDepth);
            o.Culture = CultureInfo.InvariantCulture;
            o.Interop.TypeResolver = new TypeResolver { MemberNameComparer = StringComparer.OrdinalIgnoreCase };
        });

        var maps = ctx.Maps;
        engine.SetValue("channelMap", new MapScript(maps.ChannelMap));
        engine.SetValue("responseMap", new MapScript(maps.ResponseMap));
        engine.SetValue("sourceMap", new MapScript(maps.SourceMap));
        engine.SetValue("globalChannelMap", new MapScript(maps.GlobalChannelMap));
        engine.SetValue("globalMap", new MapScript(maps.GlobalMap));
        engine.SetValue("$", new Func<string, object?>(key => maps.Find(key) ?? maps.Configuration?.Get(key)));
        engine.SetValue("$cfg", new Func<string, string?>(key => maps.Configuration?.Get(key)));
        engine.SetValue("configurationMap", new ConfigurationMapScript(maps.Configuration));
        engine.SetValue("logger", new LoggerScript(logger, log, ctx.Channel.Id));
        engine.SetValue("router", new RouterScript(router, ctx));
        engine.SetValue("hl7", new Hl7Helpers());
        engine.SetValue("DateUtil", DateUtil);
        engine.SetValue("XmlUtil", XmlUtil);
        engine.SetValue("JsonUtil", JsonUtil);
        engine.SetValue("uuid", new Func<string>(() => Guid.NewGuid().ToString()));
        engine.SetValue("formatDate", new Func<string, string>(f => DateTimeOffset.Now.ToString(f, CultureInfo.InvariantCulture)));
        engine.SetValue("lookup", new Func<string, string, string?, string?>((table, key, fallback) => lookups.Find(table, key) ?? fallback));
        engine.SetValue("messageId", ctx.MessageId);
        engine.SetValue("channelId", ctx.Channel.Id);
        engine.SetValue("channelName", ctx.Channel.Name);
        engine.SetValue("destinationName", ctx.DestinationName ?? "");
        engine.SetValue("tmp", JsValue.Undefined);
        if (ctx.DestinationSet is { } destinations) engine.SetValue("destinationSet", new DestinationSetScript(destinations));

        switch (ctx.Content)
        {
            case Hl7Content hl7:
                engine.SetValue("msg", new Hl7Script(hl7.Message));
                engine.SetValue("ack", new Func<string, string?, string>((code, text) => Hl7.Acknowledgement.Create(hl7.Message, code, text).ToString()));
                break;
            case JsonContent json:
                engine.SetValue("__json", json.Serialize());
                engine.Execute("var msg = JSON.parse(__json); __json = undefined;");
                break;
            case XmlContent xml:
                engine.SetValue("msg", new XmlScript(xml));
                break;
            case RawContent raw:
                engine.SetValue("msg", raw.Text);
                break;
            case DelimitedContent delimited:
                engine.SetValue("msg", new DelimitedScript(delimited, engine));
                break;
            case X12Content x12:
                engine.SetValue("msg", new X12Script(x12));
                break;
        }
        return engine;
    }

    /// <summary>After a transformer script: pick up a replaced <c>msg</c> (new text or object) or JSON changes.</summary>
    private static void ReadBack(Engine engine, MessageContext ctx)
    {
        var tmp = engine.GetValue("tmp");
        if (!tmp.IsUndefined()) ctx.Output = ToText(engine, tmp);
        var msg = engine.GetValue("msg");
        switch (ctx.Content)
        {
            case Hl7Content hl7:
                if (msg.IsString()) hl7.Replace(Hl7.Hl7Message.Parse(msg.AsString()));
                else if (msg.ToObject() is Hl7Script script && !ReferenceEquals(script.Message, hl7.Message)) hl7.Replace(script.Message);
                break;
            case JsonContent json:
                var text = engine.Evaluate("JSON.stringify(msg)");
                json.Root = System.Text.Json.Nodes.JsonNode.Parse(text.IsString() ? text.AsString() : "null")
                    ?? throw new ScriptException("msg must remain a JSON value.");
                break;
            case XmlContent xml:
                if (msg.IsString()) xml.Document = System.Xml.Linq.XDocument.Parse(msg.AsString());
                break;
            case RawContent raw:
                raw.Text = ToText(engine, msg);
                break;
            case DelimitedContent:
                if (msg.IsString()) ctx.Content = DelimitedContent.Parse(msg.AsString(), ctx.Channel.Delimited);
                else if (msg.ToObject() is DelimitedScript d && !ReferenceEquals(d.Content, ctx.Content)) ctx.Content = d.Content;
                break;
            case X12Content:
                if (msg.IsString()) ctx.Content = X12Content.Parse(msg.AsString());
                else if (msg.ToObject() is X12Script x && !ReferenceEquals(x.Content, ctx.Content)) ctx.Content = x.Content;
                break;
        }
    }

    private static string ToText(Engine engine, JsValue value) => value switch
    {
        _ when value.IsString() => value.AsString(),
        _ when value.IsNull() || value.IsUndefined() => "",
        JsObject when value.ToObject() is not (Hl7Script or XmlScript or DelimitedScript or X12Script) => engine.Evaluate("JSON.stringify").Call(value).AsString(),
        _ => value.ToObject()?.ToString() ?? "",
    };
}

/// <summary>Shared JavaScript functions, one file per template in <c>templates/</c>, loaded before every script.</summary>
public sealed class CodeTemplateLibrary
{
    private volatile IReadOnlyList<Prepared<Acornima.Ast.Script>> _prepared = [];
    private volatile IReadOnlyDictionary<string, string> _sources = new Dictionary<string, string>();

    public IReadOnlyList<Prepared<Acornima.Ast.Script>> Prepared => _prepared;

    public IReadOnlyDictionary<string, string> Sources => _sources;

    /// <summary>Replaces the library. Returns compile errors by template name; templates with errors are left out.</summary>
    public IReadOnlyDictionary<string, string> Load(IReadOnlyDictionary<string, string> sources)
    {
        var errors = new Dictionary<string, string>();
        var prepared = new List<Prepared<Acornima.Ast.Script>>();
        foreach (var (name, code) in sources.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            try
            {
                prepared.Add(Engine.PrepareScript(code, source: name));
            }
            catch (Exception ex) when (ex is Acornima.ParseErrorException or JintException)
            {
                errors[name] = ex.Message;
            }
        }
        _prepared = prepared;
        _sources = sources;
        return errors;
    }
}
