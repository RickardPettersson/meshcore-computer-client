using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace MeshCore.Data;

/// <summary>The copy can't go on; the message says why and what to do.</summary>
public sealed class DatabaseCopyException(string message) : Exception(message);

/// <summary>
/// One end of a copy (<c>MeshCore.Api migrate-database</c>): a database opened by its own project for copying, without
/// retries. A source may hold a lock while open, so nothing else writes to it during the copy.
/// </summary>
public sealed class CopyEndpoint(DatabaseSettings settings, DbContextOptions<MeshDbContext> options, IAsyncDisposable? hold = null) : IAsyncDisposable
{
    public DatabaseSettings Settings { get; } = settings ?? throw new ArgumentNullException(nameof(settings));

    public MeshDbContext CreateContext() => new(options);

    public ValueTask DisposeAsync() => hold?.DisposeAsync() ?? ValueTask.CompletedTask;
}

/// <summary>A table as the copy sees it: rows, the highest ID (tables with one), and a SHA-256 over every row's values.</summary>
public sealed record TableSummary(string Table, long Rows, long? HighestId, string Checksum);

/// <summary>
/// Copies everything from one database to another, provider to provider (docs/DATABASE-PLAN.md, section 4): the target's
/// own migrations make the schema, the rows go over in batches with their IDs, and both sides are then compared row by row.
/// The source is only read.
/// </summary>
public static class DatabaseCopy
{
    public const int BatchSize = 1000;

    private static readonly JsonSerializerOptions Json = new();

    /// <summary>The tables in copy order: messages before their routes.</summary>
    public static IReadOnlyList<string> Tables { get; } =
        ["Users", "AuthValues", "PlatformSettings", "Channels", "Contacts", "HeardNodes", "Messages", "MessageRoutes", "ReadMarkers", "BatteryReadings"];

    /// <summary>The source must have the app's schema, fully up to date: the copy doesn't change it.</summary>
    public static async Task CheckSourceAsync(CopyEndpoint source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        await using var db = source.CreateContext();
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(cancellationToken).ConfigureAwait(false) || !await creator.HasTablesAsync(cancellationToken).ConfigureAwait(false))
        {
            throw new DatabaseCopyException($"{source.Settings.Describe()} has no data to copy.");
        }
        var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken).ConfigureAwait(false)).ToList();
        if (pending.Count > 0)
        {
            throw new DatabaseCopyException(
                $"{source.Settings.Describe()} isn't up to date ({pending.Count} changes behind this version). Start this version of the API on it once, stop it, then copy.");
        }
    }

    /// <summary>Empty: no database yet, no tables, or the app's tables with no rows (an empty schema).</summary>
    public static async Task<bool> TargetIsEmptyAsync(CopyEndpoint target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        await using var db = target.CreateContext();
        var creator = db.GetService<IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync(cancellationToken).ConfigureAwait(false) || !await creator.HasTablesAsync(cancellationToken).ConfigureAwait(false))
        {
            return true;
        }
        try
        {
            if (!(await db.Database.GetAppliedMigrationsAsync(cancellationToken).ConfigureAwait(false)).Any())
            {
                return false; // tables, but not ours
            }
            foreach (var summary in await SummarizeAsync(target, cancellationToken).ConfigureAwait(false))
            {
                if (summary.Rows > 0)
                {
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex) when (ex is DbException or InvalidOperationException)
        {
            return false; // an older or foreign schema: not something to copy into
        }
    }

    /// <summary>Makes the app's schema in the target with the target's own migrations, as the API would.</summary>
    public static async Task CreateSchemaAsync(CopyEndpoint target, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        await using var db = target.CreateContext();
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Copies every table in batches, IDs included, then sets the target's next IDs past the highest.</summary>
    /// <param name="progress">Table, rows copied, rows in all; after each batch.</param>
    public static async Task CopyAsync(CopyEndpoint source, CopyEndpoint target, Action<string, long, long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        await CopyByKeyAsync(source, target, db => db.Users, "Users", u => u.Id, progress, cancellationToken).ConfigureAwait(false);
        // The token-signing key goes too. It's encrypted with the source API's keys: an API elsewhere can't read it and makes a new one.
        await CopyByKeyAsync(source, target, db => db.AuthValues, "AuthValues", v => v.Name, progress, cancellationToken).ConfigureAwait(false);
        await CopyByKeyAsync(source, target, db => db.PlatformSettings, "PlatformSettings", s => s.Name, progress, cancellationToken).ConfigureAwait(false);
        await CopyByKeyAsync(source, target, db => db.Channels, "Channels", c => c.Index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), progress, cancellationToken).ConfigureAwait(false);
        await CopyByKeyAsync(source, target, db => db.Contacts, "Contacts", c => c.PublicKey, progress, cancellationToken).ConfigureAwait(false);
        await CopyByKeyAsync(source, target, db => db.HeardNodes, "HeardNodes", h => h.PublicKey, progress, cancellationToken).ConfigureAwait(false);
        var highest = new Dictionary<string, long>
        {
            ["Messages"] = await CopyByIdAsync(source, target, db => db.Messages, "Messages", m => m.Id, progress, cancellationToken).ConfigureAwait(false),
            ["MessageRoutes"] = await CopyByIdAsync(source, target, db => db.MessageRoutes, "MessageRoutes", r => r.Id, progress, cancellationToken).ConfigureAwait(false),
        };
        await CopyByKeyAsync(source, target, db => db.ReadMarkers, "ReadMarkers", r => r.UserId + "\n" + r.ConversationKey, progress, cancellationToken).ConfigureAwait(false);
        highest["BatteryReadings"] = await CopyByIdAsync(source, target, db => db.BatteryReadings, "BatteryReadings", b => b.Id, progress, cancellationToken).ConfigureAwait(false);

        await using var db = target.CreateContext();
        await target.Settings.Database.SetNextIdsAsync(db, highest, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Every table's rows, highest ID and checksum, read in key order.</summary>
    public static async Task<IReadOnlyList<TableSummary>> SummarizeAsync(CopyEndpoint endpoint, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        return
        [
            await SummarizeByKeyAsync(endpoint, db => db.Users, "Users", u => u.Id, cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.AuthValues, "AuthValues", v => v.Name, cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.PlatformSettings, "PlatformSettings", s => s.Name, cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.Channels, "Channels", c => c.Index.ToString("D3", System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.Contacts, "Contacts", c => c.PublicKey, cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.HeardNodes, "HeardNodes", h => h.PublicKey, cancellationToken).ConfigureAwait(false),
            await SummarizeByIdAsync(endpoint, db => db.Messages, "Messages", m => m.Id, cancellationToken).ConfigureAwait(false),
            await SummarizeByIdAsync(endpoint, db => db.MessageRoutes, "MessageRoutes", r => r.Id, cancellationToken).ConfigureAwait(false),
            await SummarizeByKeyAsync(endpoint, db => db.ReadMarkers, "ReadMarkers", r => r.UserId + "\n" + r.ConversationKey, cancellationToken).ConfigureAwait(false),
            await SummarizeByIdAsync(endpoint, db => db.BatteryReadings, "BatteryReadings", b => b.Id, cancellationToken).ConfigureAwait(false),
        ];
    }

    /// <summary>What differs between the two sides; empty when the copy is exact.</summary>
    public static IReadOnlyList<string> Compare(IReadOnlyList<TableSummary> source, IReadOnlyList<TableSummary> target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var differences = new List<string>();
        foreach (var s in source)
        {
            var t = target.FirstOrDefault(x => x.Table == s.Table);
            if (t is null)
            {
                differences.Add($"{s.Table}: missing in the target");
            }
            else if (t.Rows != s.Rows)
            {
                differences.Add($"{s.Table}: {s.Rows} rows in the source, {t.Rows} in the target");
            }
            else if (t.HighestId != s.HighestId)
            {
                differences.Add($"{s.Table}: highest ID {s.HighestId} in the source, {t.HighestId} in the target");
            }
            else if (t.Checksum != s.Checksum)
            {
                differences.Add($"{s.Table}: the same number of rows, but their values differ (checksum)");
            }
        }
        return differences;
    }

    // Tables with a text or small key are small (contacts, channels, heard nodes, read markers): read whole, sorted here so
    // the order doesn't depend on the database's collation.
    private static async Task CopyByKeyAsync<T>(CopyEndpoint source, CopyEndpoint target, Func<MeshDbContext, DbSet<T>> set, string table,
        Func<T, string> key, Action<string, long, long>? progress, CancellationToken cancellationToken) where T : class
    {
        List<T> rows;
        await using (var db = source.CreateContext())
        {
            rows = [.. (await set(db).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false)).OrderBy(key, StringComparer.Ordinal)];
        }
        long done = 0;
        foreach (var batch in rows.Chunk(BatchSize))
        {
            await InsertAsync(target, set, table, batch, cancellationToken).ConfigureAwait(false);
            done += batch.Length;
            progress?.Invoke(table, done, rows.Count);
        }
        if (rows.Count == 0)
        {
            progress?.Invoke(table, 0, 0);
        }
    }

    /// <summary>Copies a table with a numeric ID in ID order, a batch at a time; returns the highest ID (0 when empty).</summary>
    private static async Task<long> CopyByIdAsync<T>(CopyEndpoint source, CopyEndpoint target, Func<MeshDbContext, DbSet<T>> set, string table,
        System.Linq.Expressions.Expression<Func<T, long>> id, Action<string, long, long>? progress, CancellationToken cancellationToken) where T : class
    {
        long total;
        await using (var db = source.CreateContext())
        {
            total = await set(db).LongCountAsync(cancellationToken).ConfigureAwait(false);
        }
        var getId = id.Compile();
        long last = 0, done = 0;
        while (true)
        {
            List<T> batch;
            await using (var db = source.CreateContext())
            {
                batch = await set(db).AsNoTracking().Where(After(id, last)).OrderBy(id).Take(BatchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
            }
            if (batch.Count == 0)
            {
                break;
            }
            await InsertAsync(target, set, table, batch, cancellationToken).ConfigureAwait(false);
            last = getId(batch[^1]);
            done += batch.Count;
            progress?.Invoke(table, done, total);
        }
        if (done == 0)
        {
            progress?.Invoke(table, 0, 0);
        }
        return last;
    }

    private static async Task InsertAsync<T>(CopyEndpoint target, Func<MeshDbContext, DbSet<T>> set, string table, IEnumerable<T> rows, CancellationToken cancellationToken)
        where T : class
    {
        await using var db = target.CreateContext();
        set(db).AddRange(rows);
        try
        {
            await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateException ex)
        {
            throw new DatabaseCopyException($"Copying {table} into {target.Settings.Describe()} failed: {ex.GetBaseException().Message}");
        }
    }

    private static async Task<TableSummary> SummarizeByKeyAsync<T>(CopyEndpoint endpoint, Func<MeshDbContext, DbSet<T>> set, string table,
        Func<T, string> key, CancellationToken cancellationToken) where T : class
    {
        await using var db = endpoint.CreateContext();
        var rows = (await set(db).AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false)).OrderBy(key, StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long count = 0;
        foreach (var row in rows)
        {
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(row, Json));
            count++;
        }
        return new TableSummary(table, count, null, Convert.ToHexString(hash.GetHashAndReset()));
    }

    private static async Task<TableSummary> SummarizeByIdAsync<T>(CopyEndpoint endpoint, Func<MeshDbContext, DbSet<T>> set, string table,
        System.Linq.Expressions.Expression<Func<T, long>> id, CancellationToken cancellationToken) where T : class
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var getId = id.Compile();
        long last = 0, count = 0;
        while (true)
        {
            List<T> batch;
            await using (var db = endpoint.CreateContext())
            {
                batch = await set(db).AsNoTracking().Where(After(id, last)).OrderBy(id).Take(BatchSize).ToListAsync(cancellationToken).ConfigureAwait(false);
            }
            if (batch.Count == 0)
            {
                break;
            }
            foreach (var row in batch)
            {
                hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(row, Json));
            }
            count += batch.Count;
            last = getId(batch[^1]);
        }
        return new TableSummary(table, count, count == 0 ? null : last, Convert.ToHexString(hash.GetHashAndReset()));
    }

    /// <summary><c>row =&gt; id(row) &gt; last</c>, as an expression the database can run.</summary>
    private static System.Linq.Expressions.Expression<Func<T, bool>> After<T>(System.Linq.Expressions.Expression<Func<T, long>> id, long last) =>
        System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(
            System.Linq.Expressions.Expression.GreaterThan(id.Body, System.Linq.Expressions.Expression.Constant(last)), id.Parameters);
}
