using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

public sealed class IdentityTests
{
    private const string NursePassword = "night shift on ward 4";

    // authorised operators get 404 from this route (no such channel); viewers are stopped at 403 before it runs
    private const string OperatorProbe = "/api/channels/no-such-channel/destinations/none/retry";

    private static async Task<HttpResponseMessage> LoginResponseAsync(SwitchboardApp app, string user, string password, HttpClient? client = null)
    {
        client ??= app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        return await client.PostAsJsonAsync("/api/auth/login", new { username = user, password });
    }

    private static async Task<JsonElement> UsersAsync(HttpClient admin) => await admin.GetFromJsonAsync<JsonElement>("/api/users");

    private static JsonElement? User(JsonElement users, string name) =>
        users.EnumerateArray().Where(u => u.GetProperty("username").GetString() == name).Select(u => (JsonElement?)u).FirstOrDefault();

    [Fact]
    public async Task Admins_manage_users_and_every_change_reaches_live_sessions()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();

        var created = await admin.PostAsJsonAsync("/api/users", new { username = "nurse.ayse", password = NursePassword, role = "operator" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var user = User(await UsersAsync(admin), "nurse.ayse")!.Value;
        Assert.Equal("operator", user.GetProperty("role").GetString());
        Assert.True(user.GetProperty("managed").GetBoolean());
        Assert.False(user.TryGetProperty("passwordHash", out _));
        Assert.False(User(await UsersAsync(admin), "viewer")!.Value.GetProperty("managed").GetBoolean());

        var stored = await File.ReadAllTextAsync(Path.Combine(app.DataDirectory, "users.json"));
        Assert.Contains("pbkdf2-sha256$", stored);
        Assert.DoesNotContain(NursePassword, stored);

        var nurse = await app.LoginAsync("nurse.ayse", NursePassword);
        Assert.Equal(HttpStatusCode.NotFound, (await nurse.PostAsync(OperatorProbe, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.GetAsync("/api/users")).StatusCode);

        // a role change applies on the next request, without signing in again
        Assert.Equal(HttpStatusCode.OK, (await admin.PutAsJsonAsync("/api/users/nurse.ayse/role", new { role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nurse.PostAsync(OperatorProbe, null)).StatusCode);
        Assert.Equal("viewer", (await nurse.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("role").GetString());

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/users/nurse.ayse/disable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nurse.GetAsync("/api/dashboard")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginResponseAsync(app, "nurse.ayse", NursePassword)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/users/nurse.ayse/enable", null)).StatusCode);
        nurse = await app.LoginAsync("nurse.ayse", NursePassword);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/users/nurse.ayse/password", new { password = "a brand new passphrase" })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nurse.GetAsync("/api/dashboard")).StatusCode);
        nurse = await app.LoginAsync("nurse.ayse", "a brand new passphrase");

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/api/users/nurse.ayse")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await nurse.GetAsync("/api/dashboard")).StatusCode);
        Assert.Null(User(await UsersAsync(admin), "nurse.ayse"));
    }

    [Fact]
    public async Task Bad_requests_and_configuration_users_are_refused_with_a_reason()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        var viewer = await app.LoginAsync("viewer", SwitchboardApp.ViewerPassword);

        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync("/api/users", new { username = "x", password = NursePassword, role = "admin" })).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/users", new { username = "short", password = "too short", role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/users", new { username = "root", password = NursePassword, role = "superuser" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/users", new { username = "has space", password = NursePassword, role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/users", new { username = "VIEWER", password = NursePassword, role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync("/api/users/nobody/disable", null)).StatusCode);

        var configured = await admin.PostAsync("/api/users/viewer/disable", null);
        Assert.Equal(HttpStatusCode.Conflict, configured.StatusCode);
        Assert.Contains("Switchboard:Users", await configured.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Conflict, (await viewer.PostAsJsonAsync("/api/auth/password", new { currentPassword = SwitchboardApp.ViewerPassword, newPassword = "something else entirely" })).StatusCode);

        var key = app.CreateClient();
        key.DefaultRequestHeaders.Add("X-Api-Key", SwitchboardApp.OperatorKey);
        Assert.Equal(HttpStatusCode.Conflict, (await key.PostAsJsonAsync("/api/auth/password", new { currentPassword = "x", newPassword = "something else entirely" })).StatusCode);
    }

    [Fact]
    public async Task The_generated_first_admin_is_a_stored_user_and_the_last_admin_cannot_be_removed()
    {
        using var app = new SwitchboardApp { ConfigurationUsers = false };
        _ = app.Server; // start the host, which creates the first admin
        var text = await File.ReadAllTextAsync(Path.Combine(app.DataDirectory, "initial-admin-password.txt"));
        var password = text.Split('\n').Single(l => l.StartsWith("password: ", StringComparison.Ordinal))["password: ".Length..];
        var admin = await app.LoginAsync("admin", password);

        var users = await UsersAsync(admin);
        Assert.True(User(users, "admin")!.Value.GetProperty("managed").GetBoolean());

        foreach (var refused in new[]
        {
            await admin.PutAsJsonAsync("/api/users/admin/role", new { role = "operator" }),
            await admin.PostAsync("/api/users/admin/disable", null),
            await admin.DeleteAsync("/api/users/admin"),
        })
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("at least one enabled admin", await refused.Content.ReadAsStringAsync());
        }

        // changing your own password keeps this session and ends the old password
        var change = await admin.PostAsJsonAsync("/api/auth/password", new { currentPassword = password, newPassword = "the replacement passphrase" });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users")).StatusCode);
        Assert.True((await admin.GetFromJsonAsync<JsonElement>("/api/auth/me")).GetProperty("canChangePassword").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginResponseAsync(app, "admin", password)).StatusCode);
        var wrongCurrent = await admin.PostAsJsonAsync("/api/auth/password", new { currentPassword = "not it at all", newPassword = "another passphrase here" });
        Assert.Equal(HttpStatusCode.BadRequest, wrongCurrent.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/users", new { username = "second.admin", password = NursePassword, role = "admin" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/users/admin/disable", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/users")).StatusCode);

        var second = await app.LoginAsync("second.admin", NursePassword);
        Assert.Equal(HttpStatusCode.Conflict, (await second.DeleteAsync("/api/users/second.admin")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await second.DeleteAsync("/api/users/admin")).StatusCode);
    }

    [Fact]
    public void Users_survive_a_restart_of_the_directory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "switchboard-users-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var options = Microsoft.Extensions.Options.Options.Create(new SwitchboardOptions { DataDirectory = dir });
            var log = Microsoft.Extensions.Logging.Abstractions.NullLogger<UserDirectory>.Instance;
            var first = new UserDirectory(options, log);
            first.Create("lab.tech", NursePassword, Roles.Viewer);

            var second = new UserDirectory(options, log);
            Assert.Equal(Roles.Viewer, second.Authenticate("LAB.TECH", NursePassword)?.Role);
            Assert.Null(second.Authenticate("lab.tech", "wrong password here"));
            Assert.False(File.Exists(Path.Combine(dir, "users.json.tmp")));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void A_damaged_user_file_leaves_configuration_users_working_and_is_never_overwritten()
    {
        var dir = Path.Combine(Path.GetTempPath(), "switchboard-users-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "users.json");
            File.WriteAllText(file, "{ \"users\": [ { \"username\": \"half");
            var options = Microsoft.Extensions.Options.Options.Create(new SwitchboardOptions
            {
                DataDirectory = dir,
                Users = [new UserOptions { Username = "break-glass", PasswordHash = Passwords.Hash(NursePassword), Role = Roles.Admin }],
            });
            var users = new UserDirectory(options, Microsoft.Extensions.Logging.Abstractions.NullLogger<UserDirectory>.Instance);

            Assert.Equal(Roles.Admin, users.Authenticate("break-glass", NursePassword)?.Role);
            var refused = Assert.Throws<UserDirectoryException>(() => users.Create("new.user", NursePassword, Roles.Viewer));
            Assert.Equal(503, refused.Status);
            Assert.Equal("{ \"users\": [ { \"username\": \"half", File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ------------------------------------------------------------------ OpenID Connect

    private static OidcOptions Mapping(string? defaultRole = null) => new()
    {
        RoleClaim = "roles",
        RoleMappings = new() { ["Switchboard.Admins"] = "admin", ["Switchboard.Operators"] = "operator", ["Ward.Staff"] = "viewer", ["Typo"] = "superuser" },
        DefaultRole = defaultRole,
    };

    [Fact]
    public void Oidc_role_mapping_picks_the_highest_mapped_role_or_the_default()
    {
        Assert.Equal("operator", OidcIdentity.MapRole([new("roles", "Ward.Staff"), new("roles", "Switchboard.Operators"), new("roles", "Other")], Mapping()));
        Assert.Equal("admin", OidcIdentity.MapRole([new("roles", "switchboard.admins")], Mapping()));
        Assert.Equal("viewer", OidcIdentity.MapRole([new("roles", """["Ward.Staff","Unmapped"]""")], Mapping()));

        // no mapped value: the default role, or nothing (refused) when there is none
        Assert.Null(OidcIdentity.MapRole([new("roles", "Unmapped")], Mapping()));
        Assert.Null(OidcIdentity.MapRole([], Mapping("none")));
        Assert.Equal("viewer", OidcIdentity.MapRole([new("groups", "x")], Mapping("viewer")));
        // a mapping to something that is not a role grants nothing
        Assert.Null(OidcIdentity.MapRole([new("roles", "Typo")], Mapping()));
    }

    [Fact]
    public void Oidc_role_mapping_reads_nested_keycloak_claims_and_picks_a_user_name()
    {
        var keycloak = new OidcOptions { RoleClaim = "realm_access.roles", RoleMappings = new() { ["switchboard-operator"] = "operator" } };
        Claim[] claims =
        [
            new("realm_access", """{"roles":["offline_access","switchboard-operator"]}""", "JSON"),
            new("email", "ayse.demir@north.example"),
            new("sub", "5f0c1d2e"),
        ];
        Assert.Equal("operator", OidcIdentity.MapRole(claims, keycloak));
        Assert.Equal("ayse.demir@north.example", OidcIdentity.NameOf(claims, keycloak));
        Assert.Equal("adem", OidcIdentity.NameOf([new("preferred_username", "adem"), .. claims], keycloak));

        var client = new OidcOptions { RoleClaim = "resource_access.switchboard.roles", RoleMappings = new() { ["admin"] = "admin" } };
        Assert.Equal("admin", OidcIdentity.MapRole([new("resource_access", """{"switchboard":{"roles":["admin"]}}""")], client));
        Assert.Null(OidcIdentity.MapRole([new("resource_access", "not json")], client));
    }

    private static SwitchboardApp OidcApp(bool localLogin)
    {
        var configuration = new OpenIdConnectConfiguration
        {
            Issuer = "https://id.north.example/realms/hospital",
            AuthorizationEndpoint = "https://id.north.example/realms/hospital/protocol/openid-connect/auth",
            TokenEndpoint = "https://id.north.example/realms/hospital/protocol/openid-connect/token",
        };
        var app = new SwitchboardApp
        {
            // a static configuration: the test never fetches the discovery document
            TestServices = s => s.PostConfigure<OpenIdConnectOptions>(OidcIdentity.Scheme, o =>
            {
                o.Configuration = configuration;
                o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
            }),
        };
        app.Settings["Switchboard:Oidc:Enabled"] = "true";
        app.Settings["Switchboard:Oidc:DisplayName"] = "NORTH ID";
        app.Settings["Switchboard:Oidc:Authority"] = "https://id.north.example/realms/hospital";
        app.Settings["Switchboard:Oidc:ClientId"] = "switchboard";
        app.Settings["Switchboard:Oidc:ClientSecret"] = "not-a-real-secret";
        app.Settings["Switchboard:LocalLogin"] = localLogin ? "true" : "false";
        return app;
    }

    [Fact]
    public async Task Oidc_sign_in_redirects_to_the_provider_with_the_code_flow_and_pkce()
    {
        using var app = OidcApp(localLogin: true);
        var client = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var providers = await client.GetFromJsonAsync<JsonElement>("/api/auth/providers");
        Assert.True(providers.GetProperty("localLogin").GetBoolean());
        Assert.Equal("NORTH ID", providers.GetProperty("oidc").GetProperty("displayName").GetString());

        var res = await client.GetAsync(OidcIdentity.ChallengePath);
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        var location = res.Headers.Location!;
        Assert.Equal("https://id.north.example/realms/hospital/protocol/openid-connect/auth", location.GetLeftPart(UriPartial.Path));
        var query = System.Web.HttpUtility.ParseQueryString(location.Query);
        Assert.Equal("switchboard", query["client_id"]);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("openid profile email", query["scope"]);
        Assert.Equal("http://localhost/signin-oidc", query["redirect_uri"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.False(string.IsNullOrEmpty(query["state"]));
        Assert.Contains(res.Headers.GetValues("Set-Cookie"), c => c.StartsWith(".AspNetCore.Correlation.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Local_sign_in_can_be_turned_off_only_while_oidc_is_on()
    {
        using (var sso = OidcApp(localLogin: false))
        {
            var client = sso.CreateClient();
            Assert.False((await client.GetFromJsonAsync<JsonElement>("/api/auth/providers")).GetProperty("localLogin").GetBoolean());
            var refused = await LoginResponseAsync(sso, "admin", SwitchboardApp.AdminPassword);
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
            Assert.Contains("Sign in with NORTH ID", await refused.Content.ReadAsStringAsync());
        }

        using var plain = new SwitchboardApp();
        plain.Settings["Switchboard:LocalLogin"] = "false";
        var anonymous = plain.CreateClient();
        var providers = await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/providers");
        Assert.True(providers.GetProperty("localLogin").GetBoolean());
        Assert.False(providers.TryGetProperty("oidc", out _));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(OidcIdentity.ChallengePath)).StatusCode);
        await plain.LoginAsync();
    }

    [Fact]
    public async Task The_sign_in_page_points_at_the_generated_password_until_the_admin_changes_it()
    {
        using var app = new SwitchboardApp { ConfigurationUsers = false };
        var anonymous = app.CreateClient();
        Assert.True((await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/providers")).GetProperty("firstSignIn").GetBoolean());

        var file = Path.Combine(app.DataDirectory, "initial-admin-password.txt");
        var text = await File.ReadAllTextAsync(file);
        var password = text.Split('\n').Single(l => l.StartsWith("password: ", StringComparison.Ordinal))["password: ".Length..];
        var admin = await app.LoginAsync("admin", password);
        Assert.True((await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/providers")).GetProperty("firstSignIn").GetBoolean());

        var change = await admin.PostAsJsonAsync("/api/auth/password", new { currentPassword = password, newPassword = "a passphrase only I know" });
        Assert.Equal(HttpStatusCode.OK, change.StatusCode);
        Assert.False(File.Exists(file));
        Assert.False((await anonymous.GetFromJsonAsync<JsonElement>("/api/auth/providers")).GetProperty("firstSignIn").GetBoolean());
    }

    [Fact]
    public async Task A_configured_initial_admin_password_is_used_and_not_written_to_disk()
    {
        using var app = new SwitchboardApp { ConfigurationUsers = false };
        app.Settings["Switchboard:InitialAdminPassword"] = "chosen before the first start";

        var admin = await app.LoginAsync("admin", "chosen before the first start");
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/users")).StatusCode);
        Assert.False(File.Exists(Path.Combine(app.DataDirectory, "initial-admin-password.txt")));
        Assert.False((await app.CreateClient().GetFromJsonAsync<JsonElement>("/api/auth/providers")).GetProperty("firstSignIn").GetBoolean());
    }

    [Fact]
    public async Task A_too_short_initial_admin_password_is_ignored_for_a_generated_one()
    {
        using var app = new SwitchboardApp { ConfigurationUsers = false };
        app.Settings["Switchboard:InitialAdminPassword"] = "short";

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginResponseAsync(app, "admin", "short")).StatusCode);
        Assert.True(File.Exists(Path.Combine(app.DataDirectory, "initial-admin-password.txt")));
    }
}
