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
    public const string Local = "local";
    public const string Oidc = "oidc";

    public static ClaimsPrincipal Create(string username, string role, string source, string? stamp = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, username), new(ClaimTypes.Role, role), new(SourceClaim, source) };
        if (stamp is not null) claims.Add(new Claim(StampClaim, stamp));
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

        // single sign-on users are not in the directory; the identity provider decides who they are at sign-in
        if (SourceOf(principal) == Oidc)
        {
            var options = context.HttpContext.RequestServices.GetRequiredService<IOptions<SwitchboardOptions>>().Value;
            if (!options.Oidc.Enabled) await RejectAsync(context);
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
