using MeshCore.Api.Radio;
using MeshCore.Data;
using MeshCore.Protocol;
using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace MeshCore.Api.Tests;

/// <summary>
/// R-12: overheard adverts give repeaters that aren't contacts a name and a place on the route map, but only when their
/// Ed25519 signature checks out.
/// </summary>
public class AdvertListenerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);

    private sealed class Signer(byte seed)
    {
        public Ed25519PrivateKeyParameters Key { get; } = new(Enumerable.Repeat(seed, 32).ToArray());

        public PublicKey PublicKey => new(Key.GeneratePublicKey().GetEncoded());

        public byte[] Sign(byte[] data)
        {
            var s = new Ed25519Signer();
            s.Init(true, Key);
            s.BlockUpdate(data, 0, data.Length);
            return s.GenerateSignature();
        }
    }

    private static RxLogDataPush Heard(byte[] payload)
    {
        byte[] raw = [(byte)(((byte)PayloadType.Advert << 2) | (byte)RouteType.Flood), 1, 0x77, .. payload];
        Assert.True(RawPacket.TryParse(raw, out var packet, out var error), error);
        return new RxLogDataPush(5, -90, raw, packet, null);
    }

    private static byte[] Advert(Signer node, DateTimeOffset at, (double, double)? place, string? name = "Valley RPT", AdvertType type = AdvertType.Repeater) =>
        AdvertPayload.Build(node.PublicKey, at, type, place, name, node.Sign);

    private static async Task<(TestDb Db, MeshStore Store, AdvertListener Listener)> SetupAsync(bool enabled = true)
    {
        var db = await TestDb.CreateAsync();
        var store = new MeshStore(db);
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        var listener = new AdvertListener(store, Options.Create(new RouteMapOptions { Enabled = enabled }), time, NullLogger<AdvertListener>.Instance);
        return (db, store, listener);
    }

    [Fact]
    public void An_advert_reads_back_as_it_was_built()
    {
        var node = new Signer(7);
        Assert.True(AdvertPayload.TryParse(Advert(node, Now, (59.372, 17.985)), out var a));

        Assert.Equal(node.PublicKey, a!.PublicKey);
        Assert.Equal(Now, a.Timestamp);
        Assert.Equal(AdvertType.Repeater, a.Type);
        Assert.Equal(59.372, a.Latitude!.Value, 6);
        Assert.Equal(17.985, a.Longitude!.Value, 6);
        Assert.Equal("Valley RPT", a.Name);
        Assert.True(AdvertListener.SignatureHolds(a));
    }

    [Fact]
    public void An_advert_without_position_or_name_reads_too()
    {
        Assert.True(AdvertPayload.TryParse(Advert(new Signer(8), Now, null, name: null, type: AdvertType.Chat), out var a));

        Assert.Null(a!.Latitude);
        Assert.Null(a.Name);
        Assert.Equal(AdvertType.Chat, a.Type);
        Assert.True(AdvertListener.SignatureHolds(a));
    }

    [Fact]
    public void Too_short_or_cut_off_adverts_dont_read()
    {
        var full = Advert(new Signer(7), Now, (1, 2), name: null);
        Assert.False(AdvertPayload.TryParse(full.AsSpan(0, 100), out _)); // no flags byte
        Assert.False(AdvertPayload.TryParse(full.AsSpan(0, 105), out _)); // the position is cut off
    }

    [Fact]
    public void A_changed_byte_breaks_the_signature()
    {
        var payload = Advert(new Signer(7), Now, (59.372, 17.985));
        payload[^1] ^= 0x01; // the name
        Assert.True(AdvertPayload.TryParse(payload, out var a));

        Assert.False(AdvertListener.SignatureHolds(a!));
    }

    [Fact]
    public async Task A_signed_advert_from_a_stranger_becomes_a_heard_node_the_directory_knows()
    {
        var (db, store, listener) = await SetupAsync();
        await using var owned = db;
        var node = new Signer(7);

        Assert.True(await listener.HeardAsync(Heard(Advert(node, Now.AddMinutes(-1), (59.372, 17.985))), self: null));

        var known = Assert.Single(await new NodeDirectory(db).FindByHashAsync(node.PublicKey.Hex[..2]));
        Assert.Equal("Valley RPT", known.Name);
        Assert.False(known.IsContact);
        Assert.True(known.CanForward);
        Assert.Equal(59.372, known.Latitude!.Value, 6);
        Assert.Equal(Now, known.LastHeard);
    }

    [Fact]
    public async Task A_forged_advert_is_ignored()
    {
        var (db, store, listener) = await SetupAsync();
        await using var owned = db;
        var node = new Signer(7);
        var forged = Advert(node, Now, (51.5, -0.12));
        forged[40] ^= 0xFF; // inside the signature

        Assert.False(await listener.HeardAsync(Heard(forged), self: null));
        Assert.Empty(await new NodeDirectory(db).GetAllAsync());
    }

    [Fact]
    public async Task An_older_advert_cant_move_a_node_back()
    {
        var (db, store, listener) = await SetupAsync();
        await using var owned = db;
        var node = new Signer(7);
        var older = Advert(node, Now.AddHours(-2), (10, 10));
        Assert.True(await listener.HeardAsync(Heard(Advert(node, Now.AddHours(-1), (59.372, 17.985))), self: null));

        Assert.False(await listener.HeardAsync(Heard(older), self: null)); // replayed
        Assert.Equal(59.372, (await store.FindHeardNodeAsync(node.PublicKey))!.Latitude, 6);

        Assert.True(await listener.HeardAsync(Heard(Advert(node, Now, (59.4, 18.0), name: "Valley RPT 2")), self: null));
        var moved = (await store.FindHeardNodeAsync(node.PublicKey))!;
        Assert.Equal(59.4, moved.Latitude, 6);
        Assert.Equal("Valley RPT 2", moved.Name);
    }

    [Fact]
    public async Task Own_adverts_contacts_and_other_packets_are_left_alone_and_the_route_map_switch_turns_it_off()
    {
        var (db, store, listener) = await SetupAsync();
        await using var owned = db;
        var me = new Signer(1);
        Assert.False(await listener.HeardAsync(Heard(Advert(me, Now, (1, 1))), self: me.PublicKey));

        var contact = new Signer(2);
        await store.SaveContactsAsync([new Contact(contact.PublicKey, AdvertType.Repeater, ContactFlags.None, new PathLength(0), Array.Empty<byte>(),
            "Contact RPT", Now, 1, 1, Now)], fullList: true);
        Assert.False(await listener.HeardAsync(Heard(Advert(contact, Now, (2, 2))), self: me.PublicKey));

        byte[] text = [(byte)(((byte)PayloadType.GroupText << 2) | (byte)RouteType.Flood), 0, 0x11, 0x22, 0x33];
        Assert.True(RawPacket.TryParse(text, out var packet, out _));
        Assert.False(await listener.HeardAsync(new RxLogDataPush(1, -90, text, packet, null), self: null));
        Assert.Null(await store.FindHeardNodeAsync(me.PublicKey));

        var (offDb, offStore, off) = await SetupAsync(enabled: false);
        await using var offOwned = offDb;
        Assert.False(await off.HeardAsync(Heard(Advert(new Signer(7), Now, (1, 1))), self: null));
    }
}
