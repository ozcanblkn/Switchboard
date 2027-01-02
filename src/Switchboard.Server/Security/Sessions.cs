using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;

namespace Switchboard.Server.Security;

/// <summary>
/// The console's sign-in cookie. It carries the user name, the role, where the sign-in came from and, for local
/// users, the account's security stamp. Every request checks the cookie against the user directory, so disabling,
/// deleting or resetting the password of a user ends their sessions at once, and a role change applies on the
/// next request instead of when the cookie expires.
/// </summary>
public static class Sessions
{
    public const string SourceClaim = "switchboard:source";
    public const string StampClaim = "switchboard:stamp";
    public const string SignedInClaim = "switchboard:signed-in";
    public const string Local = "local";
    public const string Oidc = "oidc";
    public const string Ldap = "ldap";

    public static ClaimsPrincipal Create(string username, string role, string source, string? stamp = null, DateTimeOffset? signedIn = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, username), new(ClaimTypes.Role, role), new(SourceClaim, source) };
        if (stamp is not null) claims.Add(new Claim(StampClaim, stamp));
        if (signedIn is { } at) claims.Add(new Claim(SignedInClaim, at.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme));
    }

    public static Task SignInAsync(HttpContext http, UserAccount user) =>
        http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, Create(user.Username, user.Role, Local, user.Stamp));

    public static string? SourceOf(ClaimsPrincipal user) => user.FindFirstValue(SourceClaim);

    /// <summary>Cookie <c>OnValidatePrincipal</c>: runs on every request that carries the cookie.</summary>
    public static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var principal = context.Principal;
        var name = principal?.Identity?.Name;
        if (principal is null || name is null)
        {
            await RejectAsync(context);
            return;
        }

        // Single sign-on and LDAP users are not in the user list: the identity provider or the directory decides their
        // role at sign-in. The cookie's expiry slides while it is used, so without a fixed limit a busy user would keep
        // a role that was taken away long ago. Their session ends one cookie lifetime after sign-in, and the next
        // sign-in asks again.
        if (SourceOf(principal) is Oidc or Ldap)
        {
            var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<SwitchboardOptions>>().Value;
            var now = (context.Options.TimeProvider ?? TimeProvider.System).GetUtcNow();
            var signedIn = long.TryParse(principal.FindFirstValue(SignedInClaim), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                ? DateTimeOffset.FromUnixTimeSeconds(seconds)
                : (DateTimeOffset?)null;
            var enabled = SourceOf(principal) == Oidc ? options.Oidc.Enabled : options.Ldap.Enabled;
            if (!enabled || signedIn is null || now - signedIn.Value > context.Options.ExpireTimeSpan) await RejectAsync(context);
            return;
        }

        var account = context.HttpContext.RequestServices.GetRequiredService<UserDirectory>().Find(name);
        if (account is null || account.Disabled || account.Stamp != principal.FindFirstValue(StampClaim))
        {
            await RejectAsync(context);
            return;
        }
        if (account.Role != principal.FindFirstValue(ClaimTypes.Role))
        {
            context.ReplacePrincipal(Create(account.Username, account.Role, Local, account.Stamp));
            context.ShouldRenew = true;
        }
    }

    private static async Task RejectAsync(CookieValidatePrincipalContext context)
    {
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}
