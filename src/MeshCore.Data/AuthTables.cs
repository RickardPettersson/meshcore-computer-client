using Microsoft.EntityFrameworkCore;

namespace MeshCore.Data;

/// <summary>The users and the sign-in system's values as stored (KUBERNETES-PLAN K-01).</summary>
public sealed record AuthRows(IReadOnlyList<UserEntity> Users, IReadOnlyDictionary<string, string> Values);

/// <summary>
/// Reads and saves the <c>Users</c> and <c>AuthValues</c> tables. The API keeps the whole set in memory and saves it as one
/// step; a save changes only the rows that differ, in one transaction.
/// </summary>
public sealed class AuthTables(IDbContextFactory<MeshDbContext> contextFactory)
{
    private readonly IDbContextFactory<MeshDbContext> _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));

    public async Task<AuthRows> ReadAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var users = await db.Users.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        var values = await db.AuthValues.AsNoTracking().ToDictionaryAsync(v => v.Name, v => v.Value, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        return new AuthRows([.. users.OrderBy(u => u.CreatedUtc).ThenBy(u => u.Id, StringComparer.Ordinal)], values);
    }

    /// <summary>Makes the tables hold exactly <paramref name="rows"/>: users and values not in it are removed.</summary>
    public async Task SaveAsync(AuthRows rows, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(rows);
        // MySQL retries dropped connections: the whole transaction is one retriable unit, with a new context each try.
        await using var first = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await first.Database.CreateExecutionStrategy().ExecuteAsync(rows, async (_, state, ct) =>
        {
            await SaveOnceAsync(state, ct).ConfigureAwait(false);
            return true;
        }, verifySucceeded: null, cancellationToken).ConfigureAwait(false);
    }

    private async Task SaveOnceAsync(AuthRows rows, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var existing = await db.Users.ToDictionaryAsync(u => u.Id, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        var wanted = rows.Users.ToDictionary(u => u.Id, StringComparer.Ordinal);
        db.Users.RemoveRange(existing.Values.Where(u => !wanted.ContainsKey(u.Id)));
        // Removals first: a user deleted and another added with the same name in one save keeps the name unique.
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var user in rows.Users)
        {
            if (existing.TryGetValue(user.Id, out var row))
            {
                db.Entry(row).CurrentValues.SetValues(user);
            }
            else
            {
                db.Users.Add(Copy(user));
            }
        }

        var values = await db.AuthValues.ToDictionaryAsync(v => v.Name, StringComparer.Ordinal, cancellationToken).ConfigureAwait(false);
        db.AuthValues.RemoveRange(values.Values.Where(v => !rows.Values.ContainsKey(v.Name)));
        foreach (var (name, value) in rows.Values)
        {
            if (values.TryGetValue(name, out var row))
            {
                row.Value = value;
            }
            else
            {
                db.AuthValues.Add(new AuthValueEntity { Name = name, Value = value });
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static UserEntity Copy(UserEntity u) => new()
    {
        Id = u.Id,
        Username = u.Username,
        NormalizedUsername = u.NormalizedUsername,
        PasswordHash = u.PasswordHash,
        Role = u.Role,
        Enabled = u.Enabled,
        MustChangePassword = u.MustChangePassword,
        SecurityStamp = u.SecurityStamp,
        CreatedUtc = u.CreatedUtc,
        LastLoginUtc = u.LastLoginUtc,
        FailedLogins = u.FailedLogins,
        LockoutEndUtc = u.LockoutEndUtc,
    };
}
