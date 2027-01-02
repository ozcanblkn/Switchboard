using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Switchboard.Server.Audit;
using Switchboard.Server.Security;

namespace Switchboard.Server.Api;

public sealed record CreateUserRequest(string Username, string Password, string Role);
public sealed record RoleRequest(string Role);
public sealed record PasswordRequest(string Password);
public sealed record ChangePasswordRequest(string CurrentPassword, string NewPassword);

public static class UserEndpoints
{
    public static void MapUsers(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/auth");

        // What the sign-in page offers. Public: the page needs it before anyone has signed in.
        auth.MapGet("/providers", (IOptions<SwitchboardOptions> options, UserDirectory users) => Results.Ok(new
        {
            localLogin = options.Value.LocalLoginAllowed(),
            // only that a generated password is waiting, never the password: the page points at the file and the log
            firstSignIn = users.InitialPasswordPending,
            oidc = options.Value.Oidc.Enabled ? new { displayName = options.Value.Oidc.DisplayName, url = OidcIdentity.ChallengePath } : null,
            ldap = options.Value.Ldap.Enabled ? new { displayName = options.Value.Ldap.DisplayName } : null,
        })).AllowAnonymous();

        auth.MapGet("/oidc/login", async (HttpContext http, IOptions<SwitchboardOptions> options, ILoggerFactory logs) =>
        {
            if (!options.Value.Oidc.Enabled) return Results.NotFound();
            try
            {
                await http.ChallengeAsync(OidcIdentity.Scheme, new AuthenticationProperties { RedirectUri = "/" });
                return Results.Empty;
            }
            catch (InvalidOperationException ex)
            {
                // the provider's discovery document could not be read: show the sign-in page with a reason, not an error page
                logs.CreateLogger(typeof(OidcIdentity)).LogWarning(ex, "Could not start single sign-on with {Authority}", options.Value.Oidc.Authority);
                await http.AuditAsync(AuditActions.SignInFailed, detail: $"{options.Value.Oidc.DisplayName}: the identity provider is unreachable");
                return Results.Redirect("/#/?signin-error=unavailable");
            }
        }).AllowAnonymous().RequireRateLimiting("login"); // anonymous, and it writes to the audit trail when the provider is down

        auth.MapPost("/password", (ChangePasswordRequest req, UserDirectory users, ClaimsPrincipal user, HttpContext http) =>
        {
            if (DemoMode.IsVisitor(user))
                return Task.FromResult(Results.Problem("Changes are disabled on the public demo.", statusCode: 403));
            if (Sessions.SourceOf(user) != Sessions.Local)
                return Task.FromResult(Results.Problem("Only users stored by Switchboard can change their password here.", statusCode: 409));
            var name = user.Identity!.Name!;
            return ChangeAsync(http, AuditActions.PasswordChange, name, null,
                () => users.ChangeOwnPassword(name, req.CurrentPassword, req.NewPassword),
                // the new stamp ended every session of this user; this one carries on with a fresh cookie
                account => Sessions.SignInAsync(http, account));
        }).RequireRateLimiting("login"); // it checks a password, so it must not be a way around the sign-in limit

        var api = app.MapGroup("/api/users").RequireAuthorization(Roles.CanAdminister);

        api.MapGet("", (UserDirectory users) => Results.Ok(users.List()));

        api.MapPost("", (CreateUserRequest req, UserDirectory users, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserCreate, req.Username, $"role {req.Role}", () => users.Create(req.Username, req.Password, req.Role)));

        api.MapPut("/{name}/role", (string name, RoleRequest req, UserDirectory users, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserRole, name, $"{users.Find(name)?.Role} to {req.Role}", () => users.SetRole(name, req.Role)));

        api.MapPost("/{name}/password", (string name, PasswordRequest req, UserDirectory users, ClaimsPrincipal user, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserPasswordReset, name, null, () => users.ResetPassword(name, req.Password),
                // an admin who resets their own password keeps this session, as under Your account; other sessions end
                account => IsSelf(user, account) ? Sessions.SignInAsync(http, account) : Task.CompletedTask));

        api.MapPost("/{name}/disable", (string name, UserDirectory users, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserDisable, name, null, () => users.SetDisabled(name, true)));

        api.MapPost("/{name}/enable", (string name, UserDirectory users, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserEnable, name, null, () => users.SetDisabled(name, false)));

        api.MapDelete("/{name}", (string name, UserDirectory users, HttpContext http) =>
            ChangeAsync(http, AuditActions.UserDelete, name, null, () =>
            {
                users.Delete(name);
                return null;
            }));
    }

    private static bool IsSelf(ClaimsPrincipal user, UserAccount account) =>
        Sessions.SourceOf(user) == Sessions.Local && string.Equals(user.Identity?.Name, account.Username, StringComparison.OrdinalIgnoreCase);

    /// <summary>Runs a user change, records it in the audit trail when it succeeds, and turns a broken rule into a problem response.</summary>
    private static async Task<IResult> ChangeAsync(HttpContext http, string action, string target, string? detail,
        Func<UserAccount?> change, Func<UserAccount, Task>? after = null)
    {
        UserAccount? account;
        try
        {
            account = change();
        }
        catch (UserDirectoryException ex)
        {
            return Results.Problem(ex.Message, statusCode: ex.Status);
        }
        if (account is not null && after is not null) await after(account);
        await http.AuditAsync(action, account?.Username ?? target, detail);
        return account is null ? Results.NoContent() : Results.Ok(account);
    }
}
