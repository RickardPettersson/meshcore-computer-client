using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Client;
using MeshCore.Client.Tests;
using MeshCore.Data;
using MeshCore.Api.Radio;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using static MeshCore.Client.Tests.FakeRadio;
using MeshCore.Simulator;

namespace MeshCore.Api.Tests;

public class UnreadTests
{
    [Fact]
    public async Task Unread_counts_are_per_user_and_markers_only_move_forward()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        for (var i = 0; i < 3; i++)
        {
            await store.SaveIncomingAsync(FrameParser.Parse(ChannelMessage(0, $"Bob: {i}")));
        }
        await store.SaveIncomingAsync(FrameParser.Parse(Concat([0x10, 0, 0, 0], Key(10)[..6], [0xFF, 0], U32(1), "dm"u8.ToArray())));
        var mine = await store.SaveOutgoingAsync(MessageKind.Channel, null, 0, "me", "outgoing doesn't count", "u1");
        var dmKey = ConversationKey.Direct(Convert.ToHexStringLower(Key(10)[..6]));

        Assert.Equal(3, (await store.GetUnreadCountsAsync("u1"))[ConversationKey.Channel(0)]);
        Assert.Equal(1, (await store.GetUnreadCountsAsync("u1"))[dmKey]);

        await store.MarkReadAsync("u1", ConversationKey.Channel(0), 2);
        await store.MarkReadAsync("u1", ConversationKey.Channel(0), 1); // ignored: never moves back

        Assert.Equal(1, (await store.GetUnreadCountsAsync("u1"))[ConversationKey.Channel(0)]);
        Assert.Equal(3, (await store.GetUnreadCountsAsync("u2"))[ConversationKey.Channel(0)]); // other users unaffected

        await store.MarkReadAsync("u1", ConversationKey.Channel(0), mine.Id);
        Assert.False((await store.GetUnreadCountsAsync("u1")).ContainsKey(ConversationKey.Channel(0)));
    }

    [Fact]
    public async Task Messages_after_an_id_come_back_oldest_first()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        for (var i = 0; i < 4; i++)
        {
            await store.SaveIncomingAsync(FrameParser.Parse(ChannelMessage(0, $"Bob: {i}")));
        }

        var after = await store.GetMessagesAfterAsync(null, 0, afterId: 2);

        Assert.Equal(["2", "3"], after.Select(m => m.Text));
    }

    [Theory]
    [InlineData("c:3", MessageKind.Channel, null, (byte)3)]
    [InlineData("d:0A0B0C0D0E0F", MessageKind.Direct, "0a0b0c0d0e0f", null)]
    public void Conversation_keys_round_trip(string key, MessageKind kind, string? prefix, byte? channel)
    {
        Assert.True(ConversationKey.TryParse(key, out var k, out var p, out var c));
        Assert.Equal((kind, prefix, channel), (k, p, c));
    }

    [Theory]
    [InlineData("x:1")]
    [InlineData("c:abc")]
    [InlineData("d:short")]
    [InlineData(null)]
    public void Bad_conversation_keys_are_rejected(string? key) => Assert.False(ConversationKey.TryParse(key, out _, out _, out _));

    [Fact]
    public async Task Api_reports_unread_per_signed_in_user()
    {
        var queue = new ConcurrentQueue<byte[]>([ChannelMessage(0, "Bob: one"), ChannelMessage(0, "Bob: two")]);
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var app = new ApiFactory { Radio = radio };
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();

        var before = await admin.GetFromJsonAsync<JsonElement>("/api/v1/conversations", ApiFactory.Json);
        var publicChat = before.EnumerateArray().Single(c => c.GetProperty("key").GetString() == "c:0");
        var newest = publicChat.GetProperty("lastMessage").GetProperty("id").GetInt64();
        var marked = await admin.PostAsJsonAsync("/api/v1/conversations/read", new { key = "c:0", messageId = newest });
        var after = await admin.GetFromJsonAsync<JsonElement>("/api/v1/conversations", ApiFactory.Json);

        Assert.Equal(2, publicChat.GetProperty("unread").GetInt32());
        Assert.Equal(HttpStatusCode.NoContent, marked.StatusCode);
        Assert.Equal(0, after.EnumerateArray().Single(c => c.GetProperty("key").GetString() == "c:0").GetProperty("unread").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/conversations/read", new { key = "zz", messageId = 1 })).StatusCode);
    }

    [Fact]
    public async Task Muting_is_per_user_and_keeps_the_chats_own_unread_count()
    {
        var queue = new ConcurrentQueue<byte[]>([ChannelMessage(0, "Bob: one"), ChannelMessage(0, "Bob: two")]);
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var app = new ApiFactory { Radio = radio };
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();
        var store = app.Services.GetRequiredService<MeshRadio>().Store;

        var muted = await admin.PostAsJsonAsync("/api/v1/conversations/mute", new { key = "c:0", muted = true });
        var chat = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/conversations", ApiFactory.Json)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == "c:0");
        var forSomeoneElse = await store.GetMutedAsync("another-user");
        await admin.PostAsJsonAsync("/api/v1/conversations/mute", new { key = "c:0", muted = false });
        var unmuted = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/conversations", ApiFactory.Json)).EnumerateArray().Single(c => c.GetProperty("key").GetString() == "c:0");

        Assert.Equal(HttpStatusCode.NoContent, muted.StatusCode);
        Assert.True(chat.GetProperty("muted").GetBoolean());
        Assert.Equal(2, chat.GetProperty("unread").GetInt32()); // still counted for the chat itself
        Assert.Empty(forSomeoneElse);
        Assert.False(unmuted.GetProperty("muted").GetBoolean());
        Assert.Equal(2, unmuted.GetProperty("unread").GetInt32()); // muting and unmuting doesn't mark anything read
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/conversations/mute", new { key = "zz", muted = true })).StatusCode);
    }
}

public class HubTests
{
    [Fact]
    public async Task Api_clients_get_new_messages_and_delivery_updates_live()
    {
        var queue = new ConcurrentQueue<byte[]>();
        var radio = ApiFactory.DefaultRadio().On(0x0A, _ => [queue.TryDequeue(out var m) ? m : [0x0A]]);
        using var app = new ApiFactory { Radio = radio };
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();
        var token = admin.DefaultRequestHeaders.Authorization!.Parameter!;

        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/api/v1/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
                o.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var received = new ConcurrentQueue<JsonElement>();
        hub.On<JsonElement>("message", m => received.Enqueue(m));
        await hub.StartAsync();

        // An incoming message arrives on the radio...
        queue.Enqueue(ChannelMessage(0, "Bob: live!"));
        radio.Push([0x83]);
        // ...and we send a DM that the recipient then acknowledges.
        var alice = (await admin.GetFromJsonAsync<JsonElement>("/api/v1/contacts", ApiFactory.Json))[0].GetProperty("publicKey").GetString();
        await admin.PostAsJsonAsync("/api/v1/messages/direct", new { contact = alice, text = "hi" });
        radio.Push(Concat([0x82], U32(0xACE), U32(900)));

        // The two arrive independently (the incoming one after a fetch from the radio), so wait for both.
        await WaitForAsync(() => received.Any(m => m.GetProperty("status").GetString() == "Delivered")
                                 && received.Any(m => m.GetProperty("text").GetString() == "live!"));
        Assert.Contains(received, m => m.GetProperty("text").GetString() == "live!" && m.GetProperty("senderName").GetString() == "Bob");
        Assert.Contains(received, m => m.GetProperty("text").GetString() == "hi" && m.GetProperty("status").GetString() == "Sent");
        Assert.Contains(received, m => m.GetProperty("roundTripMs").ValueKind == JsonValueKind.Number && m.GetProperty("roundTripMs").GetInt32() == 900);
    }

    [Fact]
    public async Task The_hub_requires_a_signed_in_user()
    {
        using var app = new ApiFactory();
        await app.WaitForDatabaseAsync();
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(app.Server.BaseAddress, "/api/v1/hub"), o =>
            {
                o.HttpMessageHandlerFactory = _ => app.Server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();

        var ex = await Assert.ThrowsAsync<HttpRequestException>(() => hub.StartAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, ex.StatusCode);
    }

    internal static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for a live update.");
            await Task.Delay(20);
        }
    }
}

public class SimulatorTests
{
    [Fact]
    public async Task The_simulator_speaks_the_real_protocol()
    {
        await using var client = new MeshCoreClient(new SimulatedRadio(TimeSpan.FromMilliseconds(100), TimeProvider.System),
            new MeshCoreClientOptions { CommandTimeout = TimeSpan.FromSeconds(2) });
        var pushes = new ConcurrentQueue<MeshFrame>();
        client.PushReceived += (_, e) => pushes.Enqueue(e.Frame);

        await client.ConnectAsync();
        var contacts = await client.GetContactsAsync();
        var channels = await client.GetChannelsAsync();
        var sent = await client.SendTextMessageAsync(contacts[0].PublicKey.Prefix, "hello sim");

        Assert.Equal("Simulator", client.SelfInfo?.Name);
        Assert.Equal(["Alice", "Bob", "Hilltop RPT", "Ridge RPT", "Harbour RPT", "Tower RPT", "Island RPT"], contacts.Select(c => c.Name));
        Assert.Equal(["Public", "Simulator test"], channels.Select(c => c.Name));
        await HubTests.WaitForAsync(() => pushes.OfType<SendConfirmedPush>().Any(a => a.AckCode == sent.ExpectedAck));
        await HubTests.WaitForAsync(() => pushes.OfType<MessagesWaitingPush>().Any());
        Assert.NotEmpty(await client.DrainMessagesAsync());
    }
}
