using System.Net;
using System.Net.Http.Json;
using MeshCore.Api.Auth;
using MeshCore.Contracts;
using MeshCore.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging.Abstractions;

namespace MeshCore.Api.Tests;

/// <summary>The users in the database and the one-time move from <c>appsettings.auth.json</c> (KUBERNETES-PLAN K-01).</summary>
public sealed class UsersInDatabaseTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "mcc-tests", "users-" + Guid.NewGuid().ToString("N"));

    public UsersInDatabaseTests() => Directory.CreateDirectory(_dataDir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dataDir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string FilePath => Path.Combine(_dataDir, UsersFile.FileName);

    private static UserAccount User(string name, string password, UserRole role = UserRole.User) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        Username = name,
        PasswordHash = new PasswordHasher<UserAccount>().HashPassword(null!, password),
        Role = role,
        SecurityStamp = UserAccount.NewStamp(),
        CreatedUtc = DateTimeOffset.FromUnixTimeMilliseconds(1_765_000_000_000),
        LastLoginUtc = DateTimeOffset.FromUnixTimeMilliseconds(1_765_100_000_000),
        FailedLogins = 2,
    };

    private static async Task WriteFileAsync(string path, AuthDocument document)
    {
        using var store = new JsonUserStore(path);
        await store.UpdateAsync(_ => (document, true));
    }

    [Fact]
    public async Task The_users_file_moves_into_the_database_once_and_is_kept_renamed()
    {
        await using var db = await TestDb.CreateAsync();
        using var store = new DatabaseUserStore(new AuthTables(db));
        var users = new[] { User("anna", "first password 1", UserRole.Admin), User("bert", "second password 2") };
        await WriteFileAsync(FilePath, new AuthDocument { Users = users, JwtKeyProtected = "CfDJ8-old-key" });

        await UsersFile.MoveAsync(_dataDir, store, NullLogger.Instance);

        Assert.False(File.Exists(FilePath));
        Assert.True(File.Exists(FilePath + UsersFile.MovedSuffix));
        var stored = await new DatabaseUserStore(new AuthTables(db)).ReadAsync();
        Assert.Equal(users.Select(u => u.Id).Order(), stored.Users.Select(u => u.Id).Order());
        Assert.Equal("CfDJ8-old-key", stored.JwtKeyProtected); // tokens signed before the move stay valid
        var anna = stored.Users.Single(u => u.Username == "anna");
        Assert.Equal(users[0], anna); // every field, times included

        // Started again: nothing to move, nothing changes.
        await UsersFile.MoveAsync(_dataDir, store, NullLogger.Instance);
        Assert.Equal(2, (await store.ReadStoredAsync()).Users.Count);
    }

    [Fact]
    public async Task A_users_file_is_left_alone_when_the_database_already_has_users()
    {
        await using var db = await TestDb.CreateAsync();
        using var store = new DatabaseUserStore(new AuthTables(db));
        var existing = User("carl", "third password 3", UserRole.Admin);
        await store.UpdateAsync(doc => (doc with { Users = [existing] }, true));
        await WriteFileAsync(FilePath, new AuthDocument { Users = [User("anna", "first password 1")] });

        await UsersFile.MoveAsync(_dataDir, store, NullLogger.Instance);

        Assert.True(File.Exists(FilePath));
        Assert.Equal("carl", Assert.Single((await store.ReadStoredAsync()).Users).Username);
    }

    [Fact]
    public async Task An_earlier_backup_isnt_overwritten()
    {
        await using var db = await TestDb.CreateAsync();
        using var store = new DatabaseUserStore(new AuthTables(db));
        await File.WriteAllTextAsync(FilePath + UsersFile.MovedSuffix, "older backup");
        await WriteFileAsync(FilePath, new AuthDocument { Users = [User("anna", "first password 1")] });

        await UsersFile.MoveAsync(_dataDir, store, NullLogger.Instance);

        Assert.Equal("older backup", await File.ReadAllTextAsync(FilePath + UsersFile.MovedSuffix));
        Assert.Single(Directory.GetFiles(_dataDir, UsersFile.FileName + UsersFile.MovedSuffix + "-*"));
        Assert.False(File.Exists(FilePath));
    }

    [Fact]
    public async Task A_users_file_that_cant_be_read_stops_the_start_with_its_path()
    {
        await File.WriteAllTextAsync(FilePath, "{ \"Auth\": { \"Users\": [ { \"id\": ");

        var ex = Assert.Throws<global::MeshCore.Hosting.SettingsException>(() => UsersFile.Read(_dataDir));

        Assert.Contains(FilePath, ex.Message, StringComparison.Ordinal);
        Assert.Contains("can't be read", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_users_file_with_a_name_twice_stops_the_start()
    {
        await WriteFileAsync(FilePath, new AuthDocument { Users = [User("anna", "first password 1"), User("ANNA", "second password 2")] });

        var ex = Assert.Throws<global::MeshCore.Hosting.SettingsException>(() => UsersFile.Read(_dataDir));

        Assert.Contains("more than once", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void No_users_file_is_nothing_to_move() => Assert.Null(UsersFile.Read(_dataDir));

    [Fact]
    public async Task Saves_change_only_what_changed_and_remove_deleted_users()
    {
        await using var db = await TestDb.CreateAsync();
        using var store = new DatabaseUserStore(new AuthTables(db));
        var anna = User("anna", "first password 1");
        var bert = User("bert", "second password 2");
        await store.UpdateAsync(doc => (doc with { Users = [anna, bert], JwtKeyProtected = "key-1" }, true));

        await store.UpdateAsync(doc => (doc with { Users = [anna with { FailedLogins = 5, LockoutEndUtc = anna.CreatedUtc }], JwtKeyProtected = null }, true));

        var stored = await new DatabaseUserStore(new AuthTables(db)).ReadAsync();
        var only = Assert.Single(stored.Users);
        Assert.Equal(5, only.FailedLogins);
        Assert.Equal(anna.CreatedUtc, only.LockoutEndUtc);
        Assert.Null(stored.JwtKeyProtected);
    }

    [Fact]
    public async Task A_name_that_differs_only_in_case_is_refused_by_the_database_too()
    {
        await using var db = await TestDb.CreateAsync();
        var tables = new AuthTables(db);
        await tables.SaveAsync(DatabaseUserStore.ToRows(new AuthDocument { Users = [User("anna", "first password 1")] }));

        var both = DatabaseUserStore.ToRows(new AuthDocument
        {
            Users = [.. DatabaseUserStore.ToDocument(await tables.ReadAsync()).Users, User("Anna", "second password 2")],
        });

        await Assert.ThrowsAnyAsync<Exception>(() => tables.SaveAsync(both));
        Assert.Single((await tables.ReadAsync()).Users); // the whole save rolled back
    }

    [Fact]
    public async Task A_token_key_from_another_computer_is_replaced()
    {
        await using var db = await TestDb.CreateAsync();
        using var store = new DatabaseUserStore(new AuthTables(db));
        var elsewhere = new EphemeralDataProtectionProvider().CreateProtector("MeshCore.Auth.JwtSigningKey.v1").Protect("c29tZSBrZXk=");
        await store.UpdateAsync(doc => (doc with { JwtKeyProtected = elsewhere }, true));
        var keys = new JwtKeyProvider(store, new EphemeralDataProtectionProvider());

        await keys.InitializeAsync();

        Assert.True(keys.Replaced);
        Assert.NotEqual(elsewhere, (await store.ReadStoredAsync()).JwtKeyProtected);
        Assert.Equal(64, keys.SigningKey.KeySize / 8);
    }

    [Fact]
    public async Task The_api_moves_the_users_file_on_start_and_its_users_can_sign_in()
    {
        using var app = new ApiFactory();
        Directory.CreateDirectory(app.DataDirectory);
        await WriteFileAsync(Path.Combine(app.DataDirectory, UsersFile.FileName),
            new AuthDocument { Users = [User("anna", "first password 1", UserRole.Admin)] });

        var anna = await app.SignInAsync("anna", "first password 1");
        var setup = await app.CreateClient().PostAsJsonAsync("/api/v1/auth/setup", new { username = "intruder", password = "intruder password 9" });

        Assert.Equal(HttpStatusCode.OK, (await anna.GetAsync("/api/v1/users")).StatusCode); // still an Admin
        Assert.NotEqual(HttpStatusCode.OK, setup.StatusCode); // the users came over: no first-run setup
        Assert.True(File.Exists(Path.Combine(app.DataDirectory, UsersFile.FileName + UsersFile.MovedSuffix)));
        Assert.False(File.Exists(Path.Combine(app.DataDirectory, UsersFile.FileName)));
    }
}
