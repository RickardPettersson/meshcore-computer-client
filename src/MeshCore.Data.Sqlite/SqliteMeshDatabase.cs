using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MeshCore.Data.Sqlite;

/// <summary>SQLite, the default: one file, <c>meshcore.db</c> in the data folder unless the settings say otherwise.</summary>
public sealed class SqliteMeshDatabase : IMeshDatabase
{
    private SqliteMeshDatabase()
    {
    }

    public static SqliteMeshDatabase Instance { get; } = new();

    public DatabaseProvider Provider => DatabaseProvider.Sqlite;

    public string ConnectionString(string? connectionString, string? password, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        if (password is not null)
        {
            throw new DatabaseSettingsException(
                $"{DatabaseSettings.PasswordKey} is set, but SQLite has no password. Remove it, or choose a database that has one.");
        }
        var sqlite = connectionString ?? $"Data Source={Path.Combine(dataDirectory, DatabaseSettings.DefaultFileName)}";
        try
        {
            _ = new SqliteConnectionStringBuilder(sqlite);
        }
        catch (ArgumentException ex)
        {
            throw new DatabaseSettingsException($"The SQLite connection string can't be read: {ex.Message}");
        }
        return sqlite;
    }

    public string Name => "SQLite";

    public string Location(string connectionString) => new SqliteConnectionStringBuilder(connectionString).DataSource;

    public string Describe(string connectionString) => $"{Name} ({Location(connectionString)})";

    public string VersionQuery => "select sqlite_version()";

    public void Configure(DbContextOptionsBuilder options, DatabaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        options.UseMeshSqlite(settings.ConnectionString);
    }

    /// <summary>
    /// As the source the file is taken exclusively for the whole copy (<c>locking_mode = EXCLUSIVE</c> and an exclusive
    /// transaction, rolled back at the end): refused while the API has it open, and nothing can write to it meanwhile.
    /// </summary>
    public async Task<CopyEndpoint> OpenForCopyAsync(DatabaseSettings settings, bool asSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var builder = new SqliteConnectionStringBuilder(settings.ConnectionString) { Pooling = false };
        if (!asSource)
        {
            return new CopyEndpoint(settings, new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite(builder.ToString()).Options);
        }
        if (!File.Exists(builder.DataSource))
        {
            throw new DatabaseCopyException($"{settings.Describe()} doesn't exist.");
        }
        builder.Mode = SqliteOpenMode.ReadWrite; // never create it
        builder.DefaultTimeout = 1;
        var connection = new SqliteConnection(builder.ToString());
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            // One statement per command, each run to the end. The read at the end takes the lock (in WAL mode only then),
            // and fails while another connection has the file open.
            foreach (var sql in new[] { "PRAGMA locking_mode = EXCLUSIVE;", "BEGIN EXCLUSIVE;", "SELECT count(*) FROM sqlite_master WHERE type = 'table';" })
            {
                using var command = connection.CreateCommand();
                command.CommandText = sql;
                await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6) // SQLITE_BUSY, SQLITE_LOCKED
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw new DatabaseCopyException($"{settings.Describe()} is in use. Stop the API first (and anything else that has the file open), then copy.");
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        var options = new DbContextOptionsBuilder<MeshDbContext>()
            .UseSqlite(connection, o => o.MigrationsAssembly(SqliteOptions.MigrationsAssembly)).Options;
        return new CopyEndpoint(settings, options, new Hold(connection));
    }

    /// <summary>Keeps the old file (and its journal files) beside it, renamed: nothing is deleted.</summary>
    public Task<string> ClearForCopyAsync(DatabaseSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var path = new SqliteConnectionStringBuilder(settings.ConnectionString).DataSource;
        var suffix = ".before-copy-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        SqliteConnection.ClearAllPools();
        foreach (var file in new[] { path, path + "-wal", path + "-shm", path + "-journal" })
        {
            if (File.Exists(file))
            {
                File.Move(file, file + suffix);
            }
        }
        return Task.FromResult($"The old file is kept as {path + suffix}.");
    }

    /// <summary>Nothing to do: SQLite's <c>AUTOINCREMENT</c> remembers the highest ID inserted, explicit ones too.</summary>
    public Task SetNextIdsAsync(MeshDbContext db, IReadOnlyDictionary<string, long> highestIds, CancellationToken cancellationToken) => Task.CompletedTask;

    private sealed class Hold(SqliteConnection connection) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                using var command = connection.CreateCommand();
                command.CommandText = "ROLLBACK;"; // the source is only read
                await command.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                // closing ends the transaction anyway
            }
            await connection.DisposeAsync().ConfigureAwait(false);
        }
    }
}

public static class SqliteOptions
{
    /// <summary>The migrations assembly: this one, not <c>MeshCore.Data</c> where the context is.</summary>
    public static readonly string MigrationsAssembly = typeof(SqliteMeshDatabase).Assembly.GetName().Name!;

    /// <summary><c>UseSqlite</c> with SQLite's migrations. Without them, <c>Migrate</c> finds nothing to apply.</summary>
    public static DbContextOptionsBuilder UseMeshSqlite(this DbContextOptionsBuilder options, string connectionString) =>
        options.UseSqlite(connectionString, o => o.MigrationsAssembly(MigrationsAssembly));

    /// <inheritdoc cref="UseMeshSqlite(DbContextOptionsBuilder, string)"/>
    public static DbContextOptionsBuilder<MeshDbContext> UseMeshSqlite(this DbContextOptionsBuilder<MeshDbContext> options, string connectionString)
    {
        ((DbContextOptionsBuilder)options).UseMeshSqlite(connectionString);
        return options;
    }
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the context without starting the app (build/add-migration.ps1).</summary>
internal sealed class DesignTimeSqliteContextFactory : IDesignTimeDbContextFactory<MeshDbContext>
{
    public MeshDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MeshDbContext>().UseMeshSqlite("Data Source=design-time.db").Options);
}
