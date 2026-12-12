using MeshCore.Protocol.Frames;
using MeshCore.Protocol.Models;
using static MeshCore.Protocol.Tests.Wire;

namespace MeshCore.Protocol.Tests;

/// <summary>
/// <c>PUSH_CODE_LOG_RX_DATA</c> (0x88) and the raw packet inside it. The frames are built byte by byte from the firmware:
/// <c>MyMesh::logRxRaw</c> (code · SNR×4 · RSSI · raw) and <c>Packet::writeTo</c> (header · [transport codes] · path_len ·
/// path · payload). The checks follow <c>Dispatcher::tryParsePacket</c>.
/// </summary>
public class RawPacketTests
{
    /// <summary>A header byte: payload version (bits 6–7), payload type (bits 2–5), route type (bits 0–1).</summary>
    private static byte Header(PayloadType type, RouteType route, int version = 0) => (byte)((version << 6) | ((byte)type << 2) | (byte)route);

    /// <summary>The 0x88 frame: SNR 7.5 dB (×4 = 30), RSSI −90 dBm.</summary>
    private static byte[] RxLog(params byte[][] raw) => Concat(B(0x88, 30, unchecked((byte)-90)), Concat(raw));

    private static RxLogDataPush Push(byte[] frame) => Assert.IsType<RxLogDataPush>(FrameParser.Parse(frame));

    [Fact]
    public void A_flooded_channel_message_with_three_one_byte_hops()
    {
        var payload = Concat(B(0x5C), Hex("1A2B"), Repeat(0x77, 16)); // channel hash · MAC · one cipher block
        var push = Push(RxLog(B(Header(PayloadType.GroupText, RouteType.Flood), 0x03), Hex("A1B2C3"), payload));

        Assert.Equal(7.5, push.Snr);
        Assert.Equal(-90, push.Rssi);
        Assert.True(push.IsPush);
        Assert.Null(push.PacketError);
        var packet = Assert.IsType<RawPacket>(push.Packet);
        Assert.Equal(RouteType.Flood, packet.RouteType);
        Assert.Equal(PayloadType.GroupText, packet.PayloadType);
        Assert.Equal(0, packet.PayloadVersion);
        Assert.True(packet.IsFlood);
        Assert.False(packet.IsDirect);
        Assert.Null(packet.TransportCodes);
        Assert.Equal(3, packet.PathLength.HopCount);
        Assert.Equal(1, packet.PathLength.HashSize);
        Assert.Equal(["a1", "b2", "c3"], packet.HopHashes);
        Assert.Equal(payload, packet.Payload);
    }

    [Fact]
    public void A_transport_flood_with_two_byte_hashes()
    {
        // path_len 0x42: hash size 2 (top bits 01), 2 hops → 4 path bytes.
        var push = Push(RxLog(
            B(Header(PayloadType.TextMessage, RouteType.TransportFlood)),
            U16(0x1234), U16(0xABCD),
            B(0x42), Hex("A1B2C3D4"),
            B(0x9F, 0x3E), Hex("0102"), Repeat(0x55, 16))); // dest hash · src hash · MAC · data

        var packet = Assert.IsType<RawPacket>(push.Packet);
        Assert.Equal(RouteType.TransportFlood, packet.RouteType);
        Assert.True(packet.IsFlood);
        Assert.Equal(((ushort)0x1234, (ushort)0xABCD), packet.TransportCodes);
        Assert.Equal(2, packet.PathLength.HashSize);
        Assert.Equal(["a1b2", "c3d4"], packet.HopHashes);
        Assert.Equal(PayloadType.TextMessage, packet.PayloadType);
        Assert.Equal(0x9F, packet.Payload[0]);
        Assert.Equal(20, packet.Payload.Length);
    }

    [Fact]
    public void Three_byte_hashes()
    {
        // path_len 0x82: hash size 3 (top bits 10), 2 hops → 6 path bytes.
        var push = Push(RxLog(B(Header(PayloadType.GroupText, RouteType.Flood), 0x82), Hex("A1B2C3D4E5F6"), Repeat(1, 19)));

        Assert.Equal(["a1b2c3", "d4e5f6"], Assert.IsType<RawPacket>(push.Packet).HopHashes);
    }

    [Fact]
    public void A_direct_packet_arrives_with_its_path_used_up()
    {
        var push = Push(RxLog(B(Header(PayloadType.TextMessage, RouteType.Direct), 0x00), Repeat(2, 20)));

        var packet = Assert.IsType<RawPacket>(push.Packet);
        Assert.True(packet.IsDirect);
        Assert.False(packet.IsFlood);
        Assert.Equal(0, packet.PathLength.HopCount);
        Assert.Empty(packet.HopHashes);
        Assert.Empty(packet.Path);
    }

    [Fact]
    public void A_transport_direct_packet()
    {
        var push = Push(RxLog(B(Header(PayloadType.Ack, RouteType.TransportDirect)), U16(1), U16(2), B(0x01), Hex("EE"), U32(0xDEADBEEF)));

        var packet = Assert.IsType<RawPacket>(push.Packet);
        Assert.Equal(RouteType.TransportDirect, packet.RouteType);
        Assert.True(packet.IsDirect);
        Assert.Equal(((ushort)1, (ushort)2), packet.TransportCodes);
        Assert.Equal(["ee"], packet.HopHashes);
        Assert.Equal(PayloadType.Ack, packet.PayloadType);
    }

    [Fact]
    public void A_zero_hop_advert_and_negative_signal_values()
    {
        var frame = Concat(B(0x88, unchecked((byte)-10), unchecked((byte)-120)), B(Header(PayloadType.Advert, RouteType.Flood), 0x00), Key, U32(Time), Repeat(9, 64), B(0x92));
        var push = Push(frame);

        Assert.Equal(-2.5, push.Snr);
        Assert.Equal(-120, push.Rssi);
        var packet = Assert.IsType<RawPacket>(push.Packet);
        Assert.Equal(PayloadType.Advert, packet.PayloadType);
        Assert.Empty(packet.HopHashes);
        Assert.Equal(KeyHex, Convert.ToHexStringLower(packet.Payload.AsSpan(0, 32)));
    }

    [Fact]
    public void The_full_64_byte_path_and_184_byte_payload_still_read()
    {
        // 64 one-byte hops (path_len can count only to 63), so: 32 two-byte hops.
        var raw = Concat(B(Header(PayloadType.GroupText, RouteType.Flood), 0x60), Repeat(0xAB, 64), Repeat(3, RawPacket.MaxPayloadSize));

        Assert.True(RawPacket.TryParse(raw, out var packet, out var error), error);
        Assert.Equal(32, packet!.HopHashes.Count);
        Assert.Equal(RawPacket.MaxPayloadSize, packet.Payload.Length);
    }

    [Theory]
    [InlineData("version", "55" + "00" + "01")]                 // payload version 1 (header bits 6–7 = 01)
    [InlineData("mode 3", "15" + "C1" + "AA" + "01")]           // path_len top bits 11: reserved
    [InlineData("more than 64", "15" + "7F")]                   // 63 hops × 2 bytes = 126
    [InlineData("inside its path", "15" + "03" + "A1B2")]       // 3 hops, only 2 bytes
    [InlineData("transport codes", "08" + "3412")]              // transport route, only 2 of 4 code bytes
    [InlineData("before its path length", "15")]                // header only
    public void A_packet_the_firmware_would_drop_isnt_read(string reason, string rawHex)
    {
        var push = Push(RxLog(Hex(rawHex)));

        Assert.Null(push.Packet);
        Assert.Contains(reason, push.PacketError, StringComparison.Ordinal);
        Assert.Equal(Hex(rawHex), push.Raw.ToArray()); // the bytes are kept as they came
    }

    [Fact]
    public void A_payload_over_184_bytes_isnt_read()
    {
        Assert.False(RawPacket.TryParse(Concat(B(0x15, 0x00), Repeat(0, RawPacket.MaxPayloadSize + 1)), out var packet, out var error));
        Assert.Null(packet);
        Assert.Contains("more than 184", error, StringComparison.Ordinal);
    }

    [Fact]
    public void A_push_without_a_packet_has_an_error_not_an_exception()
    {
        var push = Push(B(0x88, 30, 0xA6));

        Assert.Null(push.Packet);
        Assert.Equal("The packet is empty.", push.PacketError);
    }

    [Fact]
    public void A_push_cut_off_before_the_rssi_is_malformed()
    {
        var frame = FrameParser.Parse(B(0x88, 30));

        Assert.Equal(0x88, Assert.IsType<MalformedFrame>(frame).Code);
    }
}
