using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Radio;

/// <summary>The route map (<c>RouteMap</c> in appsettings.json).</summary>
public sealed class RouteMapOptions
{
    public const string SectionName = "RouteMap";

    /// <summary>Off: heard packets are ignored and no routes are stored.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long routes are kept. The messages themselves stay.</summary>
    public TimeSpan Retention { get; set; } = TimeSpan.FromDays(90);

    /// <summary>The longest hop accepted when choosing between repeaters that share a path hash.</summary>
    public double MaxHopKm { get; set; } = 100;
}

/// <summary>
/// Links the packets the radio hears (<c>PUSH_CODE_LOG_RX_DATA</c>) to the messages they carry, and stores each copy's
/// path as a <see cref="MessageRouteEntity"/>.
/// <list type="bullet">
/// <item><b>Channel messages</b> are matched exactly: the copy is decrypted with the channel secret and its channel,
/// sender time and text must equal the message's.</item>
/// <item><b>Private messages</b> are encrypted with a key only the radio has, so the first copy is matched by sender
/// hash, hop count and time: the latest unmatched copy from that sender in the last <see cref="Window"/>.</item>
/// <item><b>Further copies</b> of a flood carry the same bytes, so once one copy is matched, every copy with the same
/// payload belongs to the same message, also when it arrives after the message.</item>
/// <item><b>Our own channel messages</b> ("heard repeats"): repeaters flood them on, and the radio hears those copies
/// (and drops them as already seen). They're matched by channel and "name: text", with a sender time within
/// <see cref="OwnClockSlack"/> of the stored one, since the client stamps the packet itself.</item>
/// </list>
/// The radio pushes a packet before it queues the message, so copies usually wait here for their message; ones that
/// match nothing within <see cref="Window"/> are dropped. Thread-safe.
/// </summary>
public sealed class RouteMatcher(MeshStore store, IOptions<RouteMapOptions> options, TimeProvider time) : IDisposable
{
    /// <summary>How long a copy waits for its message, and a message for its copies.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    /// <summary>How long further copies of an already matched packet are still added.</summary>
    public static readonly TimeSpan LateCopyWindow = TimeSpan.FromSeconds(60);

    /// <summary>How far a sent message's packet time may be from the stored one.</summary>
    public static readonly TimeSpan OwnClockSlack = TimeSpan.FromSeconds(60);

    private sealed record ChannelKey(byte Index, DateTimeOffset SenderTimestamp, string Text);

    private sealed record Copy(DateTimeOffset At, RxLogDataPush Push, RawPacket Packet, ChannelKey? Channel, byte? SourceHash, string PayloadHex);

    private sealed record RecentMessage(long Id, DateTimeOffset At, ChannelKey? Channel, byte? SourceHash, int? Hops, bool Sent = false)
    {
        public bool HasCopy { get; set; }

        /// <summary>Whether a channel copy carries this message: exactly for a received one, loosely in time for a sent one.</summary>
        public bool Carries(ChannelKey? copy) => Channel is { } mine && copy is not null && (Sent
            ? copy.Index == mine.Index && copy.Text == mine.Text && (copy.SenderTimestamp - mine.SenderTimestamp).Duration() <= OwnClockSlack
            : copy == mine);
    }

    private readonly Lock _lock = new();

    // Route writes one at a time, in the order the copies were heard, so copy numbers follow that order. Each push is
    // handled in its own task, so without this two copies' writes could finish the other way round. SemaphoreSlim
    // hands out its slots first come, first served, and the wait starts before any await.
    private readonly SemaphoreSlim _writes = new(1, 1);
    private readonly List<Copy> _pending = [];
    private readonly List<RecentMessage> _recent = [];
    private readonly Dictionary<string, (long MessageId, bool Exact, DateTimeOffset At)> _matched = new(StringComparer.Ordinal);
    private IReadOnlyList<(byte Index, byte Hash, byte[] Secret)> _channels = [];

    public bool Enabled => options.Value.Enabled;

    /// <summary>The channel secrets, from the radio (never stored). Empty slots are skipped, as the firmware does.</summary>
    public void SetChannels(IEnumerable<ChannelInfo> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        _channels = [.. channels
            .Where(c => c.Name.Length > 0 && c.Secret.Length is 16 or 32)
            .Select(c => (c.Index, GroupText.ChannelHash(c.Secret.Span), c.Secret.ToArray()))];
    }

    /// <summary>
    /// A packet the radio heard. The in-memory part runs before the first <c>await</c>, so calling this in push order
    /// keeps copies ahead of the messages they precede.
    /// </summary>
    /// <param name="selfHash">The first byte of this radio's public key: private messages to someone else are ignored.</param>
    /// <returns>The id of a message that got its first route just now (its first copy came after it), else null.</returns>
    public async Task<long?> HeardAsync(RxLogDataPush push, byte? selfHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(push);
        if (!Enabled || push.Packet is not { } packet || Read(push, packet, selfHash) is not { } copy)
        {
            return null;
        }

        (long Id, bool Exact, bool First)? target;
        lock (_lock)
        {
            Expire();
            target = Place(copy);
        }
        if (target is not { } t)
        {
            return null;
        }
        await WriteAsync(t.Id, [ToEntity(copy, t.Exact)], cancellationToken).ConfigureAwait(false);
        return t.First ? t.Id : null;
    }

    /// <summary>A message was stored: links the copies heard for it, and remembers it for copies still to come.</summary>
    /// <returns>True when it has a route now.</returns>
    public async Task<bool> MessageStoredAsync(MessageEntity message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (!Enabled || message.Direction != MessageDirection.Incoming)
        {
            return false;
        }

        var recent = message.Kind switch
        {
            MessageKind.Channel when message.ChannelIndex is { } index => new RecentMessage(message.Id, message.ReceivedAt,
                new ChannelKey(index, message.SenderTimestamp, message.SenderName is { } name ? $"{name}: {message.Text}" : message.Text), null, message.Hops),
            MessageKind.Direct when message.ContactKeyPrefix is { Length: >= 2 } prefix => new RecentMessage(message.Id, message.ReceivedAt,
                null, Convert.FromHexString(prefix[..2])[0], message.Hops),
            _ => null,
        };
        if (recent is null)
        {
            return false;
        }

        List<Copy> copies;
        bool exact = recent.Channel is not null;
        lock (_lock)
        {
            Expire();
            copies = exact
                ? [.. _pending.Where(c => c.Channel == recent.Channel)]
                : FirstByTiming(recent) is { } first ? [.. _pending.Where(c => c.PayloadHex == first.PayloadHex)] : [];
            foreach (var copy in copies)
            {
                _pending.Remove(copy);
                _matched[copy.PayloadHex] = (recent.Id, exact, copy.At);
            }
            recent.HasCopy = copies.Count > 0;
            _recent.Add(recent);
        }
        if (copies.Count == 0)
        {
            return false;
        }
        await WriteAsync(recent.Id, [.. copies.Select(c => ToEntity(c, exact))], cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// A channel message we're about to send (call before sending, so no repeat comes first): its repeats are linked as
    /// they're heard. <paramref name="selfName"/> is this radio's name, which the radio puts in front of the text.
    /// </summary>
    public void MessageSending(MessageEntity message, string selfName)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(selfName);
        if (!Enabled || message.Direction != MessageDirection.Outgoing || message.Kind != MessageKind.Channel || message.ChannelIndex is not { } index)
        {
            return;
        }
        lock (_lock)
        {
            Expire();
            _recent.Add(new RecentMessage(message.Id, time.GetUtcNow(), new ChannelKey(index, message.SenderTimestamp, $"{selfName}: {message.Text}"),
                null, null, Sent: true));
        }
    }

    private async Task WriteAsync(long messageId, List<MessageRouteEntity> copies, CancellationToken cancellationToken)
    {
        await _writes.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await store.AddMessageRoutesAsync(messageId, copies, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Copies waiting for a message (for tests and diagnostics).</summary>
    public int PendingCount
    {
        get
        {
            lock (_lock)
            {
                Expire();
                return _pending.Count;
            }
        }
    }

    /// <summary>What a copy can be matched by, or null for packets that can't belong to a received text message.</summary>
    private Copy? Read(RxLogDataPush push, RawPacket packet, byte? selfHash)
    {
        var at = time.GetUtcNow();
        switch (packet.PayloadType)
        {
            case PayloadType.GroupText:
                foreach (var (index, hash, secret) in _channels)
                {
                    if (packet.Payload.Length > 0 && packet.Payload[0] == hash && GroupText.TryDecrypt(packet.Payload, secret, out var m))
                    {
                        return new Copy(at, push, packet, new ChannelKey(index, m!.SenderTimestamp, m.Text), null, Convert.ToHexString(packet.Payload));
                    }
                }
                return null; // a channel we don't have
            case PayloadType.TextMessage when packet.Payload.Length >= 2 && (selfHash is null || packet.Payload[0] == selfHash):
                return new Copy(at, push, packet, null, packet.Payload[1], Convert.ToHexString(packet.Payload));
            default:
                return null;
        }
    }

    /// <summary>Links a new copy to a message if it can be, else keeps it waiting. Called under the lock.</summary>
    private (long Id, bool Exact, bool First)? Place(Copy copy)
    {
        if (_matched.TryGetValue(copy.PayloadHex, out var known))
        {
            return (known.MessageId, known.Exact, false); // a further copy of a packet already matched
        }

        // A copy that arrives after its message (the message was stored first, or this is a late first copy).
        var message = copy.Channel is not null
            ? _recent.FirstOrDefault(m => !m.Sent && m.Carries(copy.Channel)) ?? _recent.FirstOrDefault(m => m.Sent && m.Carries(copy.Channel)) // exact first
            : _recent.LastOrDefault(m => !m.HasCopy && m.SourceHash == copy.SourceHash && HopsMatch(m.Hops, copy.Packet));
        if (message is not null)
        {
            var exact = copy.Channel is not null;
            var first = !message.HasCopy;
            message.HasCopy = true;
            _matched[copy.PayloadHex] = (message.Id, exact, copy.At);
            return (message.Id, exact, first);
        }

        _pending.Add(copy);
        return null;
    }

    /// <summary>The latest waiting copy from the message's sender with the message's hop count. Called under the lock.</summary>
    private Copy? FirstByTiming(RecentMessage message) =>
        _pending.LastOrDefault(c => c.Channel is null && c.SourceHash == message.SourceHash && HopsMatch(message.Hops, c.Packet));

    /// <summary>The radio gives a flooded message the first copy's hop count, and a direct one none.</summary>
    private static bool HopsMatch(int? hops, RawPacket packet) =>
        hops is { } n ? packet.IsFlood && packet.PathLength.HopCount == n : packet.IsDirect;

    private void Expire()
    {
        var now = time.GetUtcNow();
        _pending.RemoveAll(c => now - c.At > Window);
        _recent.RemoveAll(m => now - m.At > Window);
        foreach (var stale in _matched.Where(m => now - m.Value.At > LateCopyWindow).Select(m => m.Key).ToList())
        {
            _matched.Remove(stale);
        }
    }

    public void Dispose() => _writes.Dispose();

    private static MessageRouteEntity ToEntity(Copy copy, bool exact) => new()
    {
        ReceivedAt = copy.At,
        Snr = copy.Push.Snr,
        Rssi = copy.Push.Rssi,
        RouteType = (byte)copy.Packet.RouteType,
        PathLength = copy.Packet.PathLength.Raw,
        Path = copy.Packet.Path,
        Exact = exact,
    };
}
