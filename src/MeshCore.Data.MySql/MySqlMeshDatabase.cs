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

    public string Name => "MySQL";

    public string Location(string connectionString)
    {
        var parsed = new MySqlConnectionStringBuilder(connectionString);
        return $"{parsed.Server}:{parsed.Port}, database {parsed.Database}, user {parsed.UserID}";
    }

    public string Describe(string connectionString) => $"{Name} ({Location(connectionString)})";

    public string VersionQuery => "select version()";

    public void Configure(DbContextOptionsBuilder options, DatabaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        options.UseMeshMySql(WithPassword(settings.ConnectionString, settings.Password));
    }

    /// <summary>
    /// Without retries, so a failure stops the copy at once. MySQL has no lock that shows the API is still running:
    /// stop it first (the command says so).
    /// </summary>
    public Task<CopyEndpoint> OpenForCopyAsync(DatabaseSettings settings, bool asSource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var options = new DbContextOptionsBuilder<MeshDbContext>()
            .UseMySQL(WithPassword(settings.ConnectionString, settings.Password), o => o.MigrationsAssembly(MySqlOptions.MigrationsAssembly)).Options;
        return Task.FromResult(new CopyEndpoint(settings, options));
    }

    /// <summary>Drops the database; the copy then creates it again (the user needs <c>DROP</c> and <c>CREATE</c> on it).</summary>
    public async Task<string> ClearForCopyAsync(DatabaseSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var builder = new MySqlConnectionStringBuilder(WithPassword(settings.ConnectionString, settings.Password));
        var name = builder.Database;
        builder.Database = "";
        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP DATABASE IF EXISTS `" + name.Replace("`", "``", StringComparison.Ordinal) + "`";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        MySqlConnection.ClearAllPools();
        return $"The database {name} was dropped and is made again.";
    }

    /// <summary>
    /// Sets each table's <c>AUTO_INCREMENT</c> past the highest copied ID. InnoDB already does this after explicit IDs;
    /// this makes it certain.
    /// </summary>
    public async Task SetNextIdsAsync(MeshDbContext db, IReadOnlyDictionary<string, long> highestIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(highestIds);
        foreach (var (table, highest) in highestIds)
        {
            if (!DatabaseCopy.Tables.Contains(table))
            {
                throw new ArgumentException($"Not one of the app's tables: {table}", nameof(highestIds));
            }
            var sql = "ALTER TABLE `" + table + "` AUTO_INCREMENT = " + (highest + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
            await db.Database.ExecuteSqlRawAsync(sql, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Oracle's provider reports every failed connect, refused or timed out, as "Unable to connect to any of the
    /// specified MySQL hosts" with "The operation was canceled" inside: so that case is spelled out, with what to check.
    /// </summary>
    public string Explain(Exception exception, string connectionString)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var chain = DatabaseErrors.Chain(exception).ToList();
        var mysql = chain.OfType<MySqlException>().FirstOrDefault();
        if (mysql is not null && chain.Any(e => e is OperationCanceledException or TimeoutException or System.Net.Sockets.SocketException))
        {
            var parsed = new MySqlConnectionStringBuilder(connectionString);
            return $"no connection to {parsed.Server}:{parsed.Port}: nothing answered there, or the connection was refused. "
                + $"Check that MySQL runs on that computer, that no firewall (on the server, or one in front of it) blocks "
                + $"TCP port {parsed.Port} from this computer, and that MySQL listens on the network, not only on 127.0.0.1 "
                + "(its bind-address).";
        }
        return DatabaseErrors.Reason(mysql ?? exception);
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
