using System.Globalization;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Server.Audit;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;
using Switchboard.Storage;

namespace Switchboard.Server.Api;

public sealed record LoginRequest(string Username, string Password);
public sealed record SendRequest(string Message);
public sealed record TestRequest(JsonElement Channel, string Message);
public sealed record TextBody(string Text);
public sealed record ConfigurationBody(IReadOnlyList<ConfigurationEntry>? Entries);
public sealed record DicomEchoRequest(string Host, int Port, string CalledAeTitle, string? CallingAeTitle, int? TimeoutSeconds);

public static class Endpoints
{
    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapPost("/login", async (LoginRequest req, UserDirectory users, LdapAuthenticator directory, IOptions<SwitchboardOptions> options,
            IOptionsMonitor<CookieAuthenticationOptions> cookies, HttpContext http) =>
        {
            var local = options.Value.LocalLoginAllowed();
            var ldap = options.Value.Ldap;
            if (!local && !ldap.Enabled) return Results.Problem($"Sign in with {options.Value.Oidc.DisplayName}.", statusCode: 403);
            if (local && users.Authenticate(req.Username, req.Password) is { } user)
            {
                await Sessions.SignInAsync(http, user);
                await http.AuditAsync(AuditActions.SignIn, detail: "password", user: user.Username, role: user.Role);
                return Results.Ok(new { user.Username, user.Role });
            }
            // a name Switchboard knows is always a local account, so a directory entry cannot take it over
            if (ldap.Enabled && users.Find(req.Username ?? "") is null)
            {
                var result = await Task.Run(() => directory.Authenticate(req.Username, req.Password), http.RequestAborted);
                var source = $"{ldap.DisplayName} (LDAP)";
                switch (result.Outcome)
                {
                    case LdapOutcome.Success:
                        var now = (cookies.Get(CookieAuthenticationDefaults.AuthenticationScheme).TimeProvider ?? TimeProvider.System).GetUtcNow();
                        await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, Sessions.Create(result.Username!, result.Role!, Sessions.Ldap, signedIn: now));
                        await http.AuditAsync(AuditActions.SignIn, detail: source, user: result.Username, role: result.Role);
                        return Results.Ok(new { username = result.Username, role = result.Role });
                    case LdapOutcome.NoRole:
                        await http.AuditAsync(AuditActions.SignInFailed, detail: $"{source}: no Switchboard role for this account", user: result.Username);
                        return Results.Problem("Your account has no Switchboard role. Ask an administrator for access.", statusCode: 403);
                    case LdapOutcome.Unavailable:
                        await http.AuditAsync(AuditActions.SignInFailed, detail: $"{source}: the directory could not be used", user: req.Username);
                        return Results.Problem($"The {ldap.DisplayName} cannot be reached right now. Try again in a few minutes{(local ? ", or sign in with a local account" : "")}.", statusCode: 503);
                }
            }
            await http.AuditAsync(AuditActions.SignInFailed, detail: "wrong username or password, or the account is disabled", user: req.Username);
            return Results.Problem("Wrong username or password.", statusCode: 401);
        }).AllowAnonymous().RequireRateLimiting("login");
        auth.MapPost("/logout", async (HttpContext http) =>
        {
            await http.AuditAsync(AuditActions.SignOut);
            await http.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });
        auth.MapGet("/me", (ClaimsPrincipal user, UserDirectory users, DemoMode demo) => Results.Ok(new
        {
            username = user.Identity?.Name,
            role = user.FindFirstValue(ClaimTypes.Role),
            source = Sessions.SourceOf(user),
            canChangePassword = Sessions.SourceOf(user) == Sessions.Local && users.Find(user.Identity?.Name ?? "")?.Managed == true,
            demo = DemoMode.IsVisitor(user) ? new { banner = demo.Options.Banner } : null,
        }));
    }

    public static void MapChannels(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/dashboard", async (ChannelEngine engine, ConfigurationState config, CancellationToken ct) =>
        {
            var channels = await engine.StatusAsync(ct);
            var stats = await engine.Store.StatisticsAsync(ct);
            return Results.Ok(new
            {
                channels = channels.Select(c => new { channel = c, stats = stats.GetValueOrDefault(c.Id) ?? new ChannelStatistics(0, 0, 0, 0, 0, null) }),
                totals = new
                {
                    received = stats.Total(s => s.Received),
                    filtered = stats.Total(s => s.Filtered),
                    sent = stats.Total(s => s.Sent),
                    queued = stats.Total(s => s.Queued),
                    errored = stats.Total(s => s.Errored),
                    // what the counts above would be without resets, for the hover text
                    lifetime = new StatisticsTotals(stats.Total(s => s.Lifetime.Received), stats.Total(s => s.Lifetime.Filtered),
                        stats.Total(s => s.Lifetime.Sent), stats.Total(s => s.Lifetime.Errored)),
                },
                problems = config.ChannelErrors.Select(e => new { e.File, e.Error })
                    .Concat(config.TemplateErrors.Select(e => new { File = $"templates/{e.Key}.js", Error = e.Value }))
                    .Concat(config.AlertsError is { } alertsError ? [new { File = "alerts.json", Error = alertsError }] : [])
                    .Concat(config.ConfigurationError is { } configurationError ? [new { File = "configuration.json", Error = configurationError }] : [])
                    .Concat(config.GlobalScriptErrors.Select(e => new { File = $"global/{e.Key}.js", Error = e.Value })),
                version = typeof(Endpoints).Assembly.GetName().Version?.ToString(3),
            });
        });

        api.MapGet("/channels/{id}", async (string id, ChannelEngine engine, ChannelRepository repo, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var text = repo.LoadText(id);
            if (text is null && engine.Find(id) is null) return Results.NotFound();
            var status = engine.Find(id) is { } runtime ? await engine.StatusAsync(runtime, ct) : null;
            return Results.Ok(new { definition = text is null ? null : JsonNode.Parse(text).RedactFor(user), status });
        });

        // kept in memory by the running channel and started afresh by each deployment; it never holds message content.
        // The connectors' current states are part of the channel status (sourceConnection, destinations[].connection).
        api.MapGet("/channels/{id}/connections", (string id, ChannelEngine engine) =>
            engine.Find(id) is { } runtime
                ? Results.Ok(new { capacity = ConnectionLog.Capacity, events = runtime.ConnectionLog.Snapshot() })
                : Results.NotFound());

        api.MapPut("/channels/{id}", async (string id, HttpRequest request, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            var (channel, error) = await ReadChannelAsync(request, ct);
            if (channel is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["channel"] = [error!] });
            if (channel.Id != id) return Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["The id in the body must match the URL. Create a new channel to change an id."] });
            var problems = ChannelValidator.Validate(channel, repo.LoadChannels().Channels, repo.ReservedPorts);
            if (problems.Count > 0) return Results.ValidationProblem(new Dictionary<string, string[]> { ["channel"] = [.. problems] });
            repo.Save(channel);
            await host.SyncAsync(ct);
            return Results.Ok(new { saved = channel.Id });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapDelete("/channels/{id}", async (string id, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            if (!repo.Delete(id)) return Results.NotFound();
            await host.SyncAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapPost("/channels/validate", async (HttpRequest request, ChannelRepository repo, CancellationToken ct) =>
        {
            var (channel, error) = await ReadChannelAsync(request, ct);
            if (channel is null) return Results.Ok(new { valid = false, errors = new[] { error } });
            var problems = ChannelValidator.Validate(channel, repo.LoadChannels().Channels, repo.ReservedPorts);
            return Results.Ok(new { valid = problems.Count == 0, errors = problems });
        });

        api.MapPost("/channels/test", (TestRequest req, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user) =>
        {
            ChannelDefinition channel;
            try
            {
                channel = ChannelJson.Deserialize(req.Channel.GetRawText());
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["channel"] = [ex.Message] });
            }
            var result = engine.Test(channel, req.Message);
            return Results.Ok(masking.AppliesTo(user) ? masking.Test(result) : result);
        }).RequireAuthorization(Roles.CanOperate);

        foreach (var action in new[] { "start", "stop", "pause" })
        {
            api.MapPost($"/channels/{{id}}/{action}", async (string id, ChannelEngine engine, CancellationToken ct) =>
            {
                try
                {
                    var found = action switch
                    {
                        "start" => await engine.StartAsync(id, ct),
                        "stop" => await engine.StopAsync(id, ct),
                        _ => await engine.PauseAsync(id, ct),
                    };
                    return found ? Results.Ok(await engine.StatusAsync(engine.Find(id)!, ct)) : Results.NotFound();
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException or IOException or Scripting.ScriptException)
                {
                    return Results.Problem(ex.Message, statusCode: 409);
                }
            }).RequireAuthorization(Roles.CanOperate);
        }

        api.MapPost("/channels/{id}/messages", async (string id, SendRequest req, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var result = await engine.SendAsync(id, req.Message, ct);
                return Results.Ok(masking.AppliesTo(user) ? masking.Result(result) : result);
            }
            catch (ChannelUnavailableException ex)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        }).RequireAuthorization(Roles.CanOperate);

        api.MapPost("/channels/{id}/destinations/{name}/clear-queue", async (string id, string name, ChannelEngine engine, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var cleared = await engine.Store.ClearQueueAsync(id, name, $"Queue cleared by {user.Identity?.Name}", ct);
            await engine.Store.AddEventAsync("warn", id, $"{user.Identity?.Name} cleared {cleared} queued messages from {name}", ct);
            return Results.Ok(new { cleared });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapPost("/channels/{id}/destinations/{name}/retry", (string id, string name, ChannelEngine engine) =>
        {
            var destination = engine.Find(id)?.Destinations.FirstOrDefault(d => d.Definition.Name == name);
            if (destination is null) return Results.NotFound();
            destination.Nudge();
            return Results.Accepted();
        }).RequireAuthorization(Roles.CanOperate);

        // Mirth's "Clear statistics": current counts start from zero, lifetime totals and the messages stay.
        api.MapPost("/channels/{id}/statistics/reset", async (string id, string? destination, ChannelEngine engine, ChannelRepository repo, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var runtime = engine.Find(id);
            if (runtime is null && repo.LoadText(id) is null) return Results.NotFound();
            if (destination is not null && runtime?.Definition.Destinations.Any(d => d.Name == destination) != true)
                return Results.Problem($"Channel {id} has no deployed destination named {destination}.", statusCode: 404);
            var at = DateTimeOffset.UtcNow;
            await engine.Store.ResetStatisticsAsync(id, destination, at, ct);
            await engine.Store.AddEventAsync("info", id, destination is null
                ? $"{user.Identity?.Name} reset the statistics of the channel and its destinations"
                : $"{user.Identity?.Name} reset the statistics of {destination}", ct);
            return Results.Ok(new { resetAt = at });
        }).RequireAuthorization(Roles.CanOperate);

        api.MapPost("/statistics/reset", async (ChannelEngine engine, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var at = DateTimeOffset.UtcNow;
            await engine.Store.ResetStatisticsAsync(null, null, at, ct);
            await engine.Store.AddEventAsync("info", null, $"{user.Identity?.Name} reset the statistics of every channel", ct);
            return Results.Ok(new { resetAt = at });
        }).RequireAuthorization(Roles.CanOperate);

        // the channel form's connection check for a DICOM peer; admin only, because it opens a connection to any host
        api.MapPost("/dicom/echo", async (DicomEchoRequest req, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.Host) || req.Port is < 1 or > 65535 || string.IsNullOrWhiteSpace(req.CalledAeTitle))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["echo"] = ["Host, port (1 to 65535) and the called AE title are required."] });
            var result = await Dicom.EchoAsync(req.Host, req.Port, string.IsNullOrWhiteSpace(req.CallingAeTitle) ? "SWITCHBOARD" : req.CallingAeTitle.Trim(),
                req.CalledAeTitle.Trim(), Math.Clamp(req.TimeoutSeconds ?? 10, 1, 60), ct);
            return Results.Ok(new { success = result.Success, response = result.Response, error = result.Error });
        }).RequireAuthorization(Roles.CanAdminister);
    }

    public static void MapMessages(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/messages", async (HttpRequest request, ChannelEngine engine, MaskingPolicy masking, DemoMode demo, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var query = MessageFilter.FromQuery(request.Query, maxLimit: demo.PageSize(user, 500));
            if (!masking.AppliesTo(user)) return Results.Ok(await engine.Store.SearchAsync(query, ct));
            if (masking.RefuseQuery(query) is { } refusal) return Results.Problem(refusal, statusCode: 403);
            return Results.Ok(masking.Page(await engine.Store.SearchAsync(MaskingPolicy.RestrictSearch(query), ct)));
        });

        api.MapGet("/messages/{id:long}", async (long id, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                if (await engine.Store.GetAsync(id, ct) is not { } m) return Results.NotFound();
                return Results.Ok(masking.AppliesTo(user) ? masking.Detail(m) : m);
            }
            catch (ContentDecryptionException ex)
            {
                return Results.Problem(ex.Message, statusCode: 500);
            }
        });

        // ?reprocessTo=name (repeatable) limits it to some destinations; ?overwrite=true replaces the message's results
        api.MapPost("/messages/{id:long}/reprocess", async (long id, HttpRequest request, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (destinations, overwrite) = MessageFilter.ReprocessOptions(request.Query);
            try
            {
                var result = await engine.ReprocessAsync(id, destinations, overwrite, ct);
                if (result is null) return Results.Problem("The message has no stored content to reprocess.", statusCode: 409);
                var to = destinations is null ? "" : $" to {string.Join(", ", destinations)}";
                await engine.Store.AddEventAsync("info", null, overwrite
                    ? $"{user.Identity?.Name} reprocessed message {id}{to}, overwriting its results"
                    : $"{user.Identity?.Name} reprocessed message {id}{to} as {result.MessageId}", ct);
                return Results.Ok(masking.AppliesTo(user) ? masking.Result(result) : result);
            }
            catch (Exception ex) when (ex is ChannelUnavailableException or ReprocessException)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        }).RequireAuthorization(Roles.CanOperate);

        // removal is for administrators: it deletes patient data and the record of what was sent
        api.MapDelete("/messages/{id:long}", async (long id, ChannelEngine engine, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await engine.Store.GetAsync(id, ct) is not { } m) return Results.NotFound();
            var deleted = await engine.Store.DeleteAsync([id], ct);
            if (deleted.Count == 0) return Results.Problem($"Message {id} is still being processed or has queued deliveries. Clear the queue or wait, then remove it.", statusCode: 409);
            MessageFilter.DeleteAttachments(engine, [(m.Message.ChannelId, id)]);
            await engine.Store.AddEventAsync("warn", m.Message.ChannelId, $"{user.Identity?.Name} removed message {id}", ct);
            return Results.Ok(new { removed = 1 });
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/messages/{id:long}/attachments", async (long id, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (await engine.Store.SearchAsync(new MessageQuery { Before = id + 1, Limit = 1 }, ct) is not { Items: [var m] } || m.Id != id) return Results.NotFound();
            var list = engine.Attachments is { } store ? await store.ListAsync(m.ChannelId, id, ct) : [];
            return Results.Ok(new { attachments = list, downloadable = !masking.AppliesTo(user) });
        });

        // attachments are patient documents that cannot be masked field by field, so a masked role gets none of them
        api.MapGet("/messages/{id:long}/attachments/{attachmentId}", async (long id, string attachmentId, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (masking.AppliesTo(user)) return Results.Problem("Attachments hold patient data, which your role cannot download.", statusCode: 403);
            if (engine.Attachments is not { } store) return Results.NotFound();
            if (await engine.Store.SearchAsync(new MessageQuery { Before = id + 1, Limit = 1 }, ct) is not { Items: [var m] } || m.Id != id) return Results.NotFound();
            try
            {
                var list = await store.ListAsync(m.ChannelId, id, ct);
                if (await store.ReadAsync(m.ChannelId, id, attachmentId, ct) is not { } attachment) return Results.NotFound();
                var position = list.Select((a, i) => (a, i)).FirstOrDefault(x => x.a.Id == attachmentId).i + 1;
                return Results.File(Pipeline.Attachments.Decode(attachment), attachment.MimeType, Pipeline.Attachments.FileName(id, position, attachment.MimeType));
            }
            catch (ContentDecryptionException ex)
            {
                return Results.Problem(ex.Message, statusCode: 500);
            }
        });

        api.MapGet("/events", async (ChannelEngine engine, string? channel, int? limit, CancellationToken ct) =>
            Results.Ok(await engine.Store.EventsAsync(string.IsNullOrEmpty(channel) ? null : channel, limit ?? 200, ct)));
    }

    public static void MapLibrary(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/templates", (ChannelEngine engine, ConfigurationState state) =>
            Results.Ok(engine.Templates.Sources.Select(kv => new { name = kv.Key, code = kv.Value, error = state.TemplateErrors.GetValueOrDefault(kv.Key) })));

        api.MapPut("/templates/{name}", async (string name, TextBody body, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            if (Scripting.ScriptHost.Validate(body.Text) is { } error && !error.Contains("Illegal return", StringComparison.Ordinal))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [error] });
            repo.SaveTemplate(name, body.Text);
            await host.SyncAsync(ct);
            return Results.Ok();
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/lookups", (ChannelEngine engine) =>
            Results.Ok(engine.Lookups.Names.Order().Select(n => new { name = n, rows = engine.Lookups.Get(n) })));

        api.MapPut("/lookups/{name}", async (string name, TextBody body, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            repo.SaveLookup(name, body.Text);
            await host.SyncAsync(ct);
            return Results.Ok();
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/global-map", (ChannelEngine engine) =>
            Results.Ok(engine.GlobalMap.OrderBy(kv => kv.Key).ToDictionary(kv => kv.Key, kv => Convert.ToString(kv.Value, CultureInfo.InvariantCulture))));

        // what the file holds, not what the engine runs: an entry saved with a mistake is shown so it can be fixed
        api.MapGet("/configuration", (ChannelRepository repo, ConfigurationState state, ClaimsPrincipal user) =>
        {
            IReadOnlyList<ConfigurationEntry> entries;
            try
            {
                entries = repo.LoadConfiguration();
            }
            catch (JsonException ex)
            {
                return Results.Ok(new { entries = Array.Empty<ConfigurationEntry>(), error = ex.Message });
            }
            return Results.Ok(new { entries = user.MaySeeSecrets() ? entries : ConfigurationMap.Redact(entries), error = state.ConfigurationError });
        });

        api.MapPut("/configuration", async (ConfigurationBody body, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            var incoming = (body.Entries ?? []).Select(e => e with { Key = e.Key.Trim(), Description = string.IsNullOrWhiteSpace(e.Description) ? null : e.Description }).ToList();
            if (ConfigurationMap.Validate(incoming) is { Count: > 0 } problems)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["entries"] = [.. problems] });
            IReadOnlyList<ConfigurationEntry> current;
            try
            {
                current = repo.LoadConfiguration();
            }
            catch (JsonException)
            {
                current = []; // the file is being replaced; nothing in it can be kept
            }
            repo.SaveConfiguration(ConfigurationMap.Merge(incoming, current));
            await host.SyncAsync(ct);
            return Results.Ok();
        }).RequireAuthorization(Roles.CanAdminister);

        api.MapGet("/global-scripts", (ChannelRepository repo, ConfigurationState state) =>
        {
            var sources = repo.LoadGlobalScripts();
            return Results.Ok(GlobalScriptSet.Names.Select(n => new { name = n, code = sources.GetValueOrDefault(n) ?? "", error = state.GlobalScriptErrors.GetValueOrDefault(n) }));
        });

        api.MapPut("/global-scripts/{name}", async (string name, TextBody body, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            if (!GlobalScriptSet.Names.Contains(name)) return Results.NotFound();
            if (!string.IsNullOrWhiteSpace(body.Text) && Scripting.ScriptHost.Validate(body.Text) is { } error)
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["code"] = [error] });
            repo.SaveGlobalScript(name, body.Text);
            await host.SyncAsync(ct);
            return Results.Ok();
        }).RequireAuthorization(Roles.CanAdminister);
    }

    private static async Task<(ChannelDefinition? Channel, string? Error)> ReadChannelAsync(HttpRequest request, CancellationToken ct)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var text = await reader.ReadToEndAsync(ct);
        try
        {
            return (ChannelJson.Deserialize(text), null);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            return (null, ex.Message);
        }
    }
}
