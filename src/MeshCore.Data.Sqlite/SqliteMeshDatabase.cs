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

    public string Describe(string connectionString) => $"SQLite ({new SqliteConnectionStringBuilder(connectionString).DataSource})";

    public void Configure(DbContextOptionsBuilder options, DatabaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        options.UseMeshSqlite(settings.ConnectionString);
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
