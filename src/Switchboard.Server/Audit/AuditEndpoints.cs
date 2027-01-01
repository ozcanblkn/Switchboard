using System.Globalization;
using System.Text;
using Microsoft.Extensions.Options;
using Switchboard.Server.Security;

namespace Switchboard.Server.Audit;

public static class AuditEndpoints
{
    private const int ExportLimit = 100_000;

    public static void MapAudit(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/audit").RequireAuthorization(Roles.CanAdminister);

        api.MapGet("", async (HttpRequest request, AuditLog log, IOptions<SwitchboardOptions> options, CancellationToken ct) =>
        {
            var page = await log.QueryAsync(FromQuery(request.Query), ct);
            return Results.Ok(new { page.Items, page.NextBefore, retentionDays = options.Value.AuditRetentionDays });
        });

        api.MapGet("/actions", () => Results.Ok(AuditActions.All));

        // The same filters as the list, as a CSV file for auditors and spreadsheets.
        api.MapGet("/export", async (HttpContext http, AuditLog log, CancellationToken ct) =>
        {
            var query = FromQuery(http.Request.Query);
            await http.AuditAsync(AuditActions.AuditExport, detail: AuditTrail.FilterOf(http));
            http.Response.ContentType = "text/csv; charset=utf-8";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"audit-{DateTime.UtcNow:yyyyMMdd-HHmmss}.csv\"";
            // the byte order mark makes spreadsheet programs read the file as UTF-8 rather than the local code page
            await using var writer = new StreamWriter(http.Response.Body, new UTF8Encoding(true));
            await writer.WriteAsync("time,user,role,action,target,detail,address\r\n");
            await foreach (var e in log.AllAsync(query, ExportLimit, ct))
            {
                await writer.WriteAsync(string.Join(',', [
                    e.Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                    Csv(e.User), Csv(e.Role), Csv(e.Action), Csv(e.Target), Csv(e.Detail), Csv(e.Address)]) + "\r\n");
            }
        });
    }

    public static AuditQuery FromQuery(IQueryCollection q)
    {
        static string? Text(IQueryCollection q, string key) => q[key].ToString() is { Length: > 0 } v ? v.Trim() : null;
        static DateTimeOffset? Time(IQueryCollection q, string key) =>
            DateTimeOffset.TryParse(Text(q, key), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        return new AuditQuery
        {
            User = Text(q, "user"),
            Action = Text(q, "action"),
            Target = Text(q, "target"),
            From = Time(q, "from"),
            To = Time(q, "to"),
            Before = long.TryParse(Text(q, "before"), CultureInfo.InvariantCulture, out var before) ? before : null,
            Limit = int.TryParse(Text(q, "limit"), CultureInfo.InvariantCulture, out var limit) ? Math.Clamp(limit, 1, 500) : 100,
        };
    }

    /// <summary>Quotes a CSV field, and defuses values a spreadsheet would run as a formula (a user name such as
    /// <c>=HYPERLINK(...)</c> typed into a failed sign-in).</summary>
    public static string Csv(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r') value = "'" + value;
        return value.IndexOfAny([',', '"', '\r', '\n']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }
}

/// <summary>Deletes audit entries past <c>Switchboard:AuditRetentionDays</c> at startup and then on the prune interval.</summary>
public sealed class AuditPruner(AuditLog log, IOptions<SwitchboardOptions> options, ILogger<AuditPruner> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(Math.Max(1, options.Value.PruneIntervalMinutes)));
        try
        {
            do
            {
                var days = options.Value.AuditRetentionDays;
                var removed = await log.PruneAsync(days, ct).ConfigureAwait(false);
                if (removed > 0)
                {
                    logger.LogInformation("Pruned {Count} audit entries older than {Days} days", removed, days);
                    // pruning is itself accountable: the trail shows when and why entries left it
                    await log.AppendAsync(AuditActions.AuditPrune, "system", null, null, $"Removed {removed} entries older than {days} days", null).ConfigureAwait(false);
                }
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
        }
    }
}
