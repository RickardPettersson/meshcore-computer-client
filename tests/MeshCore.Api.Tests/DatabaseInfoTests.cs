using System.Net.Http.Json;
using System.Security.Cryptography;
using MeshCore.Api.Hosting;
using MeshCore.Data;
using MeshCore.Data.MySql;
using MeshCore.Data.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Api.Tests;

/// <summary>
/// Phase 12, task D-06: <c>--self-check</c> looks at the configured database without changing it, and the device answer
/// tells Admins which database the API uses.
/// </summary>
public sealed class DatabaseInfoTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mcc-dbinfo-" + Guid.NewGuid().ToString("n"));

    public DatabaseInfoTests() => Directory.CreateDirectory(_folder);

    private string DatabaseFile => Path.Combine(_folder, DatabaseSettings.DefaultFileName);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // a file still held on Windows: the temp folder is cleaned up later
        }
    }

    private static async Task<(int Exit, string Output)> SelfCheckAsync(string dataDirectory, params string[] args)
    {
        using var output = new StringWriter();
        var exit = await SelfCheck.RunAsync([SelfCheck.Argument, .. args, $"--MeshCore:DataDirectory={dataDirectory}"], output);
        return (exit, output.ToString());
    }

    /// <summary>The API's database, up to date, where the API keeps it by default.</summary>
    private async Task<DbContextOptions<MeshDbContext>> MakeDatabaseAsync()
    {
        var options = new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite($"Data Source={DatabaseFile};Pooling=False").Options;
        await using var db = new MeshDbContext(options);
        await db.Database.MigrateAsync();
        return options;
    }

    [Fact]
    public async Task Self_check_passes_before_the_database_exists_and_makes_nothing()
    {
        var data = Path.Combine(_folder, "not-yet");

        var (exit, output) = await SelfCheckAsync(data);

        Assert.Equal(0, exit);
        Assert.Contains($"Database: SQLite ({Path.Combine(data, DatabaseSettings.DefaultFileName)}): not made yet, the API makes it on start", output, StringComparison.Ordinal);
        Assert.Contains("Self-check passed.", output, StringComparison.Ordinal);
        Assert.False(Directory.Exists(data)); // not even the data folder
    }

    [Fact]
    public async Task Self_check_reaches_an_up_to_date_database_and_leaves_it_as_it_was()
    {
        await MakeDatabaseAsync();
        var before = SHA256.HashData(await File.ReadAllBytesAsync(DatabaseFile));

        var (exit, output) = await SelfCheckAsync(_folder);

        Assert.Equal(0, exit);
        Assert.Matches(@"Database: SQLite 3\.\d+\.\d+ \(.+\): reached, up to date", output);
        SqliteConnection.ClearAllPools();
        Assert.Equal(before, SHA256.HashData(await File.ReadAllBytesAsync(DatabaseFile)));
    }

    [Fact]
    public async Task Self_check_says_which_schema_changes_the_api_will_make()
    {
        var options = await MakeDatabaseAsync();
        await using (var db = new MeshDbContext(options))
        {
            var last = db.Database.GetMigrations().Last();
            await db.Database.ExecuteSqlAsync($"DELETE FROM __EFMigrationsHistory WHERE MigrationId = {last}");
        }

        var (exit, output) = await SelfCheckAsync(_folder);

        Assert.Equal(0, exit);
        Assert.Contains("reached, 1 schema changes to make, the API makes them on start", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_check_fails_on_a_database_a_newer_version_has_used()
    {
        var options = await MakeDatabaseAsync();
        await using (var db = new MeshDbContext(options))
        {
            await db.Database.ExecuteSqlRawAsync("INSERT INTO __EFMigrationsHistory (MigrationId, ProductVersion) VALUES ('29990101000000_FromTheFuture', '99.0.0')");
        }

        var (exit, output) = await SelfCheckAsync(_folder);

        Assert.Equal(1, exit);
        Assert.Contains("Database: FAILED: SQLite", output, StringComparison.Ordinal);
        Assert.Contains("used by a newer version of MeshCore (1 schema changes this version doesn't know)", output, StringComparison.Ordinal);
        Assert.Contains("Self-check FAILED.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_check_fails_clearly_when_mysql_cant_be_reached()
    {
        // Nothing listens on port 1 of this computer.
        var (exit, output) = await SelfCheckAsync(_folder, "--Database:Provider=MySql",
            "--Database:ConnectionString=Server=127.0.0.1;Port=1;Database=meshcore;User=meshcore;Connect Timeout=5");

        Assert.Equal(1, exit);
        Assert.Contains("Database: FAILED: can't reach MySQL (127.0.0.1:1, database meshcore, user meshcore): no connection to 127.0.0.1:1: ", output, StringComparison.Ordinal);
        Assert.Contains("firewall", output, StringComparison.Ordinal);
        Assert.DoesNotContain("canceled", output, StringComparison.OrdinalIgnoreCase); // Oracle's own words, which say nothing
        Assert.Contains("SQLite: version", output, StringComparison.Ordinal); // the other checks still ran
    }

    [Fact]
    public async Task Self_check_fails_clearly_when_the_password_cant_be_decrypted_here()
    {
        var (exit, output) = await SelfCheckAsync(_folder, "--Database:Provider=MySql",
            "--Database:ConnectionString=Server=127.0.0.1;Database=meshcore;User=meshcore", "--Database:Password=enc:v1:not-from-this-computer");

        Assert.Equal(1, exit);
        Assert.Contains("Database: FAILED: Database:Password can't be decrypted here. Run the self-check as the user the API runs as", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_check_fails_clearly_on_a_wrong_setting()
    {
        var (exit, output) = await SelfCheckAsync(_folder, "--Database:Provider=Oracle");

        Assert.Equal(1, exit);
        Assert.Contains("Database: FAILED: Database:Provider \"Oracle\" isn't a database this version supports.", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Self_check_reaches_mysql()
    {
        if (!TestMySql.Enabled)
        {
            return; // the CI MySQL job runs it
        }
        var (connectionString, password) = TestMySql.NewDatabase();
        try
        {
            string[] settings = ["--Database:Provider=MySql", $"--Database:ConnectionString={connectionString}", .. password is null ? Array.Empty<string>() : [$"--Database:Password={password}"]];
            var (exitBefore, before) = await SelfCheckAsync(_folder, settings);
            var options = new DbContextOptionsBuilder<MeshDbContext>().UseMeshMySql(TestMySql.Connect(connectionString, password)).Options;
            await using (var db = new MeshDbContext(options))
            {
                await db.Database.MigrateAsync();
            }

            var (exit, output) = await SelfCheckAsync(_folder, settings);

            Assert.Equal(0, exitBefore);
            Assert.Contains("Database: MySQL (", before, StringComparison.Ordinal);
            Assert.Contains("not made yet, the API makes it on start", before, StringComparison.Ordinal);
            Assert.Equal(0, exit);
            Assert.Matches(@"Database: MySQL 8\.\S+ \(.+\): reached, up to date", output);
            if (password is not null)
            {
                Assert.DoesNotContain(password, before + output, StringComparison.Ordinal);
            }
        }
        finally
        {
            TestMySql.Drop(connectionString, password);
        }
    }

    [Fact]
    public async Task Admins_see_the_database_in_the_device_answer_and_users_dont()
    {
        using var app = new ApiFactory();
        var admin = await app.AdminClientAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new { username = "viewer", temporaryPassword = "temporary pass 1", role = "User" });
        var user = await app.SignInAsync("viewer", "temporary pass 1");
        var changed = await user.PostAsJsonAsync("/api/v1/auth/change-password", new { currentPassword = "temporary pass 1", newPassword = "my own secret pw" });
        changed.EnsureSuccessStatusCode();
        await ApiFactory.AuthorizeAsync(user, changed);

        var database = (await admin.GetFromJsonAsync<DeviceResponse>("/api/v1/device", ApiFactory.Json))!.Database!;
        var forUser = await user.GetFromJsonAsync<DeviceResponse>("/api/v1/device", ApiFactory.Json);

        if (TestMySql.Enabled)
        {
            Assert.Equal("MySQL", database.Name);
            Assert.Matches(@"^8\.", database.Version);
            Assert.Matches(@"^\S+:\d+, database mcc_test_\w+, user \S+$", database.Location);
        }
        else
        {
            Assert.Equal("SQLite", database.Name);
            Assert.Matches(@"^3\.\d+\.\d+$", database.Version);
            Assert.Equal(Path.Combine(app.DataDirectory, DatabaseSettings.DefaultFileName), database.Location);
        }
        Assert.Null(forUser!.Database);
    }
}
