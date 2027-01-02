using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

/// <summary>An in-memory directory: entries with passwords and attributes, and a log of every bind and search.</summary>
internal sealed class FakeDirectory : ILdapConnectionFactory
{
    public sealed record Account(string Dn, string Password, Dictionary<string, IReadOnlyList<string>> Attributes);

    public List<Account> Accounts { get; } = [];
    public List<(string Dn, string Member)> Groups { get; } = [];
    public List<string> Log { get; } = [];
    public bool Down { get; set; }
    public bool GroupSearchFails { get; set; }
    public LdapOptions? Opened { get; private set; }

    public FakeDirectory Add(string dn, string password, params (string Name, string[] Values)[] attributes)
    {
        Accounts.Add(new Account(dn, password, attributes.ToDictionary(a => a.Name, a => (IReadOnlyList<string>)a.Values, StringComparer.OrdinalIgnoreCase)));
        return this;
    }

    public ILdapConnection Open(LdapOptions options)
    {
        if (Down) throw new LdapUnavailableException("ldap.north.example:636: connection refused");
        Opened = options;
        return new Connection(this);
    }

    private sealed class Connection(FakeDirectory directory) : ILdapConnection
    {
        public void Bind(string name, string password)
        {
            directory.Log.Add($"bind {name}");
            if (directory.Accounts.FirstOrDefault(a => string.Equals(a.Dn, name, StringComparison.OrdinalIgnoreCase)) is not { } account || account.Password != password)
                throw new LdapInvalidCredentialsException("Invalid Credentials");
        }

        public IReadOnlyList<LdapEntry> Search(string baseDn, string filter, LdapScope scope, IReadOnlyList<string> attributes)
        {
            directory.Log.Add($"search {baseDn} {filter} {scope}");
            if (baseDn.StartsWith("ou=groups", StringComparison.OrdinalIgnoreCase))
            {
                if (directory.GroupSearchFails) throw new LdapUnavailableException("insufficient access");
                return [.. directory.Groups.Where(g => filter.Contains(g.Member, StringComparison.OrdinalIgnoreCase))
                    .Select(g => new LdapEntry(g.Dn, new Dictionary<string, IReadOnlyList<string>>()))];
            }
            if (scope == LdapScope.Base)
                return [.. directory.Accounts.Where(a => string.Equals(a.Dn, baseDn, StringComparison.OrdinalIgnoreCase)).Select(Entry)];
            // the fake understands the one filter shape the tests use: (&(objectClass=person)(uid=VALUE))
            var uid = filter[(filter.IndexOf("(uid=", StringComparison.Ordinal) + 5)..^2];
            return [.. directory.Accounts.Where(a => a.Attributes.TryGetValue("uid", out var v) && v.Contains(uid)).Select(Entry)];
        }

        private static LdapEntry Entry(Account a) => new(a.Dn, a.Attributes);

        public void Dispose()
        {
        }
    }
}

public sealed class LdapTests
{
    private const string People = "ou=people,dc=north,dc=example";
    private const string Admins = "cn=Integration Admins,ou=groups,dc=north,dc=example";
    private const string Analysts = "cn=Interface Analysts,ou=groups,dc=north,dc=example";

    private static FakeDirectory Directory() => new FakeDirectory()
        .Add("cn=svc-switchboard,ou=services,dc=north,dc=example", "service secret")
        .Add($"uid=ayse.demir,{People}", "ward four nights", ("uid", ["ayse.demir"]), ("memberOf", [Analysts]), ("displayName", ["Ayşe Demir"]))
        .Add($"uid=mehmet.kaya,{People}", "interface engine", ("uid", ["mehmet.kaya"]), ("memberOf", [Analysts, Admins]))
        .Add($"uid=nobody,{People}", "no groups at all", ("uid", ["nobody"]));

    private static LdapOptions Search(Action<LdapOptions>? change = null)
    {
        var options = new LdapOptions
        {
            Enabled = true,
            Host = "ldap.north.example",
            SearchBase = People,
            BindDn = "cn=svc-switchboard,ou=services,dc=north,dc=example",
            BindPassword = "service secret",
            RoleMappings = new() { ["Interface Analysts"] = "operator", [Admins] = "admin" },
        };
        change?.Invoke(options);
        return options;
    }

    private static LdapOptions Direct(Action<LdapOptions>? change = null) => Search(o =>
    {
        o.SearchBase = null;
        o.BindDn = null;
        o.BindPassword = null;
        o.UserDnTemplate = "uid={0}," + People;
        change?.Invoke(o);
    });

    private static LdapAuthenticator Authenticator(LdapOptions options, FakeDirectory directory) =>
        new(Options.Create(new SwitchboardOptions { Ldap = options }), directory, NullLogger<LdapAuthenticator>.Instance);

    [Fact]
    public void Search_then_bind_finds_the_user_with_the_service_account_and_maps_the_highest_role()
    {
        var directory = Directory();

        var mehmet = Authenticator(Search(), directory).Authenticate("mehmet.kaya", "interface engine");

        Assert.Equal(new LdapSignIn(LdapOutcome.Success, "mehmet.kaya", "admin"), mehmet);
        Assert.Equal(
            ["bind cn=svc-switchboard,ou=services,dc=north,dc=example", $"search {People} (&(objectClass=person)(uid=mehmet.kaya)) Subtree", $"bind uid=mehmet.kaya,{People}"],
            directory.Log);
        Assert.Equal(LdapOutcome.Success, Authenticator(Search(), directory).Authenticate("ayse.demir", "ward four nights").Outcome);
    }

    [Fact]
    public void Wrong_passwords_unknown_users_and_empty_passwords_are_refused()
    {
        var directory = Directory();
        var ldap = Authenticator(Search(), directory);

        Assert.Equal(LdapOutcome.InvalidCredentials, ldap.Authenticate("ayse.demir", "guess").Outcome);
        Assert.Equal(LdapOutcome.InvalidCredentials, ldap.Authenticate("nosuchuser", "guess").Outcome);
        directory.Log.Clear();
        // an empty password would be an unauthenticated bind, which directories accept for any name
        Assert.Equal(LdapOutcome.InvalidCredentials, ldap.Authenticate("ayse.demir", "").Outcome);
        Assert.Equal(LdapOutcome.InvalidCredentials, ldap.Authenticate("", "ward four nights").Outcome);
        Assert.Equal(LdapOutcome.InvalidCredentials, ldap.Authenticate("ayse\ndemir", "ward four nights").Outcome);
        Assert.Empty(directory.Log);
    }

    [Fact]
    public void User_names_are_escaped_in_filters_and_distinguished_names()
    {
        var directory = Directory();
        Authenticator(Search(), directory).Authenticate("*)(uid=*", "x");
        Assert.Contains(@"(uid=\2a\29\28uid=\2a)", directory.Log[1], StringComparison.Ordinal);

        directory.Log.Clear();
        Authenticator(Direct(), directory).Authenticate("x,ou=services,dc=north,dc=example", "x");
        Assert.Equal(@"bind uid=x\,ou\=services\,dc\=north\,dc\=example," + People, directory.Log[0]);

        Assert.Equal(@"\5c\00", LdapAuthenticator.EscapeFilter("\\\0"));
        Assert.Equal(@"\ lead#x\=trail\ ", LdapAuthenticator.EscapeDn(" lead#x=trail "));
        Assert.Equal(@"\#a", LdapAuthenticator.EscapeDn("#a"));
    }

    [Fact]
    public void Direct_bind_reads_the_entry_as_the_user_for_groups_and_the_display_name()
    {
        var directory = Directory();

        var ayse = Authenticator(Direct(o => o.NameAttribute = "displayName"), directory).Authenticate("ayse.demir", "ward four nights");

        Assert.Equal(new LdapSignIn(LdapOutcome.Success, "Ayşe Demir", "operator"), ayse);
        Assert.Equal([$"bind uid=ayse.demir,{People}", $"search uid=ayse.demir,{People} (objectClass=*) Base"], directory.Log);
    }

    [Fact]
    public void Direct_bind_with_a_user_principal_name_does_not_escape_it_and_relies_on_the_default_role()
    {
        var directory = new FakeDirectory().Add("ayse.demir@north.example", "ward four nights");

        var result = Authenticator(Direct(o => { o.UserDnTemplate = "{0}@north.example"; o.DefaultRole = "viewer"; }), directory).Authenticate("ayse.demir", "ward four nights");

        Assert.Equal(new LdapSignIn(LdapOutcome.Success, "ayse.demir", "viewer"), result);
        Assert.Equal(["bind ayse.demir@north.example"], directory.Log);
    }

    [Fact]
    public void Group_search_covers_directories_without_member_of()
    {
        var directory = Directory();
        directory.Groups.Add((Admins, $"uid=nobody,{People}"));
        var options = Search(o => o.GroupSearchBase = "ou=groups,dc=north,dc=example");

        var nobody = Authenticator(options, directory).Authenticate("nobody", "no groups at all");

        Assert.Equal(new LdapSignIn(LdapOutcome.Success, "nobody", "admin"), nobody);
        Assert.Contains($"search ou=groups,dc=north,dc=example (member=uid=nobody,{People}) Subtree", directory.Log);
        // the group search runs before the user's bind, still as the service account
        Assert.Equal($"bind uid=nobody,{People}", directory.Log[^1]);
    }

    [Fact]
    public void Accounts_in_no_mapped_group_get_the_default_role_or_are_refused()
    {
        var directory = Directory();

        Assert.Equal(new LdapSignIn(LdapOutcome.NoRole, "nobody", Detail: "no Switchboard role for this account"),
            Authenticator(Search(), directory).Authenticate("nobody", "no groups at all"));
        Assert.Equal("viewer", Authenticator(Search(o => o.DefaultRole = "viewer"), directory).Authenticate("nobody", "no groups at all").Role);
        Assert.Equal(LdapOutcome.NoRole, Authenticator(Search(o => o.DefaultRole = "none"), directory).Authenticate("nobody", "no groups at all").Outcome);

        // a mapping to something that is not a role is ignored rather than trusted
        var odd = Search(o => o.RoleMappings = new() { ["Interface Analysts"] = "superuser" });
        Assert.Equal(LdapOutcome.NoRole, Authenticator(odd, directory).Authenticate("ayse.demir", "ward four nights").Outcome);
    }

    [Fact]
    public void Role_mapping_matches_the_full_dn_or_the_group_name_without_case()
    {
        var options = new LdapOptions { RoleMappings = new() { ["integration admins"] = "admin", ["CN=Viewers,OU=Groups,DC=north,DC=example"] = "viewer" } };

        Assert.Equal("admin", LdapAuthenticator.MapRole(["CN=Integration Admins,OU=Groups,DC=north,DC=example"], options));
        Assert.Equal("viewer", LdapAuthenticator.MapRole(["cn=viewers,ou=groups,dc=north,dc=example"], options));
        Assert.Null(LdapAuthenticator.MapRole(["CN=Integration Admins Old,OU=Groups,DC=north,DC=example"], options));
        var escaped = new LdapOptions { RoleMappings = new() { ["Admins, North"] = "admin" } };
        Assert.Equal("admin", LdapAuthenticator.MapRole([@"CN=Admins\, North,OU=Groups,DC=north,DC=example"], escaped));
    }

    [Fact]
    public void An_unreachable_directory_or_a_refused_service_account_is_unavailable_not_a_wrong_password()
    {
        var down = Directory();
        down.Down = true;
        Assert.Equal(LdapOutcome.Unavailable, Authenticator(Search(), down).Authenticate("ayse.demir", "ward four nights").Outcome);

        var directory = Directory();
        var refused = Authenticator(Search(o => o.BindPassword = "rotated"), directory).Authenticate("ayse.demir", "ward four nights");
        Assert.Equal(LdapOutcome.Unavailable, refused.Outcome);
        Assert.Single(directory.Log);

        // after a successful bind, a group search the user may not run leaves the default role to decide
        directory.GroupSearchFails = true;
        var direct = Authenticator(Direct(o => { o.GroupSearchBase = "ou=groups,dc=north,dc=example"; o.DefaultRole = "viewer"; }), directory)
            .Authenticate("nobody", "no groups at all");
        Assert.Equal(new LdapSignIn(LdapOutcome.Success, "nobody", "viewer"), direct);
    }

    [Fact]
    public void Settings_problems_are_reported_before_anything_is_sent()
    {
        Assert.Null(Search().Problem());
        Assert.Null(Direct().Problem());
        Assert.Contains("Host", new LdapOptions { UserDnTemplate = "{0}" }.Problem(), StringComparison.Ordinal);
        Assert.Contains("UserDnTemplate to bind as the user", new LdapOptions { Host = "h" }.Problem(), StringComparison.Ordinal);
        Assert.Contains("must contain {0}", new LdapOptions { Host = "h", UserDnTemplate = "uid=x" }.Problem(), StringComparison.Ordinal);
        Assert.Contains("UserFilter must contain {0}", Search(o => o.UserFilter = "(uid=x)").Problem(), StringComparison.Ordinal);

        var directory = Directory();
        Assert.Equal(LdapOutcome.Unavailable, Authenticator(new LdapOptions { Enabled = true }, directory).Authenticate("ayse.demir", "x").Outcome);
        Assert.Null(directory.Opened);
    }

    [Fact]
    public void The_service_password_can_come_from_the_environment()
    {
        Environment.SetEnvironmentVariable("SWITCHBOARD_TEST_LDAP_BIND", "service secret");
        try
        {
            var result = Authenticator(Search(o => o.BindPassword = "${env:SWITCHBOARD_TEST_LDAP_BIND}"), Directory()).Authenticate("ayse.demir", "ward four nights");
            Assert.Equal(LdapOutcome.Success, result.Outcome);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SWITCHBOARD_TEST_LDAP_BIND", null);
        }
    }

    // ------------------------------------------------------------------ through the server

    private static SwitchboardApp App(FakeDirectory directory, bool? localLogin = null)
    {
        var app = new SwitchboardApp { TestServices = s => s.AddSingleton<ILdapConnectionFactory>(directory) };
        app.Settings["Switchboard:Ldap:Enabled"] = "true";
        app.Settings["Switchboard:Ldap:DisplayName"] = "NORTH directory";
        app.Settings["Switchboard:Ldap:Host"] = "ldap.north.example";
        app.Settings["Switchboard:Ldap:Security"] = "Ldaps";
        app.Settings["Switchboard:Ldap:UserDnTemplate"] = "uid={0}," + People;
        app.Settings["Switchboard:Ldap:RoleMappings:Interface Analysts"] = "operator";
        app.Settings["Switchboard:Ldap:RoleMappings:" + Admins] = "admin";
        if (localLogin is { } local) app.Settings["Switchboard:LocalLogin"] = local ? "true" : "false";
        return app;
    }

    private static Task<HttpResponseMessage> LoginAsync(HttpClient client, string username, string password) =>
        client.PostAsJsonAsync("/api/auth/login", new { username, password });

    [Fact]
    public async Task Directory_accounts_sign_in_through_the_login_endpoint_with_a_mapped_role()
    {
        var directory = Directory();
        using var app = App(directory);
        var browser = app.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });

        var providers = await browser.GetFromJsonAsync<JsonElement>("/api/auth/providers");
        Assert.Equal("NORTH directory", providers.GetProperty("ldap").GetProperty("displayName").GetString());
        Assert.True(providers.GetProperty("localLogin").GetBoolean());

        var res = await LoginAsync(browser, "ayse.demir", "ward four nights");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var me = await browser.GetFromJsonAsync<JsonElement>("/api/auth/me");
        Assert.Equal(("ayse.demir", "operator", "ldap", false),
            (me.GetProperty("username").GetString(), me.GetProperty("role").GetString(), me.GetProperty("source").GetString(), me.GetProperty("canChangePassword").GetBoolean()));
        Assert.Equal(LdapSecurity.Ldaps, directory.Opened!.Security);
        // an operator may retry, a viewer could not
        Assert.Equal(HttpStatusCode.NotFound, (await browser.PostAsync("/api/channels/none/destinations/none/retry", null)).StatusCode);

        var admin = await app.LoginAsync();
        var audit = (await admin.GetFromJsonAsync<JsonElement>("/api/audit")).GetProperty("items").EnumerateArray()
            .Where(e => e.GetProperty("action").GetString() == "auth.sign-in" && e.GetProperty("user").GetString() == "ayse.demir").ToList();
        Assert.Equal("NORTH directory (LDAP)", Assert.Single(audit).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Refusals_answer_401_403_or_503_and_local_names_are_never_looked_up()
    {
        var directory = Directory();
        // a directory entry with the name of a local account must not become that account
        directory.Add($"uid=admin,{People}", "directory admin password", ("uid", ["admin"]), ("memberOf", [Admins]));
        using var app = App(directory);
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "ayse.demir", "guess")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await LoginAsync(client, "nobody", "no groups at all")).StatusCode);
        directory.Log.Clear();
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "admin", "directory admin password")).StatusCode);
        Assert.Empty(directory.Log);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, "admin", SwitchboardApp.AdminPassword)).StatusCode);

        directory.Down = true;
        var down = await LoginAsync(client, "ayse.demir", "ward four nights");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        Assert.Contains("or sign in with a local account", await down.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task With_local_sign_in_off_only_directory_accounts_get_in()
    {
        using var app = App(Directory(), localLogin: false);
        var client = app.CreateClient();

        var providers = await client.GetFromJsonAsync<JsonElement>("/api/auth/providers");
        Assert.False(providers.GetProperty("localLogin").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, "viewer", SwitchboardApp.ViewerPassword)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await LoginAsync(client, "mehmet.kaya", "interface engine")).StatusCode);
    }

    private static async Task<bool> AcceptedAsync(ClaimsPrincipal principal, ManualTime time, bool ldapEnabled)
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Options.Create(new SwitchboardOptions { Ldap = new LdapOptions { Enabled = ldapEnabled } }));
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        var http = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        var options = new CookieAuthenticationOptions { ExpireTimeSpan = TimeSpan.FromHours(8), TimeProvider = time };
        var scheme = new AuthenticationScheme(CookieAuthenticationDefaults.AuthenticationScheme, null, typeof(CookieAuthenticationHandler));
        var context = new CookieValidatePrincipalContext(http, scheme, options, new AuthenticationTicket(principal, scheme.Name));
        await Sessions.ValidateAsync(context);
        return context.Principal is not null;
    }

    [Fact]
    public async Task A_directory_session_ends_one_cookie_lifetime_after_sign_in_or_when_ldap_is_turned_off()
    {
        var time = new ManualTime(new DateTimeOffset(2027, 1, 4, 7, 0, 0, TimeSpan.Zero));
        var principal = Sessions.Create("ayse.demir", Roles.Operator, Sessions.Ldap, signedIn: time.GetUtcNow());

        Assert.True(await AcceptedAsync(principal, time, ldapEnabled: true));
        Assert.False(await AcceptedAsync(principal, time, ldapEnabled: false));
        time.Advance(TimeSpan.FromHours(8.1));
        Assert.False(await AcceptedAsync(principal, time, ldapEnabled: true));
    }
}
