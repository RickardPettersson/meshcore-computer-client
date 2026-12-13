using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MeshCore.Api.Radio;
using MeshCore.Api.RouteMap;
using MeshCore.Contracts;
using MeshCore.Data;
using MeshCore.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace MeshCore.Api.Tests;

/// <summary>The route map's REST API (R-07): a message's routes, a contact's routes, and hasRoute on messages.</summary>
public class RouteApiTests
{
    private const string Alice = "101112131415"; // simulator companion key prefix
    private const string Hilltop = "505152535455"; // simulator repeater key prefix

    private static async Task<JsonElement> Body(HttpResponseMessage r)
    {
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await r.Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
    }

    [Fact]
    public async Task A_user_sees_the_routes_of_simulator_messages()
    {
        using var app = new ApiFactory { UseSimulator = true, SimulatorInterval = TimeSpan.FromMilliseconds(300) };
        var admin = await app.AdminClientAsync();
        var radio = app.Services.GetRequiredService<MeshRadio>();
        var events = new List<MessageEventArgs>();
        radio.MessageChanged += (_, e) => { lock (events) { events.Add(e); } };
        await app.WaitForRadioAsync();
        await admin.PostAsJsonAsync("/api/v1/users", new { username = "viewer", temporaryPassword = "temporary pass 1" });
        var user = await app.SignInAsync("viewer", "temporary pass 1");
        await ApiFactory.AuthorizeAsync(user, await user.PostAsJsonAsync("/api/v1/auth/change-password", new { currentPassword = "temporary pass 1", newPassword = "my own secret pw" }));

        // A channel message from Alice whose copies include the one through Ridge (Alice → Ridge → Hilltop → us).
        JsonElement route = default;
        await WaitAsync(async () =>
        {
            foreach (var m in (await Body(await user.GetAsync("/api/v1/messages?channel=0&take=50"))).EnumerateArray())
            {
                if (m.GetProperty("hasRoute").GetBoolean() && m.GetProperty("senderName").GetString() == "Alice")
                {
                    var r = await Body(await user.GetAsync($"/api/v1/messages/{m.GetProperty("id").GetInt64()}/route"));
                    if (r.GetProperty("copies").EnumerateArray().Any(c => FirstHop(c) == "Ridge RPT"))
                    {
                        route = r;
                        return true;
                    }
                }
            }
            return false;
        });

        Assert.Equal("Alice", route.GetProperty("sender").GetProperty("name").GetString());
        Assert.StartsWith(Alice, route.GetProperty("sender").GetProperty("publicKey").GetString(), StringComparison.Ordinal);
        Assert.Equal("Simulator", route.GetProperty("self").GetProperty("name").GetString());
        var copies = route.GetProperty("copies").EnumerateArray().ToList();
        Assert.Equal(Enumerable.Range(1, copies.Count), copies.Select(c => c.GetProperty("copyNumber").GetInt32()));
        Assert.All(copies, c =>
        {
            Assert.True(c.GetProperty("exact").GetBoolean()); // a channel message, matched by decrypting
            Assert.True(c.GetProperty("flood").GetBoolean());
        });
        var viaRidge = copies.First(c => FirstHop(c) == "Ridge RPT").GetProperty("hops").EnumerateArray().ToList();
        Assert.Equal(["Ridge RPT", "Hilltop RPT"], viaRidge.Select(h => h.GetProperty("node").GetProperty("name").GetString()));
        Assert.Equal("Certain", viaRidge[0].GetProperty("certainty").GetString());
        Assert.True(viaRidge[1].GetProperty("distanceKm").GetDouble() > 0);

        // The live event says so too: either on the new message, or as an update when its first copy came later.
        lock (events)
        {
            Assert.Contains(events, e => e.HasRoute && e.Message.Kind == MessageKind.Channel);
        }

        // A contact: no known route (messages to it flood), and the routes its private messages came by.
        JsonElement alice = default;
        await WaitAsync(async () =>
        {
            alice = await Body(await user.GetAsync($"/api/v1/contacts/{Alice}/route"));
            return alice.GetProperty("heard").GetArrayLength() > 0;
        });
        Assert.False(alice.GetProperty("hasKnownRoute").GetBoolean());
        Assert.Empty(alice.GetProperty("knownRoute").EnumerateArray());
        Assert.All(alice.GetProperty("heard").EnumerateArray(), h => Assert.False(h.GetProperty("copy").GetProperty("exact").GetBoolean()));

        // A repeater we hear directly: a known route with no repeaters in between.
        var hilltop = await Body(await user.GetAsync($"/api/v1/contacts/{Hilltop}/route"));
        Assert.True(hilltop.GetProperty("hasKnownRoute").GetBoolean());
        Assert.Empty(hilltop.GetProperty("knownRoute").EnumerateArray());

        // A channel message we sent: its heard repeats (R-09). The simulator's repeaters flood it on: Tower, Hilltop (or
        // Harbour, which shares its hash), and Ridge after Tower. Each goes from this radio out and back.
        var sent = await (await user.PostAsJsonAsync("/api/v1/messages/channel", new { channel = 0, text = "hello" })).Content.ReadFromJsonAsync<JsonElement>(ApiFactory.Json);
        var sentId = sent.GetProperty("id").GetInt64();
        JsonElement sentRoute = default;
        await WaitAsync(async () =>
        {
            sentRoute = await Body(await user.GetAsync($"/api/v1/messages/{sentId}/route"));
            return sentRoute.GetProperty("copies").GetArrayLength() == 3;
        });
        Assert.True(sentRoute.GetProperty("sent").GetBoolean());
        Assert.Equal("Simulator", sentRoute.GetProperty("sender").GetProperty("name").GetString());
        var repeats = sentRoute.GetProperty("copies").EnumerateArray()
            .Select(c => c.GetProperty("hops").EnumerateArray().Select(h => h.GetProperty("node").GetProperty("name").GetString()).ToList()).ToList();
        Assert.Contains(repeats, r => r.SequenceEqual(["Tower RPT"]));
        Assert.Contains(repeats, r => r.SequenceEqual(["Tower RPT", "Ridge RPT"]));
        Assert.Contains(repeats, r => r.Count == 1 && r[0] is "Hilltop RPT" or "Harbour RPT");
        Assert.All(sentRoute.GetProperty("copies").EnumerateArray(), c => Assert.True(c.GetProperty("exact").GetBoolean()));
        Assert.Contains((await Body(await user.GetAsync("/api/v1/messages?channel=0&take=50"))).EnumerateArray(),
            m => m.GetProperty("id").GetInt64() == sentId && m.GetProperty("hasRoute").GetBoolean());
        lock (events)
        {
            Assert.Contains(events, e => e.HasRoute && e.Message.Id == sentId); // the chat shows its route button live
        }

        // A received message's answer isn't marked as sent.
        Assert.False(route.GetProperty("sent").GetBoolean());

        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync("/api/v1/messages/999999/route")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync("/api/v1/contacts/ffffffffffff/route")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await user.GetAsync("/api/v1/contacts/1011/route")).StatusCode); // too short
        Assert.Equal(HttpStatusCode.Unauthorized, (await app.CreateClient().GetAsync($"/api/v1/contacts/{Alice}/route")).StatusCode);

        var openApi = await app.CreateClient().GetStringAsync("/openapi/v1.json");
        Assert.Contains("/api/v1/messages/{id}/route", openApi, StringComparison.Ordinal);
        Assert.Contains("/api/v1/contacts/{key}/route", openApi, StringComparison.Ordinal);
        Assert.Contains("hasRoute", openApi, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_known_route_is_shown_from_the_contacts_side()
    {
        await using var db = await TestDb.CreateAsync();
        await using (var ctx = db.CreateDbContext())
        {
            ctx.Contacts.AddRange(
                Contact("50", "Hilltop", AdvertType.Repeater, 59.38, 18.12),
                Contact("60", "Ridge", AdvertType.Repeater, 59.362, 17.948),
                Contact("10", "Alice", AdvertType.Chat, 59.35, 17.90, outPath: [0x50, 0x60]));
            await ctx.SaveChangesAsync();
        }
        var store = new MeshStore(db);
        var directory = new NodeDirectory(db);
        var service = new RouteService(new MeshRadio(store, NullLogger<MeshRadio>.Instance), directory,
            new RouteResolver(directory, Options.Create(new RouteMapOptions()), TimeProvider.System));
        var alice = (await store.GetContactsAsync(includeRemoved: true)).Single(c => c.Name == "Alice");

        var route = await service.GetContactRouteAsync(alice);

        Assert.NotNull(route);
        Assert.True(route.HasKnownRoute);
        // out_path goes from us to Alice (Hilltop first); shown from Alice's side, like a received message.
        Assert.Equal(["60", "50"], route.KnownRoute.Select(h => h.Hash));
        Assert.Equal(["Ridge", "Hilltop"], route.KnownRoute.Select(h => h.Node!.Name));
        Assert.All(route.KnownRoute, h => Assert.Equal(HopCertainty.Certain, h.Certainty));
        Assert.NotNull(route.KnownRoute[0].DistanceKm); // from Alice, who has a position
        Assert.Null(route.KnownRouteLastLegKm); // this radio isn't connected, so it has no position
        Assert.Equal("This radio", route.Self.Name);
        Assert.Empty(route.Heard);
    }

    private static ContactEntity Contact(string firstByte, string name, AdvertType type, double lat, double lon, byte[]? outPath = null)
    {
        var key = firstByte + string.Concat(Enumerable.Repeat(firstByte, 31));
        return new ContactEntity
        {
            PublicKey = key, KeyPrefix = key[..12], Name = name, Type = type, Latitude = lat, Longitude = lon,
            OutPathLength = outPath is null ? (byte)0xFF : (byte)outPath.Length, OutPath = outPath ?? [], IsOnRadio = true,
        };
    }

    [Fact]
    public async Task A_repeater_known_only_from_its_signed_adverts_shows_on_routes_with_its_place()
    {
        using var app = new ApiFactory { UseSimulator = true, SimulatorInterval = TimeSpan.FromMilliseconds(200) };
        var admin = await app.AdminClientAsync();
        await app.WaitForRadioAsync();

        // Bob's messages also come Bob → Valley → Tower → us. Valley isn't a contact, but it advertises (R-12).
        JsonElement valley = default;
        await WaitAsync(async () =>
        {
            foreach (var m in (await Body(await admin.GetAsync("/api/v1/messages?channel=0&take=50"))).EnumerateArray())
            {
                if (m.GetProperty("hasRoute").GetBoolean() && m.GetProperty("senderName").GetString() == "Bob")
                {
                    var r = await Body(await admin.GetAsync($"/api/v1/messages/{m.GetProperty("id").GetInt64()}/route"));
                    if (r.GetProperty("copies").EnumerateArray().FirstOrDefault(c => FirstHop(c) == "Valley RPT") is { ValueKind: JsonValueKind.Object } c)
                    {
                        valley = c.GetProperty("hops")[0];
                        return true;
                    }
                }
            }
            return false;
        });

        var node = valley.GetProperty("node");
        Assert.Equal("Certain", valley.GetProperty("certainty").GetString());
        Assert.False(node.GetProperty("isContact").GetBoolean());
        Assert.StartsWith("b0", node.GetProperty("publicKey").GetString(), StringComparison.Ordinal);
        // The genuine position; the simulator's forged adverts (newer, elsewhere) never moved it.
        Assert.Equal(59.372, node.GetProperty("latitude").GetDouble(), 6);
        Assert.Equal(17.985, node.GetProperty("longitude").GetDouble(), 6);
    }

    private static string? FirstHop(JsonElement copy) =>
        copy.GetProperty("hops").EnumerateArray().FirstOrDefault() is { ValueKind: JsonValueKind.Object } hop && hop.GetProperty("node").ValueKind == JsonValueKind.Object
            ? hop.GetProperty("node").GetProperty("name").GetString() : null;

    private static async Task WaitAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(60);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the simulator.");
            await Task.Delay(200);
        }
    }
}
