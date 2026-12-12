using System.Buffers.Binary;
using MeshCore.Api.Radio;
using MeshCore.Client;
using MeshCore.Client.Tests;
using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Logging.Abstractions;
using static MeshCore.Client.Tests.FakeRadio;

namespace MeshCore.Api.Tests;

/// <summary>
/// The node directory (R-04): contacts plus nodes only heard advertising, both kept in the database, with their
/// positions, so the route map can turn path hashes into places.
/// </summary>
public class NodeDirectoryTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    /// <summary>A contact body (<c>writeContactRespFrame</c> layout) with a type and position.</summary>
    private static byte[] Body(byte seed, string name, AdvertType type, double lat, double lon) => Concat(
        Key(seed), [(byte)type, 0x00, 0xFF], new byte[64], Fixed(name, 32), U32(1_762_000_000), I32(lat), I32(lon), U32(1_762_000_100));

    private static byte[] I32(double degrees)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, (int)Math.Round(degrees * 1_000_000));
        return b;
    }

    private static byte[] NewAdvert(byte seed, string name, double lat, double lon) => Concat([0x8A], Body(seed, name, AdvertType.Repeater, lat, lon));

    /// <summary>A radio with one contact, Hilltop (a repeater at 59.38, 18.12), that reads it back by key.</summary>
    private static FakeRadio Radio(Func<(double Lat, double Lon)> hilltopPosition) => new FakeRadio().WithHandshake("Base")
        .On(0x04, _ => [[0x02, 1, 0, 0, 0], Concat([0x03], Body(0x50, "Hilltop", AdvertType.Repeater, hilltopPosition().Lat, hilltopPosition().Lon)), [0x04, 0, 0, 0, 0]])
        .On((byte)CommandCode.GetContactByKey, _ => [Concat([0x03], Body(0x50, "Hilltop", AdvertType.Repeater, hilltopPosition().Lat, hilltopPosition().Lon))])
        .On((byte)CommandCode.AddUpdateContact, Ok)
        .On(0x1F, Error(2))
        .On(0x0A, [0x0A]);

    private static async Task<(MeshRadio Radio, MeshCoreClient Client)> AttachAsync(TestDb db, FakeRadio fake)
    {
        var radio = new MeshRadio(new MeshStore(db), NullLogger<MeshRadio>.Instance);
        var client = new MeshCoreClient(fake, new MeshCoreClientOptions { CommandTimeout = TimeSpan.FromSeconds(2) });
        await client.ConnectAsync();
        await radio.AttachAsync(client, "fake", DateTimeOffset.UtcNow, CancellationToken.None);
        return (radio, client);
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var until = DateTime.UtcNow + Wait;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the condition.");
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task Heard_nodes_survive_a_restart()
    {
        await using var db = await TestDb.CreateAsync();
        var fake = Radio(() => (59.38, 18.12));
        var (radio, client) = await AttachAsync(db, fake);
        await using (client)
        {
            fake.Push(NewAdvert(0x70, "Harbour", 59.306, 18.16));
            await WaitForAsync(async () => (await radio.GetDiscoveredAsync()).Count == 1);
        }

        // A new program run: a new radio service on the same database, before any advert is heard again.
        var restarted = new MeshRadio(new MeshStore(db), NullLogger<MeshRadio>.Instance);
        var (contact, heardAt) = Assert.Single(await restarted.GetDiscoveredAsync());

        Assert.Equal("Harbour", contact.Name);
        Assert.Equal(AdvertType.Repeater, contact.Type);
        Assert.Equal(59.306, contact.Latitude, 6);
        Assert.Equal(18.16, contact.Longitude, 6);
        Assert.True(DateTimeOffset.UtcNow - heardAt < TimeSpan.FromMinutes(1));
        var node = Assert.Single(await new NodeDirectory(db).FindByHashAsync("70"));
        Assert.False(node.IsContact);
    }

    [Fact]
    public async Task A_new_advert_moves_a_heard_node_and_keeps_when_it_was_first_heard()
    {
        await using var db = await TestDb.CreateAsync();
        var fake = Radio(() => (59.38, 18.12));
        var (radio, client) = await AttachAsync(db, fake);
        await using var _ = client;
        var store = radio.Store;

        fake.Push(NewAdvert(0x70, "Harbour", 59.306, 18.16));
        await WaitForAsync(async () => (await store.GetHeardNodesAsync(10)).Count == 1);
        var first = Assert.Single(await store.GetHeardNodesAsync(10));
        await Task.Delay(20);
        fake.Push(NewAdvert(0x70, "Harbour East", 59.31, 18.2));
        await WaitForAsync(async () => (await store.GetHeardNodesAsync(10)).Single().Name == "Harbour East");

        var moved = Assert.Single(await store.GetHeardNodesAsync(10));
        Assert.Equal((59.31, 18.2), (Math.Round(moved.Latitude, 6), Math.Round(moved.Longitude, 6)));
        Assert.Equal(first.FirstHeard, moved.FirstHeard);
        Assert.True(moved.LastHeard > first.LastHeard);
    }

    [Fact]
    public async Task A_contacts_advert_updates_its_position_from_the_radio()
    {
        await using var db = await TestDb.CreateAsync();
        var position = (Lat: 59.38, Lon: 18.12);
        var fake = Radio(() => position);
        var (radio, client) = await AttachAsync(db, fake);
        await using var _ = client;
        var directory = new NodeDirectory(db);
        var before = Assert.Single(await directory.FindByHashAsync("50"));
        Assert.Null(before.LastHeard);

        position = (59.4, 18.15); // the repeater moved and advertised; the radio updated its contact
        fake.Push(Concat([0x80], Key(0x50)));
        await WaitForAsync(async () => (await directory.FindByHashAsync("50")).Single().LastHeard is not null);

        var after = Assert.Single(await directory.FindByHashAsync("50"));
        Assert.Equal(59.4, after.Latitude!.Value, 6);
        Assert.Equal(18.15, after.Longitude!.Value, 6);
        Assert.True(after.IsContact);
    }

    [Fact]
    public async Task Adding_a_heard_node_as_a_contact_moves_it_to_the_contacts()
    {
        await using var db = await TestDb.CreateAsync();
        var fake = Radio(() => (59.38, 18.12));
        var (radio, client) = await AttachAsync(db, fake);
        await using var _ = client;
        fake.Push(NewAdvert(0x70, "Harbour", 59.306, 18.16));
        await WaitForAsync(async () => (await radio.GetDiscoveredAsync()).Count == 1);

        await radio.AddDiscoveredAsync(PublicKey.Parse(Convert.ToHexStringLower(Key(0x70))));

        Assert.Empty(await radio.GetDiscoveredAsync());
        Assert.Empty(await radio.Store.GetHeardNodesAsync(10));
        await Assert.ThrowsAsync<ArgumentException>(() => radio.AddDiscoveredAsync(PublicKey.Parse(Convert.ToHexStringLower(Key(0x70)))));
    }

    [Fact]
    public async Task The_directory_merges_contacts_and_heard_nodes_by_hash()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        var now = DateTimeOffset.UtcNow;
        await store.SaveContactsAsync(
        [
            Node(0x50, "Hilltop", AdvertType.Repeater, 59.38, 18.12),
            Node(0x10, "Alice", AdvertType.Chat, 59.316, 18.024),
            Node(0x90, "Old tower", AdvertType.Repeater, 59.402, 18.02),
        ], fullList: true);
        await store.SaveContactsAsync([Node(0x50, "Hilltop", AdvertType.Repeater, 59.38, 18.12), Node(0x10, "Alice", AdvertType.Chat, 59.316, 18.024)], fullList: true); // Old tower removed from the radio
        await store.SaveHeardNodeAsync(Node(0x50, "Hilltop (heard)", AdvertType.Repeater, 1, 1, keyByte1: 0x99), now); // same 1-byte hash, other key
        await store.SaveHeardNodeAsync(Node(0x50, "Hilltop again", AdvertType.Repeater, 2, 2), now);                   // same key as the contact
        await store.SaveHeardNodeAsync(Node(0xA0, "Island", AdvertType.Room, 0, 0), now);
        var directory = new NodeDirectory(db);

        var fifty = await directory.FindByHashAsync("50");
        Assert.Equal(["Hilltop", "Hilltop (heard)"], fifty.Select(n => n.Name)); // the contact wins over a heard copy of itself
        Assert.Equal([true, false], fifty.Select(n => n.IsContact));
        Assert.Equal("Hilltop", Assert.Single(await directory.FindByHashAsync("5051")).Name);
        Assert.Equal("Hilltop (heard)", Assert.Single(await directory.FindByHashAsync("509952".ToUpperInvariant())).Name); // case doesn't matter
        Assert.Equal("Old tower", Assert.Single(await directory.FindByHashAsync("90")).Name);           // removed contacts are still known
        var island = Assert.Single(await directory.FindByHashAsync("a0"));
        Assert.False(island.HasPosition);
        Assert.True(island.CanForward);
        Assert.False(Assert.Single(await directory.FindByHashAsync("10")).CanForward); // companions don't forward
        Assert.Empty(await directory.FindByHashAsync("3f"));
        Assert.Equal(5, (await directory.GetAllAsync()).Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("5")]
    [InlineData("50515253")]
    [InlineData("zz")]
    public async Task A_hash_that_isnt_one_to_three_bytes_of_hex_is_refused(string hash)
    {
        await using var db = await TestDb.CreateAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => new NodeDirectory(db).FindByHashAsync(hash));
    }

    [Fact]
    public async Task Only_the_most_recently_heard_nodes_are_kept()
    {
        await using var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        var start = DateTimeOffset.UtcNow.AddDays(-1);
        for (var i = 0; i <= MeshStore.MaxHeardNodes; i++)
        {
            await store.SaveHeardNodeAsync(Node((byte)i, $"N{i}", AdvertType.Repeater, 1, 1, keyByte1: (byte)(i >> 8)), start.AddSeconds(i));
        }

        var kept = await store.GetHeardNodesAsync(MeshStore.MaxHeardNodes + 10);
        Assert.Equal(MeshStore.MaxHeardNodes, kept.Count);
        Assert.DoesNotContain(kept, h => h.Name == "N0"); // heard longest ago
    }

    private static Contact Node(byte seed, string name, AdvertType type, double lat, double lon, byte? keyByte1 = null)
    {
        var key = Key(seed);
        if (keyByte1 is { } b)
        {
            key[1] = b;
        }
        return new Contact(new PublicKey(key), type, ContactFlags.None, PathLength.None, Array.Empty<byte>(), name,
            DateTimeOffset.FromUnixTimeSeconds(1_762_000_000), lat, lon, DateTimeOffset.FromUnixTimeSeconds(1_762_000_100));
    }
}
