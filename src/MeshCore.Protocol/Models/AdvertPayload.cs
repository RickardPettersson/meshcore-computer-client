using System.Buffers.Binary;
using System.Text;

namespace MeshCore.Protocol.Models;

/// <summary>
/// A node's advert as it goes over the air (<see cref="PayloadType.Advert"/>), read the way the firmware reads it
/// (<c>Mesh::onRecvPacket</c>, <c>AdvertDataParser</c>): <c>public key (32) · timestamp (4) · signature (64) · app data</c>.
/// The app data is <c>flags (1) · [lat (4) · lon (4)] · [feature 1 (2)] · [feature 2 (2)] · [name]</c>: the low 4 bits of
/// the flags are the node type, <c>0x10</c> a position, <c>0x20</c> and <c>0x40</c> the features, <c>0x80</c> a name.
/// Adverts aren't encrypted, but they are signed: check <see cref="Signature"/> over <see cref="SignedData"/> with
/// <see cref="PublicKey"/> (Ed25519) before trusting anything in it.
/// </summary>
/// <param name="Timestamp">The node's own clock when it advertised.</param>
/// <param name="Latitude">Degrees; null when the advert has no position.</param>
/// <param name="Name">Null when the advert has none.</param>
/// <param name="SignedData">What the signature covers: the public key, the timestamp and the app data.</param>
public sealed record AdvertPayload(
    PublicKey PublicKey, DateTimeOffset Timestamp, byte[] Signature, AdvertType Type, double? Latitude, double? Longitude, string? Name,
    byte[] SignedData)
{
    /// <summary><c>SIGNATURE_SIZE</c>.</summary>
    public const int SignatureSize = 64;

    /// <summary><c>MAX_ADVERT_DATA_SIZE</c>: the firmware reads no more app data than this.</summary>
    public const int MaxAppDataSize = 32;

    private const int AppDataOffset = ProtocolLimits.PublicKeySize + 4 + SignatureSize;

    private const byte HasPosition = 0x10, HasFeature1 = 0x20, HasFeature2 = 0x40, HasName = 0x80;

    /// <summary>Reads an advert's payload. False when it's too short or its app data doesn't add up.</summary>
    public static bool TryParse(ReadOnlySpan<byte> payload, out AdvertPayload? advert)
    {
        advert = null;
        if (payload.Length <= AppDataOffset) // the flags byte is needed too
        {
            return false;
        }
        var key = new PublicKey(payload[..ProtocolLimits.PublicKeySize]);
        var timestamp = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(ProtocolLimits.PublicKeySize, 4)));
        var signature = payload.Slice(ProtocolLimits.PublicKeySize + 4, SignatureSize).ToArray();
        var appData = payload[AppDataOffset..];
        if (appData.Length > MaxAppDataSize)
        {
            appData = appData[..MaxAppDataSize];
        }

        var flags = appData[0];
        var i = 1;
        double? lat = null, lon = null;
        if ((flags & HasPosition) != 0)
        {
            if (appData.Length < i + 8)
            {
                return false;
            }
            lat = BinaryPrimitives.ReadInt32LittleEndian(appData.Slice(i, 4)) / 1e6;
            lon = BinaryPrimitives.ReadInt32LittleEndian(appData.Slice(i + 4, 4)) / 1e6;
            i += 8;
        }
        i += ((flags & HasFeature1) != 0 ? 2 : 0) + ((flags & HasFeature2) != 0 ? 2 : 0);
        if (i > appData.Length)
        {
            return false;
        }
        string? name = null;
        if ((flags & HasName) != 0)
        {
            var bytes = appData[i..];
            var end = bytes.IndexOf((byte)0);
            name = Encoding.UTF8.GetString(end >= 0 ? bytes[..end] : bytes);
        }

        byte[] signed = [.. payload[..(ProtocolLimits.PublicKeySize + 4)], .. appData];
        advert = new AdvertPayload(key, timestamp, signature, (AdvertType)(flags & 0x0F), lat, lon, name, signed);
        return true;
    }

    /// <summary>
    /// Builds an advert's payload, as a node does (for the simulator and tests). <paramref name="sign"/> signs the
    /// key, timestamp and app data.
    /// </summary>
    public static byte[] Build(
        PublicKey key, DateTimeOffset timestamp, AdvertType type, (double Lat, double Lon)? position, string? name, Func<byte[], byte[]> sign)
    {
        ArgumentNullException.ThrowIfNull(sign);
        var flags = (byte)((byte)type & 0x0F);
        var appData = new List<byte>();
        if (position is { } p)
        {
            flags |= HasPosition;
            Span<byte> ll = stackalloc byte[8];
            BinaryPrimitives.WriteInt32LittleEndian(ll, (int)Math.Round(p.Lat * 1e6));
            BinaryPrimitives.WriteInt32LittleEndian(ll[4..], (int)Math.Round(p.Lon * 1e6));
            appData.AddRange(ll.ToArray());
        }
        if (name is not null)
        {
            flags |= HasName;
            appData.AddRange(Encoding.UTF8.GetBytes(name));
        }
        appData.Insert(0, flags);
        if (appData.Count > MaxAppDataSize)
        {
            throw new ArgumentException($"An advert's data is at most {MaxAppDataSize} bytes.", nameof(name));
        }
        var time = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(time, (uint)timestamp.ToUnixTimeSeconds());
        byte[] signed = [.. key.ToBytes(), .. time, .. appData];
        var signature = sign(signed);
        if (signature.Length != SignatureSize)
        {
            throw new ArgumentException($"A signature is {SignatureSize} bytes.", nameof(sign));
        }
        return [.. key.ToBytes(), .. time, .. signature, .. appData];
    }
}
