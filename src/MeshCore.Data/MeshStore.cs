using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.EntityFrameworkCore;

namespace MeshCore.Data;

/// <summary>
/// Persists what the radio reports. Safe to use from singletons: every call opens its own context.
/// </summary>
public sealed class MeshStore(IDbContextFactory<MeshDbContext> contextFactory, TimeProvider? timeProvider = null)
{
    private readonly IDbContextFactory<MeshDbContext> _contextFactory = contextFactory ?? throw new ArgumentNullException(nameof(contextFactory));
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>Creates the database or upgrades it to the latest migration.</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Database.MigrateAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The database software's version, from <paramref name="versionQuery"/> (<see cref="IMeshDatabase.VersionQuery"/>).</summary>
    public async Task<string?> DatabaseVersionAsync(string versionQuery, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = versionQuery;
        return Convert.ToString(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);
    }

    // ---- Platform settings --------------------------------------------------

    /// <summary>A platform setting (<see cref="PlatformSettingNames"/>), or null when none has been saved.</summary>
    public async Task<string?> GetPlatformSettingAsync(string name, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.PlatformSettings.AsNoTracking().Where(s => s.Name == name).Select(s => s.Value)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Saves a platform setting (<see cref="PlatformSettingNames"/>), adding it when it isn't there yet.</summary>
    public async Task SetPlatformSettingAsync(string name, string value, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.PlatformSettings.FindAsync([name], cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            db.PlatformSettings.Add(new PlatformSettingEntity { Name = name, Value = value });
        }
        else
        {
            row.Value = value;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Contacts -----------------------------------------------------------

    /// <summary>
    /// Saves contacts from the radio. With <paramref name="fullList"/>, contacts not in the list are
    /// marked as no longer on the radio (kept for message history).
    /// </summary>
    public async Task SaveContactsAsync(IEnumerable<Contact> contacts, bool fullList, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        var now = _time.GetUtcNow();
        var incoming = contacts.GroupBy(c => c.PublicKey.Hex).ToDictionary(g => g.Key, g => g.Last());

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var keys = incoming.Keys.ToList();
        var existing = fullList
            ? await db.Contacts.ToDictionaryAsync(c => c.PublicKey, cancellationToken).ConfigureAwait(false)
            : await db.Contacts.Where(c => keys.Contains(c.PublicKey)).ToDictionaryAsync(c => c.PublicKey, cancellationToken).ConfigureAwait(false);

        foreach (var (key, contact) in incoming)
        {
            if (!existing.TryGetValue(key, out var row))
            {
                row = new ContactEntity { PublicKey = key, KeyPrefix = contact.PublicKey.Prefix.Hex, Name = contact.Name, FirstSeen = now };
                db.Contacts.Add(row);
            }
            Apply(row, contact, now);
        }

        if (fullList)
        {
            foreach (var gone in existing.Values.Where(r => r.IsOnRadio && !incoming.ContainsKey(r.PublicKey)))
            {
                gone.IsOnRadio = false;
                gone.UpdatedAt = now;
            }
        }

        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Records that we heard an advert from a contact.</summary>
    public async Task MarkHeardAsync(PublicKey key, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.Contacts.Where(c => c.PublicKey == key.Hex)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.LastHeard, _time.GetUtcNow()), cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ContactEntity>> GetContactsAsync(bool includeRemoved = false, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Contacts.AsNoTracking()
            .Where(c => includeRemoved || c.IsOnRadio)
            .OrderBy(c => c.Name).ThenBy(c => c.PublicKey) // ties in the same order on every database
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Finds a contact by exact name (case-insensitive) or key prefix; null if none or ambiguous.</summary>
    public async Task<ContactEntity?> FindContactAsync(string nameOrKey, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nameOrKey);
        var contacts = await GetContactsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        var key = nameOrKey.Trim().ToLowerInvariant();
        var byName = contacts.Where(c => string.Equals(c.Name, nameOrKey.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
        var matches = byName.Count > 0 ? byName : contacts.Where(c => c.PublicKey.StartsWith(key, StringComparison.Ordinal)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    private static void Apply(ContactEntity row, Contact c, DateTimeOffset now)
    {
        row.Name = c.Name;
        row.Type = c.Type;
        row.Flags = c.Flags;
        row.OutPathLength = c.OutPathLength.Raw;
        row.OutPath = c.OutPath.ToArray();
        row.Latitude = c.Latitude;
        row.Longitude = c.Longitude;
        row.LastAdvert = c.LastAdvert;
        row.LastModified = c.LastModified;
        row.IsOnRadio = true;
        row.UpdatedAt = now;
    }

    // ---- Message routes -----------------------------------------------------------

    /// <summary>
    /// Adds heard copies to a message, numbered after the ones it already has, in the order they were heard.
    /// <see cref="MessageRouteEntity.MessageId"/> and <see cref="MessageRouteEntity.CopyNumber"/> are set here.
    /// </summary>
    public async Task AddMessageRoutesAsync(long messageId, IEnumerable<MessageRouteEntity> copies, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(copies);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var next = await db.MessageRoutes.Where(r => r.MessageId == messageId)
            .Select(r => (int?)r.CopyNumber).MaxAsync(cancellationToken).ConfigureAwait(false) ?? 0;
        foreach (var copy in copies.OrderBy(c => c.ReceivedAt))
        {
            copy.Id = 0;
            copy.MessageId = messageId;
            copy.CopyNumber = ++next;
            db.MessageRoutes.Add(copy);
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>A message's heard copies, first heard first.</summary>
    public async Task<IReadOnlyList<MessageRouteEntity>> GetMessageRoutesAsync(long messageId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.MessageRoutes.AsNoTracking().Where(r => r.MessageId == messageId)
            .OrderBy(r => r.CopyNumber).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Of <paramref name="messageIds"/>, the ones that have at least one heard copy.</summary>
    public async Task<IReadOnlySet<long>> GetMessagesWithRoutesAsync(IEnumerable<long> messageIds, CancellationToken cancellationToken = default)
    {
        var ids = messageIds.ToList();
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return (await db.MessageRoutes.Where(r => ids.Contains(r.MessageId)).Select(r => r.MessageId).Distinct()
            .ToListAsync(cancellationToken).ConfigureAwait(false)).ToHashSet();
    }

    /// <summary>One message by id, or null.</summary>
    public async Task<MessageEntity?> GetMessageAsync(long id, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Messages.AsNoTracking().SingleOrDefaultAsync(m => m.Id == id, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The newest received direct messages from a contact that have a route, newest first.</summary>
    public async Task<IReadOnlyList<MessageEntity>> GetLatestRoutedFromAsync(string keyPrefix, int take, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var routed = db.MessageRoutes.Select(r => r.MessageId);
        return await db.Messages.AsNoTracking()
            .Where(m => m.Kind == MessageKind.Direct && m.Direction == MessageDirection.Incoming && m.ContactKeyPrefix == keyPrefix && routed.Contains(m.Id))
            .OrderByDescending(m => m.Id).Take(take)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Removes copies heard before <paramref name="before"/>. Returns how many.</summary>
    public async Task<int> PruneMessageRoutesAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.MessageRoutes.Where(r => r.ReceivedAt < before).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Heard nodes (not contacts) ----------------------------------------------

    /// <summary>The most heard nodes kept; the ones heard longest ago go first.</summary>
    public const int MaxHeardNodes = 1000;

    /// <summary>Saves a node heard advertising that isn't a contact, or updates its name and position.</summary>
    public async Task SaveHeardNodeAsync(Contact node, DateTimeOffset heardAt, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(node);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.HeardNodes.FindAsync([node.PublicKey.Hex], cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new HeardNodeEntity { PublicKey = node.PublicKey.Hex, Name = node.Name, FirstHeard = heardAt };
            db.HeardNodes.Add(row);
        }
        row.Name = node.Name;
        row.Type = node.Type;
        row.Flags = node.Flags;
        row.OutPathLength = node.OutPathLength.Raw;
        row.OutPath = node.OutPath.ToArray();
        row.Latitude = node.Latitude;
        row.Longitude = node.Longitude;
        row.LastAdvert = node.LastAdvert;
        row.LastModified = node.LastModified;
        row.LastHeard = heardAt;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await TrimHeardNodesAsync(db, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Saves a node from an advert the radio overheard (its signature already checked), for the route map: a repeater
    /// that isn't a contact gets a name and a place. Contacts are left alone (the radio keeps them), and so is a node
    /// whose stored advert is as new or newer, so an old advert sent again can't move it back.
    /// </summary>
    /// <param name="advertAt">When the node advertised, by its own clock.</param>
    /// <returns>True when the node was added or updated.</returns>
    public async Task<bool> SaveOverheardNodeAsync(
        PublicKey key, AdvertType type, string? name, double? latitude, double? longitude, DateTimeOffset advertAt, DateTimeOffset heardAt,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        if (await db.Contacts.AnyAsync(c => c.PublicKey == key.Hex, cancellationToken).ConfigureAwait(false))
        {
            return false;
        }
        var row = await db.HeardNodes.FindAsync([key.Hex], cancellationToken).ConfigureAwait(false);
        if (row is not null && row.LastAdvert >= advertAt)
        {
            return false;
        }
        if (row is null)
        {
            row = new HeardNodeEntity { PublicKey = key.Hex, Name = "", OutPathLength = PathLength.NoneValue, FirstHeard = heardAt };
            db.HeardNodes.Add(row);
        }
        row.Name = name is { Length: > 0 } ? name : row.Name is { Length: > 0 } known ? known : key.Hex[..8];
        row.Type = type;
        row.Latitude = latitude ?? 0;
        row.Longitude = longitude ?? 0;
        row.LastAdvert = advertAt;
        row.LastModified = heardAt;
        row.LastHeard = heardAt;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await TrimHeardNodesAsync(db, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Keeps the <see cref="MaxHeardNodes"/> most recently heard. The keys to drop are read first: MySQL can't
    /// delete with a <c>LIMIT</c> subquery ("doesn't yet support 'LIMIT &amp; IN/ALL/ANY/SOME subquery'").</summary>
    private static async Task TrimHeardNodesAsync(MeshDbContext db, CancellationToken cancellationToken)
    {
        if (await db.HeardNodes.CountAsync(cancellationToken).ConfigureAwait(false) <= MaxHeardNodes)
        {
            return;
        }
        var drop = await db.HeardNodes.OrderByDescending(h => h.LastHeard).ThenBy(h => h.PublicKey)
            .Skip(MaxHeardNodes).Take(10_000).Select(h => h.PublicKey)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        await db.HeardNodes.Where(h => drop.Contains(h.PublicKey)).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Heard nodes that aren't contacts on the radio, most recently heard first.</summary>
    public async Task<IReadOnlyList<HeardNodeEntity>> GetHeardNodesAsync(int limit, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var contacts = db.Contacts.Where(c => c.IsOnRadio).Select(c => c.PublicKey);
        return await db.HeardNodes.AsNoTracking()
            .Where(h => !contacts.Contains(h.PublicKey))
            .OrderByDescending(h => h.LastHeard).ThenBy(h => h.PublicKey) // ties in the same order on every database
            .Take(limit)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<HeardNodeEntity?> FindHeardNodeAsync(PublicKey key, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.HeardNodes.AsNoTracking().SingleOrDefaultAsync(h => h.PublicKey == key.Hex, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Forgets a heard node, once it's a contact (the contact holds it from then on).</summary>
    public async Task RemoveHeardNodeAsync(PublicKey key, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await db.HeardNodes.Where(h => h.PublicKey == key.Hex).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Marks or unmarks a contact as "my device". False if there's no such contact.</summary>
    public async Task<bool> SetMineAsync(string publicKey, bool mine, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(publicKey);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var key = publicKey.ToLowerInvariant();
        return await db.Contacts.Where(c => c.PublicKey == key)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.IsMine, mine), cancellationToken).ConfigureAwait(false) > 0;
    }

    // ---- Battery history ------------------------------------------------------

    /// <summary>Stores one battery check; <paramref name="millivolts"/> null = the node didn't answer.</summary>
    public Task<BatteryReadingEntity> AddBatteryReadingAsync(string node, int? millivolts, string? note, CancellationToken cancellationToken = default) =>
        AddBatteryReadingAsync(node, millivolts, null, note, cancellationToken);

    /// <summary>Stores one battery check, with the temperature the node reported along with it (if any).</summary>
    public async Task<BatteryReadingEntity> AddBatteryReadingAsync(string node, int? millivolts, double? temperatureC, string? note,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(node);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = new BatteryReadingEntity
        {
            Node = node.ToLowerInvariant(),
            At = _time.GetUtcNow(),
            Millivolts = millivolts,
            TemperatureC = temperatureC is { } t ? Math.Round(t, 1, MidpointRounding.AwayFromZero) : null,
            Note = note is { Length: > 64 } ? note[..64] : note,
        };
        db.BatteryReadings.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>A node's checks since <paramref name="since"/>, oldest first.</summary>
    public async Task<IReadOnlyList<BatteryReadingEntity>> GetBatteryReadingsAsync(string node, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(node);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var key = node.ToLowerInvariant();
        return await db.BatteryReadings.AsNoTracking()
            .Where(b => b.Node == key && b.At >= since)
            .OrderBy(b => b.At).ThenBy(b => b.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Each node's latest check, and its latest check that got an answer.</summary>
    public async Task<IReadOnlyDictionary<string, (BatteryReadingEntity Latest, BatteryReadingEntity? LastAnswer)>> GetLatestBatteryReadingsAsync(
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var latestIds = await db.BatteryReadings.GroupBy(b => b.Node).Select(g => g.Max(b => b.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        var answeredIds = await db.BatteryReadings.Where(b => b.Millivolts != null).GroupBy(b => b.Node).Select(g => g.Max(b => b.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var ids = latestIds.Concat(answeredIds).ToHashSet();
        var rows = await db.BatteryReadings.AsNoTracking().Where(b => ids.Contains(b.Id)).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.GroupBy(b => b.Node).ToDictionary(
            g => g.Key,
            g => (g.MaxBy(b => b.Id)!, g.Where(b => b.Millivolts != null).MaxBy(b => b.Id)));
    }

    /// <summary>Deletes checks older than <paramref name="before"/>. Returns how many.</summary>
    public async Task<int> PruneBatteryReadingsAsync(DateTimeOffset before, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.BatteryReadings.Where(b => b.At < before).ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Channels -----------------------------------------------------------

    /// <summary>Replaces the stored channel list with what the radio has configured.</summary>
    public async Task SaveChannelsAsync(IEnumerable<ChannelInfo> channels, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var now = _time.GetUtcNow();
        var configured = channels.Where(c => !c.IsEmpty).ToDictionary(c => c.Index);

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.Channels.ToListAsync(cancellationToken).ConfigureAwait(false);
        db.Channels.RemoveRange(rows.Where(r => !configured.ContainsKey(r.Index)));
        foreach (var channel in configured.Values)
        {
            var row = rows.FirstOrDefault(r => r.Index == channel.Index);
            if (row is null)
            {
                db.Channels.Add(new ChannelEntity { Index = channel.Index, Name = channel.Name, UpdatedAt = now });
            }
            else if (row.Name != channel.Name)
            {
                row.Name = channel.Name;
                row.UpdatedAt = now;
            }
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ChannelEntity>> GetChannelsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.Channels.AsNoTracking().OrderBy(c => c.Index).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Incoming messages --------------------------------------------------

    /// <summary>
    /// Stores a message popped from the radio. Returns null for frame types that aren't messages, and for a direct
    /// message that's already stored: a sender that gets no delivery tick back sends the message again, with the same
    /// time and text, and the radio hands over every copy (each attempt is a new packet to it).
    /// </summary>
    public async Task<MessageEntity?> SaveIncomingAsync(MeshFrame frame, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var now = _time.GetUtcNow();

        MessageEntity row;
        switch (frame)
        {
            case ContactMessage m:
                var prefix = m.SenderPrefix.Hex;
                var signer = m.SignerPrefix?.Hex;
                if (await db.Messages.AsNoTracking().AnyAsync(x => x.Kind == MessageKind.Direct
                        && x.Direction == MessageDirection.Incoming && x.ContactKeyPrefix == prefix
                        && x.SenderTimestamp == m.SenderTimestamp && x.SignerPrefix == signer && x.Text == m.Text,
                        cancellationToken).ConfigureAwait(false))
                {
                    return null; // sent again: shown once
                }
                var name = await db.Contacts.AsNoTracking().Where(c => c.KeyPrefix == prefix)
                    .Select(c => c.Name).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
                row = new MessageEntity
                {
                    Kind = MessageKind.Direct,
                    ContactKeyPrefix = prefix,
                    SenderName = name,
                    Text = m.Text,
                    TextType = m.TextType,
                    SignerPrefix = signer,
                    SenderTimestamp = m.SenderTimestamp,
                    Snr = m.Snr,
                    Hops = HopsOf(m.PathLength),
                };
                break;

            case ChannelMessage m:
                row = new MessageEntity
                {
                    Kind = MessageKind.Channel,
                    ChannelIndex = m.ChannelIndex,
                    SenderName = m.SenderName,
                    Text = m.Body,
                    TextType = m.TextType,
                    SenderTimestamp = m.SenderTimestamp,
                    Snr = m.Snr,
                    Hops = HopsOf(m.PathLength),
                };
                break;

            default:
                return null;
        }

        row.Direction = MessageDirection.Incoming;
        row.ReceivedAt = now;
        row.Status = DeliveryStatus.None;
        db.Messages.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    private static int? HopsOf(PathLength path) => path.IsNone ? null : path.HopCount;

    // ---- Outgoing messages --------------------------------------------------

    /// <summary>Stores an outgoing message as <see cref="DeliveryStatus.Sending"/> before it goes to the radio.</summary>
    public async Task<MessageEntity> SaveOutgoingAsync(
        MessageKind kind, string? contactKeyPrefix, byte? channelIndex, string senderName, string text, string? userId,
        Protocol.TextType textType = Protocol.TextType.Plain, CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        var row = new MessageEntity
        {
            Kind = kind,
            Direction = MessageDirection.Outgoing,
            ContactKeyPrefix = contactKeyPrefix,
            ChannelIndex = channelIndex,
            SenderName = senderName,
            Text = text,
            SenderTimestamp = now,
            ReceivedAt = now,
            Status = DeliveryStatus.Sending,
            TextType = textType,
            SentByUserId = userId,
        };

        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        db.Messages.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>The radio accepted the message. For direct messages, start waiting for the ACK.</summary>
    public Task<MessageEntity?> MarkSentAsync(long id, MessageSent? sent, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, row =>
        {
            row.Status = DeliveryStatus.Sent;
            if (sent is not null)
            {
                row.ExpectedAck = sent.ExpectedAck;
                row.Flooded = sent.Flooded;
                row.AckDeadline = _time.GetUtcNow() + sent.EstimatedTimeout;
            }
        }, cancellationToken);

    public Task<MessageEntity?> MarkFailedAsync(long id, string error, CancellationToken cancellationToken = default) =>
        UpdateAsync(id, row =>
        {
            row.Status = DeliveryStatus.Failed;
            row.Error = error.Length > 256 ? error[..256] : error;
        }, cancellationToken);

    /// <summary>Matches an ACK push to the message waiting for it. Returns the message, or null if none matched.</summary>
    public async Task<MessageEntity?> MarkDeliveredAsync(SendConfirmedPush ack, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ack);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Messages
            .Where(m => m.ExpectedAck == ack.AckCode && m.Direction == MessageDirection.Outgoing
                        && (m.Status == DeliveryStatus.Sent || m.Status == DeliveryStatus.NotConfirmed))
            .OrderByDescending(m => m.Id)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }

        row.Status = DeliveryStatus.Delivered;
        row.RoundTripMs = (int)ack.RoundTrip.TotalMilliseconds;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    /// <summary>Marks direct messages whose ACK deadline passed as <see cref="DeliveryStatus.NotConfirmed"/>.</summary>
    public async Task<IReadOnlyList<MessageEntity>> ExpireUnconfirmedAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow();
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var overdue = await db.Messages
            .Where(m => m.Status == DeliveryStatus.Sent && m.AckDeadline != null && m.AckDeadline < now)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        foreach (var row in overdue)
        {
            row.Status = DeliveryStatus.NotConfirmed;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return overdue;
    }

    private async Task<MessageEntity?> UpdateAsync(long id, Action<MessageEntity> change, CancellationToken cancellationToken)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var row = await db.Messages.FindAsync([id], cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            return null;
        }
        change(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return row;
    }

    // ---- Read markers (per user) ----------------------------------------------

    /// <summary>Records that <paramref name="userId"/> has read <paramref name="conversationKey"/> up to
    /// <paramref name="messageId"/>. Never moves backwards.</summary>
    public async Task MarkReadAsync(string userId, string conversationKey, long messageId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(conversationKey);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var marker = await db.ReadMarkers.FindAsync([userId, conversationKey], cancellationToken).ConfigureAwait(false);
        if (marker is null)
        {
            db.ReadMarkers.Add(new ReadMarkerEntity { UserId = userId, ConversationKey = conversationKey, LastReadMessageId = messageId });
        }
        else if (messageId > marker.LastReadMessageId)
        {
            marker.LastReadMessageId = messageId;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Mutes or unmutes a conversation for one user. Read state is kept as it is.</summary>
    public async Task SetMutedAsync(string userId, string conversationKey, bool muted, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(userId);
        ArgumentException.ThrowIfNullOrEmpty(conversationKey);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var marker = await db.ReadMarkers.FindAsync([userId, conversationKey], cancellationToken).ConfigureAwait(false);
        if (marker is null)
        {
            if (!muted)
            {
                return;
            }
            db.ReadMarkers.Add(new ReadMarkerEntity { UserId = userId, ConversationKey = conversationKey, IsMuted = true });
        }
        else
        {
            marker.IsMuted = muted;
        }
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The conversation keys one user has muted.</summary>
    public async Task<IReadOnlySet<string>> GetMutedAsync(string userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var keys = await db.ReadMarkers.AsNoTracking().Where(r => r.UserId == userId && r.IsMuted)
            .Select(r => r.ConversationKey).ToListAsync(cancellationToken).ConfigureAwait(false);
        return keys.ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>Unread incoming messages per conversation key for one user (conversations with none are left out).</summary>
    public async Task<IReadOnlyDictionary<string, int>> GetUnreadCountsAsync(string userId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var markers = await db.ReadMarkers.AsNoTracking().Where(r => r.UserId == userId)
            .ToDictionaryAsync(r => r.ConversationKey, r => r.LastReadMessageId, cancellationToken).ConfigureAwait(false);

        // Only the newest 1000 incoming messages are considered: plenty for badges, and it keeps this cheap.
        var recent = await db.Messages.AsNoTracking()
            .Where(m => m.Direction == MessageDirection.Incoming)
            .OrderByDescending(m => m.Id).Take(1000)
            .Select(m => new { m.Id, m.Kind, m.ContactKeyPrefix, m.ChannelIndex })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var m in recent)
        {
            var key = m.Kind == MessageKind.Channel ? ConversationKey.Channel(m.ChannelIndex ?? 0) : ConversationKey.Direct(m.ContactKeyPrefix ?? "");
            if (!markers.TryGetValue(key, out var lastRead) || m.Id > lastRead)
            {
                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
        return counts;
    }

    /// <summary>Messages after <paramref name="afterId"/> in one conversation, oldest first (for catching up after a reconnect).</summary>
    public async Task<IReadOnlyList<MessageEntity>> GetMessagesAfterAsync(string? contactKeyPrefix, byte? channelIndex, long afterId, CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.Messages.AsNoTracking().Where(m => m.Id > afterId);
        query = contactKeyPrefix is not null
            ? query.Where(m => m.Kind == MessageKind.Direct && m.ContactKeyPrefix == contactKeyPrefix)
            : query.Where(m => m.Kind == MessageKind.Channel && m.ChannelIndex == channelIndex);
        return await query.OrderBy(m => m.Id).Take(200).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    // ---- Queries ------------------------------------------------------------

    /// <summary>The newest message of every conversation (one per contact prefix and per channel), newest first.</summary>
    public async Task<IReadOnlyList<MessageEntity>> GetLatestPerConversationAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var direct = db.Messages.Where(m => m.Kind == MessageKind.Direct).GroupBy(m => m.ContactKeyPrefix).Select(g => g.Max(m => m.Id));
        var channel = db.Messages.Where(m => m.Kind == MessageKind.Channel).GroupBy(m => m.ChannelIndex).Select(g => g.Max(m => m.Id));
        return await db.Messages.AsNoTracking()
            .Where(m => direct.Contains(m.Id) || channel.Contains(m.Id))
            .OrderByDescending(m => m.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Newest-first page of a conversation. Pass the oldest Id you have as <paramref name="beforeId"/> to page back.</summary>
    public async Task<IReadOnlyList<MessageEntity>> GetMessagesAsync(
        string? contactKeyPrefix = null, byte? channelIndex = null, long? beforeId = null, int take = 50,
        CancellationToken cancellationToken = default)
    {
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var query = db.Messages.AsNoTracking();
        if (contactKeyPrefix is not null)
        {
            query = query.Where(m => m.Kind == MessageKind.Direct && m.ContactKeyPrefix == contactKeyPrefix);
        }
        if (channelIndex is not null)
        {
            query = query.Where(m => m.Kind == MessageKind.Channel && m.ChannelIndex == channelIndex);
        }
        if (beforeId is not null)
        {
            query = query.Where(m => m.Id < beforeId);
        }
        return await query.OrderByDescending(m => m.Id).Take(Math.Clamp(take, 1, 500)).ToListAsync(cancellationToken).ConfigureAwait(false);
    }
}
