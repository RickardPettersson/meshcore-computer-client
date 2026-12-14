using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace MeshCore.Data;

/// <summary>What <see cref="DatabaseCheck"/> found.</summary>
/// <param name="Exists">False when there's no database yet (the API makes it on start); the other fields are then empty.</param>
/// <param name="Version">The database software's version, e.g. <c>8.4.3</c>.</param>
/// <param name="Pending">Schema changes this version makes on start.</param>
/// <param name="Unknown">Schema changes made by a newer version of the app, which this one doesn't know.</param>
public sealed record DatabaseReport(string Name, string Location, bool Exists, string? Version, int Pending, int Unknown)
{
    /// <summary>A newer version of the app has used the database: this one shouldn't.</summary>
    public bool TooNew => Unknown > 0;

    /// <summary>One line for <c>--self-check</c>.</summary>
    public override string ToString()
    {
        var what = $"{Name}{(Version is null ? "" : " " + Version)} ({Location})";
        return !Exists ? $"{what}: not made yet, the API makes it on start"
            : TooNew ? $"{what}: used by a newer version of MeshCore ({Unknown} schema changes this version doesn't know). Use that version, or a backup from before it"
            : Pending > 0 ? $"{what}: reached, {Pending} schema changes to make, the API makes them on start"
            : $"{what}: reached, up to date";
    }
}

/// <summary>
/// Looks at the configured database without changing it (<c>MeshCore.Api --self-check</c>): can it be reached, which
/// version, and is its schema this version's. A database that doesn't exist yet isn't made.
/// </summary>
public static class DatabaseCheck
{
    /// <exception cref="DbException">The database can't be reached; the message says why.</exception>
    public static async Task<DatabaseReport> RunAsync(DatabaseSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var name = settings.Database.Name;
        var location = settings.Database.Location(settings.ConnectionString);
        // Opened as a copy's target: as the API would, without retries and without a lock.
        await using var endpoint = await settings.Database.OpenForCopyAsync(settings, asSource: false, cancellationToken).ConfigureAwait(false);
        await using var db = endpoint.CreateContext();
        if (!await db.GetService<IRelationalDatabaseCreator>().ExistsAsync(cancellationToken).ConfigureAwait(false))
        {
            return new DatabaseReport(name, location, Exists: false, Version: null, Pending: 0, Unknown: 0);
        }

        string? version;
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = settings.Database.VersionQuery;
            version = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }

        var known = db.Database.GetMigrations().ToHashSet(StringComparer.Ordinal);
        var applied = (await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToHashSet(StringComparer.Ordinal);
        return new DatabaseReport(name, location, Exists: true, version,
            Pending: known.Count(m => !applied.Contains(m)), Unknown: applied.Count(m => !known.Contains(m)));
    }
}
