using MeshCore.Api.Radio;
using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace MeshCore.Api.Tests;

/// <summary>
/// Linking heard copies (0x88) to the messages they carry (R-05): exactly for channel messages, by sender, hops and
/// time for private ones, and further copies by their identical bytes.
/// </summary>
public class RouteMatcherTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] PublicSecret = Convert.FromHexString("8b3387e9c5cdea6ac9e5edbaa115cd72");
    private static readonly byte[] OtherSecret = Convert.FromHexString("00112233445566778899aabbccddeeff");
    private const byte Self = 0x01;

    private sealed record Setup(RouteMatcher Matcher, MeshStore Store, FakeTimeProvider Time, TestDb Db) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static async Task<Setup> CreateAsync(bool enabled = true)
    {
        var db = await TestDb.CreateAsync();
        var time = new FakeTimeProvider(T0);
        var store = new MeshStore(db, time);
        var matcher = new RouteMatcher(store, Options.Create(new RouteMapOptions { Enabled = enabled }), time);
        matcher.SetChannels([new ChannelInfo(0, "Public", PublicSecret), new ChannelInfo(1, "", new byte[16])]);
        return new Setup(matcher, store, time, db);
    }

    /// <summary>A heard packet: SNR 5 dB, RSSI −95 dBm unless given.</summary>
    private static RxLogDataPush Heard(RouteType route, PayloadType type, byte[] path, int hashSize, byte[] payload, double snr = 5, int rssi = -95)
    {
        var pathLen = (byte)(((hashSize - 1) << 6) | (path.Length / hashSize));
        byte[] raw = [(byte)(((byte)type << 2) | (byte)route), pathLen, .. path, .. payload];
        Assert.True(RawPacket.TryParse(raw, out var packet, out var error), error);
        return new RxLogDataPush(snr, rssi, raw, packet, null);
    }

    private static uint Ts(int seconds = 0) => (uint)(T0.ToUnixTimeSeconds() - 60 + seconds);

    private static RxLogDataPush ChannelCopy(string text, byte[] path, double snr = 5, byte[]? secret = null, int hashSize = 1, uint? ts = null) =>
        Heard(RouteType.Flood, PayloadType.GroupText, path, hashSize,
            GroupText.Encrypt(secret ?? PublicSecret, DateTimeOffset.FromUnixTimeSeconds(ts ?? Ts()), text), snr);

    private static async Task<MessageEntity> StoreChannelAsync(Setup s, string text, int? hops, uint? ts = null)
    {
        var row = await s.Store.SaveIncomingAsync(new ChannelMessage(0x11, 5, 0, hops is { } h ? new PathLength((byte)h) : PathLength.None,
            TextType.Plain, DateTimeOffset.FromUnixTimeSeconds(ts ?? Ts()), text));
        await s.Matcher.MessageStoredAsync(row!);
        return row!;
    }

    /// <summary>A private message's packet: dest hash · src hash · MAC and data (random here; only the radio can read it).</summary>
    private static byte[] PrivatePayload(byte from, byte to = Self, byte fill = 0xAB) => [to, from, .. Enumerable.Repeat(fill, 18)];

    private static async Task<MessageEntity> StoreDirectAsync(Setup s, byte from, int? hops)
    {
        var prefix = PublicKeyPrefix.Parse(Convert.ToHexStringLower(Enumerable.Range(from, 6).Select(i => (byte)i).ToArray()));
        var row = await s.Store.SaveIncomingAsync(new ContactMessage(0x10, 5, prefix, hops is { } h ? new PathLength((byte)h) : PathLength.None,
            TextType.Plain, DateTimeOffset.FromUnixTimeSeconds(Ts()), null, "hi"));
        await s.Matcher.MessageStoredAsync(row!);
        return row!;
    }

    [Fact]
    public async Task A_channel_messages_copies_are_linked_exactly_in_the_order_heard()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Alice: hello", [0x60, 0x50], snr: 7.25), Self);
        s.Time.Advance(TimeSpan.FromMilliseconds(300));
        await s.Matcher.HeardAsync(ChannelCopy("Alice: hello", [0x50], snr: -3.5), Self);

        var message = await StoreChannelAsync(s, "Alice: hello", hops: 2);

        var routes = await s.Store.GetMessageRoutesAsync(message.Id);
        Assert.Equal([1, 2], routes.Select(r => r.CopyNumber));
        Assert.All(routes, r => Assert.True(r.Exact));
        Assert.Equal([0x60, 0x50], routes[0].Path);
        Assert.Equal(2, new PathLength(routes[0].PathLength).HopCount);
        Assert.Equal((byte)RouteType.Flood, routes[0].RouteType);
        Assert.Equal(7.25, routes[0].Snr);
        Assert.Equal(-95, routes[0].Rssi);
        Assert.Equal(T0, routes[0].ReceivedAt);
        Assert.Equal([0x50], routes[1].Path);
        Assert.Equal(0, s.Matcher.PendingCount);
    }

    [Fact]
    public async Task Late_copies_are_added_for_a_minute_and_then_dropped()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Bob: late", [0x50]), Self);
        var message = await StoreChannelAsync(s, "Bob: late", hops: 1);

        s.Time.Advance(TimeSpan.FromSeconds(10));
        await s.Matcher.HeardAsync(ChannelCopy("Bob: late", [0x90, 0xA0]), Self);
        s.Time.Advance(TimeSpan.FromSeconds(80));
        await s.Matcher.HeardAsync(ChannelCopy("Bob: late", [0x90, 0xA0, 0x60]), Self);

        var routes = await s.Store.GetMessageRoutesAsync(message.Id);
        Assert.Equal([[0x50], [0x90, 0xA0]], routes.Select(r => r.Path));
        Assert.Equal(1, s.Matcher.PendingCount); // the one too late waits for a message that won't come…
        s.Time.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(0, s.Matcher.PendingCount); // …and then goes
    }

    [Fact]
    public async Task A_first_copy_heard_after_its_message_still_links()
    {
        await using var s = await CreateAsync();
        var message = await StoreChannelAsync(s, "Alice: copy after", hops: 1);

        s.Time.Advance(TimeSpan.FromSeconds(1));
        await s.Matcher.HeardAsync(ChannelCopy("Alice: copy after", [0x50]), Self);

        Assert.Single(await s.Store.GetMessageRoutesAsync(message.Id));
    }

    [Fact]
    public async Task The_same_text_at_another_time_or_on_another_channel_is_another_message()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Alice: same", [0x50], ts: Ts(0)), Self);
        await s.Matcher.HeardAsync(ChannelCopy("Alice: same", [0x60], ts: Ts(5)), Self);
        await s.Matcher.HeardAsync(ChannelCopy("Alice: same", [0x90], secret: OtherSecret), Self); // a channel we don't have

        var first = await StoreChannelAsync(s, "Alice: same", hops: 1, ts: Ts(0));

        Assert.Equal([[0x50]], (await s.Store.GetMessageRoutesAsync(first.Id)).Select(r => r.Path));
        Assert.Equal(1, s.Matcher.PendingCount); // the copy sent 5 s later waits for its own message
    }

    [Fact]
    public async Task Copies_that_match_no_message_are_dropped_after_30_seconds()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Carol: never queued", [0x50]), Self);
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, PrivatePayload(0x77)), Self);
        Assert.Equal(2, s.Matcher.PendingCount);

        s.Time.Advance(TimeSpan.FromSeconds(31));

        Assert.Equal(0, s.Matcher.PendingCount);
    }

    [Fact]
    public async Task Packets_that_cant_carry_our_messages_are_ignored()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Someone: elsewhere", [0x50], secret: OtherSecret), Self);          // channel we don't have
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, PrivatePayload(0x10, to: 0x99)), Self); // to someone else
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.Advert, [], 1, new byte[101]), Self);       // an advert
        await s.Matcher.HeardAsync(new RxLogDataPush(1, -100, new byte[] { 0x55 }, null, "bad"), Self);           // unreadable

        Assert.Equal(0, s.Matcher.PendingCount);
    }

    [Fact]
    public async Task A_private_message_takes_the_latest_copy_from_its_sender_with_its_hop_count()
    {
        await using var s = await CreateAsync();
        var older = PrivatePayload(0x10, fill: 0x01);
        var newer = PrivatePayload(0x10, fill: 0x02);
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x60, 0x50], 1, older), Self);  // another message, 2 hops
        s.Time.Advance(TimeSpan.FromSeconds(1));
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x60, 0x50], 1, newer), Self);  // this one, 2 hops
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x70], 1, newer), Self);        // and its other copy
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, PrivatePayload(0x30)), Self); // Bob's

        var message = await StoreDirectAsync(s, from: 0x10, hops: 2);

        var routes = await s.Store.GetMessageRoutesAsync(message.Id);
        Assert.Equal([[0x60, 0x50], [0x70]], routes.Select(r => r.Path));
        Assert.All(routes, r => Assert.False(r.Exact)); // by timing, not decrypted
        Assert.Equal(2, s.Matcher.PendingCount);         // the older one and Bob's stay unmatched
    }

    [Fact]
    public async Task A_direct_routed_private_message_takes_the_direct_copy()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, PrivatePayload(0x30, fill: 1)), Self);
        await s.Matcher.HeardAsync(Heard(RouteType.Direct, PayloadType.TextMessage, [], 1, PrivatePayload(0x30, fill: 2)), Self);

        var message = await StoreDirectAsync(s, from: 0x30, hops: null);

        var route = Assert.Single(await s.Store.GetMessageRoutesAsync(message.Id));
        Assert.Equal((byte)RouteType.Direct, route.RouteType);
        Assert.Empty(route.Path);
    }

    [Fact]
    public async Task A_private_messages_late_first_copy_and_its_duplicates_still_link()
    {
        await using var s = await CreateAsync();
        var message = await StoreDirectAsync(s, from: 0x10, hops: 1);
        var payload = PrivatePayload(0x10);

        s.Time.Advance(TimeSpan.FromSeconds(1));
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, payload), Self);
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x60, 0x90], 1, payload), Self);
        await s.Matcher.HeardAsync(Heard(RouteType.Flood, PayloadType.TextMessage, [0x50], 1, PrivatePayload(0x10, fill: 9)), Self); // a new message

        Assert.Equal([[0x50], [0x60, 0x90]], (await s.Store.GetMessageRoutesAsync(message.Id)).Select(r => r.Path));
        Assert.Equal(1, s.Matcher.PendingCount);
    }

    [Fact]
    public async Task Turned_off_it_stores_nothing()
    {
        await using var s = await CreateAsync(enabled: false);
        await s.Matcher.HeardAsync(ChannelCopy("Alice: off", [0x50]), Self);

        var message = await StoreChannelAsync(s, "Alice: off", hops: 1);

        Assert.Empty(await s.Store.GetMessageRoutesAsync(message.Id));
    }

    [Fact]
    public async Task Old_routes_are_removed_after_the_retention_time_and_the_message_stays()
    {
        await using var s = await CreateAsync();
        await s.Matcher.HeardAsync(ChannelCopy("Alice: old", [0x50]), Self);
        var message = await StoreChannelAsync(s, "Alice: old", hops: 1);
        s.Time.Advance(TimeSpan.FromDays(91));
        var service = new RouteRetentionService(s.Store, Options.Create(new RouteMapOptions()), s.Time,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<RouteRetentionService>.Instance);

        Assert.Equal(1, await service.PruneOnceAsync());
        Assert.Empty(await s.Store.GetMessageRoutesAsync(message.Id));
        Assert.Single(await s.Store.GetMessagesAsync());
        Assert.Empty(await s.Store.GetMessagesWithRoutesAsync([message.Id]));
    }

    // ---- R-09: heard repeats of our own channel messages ---------------------------------------------------------

    private static uint Sent(int seconds = 0) => (uint)(T0.ToUnixTimeSeconds() + seconds);

    private static async Task<MessageEntity> SendChannelAsync(Setup s, string text, byte channel = 0, string selfName = "Me")
    {
        var row = await s.Store.SaveOutgoingAsync(MessageKind.Channel, null, channel, selfName, text, null);
        s.Matcher.MessageSending(row, selfName);
        return row;
    }

    [Fact]
    public async Task A_sent_channel_messages_repeats_become_its_routes_in_the_order_heard()
    {
        await using var s = await CreateAsync();
        var message = await SendChannelAsync(s, "hello mesh");

        s.Time.Advance(TimeSpan.FromMilliseconds(400));
        var first = await s.Matcher.HeardAsync(ChannelCopy("Me: hello mesh", [0x90], snr: 6.5, ts: Sent(1)), Self);
        s.Time.Advance(TimeSpan.FromMilliseconds(300));
        var second = await s.Matcher.HeardAsync(ChannelCopy("Me: hello mesh", [0x50], ts: Sent(1)), Self);
        s.Time.Advance(TimeSpan.FromSeconds(40)); // past the 30 s a message waits, but a repeat of the same packet
        await s.Matcher.HeardAsync(ChannelCopy("Me: hello mesh", [0x90, 0x60], ts: Sent(1)), Self);

        Assert.Equal(message.Id, first); // its first route: the chat can show the route button
        Assert.Null(second);
        var routes = await s.Store.GetMessageRoutesAsync(message.Id);
        Assert.Equal([[0x90], [0x50], [0x90, 0x60]], routes.Select(r => r.Path));
        Assert.Equal([1, 2, 3], routes.Select(r => r.CopyNumber));
        Assert.All(routes, r => Assert.True(r.Exact));
        Assert.Equal(6.5, routes[0].Snr);
        Assert.Equal(0, s.Matcher.PendingCount);
    }

    [Fact]
    public async Task Only_its_own_channel_name_text_and_time_match_a_sent_message()
    {
        await using var s = await CreateAsync();
        var message = await SendChannelAsync(s, "same words");

        await s.Matcher.HeardAsync(ChannelCopy("Me: same words", [0x90], ts: Sent(-61)), Self);       // sent a minute earlier
        await s.Matcher.HeardAsync(ChannelCopy("Bob: same words", [0x50], ts: Sent()), Self);         // someone else
        await s.Matcher.HeardAsync(ChannelCopy("Me: same words", [0x60], ts: Sent(), secret: OtherSecret), Self); // not our channel
        await s.Matcher.HeardAsync(ChannelCopy("Me: same words!", [0xA0], ts: Sent()), Self);         // other text
        Assert.Empty(await s.Store.GetMessageRoutesAsync(message.Id));

        await s.Matcher.HeardAsync(ChannelCopy("Me: same words", [0x70], ts: Sent(-3)), Self); // the client's clock, a little off
        Assert.Equal([[0x70]], (await s.Store.GetMessageRoutesAsync(message.Id)).Select(r => r.Path));
    }

    [Fact]
    public async Task A_sent_message_on_another_channel_or_a_received_one_with_the_same_text_stays_apart()
    {
        await using var s = await CreateAsync();
        var mine = await SendChannelAsync(s, "ping");
        var received = await StoreChannelAsync(s, "Me: ping", hops: 1, ts: Sent(30)); // another radio also called Me, later

        await s.Matcher.HeardAsync(ChannelCopy("Me: ping", [0x90], ts: Sent()), Self);
        await s.Matcher.HeardAsync(ChannelCopy("Me: ping", [0x50], ts: Sent(30)), Self);

        Assert.Equal([[0x90]], (await s.Store.GetMessageRoutesAsync(mine.Id)).Select(r => r.Path));
        Assert.Equal([[0x50]], (await s.Store.GetMessageRoutesAsync(received.Id)).Select(r => r.Path));
    }

    [Fact]
    public async Task Repeats_wait_no_longer_than_30_seconds_and_private_or_disabled_sends_are_ignored()
    {
        await using (var s = await CreateAsync())
        {
            var message = await SendChannelAsync(s, "nobody heard");
            s.Time.Advance(TimeSpan.FromSeconds(31));
            await s.Matcher.HeardAsync(ChannelCopy("Me: nobody heard", [0x90], ts: Sent()), Self);
            Assert.Empty(await s.Store.GetMessageRoutesAsync(message.Id));

            var direct = await s.Store.SaveOutgoingAsync(MessageKind.Direct, "101112131415", null, "Me", "hi", null);
            s.Matcher.MessageSending(direct, "Me"); // private: its repeats can't be read, so nothing to link
            Assert.Equal(1, s.Matcher.PendingCount);
        }

        await using (var off = await CreateAsync(enabled: false))
        {
            var message = await SendChannelAsync(off, "off");
            await off.Matcher.HeardAsync(ChannelCopy("Me: off", [0x90], ts: Sent()), Self);
            Assert.Empty(await off.Store.GetMessageRoutesAsync(message.Id));
        }
    }
}
