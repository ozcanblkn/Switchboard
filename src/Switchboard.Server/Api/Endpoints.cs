using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Server.Audit;
using Switchboard.Server.Hosting;
using Switchboard.Server.Security;
using Switchboard.Storage;

namespace Switchboard.Server.Api;

public sealed record LoginRequest(string Username, string Password);
public sealed record SendRequest(string Message);
public sealed record TestRequest(JsonElement Channel, string Message);
public sealed record TextBody(string Text);

public static class Endpoints
{
    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapPost("/login", async (LoginRequest req, UserDirectory users, IOptions<SwitchboardOptions> options, HttpContext http) =>
        {
            if (!options.Value.LocalLoginAllowed()) return Results.Problem($"Sign in with {options.Value.Oidc.DisplayName}.", statusCode: 403);
            if (users.Authenticate(req.Username, req.Password) is not { } user)
            {
                await http.AuditAsync(AuditActions.SignInFailed, detail: "wrong username or password, or the account is disabled", user: req.Username);
                return Results.Problem("Wrong username or password.", statusCode: 401);
            }
            await Sessions.SignInAsync(http, user);
            await http.AuditAsync(AuditActions.SignIn, detail: "password", user: user.Username, role: user.Role);
            return Results.Ok(new { user.Username, user.Role });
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
                },
                problems = config.ChannelErrors.Select(e => new { e.File, e.Error })
                    .Concat(config.TemplateErrors.Select(e => new { File = $"templates/{e.Key}.js", Error = e.Value }))
                    .Concat(config.AlertsError is { } alertsError ? [new { File = "alerts.json", Error = alertsError }] : []),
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

        api.MapPut("/channels/{id}", async (string id, HttpRequest request, ChannelRepository repo, EngineHost host, CancellationToken ct) =>
        {
            var (channel, error) = await ReadChannelAsync(request, ct);
            if (channel is null) return Results.ValidationProblem(new Dictionary<string, string[]> { ["channel"] = [error!] });
            if (channel.Id != id) return Results.ValidationProblem(new Dictionary<string, string[]> { ["id"] = ["The id in the body must match the URL. Create a new channel to change an id."] });
            var problems = ChannelValidator.Validate(channel, repo.LoadChannels().Channels);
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
            var problems = ChannelValidator.Validate(channel, repo.LoadChannels().Channels);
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

        api.MapPost("/messages/{id:long}/reprocess", async (long id, ChannelEngine engine, MaskingPolicy masking, ClaimsPrincipal user, CancellationToken ct) =>
        {
            try
            {
                var result = await engine.ReprocessAsync(id, ct);
                if (result is null) return Results.Problem("The message has no stored content to reprocess.", statusCode: 409);
                await engine.Store.AddEventAsync("info", null, $"{user.Identity?.Name} reprocessed message {id} as {result.MessageId}", ct);
                return Results.Ok(masking.AppliesTo(user) ? masking.Result(result) : result);
            }
            catch (ChannelUnavailableException ex)
            {
                return Results.Problem(ex.Message, statusCode: 409);
            }
        }).RequireAuthorization(Roles.CanOperate);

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
    }

    /// <summary>Inbound HTTP sources: <c>/in/{path}</c>. Outside the admin authentication; each source may require its own key.</summary>
    public static void MapHttpSources(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/in/{**path}", ["POST", "PUT"], async (string path, HttpRequest request, HttpSourceRegistry registry, CancellationToken ct) =>
        {
            if (!registry.TryGet(path, out var handler, out var settings)) return Results.NotFound();
            if (settings.ApiKey is { Length: > 0 } configured)
            {
                var expected = Encoding.UTF8.GetBytes(Template.ResolveEnvironment(configured));
                var given = Encoding.UTF8.GetBytes(request.Headers[ApiKeyHandler.Header].ToString());
                if (!CryptographicOperations.FixedTimeEquals(expected, given)) return Results.Unauthorized();
            }
            using var reader = new StreamReader(request.Body, Encoding.UTF8);
            var body = await reader.ReadToEndAsync(ct);
            var sourceMap = new Dictionary<string, object?>
            {
                ["connector"] = "http",
                ["remoteAddress"] = request.HttpContext.Connection.RemoteIpAddress?.ToString(),
                ["method"] = request.Method,
                ["path"] = path,
                ["contentType"] = request.ContentType,
                ["query"] = request.QueryString.Value,
            };
            try
            {
                var response = await handler(new InboundMessage(body, sourceMap) { Parent = CallerTrace(request) }, ct);
                return response is null ? Results.Accepted() : Results.Text(response, settings.ResponseContentType);
            }
            catch (ChannelUnavailableException ex)
            {
                return Results.Problem(ex.Message, statusCode: 503);
            }
        }).AllowAnonymous().DisableAntiforgery();
    }

    /// <summary>The sender's W3C trace context. When ASP.NET Core created a request span it already continues the
    /// caller's trace and the message span becomes its child; otherwise the header is the only link.</summary>
    private static System.Diagnostics.ActivityContext? CallerTrace(HttpRequest request) =>
        System.Diagnostics.Activity.Current is null
        && System.Diagnostics.ActivityContext.TryParse(request.Headers.TraceParent, request.Headers.TraceState, isRemote: true, out var parent)
            ? parent
            : null;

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
