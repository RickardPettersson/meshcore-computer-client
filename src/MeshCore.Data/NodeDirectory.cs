using System.Globalization;
using MeshCore.Protocol;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Data;

/// <summary>A node this app knows: a contact (on the radio or removed since) or one only heard advertising.</summary>
/// <param name="PublicKey">64 hex chars, lowercase.</param>
/// <param name="Latitude">Null when the node shares no position.</param>
/// <param name="Longitude">Null when the node shares no position.</param>
/// <param name="LastHeard">When we last heard its advert (our clock), if we have.</param>
/// <param name="IsContact">A contact (it may have been removed from the radio since), not only heard.</param>
public sealed record KnownNode(string PublicKey, string Name, AdvertType Type, double? Latitude, double? Longitude, DateTimeOffset? LastHeard, bool IsContact)
{
    /// <summary>Repeaters and room servers forward packets, so only they can be a hop in a path. Companions don't.</summary>
    public bool CanForward => Type is AdvertType.Repeater or AdvertType.Room;

    public bool HasPosition => Latitude is not null;
}

/// <summary>
/// Every node the app knows, from the contacts and the heard nodes, both kept in the database. The route map uses it to
/// turn path hashes (the first 1–3 bytes of a public key) into nodes and positions.
/// </summary>
public sealed class NodeDirectory(IDbContextFactory<MeshDbContext> contextFactory)
{
    private readonly IDbContextFactory<MeshDbContext> _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));

    /// <summary>All known nodes. A contact wins over a heard node with the same key.</summary>
    public async Task<IReadOnlyList<KnownNode>> GetAllAsync(CancellationToken cancellationToken = default) =>
        await QueryAsync(null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// The nodes whose public key starts with <paramref name="hash"/>: the candidates for one hop of a path.
    /// </summary>
    /// <param name="hash">1 to 3 bytes as hex (2, 4 or 6 characters), as <c>RawPacket.HopHashes</c> gives them.</param>
    /// <exception cref="ArgumentException">Not 2, 4 or 6 hex characters.</exception>
    public async Task<IReadOnlyList<KnownNode>> FindByHashAsync(string hash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hash);
        if (hash.Length is not (2 or 4 or 6) || !hash.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("A path hash is 1 to 3 bytes as hex: 2, 4 or 6 characters.", nameof(hash));
        }
        return await QueryAsync(hash.ToLower(CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
    }

    private async Task<List<KnownNode>> QueryAsync(string? prefix, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var contacts = await db.Contacts.AsNoTracking()
            .Where(c => prefix == null || c.PublicKey.StartsWith(prefix))
            .Select(c => new { c.PublicKey, c.Name, c.Type, c.Latitude, c.Longitude, c.LastHeard })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var heard = await db.HeardNodes.AsNoTracking()
            .Where(h => prefix == null || h.PublicKey.StartsWith(prefix))
            .Select(h => new { h.PublicKey, h.Name, h.Type, h.Latitude, h.Longitude, h.LastHeard })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var nodes = contacts.Select(c => Node(c.PublicKey, c.Name, c.Type, c.Latitude, c.Longitude, c.LastHeard, isContact: true)).ToList();
        var known = nodes.Select(n => n.PublicKey).ToHashSet(StringComparer.Ordinal);
        nodes.AddRange(heard.Where(h => !known.Contains(h.PublicKey))
            .Select(h => Node(h.PublicKey, h.Name, h.Type, h.Latitude, h.Longitude, h.LastHeard, isContact: false)));
        return [.. nodes.OrderBy(n => n.PublicKey, StringComparer.Ordinal)];
    }

    /// <summary>(0, 0) is MeshCore's "no location", like the contact map treats it.</summary>
    private static KnownNode Node(string key, string name, AdvertType type, double lat, double lon, DateTimeOffset? lastHeard, bool isContact)
    {
        var hasPosition = (lat != 0 || lon != 0) && lat is >= -90 and <= 90 && lon is >= -180 and <= 180;
        return new KnownNode(key, name, type, hasPosition ? lat : null, hasPosition ? lon : null, lastHeard, isContact);
    }
}
