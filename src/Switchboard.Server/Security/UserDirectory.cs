using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace Switchboard.Server.Security;

/// <summary>A user as the API shows it. The password hash never leaves <see cref="UserDirectory"/>.</summary>
public sealed record UserAccount(
    string Username,
    string Role,
    bool Disabled,
    bool Managed,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt)
{
    /// <summary>Changes when the password is reset or the account is disabled, which ends every session issued before.</summary>
    [JsonIgnore]
    public string Stamp { get; init; } = "";
}

/// <summary>A user change that breaks a rule. <see cref="Status"/> is the HTTP status the API answers with.</summary>
public sealed class UserDirectoryException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

/// <summary>
/// Two kinds of accounts. Users from <c>Switchboard:Users</c> in the configuration are read-only bootstrap accounts:
/// they always exist, so a broken <c>users.json</c> can never lock everyone out. Users created in the console or
/// API live in <c>data/users.json</c>, hashed with <see cref="Passwords"/> and written atomically.
/// With no users anywhere, an <c>admin</c> is created in <c>users.json</c>, so a fresh install is never open. Its password
/// is <c>Switchboard:InitialAdminPassword</c> when that is set, otherwise a random one written to
/// <c>data/initial-admin-password.txt</c> and the log. The file goes away once that admin's password is changed.
/// </summary>
public sealed partial class UserDirectory
{
    public const int MinimumPasswordLength = 12;
    private static readonly string[] AllRoles = [Roles.Viewer, Roles.Operator, Roles.Admin];
    private static readonly string DummyHash = Passwords.Hash(Guid.NewGuid().ToString());
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly List<UserOptions> _bootstrap;
    private readonly List<StoredUser> _managed;
    private readonly string _file;
    private readonly string _initialPasswordFile;
    private readonly Lock _lock = new();
    private readonly bool _unreadable;
    private readonly ILogger<UserDirectory> _log;

    public UserDirectory(IOptions<SwitchboardOptions> options, ILogger<UserDirectory> log)
    {
        _log = log;
        var dataDirectory = options.Value.DataDirectory;
        Directory.CreateDirectory(dataDirectory);
        _file = Path.Combine(dataDirectory, "users.json");
        _initialPasswordFile = Path.Combine(dataDirectory, "initial-admin-password.txt");
        _bootstrap = [.. options.Value.Users.Where(u => u.Username.Length > 0)];
        _managed = [];
        try
        {
            if (File.Exists(_file)) _managed = JsonSerializer.Deserialize<UserFile>(File.ReadAllText(_file), Json)?.Users ?? [];
        }
        catch (JsonException ex)
        {
            // start anyway so configuration users can sign in, but never write over a file someone may still repair
            _unreadable = true;
            log.LogError(ex, "Could not read {File}. Only users from Switchboard:Users can sign in, and user changes are refused, until it is fixed.", _file);
        }

        // installs from before users.json kept their generated admin here; it stays a bootstrap account
        var legacyAdmin = Path.Combine(dataDirectory, "initial-admin.json");
        if (_bootstrap.Count == 0 && File.Exists(legacyAdmin))
            _bootstrap.Add(JsonSerializer.Deserialize<UserOptions>(File.ReadAllText(legacyAdmin))!);

        if (_bootstrap.Count > 0 || _managed.Count > 0 || _unreadable) return;
        var configured = options.Value.InitialAdminPassword;
        if (!string.IsNullOrEmpty(configured) && configured.Length < MinimumPasswordLength)
        {
            log.LogError("Switchboard:InitialAdminPassword is shorter than {Length} characters and is ignored; a random password is generated instead.", MinimumPasswordLength);
            configured = null;
        }
        var password = string.IsNullOrEmpty(configured) ? Passwords.Generate() : configured;
        var now = DateTimeOffset.UtcNow;
        _managed.Add(new StoredUser { Username = "admin", PasswordHash = Passwords.Hash(password), Role = Roles.Admin, Stamp = NewStamp(), CreatedAt = now, UpdatedAt = now });
        Save();
        if (configured is not null)
        {
            log.LogWarning("No users configured. Created 'admin' with the password from Switchboard:InitialAdminPassword. Change it after the first sign-in.");
            return;
        }
        File.WriteAllText(_initialPasswordFile, $"username: admin\npassword: {password}\n\nSign in and change the password under Your account. This file is deleted when you do.\n");
        log.LogWarning("No users configured. Created 'admin' with password {Password} (also in {File}). Change it after the first sign-in.",
            password, Path.GetFullPath(_initialPasswordFile));
    }

    /// <summary>The generated admin password is still the one in <c>data/initial-admin-password.txt</c>: the sign-in page says where to find it.</summary>
    public bool InitialPasswordPending => File.Exists(_initialPasswordFile);

    /// <summary>Once the generated admin has a new password, or is gone, the file only holds a stale secret.</summary>
    private void RetireInitialPassword(string username)
    {
        if (!string.Equals(username, "admin", StringComparison.OrdinalIgnoreCase) || !File.Exists(_initialPasswordFile)) return;
        try { File.Delete(_initialPasswordFile); }
        catch (IOException ex) { _log.LogWarning(ex, "Could not delete {File}; delete it by hand.", _initialPasswordFile); }
        catch (UnauthorizedAccessException ex) { _log.LogWarning(ex, "Could not delete {File}; delete it by hand.", _initialPasswordFile); }
    }

    public UserAccount? Authenticate(string username, string password)
    {
        string? hash;
        UserAccount? account;
        lock (_lock)
        {
            // take the hash from the account that is returned: a configuration user shadows a stored one with the same name
            var bootstrap = FindBootstrap(username);
            hash = bootstrap is not null ? bootstrap.PasswordHash : FindManaged(username)?.PasswordHash;
            account = FindAccount(username);
        }
        // verify outside the lock (it takes a while on purpose), and against a dummy hash for unknown users so
        // response time does not reveal which usernames exist
        var ok = Passwords.Verify(password ?? "", hash ?? DummyHash);
        return ok && account is { Disabled: false } ? account : null;
    }

    public UserAccount? Find(string username)
    {
        lock (_lock) return FindAccount(username);
    }

    public IReadOnlyList<UserAccount> List()
    {
        lock (_lock)
            return [.. _bootstrap.Select(ToAccount).Concat(_managed.Select(ToAccount)).OrderBy(u => u.Username, StringComparer.OrdinalIgnoreCase)];
    }

    // Hashing and verifying a password take a noticeable fraction of a second on purpose. They run outside the lock,
    // because every request that carries a session cookie takes the lock to look its user up.

    public UserAccount Create(string username, string password, string role)
    {
        RequireWritable();
        if (!UsernamePattern().IsMatch(username ?? ""))
            throw new UserDirectoryException(400, "Use 1 to 64 letters, digits, dots, dashes, underscores or @ for the username.");
        RequireRole(role);
        RequirePassword(password);
        var hash = Passwords.Hash(password);
        lock (_lock)
        {
            if (FindAccount(username!) is not null) throw new UserDirectoryException(409, $"A user named '{username}' already exists.");
            var now = DateTimeOffset.UtcNow;
            var user = new StoredUser { Username = username!, PasswordHash = hash, Role = role, Stamp = NewStamp(), CreatedAt = now, UpdatedAt = now };
            _managed.Add(user);
            Save(undo: () => _managed.Remove(user));
            return ToAccount(user);
        }
    }

    public UserAccount SetRole(string username, string role)
    {
        lock (_lock)
        {
            RequireRole(role);
            var user = Editable(username);
            if (user.Role == Roles.Admin && role != Roles.Admin) RequireAnotherAdmin(user);
            return Update(user, u => u.Role = role);
        }
    }

    public UserAccount SetDisabled(string username, bool disabled)
    {
        lock (_lock)
        {
            var user = Editable(username);
            if (disabled && user.Role == Roles.Admin) RequireAnotherAdmin(user);
            return Update(user, u =>
            {
                u.Disabled = disabled;
                if (disabled) u.Stamp = NewStamp();
            });
        }
    }

    public UserAccount ResetPassword(string username, string password)
    {
        RequirePassword(password);
        var hash = Passwords.Hash(password);
        UserAccount account;
        lock (_lock)
        {
            account = Update(Editable(username), u =>
            {
                u.PasswordHash = hash;
                u.Stamp = NewStamp();
            });
        }
        RetireInitialPassword(username);
        return account;
    }

    public UserAccount ChangeOwnPassword(string username, string currentPassword, string newPassword)
    {
        string oldHash;
        lock (_lock) oldHash = Editable(username).PasswordHash;
        if (!Passwords.Verify(currentPassword ?? "", oldHash)) throw new UserDirectoryException(400, "The current password is wrong.");
        RequirePassword(newPassword);
        var hash = Passwords.Hash(newPassword);
        lock (_lock)
        {
            var user = Editable(username);
            // the current password was checked against the hash read above; a reset since then must not be undone
            if (user.PasswordHash != oldHash) throw new UserDirectoryException(409, "Your password was changed meanwhile. Sign in again and retry.");
            var account = Update(user, u =>
            {
                u.PasswordHash = hash;
                u.Stamp = NewStamp();
            });
            RetireInitialPassword(username);
            return account;
        }
    }

    public void Delete(string username)
    {
        lock (_lock)
        {
            var user = Editable(username);
            if (user.Role == Roles.Admin) RequireAnotherAdmin(user);
            var index = _managed.IndexOf(user);
            _managed.RemoveAt(index);
            Save(undo: () => _managed.Insert(index, user));
        }
        RetireInitialPassword(username);
    }

    public static bool IsRole(string? role) => AllRoles.Contains(role);

    private void RequireWritable()
    {
        if (_unreadable) throw new UserDirectoryException(503, "data/users.json could not be read when the server started. Fix or remove it and restart the server.");
    }

    private StoredUser Editable(string username)
    {
        RequireWritable();
        if (FindBootstrap(username) is not null)
            throw new UserDirectoryException(409, $"'{username}' is defined in the server configuration (Switchboard:Users). Change it there.");
        return FindManaged(username) ?? throw new UserDirectoryException(404, $"There is no user named '{username}'.");
    }

    private UserAccount Update(StoredUser user, Action<StoredUser> change)
    {
        var before = user.Copy();
        change(user);
        user.UpdatedAt = DateTimeOffset.UtcNow;
        Save(undo: () => user.Restore(before));
        return ToAccount(user);
    }

    /// <summary>Bootstrap admins count: they cannot be disabled, so with one configured the rule always holds.</summary>
    private void RequireAnotherAdmin(StoredUser changing)
    {
        var others = _bootstrap.Count(b => b.Role == Roles.Admin) + _managed.Count(m => m != changing && m.Role == Roles.Admin && !m.Disabled);
        if (others == 0) throw new UserDirectoryException(409, "Switchboard needs at least one enabled admin. Make another user an admin first.");
    }

    private static void RequireRole(string role)
    {
        if (!IsRole(role)) throw new UserDirectoryException(400, "The role must be viewer, operator or admin.");
    }

    private static void RequirePassword(string password)
    {
        if (password is null || password.Length < MinimumPasswordLength)
            throw new UserDirectoryException(400, $"Use at least {MinimumPasswordLength} characters for the password.");
        if (password.Length > 256) throw new UserDirectoryException(400, "Use at most 256 characters for the password.");
    }

    private UserOptions? FindBootstrap(string username) =>
        _bootstrap.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

    private StoredUser? FindManaged(string username) =>
        _managed.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));

    private UserAccount? FindAccount(string username) =>
        FindBootstrap(username) is { } b ? ToAccount(b) : FindManaged(username) is { } m ? ToAccount(m) : null;

    /// <summary>A configuration user's stamp follows its password hash, so changing the password in the configuration
    /// ends the sessions that were signed in with the old one.</summary>
    private static UserAccount ToAccount(UserOptions u) => new(u.Username, u.Role, false, false, null, null)
    {
        Stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(u.PasswordHash ?? "")))[..24],
    };

    private static UserAccount ToAccount(StoredUser u) => new(u.Username, u.Role, u.Disabled, true, u.CreatedAt, u.UpdatedAt) { Stamp = u.Stamp };

    private static string NewStamp() => Convert.ToHexString(RandomNumberGenerator.GetBytes(12));

    /// <summary>
    /// Writes to a temporary file and moves it over the old one, so a crash mid-write never leaves half a user list.
    /// When the file cannot be written, <paramref name="undo"/> puts the list back: the change is refused rather than
    /// living on in memory until some unrelated change writes it.
    /// </summary>
    private void Save(Action? undo = null)
    {
        var temp = _file + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(new UserFile { Users = _managed }, Json));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            undo?.Invoke();
            _log.LogError(ex, "Could not write {File}", _file);
            throw new UserDirectoryException(503, "The user list could not be saved. Check that the data folder is writable and try again.");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._@-]{0,63}$")]
    private static partial Regex UsernamePattern();

    private sealed class UserFile
    {
        public int Version { get; set; } = 1;
        public List<StoredUser> Users { get; set; } = [];
    }

    private sealed class StoredUser
    {
        public string Username { get; set; } = "";
        public string PasswordHash { get; set; } = "";
        public string Role { get; set; } = Roles.Viewer;
        public bool Disabled { get; set; }
        public string Stamp { get; set; } = "";
        public DateTimeOffset CreatedAt { get; set; }
        public DateTimeOffset UpdatedAt { get; set; }

        public StoredUser Copy() => (StoredUser)MemberwiseClone();

        public void Restore(StoredUser copy)
        {
            PasswordHash = copy.PasswordHash;
            Role = copy.Role;
            Disabled = copy.Disabled;
            Stamp = copy.Stamp;
            UpdatedAt = copy.UpdatedAt;
        }
    }
}
