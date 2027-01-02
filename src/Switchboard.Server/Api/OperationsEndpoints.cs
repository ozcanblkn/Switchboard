using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Switchboard.Alerts;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Server.Audit;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;
using Switchboard.Storage;

namespace Switchboard.Server.Api;

public sealed record CloneRequest(string Id, string? Name);

/// <summary>Everything under the config directory in one file, for moving interfaces between servers.</summary>
public sealed record ConfigBundle
{
    public string Format { get; init; } = "switchboard-config";
    public int Version { get; init; } = 1;
    public DateTimeOffset ExportedAt { get; init; }
    public IReadOnlyList<JsonNode> Channels { get; init; } = [];
    public IReadOnlyDictionary<string, string> Templates { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> Lookups { get; init; } = new Dictionary<string, string>();
    public JsonNode? Alerts { get; init; }
    /// <summary>configuration.json as it is stored.</summary>
    public JsonNode? Configuration { get; init; }
    public IReadOnlyDictionary<string, string> GlobalScripts { get; init; } = new Dictionary<string, string>();
}

/// <summary>The message browser's filters, shared by search, export and bulk reprocess so all three act on the same
/// set. Custom metadata columns are passed as <c>meta.name=value</c>.</summary>
public static partial class MessageFilter
{
    // the same rule the channel validator applies to metadata column names; anything else cannot match a column
    [System.Text.RegularExpressions.GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,31}$")]
    private static partial System.Text.RegularExpressions.Regex MetadataName();

    public static MessageQuery FromQuery(IQueryCollection q, int defaultLimit = 50, int maxLimit = 500)
    {
        static string? Text(IQueryCollection q, string key) => q[key].ToString() is { Length: > 0 } v ? v : null;
        var metadata = q.Where(kv => kv.Key.StartsWith("meta.", StringComparison.Ordinal) && MetadataName().IsMatch(kv.Key[5..]) && kv.Value.ToString().Length > 0)
            .ToDictionary(kv => kv.Key[5..], kv => kv.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        return new MessageQuery
        {
            ChannelId = Text(q, "channel"),
            Status = Enum.TryParse<MessageStatus>(Text(q, "status"), true, out var s) ? s : null,
            Text = Text(q, "q"),
            CorrelationId = Text(q, "correlationId"),
            From = DateTimeOffset.TryParse(Text(q, "from"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var from) ? from : null,
            To = DateTimeOffset.TryParse(Text(q, "to"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var to) ? to : null,
            Before = long.TryParse(Text(q, "before"), CultureInfo.InvariantCulture, out var before) ? before : null,
            Limit = Math.Clamp(int.TryParse(Text(q, "limit"), CultureInfo.InvariantCulture, out var limit) ? limit : defaultLimit, 1, maxLimit),
            Metadata = metadata.Count > 0 ? metadata : null,
            Error = Text(q, "error"),
            Destination = Text(q, "destination"),
            DestinationStatus = Enum.TryParse<MessageStatus>(Text(q, "destinationStatus"), true, out var ds) ? ds : null,
            ContentType = Enum.TryParse<SearchContent>(Text(q, "contentType"), true, out var content) ? content : SearchContent.Any,
            MinSize = int.TryParse(Text(q, "minSize"), CultureInfo.InvariantCulture, out var min) && min > 0 ? min : null,
            MaxSize = int.TryParse(Text(q, "maxSize"), CultureInfo.InvariantCulture, out var max) && max >= 0 ? max : null,
        };
    }

    /// <summary>True when the query narrows the set at all; bulk actions refuse to touch every message at once.</summary>
    public static bool IsNarrowed(MessageQuery q) =>
        q.ChannelId is not null || q.Status is not null || q.Text is not null || q.Metadata is not null || q.From is not null || q.To is not null
        || q.CorrelationId is not null || q.Error is not null || q.Destination is not null || q.DestinationStatus is not null || q.MinSize is not null || q.MaxSize is not null;

    /// <summary>A reprocess's choices: <c>reprocessTo</c> (repeatable) names the destinations, <c>overwrite=true</c>
    /// replaces the original's results instead of creating a new message.</summary>
    public static (IReadOnlyCollection<string>? Destinations, bool Overwrite) ReprocessOptions(IQueryCollection q)
    {
        var names = q["reprocessTo"].Where(v => !string.IsNullOrEmpty(v)).Select(v => v!).Distinct(StringComparer.Ordinal).ToList();
        return (q.ContainsKey("reprocessTo") ? names : null, string.Equals(q["overwrite"], "true", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Attachments of removed messages. A folder that cannot be deleted now is deleted by the pruner once it is
    /// past the channel's retention, because the store no longer knows its message.</summary>
    public static void DeleteAttachments(ChannelEngine engine, IEnumerable<(string ChannelId, long Id)> messages)
    {
        if (engine.Attachments is not { } store) return;
        foreach (var (channelId, id) in messages)
        {
            try
            {
                store.Delete(channelId, id);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Walks every page of a search, newest first, up to <paramref name="max"/> messages.</summary>
    public static async IAsyncEnumerable<MessageSummary> AllAsync(IMessageStore store, MessageQuery query, int max,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var page = query with { Limit = 500 };
        var count = 0;
        while (true)
        {
            var result = await store.SearchAsync(page, ct);
            foreach (var m in result.Items)
            {
                if (count++ >= max) yield break;
                yield return m;
            }
            if (result.NextBefore is null) yield break;
            page = page with { Before = result.NextBefore };
        }
    }
}

public static class OperationsEndpoints
{
    private const int ExportLimit = 10_000;
    private const int ReprocessLimit = 1_000;
    private const int RemoveLimit = 50_000;

    public static void MapOperations(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        // Received and errored messages per bucket, for the dashboard charts.
        api.MapGet("/throughput", async (ChannelEngine engine, string? channel, int? hours, bool? byChannel, CancellationToken ct) =>
        {
            var span = TimeSpan.FromHours(Math.Clamp(hours ?? 24, 1, 24 * 14));
            var bucket = span <= TimeSpan.FromHours(3) ? TimeSpan.FromMinutes(5)
                : span <= TimeSpan.FromHours(24) ? TimeSpan.FromMinutes(30)
                : TimeSpan.FromHours(span <= TimeSpan.FromDays(3) ? 2 : 6);
            var now = DateTimeOffset.UtcNow;
            var since = DateTimeOffset.FromUnixTimeMilliseconds(((now - span).ToUnixTimeMilliseconds() / (long)bucket.TotalMilliseconds + 1) * (long)bucket.TotalMilliseconds);
            if (byChannel == true)
            {
                var series = new Dictionary<string, IReadOnlyList<ThroughputBucket>>();
                foreach (var c in engine.Channels) series[c.Definition.Id] = await engine.Store.ThroughputAsync(c.Definition.Id, since, bucket, ct);
                return Results.Ok(new { since, bucketSeconds = (int)bucket.TotalSeconds, series });
            }
            var buckets = await engine.Store.ThroughputAsync(string.IsNullOrEmpty(channel) ? null : channel, since, bucket, ct);
            return Results.Ok(new { since, bucketSeconds = (int)bucket.TotalSeconds, buckets });
        });

        // Download the messages a search matches: as an HL7 batch (raw content) or as JSON lines (everything stored).
        api.MapGet("/messages/export", async (HttpContext http, ChannelEngine engine, MaskingPolicy masking, DemoMode demo, string? format, CancellationToken ct) =>
        {
            var query = MessageFilter.FromQuery(http.Request.Query);
            var masked = masking.AppliesTo(http.User);
            if (masked && masking.RefuseQuery(query) is { } refusal)
            {
                await Results.Problem(refusal, statusCode: 403).ExecuteAsync(http);
                return;
            }
            if (masked) query = MaskingPolicy.RestrictSearch(query);
            var ndjson = string.Equals(format, "ndjson", StringComparison.OrdinalIgnoreCase);
            http.Response.ContentType = ndjson ? "application/x-ndjson; charset=utf-8" : "text/plain; charset=utf-8";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"messages-{DateTime.UtcNow:yyyyMMdd-HHmmss}.{(ndjson ? "ndjson" : "hl7")}\"";
            await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(false));
            await foreach (var summary in MessageFilter.AllAsync(engine.Store, query, demo.ExportSize(http.User, ExportLimit), ct))
            {
                var detail = await engine.Store.GetAsync(summary.Id, ct);
                if (detail is null) continue;
                if (masked) detail = masking.Detail(detail);
                if (ndjson) await writer.WriteAsync(JsonSerializer.Serialize(detail, AlertJson.Compact) + "\n");
                else if (detail.Raw is { Length: > 0 } raw) await writer.WriteAsync(raw.TrimEnd('\r', '\n') + "\r\n");
            }
        });

        // Reprocess every message a search matches, oldest first: as new messages, or in place with overwrite=true,
        // optionally only to the destinations named in reprocessTo.
        api.MapPost("/messages/reprocess", async (HttpRequest request, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var query = MessageFilter.FromQuery(request.Query);
            var (destinations, overwrite) = MessageFilter.ReprocessOptions(request.Query);
            if (!MessageFilter.IsNarrowed(query))
                return Results.Problem("Narrow the search (channel, status, text, metadata or time) before reprocessing in bulk.", statusCode: 400);
            if (destinations is not null && query.ChannelId is null)
                return Results.Problem("Choose a channel to reprocess to selected destinations.", statusCode: 400);
            if (masking.AppliesTo(user))
            {
                if (masking.RefuseQuery(query) is { } refusal) return Results.Problem(refusal, statusCode: 403);
                query = MaskingPolicy.RestrictSearch(query);
            }
            var ids = new List<long>();
            await foreach (var m in MessageFilter.AllAsync(engine.Store, query, ReprocessLimit + 1, ct)) ids.Add(m.Id);
            if (ids.Count > ReprocessLimit)
                return Results.Problem($"The search matches more than {ReprocessLimit} messages. Narrow it down and reprocess in parts.", statusCode: 400);
            int done = 0, skipped = 0;
            var failures = new List<string>();
            foreach (var id in ids.Order())
            {
                try
                {
                    if (await engine.ReprocessAsync(id, destinations, overwrite, ct) is null) skipped++;
                    else done++;
                }
                catch (Exception ex) when (ex is ChannelUnavailableException or ReprocessException)
                {
                    if (failures.Count < 10) failures.Add($"{id}: {ex.Message}");
                    skipped++;
                }
            }
            var to = destinations is null ? "" : $" to {string.Join(", ", destinations)}";
            await engine.Store.AddEventAsync("info", query.ChannelId, $"{user.Identity?.Name} reprocessed {done} messages in bulk{to}{(overwrite ? ", overwriting their results" : "")}", ct);
            return Results.Ok(new { reprocessed = done, skipped, failures });
        }).RequireAuthorization(Roles.CanOperate);

        // Remove every message a search matches (a channel alone removes all of its messages). Messages still being
        // processed or with queued deliveries are kept and counted.
        api.MapPost("/messages/remove", async (HttpRequest request, ChannelEngine engine, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var query = MessageFilter.FromQuery(request.Query);
            if (!MessageFilter.IsNarrowed(query))
                return Results.Problem("Choose a channel or narrow the search before removing messages.", statusCode: 400);
            var found = new List<(string ChannelId, long Id)>();
            await foreach (var m in MessageFilter.AllAsync(engine.Store, query, RemoveLimit + 1, ct)) found.Add((m.ChannelId, m.Id));
            var more = found.Count > RemoveLimit;
            if (more) found.RemoveAt(found.Count - 1);
            var deleted = (await engine.Store.DeleteAsync([.. found.Select(f => f.Id)], ct)).ToHashSet();
            MessageFilter.DeleteAttachments(engine, found.Where(f => deleted.Contains(f.Id)));
            foreach (var channel in found.Where(f => deleted.Contains(f.Id)).GroupBy(f => f.ChannelId))
                await engine.Store.AddEventAsync("warn", channel.Key, $"{user.Identity?.Name} removed {channel.Count()} messages ({AuditTrail.FilterOf(request.HttpContext)})", ct);
            return Results.Ok(new { removed = deleted.Count, kept = found.Count - deleted.Count, more });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/channels/{id}/export", (string id, ChannelRepository repo, ClaimsPrincipal user) =>
            repo.LoadText(id) is { } text
                ? Results.File(Encoding.UTF8.GetBytes(text.RedactJsonFor(user)), "application/json", $"{id}.json")
                : Results.NotFound());

        api.MapPost("/channels/{id}/clone", async (string id, CloneRequest req, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            if (repo.Load(id) is not { } original) return Results.NotFound();
            if (!ChannelValidator.IsValidId(req.Id)) return Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["Use lower-case letters, digits and dashes."] });
            var channels = repo.LoadChannels().Channels;
            if (channels.Any(c => c.Id == req.Id)) return Results.Problem($"Channel '{req.Id}' already exists.", statusCode: 409);
            // a copy starts disabled: it usually listens on the same port or reads the same folder as the original
            var copy = original with { Id = req.Id, Name = string.IsNullOrWhiteSpace(req.Name) ? original.Name + " (copy)" : req.Name, Enabled = false };
            var problems = ChannelValidator.Validate(copy, channels, repo.ReservedPorts);
            if (problems.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["channel"] = [.. problems] });
            repo.Save(copy);
            await host.SyncAsync(ct);
            return Results.Ok(new { saved = copy.Id });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/config/export", (ChannelRepository repo) =>
        {
            var bundle = new ConfigBundle
            {
                ExportedAt = DateTimeOffset.UtcNow,
                Channels = [.. repo.LoadChannels().Channels.Select(c => JsonNode.Parse(ChannelJson.Serialize(c))!)],
                Templates = repo.LoadTemplates(),
                Lookups = repo.LoadLookups(),
                Alerts = repo.LoadAlertsText() is { } a ? JsonNode.Parse(a) : null,
                Configuration = repo.LoadConfigurationText() is { } cfg ? JsonNode.Parse(cfg) : null,
                GlobalScripts = repo.LoadGlobalScripts(),
            };
            return Results.File(JsonSerializer.SerializeToUtf8Bytes(bundle, new JsonSerializerOptions(ChannelJson.Options) { WriteIndented = true }),
                "application/json", $"switchboard-config-{DateTime.UtcNow:yyyyMMdd}.json");
        }).RequireAuthorization(Roles.CanAdminister);

        // Imports a bundle from /config/export, or a single channel file. Nothing is written unless everything validates.
        api.MapPost("/config/import", async (HttpRequest request, ChannelRepository repo, EngineHost host, bool? overwrite, CancellationToken ct) =>
        {
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var text = await reader.ReadToEndAsync(ct);
            ConfigBundle bundle;
            List<ChannelDefinition> incoming;
            try
            {
                var node = JsonNode.Parse(text) as JsonObject ?? throw new JsonException("Expected a JSON object.");
                bundle = node.ContainsKey("format")
                    ? node.Deserialize<ConfigBundle>(ChannelJson.Options) ?? new ConfigBundle()
                    : new ConfigBundle { Channels = [node] };
                if (bundle.Format != "switchboard-config") throw new JsonException($"Unknown format '{bundle.Format}'.");
                incoming = [.. bundle.Channels.Select(c => ChannelJson.Deserialize(c.ToJsonString()))];
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ex.Message] });
            }

            var existing = repo.LoadChannels().Channels;
            var conflicts = incoming.Where(c => existing.Any(e => e.Id == c.Id)).Select(c => c.Id).ToList();
            if (conflicts.Count > 0 && overwrite != true)
                return Results.Problem($"These channels already exist: {string.Join(", ", conflicts)}. Import again with overwrite to replace them.", statusCode: 409);
            var merged = existing.Where(e => incoming.All(c => c.Id != e.Id)).Concat(incoming).ToList();
            var problems = incoming.SelectMany(c => ChannelValidator.Validate(c, merged, repo.ReservedPorts).Select(p => $"{c.Id}: {p}"))
                .Concat(bundle.Templates.Keys.Concat(bundle.Lookups.Keys).Where(n => !ChannelValidator.IsValidId(n)).Select(n => $"'{n}' is not a valid template or lookup name."))
                .ToList();
            if (bundle.Alerts is { } alerts)
            {
                try
                {
                    problems.AddRange(AlertJson.Validate(AlertJson.Deserialize(alerts.ToJsonString()), merged.Select(c => c.Id), smtpConfigured: true).Select(p => "alerts: " + p));
                }
                catch (JsonException ex)
                {
                    problems.Add("alerts: " + ex.Message);
                }
            }
            IReadOnlyList<Scripting.ConfigurationEntry>? configuration = null;
            if (bundle.Configuration is { } cfgNode)
            {
                try
                {
                    configuration = Scripting.ConfigurationMap.Parse(cfgNode.ToJsonString());
                    problems.AddRange(Scripting.ConfigurationMap.Validate(configuration).Select(p => "configuration: " + p));
                }
                catch (JsonException ex)
                {
                    problems.Add("configuration: " + ex.Message);
                }
            }
            foreach (var (name, code) in bundle.GlobalScripts)
            {
                if (!Scripting.GlobalScriptSet.Names.Contains(name)) problems.Add($"'{name}' is not a global script name.");
                else if (Scripting.ScriptHost.Validate(code) is { } scriptError) problems.Add($"global/{name}.js: {scriptError}");
            }
            if (problems.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [.. problems] });

            foreach (var (name, code) in bundle.Templates) repo.SaveTemplate(name, code);
            foreach (var (name, csv) in bundle.Lookups) repo.SaveLookup(name, csv);
            foreach (var c in incoming) repo.Save(c);
            if (bundle.Alerts is { } a) repo.SaveAlerts(a.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            if (configuration is not null) repo.SaveConfiguration(configuration);
            foreach (var (name, code) in bundle.GlobalScripts) repo.SaveGlobalScript(name, code);
            await host.SyncAsync(ct);
            return Results.Ok(new { channels = incoming.Select(c => c.Id), templates = bundle.Templates.Count, lookups = bundle.Lookups.Count, alerts = bundle.Alerts is not null });
        }).RequireAuthorization(Roles.CanAdminister);
    }

    public static void MapAlerts(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/alerts");

        // webhook actions carry URLs and headers (Authorization), so viewers get the rules redacted
        api.MapGet("", (AlertMonitor monitor, ChannelRepository repo, ConfigurationState state, ClaimsPrincipal user,
            Microsoft.Extensions.Options.IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions> json) => Results.Ok(new
        {
            rules = JsonSerializer.SerializeToNode(monitor.Rules, json.Value.SerializerOptions).RedactFor(user),
            text = (repo.LoadAlertsText() ?? AlertJson.Serialize(new AlertFile())).RedactJsonFor(user),
            error = state.AlertsError,
            smtpConfigured = monitor.Mail.Host is not null,
            history = monitor.History,
        }));

        api.MapPut("", async (TextBody body, AlertMonitor monitor, ChannelRepository repo, ChannelEngine engine, EngineHost host, CancellationToken ct) =>
        {
            AlertFile file;
            try
            {
                file = AlertJson.Deserialize(body.Text);
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["alerts"] = [ex.Message] });
            }
            var problems = AlertJson.Validate(file, repo.LoadChannels().Channels.Select(c => c.Id), monitor.Mail.Host is not null);
            if (problems.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["alerts"] = [.. problems] });
            repo.SaveAlerts(AlertJson.Serialize(file));
            await host.SyncAsync(ct);
            return Results.Ok(new { rules = file.Alerts.Count });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapPost("/{id}/test", async (string id, AlertMonitor monitor, CancellationToken ct) =>
            monitor.Rules.FirstOrDefault(r => r.Id == id) is { } rule
                ? Results.Ok(await monitor.TestAsync(rule, ct))
                : Results.NotFound()).RequireAuthorization(Roles.CanOperate);
    }
}
