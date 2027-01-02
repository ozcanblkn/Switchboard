using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Switchboard.Alerts;
using Switchboard.Channels;
using Switchboard.Connectors;
using Switchboard.Pipeline;
using Switchboard.Scripting;
using Switchboard.Server.Api;
using Switchboard.Server.Audit;
using Switchboard.Server.Hosting;
using Switchboard.Server.Migration;
using Switchboard.Server.Security;
using Switchboard.Storage;
using Switchboard.Storage.Sqlite;

if (args is ["hash-password", var plain])
{
    Console.WriteLine(Passwords.Hash(plain));
    return;
}

if (args is ["import-mirth", .. var importArgs])
{
    Environment.ExitCode = MirthImportCommand.Run(importArgs, Console.Out, Console.Error);
    return;
}

// legacy code pages (windows-1254, iso-8859-9 ...) are common on hospital interfaces
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "Switchboard").UseSystemd();

var section = builder.Configuration.GetSection(SwitchboardOptions.Section);
builder.Services.Configure<SwitchboardOptions>(section);
var settings = section.Get<SwitchboardOptions>() ?? new SwitchboardOptions();

if (args is ["reencrypt", ..])
{
    Environment.ExitCode = await DataProtectionSetup.ReencryptAsync(settings);
    return;
}
var cipher = builder.AddDataProtection(settings);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
    o.SerializerOptions.DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton<IMessageStore>(_ => new SqliteMessageStore(Path.Combine(settings.DataDirectory, "messages.db"), cipher));
builder.Services.AddSingleton<DedicatedHttpListeners>();
builder.Services.AddSingleton(sp => new HttpSourceRegistry { Listeners = sp.GetRequiredService<DedicatedHttpListeners>() });
builder.Services.AddHttpClient("destinations").ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
builder.Services.AddSingleton(sp => new ChannelEngine(
    sp.GetRequiredService<IMessageStore>(),
    sp.GetRequiredService<HttpSourceRegistry>(),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("destinations"),
    new ScriptLimits { Timeout = TimeSpan.FromSeconds(settings.ScriptTimeoutSeconds), MemoryBytes = settings.ScriptMemoryMegabytes * 1024L * 1024L },
    sp.GetRequiredService<ILoggerFactory>(),
    attachments: new AttachmentStore(Path.Combine(settings.DataDirectory, "attachments"), cipher)));
builder.Services.AddSingleton(_ => new ChannelRepository(settings.ConfigDirectory) { ReservedPorts = ServerPorts.From(builder.Configuration) });
builder.Services.AddSingleton<ConfigurationState>();
builder.Services.AddHttpClient("alerts");
builder.Services.AddSingleton(sp => new AlertMonitor(
    sp.GetRequiredService<ChannelEngine>(),
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("alerts"),
    sp.GetRequiredService<ILogger<AlertMonitor>>()) { Mail = settings.Smtp });
builder.Services.AddSingleton<UserDirectory>();
builder.Services.AddSingleton<ILdapConnectionFactory, LdapConnectionFactory>();
builder.Services.AddSingleton<LdapAuthenticator>();
builder.Services.AddSingleton(sp => new AuditLog(Path.Combine(settings.DataDirectory, "audit.db"), sp.GetRequiredService<ILogger<AuditLog>>()));
builder.Services.AddHostedService<AuditPruner>();
builder.Services.AddSingleton<DemoMode>();
builder.Services.AddSingleton<EngineShutdown>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EngineShutdown>());
builder.Services.AddSingleton<EngineHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EngineHost>());
builder.Services.AddHostedService<Pruner>();
builder.Services.AddHostedService<AlertService>();

builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = "smart";
        o.DefaultChallengeScheme = "smart";
    })
    .AddPolicyScheme("smart", "Cookie or API key", o =>
        o.ForwardDefaultSelector = ctx => ctx.Request.Headers.ContainsKey(ApiKeyHandler.Header) ? ApiKeyHandler.SchemeName
            : settings.Demo.Enabled ? DemoAuthenticationHandler.SchemeName
            : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "switchboard";
        o.Cookie.HttpOnly = true;
        o.Cookie.SameSite = SameSiteMode.Strict;
        o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        o.ExpireTimeSpan = TimeSpan.FromHours(8);
        o.SlidingExpiration = true;
        // an API answers 401/403, it does not redirect to a login page
        o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
        o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
        o.Events.OnValidatePrincipal = Sessions.ValidateAsync;
    })
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, ApiKeyHandler>(ApiKeyHandler.SchemeName, null)
    .AddSwitchboardOidc(settings)
    .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, DemoAuthenticationHandler>(DemoAuthenticationHandler.SchemeName, null);

builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build())
    .AddPolicy(Roles.CanOperate, p => p.RequireRole(Roles.Admin, Roles.Operator))
    .AddPolicy(Roles.CanAdminister, p => p.RequireRole(Roles.Admin));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.GlobalLimiter = DemoMode.CreateLimiter(settings.Demo);
    o.OnRejected = DemoMode.OnRejected;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "?",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
});
builder.Services.AddHealthChecks().AddCheck<EngineHealthCheck>("engine", tags: ["ready"]);
builder.Services.AddSwitchboardTelemetry(settings.Telemetry);

var app = builder.Build();
_ = app.Services.GetRequiredService<UserDirectory>(); // create the first admin (and log its password) at startup, not on first login
if (settings.Ldap.Enabled && settings.Ldap.Problem() is { } ldapProblem)
    app.Logger.LogError("LDAP sign-in is enabled but cannot work: {Problem}", ldapProblem);

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data:; style-src 'self' 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
app.UseDemoMode();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseMiddleware<AuditMiddleware>();

app.MapAuth();
app.MapChannels();
app.MapMessages();
app.MapLibrary();
app.MapInboundSources();
app.MapMetrics();
app.MapAlerts();
app.MapOperations();
app.MapImport();
app.MapTelemetry();
app.MapUsers();
app.MapAudit();
app.MapDataProtection();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }).AllowAnonymous();
app.MapFallbackToFile("index.html").AllowAnonymous();

app.Run();

public partial class Program;
