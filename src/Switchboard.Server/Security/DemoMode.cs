using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Switchboard.Channels;

namespace Switchboard.Server.Security;

/// <summary><c>Switchboard:Demo</c>: a public, read-only instance anyone can open without an account.</summary>
public sealed class DemoOptions
{
    public bool Enabled { get; set; }

    /// <summary>Shown at the top of every console page for visitors.</summary>
    public string Banner { get; set; } = "Public demo with synthetic data. Changes are disabled.";

    /// <summary>Messages and events older than this are deleted, whatever each channel's own retention says.</summary>
    public int ResetHours { get; set; } = 24;

    /// <summary>API requests per minute for one visitor address. The console polls every few seconds, so one open
    /// tab uses about 60; the default leaves room for several tabs behind the same office router.</summary>
    public int ReadsPerMinute { get; set; } = 300;

    /// <summary>Message downloads per minute for one visitor address.</summary>
    public int ExportsPerMinute { get; set; } = 6;

    /// <summary>Largest page of search results a visitor can ask for.</summary>
    public int MaxPageSize { get; set; } = 100;

    /// <summary>Most messages one download returns to a visitor.</summary>
    public int MaxExportMessages { get; set; } = 500;
}

/// <summary>
/// Demo mode in one place: the visitor identity, the limits applied to it and the routes it closes. Everything here
/// is a no-op unless <see cref="DemoOptions.Enabled"/> is set, and none of it applies to people who signed in.
/// </summary>
public sealed class DemoMode(IOptions<SwitchboardOptions> options)
{
    public const string VisitorName = "demo";

    public DemoOptions Options => options.Value.Demo;

    public bool Enabled => Options.Enabled;

    /// <summary>The anonymous demo principal, as opposed to an account that signed in on a demo instance.</summary>
    public static bool IsVisitor(ClaimsPrincipal user) => user.Identity?.AuthenticationType == DemoAuthenticationHandler.SchemeName;

    public int PageSize(ClaimsPrincipal user, int normal) => IsVisitor(user) ? Math.Min(normal, Math.Max(1, Options.MaxPageSize)) : normal;

    public int ExportSize(ClaimsPrincipal user, int normal) => IsVisitor(user) ? Math.Min(normal, Math.Max(1, Options.MaxExportMessages)) : normal;

    /// <summary>
    /// One token bucket per visitor address for reads and a smaller fixed window for downloads, which walk the store
    /// and stream every matching message. Signed-in users, sign-in itself, health probes and static files are not limited.
    /// </summary>
    public static PartitionedRateLimiter<HttpContext> CreateLimiter(DemoOptions demo) =>
        PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        {
            // sign-in has its own, stricter limit and must stay open to an administrator sharing an address with visitors
            if (!demo.Enabled || !IsVisitor(ctx.User) || ctx.Request.Path.StartsWithSegments("/health") || ctx.Request.Path.StartsWithSegments("/api/auth/login"))
                return RateLimitPartition.GetNoLimiter(string.Empty);
            var client = ClientKey(ctx.Connection.RemoteIpAddress);
            if (ctx.Request.Path.StartsWithSegments("/api/messages/export"))
                return RateLimitPartition.GetFixedWindowLimiter("export:" + client, _ => new FixedWindowRateLimiterOptions
                {
                    PermitLimit = Math.Max(1, demo.ExportsPerMinute),
                    Window = TimeSpan.FromMinutes(1),
                });
            var perMinute = Math.Max(1, demo.ReadsPerMinute);
            return RateLimitPartition.GetTokenBucketLimiter("read:" + client, _ => new TokenBucketRateLimiterOptions
            {
                // a full minute's allowance as the burst, so opening a page that fires several requests never trips it
                TokenLimit = perMinute,
                TokensPerPeriod = Math.Max(1, perMinute / 12),
                ReplenishmentPeriod = TimeSpan.FromSeconds(5),
            });
        });

    public static ValueTask OnRejected(OnRejectedContext context, CancellationToken ct)
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(retryAfter.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        return ValueTask.CompletedTask;
    }

    /// <summary>IPv6 clients usually own a whole /64, so limiting single addresses would let one visitor rotate
    /// through billions of them.</summary>
    public static string ClientKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }
}

/// <summary>
/// Signs every request in as the read-only demo visitor, unless it carries a valid session cookie: administrators
/// still sign in with the normal form and keep their own identity and role.
/// </summary>
public sealed class DemoAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Demo";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var session = await Context.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (session.Succeeded) return session;
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, DemoMode.VisitorName), new Claim(ClaimTypes.Role, Roles.Viewer)], SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }
}

/// <summary>Who may see credentials in channel definitions and alert rules: only those who can change them.</summary>
public static class SecretVisibility
{
    public static bool MaySeeSecrets(this ClaimsPrincipal user) => user.IsInRole(Roles.Admin);

    public static JsonNode? RedactFor(this JsonNode? node, ClaimsPrincipal user) => user.MaySeeSecrets() ? node : SecretRedactor.Redact(node);

    public static string RedactJsonFor(this string json, ClaimsPrincipal user) => user.MaySeeSecrets() ? json : SecretRedactor.RedactJson(json);
}

public static class DemoModeExtensions
{
    /// <summary>
    /// Closes the inbound HTTP sources (<c>/in/...</c>) on a demo instance: they are anonymous by design, so they
    /// would be the one way for a visitor to write to the store.
    /// </summary>
    public static IApplicationBuilder UseDemoMode(this WebApplication app)
    {
        var demo = app.Services.GetRequiredService<DemoMode>();
        if (!demo.Enabled) return app;
        app.Logger.LogWarning("Demo mode is on: visitors are signed in as a read-only viewer and data older than {Hours} h is deleted.", demo.Options.ResetHours);
        return app.Use(async (ctx, next) =>
        {
            if (ctx.Request.Path.StartsWithSegments("/in"))
            {
                await Results.Problem("Inbound HTTP sources are closed on the public demo.", statusCode: StatusCodes.Status403Forbidden).ExecuteAsync(ctx);
                return;
            }
            await next();
        });
    }
}
