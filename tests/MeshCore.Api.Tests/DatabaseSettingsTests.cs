using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Api.Hosting;
using MeshCore.Data;
using Microsoft.Extensions.Logging;

namespace MeshCore.Api.Tests;

/// <summary>D-01: the <c>Database</c> settings, and the API starting while its database can't be reached.</summary>
public sealed class DatabaseSettingsTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"meshcore-db-{Guid.NewGuid():N}");

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static DatabaseSettings Read(string? provider = null, string? connection = null, string? legacy = null, string? password = null) =>
        DatabaseSettings.Read(provider, connection, legacy, password, Path.Combine("C:", "data"), MeshDatabases.All);

    [Fact]
    public void With_nothing_set_it_is_sqlite_in_the_data_folder_as_before()
    {
        var s = Read();

        Assert.Equal(DatabaseProvider.Sqlite, s.Provider);
        Assert.Equal($"Data Source={Path.Combine("C:", "data", "meshcore.db")}", s.ConnectionString);
        Assert.Null(s.Password);
        Assert.Equal($"SQLite ({Path.Combine("C:", "data", "meshcore.db")})", s.Describe());
        Assert.Equal(s, Read(provider: " sqlite ", connection: "", password: " ")); // blank counts as not set; any case
    }

    [Fact]
    public void The_old_connection_string_still_works_and_the_new_one_too()
    {
        Assert.Equal("Data Source=old.db", Read(legacy: "Data Source=old.db").ConnectionString);
        Assert.Equal("Data Source=new.db", Read(connection: "Data Source=new.db").ConnectionString);
        Assert.Equal("Data Source=same.db", Read(connection: "Data Source=same.db", legacy: "Data Source=same.db").ConnectionString);
        var both = Assert.Throws<DatabaseSettingsException>(() => Read(connection: "Data Source=new.db", legacy: "Data Source=old.db"));
        Assert.Contains("Both Database:ConnectionString and ConnectionStrings:Mesh", both.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("MariaDB")]
    [InlineData("SqlServer")]
    [InlineData("Postgres")]
    [InlineData("0")]
    public void A_database_this_version_doesnt_have_is_refused_by_name(string provider)
    {
        var ex = Assert.Throws<DatabaseSettingsException>(() => Read(provider: provider));

        Assert.Contains($"Database:Provider \"{provider}\" isn't a database this version supports", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Data Source=x.db;Password=hunter2-secret", false)]
    [InlineData("Server=db;User=meshcore;pwd=hunter2-secret", false)]
    [InlineData("Data Source=x.db;Password=hunter2-secret", true)]
    public void A_password_inside_a_connection_string_is_refused_without_showing_it(string connection, bool legacy)
    {
        var ex = Assert.Throws<DatabaseSettingsException>(() => legacy ? Read(legacy: connection) : Read(connection: connection));

        Assert.Contains("has a password in it", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Database:Password", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("hunter2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Mysql_keeps_the_password_apart_and_out_of_every_description()
    {
        var s = Read(provider: "mysql", connection: "Server=db;Database=meshcore;User=meshcore", password: "hunter2-secret");

        Assert.Equal(DatabaseProvider.MySql, s.Provider);
        Assert.Equal("Server=db;Database=meshcore;User=meshcore", s.ConnectionString);
        Assert.Equal("hunter2-secret", s.Password);
        Assert.Equal("MySQL (db:3306, database meshcore, user meshcore)", s.Describe());
        Assert.DoesNotContain("hunter2", s.ToString(), StringComparison.Ordinal);

        var connecting = MeshCore.Data.MySql.MySqlMeshDatabase.WithPassword(s.ConnectionString, s.Password);
        var parsed = new MySql.Data.MySqlClient.MySqlConnectionStringBuilder(connecting);
        Assert.Equal("hunter2-secret", parsed.Password);
        Assert.Equal("utf8mb4", parsed.CharacterSet);
        Assert.False(parsed.PersistSecurityInfo);
    }

    [Fact]
    public void Mysql_needs_a_server_a_database_and_a_user_and_ignores_the_old_sqlite_setting()
    {
        Assert.Contains("MySQL needs Database:ConnectionString", Assert.Throws<DatabaseSettingsException>(() => Read(provider: "MySql")).Message, StringComparison.Ordinal);
        Assert.Contains("MySQL needs Database:ConnectionString",
            Assert.Throws<DatabaseSettingsException>(() => Read(provider: "MySql", legacy: "Data Source=old.db")).Message, StringComparison.Ordinal);
        Assert.Contains("has no Database", Assert.Throws<DatabaseSettingsException>(() => Read(provider: "MySql", connection: "Server=db;User=u")).Message, StringComparison.Ordinal);
        Assert.Contains("has no User", Assert.Throws<DatabaseSettingsException>(() => Read(provider: "MySql", connection: "Server=db;Database=d")).Message, StringComparison.Ordinal);
        Assert.Contains("can't be read", Assert.Throws<DatabaseSettingsException>(() => Read(provider: "MySql", connection: "Nonsense=1")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Sqlite_has_no_password_and_a_broken_connection_string_is_named()
    {
        Assert.Contains("SQLite has no password", Assert.Throws<DatabaseSettingsException>(() => Read(password: "pw")).Message, StringComparison.Ordinal);
        Assert.Contains("can't be read", Assert.Throws<DatabaseSettingsException>(() => Read(connection: "Data Source")).Message, StringComparison.Ordinal);
        Assert.Contains("can't be read", Assert.Throws<DatabaseSettingsException>(() => Read(connection: "Nonsense=1")).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_database_that_cant_be_reached_is_retried_until_it_can()
    {
        var missing = Path.Combine(_folder, "not-yet"); // SQLite can't create a file in a folder that isn't there
        var settings = DatabaseSettings.Read(null, $"Data Source={Path.Combine(missing, "meshcore.db")}", null, null, _folder, MeshDatabases.All);
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection().AddMeshDatabase(settings);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var store = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<MeshStore>(provider);
        var state = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<DatabaseState>(provider);
        var log = new ListLogger();
        using var stop = new CancellationTokenSource();

        var ready = await DatabaseStartup.StartAsync(store, state, settings, log, stop.Token, [TimeSpan.FromMilliseconds(100)]);

        Assert.False(ready);
        Assert.Equal(DatabaseStatus.Unavailable, state.Status);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Error && l.Text.Contains("Can't reach the database, SQLite (", StringComparison.Ordinal));
        Assert.NotNull(state.LastError);
        await Task.Delay(350);
        Assert.Contains(log.Lines, l => l.Level == LogLevel.Warning && l.Text.Contains("Still can't reach the database", StringComparison.Ordinal));

        Directory.CreateDirectory(missing); // the database comes up
        await state.WhenReadyAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DatabaseStatus.Ready, state.Status);
        Assert.Null(state.LastError);
        Assert.Contains(log.Lines, l => l.Text.Contains("reached on attempt", StringComparison.Ordinal));
        Assert.Empty(await store.GetMessagesAsync()); // migrated and usable
        await stop.CancelAsync();
    }

    [Fact]
    public async Task While_the_database_is_down_the_api_answers_503_and_healthz_says_so()
    {
        var missing = Path.Combine(_folder, "not-yet");
        using var app = new ApiFactory { Settings = [("Database:ConnectionString", $"Data Source={Path.Combine(missing, "meshcore.db")}")] };
        var anon = app.CreateClient();

        var health = await anon.GetFromJsonAsync<JsonElement>("/healthz");
        Assert.Equal("Unavailable", health.GetProperty("database").GetString());
        var refused = await anon.GetAsync("/api/v1/auth/setup-required");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("10", refused.Headers.RetryAfter?.ToString());
        Assert.DoesNotContain(missing, await refused.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase); // no server or path

        Directory.CreateDirectory(missing);
        var until = DateTime.UtcNow.AddSeconds(15);
        while ((await anon.GetFromJsonAsync<JsonElement>("/healthz")).GetProperty("database").GetString() != "Ready" && DateTime.UtcNow < until)
        {
            await Task.Delay(200);
        }
        Assert.Equal("Ready", (await anon.GetFromJsonAsync<JsonElement>("/healthz")).GetProperty("database").GetString());
        Assert.NotEqual(HttpStatusCode.ServiceUnavailable, (await anon.GetAsync("/api/v1/auth/setup-required")).StatusCode);
    }

    private sealed class ListLogger : ILogger
    {
        private readonly List<(LogLevel Level, string Text)> _lines = [];

        /// <summary>A copy: the retries log from another thread.</summary>
        public List<(LogLevel Level, string Text)> Lines
        {
            get
            {
                lock (_lines)
                {
                    return [.. _lines];
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_lines)
            {
                _lines.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}
