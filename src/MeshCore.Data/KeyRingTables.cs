using Microsoft.EntityFrameworkCore;

namespace MeshCore.Data;

/// <summary>One stored key ring element: its name and XML.</summary>
public sealed record KeyRingElement(string Name, string Xml);

/// <summary>
/// Reads and adds the Data Protection keys in the <c>KeyRings</c> table (KUBERNETES-PLAN K-02). Elements are only ever
/// added, never changed: ASP.NET Core revokes a key by adding a revocation element. The synchronous methods are for
/// Data Protection's own repository interface, which is synchronous.
/// </summary>
public sealed class KeyRingTables(IDbContextFactory<MeshDbContext> contextFactory, TimeProvider? time = null)
{
    /// <summary>The longest element stored. A key is about 1 KB, 3 KB encrypted with a certificate.</summary>
    public const int MaxXmlLength = 16 * 1024;

    /// <summary>The longest element name.</summary>
    public const int MaxNameLength = 128;

    private readonly IDbContextFactory<MeshDbContext> _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public IReadOnlyList<KeyRingElement> Read(string ring)
    {
        CheckRing(ring);
        using var db = _contextFactory.CreateDbContext();
        return [.. db.KeyRings.AsNoTracking().Where(k => k.Ring == ring).OrderBy(k => k.CreatedUtc).ThenBy(k => k.Name)
            .Select(k => new KeyRingElement(k.Name, k.Xml))];
    }

    public async Task<IReadOnlyList<KeyRingElement>> ReadAsync(string ring, CancellationToken cancellationToken = default)
    {
        CheckRing(ring);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.KeyRings.AsNoTracking().Where(k => k.Ring == ring).OrderBy(k => k.CreatedUtc).ThenBy(k => k.Name)
            .Select(k => new KeyRingElement(k.Name, k.Xml)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Adds an element. False when the ring already has one by that name (it is left as it was).</summary>
    public bool Add(string ring, KeyRingElement element) => AddAsync(ring, element, sync: true, CancellationToken.None).GetAwaiter().GetResult();

    /// <inheritdoc cref="Add"/>
    public Task<bool> AddAsync(string ring, KeyRingElement element, CancellationToken cancellationToken = default) =>
        AddAsync(ring, element, sync: false, cancellationToken);

    private async Task<bool> AddAsync(string ring, KeyRingElement element, bool sync, CancellationToken cancellationToken)
    {
        CheckRing(ring);
        ArgumentNullException.ThrowIfNull(element);
        CheckElement(element);
        await using var db = sync ? _contextFactory.CreateDbContext() : await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await ExistsAsync(db, ring, element.Name, sync, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        db.KeyRings.Add(new KeyRingEntity { Ring = ring, Name = element.Name, Xml = element.Xml, CreatedUtc = _time.GetUtcNow() });
        try
        {
            if (sync)
            {
                db.SaveChanges();
            }
            else
            {
                await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            return true;
        }
        catch (DbUpdateException)
        {
            // Another replica (or a retried save) added it first.
            await using var again = sync ? _contextFactory.CreateDbContext() : await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
            if (await ExistsAsync(again, ring, element.Name, sync, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
            throw;
        }
    }

    private static async Task<bool> ExistsAsync(MeshDbContext db, string ring, string name, bool sync, CancellationToken cancellationToken) =>
        sync
            ? db.KeyRings.Any(k => k.Ring == ring && k.Name == name)
            : await db.KeyRings.AnyAsync(k => k.Ring == ring && k.Name == name, cancellationToken).ConfigureAwait(false);

    /// <summary>Throws <see cref="ArgumentException"/> for a name or XML the table can't hold.</summary>
    public static void CheckElement(KeyRingElement element)
    {
        ArgumentNullException.ThrowIfNull(element);
        if (string.IsNullOrWhiteSpace(element.Name) || element.Name.Length > MaxNameLength || element.Name.Any(char.IsControl))
        {
            throw new ArgumentException($"A key ring element needs a name of 1 to {MaxNameLength} characters.", nameof(element));
        }
        if (string.IsNullOrWhiteSpace(element.Xml) || element.Xml.Length > MaxXmlLength)
        {
            throw new ArgumentException($"A key ring element needs XML of at most {MaxXmlLength} characters.", nameof(element));
        }
    }

    private static void CheckRing(string ring)
    {
        if (ring is not (KeyRingNames.Api or KeyRingNames.Website))
        {
            throw new ArgumentException($"Unknown key ring: {ring}", nameof(ring));
        }
    }
}
