using System.Buffers.Binary;

namespace MeshCore.Protocol.Models;

/// <summary>How a mesh packet travels (the low 2 bits of its header, <c>ROUTE_TYPE_*</c> in <c>Packet.h</c>).</summary>
public enum RouteType : byte
{
    /// <summary>Flooded, with two transport codes (region scoping).</summary>
    TransportFlood = 0x00,

    /// <summary>Flooded: each repeater adds its hash to the path before passing it on.</summary>
    Flood = 0x01,

    /// <summary>Sent along a known route: the path lists the hops still to go, and each repeater removes itself.</summary>
    Direct = 0x02,

    /// <summary>Direct, with two transport codes.</summary>
    TransportDirect = 0x03,
}

/// <summary>What a mesh packet carries (bits 2–5 of its header, <c>PAYLOAD_TYPE_*</c> in <c>Packet.h</c>).</summary>
public enum PayloadType : byte
{
    Request = 0x00,
    Response = 0x01,
    TextMessage = 0x02,
    Ack = 0x03,
    Advert = 0x04,
    GroupText = 0x05,
    GroupData = 0x06,
    AnonymousRequest = 0x07,
    ReturnedPath = 0x08,
    Trace = 0x09,
    Multipart = 0x0A,
    Control = 0x0B,
    RawCustom = 0x0F,
}

/// <summary>
/// A mesh packet as it went over the air, read the way the firmware reads it (<c>Dispatcher::tryParsePacket</c>):
/// <c>header · [transport code 1 · transport code 2] · path_len · path · payload</c>.
/// The radio sends every packet it hears to the app as <c>PUSH_CODE_LOG_RX_DATA</c>, see <see cref="Frames.RxLogDataPush"/>.
/// </summary>
/// <param name="Header">The header byte: route type, payload type and payload version.</param>
/// <param name="TransportCodes">The two transport codes on transport routes, otherwise <c>null</c>.</param>
/// <param name="PathLength">Hop count and hash size (see <see cref="Models.PathLength"/>).</param>
/// <param name="Path">The path bytes: <see cref="PathLength"/>.HopCount hashes of <see cref="PathLength"/>.HashSize bytes each.</param>
/// <param name="Payload">What follows the path (encrypted for most payload types).</param>
public sealed record RawPacket(byte Header, (ushort First, ushort Second)? TransportCodes, PathLength PathLength, byte[] Path, byte[] Payload)
{
    /// <summary><c>PAYLOAD_VER_1</c>: the only payload version the firmware accepts today.</summary>
    public const byte SupportedVersion = 0;

    /// <summary><c>MAX_PACKET_PAYLOAD</c> in <c>MeshCore.h</c>.</summary>
    public const int MaxPayloadSize = 184;

    public RouteType RouteType => (RouteType)(Header & 0x03);

    public PayloadType PayloadType => (PayloadType)((Header >> 2) & 0x0F);

    public byte PayloadVersion => (byte)((Header >> 6) & 0x03);

    /// <summary>Flooded (with or without transport codes): the path lists the repeaters it went through, in order.</summary>
    public bool IsFlood => RouteType is RouteType.Flood or RouteType.TransportFlood;

    /// <summary>Sent along a known route: the path lists the hops still to go (usually none when it reaches us).</summary>
    public bool IsDirect => RouteType is RouteType.Direct or RouteType.TransportDirect;

    /// <summary>
    /// The hop hashes in path order, each the first <see cref="PathLength"/>.HashSize bytes of a repeater's public key, as
    /// lowercase hex (the same form as <see cref="PublicKey.Hex"/>, so a key matches with <c>StartsWith</c>). For a flood the
    /// first is the repeater next to the sender, the last the one this radio heard.
    /// </summary>
    public IReadOnlyList<string> HopHashes
    {
        get
        {
            var size = PathLength.HashSize;
            if (size == 0)
            {
                return [];
            }
            var hops = new string[Path.Length / size];
            for (var i = 0; i < hops.Length; i++)
            {
                hops[i] = Convert.ToHexStringLower(Path.AsSpan(i * size, size));
            }
            return hops;
        }
    }

    /// <summary>
    /// Reads <paramref name="raw"/> with the firmware's own checks. Never throws for bad input: the radio sends packets to
    /// the app before checking them, so anything can arrive.
    /// </summary>
    /// <param name="raw">The packet bytes, as in <see cref="Frames.RxLogDataPush.Raw"/>.</param>
    /// <param name="packet">The packet, or <c>null</c> when it can't be read.</param>
    /// <param name="error">Why it can't be read, or <c>null</c>.</param>
    public static bool TryParse(ReadOnlySpan<byte> raw, out RawPacket? packet, out string? error)
    {
        packet = null;
        if (raw.IsEmpty)
        {
            error = "The packet is empty.";
            return false;
        }

        var header = raw[0];
        var i = 1;
        var version = (header >> 6) & 0x03;
        if (version > SupportedVersion)
        {
            error = $"Payload version {version} isn't supported (only {SupportedVersion}).";
            return false;
        }

        (ushort, ushort)? transport = null;
        if ((header & 0x03) is (byte)RouteType.TransportFlood or (byte)RouteType.TransportDirect)
        {
            if (raw.Length < i + 4)
            {
                error = "The packet ends inside its transport codes.";
                return false;
            }
            transport = (BinaryPrimitives.ReadUInt16LittleEndian(raw[i..]), BinaryPrimitives.ReadUInt16LittleEndian(raw[(i + 2)..]));
            i += 4;
        }

        if (raw.Length < i + 1)
        {
            error = "The packet ends before its path length.";
            return false;
        }
        var pathLength = new PathLength(raw[i++]);
        if (pathLength.Raw >> 6 == 3)
        {
            error = "Path hash mode 3 is reserved.";
            return false;
        }
        var pathBytes = pathLength.ByteLength;
        if (pathBytes > ProtocolLimits.MaxPathSize)
        {
            error = $"The path is {pathBytes} bytes, more than {ProtocolLimits.MaxPathSize}.";
            return false;
        }
        if (raw.Length < i + pathBytes)
        {
            error = "The packet ends inside its path.";
            return false;
        }
        var path = raw.Slice(i, pathBytes).ToArray();
        i += pathBytes;

        var payload = raw[i..];
        if (payload.Length > MaxPayloadSize)
        {
            error = $"The payload is {payload.Length} bytes, more than {MaxPayloadSize}.";
            return false;
        }

        packet = new RawPacket(header, transport, pathLength, path, payload.ToArray());
        error = null;
        return true;
    }
}
