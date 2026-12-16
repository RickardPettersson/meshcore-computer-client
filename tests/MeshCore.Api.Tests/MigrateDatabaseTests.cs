using System.Text.Json.Nodes;
using MeshCore.Api.Hosting;
using MeshCore.Data;
using MeshCore.Data.Sqlite;
using MeshCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;

namespace MeshCore.Api.Tests;

/// <summary>
/// <c>MeshCore.Api migrate-database</c> (D-05). The copy goes to MySQL when <c>MESHCORE_TEST_MYSQL</c> is set (the CI
/// MySQL job), otherwise to a second SQLite file; the source is always a SQLite file, as on an install.
/// </summary>
public sealed class MigrateDatabaseTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "mcc-migrate-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string ConnectionString, string? Password)> _mysql = [];

    public MigrateDatabaseTests() => Directory.CreateDirectory(_folder);

    private string Data => Path.Combine(_folder, "data");

    private string SourceFile => Path.Combine(_folder, "source.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        foreach (var (connection, password) in _mysql)
        {
            TestMySql.Drop(connection, password);
        }
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // still open on Windows for a moment; it's in %TEMP%
        }
    }

    /// <summary>A SQLite file like an install's, with something in every table (the parity test's work).</summary>
    private async Task<FileDb> MakeSourceAsync()
    {
        var db = new FileDb(SourceFile);
        await using (var ctx = db.CreateDbContext())
        {
            await ctx.Database.MigrateAsync();
        }
        await DatabaseParityTests.FillAsync(new MeshStore(db, new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_762_000_000))), new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_762_000_000)));
        // The users and the token key are in the database since 2.4 (K-01), so they're copied too.
        await new AuthTables(db).SaveAsync(new AuthRows(
        [
            new UserEntity { Id = "u1", Username = "anna", NormalizedUsername = "ANNA", PasswordHash = "AQAAAA-1", Role = Contracts.UserRole.Admin, Enabled = true,
                SecurityStamp = "s1", CreatedUtc = DateTimeOffset.FromUnixTimeSeconds(1_762_000_000), LastLoginUtc = DateTimeOffset.FromUnixTimeSeconds(1_762_000_100) },
            new UserEntity { Id = "u2", Username = "bert", NormalizedUsername = "BERT", PasswordHash = "AQAAAA-2", MustChangePassword = true,
                SecurityStamp = "s2", CreatedUtc = DateTimeOffset.FromUnixTimeSeconds(1_762_000_200), FailedLogins = 3 },
        ], new Dictionary<string, string> { ["JwtSigningKey"] = "CfDJ8-key" }));
        return db;
    }

    /// <summary>The target: a new MySQL database with <c>MESHCORE_TEST_MYSQL</c>, else a new SQLite file.</summary>
    private (string[] Args, string Input, DatabaseSettings Settings) Target(string name = "target.db")
    {
        if (TestMySql.Enabled)
        {
            var mysql = TestMySql.NewDatabase();
            _mysql.Add(mysql);
            var settings = DatabaseSettings.Read("MySql", mysql.ConnectionString, null, mysql.Password, Data, MeshDatabases.All);
            return (["--to", "MySql", "--connection", mysql.ConnectionString, .. mysql.Password is null ? Array.Empty<string>() : ["--password-stdin"]],
                mysql.Password is null ? "" : mysql.Password + "\n", settings);
        }
        var file = $"Data Source={Path.Combine(_folder, name)}";
        return (["--to", "Sqlite", "--connection", file], "", DatabaseSettings.Read("Sqlite", file, null, null, Data, MeshDatabases.All));
    }

    private async Task<(int Exit, string Output, string Error)> RunAsync(string input, bool interactive, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await MigrateDatabaseCommand.RunAsync(
            ["migrate-database", "--from", "Sqlite", "--from-connection", $"Data Source={SourceFile}", .. args, $"--MeshCore:DataDirectory={Data}"],
            new StringReader(input), output, error, interactive);
        return (exit, output.ToString(), error.ToString());
    }

    private static async Task<IReadOnlyList<TableSummary>> SummarizeAsync(DatabaseSettings settings)
    {
        await using var end = await settings.Database.OpenForCopyAsync(settings, asSource: false, CancellationToken.None);
        return await DatabaseCopy.SummarizeAsync(end);
    }

    [Fact]
    public async Task Copies_every_row_with_its_id_and_checks_it()
    {
        await MakeSourceAsync();
        var source = DatabaseSettings.Read("Sqlite", $"Data Source={SourceFile}", null, null, Data, MeshDatabases.All);
        var target = Target();
        var sourceBytes = await File.ReadAllBytesAsync(SourceFile);

        var (exit, output, error) = await RunAsync(target.Input, interactive: false, target.Args);

        Assert.True(exit == 0, error);
        Assert.Contains("Messages: 9 / 9", output, StringComparison.Ordinal);
        Assert.Contains("Users: 2 / 2", output, StringComparison.Ordinal);
        Assert.Contains("Checked: every table has the same rows", output, StringComparison.Ordinal);
        Assert.Contains("Database:Provider = " + target.Settings.Provider, output, StringComparison.Ordinal);
        // Without --switch, said plainly: the API carries on with its old database (D-08).
        Assert.Contains("Not switched: the API's settings weren't changed, so it still uses the database set there.", output, StringComparison.Ordinal);
        Assert.Contains("--force --switch", output, StringComparison.Ordinal);
        Assert.Equal(await SummarizeAsync(source), await SummarizeAsync(target.Settings));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(SourceFile)); // the source is never changed
    }

    [Fact]
    public async Task New_rows_in_the_copy_get_ids_after_the_copied_ones()
    {
        await MakeSourceAsync();
        var target = Target();
        Assert.Equal(0, (await RunAsync(target.Input, interactive: false, target.Args)).Exit);
        var highest = (await SummarizeAsync(target.Settings)).Single(t => t.Table == "Messages").HighestId!.Value;

        var factory = new SettingsDb(target.Settings);
        var row = await new MeshStore(factory).SaveOutgoingAsync(MessageKind.Channel, null, 0, "me", "after the copy", "u1");

        Assert.Equal(highest + 1, row.Id);
    }

    [Fact]
    public async Task A_round_trip_back_to_sqlite_is_identical()
    {
        await MakeSourceAsync();
        var middle = Target("middle.db");
        Assert.Equal(0, (await RunAsync(middle.Input, interactive: false, middle.Args)).Exit);

        // Back: from the middle database to a new SQLite file.
        var back = Path.Combine(_folder, "back.db");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var fromArgs = middle.Settings.Provider == DatabaseProvider.MySql
            ? new[] { "--from", "MySql", "--from-connection", middle.Settings.ConnectionString, "--from-password-stdin" }
            : ["--from", "Sqlite", "--from-connection", middle.Settings.ConnectionString];
        var exit = await MigrateDatabaseCommand.RunAsync(
            ["migrate-database", "--to", "Sqlite", "--connection", $"Data Source={back}", .. fromArgs, $"--MeshCore:DataDirectory={Data}"],
            new StringReader(middle.Settings.Password is null ? "" : middle.Settings.Password + "\n"), output, error, interactive: false);

        Assert.True(exit == 0, error.ToString());
        var original = await SummarizeAsync(DatabaseSettings.Read("Sqlite", $"Data Source={SourceFile}", null, null, Data, MeshDatabases.All));
        Assert.Equal(original, await SummarizeAsync(DatabaseSettings.Read("Sqlite", $"Data Source={back}", null, null, Data, MeshDatabases.All)));
    }

    [Fact]
    public async Task A_target_with_data_is_refused_and_force_twice_replaces_it_keeping_the_old_file()
    {
        await MakeSourceAsync();
        var target = Target();
        Assert.Equal(0, (await RunAsync(target.Input, interactive: false, target.Args)).Exit);

        var again = await RunAsync(target.Input, interactive: false, target.Args);
        Assert.Equal(MigrateDatabaseCommand.TargetNotEmpty, again.Exit);
        Assert.Contains("isn't empty", again.Error, StringComparison.Ordinal);

        var once = await RunAsync(target.Input, interactive: false, [.. target.Args, "--force"]);
        Assert.Equal(MigrateDatabaseCommand.WrongUse, once.Exit); // no console to ask on

        var asked = await RunAsync(target.Input + "no\n", interactive: true, [.. target.Args, "--force"]);
        Assert.Equal(MigrateDatabaseCommand.TargetNotEmpty, asked.Exit);
        Assert.Contains("Nothing copied", asked.Output, StringComparison.Ordinal);

        var twice = await RunAsync(target.Input, interactive: false, [.. target.Args, "--force", "--force"]);
        Assert.True(twice.Exit == 0, twice.Error);
        if (target.Settings.Provider == DatabaseProvider.Sqlite)
        {
            Assert.Single(Directory.GetFiles(_folder, "target.db.before-copy-*"));
        }
    }

    [Fact]
    public async Task A_dry_run_changes_nothing()
    {
        await MakeSourceAsync();
        var target = Target();

        var (exit, output, error) = await RunAsync(target.Input, interactive: false, [.. target.Args, "--dry-run"]);

        Assert.True(exit == 0, error);
        Assert.Contains("Dry run", output, StringComparison.Ordinal);
        await using var end = await target.Settings.Database.OpenForCopyAsync(target.Settings, asSource: false, CancellationToken.None);
        Assert.True(await DatabaseCopy.TargetIsEmptyAsync(end));
    }

    [Fact]
    public async Task A_sqlite_source_the_api_still_has_open_is_refused()
    {
        await MakeSourceAsync();
        // As the running API holds it: a pooled connection in WAL mode, open.
        await using var api = new SqliteConnection($"Data Source={SourceFile}");
        await api.OpenAsync();
        await using (var read = api.CreateCommand())
        {
            read.CommandText = "SELECT count(*) FROM Messages";
            await read.ExecuteScalarAsync();
        }
        var target = Target();

        var (exit, _, error) = await RunAsync(target.Input, interactive: false, target.Args);

        Assert.True(exit == MigrateDatabaseCommand.Failed && error.Contains("is in use. Stop the API first", StringComparison.Ordinal), error);
    }

    [Fact]
    public async Task A_copy_that_differs_is_caught_by_the_check()
    {
        await MakeSourceAsync();
        var source = DatabaseSettings.Read("Sqlite", $"Data Source={SourceFile}", null, null, Data, MeshDatabases.All);
        var target = Target();
        Assert.Equal(0, (await RunAsync(target.Input, interactive: false, target.Args)).Exit);

        await using (var ctx = new SettingsDb(target.Settings).CreateDbContext())
        {
            var message = await ctx.Messages.OrderBy(m => m.Id).FirstAsync();
            message.Text += "!";
            await ctx.SaveChangesAsync();
        }

        var differences = DatabaseCopy.Compare(await SummarizeAsync(source), await SummarizeAsync(target.Settings));
        Assert.Equal(["Messages: the same number of rows, but their values differ (checksum)"], differences);
    }

    [Fact]
    public async Task Switch_points_the_api_at_the_copy()
    {
        await MakeSourceAsync();
        var target = Target();
        var settings = Path.Combine(_folder, "appsettings.json");
        await File.WriteAllTextAsync(settings, """{ "ConnectionStrings": { "Mesh": "Data Source=old.db" }, "MeshCore": { "Connection": "simulator" } }""");

        var (exit, output, error) = await RunAsync(target.Input, interactive: false, [.. target.Args, "--switch", "--settings", settings]);

        Assert.True(exit == 0, error);
        Assert.Contains("The API now uses", output, StringComparison.Ordinal);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(settings))!;
        Assert.Equal(target.Settings.Provider.ToString(), (string?)json["Database"]!["Provider"]);
        Assert.Equal(target.Settings.ConnectionString, (string?)json["Database"]!["ConnectionString"]);
        var password = (string?)json["Database"]!["Password"];
        if (target.Settings.Password is null)
        {
            Assert.Equal("", password);
        }
        else
        {
            // Encrypted with this user's keys: the API, run as the same user, reads it.
            Assert.True(SettingsProtector.IsEncrypted(password));
            Assert.Equal(target.Settings.Password, SettingsProtector.ForDataDirectory(Data).Unprotect(password!));
        }
        Assert.Equal("", (string?)json["ConnectionStrings"]!["Mesh"]); // the old setting can't point elsewhere any more
        Assert.Equal("simulator", (string?)json["MeshCore"]!["Connection"]);
    }

    [Fact]
    public async Task Switch_blanks_the_old_setting_from_another_file_in_the_one_it_writes()
    {
        await MakeSourceAsync();
        var target = Target();
        var local = Path.Combine(_folder, "appsettings.Local.json"); // as the Linux services: the API can't write appsettings.json

        var (exit, _, error) = await RunAsync(target.Input, interactive: false,
            [.. target.Args, "--switch", "--settings", local, "--ConnectionStrings:Mesh=Data Source=old.db"]);

        Assert.True(exit == 0, error);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(local))!;
        Assert.Equal(target.Settings.Provider.ToString(), (string?)json["Database"]!["Provider"]);
        Assert.Equal("", (string?)json["ConnectionStrings"]!["Mesh"]);
    }

    [Fact]
    public async Task With_from_a_password_this_user_cant_decrypt_in_the_settings_is_left_alone()
    {
        // The Windows installer runs the copy as Administrator; the service's password is the service's.
        await MakeSourceAsync();
        var target = Target();

        var (exit, _, error) = await RunAsync(target.Input, interactive: false, [.. target.Args, "--Database:Password=enc:v1:the-services-own"]);

        Assert.True(exit == 0, error);
    }

    [Theory]
    [InlineData]
    [InlineData("--to", "Postgres")]
    [InlineData("--to", "Sqlite", "--bogus")]
    [InlineData("--to", "MySql", "--connection", "Server=db;Database=d;User=u;Password=secret-in-string")]
    public async Task Wrong_use_is_exit_2(params string[] args)
    {
        await MakeSourceAsync();

        var (exit, _, error) = await RunAsync("", interactive: false, args);

        Assert.Equal(MigrateDatabaseCommand.WrongUse, exit);
        Assert.DoesNotContain("secret-in-string", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_mysql_that_cant_be_reached_is_explained()
    {
        // Nothing listens on port 1 of this computer. Oracle's provider says only "The operation was canceled" (D-08).
        await MakeSourceAsync();

        var (exit, _, error) = await RunAsync("pw\n", interactive: false,
            "--to", "MySql", "--connection", "Server=127.0.0.1;Port=1;Database=d;User=u;Connection Timeout=5", "--password-stdin");

        Assert.Equal(MigrateDatabaseCommand.Failed, exit);
        Assert.Contains("migrate-database: no connection to 127.0.0.1:1: nothing answered there, or the connection was refused.", error, StringComparison.Ordinal);
        Assert.Contains("TCP port 1", error, StringComparison.Ordinal);
        Assert.DoesNotContain("canceled", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task The_same_database_as_source_and_target_is_refused()
    {
        await MakeSourceAsync();

        var (exit, _, error) = await RunAsync("", interactive: false, "--to", "Sqlite", "--connection", $"Data Source={SourceFile}");

        Assert.Equal(MigrateDatabaseCommand.WrongUse, exit);
        Assert.Contains("are the same", error, StringComparison.Ordinal);
    }

    /// <summary>A SQLite file without pooling, so nothing keeps it open between steps.</summary>
    private sealed class FileDb(string path) : IDbContextFactory<MeshDbContext>
    {
        private readonly DbContextOptions<MeshDbContext> _options =
            new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite($"Data Source={path};Pooling=False").Options;

        public MeshDbContext CreateDbContext() => new(_options);
    }

    /// <summary>The app's own setup for a database's settings.</summary>
    private sealed class SettingsDb(DatabaseSettings settings) : IDbContextFactory<MeshDbContext>
    {
        public MeshDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<MeshDbContext>();
            settings.Database.Configure(options, settings);
            return new MeshDbContext(options.Options);
        }
    }
}
