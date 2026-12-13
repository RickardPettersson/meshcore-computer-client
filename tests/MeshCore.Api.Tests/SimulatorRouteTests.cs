using MeshCore.Api.Radio;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Data;
using MeshCore.Protocol.Models;
using MeshCore.Simulator;

namespace MeshCore.Api.Tests;

/// <summary>
/// The simulator hears its messages the way a real radio does (R-03): raw copies (0x88) with paths through its
/// repeaters, so the route map has data without a radio. Read here straight from the simulator's frames.
/// </summary>
public class SimulatorRouteTests
{
    private static readonly byte[] PublicSecret = Convert.FromHexString("8b3387e9c5cdea6ac9e5edbaa115cd72");

    private sealed record Run(List<Contact> Contacts, List<RxLogDataPush> Copies, List<ChannelMessage> ChannelMessages, List<ContactMessage> DirectMessages);

    private static readonly Lazy<Task<Run>> Shared = new(RunAsync);

    /// <summary>
    /// Runs the simulator's chatter for 20 messages, reads its queue back like the app does, and waits for late copies.
    /// One run is shared by the tests: it takes a couple of seconds.
    /// </summary>
    private static async Task<Run> RunAsync()
    {
        var radio = new SimulatedRadio(TimeSpan.FromMilliseconds(50), TimeProvider.System);
        var frames = new List<MeshFrame>();
        var reader = Task.Run(async () =>
        {
            await foreach (var f in radio.Frames.ReadAllAsync())
            {
                lock (frames)
                {
                    frames.Add(FrameParser.Parse(f));
                }
            }
        });

        await radio.OpenAsync();
        await radio.SendAsync(new byte[] { (byte)CommandCode.GetContacts });
        // About a second normally (a message every 50 ms); generous for a busy CI runner, as all five tests share this run.
        await HubTests.WaitForAsync(() => Count<MessagesWaitingPush>() >= 20, TimeSpan.FromSeconds(30));
        for (var i = 0; i < Count<MessagesWaitingPush>() + 5; i++)
        {
            await radio.SendAsync(new byte[] { (byte)CommandCode.SyncNextMessage });
        }
        await Task.Delay(1000); // the later copies of the last messages
        await radio.DisposeAsync();
        await reader;

        return new Run(
            [.. frames.OfType<Contact>()],
            [.. frames.OfType<RxLogDataPush>()],
            [.. frames.OfType<ChannelMessage>()],
            [.. frames.OfType<ContactMessage>()]);

        int Count<T>()
        {
            lock (frames)
            {
                return frames.OfType<T>().Count();
            }
        }
    }

    /// <summary>The copies of a channel message: the heard packets that decrypt to its text and timestamp.</summary>
    private static List<RxLogDataPush> CopiesOf(Run run, ChannelMessage message) =>
        [.. run.Copies.Where(c => c.Packet is { PayloadType: PayloadType.GroupText } p
            && GroupText.TryDecrypt(p.Payload, PublicSecret, out var m)
            && m!.Text == message.Text && m.SenderTimestamp == message.SenderTimestamp)];

    [Fact]
    public async Task Its_repeaters_have_positions_and_two_share_a_one_byte_hash()
    {
        var run = await Shared.Value;
        var repeaters = run.Contacts.Where(c => c.Type == AdvertType.Repeater).ToList();

        Assert.Equal(["Hilltop RPT", "Ridge RPT", "Harbour RPT", "Tower RPT", "Island RPT"], repeaters.Select(r => r.Name));
        Assert.All(repeaters.Where(r => r.Name != "Island RPT"), r => Assert.True(r.Latitude != 0 && r.Longitude != 0, r.Name));
        var island = repeaters.Single(r => r.Name == "Island RPT");
        Assert.Equal((0.0, 0.0), (island.Latitude, island.Longitude)); // MeshCore's "no position"
        var shared = repeaters.GroupBy(r => r.PublicKey.Hex[..2]).Single(g => g.Count() > 1);
        Assert.Equal(["Hilltop RPT", "Harbour RPT"], shared.Select(r => r.Name));
        Assert.NotEqual(shared.First().PublicKey.Hex[..4], shared.Last().PublicKey.Hex[..4]); // 2-byte hashes tell them apart
    }

    [Fact]
    public async Task Every_channel_message_was_heard_first_with_its_own_path_length_and_signal()
    {
        var run = await Shared.Value;

        Assert.True(run.ChannelMessages.Count >= 10, $"{run.ChannelMessages.Count} channel messages");
        foreach (var message in run.ChannelMessages)
        {
            var copies = CopiesOf(run, message);
            // The radio keeps the first copy's path_len and SNR. (At this speed the same line from the same sender can
            // repeat within one second, so another message's copies may match too; one of them has to be this one's.)
            Assert.Contains(copies, c => c.Packet!.PathLength == message.PathLength && c.Snr == message.Snr);
            Assert.All(copies, c => Assert.True(c.Packet!.IsFlood));
        }
        Assert.Contains(run.ChannelMessages, m => CopiesOf(run, m).Count >= 2); // heard through more than one repeater
    }

    [Fact]
    public async Task Hops_are_its_repeaters_or_two_that_arent_contacts_and_some_use_two_byte_hashes()
    {
        var run = await Shared.Value;
        var repeaterKeys = run.Contacts.Where(c => c.Type == AdvertType.Repeater).Select(c => c.PublicKey.Hex).ToList();
        var hops = run.Copies.Where(c => c.Packet is not null).SelectMany(c => c.Packet!.HopHashes).ToList();

        Assert.NotEmpty(hops);
        Assert.All(hops.Where(h => !h.StartsWith("3f", StringComparison.Ordinal) && !h.StartsWith("b0", StringComparison.Ordinal)),
            h => Assert.Contains(repeaterKeys, k => k.StartsWith(h, StringComparison.Ordinal)));
        Assert.Contains("3f", hops); // a repeater that isn't a contact: "unknown repeater (hash 3F)"
        Assert.Contains("b0", hops); // Valley, not a contact either, but it advertises (R-12)
        Assert.Contains("50", hops); // Hilltop or Harbour: the route map has to choose
        Assert.Contains(run.Copies, c => c.Packet?.PathLength.HashSize == 2);
        Assert.DoesNotContain(hops, h => run.Contacts.Any(c => c.Type == AdvertType.Chat && c.PublicKey.Hex.StartsWith(h, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Private_messages_flood_from_alice_and_come_direct_from_bob()
    {
        var run = await Shared.Value;
        var privateCopies = run.Copies.Where(c => c.Packet?.PayloadType == PayloadType.TextMessage).ToList();

        Assert.NotEmpty(run.DirectMessages);
        foreach (var message in run.DirectMessages)
        {
            var fromBob = message.SenderPrefix.Hex.StartsWith("30", StringComparison.Ordinal);
            var copies = privateCopies.Where(c => c.Packet!.Payload[1] == Convert.FromHexString(message.SenderPrefix.Hex)[0]).ToList();
            Assert.NotEmpty(copies);
            Assert.All(copies, c => Assert.Equal(0x01, c.Packet!.Payload[0])); // to us (the simulator's key starts 01)
            if (fromBob)
            {
                Assert.True(message.PathLength.IsNone);
                Assert.Contains(copies, c => c.Packet!.IsDirect && c.Packet.HopHashes.Count == 0);
            }
            else
            {
                Assert.False(message.PathLength.IsNone);
                Assert.Contains(copies, c => c.Packet!.IsFlood && c.Packet.PathLength == message.PathLength);
            }
        }
    }

    [Fact]
    public async Task Valley_advertises_with_a_real_signature_and_a_forger_doesnt()
    {
        var run = await Shared.Value;
        var adverts = run.Copies.Where(c => c.Packet is { PayloadType: PayloadType.Advert })
            .Select(c => AdvertPayload.TryParse(c.Packet!.Payload, out var a) ? a! : throw new InvalidOperationException("unreadable advert")).ToList();

        Assert.All(adverts, a => Assert.StartsWith("b0", a.PublicKey.Hex, StringComparison.Ordinal));
        Assert.DoesNotContain(run.Contacts, c => c.PublicKey == adverts[0].PublicKey); // not a contact
        var genuine = adverts.Where(AdvertListener.SignatureHolds).ToList();
        var forged = adverts.Where(a => !AdvertListener.SignatureHolds(a)).ToList();
        Assert.NotEmpty(genuine);
        Assert.NotEmpty(forged);
        Assert.All(genuine, a =>
        {
            Assert.Equal("Valley RPT", a.Name);
            Assert.Equal(AdvertType.Repeater, a.Type);
            Assert.Equal(59.372, a.Latitude!.Value, 6);
            Assert.Equal(17.985, a.Longitude!.Value, 6);
        });
        Assert.All(forged, a => Assert.Equal(51.5, a.Latitude!.Value, 6)); // the forger claims another place
    }

    [Fact]
    public async Task Some_heard_packets_belong_to_no_message()
    {
        var run = await Shared.Value;

        // A channel we don't have: heard, but no secret reads it.
        Assert.Contains(run.Copies, c => c.Packet is { PayloadType: PayloadType.GroupText } p && !GroupText.TryDecrypt(p.Payload, PublicSecret, out _));
    }
}

/// <summary>The whole chain with no radio (R-05): the simulator's heard copies become stored routes of its messages.</summary>
public class SimulatorRouteMatchingTests
{
    [Fact]
    public async Task Every_simulator_channel_message_gets_its_routes()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        var matcher = new RouteMatcher(store, Microsoft.Extensions.Options.Options.Create(new RouteMapOptions()), TimeProvider.System);
        var radio = new MeshRadio(store, Microsoft.Extensions.Logging.Abstractions.NullLogger<MeshRadio>.Instance, matcher);
        await using var client = new MeshCore.Client.MeshCoreClient(new SimulatedRadio(TimeSpan.FromMilliseconds(300), TimeProvider.System),
            new MeshCore.Client.MeshCoreClientOptions { CommandTimeout = TimeSpan.FromSeconds(2) });
        await client.ConnectAsync();
        await radio.AttachAsync(client, "simulator", DateTimeOffset.UtcNow, CancellationToken.None);
        // Messages queued before the radio service was attached were heard while no one listened, like a real radio's
        // before the app connects: they have no copies. Only the ones after are checked. The client was connected before
        // the radio service attached, so a message made in between had its first copy (pushed just before the message)
        // go unheard, yet may be stored a moment later: wait for those in-flight ones before taking the snapshot.
        await Task.Delay(1000);
        var before = (await store.GetMessagesAsync()).Select(m => m.Id).ToHashSet();

        await WaitAsync(async () => (await store.GetMessagesAsync()).Count >= before.Count + 10);
        // The simulator keeps going, and a message is stored a moment before its routes are: check only the messages
        // there are now, after waiting for their routes and the later copies of the last ones.
        var checkedIds = (await store.GetMessagesAsync()).Select(m => m.Id).Where(id => !before.Contains(id)).ToHashSet();
        await Task.Delay(1500);
        var messages = (await store.GetMessagesAsync()).Where(m => checkedIds.Contains(m.Id)).ToList();

        // A line repeats only after 7 messages (2.1 s), so no two messages are the same packet (a real radio would drop
        // the repeat as already seen); checked anyway, so a slow machine can't make the test fail for that reason.
        var channel = messages.Where(m => m.Kind == MessageKind.Channel)
            .GroupBy(m => (m.ChannelIndex, m.SenderTimestamp, m.SenderName, m.Text)).Where(g => g.Count() == 1).Select(g => g.Single()).ToList();
        Assert.NotEmpty(channel);
        var routes = new Dictionary<long, IReadOnlyList<MessageRouteEntity>>();
        foreach (var m in messages)
        {
            routes[m.Id] = await store.GetMessageRoutesAsync(m.Id);
        }
        Assert.All(channel, m =>
        {
            Assert.NotEmpty(routes[m.Id]);
            Assert.All(routes[m.Id], r => Assert.True(r.Exact));
            Assert.Equal(m.Hops, new PathLength(routes[m.Id][0].PathLength).HopCount); // the first copy gave the message its hops
        });
        Assert.Contains(channel, m => routes[m.Id].Count >= 2);
        // Private messages are linked by timing.
        Assert.Contains(messages, m => m.Kind == MessageKind.Direct && routes[m.Id].Count > 0 && routes[m.Id].All(r => !r.Exact));
    }

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the simulator's messages.");
            await Task.Delay(50);
        }
    }
}
