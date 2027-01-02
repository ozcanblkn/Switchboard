using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace Switchboard.Server.Security;

public sealed class SwitchboardOptions
{
    public const string Section = "Switchboard";

    /// <summary>Channels, code templates and lookup tables.</summary>
    public string ConfigDirectory { get; set; } = "config";

    /// <summary>Message store and generated secrets.</summary>
    public string DataDirectory { get; set; } = "data";

    public List<UserOptions> Users { get; set; } = [];

    /// <summary>Password for the admin created on a fresh install, instead of a random one. At least 12 characters.
    /// Used only while no user exists anywhere; change it after the first sign-in.</summary>
    public string? InitialAdminPassword { get; set; }

    /// <summary>Keys for automation (CI deploying channels, monitoring). Send as X-Api-Key.</summary>
    public List<ApiKeyOptions> ApiKeys { get; set; } = [];

    public int ScriptTimeoutSeconds { get; set; } = 5;

    public int ScriptMemoryMegabytes { get; set; } = 64;

    public int PruneIntervalMinutes { get; set; } = 60;

    /// <summary>Engine events (deploys, pruning, connection errors) older than this are deleted. 0 keeps them.</summary>
    public int EventRetainDays { get; set; }

    /// <summary>Reload channels when files in the config directory change (git pull, config management).</summary>
    public bool WatchConfig { get; set; } = true;

    /// <summary>Mail server for e-mail alerts.</summary>
    public Switchboard.Alerts.AlertMailSettings Smtp { get; set; } = new();

    public int AlertCheckSeconds { get; set; } = 30;

    /// <summary>OpenTelemetry traces and metrics; see docs/observability.md.</summary>
    public Hosting.TelemetryOptions Telemetry { get; set; } = new();
    /// <summary>Single sign-on with an OpenID Connect provider such as Entra ID or Keycloak.</summary>
    public OidcOptions Oidc { get; set; } = new();

    /// <summary>Password sign-in against an LDAP directory or Active Directory; see docs/identity.md.</summary>
    public LdapOptions Ldap { get; set; } = new();

    /// <summary>Sign-in with users Switchboard stores or configures. Turning it off takes effect only while OIDC or LDAP
    /// is enabled, so nobody is locked out.</summary>
    public bool LocalLogin { get; set; } = true;

    /// <summary>Days the audit trail keeps an entry; 0 keeps everything.</summary>
    public int AuditRetentionDays { get; set; } = 365;
    /// <summary>Encryption of message content at rest (see docs/data-protection.md).</summary>
    public EncryptionOptions Encryption { get; set; } = new();

    /// <summary>Which roles see patient fields masked in message content.</summary>
    public MaskingOptions Masking { get; set; } = new();
    /// <summary>Public read-only demo: anonymous visitors, rate limits and short retention. See docs/demo.md.</summary>
    public DemoOptions Demo { get; set; } = new();
}

public sealed class UserOptions
{
    public string Username { get; set; } = "";
    /// <summary>PBKDF2 hash produced by <c>Switchboard.Server hash-password</c>.</summary>
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = Roles.Viewer;
}

public sealed class ApiKeyOptions
{
    public string Name { get; set; } = "";
    public string Key { get; set; } = "";
    public string Role { get; set; } = Roles.Viewer;
}

public static class Roles
{
    /// <summary>Everything: edit and deploy channels, reprocess, clear queues.</summary>
    public const string Admin = "admin";
    /// <summary>Start, stop and pause channels, send and reprocess messages.</summary>
    public const string Operator = "operator";
    /// <summary>Read-only: dashboard, messages, events.</summary>
    public const string Viewer = "viewer";

    public const string CanOperate = "can-operate";
    public const string CanAdminister = "can-administer";
}

/// <summary>PBKDF2-SHA256 with a per-password salt: <c>pbkdf2-sha256$iterations$salt$hash</c>.</summary>
public static class Passwords
{
    private const int Iterations = 210_000; // OWASP 2023 recommendation for PBKDF2-HMAC-SHA256

    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string encoded)
    {
        var parts = encoded.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Generate() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(18)).Replace('+', 'x').Replace('/', 'y');
}

public sealed class ApiKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    IOptions<SwitchboardOptions> settings) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string Header = "X-Api-Key";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue(Header, out var value) || string.IsNullOrEmpty(value)) return Task.FromResult(AuthenticateResult.NoResult());
        var given = Encoding.UTF8.GetBytes(value.ToString());
        foreach (var key in settings.Value.ApiKeys.Where(k => k.Key.Length >= 16))
        {
            if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(key.Key))) continue;
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "api:" + key.Name), new Claim(ClaimTypes.Role, key.Role)], SchemeName);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
        return Task.FromResult(AuthenticateResult.Fail("Invalid API key."));
    }
}

/// <summary>
/// PBKDF2 at 210,000 iterations costs tens of milliseconds by design, which is right for a sign-in and wrong for every
/// request of an interface feed. A password that verified is remembered as a keyed SHA-256 digest, so a sender that
/// authenticates on each request pays the derivation once. The key is random per process, so the remembered digests
/// are useless outside it; the set is bounded and simply emptied when full.
/// </summary>
public static class VerifiedPasswords
{
    private const int Limit = 1024;
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> Known = new(StringComparer.Ordinal);

    public static bool Verify(string password, string encoded)
    {
        var digest = Convert.ToBase64String(HMACSHA256.HashData(Key, Encoding.UTF8.GetBytes(encoded + "\n" + password)));
        if (Known.ContainsKey(digest)) return true;
        if (!Passwords.Verify(password, encoded)) return false;
        if (Known.Count >= Limit) Known.Clear();
        Known.TryAdd(digest, 0);
        return true;
    }
}
