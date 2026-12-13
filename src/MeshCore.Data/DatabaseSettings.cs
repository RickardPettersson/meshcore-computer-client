using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Data;

/// <summary>The databases the app can store its data in (docs/DATABASE-PLAN.md). MySQL comes in D-03.</summary>
public enum DatabaseProvider
{
    Sqlite,
}

/// <summary>A database setting that can't work. The message says what to change.</summary>
public sealed class DatabaseSettingsException(string message) : Exception(message);

/// <summary>
/// Which database the API uses, read from the <c>Database</c> section:
/// <c>Provider</c> (<c>Sqlite</c>, the default), <c>ConnectionString</c> and <c>Password</c>. <c>ConnectionStrings:Mesh</c>,
/// the setting before 2.3, still works as SQLite's connection string. With neither, SQLite uses <c>meshcore.db</c> in
/// the data folder, as always.
/// </summary>
/// <param name="ConnectionString">Without the password, which is kept apart (<see cref="Password"/>).</param>
/// <param name="Password">The database user's password, decrypted. Null for SQLite, which has none.</param>
public sealed record DatabaseSettings(DatabaseProvider Provider, string ConnectionString, string? Password)
{
    public const string SectionName = "Database";

    public const string ProviderKey = "Database:Provider";

    public const string ConnectionStringKey = "Database:ConnectionString";

    /// <summary>A secret: kept encrypted in appsettings.json (<c>enc:v1:</c>), like the website password.</summary>
    public const string PasswordKey = "Database:Password";

    /// <summary>The setting before 2.3, still read as SQLite's connection string.</summary>
    public const string LegacyConnectionStringKey = "ConnectionStrings:Mesh";

    public const string DefaultFileName = "meshcore.db";

    private static readonly string[] PasswordWords = ["password", "pwd"];

    /// <summary>Reads and checks the settings. Empty values count as not set.</summary>
    /// <exception cref="DatabaseSettingsException">An unknown provider, a password inside a connection string, a password
    /// SQLite can't use, or a connection string that can't be read.</exception>
    public static DatabaseSettings Read(string? provider, string? connectionString, string? legacyConnectionString, string? password, string dataDirectory)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        provider = Blank(provider);
        connectionString = Blank(connectionString);
        legacyConnectionString = Blank(legacyConnectionString);
        password = Blank(password);

        var chosen = provider is null ? DatabaseProvider.Sqlite
            : Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var p) && Enum.IsDefined(p) && !int.TryParse(provider, out _) ? p
            : throw new DatabaseSettingsException(
                $"{ProviderKey} \"{provider}\" isn't a database this version supports. Use \"Sqlite\" (the default); MySQL comes in a later version.");

        foreach (var (key, value) in new[] { (ConnectionStringKey, connectionString), (LegacyConnectionStringKey, legacyConnectionString) })
        {
            if (value is not null && HasPassword(value, key))
            {
                throw new DatabaseSettingsException(
                    $"{key} has a password in it. Take it out and put it in {PasswordKey} instead: that one is kept encrypted, a connection string isn't.");
            }
        }
        if (connectionString is not null && legacyConnectionString is not null && connectionString != legacyConnectionString)
        {
            throw new DatabaseSettingsException(
                $"Both {ConnectionStringKey} and {LegacyConnectionStringKey} are set, to different databases. Keep {ConnectionStringKey} and remove the other.");
        }

        switch (chosen)
        {
            case DatabaseProvider.Sqlite:
                if (password is not null)
                {
                    throw new DatabaseSettingsException($"{PasswordKey} is set, but SQLite has no password. Remove it, or choose a database that has one.");
                }
                var sqlite = connectionString ?? legacyConnectionString ?? $"Data Source={Path.Combine(dataDirectory, DefaultFileName)}";
                try
                {
                    _ = new SqliteConnectionStringBuilder(sqlite);
                }
                catch (ArgumentException ex)
                {
                    throw new DatabaseSettingsException($"The SQLite connection string can't be read: {ex.Message}");
                }
                return new DatabaseSettings(DatabaseProvider.Sqlite, sqlite, null);
            default:
                throw new DatabaseSettingsException($"{ProviderKey} \"{chosen}\" isn't supported.");
        }
    }

    /// <summary>Where the data is, for logs and error messages: never the password. "SQLite (C:\…\meshcore.db)".</summary>
    public string Describe() => Provider switch
    {
        DatabaseProvider.Sqlite => $"SQLite ({new SqliteConnectionStringBuilder(ConnectionString).DataSource})",
        _ => Provider.ToString(),
    };

    private static bool HasPassword(string connectionString, string key)
    {
        DbConnectionStringBuilder parsed;
        try
        {
            parsed = new DbConnectionStringBuilder { ConnectionString = connectionString };
        }
        catch (ArgumentException ex)
        {
            throw new DatabaseSettingsException($"{key} can't be read: {ex.Message}");
        }
        return PasswordWords.Any(w => parsed.ContainsKey(w) && !string.IsNullOrEmpty(parsed[w]?.ToString()));
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Registers the app's database: the context factory for the chosen provider, the store and its state.</summary>
public static class DatabaseSetup
{
    public static IServiceCollection AddMeshDatabase(this IServiceCollection services, DatabaseSettings settings)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(settings);
        services.AddSingleton(settings);
        services.AddSingleton<DatabaseState>();
        switch (settings.Provider)
        {
            case DatabaseProvider.Sqlite:
                services.AddDbContextFactory<MeshDbContext>(o => o.UseSqlite(settings.ConnectionString));
                break;
            default:
                throw new DatabaseSettingsException($"{DatabaseSettings.ProviderKey} \"{settings.Provider}\" isn't supported.");
        }
        services.AddSingleton<MeshStore>();
        return services;
    }
}

/// <summary>Whether the database is up to date and usable.</summary>
public enum DatabaseStatus
{
    /// <summary>Not reached yet: the app keeps trying.</summary>
    Unavailable,

    /// <summary>Reached, and its migrations applied.</summary>
    Ready,
}

/// <summary>
/// Whether the database is ready. The API starts even when it can't reach the database (in a cluster the database may
/// start later) and keeps trying; meanwhile <c>/healthz</c> says so, the REST API answers 503, and the radio waits.
/// </summary>
public sealed class DatabaseState
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DatabaseStatus Status => _ready.Task.IsCompleted ? DatabaseStatus.Ready : DatabaseStatus.Unavailable;

    public bool IsReady => Status == DatabaseStatus.Ready;

    /// <summary>Why the last attempt failed (for the log; may name the server, so not for unauthenticated callers).</summary>
    public string? LastError { get; private set; }

    public void SetReady()
    {
        LastError = null;
        _ready.TrySetResult();
    }

    public void SetUnavailable(string error) => LastError = error;

    /// <summary>Completes once the database is ready.</summary>
    public Task WhenReadyAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);
}
