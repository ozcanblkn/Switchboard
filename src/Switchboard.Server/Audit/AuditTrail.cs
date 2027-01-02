using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Routing.Patterns;
using Switchboard.Channels;
using Switchboard.Server.Security;

namespace Switchboard.Server.Audit;

/// <summary>Action names in the audit trail. The part before the dot is the group the audit filter can select.</summary>
public static class AuditActions
{
    public const string SignIn = "auth.sign-in";
    public const string SignInFailed = "auth.sign-in-failed";
    public const string SignOut = "auth.sign-out";
    public const string PasswordChange = "auth.password-change";

    public const string UserCreate = "user.create";
    public const string UserRole = "user.role";
    public const string UserPasswordReset = "user.password-reset";
    public const string UserDisable = "user.disable";
    public const string UserEnable = "user.enable";
    public const string UserDelete = "user.delete";

    public const string MessageView = "message.view";
    public const string MessageSend = "message.send";
    public const string MessageReprocess = "message.reprocess";
    public const string MessageBulkReprocess = "message.bulk-reprocess";
    public const string MessageExport = "message.export";
    public const string MessageRemove = "message.remove";
    public const string MessageBulkRemove = "message.bulk-remove";
    public const string MessageAttachment = "message.attachment";

    public const string ChannelCreate = "channel.create";
    public const string ChannelUpdate = "channel.update";
    public const string ChannelDelete = "channel.delete";
    public const string ChannelClone = "channel.clone";
    public const string ChannelExport = "channel.export";
    public const string ChannelStart = "channel.start";
    public const string ChannelStop = "channel.stop";
    public const string ChannelPause = "channel.pause";
    public const string QueueClear = "channel.clear-queue";
    public const string StatisticsReset = "channel.reset-statistics";
    public const string StatisticsResetAll = "channel.reset-all-statistics";

    public const string TemplateUpdate = "template.update";
    public const string LookupUpdate = "lookup.update";
    public const string AlertsUpdate = "alerts.update";

    public const string ConfigExport = "config.export";
    public const string ConfigImport = "config.import";
    public const string ConfigurationMapUpdate = "config.configuration-map";
    public const string GlobalScriptUpdate = "config.global-script";

    public const string AuditExport = "audit.export";
    public const string AuditPrune = "audit.prune";

    public static IReadOnlyList<string> All { get; } = [.. typeof(AuditActions).GetFields()
        .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).Order(StringComparer.Ordinal)];
}

public static class AuditTrail
{
    /// <summary>Records an action by the signed-in user (or <paramref name="user"/> during sign-in, before there is one).</summary>
    public static Task AuditAsync(this HttpContext http, string action, string? target = null, string? detail = null, string? user = null, string? role = null) =>
        http.RequestServices.GetRequiredService<AuditLog>().AppendAsync(action,
            user ?? http.User.Identity?.Name,
            role ?? http.User.FindFirstValue(ClaimTypes.Role),
            target, detail, AddressOf(http));

    public static string? AddressOf(HttpContext http) =>
        http.Connection.RemoteIpAddress is { } ip ? (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString() : null;

    /// <summary>The query string as a reader would type it, e.g. <c>channel=adt-router&amp;status=error</c>.</summary>
    public static string FilterOf(HttpContext http) =>
        http.Request.QueryString.HasValue ? WebUtility.UrlDecode(http.Request.QueryString.Value![1..]) : "no filter";
}

/// <summary>
/// Records the audited API calls that succeed. The routes live in one table here instead of in every endpoint, so
/// what is audited can be reviewed in one place and endpoints stay about what they do. Sign-in and user
/// management record their own entries, because they know things the request does not show (who failed, which
/// role was granted).
/// </summary>
public sealed class AuditMiddleware(RequestDelegate next)
{
    private delegate Task<Inspection> Inspector(HttpContext http);

    /// <summary>What a request looked like before it ran: the action when it depends on state, and a detail.</summary>
    private readonly record struct Inspection(string? Action = null, string? Detail = null);

    private sealed record Rule(string Action, string[] TargetRoute, Inspector? Inspect = null);

    private static readonly Dictionary<(string Method, string Pattern), Rule> Rules = new()
    {
        [("GET", "/api/messages/{id:long}")] = new(AuditActions.MessageView, ["id"]),
        [("GET", "/api/messages/{id:long}/attachments/{attachmentId}")] = new(AuditActions.MessageAttachment, ["id", "attachmentId"]),
        [("POST", "/api/messages/{id:long}/reprocess")] = new(AuditActions.MessageReprocess, ["id"], OptionalQueryDetail),
        [("DELETE", "/api/messages/{id:long}")] = new(AuditActions.MessageRemove, ["id"]),
        [("POST", "/api/messages/remove")] = new(AuditActions.MessageBulkRemove, [], QueryDetail),
        [("POST", "/api/messages/reprocess")] = new(AuditActions.MessageBulkReprocess, [], QueryDetail),
        [("GET", "/api/messages/export")] = new(AuditActions.MessageExport, [], QueryDetail),
        [("POST", "/api/channels/{id}/messages")] = new(AuditActions.MessageSend, ["id"]),
        [("PUT", "/api/channels/{id}")] = new(AuditActions.ChannelUpdate, ["id"], CreateOrUpdate),
        [("DELETE", "/api/channels/{id}")] = new(AuditActions.ChannelDelete, ["id"]),
        [("POST", "/api/channels/{id}/clone")] = new(AuditActions.ChannelClone, ["id"], CloneDetail),
        [("GET", "/api/channels/{id}/export")] = new(AuditActions.ChannelExport, ["id"]),
        [("POST", "/api/channels/{id}/start")] = new(AuditActions.ChannelStart, ["id"]),
        [("POST", "/api/channels/{id}/stop")] = new(AuditActions.ChannelStop, ["id"]),
        [("POST", "/api/channels/{id}/pause")] = new(AuditActions.ChannelPause, ["id"]),
        [("POST", "/api/channels/{id}/destinations/{name}/clear-queue")] = new(AuditActions.QueueClear, ["id", "name"]),
        [("POST", "/api/channels/{id}/statistics/reset")] = new(AuditActions.StatisticsReset, ["id"], OptionalQueryDetail),
        [("POST", "/api/statistics/reset")] = new(AuditActions.StatisticsResetAll, []),
        [("PUT", "/api/templates/{name}")] = new(AuditActions.TemplateUpdate, ["name"]),
        [("PUT", "/api/lookups/{name}")] = new(AuditActions.LookupUpdate, ["name"]),
        [("PUT", "/api/alerts")] = new(AuditActions.AlertsUpdate, []),
        [("PUT", "/api/configuration")] = new(AuditActions.ConfigurationMapUpdate, []),
        [("PUT", "/api/global-scripts/{name}")] = new(AuditActions.GlobalScriptUpdate, ["name"]),
        [("GET", "/api/config/export")] = new(AuditActions.ConfigExport, []),
        [("POST", "/api/config/import")] = new(AuditActions.ConfigImport, [], ImportDetail),
    };

    public async Task InvokeAsync(HttpContext http)
    {
        if (http.GetEndpoint() is not RouteEndpoint endpoint
            || !Rules.TryGetValue((http.Request.Method, Normalize(endpoint.RoutePattern)), out var rule))
        {
            await next(http);
            return;
        }
        var inspection = rule.Inspect is null ? default : await rule.Inspect(http);
        await next(http);
        if (http.Response.StatusCode is < 200 or >= 300) return;
        // The anonymous visitor of a public demo can only read masked, synthetic data. Recording every page view
        // would grow the trail without bound and bury what administrators did.
        if (DemoMode.IsVisitor(http.User)) return;
        var target = rule.TargetRoute.Length == 0 ? null : string.Join("/", rule.TargetRoute.Select(k => http.GetRouteValue(k)?.ToString()));
        await http.AuditAsync(inspection.Action ?? rule.Action, target, inspection.Detail);
    }

    /// <summary>Route patterns from route groups may lack the leading slash; the table is written with it.</summary>
    private static string Normalize(RoutePattern pattern) => "/" + (pattern.RawText ?? "").TrimStart('/');

    /// <summary>The filter an export or bulk reprocess used, so the entry says which messages were touched.</summary>
    private static Task<Inspection> QueryDetail(HttpContext http) =>
        Task.FromResult(new Inspection(Detail: AuditTrail.FilterOf(http)));

    /// <summary>The choices in the query, when there are any: a reprocess's reprocessTo and overwrite, a reset's destination.</summary>
    private static Task<Inspection> OptionalQueryDetail(HttpContext http) =>
        Task.FromResult(new Inspection(Detail: http.Request.QueryString.HasValue ? AuditTrail.FilterOf(http) : null));

    private static Task<Inspection> CreateOrUpdate(HttpContext http)
    {
        var id = http.GetRouteValue("id")?.ToString();
        var exists = id is not null && http.RequestServices.GetRequiredService<ChannelRepository>().LoadText(id) is not null;
        return Task.FromResult(new Inspection(exists ? AuditActions.ChannelUpdate : AuditActions.ChannelCreate));
    }

    private static async Task<Inspection> CloneDetail(HttpContext http)
    {
        using var body = await ReadBodyAsync(http);
        return new Inspection(Detail: body?.RootElement.TryGetProperty("id", out var id) == true && id.ValueKind == JsonValueKind.String ? $"as {id.GetString()}" : null);
    }

    private static async Task<Inspection> ImportDetail(HttpContext http)
    {
        using var body = await ReadBodyAsync(http);
        if (body is null || body.RootElement.ValueKind != JsonValueKind.Object) return default;
        var root = body.RootElement;
        var bundle = root.TryGetProperty("format", out _);
        var channels = bundle
            ? root.TryGetProperty("channels", out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().ToList() : []
            : [root];
        var ids = channels.Select(c => c.ValueKind == JsonValueKind.Object && c.TryGetProperty("id", out var id) ? id.ToString() : "?");
        var parts = new List<string> { $"channels: {string.Join(", ", ids)}" };
        // a bundle also writes templates, lookups and alert rules, which get no entries of their own
        if (bundle)
        {
            foreach (var key in new[] { "templates", "lookups" })
            {
                if (root.TryGetProperty(key, out var map) && map.ValueKind == JsonValueKind.Object && map.EnumerateObject().Any())
                    parts.Add($"{key}: {string.Join(", ", map.EnumerateObject().Select(p => p.Name))}");
            }
            if (root.TryGetProperty("alerts", out var alerts) && alerts.ValueKind == JsonValueKind.Object) parts.Add("alert rules");
        }
        if (http.Request.Query["overwrite"] == "true") parts.Add("overwrite");
        return new Inspection(Detail: string.Join("; ", parts));
    }

    /// <summary>Reads a JSON body and rewinds it for the endpoint. Anything unreadable leaves the entry without a detail.</summary>
    private static async Task<JsonDocument?> ReadBodyAsync(HttpContext http)
    {
        http.Request.EnableBuffering();
        try
        {
            return await JsonDocument.ParseAsync(http.Request.Body, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }, http.RequestAborted);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            http.Request.Body.Position = 0;
        }
    }
}
