using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using MySql.Data.MySqlClient;

namespace MeshCore.Data.MySql;

/// <summary>
/// MySQL 8.0 or 8.4, with Oracle's provider. The connection string names the server, the database and the user; the
/// password is kept apart, encrypted, in <c>Database:Password</c>, and added only when connecting.
/// </summary>
public sealed class MySqlMeshDatabase : IMeshDatabase
{
    /// <summary>
    /// Text as <c>utf8mb4</c> (emoji) compared byte for byte, as SQLite does: the same results on both. The Initial
    /// migration sets it as the database's default, so every table gets it (the provider ignores it in the model).
    /// </summary>
    public const string CharSet = "utf8mb4";

    public const string Collation = "utf8mb4_bin";

    private const string Example = "Server=db;Database=meshcore;User=meshcore";

    private MySqlMeshDatabase()
    {
    }

    public static MySqlMeshDatabase Instance { get; } = new();

    public DatabaseProvider Provider => DatabaseProvider.MySql;

    public string ConnectionString(string? connectionString, string? password, string dataDirectory)
    {
        if (connectionString is null)
        {
            throw new DatabaseSettingsException(
                $"MySQL needs {DatabaseSettings.ConnectionStringKey}, for example \"{Example}\", and the password in {DatabaseSettings.PasswordKey}.");
        }
        MySqlConnectionStringBuilder parsed;
        try
        {
            parsed = new MySqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            throw new DatabaseSettingsException($"The MySQL connection string can't be read: {ex.Message}");
        }
        foreach (var (value, what) in new[] { (parsed.Server, "Server"), (parsed.Database, "Database"), (parsed.UserID, "User") })
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new DatabaseSettingsException(
                    $"The MySQL connection string has no {what}. It needs the server, the database and the user, for example \"{Example}\".");
            }
        }
        return connectionString;
    }

    public string Describe(string connectionString)
    {
        var parsed = new MySqlConnectionStringBuilder(connectionString);
        return $"MySQL ({parsed.Server}:{parsed.Port}, database {parsed.Database}, user {parsed.UserID})";
    }

    public void Configure(DbContextOptionsBuilder options, DatabaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        options.UseMeshMySql(WithPassword(settings.ConnectionString, settings.Password));
    }

    /// <summary>The connection string with the password added, for connecting only: never log or store it.</summary>
    public static string WithPassword(string connectionString, string? password)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString)
        {
            CharacterSet = CharSet,
            PersistSecurityInfo = false, // an open connection forgets the password
        };
        if (password is not null)
        {
            builder.Password = password;
        }
        return builder.ConnectionString;
    }
}

public static class MySqlOptions
{
    /// <summary>The migrations assembly: this one, not <c>MeshCore.Data</c> where the context is.</summary>
    public static readonly string MigrationsAssembly = typeof(MySqlMeshDatabase).Assembly.GetName().Name!;

    /// <summary>
    /// <c>UseMySQL</c> with MySQL's migrations, and retries when the server is briefly gone (a restart, a failover):
    /// 5 tries, up to 10 seconds apart.
    /// </summary>
    public static DbContextOptionsBuilder UseMeshMySql(this DbContextOptionsBuilder options, string connectionString) =>
        options.UseMySQL(connectionString, o => o.MigrationsAssembly(MigrationsAssembly).EnableRetryOnFailure(5, TimeSpan.FromSeconds(10), null));

    /// <inheritdoc cref="UseMeshMySql(DbContextOptionsBuilder, string)"/>
    public static DbContextOptionsBuilder<MeshDbContext> UseMeshMySql(this DbContextOptionsBuilder<MeshDbContext> options, string connectionString)
    {
        ((DbContextOptionsBuilder)options).UseMeshMySql(connectionString);
        return options;
    }
}

/// <summary>Lets <c>dotnet ef migrations add</c> build the context without a server (build/add-migration.ps1).</summary>
internal sealed class DesignTimeMySqlContextFactory : IDesignTimeDbContextFactory<MeshDbContext>
{
    public MeshDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<MeshDbContext>().UseMeshMySql("Server=localhost;Database=design_time;User=design_time").Options);
}
