using System.Text.Json;
using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Api.Tests;

/// <summary>
/// SQLite and MySQL give the same answers (docs/DATABASE-PLAN.md, section 5): the same work on both, then every row and
/// the result of every <see cref="MeshStore"/> query compared, sort orders and date ranges included. Needs
/// <c>MESHCORE_TEST_MYSQL</c> (the CI MySQL job sets it); without it, it compares two SQLite runs.
/// </summary>
public sealed class DatabaseParityTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeSeconds(1_762_000_000);

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, IncludeFields = true }; // fields: the battery tuples

    [Fact]
    public async Task Sqlite_and_mysql_store_and_answer_the_same()
    {
        // Without MySQL, a second SQLite database: that still checks the work gives the same answers every time.
        await using var sqlite = await TestDb.CreateSqliteAsync();
        await using var mysql = TestMySql.Enabled ? await TestDb.CreateMySqlAsync() : await TestDb.CreateSqliteAsync();

        var onSqlite = await RunAsync(sqlite);
        var onMySql = await RunAsync(mysql);

        Assert.Equal(onSqlite.Count, onMySql.Count);
        foreach (var (name, value) in onSqlite)
        {
            Assert.True(value == onMySql[name], $"\"{name}\" differs.\nSQLite:\n{value}\nMySQL:\n{onMySql[name]}");
        }
    }

    /// <summary>The scripted work, then everything there is to compare, by name.</summary>
    private static async Task<Dictionary<string, string>> RunAsync(TestDb db)
    {
        var time = new FakeTimeProvider(T0);
        var store = new MeshStore(db, time);
        var ids = await FillAsync(store, time);
        return await CompareAsync(db, store, time, ids);
    }

    /// <summary>
    /// The scripted work: something in every table, with the cases that differ between databases (case, accents, emoji,
    /// long text, unsigned ACK codes, ties). Also the test data for the copy (migrate-database). Returns the incoming
    /// messages' IDs.
    /// </summary>
    internal static async Task<List<long>> FillAsync(MeshStore store, FakeTimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(time);

        // Contacts: names that sort differently by case, accents and emoji; one removed later.
        await store.SaveContactsAsync([Frame<Contact>(Contact(10, "alice")), Frame<Contact>(Contact(20, "Bob")),
            Frame<Contact>(Contact(30, "Åsa 🌲")), Frame<Contact>(Contact(40, "ZED")), Frame<Contact>(Contact(50, "bob"))], fullList: true);
        time.Advance(TimeSpan.FromMinutes(1));
        await store.SaveContactsAsync([Frame<Contact>(Contact(10, "alice")), Frame<Contact>(Contact(20, "Bob")),
            Frame<Contact>(Contact(30, "Åsa 🌲")), Frame<Contact>(Contact(50, "bob"))], fullList: true);
        await store.MarkHeardAsync(new PublicKey(Key(20)));
        await store.SetMineAsync(new PublicKey(Key(30)).Hex, true);

        await store.SaveChannelsAsync([Frame<ChannelInfo>(ChannelInfo(0, "Public")), Frame<ChannelInfo>(ChannelInfo(1, "Fjällen ⛰")),
            Frame<ChannelInfo>(ChannelInfo(2, ""))]);

        // Messages: direct and channel, emoji and long text, outgoing with ACKs, one failed, one expired.
        var ids = new List<long>();
        var directFrames = new List<MeshFrame>();
        foreach (var (seed, text) in new[] { ((byte)10, "hej 👋"), ((byte)20, "Hello"), ((byte)10, new string('x', 150) + " ✓") })
        {
            time.Advance(TimeSpan.FromSeconds(30));
            var frame = FrameParser.Parse(Concat([0x10, 0x14, 0, 0], Key(seed)[..6], [0x02, 0x00],
                U32((uint)time.GetUtcNow().ToUnixTimeSeconds()), System.Text.Encoding.UTF8.GetBytes(text)));
            directFrames.Add(frame);
            var row = await store.SaveIncomingAsync(frame);
            ids.Add(row!.Id);
        }
        // A sender that got no delivery tick sends a message again: stored once, emoji and long text alike.
        foreach (var again in directFrames)
        {
            Assert.Null(await store.SaveIncomingAsync(again));
        }
        foreach (var text in new[] { "Bob: anyone on?", "Åsa: 🌲🌲", "Carl: ÄÖÜ äöü" })
        {
            time.Advance(TimeSpan.FromSeconds(30));
            ids.Add((await store.SaveIncomingAsync(FrameParser.Parse(ChannelMessage(1, text))))!.Id);
        }
        time.Advance(TimeSpan.FromSeconds(30));
        var delivered = await store.SaveOutgoingAsync(MessageKind.Direct, new PublicKey(Key(10)).Prefix.Hex, null, "me", "svar 😀", "u1");
        await store.MarkSentAsync(delivered.Id, new MessageSent(false, 0xFFFF_FFF0, TimeSpan.FromSeconds(10)));
        await store.MarkDeliveredAsync(new SendConfirmedPush(0xFFFF_FFF0, TimeSpan.FromMilliseconds(2400)));
        var failed = await store.SaveOutgoingAsync(MessageKind.Channel, null, 1, "me", "inte skickat", "u2");
        await store.MarkFailedAsync(failed.Id, "The radio said no");
        var expired = await store.SaveOutgoingAsync(MessageKind.Direct, new PublicKey(Key(20)).Prefix.Hex, null, "me", "hallå?", "u1");
        await store.MarkSentAsync(expired.Id, new MessageSent(true, 7, TimeSpan.FromSeconds(5)));
        time.Advance(TimeSpan.FromSeconds(30));
        await store.ExpireUnconfirmedAsync();

        // Routes, read markers and mutes.
        await store.AddMessageRoutesAsync(ids[3], [
            new MessageRouteEntity { CopyNumber = 1, ReceivedAt = time.GetUtcNow(), Snr = -7.25, Rssi = -110, RouteType = 1, PathLength = 2, Path = [0xAB, 0x01], Exact = true },
            new MessageRouteEntity { CopyNumber = 2, ReceivedAt = time.GetUtcNow().AddMilliseconds(1), Snr = 3.5, Rssi = -90, RouteType = 1, PathLength = 0x41, Path = [0xAB, 0xCD, 0x01, 0x02], Exact = false },
        ]);
        await store.MarkReadAsync("u1", ConversationKey.Channel(1), ids[4]);
        await store.MarkReadAsync("u1", ConversationKey.Direct(new PublicKey(Key(10)).Prefix.Hex), ids[0]);
        await store.SetMutedAsync("u1", ConversationKey.Channel(0), true);
        await store.SetMutedAsync("u2", ConversationKey.Channel(1), true);
        await store.SetMutedAsync("u2", ConversationKey.Channel(1), false);

        // Battery: readings over two days, temperatures, gaps, then the older ones pruned.
        for (var i = 0; i < 12; i++)
        {
            time.Advance(TimeSpan.FromHours(4));
            await store.AddBatteryReadingAsync("self", i % 5 == 4 ? null : 4200 - i * 10, i % 3 == 0 ? 21.5 - i : null, i % 5 == 4 ? "not connected" : "radio");
            await store.AddBatteryReadingAsync("ABCDEF", 3900 - i, null, "telemetry");
        }
        await store.PruneBatteryReadingsAsync(T0.AddHours(8));

        // Heard nodes, one of them a contact already.
        await store.SaveHeardNodeAsync(Frame<Contact>(Contact(60, "Hilltop RPT")), time.GetUtcNow());
        time.Advance(TimeSpan.FromMinutes(5));
        await store.SaveHeardNodeAsync(Frame<Contact>(Contact(70, "Valley 🏔")), time.GetUtcNow());
        await store.SaveHeardNodeAsync(Frame<Contact>(Contact(60, "Hilltop RPT v2")), time.GetUtcNow());

        return ids;
    }

    private static async Task<Dictionary<string, string>> CompareAsync(TestDb db, MeshStore store, FakeTimeProvider time, List<long> ids)
    {
        var direct10 = new PublicKey(Key(10)).Prefix.Hex;
        var now = time.GetUtcNow();
        var results = new Dictionary<string, object?>
        {
            ["contacts"] = await store.GetContactsAsync(),
            ["contacts, removed too"] = await store.GetContactsAsync(includeRemoved: true),
            ["find alice"] = await store.FindContactAsync("ALICE"),
            ["find by key"] = await store.FindContactAsync(new PublicKey(Key(30)).Hex[..8]),
            ["channels"] = await store.GetChannelsAsync(),
            ["messages, direct"] = await store.GetMessagesAsync(contactKeyPrefix: direct10),
            ["messages, channel, page 2"] = await store.GetMessagesAsync(channelIndex: 1, beforeId: ids[5], take: 1),
            ["messages after"] = await store.GetMessagesAfterAsync(null, 1, ids[3]),
            ["latest per conversation"] = await store.GetLatestPerConversationAsync(),
            ["unread u1"] = await store.GetUnreadCountsAsync("u1"),
            ["unread u2"] = await store.GetUnreadCountsAsync("u2"),
            ["muted u1"] = (await store.GetMutedAsync("u1")).Order(StringComparer.Ordinal),
            ["routes"] = await store.GetMessageRoutesAsync(ids[3]),
            ["with routes"] = (await store.GetMessagesWithRoutesAsync(ids)).Order(),
            ["latest routed"] = await store.GetLatestRoutedFromAsync(direct10, 5),
            ["battery since"] = await store.GetBatteryReadingsAsync("self", T0.AddHours(20)),
            ["battery latest"] = (await store.GetLatestBatteryReadingsAsync()).OrderBy(p => p.Key, StringComparer.Ordinal),
            ["heard"] = await store.GetHeardNodesAsync(10),
            ["routes pruned"] = await store.PruneMessageRoutesAsync(now),
        };

        // Every row of every table, in key order.
        await using (var ctx = db.CreateDbContext())
        {
            results["table Contacts"] = await ctx.Contacts.AsNoTracking().OrderBy(c => c.PublicKey).ToListAsync();
            results["table Channels"] = await ctx.Channels.AsNoTracking().OrderBy(c => c.Index).ToListAsync();
            results["table Messages"] = await ctx.Messages.AsNoTracking().OrderBy(m => m.Id).ToListAsync();
            results["table ReadMarkers"] = await ctx.ReadMarkers.AsNoTracking().OrderBy(r => r.UserId).ThenBy(r => r.ConversationKey).ToListAsync();
            results["table BatteryReadings"] = await ctx.BatteryReadings.AsNoTracking().OrderBy(b => b.Id).ToListAsync();
            results["table HeardNodes"] = await ctx.HeardNodes.AsNoTracking().OrderBy(h => h.PublicKey).ToListAsync();
            results["table MessageRoutes"] = await ctx.MessageRoutes.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
        }
        return results.ToDictionary(r => r.Key, r => JsonSerializer.Serialize(r.Value, Json));
    }

    private static T Frame<T>(byte[] frame) => Assert.IsType<T>(FrameParser.Parse(frame));
}
