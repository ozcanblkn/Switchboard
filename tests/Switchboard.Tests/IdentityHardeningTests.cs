using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Switchboard.Server.Security;

namespace Switchboard.Tests;

public sealed class IdentityHardeningTests : IDisposable
{
    private const string Password = "night shift on ward 4";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "switchboard-users-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private UserDirectory OpenDirectory(params UserOptions[] configured) =>
        new(Options.Create(new SwitchboardOptions { DataDirectory = _dir, Users = [.. configured] }), NullLogger<UserDirectory>.Instance);

    [Fact]
    public void A_change_that_cannot_be_saved_is_refused_and_not_kept_in_memory()
    {
        var users = OpenDirectory(new UserOptions { Username = "break-glass", PasswordHash = Passwords.Hash(Password), Role = Roles.Admin });
        users.Create("ward.clerk", Password, Roles.Operator);

        // A directory where the temporary file goes makes every write fail, on Windows and Linux alike. (Holding
        // users.json open without sharing, as a backup agent can, only blocks writes on Windows.)
        var temp = Path.Combine(_dir, "users.json.tmp");
        Directory.CreateDirectory(temp);
        Assert.Equal(503, Assert.Throws<UserDirectoryException>(() => users.SetDisabled("ward.clerk", true)).Status);
        Assert.Equal(503, Assert.Throws<UserDirectoryException>(() => users.SetRole("ward.clerk", Roles.Admin)).Status);
        Assert.Equal(503, Assert.Throws<UserDirectoryException>(() => users.Create("night.clerk", Password, Roles.Viewer)).Status);
        Assert.Equal(503, Assert.Throws<UserDirectoryException>(() => users.Delete("ward.clerk")).Status);
        Directory.Delete(temp);

        var clerk = users.Find("ward.clerk")!;
        Assert.False(clerk.Disabled);
        Assert.Equal(Roles.Operator, clerk.Role);
        Assert.Null(users.Find("night.clerk"));
        Assert.NotNull(users.Authenticate("ward.clerk", Password));

        // the next change that can be written does not carry the refused ones with it
        users.Create("night.clerk", Password, Roles.Viewer);
        var reloaded = OpenDirectory();
        Assert.False(reloaded.Find("ward.clerk")!.Disabled);
        Assert.Equal(Roles.Operator, reloaded.Find("ward.clerk")!.Role);
    }

    [Fact]
    public void A_configuration_user_without_a_hash_never_signs_in_with_a_stored_users_password()
    {
        OpenDirectory().Create("lab.lead", Password, Roles.Viewer);

        // a configuration entry with the same name but no usable hash shadows the stored user, with its own role
        var users = OpenDirectory(new UserOptions { Username = "lab.lead", PasswordHash = null!, Role = Roles.Admin });
        Assert.Equal(Roles.Admin, users.Find("lab.lead")!.Role);
        Assert.Null(users.Authenticate("lab.lead", Password));
    }

    [Fact]
    public void Changing_a_configuration_users_password_ends_sessions_signed_in_with_the_old_one()
    {
        string StampWith(string hash) => OpenDirectory(new UserOptions { Username = "ops", PasswordHash = hash, Role = Roles.Admin }).Find("ops")!.Stamp;
        var hash = Passwords.Hash(Password);

        // stable for an unchanged hash, so a restart does not sign everyone out
        Assert.Equal(StampWith(hash), StampWith(hash));
        Assert.NotEqual(StampWith(hash), StampWith(Passwords.Hash("a different passphrase")));
    }

    [Fact]
    public async Task An_admin_who_resets_their_own_password_stays_signed_in_and_others_do_not()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/users", new { username = "duty.admin", password = Password, role = "admin" })).StatusCode);
        var duty = await app.LoginAsync("duty.admin", Password);
        var otherDevice = await app.LoginAsync("duty.admin", Password);

        Assert.Equal(HttpStatusCode.OK, (await duty.PostAsJsonAsync("/api/users/duty.admin/password", new { password = "the replacement passphrase" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await duty.GetAsync("/api/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await otherDevice.GetAsync("/api/users")).StatusCode);
    }

    [Fact]
    public async Task Guessing_the_current_password_is_rate_limited_like_sign_in()
    {
        using var app = new SwitchboardApp();
        var admin = await app.LoginAsync();
        await admin.PostAsJsonAsync("/api/users", new { username = "ward.nurse", password = Password, role = "viewer" });
        var nurse = await app.LoginAsync("ward.nurse", Password);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 12; i++)
            statuses.Add((await nurse.PostAsJsonAsync("/api/auth/password", new { currentPassword = $"guess number {i}", newPassword = "not going to happen" })).StatusCode);
        Assert.Contains(HttpStatusCode.BadRequest, statuses);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
    }
}
