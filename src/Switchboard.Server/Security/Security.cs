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

    /// <summary>Keys for automation (CI deploying channels, monitoring). Send as X-Api-Key.</summary>
    public List<ApiKeyOptions> ApiKeys { get; set; } = [];

    public int ScriptTimeoutSeconds { get; set; } = 5;

    public int ScriptMemoryMegabytes { get; set; } = 64;

    public int PruneIntervalMinutes { get; set; } = 60;

    /// <summary>Reload channels when files in the config directory change (git pull, config management).</summary>
    public bool WatchConfig { get; set; } = true;

    /// <summary>Mail server for e-mail alerts.</summary>
    public Switchboard.Alerts.AlertMailSettings Smtp { get; set; } = new();

    public int AlertCheckSeconds { get; set; } = 30;

    /// <summary>Encryption of message content at rest (see docs/data-protection.md).</summary>
    public EncryptionOptions Encryption { get; set; } = new();

    /// <summary>Which roles see patient fields masked in message content.</summary>
    public MaskingOptions Masking { get; set; } = new();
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

/// <summary>
/// The user list. With no users configured, an <c>admin</c> account is created on first start with a random
/// password written to <c>data/initial-admin-password.txt</c> and the log, so a fresh install is never open.
/// </summary>
public sealed class UserDirectory
{
    private readonly List<UserOptions> _users;

    public UserDirectory(IOptions<SwitchboardOptions> options, ILogger<UserDirectory> log)
    {
        _users = [.. options.Value.Users.Where(u => u.Username.Length > 0)];
        if (_users.Count > 0) return;

        var file = Path.Combine(options.Value.DataDirectory, "initial-admin.json");
        Directory.CreateDirectory(options.Value.DataDirectory);
        UserOptions admin;
        if (File.Exists(file))
        {
            admin = System.Text.Json.JsonSerializer.Deserialize<UserOptions>(File.ReadAllText(file))!;
        }
        else
        {
            var password = Passwords.Generate();
            admin = new UserOptions { Username = "admin", PasswordHash = Passwords.Hash(password), Role = Roles.Admin };
            File.WriteAllText(file, System.Text.Json.JsonSerializer.Serialize(admin));
            File.WriteAllText(Path.Combine(options.Value.DataDirectory, "initial-admin-password.txt"),
                $"username: admin\npassword: {password}\n\nConfigure Switchboard:Users and delete this file.\n");
            log.LogWarning("No users configured. Created 'admin' with password {Password} (also in {File}). Configure Switchboard:Users for production.",
                password, Path.GetFullPath(Path.Combine(options.Value.DataDirectory, "initial-admin-password.txt")));
        }
        _users.Add(admin);
    }

    public UserOptions? Authenticate(string username, string password)
    {
        var user = _users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
        // verify against a dummy hash for unknown users so response time does not reveal which usernames exist
        var ok = Passwords.Verify(password, user?.PasswordHash ?? DummyHash);
        return ok && user is not null ? user : null;
    }

    private static readonly string DummyHash = Passwords.Hash(Guid.NewGuid().ToString());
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
