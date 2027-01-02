using System.DirectoryServices.Protocols;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;
using Switchboard.Pipeline;

namespace Switchboard.Server.Security;

public enum LdapSecurity
{
    /// <summary>Plain LDAP: passwords cross the network unencrypted. Only for a test directory.</summary>
    None,
    /// <summary>LDAP on port 389, upgraded to TLS with the StartTLS extended operation before anything is sent.</summary>
    StartTls,
    /// <summary>LDAP over TLS from the first byte, usually port 636.</summary>
    Ldaps,
}

/// <summary>
/// <c>Switchboard:Ldap</c>: password sign-in checked against an LDAP directory or Active Directory. Either bind as the
/// user directly (<see cref="UserDnTemplate"/>), or search for the user with a service account and then bind as the
/// entry found (<see cref="SearchBase"/>). Groups map to roles like the OpenID Connect claim mapping.
/// </summary>
public sealed class LdapOptions
{
    public bool Enabled { get; set; }

    /// <summary>Shown on the sign-in page ("Use your NORTH directory account") and in the audit trail.</summary>
    public string DisplayName { get; set; } = "directory";

    public string? Host { get; set; }

    /// <summary>0 uses 389, or 636 for LDAPS.</summary>
    public int Port { get; set; }

    public LdapSecurity Security { get; set; } = LdapSecurity.StartTls;

    /// <summary>Direct bind: the DN or name to bind as, with <c>{0}</c> for the user name, e.g.
    /// <c>uid={0},ou=people,dc=north,dc=example</c>, <c>{0}@north.example</c> or <c>NORTH\{0}</c>.</summary>
    public string? UserDnTemplate { get; set; }

    /// <summary>Search then bind: where to look for the user.</summary>
    public string? SearchBase { get; set; }

    /// <summary>Filter with <c>{0}</c> for the (escaped) user name.</summary>
    public string UserFilter { get; set; } = "(&(objectClass=person)(uid={0}))";

    /// <summary>Service account for the search; empty searches anonymously.</summary>
    public string? BindDn { get; set; }

    /// <summary>Plain text, <c>${env:NAME}</c>, or set through the environment as <c>Switchboard__Ldap__BindPassword</c>.</summary>
    public string? BindPassword { get; set; }

    /// <summary>Attribute of the user entry that lists its groups (Active Directory and OpenLDAP with the memberof overlay).</summary>
    public string GroupAttribute { get; set; } = "memberOf";

    /// <summary>Also search for groups here, for directories without a member-of attribute.</summary>
    public string? GroupSearchBase { get; set; }

    /// <summary>With <c>{dn}</c> for the user's DN and <c>{0}</c> for the user name, both escaped.</summary>
    public string GroupFilter { get; set; } = "(member={dn})";

    /// <summary>Attribute used as the user name in the console and the audit trail; empty keeps what the user typed.</summary>
    public string? NameAttribute { get; set; }

    /// <summary>Group DN or group name (the CN) to Switchboard role. The highest matching role wins.</summary>
    public Dictionary<string, string> RoleMappings { get; set; } = [];

    /// <summary>Role for accounts in no mapped group. Empty or <c>none</c> refuses them.</summary>
    public string? DefaultRole { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>Why the settings cannot work, or null.</summary>
    public string? Problem()
    {
        if (string.IsNullOrWhiteSpace(Host)) return "Switchboard:Ldap:Host is required.";
        if (string.IsNullOrWhiteSpace(UserDnTemplate) && string.IsNullOrWhiteSpace(SearchBase))
            return "Set Switchboard:Ldap:UserDnTemplate to bind as the user, or SearchBase (and BindDn) to search for the user first.";
        if (UserDnTemplate is { Length: > 0 } template && !template.Contains("{0}", StringComparison.Ordinal))
            return "Switchboard:Ldap:UserDnTemplate must contain {0} where the user name goes.";
        if (!string.IsNullOrWhiteSpace(SearchBase) && !UserFilter.Contains("{0}", StringComparison.Ordinal))
            return "Switchboard:Ldap:UserFilter must contain {0} where the user name goes.";
        if (Port is < 0 or > 65535) return "Switchboard:Ldap:Port must be between 1 and 65535, or 0 for the default.";
        return null;
    }
}

public enum LdapScope { Base, Subtree }

/// <summary>An entry a search returned: its DN and the requested attributes, names compared without case.</summary>
public sealed record LdapEntry(string Dn, IReadOnlyDictionary<string, IReadOnlyList<string>> Attributes)
{
    public IReadOnlyList<string> Values(string attribute) => Attributes.TryGetValue(attribute, out var v) ? v : [];
}

/// <summary>The bind or search was refused because the credentials are wrong (result code 49).</summary>
public sealed class LdapInvalidCredentialsException(string message) : Exception(message);

/// <summary>The directory could not be used: unreachable, TLS failed, a search failed, or no LDAP library.</summary>
public sealed class LdapUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>A connection to the directory. The abstraction keeps the sign-in logic testable without a server.</summary>
public interface ILdapConnection : IDisposable
{
    /// <exception cref="LdapInvalidCredentialsException"/>
    /// <exception cref="LdapUnavailableException"/>
    void Bind(string name, string password);

    /// <exception cref="LdapUnavailableException"/>
    IReadOnlyList<LdapEntry> Search(string baseDn, string filter, LdapScope scope, IReadOnlyList<string> attributes);
}

public interface ILdapConnectionFactory
{
    /// <summary>Connects, with TLS as configured.</summary>
    /// <exception cref="LdapUnavailableException"/>
    ILdapConnection Open(LdapOptions options);
}

public enum LdapOutcome { Success, InvalidCredentials, NoRole, Unavailable }

public sealed record LdapSignIn(LdapOutcome Outcome, string? Username = null, string? Role = null, string? Detail = null);

/// <summary>Checks a user name and password against the directory and maps the user's groups to a role.</summary>
public sealed class LdapAuthenticator(IOptions<SwitchboardOptions> settings, ILdapConnectionFactory connections, ILogger<LdapAuthenticator> log)
{
    public LdapSignIn Authenticate(string? username, string? password)
    {
        var options = settings.Value.Ldap;
        // an empty password is an unauthenticated bind, which many directories accept for any DN
        if (string.IsNullOrEmpty(password) || string.IsNullOrWhiteSpace(username) || username.Length > 256 || username.Any(char.IsControl))
            return new(LdapOutcome.InvalidCredentials);
        if (options.Problem() is { } problem)
        {
            log.LogError("LDAP sign-in is misconfigured: {Problem}", problem);
            return new(LdapOutcome.Unavailable, Detail: problem);
        }
        username = username.Trim();
        try
        {
            using var connection = connections.Open(options);
            var attributes = new[] { options.GroupAttribute, options.NameAttribute }.OfType<string>().Where(a => a.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            LdapEntry? entry = null;
            List<string> groups = [];
            string bindName;

            if (!string.IsNullOrWhiteSpace(options.SearchBase))
            {
                if (!string.IsNullOrEmpty(options.BindDn))
                {
                    try
                    {
                        connection.Bind(options.BindDn, Template.ResolveEnvironment(options.BindPassword ?? ""));
                    }
                    catch (LdapInvalidCredentialsException)
                    {
                        log.LogError("The LDAP service account {BindDn} was refused; check BindPassword", options.BindDn);
                        return new(LdapOutcome.Unavailable, Detail: "the service account was refused");
                    }
                }
                var found = connection.Search(options.SearchBase, options.UserFilter.Replace("{0}", EscapeFilter(username), StringComparison.Ordinal), LdapScope.Subtree, attributes);
                if (found.Count != 1)
                {
                    if (found.Count > 1) log.LogWarning("LDAP user filter matched {Count} entries for one user name; sign-in refused", found.Count);
                    return new(LdapOutcome.InvalidCredentials, Detail: found.Count == 0 ? "no such user in the directory" : "the user name matches more than one entry");
                }
                entry = found[0];
                bindName = entry.Dn;
                // read groups with the service account: users often cannot read group entries themselves
                if (!string.IsNullOrWhiteSpace(options.GroupSearchBase)) groups.AddRange(SearchGroups(connection, options, entry.Dn, username));
                connection.Bind(bindName, password);
            }
            else
            {
                var template = options.UserDnTemplate!;
                bindName = template.Replace("{0}", template.Contains('=', StringComparison.Ordinal) ? EscapeDn(username) : username, StringComparison.Ordinal);
                connection.Bind(bindName, password);
                try
                {
                    if (template.Contains('=', StringComparison.Ordinal) && attributes.Count > 0)
                        entry = connection.Search(bindName, "(objectClass=*)", LdapScope.Base, attributes).FirstOrDefault();
                    if (!string.IsNullOrWhiteSpace(options.GroupSearchBase)) groups.AddRange(SearchGroups(connection, options, entry?.Dn ?? bindName, username));
                }
                catch (LdapUnavailableException ex)
                {
                    // the password was right; without groups the default role decides
                    log.LogWarning("Could not read the groups of {User} after binding: {Error}", bindName, ex.Message);
                }
            }

            if (entry is not null) groups.AddRange(entry.Values(options.GroupAttribute));
            var name = options.NameAttribute is { Length: > 0 } attr && entry?.Values(attr).FirstOrDefault() is { Length: > 0 } n ? n : username;
            var role = MapRole(groups, options);
            return role is null
                ? new(LdapOutcome.NoRole, name, Detail: "no Switchboard role for this account")
                : new(LdapOutcome.Success, name, role);
        }
        catch (LdapInvalidCredentialsException)
        {
            return new(LdapOutcome.InvalidCredentials, Detail: "wrong user name or password");
        }
        catch (LdapUnavailableException ex)
        {
            log.LogWarning(ex, "LDAP sign-in failed: {Error}", ex.Message);
            return new(LdapOutcome.Unavailable, Detail: ex.Message);
        }
    }

    private static IEnumerable<string> SearchGroups(ILdapConnection connection, LdapOptions options, string userDn, string username) =>
        connection.Search(options.GroupSearchBase!, options.GroupFilter
                .Replace("{dn}", EscapeFilter(userDn), StringComparison.Ordinal)
                .Replace("{0}", EscapeFilter(username), StringComparison.Ordinal), LdapScope.Subtree, ["cn"])
            .Select(g => g.Dn);

    /// <summary>The highest role a group maps to, by full DN or by the value of its first RDN (the CN), ignoring case;
    /// else the default role; else null.</summary>
    public static string? MapRole(IEnumerable<string> groups, LdapOptions options)
    {
        var mappings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (group, role) in options.RoleMappings) mappings.TryAdd(group.Trim(), role);
        string? best = null;
        foreach (var group in groups)
        {
            foreach (var key in new[] { group.Trim(), FirstRdnValue(group) })
            {
                if (key is { Length: > 0 } && mappings.TryGetValue(key, out var role) && UserDirectory.IsRole(role) && Rank(role) > Rank(best)) best = role;
            }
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

    /// <summary><c>Integration Admins</c> from <c>CN=Integration Admins,OU=Groups,DC=north,DC=example</c>, honouring escaped commas.</summary>
    internal static string? FirstRdnValue(string dn)
    {
        var equals = dn.IndexOf('=', StringComparison.Ordinal);
        if (equals < 0) return null;
        var sb = new StringBuilder();
        for (var i = equals + 1; i < dn.Length; i++)
        {
            var c = dn[i];
            if (c == '\\' && i + 1 < dn.Length)
            {
                sb.Append(dn[++i]);
                continue;
            }
            if (c is ',' or '+') break;
            sb.Append(c);
        }
        return sb.ToString().Trim();
    }

    /// <summary>RFC 4515: a value placed in a search filter.</summary>
    public static string EscapeFilter(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            switch (c)
            {
                case '\\': sb.Append(@"\5c"); break;
                case '*': sb.Append(@"\2a"); break;
                case '(': sb.Append(@"\28"); break;
                case ')': sb.Append(@"\29"); break;
                case '\0': sb.Append(@"\00"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    /// <summary>RFC 4514: a value placed in a distinguished name.</summary>
    public static string EscapeDn(string value)
    {
        var sb = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' || (i == 0 && c is ' ' or '#') || (i == value.Length - 1 && c == ' '))
                sb.Append('\\').Append(c);
            else sb.Append(c);
        }
        return sb.ToString();
    }
}

/// <summary>Connections through System.DirectoryServices.Protocols (Windows LDAP, or OpenLDAP's libldap on Linux).
/// Server certificates are checked by the operating system: on Linux, libldap reads the CA bundle named in
/// /etc/ldap/ldap.conf or the LDAPTLS_CACERT environment variable.</summary>
public sealed class LdapConnectionFactory : ILdapConnectionFactory
{
    public ILdapConnection Open(LdapOptions options)
    {
        var port = options.Port > 0 ? options.Port : options.Security == LdapSecurity.Ldaps ? 636 : 389;
        LdapConnection? connection = null;
        try
        {
            connection = new LdapConnection(new LdapDirectoryIdentifier(options.Host, port))
            {
                AuthType = AuthType.Basic,
                Timeout = TimeSpan.FromSeconds(Math.Max(1, options.TimeoutSeconds)),
            };
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            if (options.Security == LdapSecurity.Ldaps) connection.SessionOptions.SecureSocketLayer = true;
            if (options.Security == LdapSecurity.StartTls) connection.SessionOptions.StartTransportLayerSecurity(null);
            return new Connection(connection, options.TimeoutSeconds);
        }
        catch (Exception ex) when (ex is LdapException or DirectoryOperationException or DllNotFoundException or TypeInitializationException or PlatformNotSupportedException)
        {
            connection?.Dispose();
            throw Unavailable(ex, options);
        }
    }

    internal static LdapUnavailableException Unavailable(Exception ex, LdapOptions options) => ex switch
    {
        DllNotFoundException or TypeInitializationException => new("The LDAP client library is missing. On Linux install OpenLDAP's libldap (libldap2 on Ubuntu 24.04 and Debian 13, libldap-2.5-0 on Debian 12).", ex),
        LdapException l => new($"{options.Host}: {l.Message} (LDAP result {l.ErrorCode}){(l.ServerErrorMessage is { Length: > 0 } s ? $": {s}" : "")}", ex),
        _ => new($"{options.Host}: {ex.Message}", ex),
    };

    private sealed class Connection(LdapConnection connection, int timeoutSeconds) : ILdapConnection
    {
        private const int InvalidCredentials = 49;

        public void Bind(string name, string password)
        {
            try
            {
                connection.Bind(new NetworkCredential(name, password));
            }
            catch (LdapException ex) when (ex.ErrorCode == InvalidCredentials)
            {
                throw new LdapInvalidCredentialsException(ex.Message);
            }
            catch (Exception ex) when (ex is LdapException or DirectoryOperationException)
            {
                throw Unavailable(ex, new LdapOptions { Host = connection.Directory is LdapDirectoryIdentifier id ? string.Join(",", id.Servers) : "LDAP" });
            }
        }

        public IReadOnlyList<LdapEntry> Search(string baseDn, string filter, LdapScope scope, IReadOnlyList<string> attributes)
        {
            try
            {
                var request = new SearchRequest(baseDn, filter, scope == LdapScope.Base ? SearchScope.Base : SearchScope.Subtree, [.. attributes]);
                var response = (SearchResponse)connection.SendRequest(request, TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds)));
                var entries = new List<LdapEntry>();
                foreach (SearchResultEntry e in response.Entries)
                {
                    var values = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
                    foreach (string attribute in e.Attributes.AttributeNames)
                        values[attribute] = [.. e.Attributes[attribute].GetValues(typeof(string)).Cast<string>()];
                    entries.Add(new LdapEntry(e.DistinguishedName, values));
                }
                return entries;
            }
            catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject)
            {
                return [];
            }
            catch (Exception ex) when (ex is LdapException or DirectoryOperationException)
            {
                throw new LdapUnavailableException($"Search in {baseDn} failed: {ex.Message}", ex);
            }
        }

        public void Dispose() => connection.Dispose();
    }
}
