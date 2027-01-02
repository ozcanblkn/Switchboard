using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Switchboard.Pipeline;
using Switchboard.Server.Audit;

namespace Switchboard.Server.Security;

/// <summary><c>Switchboard:Oidc</c>: sign-in through an OpenID Connect provider (authorization code flow with PKCE).</summary>
public sealed class OidcOptions
{
    public bool Enabled { get; set; }

    /// <summary>Shown on the sign-in button: "Sign in with {DisplayName}".</summary>
    public string DisplayName { get; set; } = "single sign-on";

    /// <summary>Issuer URL; its <c>/.well-known/openid-configuration</c> document is read at the first sign-in.</summary>
    public string? Authority { get; set; }

    public string? ClientId { get; set; }

    /// <summary>Plain text, <c>${env:NAME}</c>, or set through the environment as <c>Switchboard__Oidc__ClientSecret</c>.</summary>
    public string? ClientSecret { get; set; }

    /// <summary>Empty means openid, profile and email.</summary>
    public List<string> Scopes { get; set; } = [];

    /// <summary>The claim whose values are looked up in <see cref="RoleMappings"/>. A dotted path such as
    /// <c>realm_access.roles</c> reads into a JSON claim (Keycloak).</summary>
    public string RoleClaim { get; set; } = "roles";

    /// <summary>The claim used as the user name in the console and the audit trail.</summary>
    public string NameClaim { get; set; } = "preferred_username";

    /// <summary>Claim value (app role, group id, realm role) to Switchboard role. The highest matching role wins.</summary>
    public Dictionary<string, string> RoleMappings { get; set; } = [];

    /// <summary>Role for accounts with no mapped claim value. Empty or <c>none</c> refuses them.</summary>
    public string? DefaultRole { get; set; }

    public string CallbackPath { get; set; } = "/signin-oidc";

    /// <summary>Turn off only for a local test provider over plain HTTP.</summary>
    public bool RequireHttpsMetadata { get; set; } = true;
}

/// <summary>Turns the identity provider's claims into a Switchboard user name and role.</summary>
public static class OidcIdentity
{
    public const string Scheme = "oidc";
    public const string ChallengePath = "/api/auth/oidc/login";
    private const string NoRoleKey = "switchboard:oidc-no-role";
    private static readonly string[] DefaultScopes = ["openid", "profile", "email"];
    private static readonly string[] FallbackNameClaims = ["preferred_username", "email", "upn", "name", "sub"];

    /// <summary>Local sign-in can only be turned off while single sign-on or LDAP is on, so a configuration mistake cannot lock everyone out.</summary>
    public static bool LocalLoginAllowed(this SwitchboardOptions options) => options.LocalLogin || !(options.Oidc.Enabled || options.Ldap.Enabled);

    public static string? NameOf(IEnumerable<Claim> claims, OidcOptions options)
    {
        var list = claims as IReadOnlyCollection<Claim> ?? [.. claims];
        return new[] { options.NameClaim }.Concat(FallbackNameClaims)
            .Select(type => list.FirstOrDefault(c => c.Type == type && !string.IsNullOrWhiteSpace(c.Value))?.Value)
            .FirstOrDefault(v => v is not null);
    }

    /// <summary>The highest role any of the user's claim values maps to, else the default role, else null (deny).</summary>
    public static string? MapRole(IEnumerable<Claim> claims, OidcOptions options)
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (value, role) in options.RoleMappings) mappings.TryAdd(value, role);

        string? best = null;
        foreach (var value in ClaimValues([.. claims], options.RoleClaim))
        {
            if (mappings.TryGetValue(value, out var role) && UserDirectory.IsRole(role) && Rank(role) > Rank(best)) best = role;
        }
        if (best is not null) return best;
        return UserDirectory.IsRole(options.DefaultRole) ? options.DefaultRole : null;
    }

    private static int Rank(string? role) => role switch
    {
        Roles.Admin => 3,
        Roles.Operator => 2,
        Roles.Viewer => 1,
        _ => 0,
    };

    /// <summary>Values of a claim, split when the provider sent a JSON array. A dotted name with no claim of
    /// that exact name reads into a JSON object claim: <c>realm_access.roles</c>.</summary>
    private static IEnumerable<string> ClaimValues(IReadOnlyList<Claim> claims, string type)
    {
        var direct = claims.Where(c => c.Type == type).ToList();
        if (direct.Count > 0) return direct.SelectMany(c => Flatten(c.Value));

        var path = type.Split('.');
        if (path.Length < 2) return [];
        return claims.Where(c => c.Type == path[0]).SelectMany(c =>
        {
            try
            {
                using var doc = JsonDocument.Parse(c.Value);
                var node = doc.RootElement;
                foreach (var key in path.Skip(1))
                {
                    if (node.ValueKind != JsonValueKind.Object || !node.TryGetProperty(key, out node)) return [];
                }
                return Strings(node);
            }
            catch (JsonException)
            {
                return [];
            }
        });
    }

    private static IEnumerable<string> Flatten(string value)
    {
        if (!value.StartsWith('[')) return [value];
        try
        {
            using var doc = JsonDocument.Parse(value);
            return Strings(doc.RootElement);
        }
        catch (JsonException)
        {
            return [value];
        }
    }

    private static List<string> Strings(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Array => [.. node.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)],
        JsonValueKind.String => [node.GetString()!],
        _ => [],
    };

    public static AuthenticationBuilder AddSwitchboardOidc(this AuthenticationBuilder builder, SwitchboardOptions settings)
    {
        var oidc = settings.Oidc;
        if (!oidc.Enabled) return builder;
        return builder.AddOpenIdConnect(Scheme, oidc.DisplayName, o =>
        {
            o.Authority = oidc.Authority;
            o.ClientId = oidc.ClientId;
            o.ClientSecret = string.IsNullOrEmpty(oidc.ClientSecret) ? null : Template.ResolveEnvironment(oidc.ClientSecret);
            o.ResponseType = OpenIdConnectResponseType.Code;
            o.UsePkce = true;
            o.CallbackPath = oidc.CallbackPath;
            o.RequireHttpsMetadata = oidc.RequireHttpsMetadata;
            o.SignInScheme = CookieAuthenticationDefaults.AuthenticationScheme;
            // keep the provider's claim names (roles, groups, preferred_username) so RoleClaim matches what its docs show
            o.MapInboundClaims = false;
            o.SaveTokens = false;
            o.Scope.Clear();
            foreach (var scope in oidc.Scopes.Count > 0 ? oidc.Scopes.Union(["openid"]) : DefaultScopes) o.Scope.Add(scope);

            o.Events.OnTokenValidated = async ctx =>
            {
                var claims = ctx.Principal?.Claims.ToList() ?? [];
                var name = NameOf(claims, oidc);
                var role = MapRole(claims, oidc);
                if (name is null || role is null)
                {
                    ctx.HttpContext.Items[NoRoleKey] = true;
                    await ctx.HttpContext.AuditAsync(AuditActions.SignInFailed, detail: $"{oidc.DisplayName}: no Switchboard role for this account", user: name);
                    ctx.Fail("The account has no Switchboard role.");
                    return;
                }
                ctx.Principal = Sessions.Create(name, role, Sessions.Oidc, signedIn: (ctx.Options.TimeProvider ?? TimeProvider.System).GetUtcNow());
                await ctx.HttpContext.AuditAsync(AuditActions.SignIn, detail: oidc.DisplayName, user: name, role: role);
            };

            // back to the console with a reason code instead of the default exception page
            o.Events.OnRemoteFailure = async ctx =>
            {
                var noRole = ctx.HttpContext.Items.ContainsKey(NoRoleKey);
                if (!noRole) await ctx.HttpContext.AuditAsync(AuditActions.SignInFailed, detail: $"{oidc.DisplayName}: {ctx.Failure?.Message}");
                ctx.Response.Redirect("/#/?signin-error=" + (noRole ? "no-role" : "failed"));
                ctx.HandleResponse();
            };
        });
    }
}
