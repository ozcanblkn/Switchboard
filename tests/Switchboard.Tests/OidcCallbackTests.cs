using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Switchboard.Server.Audit;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

/// <summary>
/// The whole single sign-on round trip without a network: the challenge, the provider's callback, redeeming the code
/// at a fake token endpoint, validating the signed ID token and mapping its claims to a Switchboard session.
/// </summary>
public sealed class OidcCallbackTests
{
    private const string Issuer = "https://id.north.example/realms/hospital";
    private const string ClientId = "switchboard";

    /// <summary>Plays the identity provider's token endpoint: answers a code redemption with an ID token it signs.</summary>
    private sealed class FakeProvider : HttpMessageHandler
    {
        private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "north-1" };

        public SecurityKey SigningKey => _key;
        public string? Nonce { get; set; }
        public Dictionary<string, object> Claims { get; } = [];
        public Dictionary<string, string>? Redeemed { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Redeemed = (await request.Content!.ReadAsStringAsync(ct)).Split('&')
                .Select(p => p.Split('=', 2)).ToDictionary(p => Uri.UnescapeDataString(p[0]), p => Uri.UnescapeDataString(p[1].Replace('+', ' ')));
            var now = DateTime.UtcNow;
            var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = ClientId,
                IssuedAt = now,
                NotBefore = now,
                Expires = now.AddMinutes(5),
                Claims = new Dictionary<string, object>(Claims) { ["sub"] = "5f0c1d2e", ["nonce"] = Nonce! },
                SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new Dictionary<string, object> { ["id_token"] = token, ["access_token"] = "opaque", ["token_type"] = "Bearer", ["expires_in"] = 300 }),
            };
        }
    }

    private static SwitchboardApp App(FakeProvider provider)
    {
        var configuration = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = Issuer + "/protocol/openid-connect/auth",
            TokenEndpoint = Issuer + "/protocol/openid-connect/token",
        };
        configuration.SigningKeys.Add(provider.SigningKey);
        var app = new SwitchboardApp
        {
            TestServices = s => s.PostConfigure<OpenIdConnectOptions>(OidcIdentity.Scheme, o =>
            {
                o.Configuration = configuration;
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                o.Backchannel = new HttpClient(provider);
            }),
        };
        app.Settings["Switchboard:Oidc:Enabled"] = "true";
        app.Settings["Switchboard:Oidc:DisplayName"] = "NORTH ID";
        app.Settings["Switchboard:Oidc:Authority"] = Issuer;
        app.Settings["Switchboard:Oidc:ClientId"] = ClientId;
        app.Settings["Switchboard:Oidc:ClientSecret"] = "not-a-real-secret";
        app.Settings["Switchboard:Oidc:RoleMappings:switchboard-operator"] = "operator";
        return app;
    }

    /// <summary>Starts sign-in, lets the "provider" answer with a code, and returns the response to the callback.</summary>
    private static async Task<HttpResponseMessage> SignInAsync(HttpClient browser, FakeProvider provider)
    {
        var challenge = await browser.GetAsync(OidcIdentity.ChallengePath);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        var query = System.Web.HttpUtility.ParseQueryString(challenge.Headers.Location!.Query);
        provider.Nonce = query["nonce"];
        return await browser.PostAsync("/signin-oidc", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["code"] = "one-time-code",
            ["state"] = query["state"]!,
        }));
    }

    private static HttpClient Browser(SwitchboardApp app) =>
        // https: the correlation and nonce cookies are Secure, as they are in a real browser
        app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true, BaseAddress = new Uri("https://localhost") });

    [Fact]
    public async Task A_provider_user_with_a_mapped_role_gets_a_session_with_that_role()
    {
        var provider = new FakeProvider();
        provider.Claims["preferred_username"] = "ayse.demir";
        provider.Claims["roles"] = new[] { "offline_access", "switchboard-operator" };
        using var app = App(provider);
        var browser = Browser(app);

        var callback = await SignInAsync(browser, provider);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.OriginalString);
        // the code was redeemed with the PKCE verifier and the client credentials
        Assert.Equal("one-time-code", provider.Redeemed!["code"]);
        Assert.False(string.IsNullOrEmpty(provider.Redeemed["code_verifier"]));

        var me = await browser.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal("ayse.demir", me.GetProperty("username").GetString());
        Assert.Equal("operator", me.GetProperty("role").GetString());
        Assert.Equal("oidc", me.GetProperty("source").GetString());
        Assert.False(me.GetProperty("canChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.GetAsync("/api/users")).StatusCode);

        var admin = await app.LoginAsync();
        var entries = (await admin.GetFromJsonAsync<JsonElement>($"/api/audit?action={AuditActions.SignIn}&user=ayse.demir")).GetProperty("items");
        var entry = Assert.Single(entries.EnumerateArray());
        Assert.Equal("operator", entry.GetProperty("role").GetString());
        Assert.Equal("NORTH ID", entry.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_provider_user_without_a_mapped_role_is_sent_back_with_a_reason_and_recorded()
    {
        var provider = new FakeProvider();
        provider.Claims["preferred_username"] = "visitor.kaya";
        provider.Claims["roles"] = new[] { "offline_access" };
        using var app = App(provider);
        var browser = Browser(app);

        var callback = await SignInAsync(browser, provider);
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/#/?signin-error=no-role", callback.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/me")).StatusCode);

        var admin = await app.LoginAsync();
        var entries = (await admin.GetFromJsonAsync<JsonElement>($"/api/audit?action={AuditActions.SignInFailed}")).GetProperty("items");
        var entry = Assert.Single(entries.EnumerateArray());
        Assert.Equal("visitor.kaya", entry.GetProperty("user").GetString());
        Assert.Contains("no Switchboard role", entry.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task A_callback_that_was_not_started_here_is_refused()
    {
        var provider = new FakeProvider();
        provider.Claims["roles"] = new[] { "switchboard-operator" };
        using var app = App(provider);
        var browser = Browser(app);

        // no challenge first, so there is no correlation cookie for this state: a forged or replayed callback
        var forged = await browser.PostAsync("/signin-oidc", new FormUrlEncodedContent(new Dictionary<string, string> { ["code"] = "stolen", ["state"] = "made-up" }));
        Assert.Equal(HttpStatusCode.Redirect, forged.StatusCode);
        Assert.Equal("/#/?signin-error=failed", forged.Headers.Location!.OriginalString);
        Assert.Null(provider.Redeemed);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/auth/me")).StatusCode);
    }

    // ------------------------------------------------------------------ session lifetime

    /// <summary>Runs the cookie check the way the cookie handler does and tells whether the session survived it.</summary>
    private static async Task<bool> AcceptedAsync(ClaimsPrincipal principal, ManualTime time, bool oidcEnabled = true)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(new SwitchboardOptions { Oidc = new OidcOptions { Enabled = oidcEnabled } }));
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var options = new CookieAuthenticationOptions { ExpireTimeSpan = TimeSpan.FromHours(8), TimeProvider = time };
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, options, new AuthenticationTicket(principal, scheme.Name));
        await Sessions.ValidateAsync(context);
        return context.Principal is not null;
    }

    [Fact]
    public async Task A_single_sign_on_session_ends_one_cookie_lifetime_after_sign_in_however_busy_it_is()
    {
        var time = new ManualTime(new DateTimeOffset(2027, 1, 4, 7, 0, 0, TimeSpan.Zero));
        var principal = Sessions.Create("ayse.demir", Roles.Operator, Sessions.Oidc, signedIn: time.GetUtcNow());

        Assert.True(await AcceptedAsync(principal, time));
        time.Advance(TimeSpan.FromHours(7.9));
        Assert.True(await AcceptedAsync(principal, time));
        time.Advance(TimeSpan.FromHours(0.2));
        Assert.False(await AcceptedAsync(principal, time));

        // turning single sign-on off ends its sessions, and a session with no sign-in time is not trusted
        Assert.False(await AcceptedAsync(Sessions.Create("ayse.demir", Roles.Operator, Sessions.Oidc, signedIn: time.GetUtcNow()), time, oidcEnabled: false));
        Assert.False(await AcceptedAsync(Sessions.Create("ayse.demir", Roles.Operator, Sessions.Oidc), time));
    }
}
