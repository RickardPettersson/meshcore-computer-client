using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MeshCore.Data;

/// <summary>The databases the app can store its data in (docs/DATABASE-PLAN.md).</summary>
public enum DatabaseProvider
{
    Sqlite,
    MySql,
}

/// <summary>A database setting that can't work. The message says what to change.</summary>
public sealed class DatabaseSettingsException(string message) : Exception(message);

/// <summary>
/// One database the app can use, from its own project (<c>MeshCore.Data.Sqlite</c>, …): that project has the provider
/// package and the migrations, so this one has neither (docs/DATABASE-PLAN.md §3).
/// </summary>
public interface IMeshDatabase
{
    DatabaseProvider Provider { get; }

    /// <summary>Checks this database's own rules and returns the connection string to use.</summary>
    /// <param name="connectionString">Null when not set.</param>
    /// <param name="password">Null when not set.</param>
    /// <exception cref="DatabaseSettingsException">The settings can't work for this database.</exception>
    string ConnectionString(string? connectionString, string? password, string dataDirectory);

    /// <summary>The database's own name: <c>SQLite</c>, <c>MySQL</c>.</summary>
    string Name { get; }

    /// <summary>Where the data is (the file, or the server, database and user), for people: never the password.</summary>
    string Location(string connectionString);

    /// <summary><see cref="Name"/> and <see cref="Location"/>, for logs and error messages.</summary>
    string Describe(string connectionString);

    /// <summary>The SQL that returns the database software's version, e.g. <c>8.4.3</c>.</summary>
    string VersionQuery { get; }

    /// <summary>Points the context at this database, with this project's migrations.</summary>
    void Configure(DbContextOptionsBuilder options, DatabaseSettings settings);

    /// <summary>
    /// Opens the database for <c>migrate-database</c>, without retries. As the source it's held so nothing else writes
    /// while it's read; a database that's in use (the API still running) is refused where that can be seen.
    /// </summary>
    /// <exception cref="DatabaseCopyException">The source is missing or in use.</exception>
    Task<CopyEndpoint> OpenForCopyAsync(DatabaseSettings settings, bool asSource, CancellationToken cancellationToken);

    /// <summary>Empties a target that isn't empty (<c>--force</c>). Returns what happened to the old data, for the console.</summary>
    Task<string> ClearForCopyAsync(DatabaseSettings settings, CancellationToken cancellationToken);

    /// <summary>After a copy with explicit IDs: new rows must get IDs past the highest copied one.</summary>
    Task SetNextIdsAsync(MeshDbContext db, IReadOnlyDictionary<string, long> highestIds, CancellationToken cancellationToken);

    /// <summary>
    /// Why using this database failed, for people: the provider's message with its cause, or (where the provider's own
    /// message says nothing useful, as MySQL's on a failed connect) what went wrong and what to check.
    /// </summary>
    string Explain(Exception exception, string connectionString) => DatabaseErrors.Reason(exception);
}

public static class DatabaseErrors
{
    /// <summary>The exception's message, with its innermost cause when that's another one.</summary>
    public static string Reason(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var inner = exception.GetBaseException();
        return ReferenceEquals(inner, exception) || inner.Message == exception.Message ? exception.Message : $"{exception.Message} ({inner.Message})";
    }

    /// <summary>The exception and its inner ones, outermost first.</summary>
    public static IEnumerable<Exception> Chain(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            yield return e;
        }
    }
}

/// <summary>
/// Which database the API uses, read from the <c>Database</c> section:
/// <c>Provider</c> (<c>Sqlite</c>, the default), <c>ConnectionString</c> and <c>Password</c>. <c>ConnectionStrings:Mesh</c>,
/// the setting before 2.3, still works as SQLite's connection string. With neither, SQLite uses <c>meshcore.db</c> in
/// the data folder, as always.
/// </summary>
/// <param name="ConnectionString">Without the password, which is kept apart (<see cref="Password"/>).</param>
/// <param name="Password">The database user's password, decrypted. Null for SQLite, which has none.</param>
/// <param name="Database">The chosen database's own setup.</param>
public sealed record DatabaseSettings(DatabaseProvider Provider, string ConnectionString, string? Password, IMeshDatabase Database)
{
    public const string SectionName = "Database";

    /// <summary>Why using this database failed, for people (<see cref="IMeshDatabase.Explain"/>).</summary>
    public string Explain(Exception exception) => Database.Explain(exception, ConnectionString);

    public const string ProviderKey = "Database:Provider";

    public const string ConnectionStringKey = "Database:ConnectionString";

    /// <summary>A secret: kept encrypted in appsettings.json (<c>enc:v1:</c>), like the website password.</summary>
    public const string PasswordKey = "Database:Password";

    /// <summary>The setting before 2.3, still read as SQLite's connection string.</summary>
    public const string LegacyConnectionStringKey = "ConnectionStrings:Mesh";

    public const string DefaultFileName = "meshcore.db";

    private static readonly string[] PasswordWords = ["password", "pwd"];

    /// <summary>Reads and checks the settings. Empty values count as not set.</summary>
    /// <param name="databases">The databases this program can use.</param>
    /// <exception cref="DatabaseSettingsException">An unknown provider, a password inside a connection string, a password
    /// SQLite can't use, or a connection string that can't be read.</exception>
    public static DatabaseSettings Read(
        string? provider, string? connectionString, string? legacyConnectionString, string? password, string dataDirectory,
        IReadOnlyCollection<IMeshDatabase> databases)
    {
        ArgumentNullException.ThrowIfNull(dataDirectory);
        ArgumentNullException.ThrowIfNull(databases);
        provider = Blank(provider);
        connectionString = Blank(connectionString);
        legacyConnectionString = Blank(legacyConnectionString);
        password = Blank(password);

        var chosen = provider is null ? DatabaseProvider.Sqlite
            : Enum.TryParse<DatabaseProvider>(provider, ignoreCase: true, out var p) && Enum.IsDefined(p) && !int.TryParse(provider, out _) ? p
            : throw new DatabaseSettingsException(
                $"{ProviderKey} \"{provider}\" isn't a database this version supports. Use \"Sqlite\" (the default) or \"MySql\".");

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

        var database = databases.FirstOrDefault(d => d.Provider == chosen)
            ?? throw new DatabaseSettingsException($"{ProviderKey} \"{chosen}\" isn't supported by this program.");
        // The setting before 2.3 was always SQLite's.
        var given = connectionString ?? (chosen == DatabaseProvider.Sqlite ? legacyConnectionString : null);
        return new DatabaseSettings(chosen, database.ConnectionString(given, password, dataDirectory), password, database);
    }

    /// <summary>Where the data is, for logs and error messages: never the password. "SQLite (C:\…\meshcore.db)".</summary>
    public string Describe() => Database.Describe(ConnectionString);

    /// <summary>The description, never the password (a record would print every value).</summary>
    public override string ToString() => Describe();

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
        services.AddDbContextFactory<MeshDbContext>((sp, o) =>
        {
            settings.Database.Configure(o, settings);
            var state = sp.GetRequiredService<DatabaseState>();
            o.AddInterceptors(new DatabaseFailureInterceptor(state), new DatabaseCommandFailureInterceptor(state));
        });
        services.AddSingleton<MeshStore>();
        services.AddSingleton<AuthTables>();
        services.AddSingleton<KeyRingTables>();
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
/// A database that goes away later is <see cref="SetLost">lost</see> the same way, and ready again once it's back.
/// </summary>
public sealed class DatabaseState
{
    private readonly Lock _lock = new();
    private TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public DatabaseStatus Status => Volatile.Read(ref _ready).Task.IsCompleted ? DatabaseStatus.Ready : DatabaseStatus.Unavailable;

    public bool IsReady => Status == DatabaseStatus.Ready;

    /// <summary>Why the last attempt failed (for the log; may name the server, so not for unauthenticated callers).</summary>
    public string? LastError { get; private set; }

    /// <summary>The database software's version once ready, e.g. <c>8.4.3</c>; null before, or when it couldn't be read.</summary>
    public string? Version { get; private set; }

    /// <summary>
    /// Raised when a database operation failed in a way that may mean the database is gone (a connection that couldn't
    /// be opened, or a command that failed). Whoever watches the database checks whether it still answers.
    /// </summary>
    public event EventHandler<Exception>? FailureReported;

    public void SetReady(string? version = null)
    {
        lock (_lock)
        {
            LastError = null;
            Version = version ?? Version;
            if (_ready.Task.IsCompleted)
            {
                return;
            }
            _ready.TrySetResult();
            _lost = new(TaskCreationOptions.RunContinuationsAsynchronously); // armed for the next time it goes away
        }
    }

    public void SetUnavailable(string error) => LastError = error;

    /// <summary>
    /// The database was ready but no longer answers: until <see cref="SetReady"/> it counts as unavailable again (503,
    /// the radio waits). False when it wasn't ready anyway.
    /// </summary>
    public bool SetLost(string error)
    {
        lock (_lock)
        {
            LastError = error;
            if (!_ready.Task.IsCompleted)
            {
                return false;
            }
            Volatile.Write(ref _ready, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _lost.TrySetResult();
            return true;
        }
    }

    /// <summary>Reports a failed database operation (see <see cref="FailureReported"/>). Ignored while not ready.</summary>
    public void ReportFailure(Exception exception)
    {
        if (IsReady)
        {
            FailureReported?.Invoke(this, exception);
        }
    }

    /// <summary>Completes once the database is ready.</summary>
    public Task WhenReadyAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _ready.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>Completes when the database, ready now, is lost (at once if it isn't ready).</summary>
    public Task WhenLostAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            return _ready.Task.IsCompleted ? _lost.Task.WaitAsync(cancellationToken) : Task.CompletedTask;
        }
    }
}

/// <summary>
/// Tells <see cref="DatabaseState"/> about connections that couldn't be opened and commands that failed, wherever in
/// the app they happen, so a database that went away is noticed by the first thing that needed it.
/// </summary>
public sealed class DatabaseFailureInterceptor(DatabaseState state) : Microsoft.EntityFrameworkCore.Diagnostics.DbConnectionInterceptor
{
    public override void ConnectionFailed(System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionErrorEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        state.ReportFailure(eventData.Exception);
    }

    public override Task ConnectionFailedAsync(System.Data.Common.DbConnection connection, Microsoft.EntityFrameworkCore.Diagnostics.ConnectionErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (!cancellationToken.IsCancellationRequested)
        {
            state.ReportFailure(eventData.Exception);
        }
        return Task.CompletedTask;
    }
}

/// <summary>The same for commands: a connection that broke while in use shows up as a failed command.</summary>
public sealed class DatabaseCommandFailureInterceptor(DatabaseState state) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
{
    public override void CommandFailed(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandErrorEventData eventData)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        state.ReportFailure(eventData.Exception);
    }

    public override Task CommandFailedAsync(System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(eventData);
        if (!cancellationToken.IsCancellationRequested && eventData.Exception is not OperationCanceledException)
        {
            state.ReportFailure(eventData.Exception);
        }
        return Task.CompletedTask;
    }
}
